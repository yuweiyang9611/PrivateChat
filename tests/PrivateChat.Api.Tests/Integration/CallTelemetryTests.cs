using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Calls;
using PrivateChat.Api.Features.Chat;
using PrivateChat.Contracts.Calls;

namespace PrivateChat.Api.Tests.Integration;

/// <summary>
/// 通话的重连遥测：网页 PUT 的累计整份覆盖到自己的参与者行（client），服务器在离开 / 被顶掉 / 超时清理时记 server，两部分互不覆盖。
/// </summary>
public class CallTelemetryTests
{
    private static async Task<(ApiFactory App, HttpClient Admin, HttpClient Bob, Guid CallId, Guid AdminPid, Guid BobPid)> SetupAsync()
    {
        var app = new ApiFactory(true, true, null);
        var admin = await app.LoginAsync("admin@example.com");
        var bobUser = await app.AddUserAsync("bob", UserRole.Member);
        var bob = await app.LoginAsync("bob");
        var conv = (await (await admin.PostJsonAsync("/api/conversations", new { type = ConversationType.Direct, memberIds = new[] { bobUser.Id } })).ReadAsync<ConversationDto>()).Id;
        var call = await (await admin.PostJsonAsync("/api/calls", new StartCallRequest(conv, CallType.Audio))).ReadAsync<CallDto>();
        var adminJoin = await (await admin.PostAsync($"/api/calls/{call.Id}/join", null)).ReadAsync<JoinResponse>();
        var bobJoin = await (await bob.PostAsync($"/api/calls/{call.Id}/join", null)).ReadAsync<JoinResponse>();
        return (app, admin, bob, call.Id, adminJoin.ParticipantId, bobJoin.ParticipantId);
    }

    private static Task<CallTelemetryDocument> StoredAsync(ApiFactory app, Guid participantId)
        => app.WithDbAsync(async db => CallTelemetryStore.Read((await db.CallParticipants.AsNoTracking().FirstAsync(p => p.Id == participantId)).Telemetry));

    private static CallTelemetryReport Report(int rebuilds, string? leave = null) => new(
        120, rebuilds, new Dictionary<string, int> { ["ice-disconnected"] = rebuilds }, [
            new CallRebuildEvent("ice-disconnected", "subscribe", 60, "ok", 1, 200, 400, 1800, 2600, 1),
        ], 1, leave);

    private static Task<HttpResponseMessage> PutAsync(HttpClient c, Guid callId, Guid participantId, object body)
        => c.PutAsJsonAsync($"/api/calls/{callId}/telemetry?participantId={participantId}", body, ApiFactory.Json);

    [PgFact]
    public async Task Telemetry_is_cleaned_and_overwrites_the_client_part_of_my_own_row()
    {
        var (app, _, bob, callId, adminPid, bobPid) = await SetupAsync();
        await using var _ = app;

        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(bob, callId, bobPid, Report(1))).StatusCode);
        Assert.Equal(1, (await StoredAsync(app, bobPid)).Client!.Rebuilds);

        // 整份覆盖；不认得的字段丢掉，不认得的原因并成 other，离谱的数字夹住
        var body = new
        {
            seconds = 999_999_999, rebuilds = 2, pullRetries = -5, leave = "exploded", secret = "192.0.2.1",
            reasons = new Dictionary<string, int> { ["ice-failed"] = 1, ["candidate:1 192.0.2.1"] = 1 },
            events = new[]
            {
                new { reason = "ice-failed", connection = "pub", atSec = 70, outcome = "ok", attempts = 1, joinMs = -1, publishMs = 300, readyMs = 900, firstRemoteMs = (int?)null, pullRetries = 0, sdp = "v=0" },
                new { reason = "ice-failed", connection = "publish", atSec = 80, outcome = "weird", attempts = 1, joinMs = 1, publishMs = 1, readyMs = 1, firstRemoteMs = (int?)1, pullRetries = 0, sdp = "" },
            },
        };
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(bob, callId, bobPid, body)).StatusCode);
        var stored = (await StoredAsync(app, bobPid)).Client!;
        Assert.Equal((604_800, 2, 0, (string?)null), (stored.Seconds, stored.Rebuilds, stored.PullRetries, stored.Leave));
        Assert.Equal(new Dictionary<string, int> { ["ice-failed"] = 1, ["other"] = 1 }, stored.Reasons);
        var e = Assert.Single(stored.Events!);
        Assert.Equal(("ice-failed", (string?)null, (int?)null, (int?)300), (e.Reason, e.Connection, e.JoinMs, e.PublishMs));
        var raw = await app.WithDbAsync(async db => (await db.CallParticipants.AsNoTracking().FirstAsync(p => p.Id == bobPid)).Telemetry!);
        Assert.DoesNotContain("192.0.2.1", raw);
        Assert.DoesNotContain("sdp", raw);

        // 别人的参与者行、对不上的通话：404；不是 JSON：415
        Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(bob, callId, adminPid, Report(1))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PutAsync(bob, Guid.NewGuid(), bobPid, Report(1))).StatusCode);
        var text = await bob.PutAsync($"/api/calls/{callId}/telemetry?participantId={bobPid}", new StringContent("{}", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, text.StatusCode);
        Assert.Null((await StoredAsync(app, adminPid)).Client);
    }

    [PgFact]
    public async Task Leaving_by_unload_is_recorded_on_the_server_side_and_kept_when_the_last_report_arrives_late()
    {
        var (app, admin, _, callId, adminPid, _) = await SetupAsync();
        await using var _ = app;

        await PutAsync(admin, callId, adminPid, Report(1));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/calls/{callId}/leave?participantId={adminPid}&via=unload", null)).StatusCode);
        // 关页面时遥测比 beacon 晚到：离开之后照样收，服务器记的离开不被盖掉
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(admin, callId, adminPid, Report(1, "unload"))).StatusCode);

        var doc = await StoredAsync(app, adminPid);
        Assert.Equal(("left", "unload"), (doc.Server!.Reason, doc.Server.Via));
        Assert.Equal("unload", doc.Client!.Leave);
        Assert.NotNull(doc.ReportedAt);
    }

    [PgFact]
    public async Task Rejoining_marks_the_old_row_replaced_and_the_sweeper_marks_timeouts()
    {
        var (app, _, bob, callId, adminPid, bobPid) = await SetupAsync();
        await using var _ = app;

        // 重连：新的一行带整通的累计，旧的一行留着顶掉之前的那份
        await PutAsync(bob, callId, bobPid, Report(1));
        var rejoined = await (await bob.PostAsync($"/api/calls/{callId}/join?replacing={bobPid}", null)).ReadAsync<JoinResponse>();
        await PutAsync(bob, callId, rejoined.ParticipantId, Report(2));
        var old = await StoredAsync(app, bobPid);
        Assert.Equal(("replaced", (string?)null), (old.Server!.Reason, old.Server.Via));
        Assert.Equal(1, old.Client!.Rebuilds);
        Assert.Equal(2, (await StoredAsync(app, rejoined.ParticipantId)).Client!.Rebuilds);

        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<CallService>().SweepAsync(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1), default);
        Assert.Equal("timeout", (await StoredAsync(app, adminPid)).Server!.Reason);
        Assert.Equal("timeout", (await StoredAsync(app, rejoined.ParticipantId)).Server!.Reason);
        // 旧行已经记过 replaced，不再改
        Assert.Equal("replaced", (await StoredAsync(app, bobPid)).Server!.Reason);
    }
}
