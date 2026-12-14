using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

/// <summary>与登记时的站点（包括路径）和设备绑定。凭据只随当前连接留在内存里。</summary>
internal sealed record SessionFinalTarget(Guid Device, string Site)
{
    internal static SessionFinalTarget? Create(Guid? device, string url, string token)
    {
        if (device is not { } id || id == Guid.Empty || !HandoverPayload.MatchesDevice(token, id)
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        return new(id, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri.TrimEnd('/')))));
    }
}

/// <summary>
/// 工作进程只负责落盘。托盘或服务在后台送，HTTP 期间不占写锁。进程退出由系统释放文件锁。
/// 服务和工作进程在不同的 Windows 会话里，不能靠进程内的锁或各自缓存的队列。
/// </summary>
internal sealed class SessionFinalJournal(string dataDir, TimeProvider? clock = null)
{
    internal const string FileName = "pending-session-finals.json";
    internal const int MaxKept = 32;
    internal const int MaxBytes = 512 * 1024;
    private readonly string _path = Path.Combine(dataDir, FileName);
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    private sealed record Entry(Guid Receipt, SessionFinalTarget Target, Guid Session, DateTimeOffset Ended, AgentSessionTelemetry Report)
    {
        internal bool Fresh(DateTimeOffset now) => Ended <= now && now - Ended < TimeSpan.FromHours(24);
    }

    internal void Save(SessionFinalTarget target, Guid session, AgentSessionTelemetry report)
    {
        if (!report.Final || session == Guid.Empty || SessionTelemetry.Disabled) return;
        var entry = new Entry(Guid.NewGuid(), target, session, Now, SessionFinalPrivacy.ForStorage(report));
        using var gate = OpenGate();
        var entries = Read();
        entries.RemoveAll(e => e.Target == target && e.Session == session);
        entries.Add(entry);
        Write(entries);
    }

    // 每次修改前在锁内重新读，防止旧的 HTTP 应答删掉另一个进程刚写的新汇总。
    private FileStream OpenGate()
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return File.Open(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (attempt < 25) { Thread.Sleep(20); }
        }
    }

    private List<Entry> Read()
    {
        var entries = new List<Entry>();
        try
        {
            using var file = File.OpenRead(_path);
            if (file.Length <= MaxBytes)
            {
                using var doc = JsonDocument.Parse(file);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var now = Now;
                    var count = doc.RootElement.GetArrayLength();
                    foreach (var item in doc.RootElement.EnumerateArray().Skip(Math.Max(0, count - MaxKept)))
                    {
                        try
                        {
                            if (item.Deserialize<Entry>() is not { Target.Site.Length: 64, Report.Final: true } e
                                || e.Target.Device == Guid.Empty || !e.Target.Site.All(Uri.IsHexDigit)
                                || e.Session == Guid.Empty || e.Receipt == Guid.Empty || !e.Fresh(now)) continue;
                            entries.Add(e with { Report = SessionFinalPrivacy.ForStorage(e.Report) });
                        }
                        catch (JsonException) { } // 单条损坏不丢掉同一批里的其他会话
                    }
                    if (entries.Count == count) return entries;
                }
            }
        }
        catch (FileNotFoundException) { return entries; }
        catch (JsonException) { }
        Write(entries);
        return entries;
    }

    private void Write(List<Entry> entries)
    {
        if (entries.Count == 0) { File.Delete(_path); return; }
        if (entries.Count > MaxKept) entries.RemoveRange(0, entries.Count - MaxKept);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
        while (bytes.Length > MaxBytes && entries.Count > 1)
        {
            entries.RemoveAt(0);
            bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
        }
        if (bytes.Length > MaxBytes) throw new InvalidDataException();
        var temp = _path + ".tmp";
        using (var file = File.Open(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
            file.Flush(true);
        }
        File.Move(temp, _path, overwrite: true);
    }

    internal static bool Permanent(HttpStatusCode status) =>
        (int)status is >= 400 and < 500 and not (408 or 425 or 429);

    private FileStream? TryStartSending()
    {
        try { return File.Open(_path + ".sending", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; } // 另一轮还没退出
    }

    internal async Task DrainAsync(SessionFinalTarget target,
        Func<Guid, AgentSessionTelemetry, CancellationToken, Task<bool>> put, CancellationToken ct)
    {
        if (SessionTelemetry.Disabled || ct.IsCancellationRequested || !File.Exists(_path)) return;
        using var sender = TryStartSending();
        if (sender is null) return;
        for (var round = 0; round < MaxKept; round++)
        {
            if (ct.IsCancellationRequested || SessionTelemetry.Disabled) return;
            Entry? entry;
            using (OpenGate()) entry = Read().FirstOrDefault(e => e.Target == target);
            if (entry is null || ct.IsCancellationRequested || SessionTelemetry.Disabled) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                // false = 404、405 或 409，和成功一样不再送。网络错误、限流和 5xx 留给下轮。
                await put(entry.Session, entry.Report, timeout.Token);
            }
            catch (ServerException ex) when (Permanent(ex.Status)) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or ServerException or TimeoutException)
            {
                return;
            }
            using var gate = OpenGate();
            var latest = Read();
            if (latest.RemoveAll(e => e.Receipt == entry.Receipt && e.Target == target && e.Session == entry.Session) == 0)
                return; // 已过期或被替换，新汇总由下一轮处理
            Write(latest);
            if (latest.Count == 0) return;
        }
    }
}
