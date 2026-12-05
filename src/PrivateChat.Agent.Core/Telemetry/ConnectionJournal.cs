using System.Text.Json;
using System.Text.Json.Serialization;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

/// <summary>一次要送出去的连接记录：<see cref="Ids"/> 和 <see cref="Events"/> 一一对应，送到了按它们删，期间新记的不受影响。</summary>
public sealed record ConnectionLogBatch(IReadOnlyList<AgentConnectionEvent> Events, IReadOnlyList<long> Ids);

/// <summary>
/// 连接记录攒在本地（数据目录下的 connection-log.json）：连不上的时候也记，连上了由 ConnectionLogReporter 补报，送到的删掉。
/// 只留最新的 <see cref="MaxKept"/> 条，多了扔最旧的。每记一条就整份重写一次（先写 .tmp 再换过去，几十 KB）。哪个线程都能调。
/// 写不进去（磁盘满、没权限）就只留在内存里，不影响连接。
/// </summary>
public sealed class ConnectionJournal
{
    public const string FileName = "connection-log.json";
    public const int MaxKept = 300;
    /// <summary>一次最多报这么多条（服务器也只收这么多）。</summary>
    public const int MaxBatch = 200;
    private const long MaxFileBytes = 1 << 20;
    private const int MaxOutcomeLength = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string? _path;
    private readonly Lock _gate = new();
    private readonly List<(long Id, AgentConnectionEvent Event)> _events = [];
    private long _nextId;

    /// <param name="dataDir">null：只在内存里（测试用）。</param>
    public ConnectionJournal(string? dataDir)
    {
        if (dataDir is null) return;
        _path = Path.Combine(dataDir, FileName);
        try
        {
            if (File.Exists(_path) && new FileInfo(_path).Length <= MaxFileBytes)
                foreach (var saved in Parse(File.ReadAllText(_path))) _events.Add((_nextId++, saved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public int Count
    {
        get { lock (_gate) return _events.Count; }
    }

    public void Record(AgentConnectionEvent e)
    {
        if (!Valid(e)) return;
        lock (_gate)
        {
            // 连着一模一样的连接失败合成一条（Count、LastAt）：断网几个小时，每 10～20 秒失败一次，300 条只够一个来小时，
            // 开头那条"什么时候、因为什么断的"会被挤掉。正在送的那批里的不动（送到了要按编号删，改了次数会白丢）
            if (_events.Count > 0 && _events[^1] is var (lastId, last) && !_inFlight.Contains(lastId) && SameFailure(last, e))
            {
                _events[^1] = (lastId, last with
                {
                    Count = Math.Min((last.Count ?? 1) + 1, MaxCount),
                    LastAt = e.At > (last.LastAt ?? last.At) ? e.At : last.LastAt ?? last.At,
                    DurationMs = Max(last.DurationMs, e.DurationMs),
                });
            }
            else
            {
                _events.Add((_nextId++, e));
                if (_events.Count > MaxKept) _events.RemoveRange(0, _events.Count - MaxKept);
            }
            Save();
        }
    }

    /// <summary>合成一条最多数到这么多次（服务器也按这个上限收）。</summary>
    public const int MaxCount = 1_000_000;

    /// <summary>连接失败、而且失败在同一步、同一原因、同一个码、同一种 TLS：只差时间和第几次重连，算"又一次一样的失败"。</summary>
    internal static bool SameFailure(AgentConnectionEvent a, AgentConnectionEvent b)
        => a is { Kind: "connect", Outcome: "failed" } && b is { Kind: "connect", Outcome: "failed" }
            && a.Stage == b.Stage && a.Error == b.Error && a.Code == b.Code && a.Transport == b.Transport;

    private static int? Max(int? a, int? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    private readonly HashSet<long> _inFlight = [];

    /// <summary>最旧的至多 <paramref name="max"/> 条（旧的在前）；没有时 null。拿出去的这批在送到（<see cref="Remove"/>）或下一次拿之前不再合并新的失败。</summary>
    public ConnectionLogBatch? Pending(int max = MaxBatch)
    {
        lock (_gate)
        {
            _inFlight.Clear();
            if (_events.Count == 0 || max <= 0) return null;
            var taken = _events.Take(max).ToArray();
            foreach (var t in taken) _inFlight.Add(t.Id);
            return new([.. taken.Select(t => t.Event)], [.. taken.Select(t => t.Id)]);
        }
    }

    /// <summary>服务器收下了：删掉正好这一批（多了扔掉的不用再删，期间新记的留着）。</summary>
    public void Remove(ConnectionLogBatch sent)
    {
        var ids = sent.Ids.ToHashSet();
        lock (_gate)
        {
            _inFlight.ExceptWith(ids);
            if (_events.RemoveAll(t => ids.Contains(t.Id)) > 0) Save();
        }
    }

    /// <summary>读回存下的记录：读不懂的整份不要，读得懂的里面不像样的条目扔掉，只留最新的 <see cref="MaxKept"/> 条。</summary>
    public static IReadOnlyList<AgentConnectionEvent> Parse(string text)
    {
        try
        {
            var saved = JsonSerializer.Deserialize<List<AgentConnectionEvent?>>(text, Json);
            if (saved is null) return [];
            var valid = saved.Where(e => e is not null && Valid(e)).Select(e => e!).ToList();
            return valid.Count > MaxKept ? valid[^MaxKept..] : valid;
        }
        catch (JsonException) { return []; }
    }

    private static bool Valid(AgentConnectionEvent e)
        => e.Kind is "connect" or "disconnect" or "update" && e.At != default
            && e.Outcome is { Length: > 0 and <= MaxOutcomeLength } && e.Outcome.All(char.IsAsciiLetter)
            && (e.Code is null || ConnectionClassifier.Sanitize(e.Code) == e.Code)
            && e.Count is null or >= 1 and <= MaxCount && (e.LastAt is null || e.LastAt >= e.At);

    private void Save()
    {
        if (_path is null) return;
        try
        {
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(_events.Select(t => t.Event), Json));
            File.Move(_path + ".tmp", _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
