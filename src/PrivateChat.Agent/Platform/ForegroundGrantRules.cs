namespace PrivateChat.Agent.Platform;

/// <summary><see cref="ForegroundGrant"/> 里不碰 Windows 的那部分（测试也编进来）。</summary>
internal static class ForegroundGrantRules
{
    /// <summary>界面进程那边：设备码窗口没到前面时，每隔这么久再试一次，最多试这么多次（约 20 秒）。</summary>
    internal const int RetryMilliseconds = 250;
    internal const int MaxRetries = 80;

    internal sealed record Candidate(int Pid, int? Session, string? Image);

    /// <summary>哪些进程可以让：同一个会话、程序路径就是装好的那份、不是自己。</summary>
    internal static IReadOnlyList<int> Targets(IEnumerable<Candidate> candidates, int session, int self, string programExe) =>
        candidates.Where(c => c.Pid != self && c.Session == session
                && string.Equals(c.Image, programExe, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Pid).Distinct().ToList();
}
