namespace PrivateChat.Agent.Platform;

/// <summary><see cref="ForegroundGrant"/> 里不碰 Windows 的那部分（测试也编进来）。</summary>
internal static class ForegroundGrantRules
{
    /// <summary>界面进程那边：设备码窗口没到前面时，每隔这么久再试一次，最多试这么多次（约 20 秒）。</summary>
    internal const int RetryMilliseconds = 250;
    internal const int MaxRetries = 80;

    /// <summary>Parent：父进程号；Created：启动时间（FILETIME）。</summary>
    internal sealed record Candidate(int Pid, int? Session, string? Image, int? Parent = null, long? Created = null);

    /// <summary>
    /// 哪些进程可以让：同一个会话、程序路径就是装好的那份、不是自己，而且是服务进程开的（父进程是服务，服务比它先启动）。
    /// 光看路径不够：普通用户自己也能双击 Program Files 里那份程序，提权的安装窗口不能把权利让给它（复查）。
    /// 界面进程是服务自己用 CreateProcessAsUser 开的（HelperBridge），父进程就是服务进程。
    /// 父进程号可能是被重用的：原来的父进程退出以后服务才拿到这个号，那服务就比它晚启动，不算。
    /// 查不到服务进程（没装、没在跑、查不到启动时间）：谁都不让。
    /// </summary>
    internal static IReadOnlyList<int> Targets(IEnumerable<Candidate> candidates, int session, int self, string programExe,
        int? servicePid, long? serviceCreated)
    {
        if (servicePid is not { } service || serviceCreated is not { } started) return [];
        return candidates.Where(c => c.Pid != self && c.Pid != service && c.Session == session
                && string.Equals(c.Image, programExe, StringComparison.OrdinalIgnoreCase)
                && c.Parent == service && c.Created is { } created && created > started)
            .Select(c => c.Pid).Distinct().ToList();
    }

    /// <summary>界面进程那边每隔 <see cref="RetryMilliseconds"/> 问一次：还要不要接着试（tries：这是第几次）。窗口藏起来了、已经在前面了、试够了都停。</summary>
    internal static bool KeepTrying(bool visible, bool foreground, int tries) => visible && !foreground && tries <= MaxRetries;
}
