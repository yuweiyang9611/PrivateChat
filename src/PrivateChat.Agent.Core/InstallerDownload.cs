using System.Diagnostics;
using System.Net.Http.Headers;

namespace PrivateChat.Agent;

/// <summary>
/// 把安装包下载到 .part，断了从断的地方接着下（断点续传）。核对 SHA-256、发布签名、换成正式文件名都在 Updater 里，不在这里。
///
/// 为什么：有的家里网络到服务器丢包很重（抓包看到下行丢 20%、来回 230 毫秒），还会整段断掉 20 秒到 3 分钟。
/// 以前断一次就从第 0 个字节重来，六十多 MB 的安装包几乎下不完。
///
/// 怎么接：.part 旁边放个记号（<see cref="PartialDownload"/>，记着照哪份清单下的、服务器给的 ETag / Last-Modified），
/// 下次带 Range: bytes=已有长度- 和 If-Range 去要剩下的（<see cref="UpdateResume.Decide"/> 决定怎么处理回答）。
/// 断网、超时、取消都不删 .part（进程重启以后照样接着下）；只有内容不对（Updater 核对 SHA-256 失败、服务器发来的比清单大）、
/// 清单变了、或者 Updater.CleanUpDownloads 清理别的版本时才删。
///
/// 一次 <see cref="RunAsync"/> 里断了会自己接着重连：这次连接收到过数据就歇 5 秒再连；连着几次一个字节都没收到
/// （整段断网）就先停下，交给外面下一次检查（半小时后，或者重新连上服务器时）再接着下。
/// </summary>
internal sealed class InstallerDownload(UpdateManifest manifest, string partial, string path)
{
    /// <summary>一次下载里最多连几次。</summary>
    public const int MaxAttempts = 20;
    /// <summary>连着几次一个字节都没收到就先停下。</summary>
    public const int MaxIdleAttempts = 3;

    /// <summary>断了以后歇多久再连：按连着几次没收到数据取（收到过数据的那次之后歇第一个）。</summary>
    public IReadOnlyList<TimeSpan> Pauses { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(45)];

    /// <summary>多久没收到数据算卡住（这次连接作废，接着重连）。</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>续传记号的路径（.part 旁边）。</summary>
    public string Marker { get; } = partial + PartialDownload.Suffix;

    /// <summary>开始时 .part 里已有、能接着用的字节。</summary>
    public long ResumedFrom { get; private set; }

    /// <summary>这次 <see cref="RunAsync"/> 一共连了几次。</summary>
    public int Attempts { get; private set; }

    /// <summary>最后一次连接从网络收到多少字节、用了多久（毫秒）：连接记录里最后那条 update 用。</summary>
    public long LastAttemptBytes { get; private set; }
    public long LastAttemptMs { get; private set; }

    /// <summary>现在 .part 里能接着用的字节（记号对不上这份清单时是 0）。</summary>
    public long Resumable() => UpdateResume.Usable(ReadMarker(), manifest, Length(partial));

    /// <summary>
    /// 下到 .part 完整为止（大小和清单一样，还没核对 SHA-256）。
    /// send：发请求（调用方加上 Access 请求头、用共用的连接；要 ResponseHeadersRead）。
    /// interrupted：断了、接着重连之前调一次（这次连接的异常、用了多少毫秒、从网络收到多少字节），用来记连接记录。
    /// 最后一次失败照常抛出（调用方记最后那条），.part 留着。
    /// </summary>
    public async Task RunAsync(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, UpdateTransferMeter meter, Stopwatch clock,
        Action<Exception, long, long>? interrupted, CancellationToken ct)
    {
        var idle = 0;
        while (true)
        {
            Attempts++;
            var startedAt = clock.ElapsedMilliseconds;
            var before = meter.NetworkBytes;
            TimeSpan? pause = null;
            try
            {
                if (await AttemptAsync(send, meter, clock, ct)) return;
                // 续传对不上、.part 已经丢掉：马上整份重新要（下一次不带 Range，不会再走到这里）
                if (Attempts >= MaxAttempts) throw new UpdateIntegrityException("服务器对续传的回答一直对不上");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && Interrupted(ex) && Attempts < MaxAttempts)
            {
                var got = meter.NetworkBytes - before;
                idle = got > 0 ? 0 : idle + 1;
                if (idle >= MaxIdleAttempts) throw;
                interrupted?.Invoke(ex, clock.ElapsedMilliseconds - startedAt, got);
                pause = Pauses[Math.Min(idle, Pauses.Count - 1)];
                AgentLog.Info($"下载安装包第 {Attempts} 次连接断了（{ex.Message}），本机已有 {meter.StoredBytes}/{manifest.Size} 字节，{pause.Value.TotalSeconds:0} 秒后接着下");
            }
            finally
            {
                LastAttemptBytes = meter.NetworkBytes - before;
                LastAttemptMs = clock.ElapsedMilliseconds - startedAt;
            }
            if (pause is { } wait)
            {
                // 断掉的这次已经记过了（interrupted）：歇着的时候被叫停，最后那条不再把它算一遍
                LastAttemptBytes = 0;
                LastAttemptMs = 0;
                await Task.Delay(wait, ct);
            }
        }
    }

    /// <summary>网络这一层的问题（连不上、断了、卡住）才接着重连；服务器回了错误状态码、内容不对、写不了硬盘的不重连。</summary>
    private static bool Interrupted(Exception ex) => ex is HttpRequestException or HttpIOException or TimeoutException;

    /// <summary>一次连接。true：.part 已经完整；false：续传对不上，.part 已经丢掉，要马上整份重新要。</summary>
    private async Task<bool> AttemptAsync(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, UpdateTransferMeter meter,
        Stopwatch clock, CancellationToken ct)
    {
        var expected = manifest.Size;
        var state = ReadMarker();
        var offset = UpdateResume.Usable(state, manifest, Length(partial));
        if (Attempts == 1) ResumedFrom = offset;
        meter.Attempt(offset, clock.ElapsedMilliseconds);
        // 上次已经下完、还没来得及核对（进程退出了）：不用连网
        if (offset == expected) return true;

        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            if (state!.IfRange is { } validator) request.Headers.TryAddWithoutValidation("If-Range", validator);
        }
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var response = await send(request, stall.Token);
            var range = response.Content.Headers.ContentRange;
            var length = response.Content.Headers.ContentLength;
            var etag = response.Headers.ETag?.ToString();
            switch (UpdateResume.Decide((int)response.StatusCode, offset, expected, range?.From, range?.To, range?.Length, length, state?.ETag, etag))
            {
                case ResumeAction.Fail:
                    throw new ServerException(response.StatusCode, "下载安装包失败");
                case ResumeAction.Discard:
                    AgentLog.Info($"安装包续传对不上（{(int)response.StatusCode}{(range is null ? "" : $"，{range}")}），丢掉已有的 {offset} 字节，从头下");
                    TryDelete(Marker);
                    TryDelete(partial);
                    return false;
                case ResumeAction.StartOver:
                    if (length is { } size && size != expected) throw new UpdateIntegrityException($"安装包大小和清单对不上（{size} / {expected}）");
                    if (offset > 0)
                    {
                        AgentLog.Info($"服务器没有接着发（整份重发），丢掉已有的 {offset} 字节，从头下");
                        offset = 0;
                        meter.StartOver();
                    }
                    break;
            }

            await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
            await using var file = new FileStream(partial, offset == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            if (offset == 0)
            {
                // .part 已经清空了再写记号：记号说"这个 .part 是这份清单的"时，里面不会有别的文件的字节
                WriteMarker(PartialDownload.For(manifest, etag, LastModified(response)));
            }
            else
            {
                file.SetLength(offset);
                file.Seek(offset, SeekOrigin.Begin);
            }

            var buffer = new byte[1 << 16];
            var written = offset;
            while (true)
            {
                stall.CancelAfter(StallTimeout);
                int read;
                try { read = await source.ReadAsync(buffer, stall.Token); }
                catch (IOException ex) { throw new HttpRequestException("读取安装包时网络连接中断", ex); }
                if (read == 0) break;
                written += read;
                if (written > expected) throw new UpdateIntegrityException("安装包比清单里写的大");
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                meter.Received(read, clock.ElapsedMilliseconds);
            }
            // 没传完连接就（正常地）关了：和断网一样，留着接着下
            if (written != expected) throw new HttpRequestException($"安装包没传完连接就断了（{written} / {expected}）");
            return true;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(stall.IsCancellationRequested
                ? $"下载安装包时 {StallTimeout.TotalSeconds:0} 秒没有收到数据"
                : "连接下载服务器超时", ex);
        }
    }

    private static string? LastModified(HttpResponseMessage response)
        => response.Content.Headers.TryGetValues("Last-Modified", out var values) ? values.FirstOrDefault() : null;

    private PartialDownload? ReadMarker()
    {
        try
        {
            return File.Exists(Marker) ? PartialDownload.Parse(File.ReadAllText(Marker)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void WriteMarker(PartialDownload state)
    {
        try
        {
            File.WriteAllText(Marker, state.ToJson());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 记号写不上只是下次不能接着下（没有记号就从头下），这次照常下
            TryDelete(Marker);
            AgentLog.Warn($"安装包的续传记号没写上（{ex.GetType().Name}）：{ex.Message}");
        }
    }

    private static long Length(string file)
    {
        try
        {
            var info = new FileInfo(file);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    internal static void TryDelete(string file)
    {
        try
        {
            if (File.Exists(file)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 还被占着
        }
    }
}
