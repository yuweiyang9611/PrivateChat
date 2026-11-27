using System.Text.Json;

namespace PrivateChat.Agent.Service;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>
/// 远程替人解了锁时服务记在数据目录里的（relock.json）：服务重启、工作进程崩了，下一次起来也知道要不要锁回去。
/// WindowsSession、LogonTime、BootTime：是哪个会话、哪一次登录、哪一次开机（BootTime = 现在 − 开机以来的毫秒，按分钟取整）；
/// UnlockedAt、LastInjectedAt：解锁的那一刻、解锁前远程最后一次在锁屏上打字（Environment.TickCount64，同一次开机里才比得了）。
/// </summary>
internal sealed record RelockMarker(uint WindowsSession, DateTime? LogonTime, long BootTime, long UnlockedAt, long LastInjectedAt,
    Guid RemoteSessionId, string Controller, bool Certain, bool Operated)
{
    public const string FileName = "relock.json";

    /// <summary>这次开机（Unix 分钟）：两次算出来差一点也落在同一分钟里。</summary>
    public static long CurrentBoot(DateTimeOffset now, long tickCount) => (now.ToUnixTimeMilliseconds() - tickCount + 30_000) / 60_000;

    /// <summary>服务起来时看到的旧记录还算不算数：同一次开机、同一个会话、同一次登录。</summary>
    public bool StillApplies(long boot, uint session, DateTime? logon)
        => BootTime == boot && WindowsSession == session && LogonTime is { } a && logon is { } b && a == b;

    public void Save(string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }

    public static RelockMarker? Read(string path)
    {
        try { return JsonSerializer.Deserialize<RelockMarker>(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>删掉记录（删不掉的话下次服务起来时再判一次：那时多半已经不算数了）。</summary>
    public static void Delete(string path)
    {
        try
        {
            File.Delete(path);
            File.Delete(path + ".tmp");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>结束时（或服务重启后）重新锁屏的结果。</summary>
internal enum RelockOutcome
{
    /// <summary>远程没有替人解锁。</summary>
    NotNeeded,
    /// <summary>锁回去了，电脑前的人解锁之后确实没人用过。</summary>
    Relocked,
    /// <summary>锁回去了，但不知道电脑前的人是不是回来过（看不到真的键鼠、工作进程没回话）。</summary>
    RelockedUnsure,
    /// <summary>电脑前的人回来用了电脑，没锁。</summary>
    SkippedLocalUse,
    /// <summary>已经锁上了、控制台换了人：不用锁。</summary>
    SkippedNotNeeded,
    /// <summary>该锁但没锁上（界面进程不在、LockWorkStation 失败）。</summary>
    Failed,
}

internal static class RelockRules
{
    /// <summary>
    /// 远程替人解了锁（unlocked），结束时要不要锁回去：之后电脑前有人用过（localSinceUnlock true）就不锁；不知道（null）也锁（宁可让人再解一次）；
    /// 还要现在的控制台就是那个会话、而且没锁（已经锁上、换了人的不用管）。
    /// </summary>
    public static bool ShouldRelock(bool unlocked, bool? localSinceUnlock, bool consoleIsSession, bool sessionUnlocked)
        => unlocked && localSinceUnlock != true && consoleIsSession && sessionUnlocked;

    /// <summary>给电脑前的人看的那段话（只在这次远程在锁屏上待过、或者替人解过锁时给）。lockSeconds 小于 0 = 不知道待了多久（服务重启后处理的）。</summary>
    public static string? Notice(string controller, bool operated, int lockSeconds, RelockOutcome outcome)
    {
        if (lockSeconds <= 0 && outcome == RelockOutcome.NotNeeded) return null;
        var minutes = lockSeconds < 0 ? "" : lockSeconds < 60 ? "不到 1 分钟" : $" {(lockSeconds + 30) / 60} 分钟";
        var head = $"刚才你锁屏的时候，{controller} 远程{(operated ? "操作了" : "看了")}这台电脑{minutes}。";
        return head + outcome switch
        {
            RelockOutcome.Relocked => "替你解了锁，结束时已经重新锁上。",
            RelockOutcome.RelockedUnsure => "不确定你是不是回来了，所以重新锁上了，请再解一次锁。",
            RelockOutcome.SkippedLocalUse => "你回来用了电脑，所以没有重新锁上。",
            RelockOutcome.Failed => "替你解了锁，结束时没能重新锁上，请留意。",
            _ => "",
        };
    }
}
