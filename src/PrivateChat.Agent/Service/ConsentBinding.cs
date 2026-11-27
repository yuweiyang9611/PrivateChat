using System.Collections.Concurrent;

namespace PrivateChat.Agent.Service;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>
/// 电脑前的人在同意窗口里勾了"也允许处理管理员确认"时，回答的是哪个 Windows 会话、哪一次登录（界面进程在哪）。
/// AgentService 在开始远程、认这份勾选时记下；服务起工作进程时再对一次现在的控制台：换了人（快速切换用户、注销又登录）就不认这个勾选。
/// 只在服务进程的内存里，用一次就没了。
/// </summary>
internal static class ConsentBinding
{
    private static readonly ConcurrentDictionary<Guid, (uint Session, DateTime? Logon)> Approvals = new();

    public static void Remember(Guid remoteSession, uint windowsSession, DateTime? logon) => Approvals[remoteSession] = (windowsSession, logon);

    public static void Forget(Guid remoteSession) => Approvals.TryRemove(remoteSession, out _);

    /// <summary>拿走这次远程的那份（只能拿一次），和起工作进程的会话、它现在的登录时间对得上才 true。</summary>
    public static bool Take(Guid remoteSession, uint windowsSession, DateTime? logon)
        => Approvals.TryRemove(remoteSession, out var approval) && Matches(approval.Session, approval.Logon, windowsSession, logon);

    public static bool Matches(uint approvedSession, DateTime? approvedLogon, uint session, DateTime? logon)
        => approvedSession != uint.MaxValue && approvedSession == session && approvedLogon is { } a && logon is { } b && a == b;
}
