using System.Net;
using System.Text;
using System.Text.Json;
using PrivateChat.Agent;
using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;
using PrivateChat.Agent.Telemetry;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

// 和开关测试在同一个测试类，避免并行修改进程环境变量。
public partial class SessionTelemetryTests
{
    private sealed class Finals : TimeProvider, IDisposable
    {
        private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
        public string Path => global::System.IO.Path.Combine(_dir.FullName, SessionFinalJournal.FileName);
        public SessionFinalJournal Open() => new(_dir.FullName, this);
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
        public readonly Guid Device = Guid.NewGuid();
        public const string Url = "https://private.example.test/Agent";
        public string Token => Convert.ToBase64String(Encoding.ASCII.GetBytes($"{Device:N}.{Guid.NewGuid():N}.123")).TrimEnd('=')
            .Replace('+', '-').Replace('/', '_') + ".secret";
        public SessionFinalTarget Target => SessionFinalTarget.Create(Device, Url, Token)!;
        public AgentSessionTelemetry Report => new SessionTelemetry("0.8.23").Build(true);

        public async Task<List<(Guid Session, AgentSessionTelemetry Report)>> Flush(SessionFinalTarget? target = null)
        {
            var delivered = new List<(Guid, AgentSessionTelemetry)>();
            await Open().DrainAsync(target ?? Target, (id, report, _) =>
            {
                delivered.Add((id, report));
                return Task.FromResult(true);
            }, CancellationToken.None);
            return delivered;
        }

        public void Dispose() => _dir.Delete(recursive: true);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("service")]
    public async Task Reopened_final_uses_only_original_device_and_site_and_contains_no_free_text(string mode)
    {
        using var f = new Finals();
        var id = Guid.NewGuid();
        var token = f.Token;
        var secret = $"Bearer {token} C:\\Users\\Alice\\secrets.txt https://private.example.test/ 192.0.2.7";
        var target = SessionFinalTarget.Create(f.Device, Finals.Url, token)!;
        var secure = new SecureDesktopSummary(4, 3, 2, 1, true, true);
        var report = f.Report with
        {
            Encoder = secret + "（硬件）", Capture = "桌面复制（" + secret + "）", Errors = ["数据通道断开：" + secret], LineProblems = [secret],
            Secure = secure, RelayRate = new(4, 7), VideoSeconds = 123,
            Desktop = new(PauseReasons: ["SignIn", secret], UnknownCauses: [secret], LastCaptureProblem: secret, InputDroppedCount: 5),
            Connection = new(mode, "managed", Kex: "X25519MLKEM768", WsCloses: [secret, "closed:1001"]),
            PublisherAttempts = [new(1, "failed", secret, 10, null, null, null, null, secret, "relay", "publish", secret)],
        };
        f.Open().Save(target, id, report);
        var text = File.ReadAllText(f.Path);
        foreach (var sensitive in new[] { token, "secret", "Alice", "private.example.test", "192.0.2.7", "Bearer" })
            Assert.DoesNotContain(sensitive, text);
        Assert.Null(SessionFinalTarget.Create(Guid.NewGuid(), Finals.Url, token));
        Assert.Null(SessionFinalTarget.Create(f.Device, Finals.Url, "invalid"));
        Assert.Empty(await f.Flush(target with { Device = Guid.NewGuid() }));
        foreach (var url in new[] { "http://private.example.test/Agent", Finals.Url + "2", "https://private.example.test/agent", "https://private.example.test:8443/Agent" })
            Assert.Empty(await f.Flush(SessionFinalTarget.Create(f.Device, url, token)!));
        var rotated = SessionFinalTarget.Create(f.Device, "https://PRIVATE.example.test:443/Agent/", f.Token);
        Assert.Equal(target, rotated);
        var (session, sent) = Assert.Single(await f.Flush(rotated));
        Assert.Equal(id, session);
        Assert.True(sent.Final);
        Assert.Equal(123, sent.VideoSeconds);
        Assert.Equal("数据通道断开", Assert.Single(sent.Errors));
        Assert.Equal(secure, sent.Secure);
        Assert.Equal(7, sent.RelayRate!.IdleHolds);
        Assert.Equal(5, sent.Desktop!.InputDroppedCount);
        Assert.Equal("SignIn", Assert.Single(sent.Desktop.PauseReasons!));
        Assert.Equal(mode, sent.Connection!.AgentMode);
        Assert.Equal("closed:1001", Assert.Single(sent.Connection.WsCloses!));
        Assert.Equal("publish", Assert.Single(sent.PublisherAttempts!).FailureStage);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(sent));
        Assert.False(File.Exists(f.Path));
        Assert.Empty(await f.Flush());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(-1, true)]
    [InlineData(408, true)]
    [InlineData(425, true)]
    [InlineData(429, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(405, false)]
    [InlineData(409, false)]
    [InlineData(410, false)]
    [InlineData(413, false)]
    public async Task Final_retries_only_transient_failures(int status, bool keep)
    {
        using var f = new Finals();
        var id = Guid.NewGuid();
        f.Open().Save(f.Target, id, f.Report);
        var tried = 0;
        await f.Open().DrainAsync(f.Target, (_, _, _) =>
        {
            tried++;
            return status switch
            {
                0 => throw new HttpRequestException(),
                -1 => throw new TaskCanceledException(),
                404 or 405 or 409 => Task.FromResult(false),
                _ => throw new ServerException((HttpStatusCode)status, "private body"),
            };
        }, CancellationToken.None);
        Assert.Equal(1, tried);
        Assert.Equal(keep, File.Exists(f.Path));
        if (keep) Assert.Equal(id, Assert.Single(await f.Flush()).Session);
        Assert.Empty(await f.Flush());
    }

    [Fact]
    public async Task Final_send_excludes_other_drains_but_never_holds_writer_or_acknowledges_a_replacement()
    {
        using var f = new Finals();
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        f.Open().Save(f.Target, id, f.Report);
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sending = f.Open().DrainAsync(f.Target, (_, _, _) => response.Task, CancellationToken.None);
        try
        {
            Assert.False(sending.IsCompleted);
            f.Open().Save(f.Target, id, f.Report with { VideoSeconds = 42 });
            f.Open().Save(f.Target, other, f.Report);
            Assert.Empty(await f.Flush());
        }
        finally { response.TrySetResult(true); }
        await sending;
        Assert.Collection(await f.Flush(),
            first => { Assert.Equal(id, first.Session); Assert.Equal(42, first.Report.VideoSeconds); },
            second => Assert.Equal(other, second.Session));
    }

    [Fact]
    public async Task Final_is_written_once_even_when_cancelled_checkpoint_is_still_waiting_on_network()
    {
        using var f = new Finals();
        using var stop = new CancellationTokenSource();
        var response = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = Guid.NewGuid();
        var writes = 0;
        var reporter = new SessionTelemetryReporter((_, _, _) => response.Task, id, new SessionTelemetry("0.8.23"),
            (t, final) => t.Build(final), (session, report) =>
            {
                Interlocked.Increment(ref writes);
                f.Open().Save(f.Target, session, report);
            }, stop.Token);
        var checkpoint = reporter.ReportCheckpointAsync(stop.Token);
        await stop.CancelAsync();
        try
        {
            var final = reporter.ReportFinalAsync();
            Assert.Same(final, reporter.ReportFinalAsync());
            await final.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(checkpoint.IsCompleted);
            Assert.Equal(1, writes);
            Assert.Equal(id, Assert.Single(await f.Flush()).Session);
        }
        finally
        {
            response.SetResult(true);
            await checkpoint;
        }
    }

    [Fact]
    public async Task Rejected_checkpoint_prevents_persisting_the_final()
    {
        var writes = 0;
        var reporter = new SessionTelemetryReporter((_, _, _) => Task.FromResult(false), Guid.NewGuid(),
            new SessionTelemetry("0.8.23"), (t, final) => t.Build(final), (_, _) => writes++, CancellationToken.None);
        await reporter.ReportCheckpointAsync(CancellationToken.None);
        await reporter.ReportFinalAsync();
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task Ready_connection_flushes_worker_final_then_reconnect_retries_cancelled_send()
    {
        using var f = new Finals();
        var id = Guid.NewGuid();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        using var sender = new SessionFinalSender(f.Open(), f.Target, async (session, report, ct) =>
        {
            Assert.Equal(id, session);
            Assert.True(report.Final);
            if (Interlocked.Increment(ref attempts) == 1)
            {
                first.SetResult();
                await Task.Delay(Timeout.Infinite, ct);
            }
            second.SetResult();
            return true;
        }, CancellationToken.None);
        try
        {
            sender.Connected();
            f.Open().Save(f.Target, id, f.Report);
            sender.Wake();
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            sender.Disconnected();
            sender.Connected();
            await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            sender.Disconnected();
            await sender.Drained.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(2, attempts);
        Assert.False(File.Exists(f.Path));
    }

    [Fact]
    public async Task Final_queue_enforces_expiry_even_during_delivery_and_ignores_invalid_and_nonfinal_items()
    {
        using var f = new Finals();
        f.Open().Save(f.Target, Guid.NewGuid(), f.Report with { Final = false });
        Assert.False(File.Exists(f.Path));
        File.WriteAllText(f.Path, "corrupt");
        f.Open().Save(f.Target, Guid.NewGuid(), f.Report);
        f.Open().Save(f.Target, Guid.NewGuid(), f.Report);
        var saved = File.ReadAllText(f.Path);
        File.WriteAllText(f.Path, "[null,{},42," + saved[1..]);
        f.Now += TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1);
        var tries = 0;
        await f.Open().DrainAsync(f.Target, (_, _, _) =>
        {
            tries++;
            f.Now += TimeSpan.FromSeconds(1);
            return Task.FromResult(true);
        }, CancellationToken.None);
        Assert.Equal(1, tries);
        Assert.Empty(await f.Flush());
        Assert.False(File.Exists(f.Path));
        File.WriteAllBytes(f.Path, new byte[SessionFinalJournal.MaxBytes + 1]);
        Assert.Empty(await f.Flush());
        Assert.False(File.Exists(f.Path));
    }

    [Fact]
    public async Task Final_queue_is_bounded_and_known_to_service_cleanup()
    {
        using var f = new Finals();
        var journal = f.Open();
        for (var i = 0; i <= SessionFinalJournal.MaxKept; i++)
            journal.Save(f.Target, Guid.NewGuid(), f.Report with { VideoSeconds = i });
        Assert.True(new FileInfo(f.Path).Length <= SessionFinalJournal.MaxBytes);
        Assert.False(File.Exists(f.Path + ".tmp"));
        var sent = await f.Flush();
        Assert.Equal(Enumerable.Range(1, SessionFinalJournal.MaxKept), sent.Select(s => s.Report.VideoSeconds));
        foreach (var suffix in new[] { "", ".tmp", ".lock", ".sending" })
        {
            Assert.True(InstallFiles.Known("", SessionFinalJournal.FileName + suffix, out var directory));
            Assert.False(directory);
        }
        Assert.False(InstallFiles.Known("", SessionFinalJournal.FileName + ".old", out _));
    }

    [Fact]
    public async Task Disabled_or_cancelled_final_delivery_cannot_write_or_send()
    {
        using var f = new Finals();
        var before = Environment.GetEnvironmentVariable(SessionTelemetry.SwitchVariable);
        try
        {
            f.Open().Save(f.Target, Guid.NewGuid(), f.Report);
            var saved = File.ReadAllBytes(f.Path);
            Environment.SetEnvironmentVariable(SessionTelemetry.SwitchVariable, "off");
            f.Open().Save(f.Target, Guid.NewGuid(), f.Report);
            Assert.Empty(await f.Flush());
            Assert.Equal(saved, File.ReadAllBytes(f.Path));
        }
        finally { Environment.SetEnvironmentVariable(SessionTelemetry.SwitchVariable, before); }
        await f.Open().DrainAsync(f.Target, (_, _, _) => throw new InvalidOperationException(), new CancellationToken(true));
        Assert.Single(await f.Flush());
    }
}
