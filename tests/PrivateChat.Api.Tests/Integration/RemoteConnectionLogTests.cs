using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrivateChat.Api.Features.Remote;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests.Integration;

/// <summary>
/// 连接记录（device_connection_events）：被控端补报（只认设备令牌）、只有管理员能看（新的在前、limit）、
/// 每台设备最新 1000 条 / 30 天、服务器在 /hubs/agent 上自己记的上线下线、跟着设备删。对真实数据库跑。
/// </summary>
public partial class RemoteTelemetryTests
{
    private const string ConnectionLogUrl = "/api/remote/agent/connection-log";
    private static string ConnectionsUrl(Guid deviceId, int? limit = null)
        => $"/api/telemetry/devices/{deviceId}/connections" + (limit is { } l ? $"?limit={l}" : "");

    private static Task<HttpResponseMessage> PutConnectionLogAsync(HttpClient c, params AgentConnectionEvent[] events)
        => c.PutAsJsonAsync(ConnectionLogUrl, new AgentConnectionLogReport(events), ApiFactory.Json);

    private static async Task<DeviceConnectionLogDto> ConnectionsAsync(HttpClient c, Guid deviceId, int? limit = null)
        => await (await c.GetAsync(ConnectionsUrl(deviceId, limit))).ReadAsync<DeviceConnectionLogDto>();

    private static Task<int> ConnectionCountAsync(ApiFactory app, Guid deviceId)
        => app.WithDbAsync(db => db.DeviceConnectionEvents.CountAsync(e => e.DeviceId == deviceId));

    /// <summary>hub 的上线 / 下线是连接建立、断开之后才记的：等到 done 成立。</summary>
    private static async Task<IReadOnlyList<ConnectionEventDto>> ConnectionsUntilAsync(Ctx x, Guid deviceId, Func<IReadOnlyList<ConnectionEventDto>, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var events = (await ConnectionsAsync(x.Admin, deviceId)).Events;
            if (done(events)) return events;
            if (DateTime.UtcNow > deadline) throw new Xunit.Sdk.XunitException($"等不到连接记录：现在有 {events.Count} 条（{string.Join("、", events.Select(e => $"{e.Kind}/{e.Outcome}"))}）");
            await Task.Delay(50);
        }
    }

    [PgFact]
    public async Task Connection_log_is_uploaded_only_by_the_device_and_read_only_by_the_admin_newest_first()
    {
        await using var x = await SetupAsync();
        var agent = await RegisterAsync(x, x.BobClient);
        var other = await RegisterAsync(x, x.CarolClient, name: "Carol 的电脑");
        var now = DateTimeOffset.UtcNow;
        var failed = new AgentConnectionEvent("connect", now.AddMinutes(-3), "failed", "tcp", "timeout", "TimedOut", 21_000, Transport: "bundled", Attempt: 2);
        var connected = new AgentConnectionEvent("connect", now.AddMinutes(-2), "ok", DurationMs: 900, Transport: "system", Attempt: 3);
        var dropped = new AgentConnectionEvent("disconnect", now.AddMinutes(-1), "error", Error: "reset", Code: "ConnectionReset", DurationMs: 31_000);

        // 只认设备令牌：没登录 401，浏览器登录的（主人、管理员）403，都不进库
        Assert.Empty((await ConnectionsAsync(x.Admin, agent.DeviceId)).Events);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PutConnectionLogAsync(x.App.Anonymous(), failed)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutConnectionLogAsync(x.BobClient, failed)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await PutConnectionLogAsync(x.Admin, failed)).StatusCode);
        Assert.Equal(0, await x.App.WithDbAsync(db => db.DeviceConnectionEvents.CountAsync()));
        Assert.Equal(HttpStatusCode.NoContent, (await PutConnectionLogAsync(agent.Http, failed, connected, dropped)).StatusCode);

        var log = await ConnectionsAsync(x.Admin, agent.DeviceId);
        Assert.Equal(agent.DeviceId, log.DeviceId);
        Assert.Equal(["disconnect", "connect", "connect"], log.Events.Select(e => e.Kind));
        Assert.All(log.Events, e => Assert.Equal("agent", e.Source));
        Assert.All(log.Events, e => Assert.Null(e.AgentVersion)); // 还没连过 hub、没报过版本
        Assert.All(log.Events, e => Assert.True(e.ReceivedAt >= now.AddSeconds(-5)));
        var oldest = log.Events[2];
        Assert.Equal(("failed", "tcp", "timeout", "TimedOut", 21_000, "bundled", 2),
            (oldest.Outcome, oldest.Stage, oldest.Error, oldest.Code, oldest.DurationMs, oldest.Transport, oldest.Attempt));
        Assert.True(Math.Abs((oldest.At - failed.At).TotalMilliseconds) < 1); // 被控端自己的时钟，原样存（到微秒）
        Assert.Equal(("error", "reset", "ConnectionReset", 31_000), (log.Events[0].Outcome, log.Events[0].Error, log.Events[0].Code, log.Events[0].DurationMs));
        Assert.Empty((await ConnectionsAsync(x.Admin, other.DeviceId)).Events);

        // 回应丢了、被控端再报一遍：已有的不重复存；新的一条照收，AgentVersion 是这时 devices 里的版本
        await x.App.WithDbAsync(db => db.Devices.Where(d => d.Id == agent.DeviceId).ExecuteUpdateAsync(s => s.SetProperty(d => d.AgentVersion, "0.8.20")));
        var update = new AgentConnectionEvent("update", now.AddSeconds(-30), "failed", "download", "reset", "IOException", 60_000, 5_000_000, 40_000_000);
        Assert.Equal(HttpStatusCode.NoContent, (await PutConnectionLogAsync(agent.Http, failed, connected, dropped, update)).StatusCode);
        log = await ConnectionsAsync(x.Admin, agent.DeviceId);
        Assert.Equal(["update", "disconnect", "connect", "connect"], log.Events.Select(e => e.Kind));
        var newest = log.Events[0];
        Assert.Equal(("download", 5_000_000L, 40_000_000L, "0.8.20"), (newest.Stage, newest.Bytes, newest.TotalBytes, newest.AgentVersion));
        Assert.Null(log.Events[1].AgentVersion);

        // limit：1–1000，默认 200
        Assert.Equal(["update"], (await ConnectionsAsync(x.Admin, agent.DeviceId, 1)).Events.Select(e => e.Kind));
        Assert.Single((await ConnectionsAsync(x.Admin, agent.DeviceId, 0)).Events);
        Assert.Equal(4, (await ConnectionsAsync(x.Admin, agent.DeviceId, 5000)).Events.Count);

        // 只有管理员看：主人、别的家人 403，没登录 401，设备令牌 401（/api/telemetry 不在设备令牌能用的路径里），没有这台设备 404
        var url = ConnectionsUrl(agent.DeviceId);
        Assert.Equal(HttpStatusCode.Forbidden, (await x.BobClient.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await x.CarolClient.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await x.App.Anonymous().GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.Http.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await x.Admin.GetAsync(ConnectionsUrl(Guid.NewGuid()))).StatusCode);

        // 移除（吊销）以后不能再报，之前报的管理员照样看得到
        Assert.Equal(HttpStatusCode.NoContent, (await x.BobClient.DeleteAsync($"/api/devices/{agent.DeviceId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PutConnectionLogAsync(agent.Http, update with { At = now })).StatusCode);
        Assert.Equal(4, (await ConnectionsAsync(x.Admin, agent.DeviceId)).Events.Count);
    }

    [PgFact]
    public async Task Connection_log_keeps_only_known_values_and_ignores_unknown_fields()
    {
        await using var x = await SetupAsync();
        var agent = await RegisterAsync(x, x.BobClient);
        var at = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O");
        var old = DateTimeOffset.UtcNow.AddDays(-31).ToString("O");
        var json = $$"""
            {"events":[
              {"kind":"connect","at":"{{at}}","outcome":"failed","stage":"websocket","error":"http5xx","code":"502","durationMs":-4,"transport":"quic","attempt":99999,"ip":"203.0.113.9","message":"secret"},
              {"kind":"connect","at":"{{at}}","outcome":"serverClosed"},
              {"kind":"disconnect","at":"{{at}}","outcome":"error","stage":"tcp"},
              {"kind":"connect","at":"{{at}}","outcome":"failed","error":"No route to host"},
              {"kind":"reboot","at":"{{at}}","outcome":"ok"},
              {"at":"{{at}}","outcome":"ok"},
              {"kind":"update","at":"{{old}}","outcome":"ok"},
              null
            ],"extra":1}
            """;
        Assert.Equal(HttpStatusCode.NoContent, (await agent.Http.PutAsync(ConnectionLogUrl, Json(json))).StatusCode);
        var e = Assert.Single((await ConnectionsAsync(x.Admin, agent.DeviceId)).Events);
        Assert.Equal(("connect", "failed", "websocket", "http5xx", "502"), (e.Kind, e.Outcome, e.Stage, e.Error, e.Code));
        Assert.Equal((0, (string?)null, 10_000), (e.DurationMs, e.Transport, e.Attempt));

        // 空的照收（204，什么也不存）；不是 JSON 415，JSON 不对 400
        Assert.Equal(HttpStatusCode.NoContent, (await agent.Http.PutAsync(ConnectionLogUrl, Json("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await agent.Http.PutAsync(ConnectionLogUrl, Json("{\"events\":[]}"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await agent.Http.PutAsync(ConnectionLogUrl, Json("{}", "text/plain"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.Http.PutAsync(ConnectionLogUrl, Json("{\"events\":"))).StatusCode);
        Assert.Equal(1, await ConnectionCountAsync(x.App, agent.DeviceId));
    }

    [PgFact]
    public async Task Connection_log_keeps_the_newest_1000_events_and_30_days_per_device()
    {
        await using var x = await SetupAsync();
        var agent = await RegisterAsync(x, x.BobClient);
        var other = await RegisterAsync(x, x.CarolClient, name: "Carol 的电脑");
        var now = DateTimeOffset.UtcNow;
        // 1200 条，每条差 1 秒，分 6 次报（每次 200 条，旧的在前）；Attempt 当编号用
        var all = Enumerable.Range(0, 1200).Select(i =>
            new AgentConnectionEvent("connect", now.AddSeconds(i - 1200), "failed", "tcp", "timeout", "TimedOut", 21_000, Transport: "bundled", Attempt: i)).ToList();
        foreach (var batch in all.Chunk(200))
            Assert.Equal(HttpStatusCode.NoContent, (await PutConnectionLogAsync(agent.Http, batch)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PutConnectionLogAsync(other.Http, all[0], all[1])).StatusCode);

        var kept = await x.App.WithDbAsync(db => db.DeviceConnectionEvents.Where(e => e.DeviceId == agent.DeviceId).Select(e => e.Attempt!.Value).ToListAsync());
        Assert.Equal(Enumerable.Range(200, 1000), kept.Order());
        Assert.Equal(2, await ConnectionCountAsync(x.App, other.DeviceId)); // 别的设备不受影响
        var page = await ConnectionsAsync(x.Admin, agent.DeviceId, 1000);
        Assert.Equal(Enumerable.Range(200, 1000).Reverse(), page.Events.Select(e => e.Attempt!.Value));
        Assert.Equal(200, (await ConnectionsAsync(x.Admin, agent.DeviceId)).Events.Count); // 默认 200

        // 30 天前的：下次补报时删掉（空的也删）
        await x.App.WithDbAsync(db => db.DeviceConnectionEvents.Where(e => e.DeviceId == agent.DeviceId && e.Attempt < 300)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.At, now.AddDays(-31))));
        Assert.Equal(HttpStatusCode.NoContent, (await PutConnectionLogAsync(agent.Http)).StatusCode);
        Assert.Equal(900, await ConnectionCountAsync(x.App, agent.DeviceId));

        // 每小时那一遍：不再连上来的设备，30 天前的也删掉
        await x.App.WithDbAsync(db => db.DeviceConnectionEvents.Where(e => e.DeviceId == other.DeviceId)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.At, now.AddDays(-31))));
        using (var scope = x.App.Services.CreateScope())
            Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<DeviceConnectionLogService>().PurgeAsync(now, default));
        Assert.Equal(0, await ConnectionCountAsync(x.App, other.DeviceId));
        Assert.Equal(900, await ConnectionCountAsync(x.App, agent.DeviceId));
    }

    [PgFact]
    public async Task Agent_hub_records_online_and_offline_on_the_server_even_without_uploads()
    {
        await using var x = await SetupAsync();
        var agent = await RegisterAsync(x, x.BobClient);

        // 第一个连接上线（这时还没报过版本）；第二个连接把它顶掉；第二个自己正常断开
        await using var first = await OnlineAsync(x, agent);
        await ConnectionsUntilAsync(x, agent.DeviceId, events => events.Count == 1);
        await using (var second = await OnlineAsync(x, agent))
            await ConnectionsUntilAsync(x, agent.DeviceId, events => events.Count == 3);
        var events = await ConnectionsUntilAsync(x, agent.DeviceId, events => events.Count == 4);

        Assert.All(events, e => Assert.Equal("server", e.Source));
        Assert.Equal(events.OrderByDescending(e => e.At).Select(e => e.At), events.Select(e => e.At)); // 新的在前
        Assert.Equal(("offline", "closed"), (events[0].Kind, events[0].Outcome));
        var online = events.Where(e => e.Kind == "online").OrderBy(e => e.At).ToList();
        Assert.Equal(2, online.Count);
        Assert.All(online, e => Assert.Equal("ok", e.Outcome));
        Assert.All(online, e => Assert.Null(e.DurationMs));
        Assert.Equal([null, "0.8.6"], online.Select(e => e.AgentVersion));
        var offline = events.Where(e => e.Kind == "offline").ToList();
        Assert.Equal(["closed", "replaced"], offline.Select(e => e.Outcome).Order());
        Assert.All(offline, e => Assert.True(e.DurationMs is >= 0));
        Assert.All(offline, e => Assert.Null(e.Code));
        Assert.All(offline, e => Assert.Equal("0.8.6", e.AgentVersion));
        Assert.All(events, e => Assert.Equal(e.At, e.ReceivedAt));
        // 传输方式：测试里的 hub 客户端只用长轮询
        Assert.All(events, e => Assert.Equal("LongPolling", e.Transport));
    }

    [PgFact]
    public async Task Connection_events_are_deleted_with_the_device()
    {
        await using var x = await SetupAsync();
        var agent = await RegisterAsync(x, x.BobClient);
        var other = await RegisterAsync(x, x.CarolClient, name: "Carol 的电脑");
        var e = new AgentConnectionEvent("connect", DateTimeOffset.UtcNow.AddMinutes(-1), "ok");
        Assert.Equal(HttpStatusCode.NoContent, (await PutConnectionLogAsync(agent.Http, e)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PutConnectionLogAsync(other.Http, e)).StatusCode);

        await x.App.WithDbAsync(db => db.Devices.Where(d => d.Id == agent.DeviceId).ExecuteDeleteAsync());
        Assert.Equal([other.DeviceId], await x.App.WithDbAsync(db => db.DeviceConnectionEvents.Select(c => c.DeviceId).ToListAsync()));
        Assert.Equal(HttpStatusCode.NotFound, (await x.Admin.GetAsync(ConnectionsUrl(agent.DeviceId))).StatusCode);
    }
}

/// <summary>连接记录的清理、下线原因的分类：纯函数，不要数据库。</summary>
public class ConnectionLogSanitizerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static AgentConnectionEvent Connect(string outcome = "failed") =>
        new("connect", Now.AddMinutes(-1), outcome, "tcp", "timeout", "TimedOut", 21_000, null, null, "bundled", 1);

    private static List<AgentConnectionEvent> Clean(params AgentConnectionEvent?[] events) =>
        TelemetrySanitizer.ConnectionLog(new AgentConnectionLogReport(events!), Now);

    [Fact]
    public void Merged_failures_keep_their_count_and_last_time()
    {
        var merged = Connect() with { Count = 37, LastAt = Now.AddSeconds(-5) };
        var clean = Assert.Single(Clean(merged));
        Assert.Equal(37, clean.Count);
        Assert.Equal(Now.AddSeconds(-5), clean.LastAt);
        // 不到 2 次的当单独一次；最后一次比第一次早、或者在一天以后的，时间当空；次数夹到上限
        Assert.Equal((null, null), Clean(Connect() with { Count = 1, LastAt = Now }).Select(e => (e.Count, e.LastAt)).Single());
        Assert.Null(Clean(Connect() with { Count = 3, LastAt = Now.AddHours(-1) }).Single().LastAt);
        Assert.Null(Clean(Connect() with { Count = 3, LastAt = Now.AddDays(2) }).Single().LastAt);
        Assert.Equal(1_000_000, Clean(Connect() with { Count = int.MaxValue }).Single().Count);
    }

    [Fact]
    public void Known_events_are_kept_as_they_are_in_order()
    {
        var events = new[]
        {
            Connect(),
            new AgentConnectionEvent("connect", Now.AddSeconds(-50), "ok", "handshake", DurationMs: 800, Transport: "system", Attempt: 0),
            new AgentConnectionEvent("disconnect", Now.AddSeconds(-20), "serverClosed", DurationMs: 30_000),
            new AgentConnectionEvent("disconnect", Now.AddSeconds(-19), "local"),
            new AgentConnectionEvent("update", Now.AddSeconds(-10), "cancelled", "verify", "cancelled", "OperationCanceledException", 5, 10, 20),
            new AgentConnectionEvent("update", new DateTimeOffset(2026, 12, 5, 19, 59, 0, TimeSpan.FromHours(8)), "ok", "manifest"),
        };
        var clean = Clean(events);
        Assert.Equal(events.Length, clean.Count);
        Assert.Equal(events[..5], clean[..5]);
        Assert.Equal(TimeSpan.Zero, clean[5].At.Offset); // 换成 UTC
        Assert.Equal(events[5].At, clean[5].At);
    }

    [Fact]
    public void Events_outside_the_contract_are_dropped()
    {
        var ok = Connect();
        Assert.Empty(Clean(
            null,
            ok with { Kind = null! }, ok with { Kind = "reboot" }, ok with { Kind = "Connect" },
            ok with { Outcome = null! }, ok with { Outcome = "serverClosed" }, ok with { Outcome = "cancelled" },
            ok with { Stage = "manifest" }, ok with { Stage = "tcp handshake" },
            new AgentConnectionEvent("disconnect", ok.At, "error", Stage: "tcp"),
            new AgentConnectionEvent("update", ok.At, "ok", "dns"),
            ok with { Error = "Connection refused (203.0.113.9:443)" }, ok with { Error = "TIMEOUT" },
            ok with { At = default }, ok with { At = Now.AddDays(-30).AddSeconds(-1) }, ok with { At = Now.AddDays(1).AddSeconds(1) }));
        Assert.Equal(2, Clean(ok with { At = Now.AddDays(-29) }, ok with { At = Now.AddHours(23) }).Count);
        Assert.Empty(TelemetrySanitizer.ConnectionLog(JsonSerializer.Deserialize<AgentConnectionLogReport>("{}")!, Now));
        Assert.Empty(TelemetrySanitizer.ConnectionLog(JsonSerializer.Deserialize<AgentConnectionLogReport>("""{"Events":[{"Outcome":"ok"}]}""")!, Now));
    }

    [Fact]
    public void Codes_transports_and_numbers_are_cleaned()
    {
        var ok = Connect();
        Assert.Equal(["TimedOut", "10060", "System.Net.Sockets.SocketException", "http_502-x", null, null, null, null, null],
            Clean(ok, ok with { Code = "10060" }, ok with { Code = "System.Net.Sockets.SocketException" }, ok with { Code = "http_502-x" },
                ok with { Code = new string('a', 41) }, ok with { Code = "bad code" }, ok with { Code = "a\nb" }, ok with { Code = "" }, ok with { Code = "超时" })
            .Select(e => e.Code));
        Assert.Equal(["bundled", "system", null, null],
            Clean(ok, ok with { Transport = "system" }, ok with { Transport = "BUNDLED" }, ok with { Transport = "quic" }).Select(e => e.Transport));

        var low = Assert.Single(Clean(ok with { DurationMs = -5, Bytes = -1, TotalBytes = -2, Attempt = -3 }));
        Assert.Equal((0, 0L, 0L, 0), (low.DurationMs, low.Bytes, low.TotalBytes, low.Attempt));
        var high = Assert.Single(Clean(ok with { DurationMs = int.MaxValue, Bytes = long.MaxValue, TotalBytes = 3L << 30, Attempt = 20_000 }));
        Assert.Equal((604_800_000, 2L << 30, 2L << 30, 10_000), (high.DurationMs, high.Bytes, high.TotalBytes, high.Attempt));
        var none = Assert.Single(Clean(new AgentConnectionEvent("disconnect", ok.At, "error")));
        Assert.Equal(((int?)null, (long?)null, (long?)null, (int?)null), (none.DurationMs, none.Bytes, none.TotalBytes, none.Attempt));
    }

    [Fact]
    public void More_than_200_events_keep_the_newest_200()
    {
        var events = Enumerable.Range(0, 250).Select(i => Connect() with { At = Now.AddSeconds(i - 250), Attempt = i }).ToArray();
        var clean = Clean(events);
        Assert.Equal(TelemetrySanitizer.MaxConnectionEvents, clean.Count);
        Assert.Equal(Enumerable.Range(50, 200), clean.Select(e => e.Attempt!.Value));
    }

    [Fact]
    public void Offline_reasons_follow_what_signalr_passes_to_OnDisconnectedAsync()
    {
        // 正常关闭（含被控端发了关闭消息、TCP 断了但传输层吞掉的）：没有异常
        Assert.Equal("closed", DeviceConnectionLogService.OfflineOutcome(null));
        // 同一台设备的新连接把这个顶掉了（AgentHub 把旧连接 Abort）
        Assert.Equal("replaced", DeviceConnectionLogService.OfflineOutcome(null, current: false));
        // ClientTimeoutInterval 到了：SignalR（HubConnectionContext.CheckClientTimeout）给的就是这个
        var clientTimeout = new OperationCanceledException("Client hasn't sent a message/ping within the configured ClientTimeoutInterval.");
        Assert.Equal("timeout", DeviceConnectionLogService.OfflineOutcome(clientTimeout));
        Assert.Equal("timeout", DeviceConnectionLogService.OfflineOutcome(clientTimeout, current: false));
        Assert.Equal("timeout", DeviceConnectionLogService.OfflineOutcome(new TimeoutException()));
        Assert.Equal("timeout", DeviceConnectionLogService.OfflineOutcome(new IOException("read failed", new TimeoutException())));
        Assert.Equal("timeout", DeviceConnectionLogService.OfflineOutcome(new AggregateException(new IOException("x"), new TimeoutException())));
        Assert.Equal("timeout", DeviceConnectionLogService.OfflineOutcome(new WebSocketException(WebSocketError.Faulted,
            "The WebSocket didn't receive a Pong frame in response to a Ping frame within the configured KeepAliveTimeout.")));
        Assert.Equal("timeout", DeviceConnectionLogService.OfflineOutcome(new IOException("The operation has timed out.")));
        // 别的出错
        Assert.Equal("error", DeviceConnectionLogService.OfflineOutcome(new WebSocketException(WebSocketError.InvalidState)));
        Assert.Equal("error", DeviceConnectionLogService.OfflineOutcome(new InvalidDataException("Connection terminated while reading a message.")));
        Assert.Equal("error", DeviceConnectionLogService.OfflineOutcome(new HubException("Connection closed with an error.")));
    }

    private sealed class Boom<T> : Exception;

    [Fact]
    public void Offline_code_is_the_exception_type_name()
    {
        Assert.Null(DeviceConnectionLogService.CodeOf(null));
        Assert.Equal("OperationCanceledException", DeviceConnectionLogService.CodeOf(new OperationCanceledException("whatever")));
        Assert.Equal("WebSocketException", DeviceConnectionLogService.CodeOf(new WebSocketException()));
        Assert.Equal("Boom", DeviceConnectionLogService.CodeOf(new Boom<int>()));
    }
}
