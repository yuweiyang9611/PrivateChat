using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using PrivateChat.Agent.Telemetry;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

public enum UpdateOutcome
{
    /// <summary>服务器上没有更新的版本（或者那台服务器还没有清单）。</summary>
    UpToDate,
    /// <summary>有新版本，但现在不方便换（正在被远程）：过一会儿再来。</summary>
    Deferred,
    /// <summary>新版本已经启动，这个进程该退出了。</summary>
    Restarting,
}

/// <summary>
/// 自动升级：从自己连的那台服务器下载新的安装包，核对无误后把自己换掉、重新启动。不用每次去电脑上重装。
///
/// 信任谁：只信自己配置里的那台服务器，走的是和平时一样的加密连接（证书照常校验、带 Access 通行令牌）。
/// 这台服务器本来就能让被控端不经同意开始远程（PIN、免同意名单都是它说了算），升级没有给它更多的权力。
/// 清单里的 SHA-256 防的是下载坏了、截断了、半路被代理改了，不是防服务器本身。
/// 核对完 SHA-256 再核对发布签名（<see cref="VerifySigned"/>，和服务的自动升级一个规矩）：服务器被人拿下，也只能让大家升级到我们签过名的版本，
/// 塞不进别的程序。
///
/// 怎么换：正在运行的 exe 在 Windows 上可以改名，所以先把自己改名成 .old，把新文件放到原来的位置
/// （开机自启登记的就是这个路径，不用动），启动新版本，等它报"我起来了"才退出；它起不来就换回去接着跑。
/// 只往高版本升；正在被远程的时候不换；只有发布出来的单文件程序才升级（开发时直接跑的不升）。
/// 每次从网络下载安装包、以及读不到版本清单，都记进连接记录（connectionLog，关了遥测是 null）。
/// </summary>
public sealed class Updater(string dataDir, ConnectionJournal? connectionLog = null)
{
    /// <summary>设成 off / 0 / false 就不自动升级。</summary>
    public const string SwitchVariable = "PRIVATECHAT_AGENT_AUTOUPDATE";
    public const string ManifestPath = "downloads/PrivateChat.Agent.json";
    public const string InstallerPath = "downloads/PrivateChat.Agent.exe";

    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(30);

    private string UpdateDir => Path.Combine(dataDir, "update");

    /// <summary>发布出来的单文件程序里，程序集没有自己的文件路径。</summary>
    public static bool IsPublishedSingleFile => string.IsNullOrEmpty(typeof(Updater).Assembly.Location);

    /// <summary>为什么不自动升级；能升级返回 null。</summary>
    public static string? DisabledReason()
    {
        if (Environment.GetEnvironmentVariable(SwitchVariable)?.Trim().ToLowerInvariant() is "off" or "0" or "false")
            return $"已用环境变量 {SwitchVariable} 关闭";
        return InstallationUnavailable();
    }

    internal static string? InstallationUnavailable()
    {
        if (!IsPublishedSingleFile) return "这是开发时直接运行的版本，不是发布出来的安装包";
        if (string.IsNullOrEmpty(Environment.ProcessPath)) return "找不到自己的程序文件";
        return null;
    }

    /// <summary>新旧进程握手用的名字：新版本起来之后置位，旧版本看到了才退出。和单实例互斥量一样按数据目录区分。</summary>
    public static string ReadySignalName(string dataDir)
        => @"Local\PrivateChat.Agent.Updated." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dataDir).ToLowerInvariant())))[..16];

    private static HttpClient Client(ServerInfo server) => new(AgentTransport.CreateHandler(new Uri(server.Url)))
    {
        BaseAddress = AgentTransport.Address(new Uri(server.Url.TrimEnd('/') + "/")),
        Timeout = Timeout.InfiniteTimeSpan, // 安装包几十 MB，慢网络上要下很久；卡住不动由下面的 StallTimeout 管
    };

    /// <summary>服务器上现在发布的版本；那台服务器没有清单（旧版本的服务器）返回 null。</summary>
    public async Task<UpdateManifest?> FetchManifestAsync(ServerInfo server, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var http = Client(server);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var request = new HttpRequestMessage(HttpMethod.Get, ManifestPath);
            server.Apply(request.Headers, withToken: false);
            using var response = await http.SendAsync(request, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode) throw new ServerException(response.StatusCode, "读取版本清单失败");
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            return UpdateManifest.Parse(text) ?? throw new InvalidDataException("服务器上的版本清单读不懂");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 读清单成功不记（每次连上都要读一次），只记读不到的
            RecordUpdate(server, "failed", "manifest", ex, clock.ElapsedMilliseconds, null, null);
            throw;
        }
    }

    /// <summary>连接记录里的一条 update。失败时 Error / Code 按异常归类，Stage 是卡在哪一步（manifest / download / verify）。</summary>
    private void RecordUpdate(ServerInfo server, string outcome, string? stage, Exception? failure, long durationMs, long? bytes, long? totalBytes)
    {
        if (connectionLog is null) return;
        try
        {
            var classified = failure is null ? (ConnectionFailure?)null : ConnectionClassifier.Classify(failure, cancelledByUs: outcome == "cancelled");
            connectionLog.Record(new AgentConnectionEvent("update", DateTimeOffset.UtcNow, outcome, failure is null ? null : stage,
                classified?.Error, classified?.Code, (int)Math.Clamp(durationMs, 0, int.MaxValue), bytes, totalBytes,
                AgentTransport.LogName(new Uri(server.Url))));
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"连接记录没记上：{ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>
    /// 把清单里的那个版本下载到数据目录，核对大小和 SHA-256。对不上就删掉并报错，绝不留下一个没核对过的文件。
    /// 之前下好、核对过的（当时正在被远程没换成）直接用，不重复下载。
    /// </summary>
    public async Task<string> DownloadAsync(ServerInfo server, UpdateManifest manifest, CancellationToken ct, IProgress<UpdateProgress>? progress = null)
    {
        Directory.CreateDirectory(UpdateDir);
        var target = Path.Combine(UpdateDir, $"PrivateChat.Agent-{manifest.Version}.exe");
        if (File.Exists(target))
        {
            progress?.Report(new(UpdateStage.CheckingCache, 0, manifest.Size));
            var cacheCheck = Stopwatch.StartNew();
            bool matches;
            try { matches = await manifest.MatchesAsync(target, ct); }
            catch
            {
                var ms = cacheCheck.ElapsedMilliseconds;
                progress?.Report(new(UpdateStage.CheckingCache, 0, manifest.Size, VerifyMs: ms));
                AgentLog.Info($"本机缓存核对未完成（{ms} ms），尚未下载安装包");
                throw;
            }
            if (matches)
            {
                var ms = cacheCheck.ElapsedMilliseconds;
                progress?.Report(new(UpdateStage.CacheHit, 0, manifest.Size, VerifyMs: ms));
                AgentLog.Info($"更新安装包复用缓存，网络接收 0 字节，缓存 {manifest.Size} 字节，核对 {ms} ms");
                return target;
            }
            AgentLog.Info($"更新缓存未通过核对（{cacheCheck.ElapsedMilliseconds} ms），重新下载");
        }

        var partial = target + ".part";
        var clock = Stopwatch.StartNew();
        var meter = new UpdateTransferMeter(manifest.Size);
        var last = meter.Sample(0);
        progress?.Report(last);
        // 连接记录：卡在哪一步、下载用了多久、为什么失败
        var stage = "download";
        long? downloadMs = null;
        Exception? failure = null;
        try
        {
            using (var sampling = new CancellationTokenSource())
            {
                var samples = progress is null ? Task.CompletedTask : ReportTransferAsync(meter, clock, progress, sampling.Token);
                try { await ReceiveInstallerAsync(server, manifest.Size, partial, meter, clock, ct); }
                finally
                {
                    var finishedAt = clock.ElapsedMilliseconds;
                    downloadMs = finishedAt;
                    await sampling.CancelAsync();
                    await samples;
                    last = meter.Sample(finishedAt);
                    progress?.Report(last);
                }
            }
            stage = "verify";
            last = last with { Stage = UpdateStage.Verifying, BytesPerSecond = null };
            progress?.Report(last);
            var verify = Stopwatch.StartNew();
            try
            {
                if (!await manifest.MatchesAsync(partial, ct))
                    throw new UpdateIntegrityException("下载到的安装包和清单里的 SHA-256 对不上（没下完整，或者半路被改了）");
            }
            finally
            {
                last = last with { VerifyMs = verify.ElapsedMilliseconds };
                progress?.Report(last);
            }
            File.Move(partial, target, overwrite: true);
            progress?.Report(last with { Stage = UpdateStage.Verified });
            return target;
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            static string Ms(long? value) => value is { } ms ? $"{ms} ms" : "—";
            AgentLog.Info($"更新安装包来自网络，接收 {last.BytesReceived}/{manifest.Size} 字节，首字节 {Ms(last.FirstByteMs)}，传输 {Ms(last.TransferMs)}，核对 {Ms(last.VerifyMs)}");
            RecordUpdate(server, failure is null ? "ok" : ct.IsCancellationRequested ? "cancelled" : "failed", stage, failure,
                downloadMs ?? clock.ElapsedMilliseconds, last.BytesReceived, manifest.Size);
            TryDelete(partial);
        }
    }

    /// <summary>自动化测试用：测试栈的安装包没签名，设成 1 就不核对（只在 PRIVATECHAT_AGENT_TEST=1、而且不是以 SYSTEM 跑时生效）。</summary>
    public const string UnsignedUpdateVariable = "PRIVATECHAT_AGENT_TEST_UNSIGNED_UPDATE";

    /// <summary>
    /// 下载好、SHA-256 核对过的新版本：发布签名有效，签名里的版本号和清单的一样，而且比现在的新（<see cref="ReleaseSignature.VerifyUpdate"/>，
    /// 过渡期认不认只有 ECDSA 的旧签名也和服务一样，见 <see cref="ReleaseSignature.AcceptLegacyV1"/>）。
    /// 不对就删掉下载的文件、抛 <see cref="ReleaseSignatureException"/>（管理员诊断里算"签名"），这次不换。
    /// 测试开关和其他测试钩子一样要 PRIVATECHAT_AGENT_TEST=1、而且不是 SYSTEM（<see cref="Service.SessionWorker.TestSeamsAllowed"/>）：
    /// 能改这个用户环境变量的人本来就能直接改这个用户文件夹里的程序，服务器做不到；服务的自动升级（SYSTEM）没有这个开关。
    /// </summary>
    public void VerifySigned(string downloaded, string version, string fromVersion)
    {
        if (Environment.GetEnvironmentVariable(UnsignedUpdateVariable) == "1" && Service.SessionWorker.TestSeamsAllowed())
        {
            AgentLog.Warn($"测试：{UnsignedUpdateVariable}=1，不核对新版本 {version} 的发布签名");
            return;
        }
        try
        {
            var signed = ReleaseSignature.VerifyUpdate(downloaded, version, fromVersion);
            AgentLog.Info($"新版本的发布签名有效：{signed}");
        }
        catch (Exception ex) when (ex is ReleaseSignatureException or CryptographicException or InvalidDataException)
        {
            TryDelete(downloaded); // 留着也没用：下次重新下（服务器那时候可能已经换成签好的了）
            if (ex is ReleaseSignatureException) throw;
            throw new ReleaseSignatureException($"发布签名读不懂：{ex.Message}");
        }
    }

    private static async Task ReportTransferAsync(UpdateTransferMeter meter, Stopwatch clock, IProgress<UpdateProgress> progress, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(UpdateTransferMeter.IntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) progress.Report(meter.Sample(clock.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private static async Task ReceiveInstallerAsync(ServerInfo server, long expected, string partial, UpdateTransferMeter meter, Stopwatch clock, CancellationToken ct)
    {
        using var http = Client(server);
        using var request = new HttpRequestMessage(HttpMethod.Get, InstallerPath);
        server.Apply(request.Headers, withToken: false);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(StallTimeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            if (!response.IsSuccessStatusCode) throw new ServerException(response.StatusCode, "下载安装包失败");
            if (response.Content.Headers.ContentLength is { } length && length != expected)
                throw new UpdateIntegrityException($"安装包大小和清单对不上（{length} / {expected}）");

            await using var source = await response.Content.ReadAsStreamAsync(stall.Token);
            await using var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            var buffer = new byte[1 << 16];
            long total = 0;
            while (true)
            {
                stall.CancelAfter(StallTimeout);
                int read;
                try { read = await source.ReadAsync(buffer, stall.Token); }
                catch (IOException ex) { throw new HttpRequestException("读取安装包时网络连接中断", ex); }
                if (read == 0) break;
                meter.Received(read, clock.ElapsedMilliseconds);
                total += read;
                if (total > expected) throw new UpdateIntegrityException("安装包比清单里写的大");
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            if (total != expected) throw new UpdateIntegrityException($"安装包大小和清单对不上（{total} / {expected}）");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("下载安装包时一分钟没有收到数据");
        }
    }

    /// <summary>
    /// 把自己换成下载好的新版本并启动它。新版本在 30 秒内报了"我起来了"才算成功（调用方随后退出）；
    /// 起不来就换回原来的文件并抛出异常，这个进程接着跑。
    /// </summary>
    public void SwapAndRelaunch(string downloaded, string fromVersion, IReadOnlyList<string> originalArguments)
    {
        var current = Environment.ProcessPath ?? throw new InvalidOperationException("找不到自己的程序文件");
        var old = current + ".old";
        TryDelete(old);
        if (File.Exists(old)) old = $"{current}.{DateTime.Now.Ticks}.old"; // 上次留下的还删不掉（被占着）：换个名字

        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, ReadySignalName(dataDir));
        try
        {
            File.Move(current, old); // 正在运行的 exe 可以改名，不能覆盖
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException($"程序所在的文件夹不让改（{Path.GetDirectoryName(current)}）：把程序放到自己的文件夹里（比如桌面或文档）才能自动升级", ex);
        }
        try
        {
            File.Move(downloaded, current);
        }
        catch
        {
            File.Move(old, current);
            throw;
        }

        Process? child = null;
        try
        {
            var start = new ProcessStartInfo(current) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(current)! };
            foreach (var argument in UpdateManifest.RelaunchArguments(originalArguments, fromVersion)) start.ArgumentList.Add(argument);
            child = Process.Start(start) ?? throw new InvalidOperationException("新版本启动不了");
            // 等它报"我起来了"；它要是直接退出了就不用干等
            var deadline = DateTime.UtcNow + ReadyTimeout;
            while (!ready.WaitOne(200))
            {
                if (child.HasExited) throw new InvalidOperationException($"新版本一启动就退出了（退出码 {child.ExitCode}）");
                if (DateTime.UtcNow > deadline) throw new InvalidOperationException("新版本 30 秒没有就绪");
            }
        }
        catch
        {
            // 换回去：新版本要是还活着先停掉，再把原来的文件放回原位
            try
            {
                if (child is { HasExited: false }) child.Kill(entireProcessTree: true);
                child?.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
            var bad = current + ".bad";
            TryDelete(bad);
            File.Move(current, bad);
            File.Move(old, current);
            TryDelete(bad);
            throw;
        }
        finally
        {
            child?.Dispose();
        }
    }

    /// <summary>新版本启动后：告诉还在等的旧进程"我起来了"。</summary>
    public static void SignalReady(string dataDir)
    {
        if (EventWaitHandle.TryOpenExisting(ReadySignalName(dataDir), out var ready))
            using (ready) ready.Set();
    }

    /// <summary>取得单实例后、检查更新前清理上次换版的备份。旧进程尚占用文件时返回 false。</summary>
    public bool CleanUpOldExecutables()
    {
        if (!IsPublishedSingleFile || Environment.ProcessPath is not { } current) return true;
        try
        {
            var dir = Path.GetDirectoryName(current)!;
            var name = Path.GetFileName(current);
            var clean = true;
            foreach (var file in Directory.EnumerateFiles(dir, name + ".*"))
            {
                if (file.EndsWith(".old", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".bad", StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(file);
                    if (File.Exists(file)) clean = false;
                }
            }
            return clean;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>拿到清单后清理下载残留。保留仍待安装的版本，DownloadAsync 使用前会重新核对文件。</summary>
    public void CleanUpDownloads(string? keepVersion)
    {
        if (!Directory.Exists(UpdateDir)) return;
        var keep = keepVersion is null ? null : $"PrivateChat.Agent-{keepVersion}.exe";
        try
        {
            foreach (var file in Directory.EnumerateFiles(UpdateDir, "PrivateChat.Agent-*"))
            {
                if (!string.Equals(Path.GetFileName(file), keep, StringComparison.OrdinalIgnoreCase))
                    TryDelete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 下次再清
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 还被占着
        }
    }
}
