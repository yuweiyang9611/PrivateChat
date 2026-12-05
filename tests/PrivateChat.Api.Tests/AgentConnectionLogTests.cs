using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Tls;
using PrivateChat.Agent;
using PrivateChat.Agent.Telemetry;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 被控端的连接记录（0.8.20）：异常怎么归类、本地怎么攒、一条长连接的经过怎么记。
/// 异常的形状照 <see cref="AgentConnectionDiagnosisTests"/>：.NET 实际抛出的是外面一层"连接出错"，原因在里层。
/// </summary>
public class AgentConnectionLogTests
{
    private static readonly Regex CodePattern = new("^[A-Za-z0-9_.-]{1,40}$");

    private static HttpRequestException Http(HttpRequestError error, Exception inner) => new(error, "An error occurred while sending the request.", inner);

    private static void AssertClassified(Exception ex, string? stage, string error, string? code, bool cancelledByUs = false)
    {
        var failure = ConnectionClassifier.Classify(ex, cancelledByUs);
        Assert.Equal(stage, failure.Stage);
        Assert.Equal(error, failure.Error);
        Assert.Equal(code, failure.Code);
        if (failure.Code is not null) Assert.Matches(CodePattern, failure.Code);
    }

    // ---- 归类 ----

    [Fact]
    public void Dns_failures_are_dns()
    {
        AssertClassified(Http(HttpRequestError.NameResolutionError, new SocketException((int)SocketError.HostNotFound)), "dns", "dns", "HostNotFound");
        AssertClassified(new SocketException((int)SocketError.TryAgain), "dns", "dns", "TryAgain");
        AssertClassified(new HttpRequestException(HttpRequestError.NameResolutionError, "Name or service not known"), "dns", "dns", "NameResolutionError");
    }

    [Theory]
    [InlineData(SocketError.TimedOut, "timeout")]
    [InlineData(SocketError.ConnectionRefused, "refused")]
    [InlineData(SocketError.ConnectionReset, "reset")]
    [InlineData(SocketError.ConnectionAborted, "reset")]
    [InlineData(SocketError.NetworkUnreachable, "unreachable")]
    [InlineData(SocketError.HostUnreachable, "unreachable")]
    [InlineData(SocketError.NetworkDown, "unreachable")]
    public void Tcp_failures_are_named_by_socket_error(SocketError code, string error)
        => AssertClassified(Http(HttpRequestError.ConnectionError, new SocketException((int)code)), "tcp", error, code.ToString());

    [Fact]
    public void A_reset_in_the_middle_of_the_tls_handshake_is_a_reset_at_the_tls_stage()
    {
        var ex = Http(HttpRequestError.SecureConnectionError, new AuthenticationException("Authentication failed, see inner exception.",
            new IOException("Unable to read data from the transport connection.", new SocketException((int)SocketError.ConnectionReset))));
        AssertClassified(ex, "tls", "reset", "ConnectionReset");
    }

    [Fact]
    public void Bundled_tls_alerts_are_named()
    {
        // 自带的 TLS：BouncyCastle 的警报被包成 AuthenticationException（见 AgentTransport.ConnectAsync）
        var received = Http(HttpRequestError.SecureConnectionError,
            new AuthenticationException("TLS 1.3 握手失败：protocol_version", new TlsFatalAlertReceived(AlertDescription.protocol_version)));
        AssertClassified(received, "tls", "tls", "protocol_version");

        var certificate = Http(HttpRequestError.SecureConnectionError,
            new AuthenticationException("TLS 1.3 握手失败", new TlsFatalAlert(AlertDescription.bad_certificate)));
        AssertClassified(certificate, "tls", "tls", "bad_certificate");

        var closed = Http(HttpRequestError.SecureConnectionError, new AuthenticationException("TLS 1.3 握手失败", new EndOfStreamException()));
        AssertClassified(closed, "tls", "reset", "EndOfStreamException");
    }

    [Fact]
    public void System_tls_failures_carry_the_schannel_code_or_the_certificate_problem()
    {
        var schannel = Http(HttpRequestError.SecureConnectionError,
            new AuthenticationException("Authentication failed, see inner exception.", new Win32Exception(unchecked((int)0x80090326))));
        AssertClassified(schannel, "tls", "tls", "0x80090326");

        var rejected = Http(HttpRequestError.SecureConnectionError,
            new AuthenticationException("The remote certificate was rejected by the provided RemoteCertificateValidationCallback."));
        AssertClassified(rejected, "tls", "tls", "CertificateRejected");

        var mismatch = new AuthenticationException("The remote certificate is invalid because of errors in the certificate chain: RemoteCertificateNameMismatch");
        AssertClassified(mismatch, "tls", "tls", "RemoteCertificateNameMismatch");
    }

    [Fact]
    public void Proxy_failures_are_proxy()
    {
        AssertClassified(new ProxyLoginException("系统代理 http://proxy:8080 没有认这台电脑的 Windows 身份", "Basic"), "proxy", "proxy", "407");
        AssertClassified(new HttpRequestException(HttpRequestError.ProxyTunnelError, "系统代理 http://proxy:8080 拒绝了连接：HTTP/1.1 403 Forbidden"),
            "proxy", "proxy", "ProxyTunnelError");
        AssertClassified(new HttpRequestException(HttpRequestError.ProxyTunnelError, "The proxy tunnel request to proxy 'http://proxy:8080/' failed with status code '502'."),
            "proxy", "proxy", "502");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "http401")]
    [InlineData(HttpStatusCode.Forbidden, "http403")]
    [InlineData(HttpStatusCode.NotFound, "http404")]
    [InlineData(HttpStatusCode.BadGateway, "http5xx")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "http5xx")]
    [InlineData(HttpStatusCode.BadRequest, "httpOther")]
    [InlineData(HttpStatusCode.Redirect, "httpOther")]
    public void Http_status_failures_are_at_negotiate(HttpStatusCode status, string error)
    {
        // SignalR 协商（POST /hubs/agent/negotiate）回了不成功的状态码：EnsureSuccessStatusCode 抛的样子
        AssertClassified(new HttpRequestException($"Response status code does not indicate success: {(int)status}.", null, status),
            "negotiate", error, ((int)status).ToString());
        // 下载安装包、读清单时是程序自己的 ServerException
        AssertClassified(new ServerException(status, "下载安装包失败"), "negotiate", error, ((int)status).ToString());
    }

    [Fact]
    public void WebSocket_failures_are_at_the_websocket_stage()
    {
        AssertClassified(new WebSocketException(WebSocketError.NotAWebSocket, "The server returned status code '403' when status code '101' was expected."),
            "websocket", "http403", "403");
        AssertClassified(new WebSocketException("Unable to connect to the remote server",
            Http(HttpRequestError.ConnectionError, new SocketException((int)SocketError.ConnectionReset))), "websocket", "reset", "ConnectionReset");
        AssertClassified(new WebSocketException(WebSocketError.ConnectionClosedPrematurely), "websocket", "reset", "ConnectionClosedPrematurely");
        AssertClassified(new WebSocketException(WebSocketError.Faulted), "websocket", "other", "Faulted");
    }

    [Fact]
    public void SignalR_reports_its_transport_failures_as_an_aggregate_whose_first_inner_is_the_websocket()
    {
        var ws = new WebSocketException("Unable to connect to the remote server",
            Http(HttpRequestError.ConnectionError, new SocketException((int)SocketError.TimedOut)));
        var ex = new AggregateException("Unable to connect to the server with any of the available transports.",
            new Exception("WebSockets failed: Unable to connect to the remote server", ws), new HttpRequestException("ServerSentEvents failed"));
        AssertClassified(ex, "websocket", "timeout", "TimedOut");
    }

    [Fact]
    public void Timeouts_and_cancellation()
    {
        // SignalR 30 秒没收到服务器的任何消息（2026-12 那台电脑连上 30 秒就断的样子）
        AssertClassified(new TimeoutException("Server timeout (30000.00ms) elapsed without receiving a message from the server."), null, "timeout", "TimeoutException");
        // HttpClient 的超时是 TaskCanceledException，不是我们自己取消的
        AssertClassified(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 20 seconds elapsing.",
            new TimeoutException("The operation was canceled.")), null, "timeout", "TaskCanceledException");
        AssertClassified(new OperationCanceledException(), null, "cancelled", "OperationCanceledException", cancelledByUs: true);
    }

    [Fact]
    public void SignalR_handshake_failures_are_at_the_handshake_stage()
        => AssertClassified(new InvalidOperationException("The server disconnected before sending a handshake response"),
            "handshake", "other", "InvalidOperationException");

    [Fact]
    public void Anything_else_is_other_with_the_innermost_type_name()
    {
        AssertClassified(new InvalidDataException("服务器上的版本清单读不懂"), null, "other", "InvalidDataException");
        AssertClassified(new HttpRequestException("wrapper", new UpdateIntegrityException("下载到的安装包和清单里的 SHA-256 对不上")),
            null, "other", "UpdateIntegrityException");
    }

    [Theory]
    [InlineData("TimeoutException", "TimeoutException")]
    [InlineData("Outer+Inner`1", "OuterInner1")]
    [InlineData("0x80090326", "0x80090326")]
    [InlineData("handshake_failure", "handshake_failure")]
    [InlineData("名字", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Codes_keep_only_safe_characters(string? code, string? expected)
        => Assert.Equal(expected, ConnectionClassifier.Sanitize(code));

    [Fact]
    public void Codes_are_at_most_40_characters()
        => Assert.Equal(new string('A', 40), ConnectionClassifier.Sanitize(new string('A', 100)));

    // ---- 本地攒着 ----

    private static AgentConnectionEvent Event(int n, string kind = "connect", string outcome = "ok")
        => new(kind, new DateTimeOffset(2026, 12, 5, 8, 0, 0, TimeSpan.Zero).AddSeconds(n), outcome, DurationMs: n);

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pc-connection-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static AgentConnectionEvent Failure(int n, string error = "timeout", string? code = "TimedOut", int attempt = 0)
        => new("connect", Event(n).At, "failed", "tcp", error, code, DurationMs: 21_000 + n, Transport: "bundled", Attempt: attempt);

    [Fact]
    public void Journal_merges_consecutive_identical_failures()
    {
        var journal = new ConnectionJournal(null);
        journal.Record(Event(0, "disconnect", "error"));
        for (var i = 1; i <= 500; i++) journal.Record(Failure(i, attempt: i));
        Assert.Equal(2, journal.Count); // 断开原因那条还在，后面 500 次一样的失败合成一条
        var merged = journal.Pending()!.Events[1];
        Assert.Equal(500, merged.Count);
        Assert.Equal(Failure(1).At, merged.At);
        Assert.Equal(Failure(500).At, merged.LastAt);
        Assert.Equal(1, merged.Attempt); // 第一次的
        Assert.Equal(21_500, merged.DurationMs); // 最长的那次
    }

    [Fact]
    public void Journal_starts_a_new_entry_when_the_failure_changes_or_something_else_happens()
    {
        var journal = new ConnectionJournal(null);
        journal.Record(Failure(1));
        journal.Record(Failure(2));
        journal.Record(Failure(3, "refused", "ConnectionRefused"));
        journal.Record(Event(4)); // 接上了
        journal.Record(Failure(5));
        var events = journal.Pending()!.Events;
        Assert.Equal([2, null, null, null], events.Select(e => e.Count));
        Assert.Equal(4, events.Count);
        Assert.False(ConnectionJournal.SameFailure(Event(1, outcome: "failed"), Event(2, outcome: "failed") with { Kind = "update" }));
    }

    [Fact]
    public void Journal_does_not_merge_into_an_entry_that_is_being_sent()
    {
        var journal = new ConnectionJournal(null);
        journal.Record(Failure(1));
        var batch = journal.Pending()!;
        journal.Record(Failure(2)); // 正在送：不改它，另起一条
        Assert.Equal(2, journal.Count);
        journal.Remove(batch);
        var rest = journal.Pending()!.Events;
        Assert.Equal(Failure(2).At, Assert.Single(rest).At);
        journal.Remove(journal.Pending()!);
        journal.Record(Failure(3));
        journal.Record(Failure(4)); // 送完了的不在了，新的两次合成一条
        Assert.Equal(2, Assert.Single(journal.Pending()!.Events).Count);
    }

    [Fact]
    public void Journal_keeps_merged_counts_across_a_restart()
    {
        var dir = TempDir();
        try
        {
            var journal = new ConnectionJournal(dir);
            for (var i = 1; i <= 3; i++) journal.Record(Failure(i));
            var saved = Assert.Single(new ConnectionJournal(dir).Pending()!.Events);
            Assert.Equal(3, saved.Count);
            Assert.Equal(Failure(3).At, saved.LastAt);
            var reopened = new ConnectionJournal(dir);
            reopened.Record(Failure(4)); // 重开后接着合
            Assert.Equal(4, Assert.Single(reopened.Pending()!.Events).Count);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Journal_keeps_only_the_newest_300()
    {
        var journal = new ConnectionJournal(null);
        for (var i = 0; i < 350; i++) journal.Record(Event(i));
        Assert.Equal(ConnectionJournal.MaxKept, journal.Count);
        var batch = journal.Pending()!;
        Assert.Equal(ConnectionJournal.MaxBatch, batch.Events.Count);
        Assert.Equal(50, batch.Events[0].DurationMs); // 最旧的 50 条扔了，旧的在前
        Assert.Equal(249, batch.Events[^1].DurationMs);
    }

    [Fact]
    public void Journal_survives_a_restart()
    {
        var dir = TempDir();
        try
        {
            var journal = new ConnectionJournal(dir);
            var download = new AgentConnectionEvent("update", Event(2).At, "failed", "download", "reset", "ConnectionReset", 61_000, 31_457_280, 65_011_712, "bundled");
            journal.Record(Event(1));
            journal.Record(download);
            Assert.True(File.Exists(Path.Combine(dir, ConnectionJournal.FileName)));
            Assert.False(File.Exists(Path.Combine(dir, ConnectionJournal.FileName + ".tmp")));

            var reopened = new ConnectionJournal(dir);
            Assert.Equal(new[] { Event(1), download }, reopened.Pending()!.Events);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Removing_a_sent_batch_keeps_what_was_recorded_meanwhile()
    {
        var dir = TempDir();
        try
        {
            var journal = new ConnectionJournal(dir);
            for (var i = 1; i <= 5; i++) journal.Record(Event(i));
            var batch = journal.Pending(3)!;
            journal.Record(Event(6));
            journal.Record(Event(7));
            journal.Remove(batch);
            Assert.Equal(new[] { 4, 5, 6, 7 }, journal.Pending()!.Events.Select(e => e.DurationMs!.Value));
            // 送了两次（第一次的回应丢了）：第二次删不到别的
            journal.Remove(batch);
            Assert.Equal(4, journal.Count);
            Assert.Equal(4, new ConnectionJournal(dir).Count);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Journal_ignores_broken_files_and_bad_entries()
    {
        Assert.Empty(ConnectionJournal.Parse("not json"));
        Assert.Empty(ConnectionJournal.Parse("{}"));
        var parsed = ConnectionJournal.Parse("""
            [{"kind":"connect","at":"2026-12-05T08:00:00+00:00","outcome":"ok"},
             {"kind":"bogus","at":"2026-12-05T08:00:01+00:00","outcome":"ok"},
             {"kind":"connect","outcome":"ok"},
             {"kind":"connect","at":"2026-12-05T08:00:02+00:00","outcome":"ok","code":"has space"},
             null]
            """);
        Assert.Single(parsed);

        var journal = new ConnectionJournal(null);
        journal.Record(Event(1, kind: "bogus"));
        journal.Record(Event(2, outcome: "not ok"));
        Assert.Equal(0, journal.Count);
        Assert.Null(journal.Pending());
    }

    // ---- 一条长连接的经过 ----

    private sealed class FakeClock
    {
        public long Ms;
        public long Now() => Ms;
    }

    private static (ConnectionTracker Tracker, ConnectionJournal Journal, FakeClock Clock) Tracker()
    {
        var journal = new ConnectionJournal(null);
        var clock = new FakeClock();
        return (new ConnectionTracker(journal, "bundled", clock.Now), journal, clock);
    }

    /// <summary>记下的每一条写成一行，好一眼比对。</summary>
    private static string[] Lines(ConnectionJournal journal)
        => (journal.Pending()?.Events ?? []).Select(e =>
            $"{e.Kind} {e.Outcome} stage={e.Stage} error={e.Error} code={e.Code} ms={e.DurationMs} attempt={e.Attempt} via={e.Transport}").ToArray();

    [Fact]
    public void Drop_reconnect_and_local_stop_are_recorded_in_order()
    {
        var (tracker, journal, clock) = Tracker();
        tracker.Starting();
        clock.Ms = 1_500;
        tracker.Started();
        clock.Ms = 31_500;
        tracker.RetryDecided(0, new TimeoutException("Server timeout"), TimeSpan.Zero); // SignalR 先问第一次隔多久，再报 Reconnecting
        tracker.Lost(new TimeoutException("Server timeout (30000.00ms) elapsed without receiving a message from the server."));
        clock.Ms = 41_500;
        tracker.RetryDecided(1, Http(HttpRequestError.ConnectionError, new SocketException((int)SocketError.ConnectionRefused)), TimeSpan.FromSeconds(2));
        clock.Ms = 44_000;
        tracker.Reconnected();
        clock.Ms = 104_000;
        tracker.StoppingLocally();
        tracker.Closed(null); // 停的时候 SignalR 报的不算

        Assert.Equal(new[]
        {
            "connect ok stage= error= code= ms=1500 attempt=0 via=bundled",
            "disconnect error stage= error=timeout code=TimeoutException ms=30000 attempt= via=bundled",
            "connect failed stage=tcp error=refused code=ConnectionRefused ms=10000 attempt=1 via=bundled",
            "connect ok stage= error= code= ms=500 attempt=2 via=bundled",
            "disconnect local stage= error= code= ms=60000 attempt= via=bundled",
        }, Lines(journal));
    }

    [Fact]
    public void Giving_up_on_reconnect_does_not_record_a_second_disconnect()
    {
        var (tracker, journal, _) = Tracker();
        tracker.Starting();
        tracker.Started();
        tracker.Lost(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
        tracker.RetryDecided(6, new SocketException((int)SocketError.NetworkUnreachable), null);
        tracker.Closed(new OperationCanceledException("Reconnect retries have been exhausted after 6 failed attempts and 67000ms elapsed. Disconnecting."));
        tracker.StoppingLocally();

        Assert.Equal(new[]
        {
            "connect ok stage= error= code= ms=0 attempt=0 via=bundled",
            "disconnect error stage= error=reset code=ConnectionClosedPrematurely ms=0 attempt= via=bundled",
            "connect failed stage=tcp error=unreachable code=NetworkUnreachable ms=0 attempt=6 via=bundled",
        }, Lines(journal));
    }

    [Fact]
    public void A_close_without_error_is_the_server_closing()
    {
        var (tracker, journal, _) = Tracker();
        tracker.Starting();
        tracker.Started();
        tracker.Closed(null);
        Assert.Equal("disconnect serverClosed stage= error= code= ms=0 attempt= via=bundled", Lines(journal)[^1]);
    }

    [Fact]
    public void Failed_and_cancelled_starts_are_recorded()
    {
        var (tracker, journal, clock) = Tracker();
        tracker.Starting();
        clock.Ms = 20_000;
        tracker.StartFailed(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"), cancelledByUs: false);
        tracker.Starting();
        tracker.StartFailed(new OperationCanceledException(), cancelledByUs: true);

        Assert.Equal(new[]
        {
            "connect failed stage= error=timeout code=TaskCanceledException ms=20000 attempt=0 via=bundled",
            "connect failed stage= error=cancelled code=OperationCanceledException ms=0 attempt=0 via=bundled",
        }, Lines(journal));
    }
}
