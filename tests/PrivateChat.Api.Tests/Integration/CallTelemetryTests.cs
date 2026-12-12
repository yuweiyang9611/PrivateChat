using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Calls;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Features.Chat;
using PrivateChat.Api.Features.Notifications;
using PrivateChat.Contracts.Calls;
using PrivateChat.Contracts.Remote;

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

    // ---------------------------------------------------------------- 第二批：新字段往返、保留期、管理员接口、来电推送结果、客厅

    private static CallTelemetryReport Rich(int rebuilds, string? leave = null) => Report(rebuilds, leave) with
    {
        Env = new CallTelemetryEnv("Chrome 131", "Android", "202612121030", true),
        Startup = new CallStartupTelemetry("dialog", 250, 120, 480, 900, 950, 1100, 1180, 1400, null),
        Path = new CallPathTelemetry(new CallCandidateTelemetry("relay", "udp", "tls"), new CallCandidateTelemetry("srflx", "udp", null),
            new TelemetryStat(60, 80, 40, 50, 75, 120, 300), new CallDisconnectTelemetry(1, 1, 0, 1800)),
        Audio = new CallAudioTelemetry(118, new TelemetryStat(59, 4, 0, 0, 2, 12, 80), new TelemetryStat(59, 9, 0, 0, 5, 30, 200), null, 14, 1, 2400, 2400),
        Page = new CallPageTelemetry(0, 0, 0, 0, 0, 10_400),
    };

    private static Task<HttpResponseMessage> DiagnosticsAsync(HttpClient c, int? limit = null)
        => c.GetAsync(limit is { } n ? $"/api/telemetry/calls?limit={n}" : "/api/telemetry/calls");

    private static async Task EventuallyAsync(Func<Task<bool>> condition, string what, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"等不到：{what}");
            await Task.Delay(25);
        }
    }

    [PgFact]
    public async Task New_blocks_round_trip_and_the_admin_endpoint_folds_rejoins_into_one_device()
    {
        var (app, admin, bob, callId, adminPid, bobPid) = await SetupAsync();
        await using var _ = app;

        // 新字段原样存进去；不认得的离开方式当空、新加的三个认得
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(bob, callId, bobPid, Rich(1))).StatusCode);
        var stored = (await StoredAsync(app, bobPid)).Client!;
        Assert.Equal(("relay", "tls", 12d, 1400), (stored.Path!.Pub!.LocalType, stored.Path.Pub.RelayProtocol, stored.Audio!.LossPermille!.P90, stored.Startup!.FirstAudioPlayingMs));
        Assert.Null(stored.Audio.JitterBufferMs);
        Assert.Null(stored.Video);

        // 重连：新的一行带整通的累计
        var rejoined = await (await bob.PostAsync($"/api/calls/{callId}/join?replacing={bobPid}", null)).ReadAsync<JoinResponse>();
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(bob, callId, rejoined.ParticipantId, Rich(2, "update"))).StatusCode);
        await bob.PostAsync($"/api/calls/{callId}/leave?participantId={rejoined.ParticipantId}&via=unload", null);

        // 响铃推送在后台统计。没有订阅也要区分“零台设备”和“还没收到统计”。
        await EventuallyAsync(async () => await app.WithDbAsync(db => db.CallSessions.AnyAsync(c => c.Id == callId && c.Diagnostics != null)), "无订阅时的来电推送结果");
        var list = await (await DiagnosticsAsync(admin)).ReadAsync<CallTelemetryListDto>();
        var call = Assert.Single(list.Calls);
        Assert.Equal((callId, CallType.Audio, false, CallEndReason.Completed), (call.Id, call.Type, call.IsRoom, call.EndReason));
        Assert.NotNull(call.DurationSeconds);
        Assert.Equal("admin", call.StartedBy.DisplayName);
        Assert.NotNull(call.RingPush);
        Assert.Equal((1, 0, 0, 0, 0), (call.RingPush.Users, call.RingPush.Devices, call.RingPush.Sent, call.RingPush.Gone, call.RingPush.Failed));
        Assert.Equal(2, call.Devices.Count);
        var bobs = call.Devices.Single(d => d.User.Id != call.StartedBy.Id);
        Assert.Equal("bob", bobs.User.DisplayName);
        Assert.Equal([bobPid, rejoined.ParticipantId], bobs.ParticipantIds);
        Assert.Equal((2, "update"), (bobs.Client!.Rebuilds, bobs.Client.Leave));
        Assert.Equal([(bobPid, "replaced", (string?)null), (rejoined.ParticipantId, "left", "unload")], bobs.Leaves.Select(l => (l.ParticipantId, l.Reason, l.Via)));
        var admins = call.Devices.Single(d => d.User.Id == call.StartedBy.Id);
        Assert.Equal([adminPid], admins.ParticipantIds);
        Assert.Null(admins.Client);

        // 不给邮箱
        var raw = await (await DiagnosticsAsync(admin)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("@example.com", raw);
    }

    [PgFact]
    public async Task Only_admins_can_read_call_diagnostics_and_device_tokens_cannot()
    {
        var (app, admin, bob, _, _, _) = await SetupAsync();
        await using var _ = app;

        Assert.Equal(HttpStatusCode.OK, (await DiagnosticsAsync(admin)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await DiagnosticsAsync(bob)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DiagnosticsAsync(app.Anonymous())).StatusCode);

        // 管理员自己电脑上的设备令牌（带着管理员的角色）也不行
        var anon = app.Anonymous();
        var code = await (await anon.PostJsonAsync("/api/auth/device/code", new { name = "管理员的电脑", platform = "windows" })).ReadAsync<DeviceCodeResponse>();
        await (await admin.PostJsonAsync("/api/auth/device/confirm", new { code = code.Code })).ReadAsync<DeviceConfirmResponse>();
        var poll = await (await anon.GetAsync($"/api/auth/device/poll?code={code.Code}&pollToken={code.PollToken}")).ReadAsync<DevicePollResponse>();
        var device = app.Anonymous();
        device.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", poll.DeviceToken);
        Assert.Contains((await DiagnosticsAsync(device)).StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden });
    }

    [PgFact]
    public async Task Diagnostics_list_the_newest_calls_first_within_the_limit()
    {
        var (app, admin, _, firstCall, _, _) = await SetupAsync();
        await using var _ = app;
        // 再打两通（上一通要先结束：一个会话同时只有一通）
        await admin.PostAsync($"/api/calls/{firstCall}/end", null);
        var conv = await app.WithDbAsync(db => db.CallSessions.Where(c => c.Id == firstCall).Select(c => c.ConversationId!.Value).FirstAsync());
        var second = await (await admin.PostJsonAsync("/api/calls", new StartCallRequest(conv, CallType.Video))).ReadAsync<CallDto>();
        await admin.PostAsync($"/api/calls/{second.Id}/end", null);
        var third = await (await admin.PostJsonAsync("/api/calls", new StartCallRequest(conv, CallType.Audio))).ReadAsync<CallDto>();

        Assert.Equal([third.Id, second.Id, firstCall], (await (await DiagnosticsAsync(admin)).ReadAsync<CallTelemetryListDto>()).Calls.Select(c => c.Id));
        Assert.Equal([third.Id], (await (await DiagnosticsAsync(admin, 1)).ReadAsync<CallTelemetryListDto>()).Calls.Select(c => c.Id));
        Assert.Single((await (await DiagnosticsAsync(admin, 0)).ReadAsync<CallTelemetryListDto>()).Calls);
        Assert.Equal(3, (await (await DiagnosticsAsync(admin, 1000)).ReadAsync<CallTelemetryListDto>()).Calls.Count);
        // 没接通、还在响铃：没有时长
        Assert.Null((await (await DiagnosticsAsync(admin, 1)).ReadAsync<CallTelemetryListDto>()).Calls[0].DurationSeconds);
    }

    [PgFact]
    public async Task Telemetry_older_than_90_days_is_cleared_but_the_call_record_stays()
    {
        var (app, _, bob, callId, adminPid, bobPid) = await SetupAsync();
        await using var _ = app;
        await PutAsync(bob, callId, bobPid, Rich(1));
        await EventuallyAsync(async () => await app.WithDbAsync(db => db.CallSessions.AnyAsync(c => c.Id == callId && c.Diagnostics != null)), "来电推送结果");
        await app.WithDbAsync(db => db.CallSessions.Where(c => c.Id == callId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.StartedAt, DateTimeOffset.UtcNow.AddDays(-91))));
        await app.WithDbAsync(db => db.CallParticipants.Where(p => p.Id == bobPid)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.JoinedAt, DateTimeOffset.UtcNow.AddDays(-91))));
        await app.WithDbAsync(async db =>
        {
            db.CallParticipantArchive.AddRange(
                new CallParticipantArchive { Id = Guid.NewGuid(), CallId = callId, UserId = Guid.NewGuid(), JoinedAt = DateTimeOffset.UtcNow.AddDays(-91), Telemetry = "{}" },
                new CallParticipantArchive { Id = Guid.NewGuid(), CallId = callId, UserId = Guid.NewGuid(), JoinedAt = DateTimeOffset.UtcNow.AddDays(-89), Telemetry = "{}" });
            await db.SaveChangesAsync();
        });
        await app.WithDbAsync(async db => await db.CallParticipants.Where(p => p.Id == adminPid)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Telemetry, CallTelemetryStore.WithServerLeave(null, "left", null, DateTimeOffset.UtcNow))));

        using (var scope = app.Services.CreateScope())
        {
            var (cleared, archived) = await scope.ServiceProvider.GetRequiredService<CallService>().PurgeTelemetryAsync(DateTimeOffset.UtcNow, default);
            Assert.Equal((1, 1), (cleared, archived));
        }
        var rows = await app.WithDbAsync(db => db.CallParticipants.AsNoTracking().Where(p => p.CallId == callId).ToListAsync());
        Assert.Equal(2, rows.Count);
        Assert.Null(rows.Single(p => p.Id == bobPid).Telemetry);
        Assert.NotNull(rows.Single(p => p.Id == adminPid).Telemetry);
        Assert.Equal(1, await app.WithDbAsync(db => db.CallParticipantArchive.CountAsync()));
        Assert.Null(await app.WithDbAsync(db => db.CallSessions.Select(c => c.Diagnostics).SingleAsync()));
    }

    [PgFact]
    public async Task Ring_push_results_are_recorded_on_the_call_without_the_endpoint()
    {
        var app = new ApiFactory();
        await using var _ = app;
        var admin = await app.LoginAsync("admin@example.com");
        var bobUser = await app.AddUserAsync("bob", UserRole.Member);
        var endpoint = await app.AddPushSubscriptionAsync(bobUser.Id, "bob-phone");
        await app.AddPushSubscriptionAsync(bobUser.Id, "bob-laptop");
        var conv = (await (await admin.PostJsonAsync("/api/conversations", new { type = ConversationType.Direct, memberIds = new[] { bobUser.Id } })).ReadAsync<ConversationDto>()).Id;
        var call = await (await admin.PostJsonAsync("/api/calls", new StartCallRequest(conv, CallType.Audio))).ReadAsync<CallDto>();

        await EventuallyAsync(async () => await app.WithDbAsync(db => db.CallSessions.AnyAsync(c => c.Id == call.Id && c.Diagnostics != null)), "来电推送结果");
        var raw = await app.WithDbAsync(async db => (await db.CallSessions.AsNoTracking().FirstAsync(c => c.Id == call.Id)).Diagnostics!);
        Assert.DoesNotContain(endpoint, raw);
        Assert.DoesNotContain("example.test", raw);
        var ring = CallDiagnosticsStore.Read(raw).RingPush!;
        Assert.Equal((1, 2, 2, 0, 0), (ring.Users, ring.Devices, ring.Sent, ring.Gone, ring.Failed));
        Assert.Equal(new PushServiceCounts(0, 0, 0, 0, 2), ring.Services);
        Assert.True(ring.Ms >= 0);

        var listed = (await (await DiagnosticsAsync(admin)).ReadAsync<CallTelemetryListDto>()).Calls.Single();
        Assert.Equal(ring, listed.RingPush);
    }

    [PgFact]
    public async Task Living_room_telemetry_survives_pruning_while_a_device_gone_for_over_an_hour_still_cannot_come_back()
    {
        var app = new ApiFactory();
        await using var _ = app;
        var admin = await app.LoginAsync("admin@example.com");
        await app.AddUserAsync("bob", UserRole.Member);
        var bob = await app.LoginAsync("bob");
        var room = (await (await bob.GetAsync("/api/calls/rooms")).ReadAsync<List<CallDto>>()).Single();

        // bob 进出客厅两次：第一次网页报过遥测，第二次（另一台设备）网页没报、只有服务器记的离开；另有一行旧数据什么遥测都没有
        var first = await (await bob.PostAsync($"/api/calls/{room.Id}/join", null)).ReadAsync<JoinResponse>();
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(bob, room.Id, first.ParticipantId, Rich(1, "hangup") with { Startup = Rich(1).Startup! with { Entry = "room" } })).StatusCode);
        await bob.PostAsync($"/api/calls/{room.Id}/leave?participantId={first.ParticipantId}", null);
        var second = await (await bob.PostAsync($"/api/calls/{room.Id}/join", null)).ReadAsync<JoinResponse>();
        await bob.PostAsync($"/api/calls/{room.Id}/leave?participantId={second.ParticipantId}", null);
        var bare = Guid.NewGuid();
        await app.WithDbAsync(async db =>
        {
            db.CallParticipants.Add(new CallParticipant { Id = bare, CallId = room.Id, UserId = second.Call.StartedBy, JoinedAt = DateTimeOffset.UtcNow.AddHours(-3), LeftAt = DateTimeOffset.UtcNow.AddHours(-3) });
            await db.SaveChangesAsync();
        });
        await app.WithDbAsync(db => db.CallParticipants.Where(p => p.CallId == room.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.LeftAt, DateTimeOffset.UtcNow.AddHours(-2))));

        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<CallService>().SweepAsync(DateTimeOffset.UtcNow, default);

        // 行照旧删掉（客厅的规则一点不变），带遥测的搬进了归档，什么都没有的那行不搬
        Assert.Empty(await app.WithDbAsync(db => db.CallParticipants.Where(p => p.CallId == room.Id).ToListAsync()));
        var archived = await app.WithDbAsync(db => db.CallParticipantArchive.AsNoTracking().OrderBy(a => a.JoinedAt).ToListAsync());
        Assert.Equal([first.ParticipantId, second.ParticipantId], archived.Select(a => a.Id));
        Assert.All(archived, a => Assert.Equal(room.Id, a.CallId));
        Assert.Equal("left", CallTelemetryStore.Read(archived[0].Telemetry).Server!.Reason);
        Assert.Equal(1, CallTelemetryStore.Read(archived[0].Telemetry).Client!.Rebuilds);
        Assert.Null(CallTelemetryStore.Read(archived[1].Telemetry).Client);

        // 睡了一个多小时的设备带着旧身份回来：照样 410，不是"在别的设备上"
        var back = await bob.PostAsync($"/api/calls/{room.Id}/join?replacing={first.ParticipantId}", null);
        Assert.Equal(HttpStatusCode.Gone, back.StatusCode);
        Assert.DoesNotContain(CallService.ReplacedDetail, await back.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Gone, (await bob.PostAsync($"/api/calls/{room.Id}/heartbeat?participantId={first.ParticipantId}", null)).StatusCode);
        Assert.Empty((await (await bob.GetAsync("/api/calls/rooms")).ReadAsync<List<CallDto>>()).Single().Participants);

        // 再清一遍不会重复搬
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<CallService>().SweepAsync(DateTimeOffset.UtcNow, default);
        Assert.Equal(2, await app.WithDbAsync(db => db.CallParticipantArchive.CountAsync()));

        // 管理员照样看得到这两次进出（各算一台，新的在前）
        var listed = (await (await DiagnosticsAsync(admin)).ReadAsync<CallTelemetryListDto>()).Calls.Single(c => c.IsRoom);
        Assert.Equal([second.ParticipantId, first.ParticipantId], listed.Devices.Select(d => d.ParticipantIds.Single()));
        var device = listed.Devices[1];
        Assert.Equal(("room", "bob"), (device.Client!.Startup!.Entry, device.User.DisplayName));
        Assert.Null(listed.DurationSeconds);
    }
}
