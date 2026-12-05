using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using PrivateChat.Agent;

namespace PrivateChat.Api.Tests;

/// <summary>安装包断点续传（InstallerDownload / UpdateResume / PartialDownload）：假的下载服务器支持 Range、If-Range、ETag，能在正文中途掐断。</summary>
public sealed class InstallerDownloadTests : IDisposable
{
    private const string InstallerPath = "downloads/PrivateChat.Agent.exe";
    private const string ETag = "\"5f3c-1\"";
    private const string LastModified = "Sat, 05 Dec 2026 08:00:00 GMT";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "privatechat-download-" + Guid.NewGuid().ToString("N"));
    private readonly byte[] _file = RandomNumberGenerator.GetBytes(300_000);
    private readonly UpdateManifest _manifest;
    private readonly string _partial;

    public InstallerDownloadTests()
    {
        Directory.CreateDirectory(_dir);
        _manifest = new UpdateManifest("0.9.1", Convert.ToHexStringLower(SHA256.HashData(_file)), _file.Length);
        _partial = Path.Combine(_dir, "PrivateChat.Agent-0.9.1.exe.part");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task A_cut_download_resumes_where_it_stopped_and_matches_the_sha256()
    {
        var server = new FakeServer(_file);
        server.Cuts.Enqueue(100_000);
        var download = Download();
        var meter = new UpdateTransferMeter(_file.Length, download.Resumable());
        var interrupted = new List<long>();

        await RunAsync(download, server, meter, interrupted);

        Assert.Equal(new (long?, string?)[] { (null, null), (100_000, ETag) }, server.Requests);
        Assert.Equal(new[] { 100_000L }, interrupted);
        Assert.Equal((2, 0L, 200_000L), (download.Attempts, download.ResumedFrom, download.LastAttemptBytes));
        Assert.Equal((300_000L, 300_000L), (meter.NetworkBytes, meter.StoredBytes));
        Assert.True(await _manifest.MatchesAsync(_partial));
        Assert.Equal(PartialDownload.For(_manifest, ETag, LastModified), PartialDownload.Parse(File.ReadAllText(download.Marker)));
    }

    [Fact]
    public async Task The_partial_file_survives_a_restart_and_the_next_run_only_asks_for_the_rest()
    {
        // 第一次：收到 100 000 字节后断了，之后整段断网（连着三次一个字节都没收到就先停下）
        var server = new FakeServer(_file) { IsDown = n => n is >= 2 and <= 4 };
        server.Cuts.Enqueue(100_000);
        var first = Download();
        await Assert.ThrowsAsync<HttpRequestException>(() => RunAsync(first, server, new UpdateTransferMeter(_file.Length)));
        Assert.Equal((4, 0L), (first.Attempts, first.LastAttemptBytes));
        Assert.Equal(100_000, new FileInfo(_partial).Length);

        // 进程重启：新的一次下载从 .part 和记号接着来
        var second = Download();
        Assert.Equal(100_000, second.Resumable());
        var meter = new UpdateTransferMeter(_file.Length, second.Resumable());
        Assert.Equal(100_000, meter.Sample(0).DownloadedBytes);
        await RunAsync(second, server, meter);

        Assert.Equal(((long?)100_000, (string?)ETag), server.Requests[^1]);
        Assert.Equal((1, 100_000L, 200_000L), (second.Attempts, second.ResumedFrom, meter.NetworkBytes));
        Assert.True(await _manifest.MatchesAsync(_partial));
    }

    [Fact]
    public async Task A_server_that_ignores_the_range_gets_a_fresh_start()
    {
        var server = new FakeServer(_file) { IgnoreRange = true };
        server.Cuts.Enqueue(100_000);
        var download = Download();
        var meter = new UpdateTransferMeter(_file.Length);

        await RunAsync(download, server, meter);

        Assert.Equal(new (long?, string?)[] { (null, null), (100_000, ETag) }, server.Requests);
        Assert.Equal((400_000L, 300_000L), (meter.NetworkBytes, meter.StoredBytes));
        Assert.True(await _manifest.MatchesAsync(_partial));
    }

    [Fact]
    public async Task A_changed_file_behind_a_server_that_ignores_if_range_is_discarded()
    {
        LeavePartial(100_000, etag: ETag);
        var server = new FakeServer(_file) { ETagValue = "\"5f3c-2\"", IgnoreIfRange = true };
        var download = Download();

        await RunAsync(download, server, new UpdateTransferMeter(_file.Length, download.Resumable()));

        Assert.Equal(new (long?, string?)[] { (100_000, ETag), (null, null) }, server.Requests);
        Assert.True(await _manifest.MatchesAsync(_partial));
        Assert.Equal("\"5f3c-2\"", PartialDownload.Parse(File.ReadAllText(download.Marker))!.ETag);
    }

    [Fact]
    public async Task A_weak_etag_falls_back_to_last_modified_for_if_range()
    {
        LeavePartial(100_000, etag: "W/\"5f3c-1\"", lastModified: LastModified);
        var server = new FakeServer(_file);
        var download = Download();

        await RunAsync(download, server, new UpdateTransferMeter(_file.Length, download.Resumable()));

        Assert.Equal(new (long?, string?)[] { (100_000, LastModified) }, server.Requests);
        Assert.True(await _manifest.MatchesAsync(_partial));
    }

    [Fact]
    public async Task A_partial_left_for_another_manifest_or_too_long_is_not_reused()
    {
        LeavePartial(100_000, manifest: _manifest with { Sha256 = new string('0', 64) });
        Assert.Equal(0, Download().Resumable());

        LeavePartial(_file.Length);
        File.AppendAllText(_partial, "x");
        Assert.Equal(0, Download().Resumable());

        var server = new FakeServer(_file);
        await RunAsync(Download(), server, new UpdateTransferMeter(_file.Length));
        Assert.Equal(new (long?, string?)[] { (null, null) }, server.Requests);
        Assert.True(await _manifest.MatchesAsync(_partial));
    }

    [Fact]
    public async Task A_finished_but_unverified_partial_needs_no_network()
    {
        LeavePartial(_file.Length);
        var server = new FakeServer(_file) { IsDown = _ => true };
        var download = Download();

        await RunAsync(download, server, new UpdateTransferMeter(_file.Length, download.Resumable()));

        Assert.Empty(server.Requests);
        Assert.Equal(((long)_file.Length, 0L), (download.ResumedFrom, download.LastAttemptBytes));
    }

    [Fact]
    public async Task A_server_sending_a_different_size_is_an_integrity_failure_not_a_retry()
    {
        var server = new FakeServer([.. _file, 1, 2, 3]);
        var download = Download();
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => RunAsync(download, server, new UpdateTransferMeter(_file.Length)));
        Assert.Equal(1, download.Attempts);
    }

    [Fact]
    public async Task An_error_status_keeps_the_partial_for_next_time()
    {
        LeavePartial(100_000);
        var server = new FakeServer(_file) { Status = HttpStatusCode.ServiceUnavailable };
        var download = Download();
        var error = await Assert.ThrowsAsync<ServerException>(() => RunAsync(download, server, new UpdateTransferMeter(_file.Length, download.Resumable())));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, error.Status);
        Assert.Equal(100_000, Download().Resumable());
    }

    [Fact]
    public void Resume_answers_are_judged_strictly()
    {
        const long size = 1000;
        Assert.Equal(ResumeAction.StartOver, UpdateResume.Decide(200, 0, size, null, null, null, size, null, "\"a\""));
        // 服务器不认续传 / If-Range 没对上：整份重发
        Assert.Equal(ResumeAction.StartOver, UpdateResume.Decide(200, 400, size, null, null, null, size, "\"a\"", "\"b\""));
        Assert.Equal(ResumeAction.Append, UpdateResume.Decide(206, 400, size, 400, 999, 1000, 600, "\"a\"", "\"a\""));
        // CDN 把强 ETag 改成弱的、或者没给总长
        Assert.Equal(ResumeAction.Append, UpdateResume.Decide(206, 400, size, 400, 999, null, null, "\"a\"", "W/\"a\""));
        Assert.Equal(ResumeAction.Discard, UpdateResume.Decide(206, 400, size, 0, 999, 1000, 1000, null, null));
        Assert.Equal(ResumeAction.Discard, UpdateResume.Decide(206, 400, size, 400, 799, 1000, 400, null, null));
        Assert.Equal(ResumeAction.Discard, UpdateResume.Decide(206, 400, size, 400, 999, 2000, 600, null, null));
        Assert.Equal(ResumeAction.Discard, UpdateResume.Decide(206, 400, size, 400, 999, 1000, 599, null, null));
        Assert.Equal(ResumeAction.Discard, UpdateResume.Decide(206, 400, size, 400, 999, 1000, 600, "\"a\"", "\"b\""));
        Assert.Equal(ResumeAction.Discard, UpdateResume.Decide(416, 400, size, null, null, 1000, null, "\"a\"", null));
        Assert.Equal(ResumeAction.Fail, UpdateResume.Decide(206, 0, size, 0, 999, 1000, 1000, null, null));
        Assert.Equal(ResumeAction.Fail, UpdateResume.Decide(503, 400, size, null, null, null, null, "\"a\"", null));
        Assert.Equal(ResumeAction.Fail, UpdateResume.Decide(404, 0, size, null, null, null, null, null, null));
    }

    [Fact]
    public void The_marker_only_vouches_for_the_same_manifest()
    {
        var state = PartialDownload.For(_manifest, ETag, LastModified);
        var read = PartialDownload.Parse(state.ToJson());
        Assert.Equal(state, read);
        Assert.Equal(ETag, read!.IfRange);
        Assert.Equal(LastModified, (state with { ETag = "W/\"5f3c-1\"" }).IfRange);
        Assert.Null((state with { ETag = null, LastModified = null }).IfRange);

        Assert.Equal(1_000, UpdateResume.Usable(read, _manifest, 1_000));
        Assert.Equal(_file.Length, UpdateResume.Usable(read, _manifest, _file.Length));
        Assert.Equal(0, UpdateResume.Usable(read, _manifest, _file.Length + 1));
        Assert.Equal(0, UpdateResume.Usable(read, _manifest, 0));
        Assert.Equal(0, UpdateResume.Usable(read, _manifest with { Version = "0.9.2" }, 1_000));
        Assert.Equal(0, UpdateResume.Usable(read, _manifest with { Sha256 = new string('0', 64) }, 1_000));
        Assert.Equal(0, UpdateResume.Usable(read, _manifest with { Size = _file.Length + 1 }, 1_000));
        Assert.Equal(0, UpdateResume.Usable(null, _manifest, 1_000));

        Assert.Null(PartialDownload.Parse("{\"version\":\"0.9.1\",\"sha256\":\"ab")); // 写到一半断电
        Assert.Null(PartialDownload.Parse("{}"));
        Assert.Null(PartialDownload.Parse(""));
    }

    private InstallerDownload Download() => new(_manifest, _partial, InstallerPath) { Pauses = [TimeSpan.Zero], StallTimeout = TimeSpan.FromSeconds(10) };

    private void LeavePartial(int length, string? etag = ETag, string? lastModified = null, UpdateManifest? manifest = null)
    {
        File.WriteAllBytes(_partial, _file[..length]);
        File.WriteAllText(_partial + PartialDownload.Suffix, PartialDownload.For(manifest ?? _manifest, etag, lastModified).ToJson());
    }

    private static async Task RunAsync(InstallerDownload download, FakeServer server, UpdateTransferMeter meter, List<long>? interrupted = null)
    {
        using var http = new HttpClient(server, disposeHandler: false) { BaseAddress = new Uri("https://agent.test/") };
        await download.RunAsync((request, ct) => http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct), meter, Stopwatch.StartNew(),
            (_, _, bytes) => interrupted?.Add(bytes), CancellationToken.None);
    }

    /// <summary>像 nginx 那样发静态文件：认 Range 和 If-Range（强 ETag 或 Last-Modified），越界回 416。</summary>
    private sealed class FakeServer(byte[] file) : HttpMessageHandler
    {
        public string ETagValue { get; init; } = ETag;
        public bool IgnoreRange { get; init; }
        public bool IgnoreIfRange { get; init; }
        public HttpStatusCode? Status { get; init; }
        /// <summary>第几个请求（从 1 数）连不上。</summary>
        public Func<int, bool> IsDown { get; init; } = _ => false;
        /// <summary>接下来的几个回答各在正文第几个字节处掐断。</summary>
        public Queue<int> Cuts { get; } = new();
        public List<(long? From, string? IfRange)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/" + InstallerPath, request.RequestUri!.AbsolutePath);
            var from = request.Headers.Range?.Ranges.Single().From;
            var ifRange = request.Headers.TryGetValues("If-Range", out var values) ? values.Single() : null;
            Requests.Add((from, ifRange));
            if (IsDown(Requests.Count)) throw new HttpRequestException("连不上服务器");
            if (Status is { } status) return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("坏了") });

            long start = 0;
            if (from is { } offset && !IgnoreRange && (IgnoreIfRange || ifRange is null || ifRange == ETagValue || ifRange == LastModified))
            {
                if (offset >= file.Length) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                start = offset;
            }
            var response = new HttpResponseMessage(start > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new StreamContent(new CutStream(file[(int)start..], Cuts.Count > 0 ? Cuts.Dequeue() : null)),
            };
            response.Content.Headers.ContentLength = file.Length - start;
            if (start > 0) response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, file.Length - 1, file.Length);
            response.Headers.ETag = EntityTagHeaderValue.Parse(ETagValue);
            response.Content.Headers.TryAddWithoutValidation("Last-Modified", LastModified);
            return Task.FromResult(response);
        }
    }

    /// <summary>正文读到第 cut 个字节时像连接被掐断那样抛 IOException。</summary>
    private sealed class CutStream(byte[] data, int? cut) : MemoryStream(data, writable: false)
    {
        // 子类的 MemoryStream.Read(Span) 会绕回 Read(byte[])：所有读都落到这一个上
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (cut is { } at)
            {
                if (Position >= at) throw new IOException("连接被掐断了");
                count = (int)Math.Min(count, at - Position);
            }
            return base.Read(buffer, offset, count);
        }

        public override int Read(Span<byte> buffer)
        {
            var copy = new byte[buffer.Length];
            var read = Read(copy, 0, copy.Length);
            copy.AsSpan(0, read).CopyTo(buffer);
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => Task.FromResult(Read(buffer, offset, count));
    }
}
