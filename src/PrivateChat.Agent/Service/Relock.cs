using System.Text.Json;

namespace PrivateChat.Agent.Service;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>重新锁屏这件事走到哪一步了。</summary>
internal enum RelockState
{
    /// <summary>远程在锁屏上操作过（还没看到解锁，或者解锁不是远程解的）。</summary>
    Pending,
    /// <summary>远程替人解了锁，要锁回去。</summary>
    Obligation,
    /// <summary>远程解锁之后电脑前的人用了电脑：不锁了。</summary>
    LocalUse,
}

/// <summary>
/// 服务记在数据目录里的一份（relock-{Id}.json，每次远程一份）：工作进程在锁屏上操作之前就先记下（Pending），服务看到远程替人解了锁改成
/// Obligation，电脑前的人回来用了改成 LocalUse。服务重启、工作进程崩了，下次起来也知道要不要锁回去。
/// WindowsSession、LogonTime、BootMinute：哪个会话、哪一次登录、哪一次开机（含睡眠的时钟算的开机时刻，按分钟）；
/// 时刻都是 Session.SleepClock 上的毫秒（同一次开机里才比得了）。Attempts：锁过几次还没确认锁上。
/// </summary>
internal sealed record RelockMarker(Guid Id, uint WindowsSession, DateTime? LogonTime, long BootMinute, RelockState State,
    long? LastOperatingAt, long? UnlockedAt, long? LastOperationAt, bool Certain, bool PresenceKnown,
    Guid RemoteSessionId, string Controller, bool Operated, int Attempts = 0, long? LastOperatedAt = null, int Version = 0)
{
    /// <summary>远程在锁屏上最后一次操作（送进去了的；工作进程没了时也算问过许可的）：Pending 只在这之后 10 秒内看到解锁才变成要锁回去。</summary>
    public long? LastActivityAt(bool workerLost) => workerLost ? Max(LastOperatedAt, LastOperatingAt) : LastOperatedAt;

    private static long? Max(long? a, long? b) => a is { } x && b is { } y ? Math.Max(x, y) : a ?? b;

    public const string Prefix = "relock-";

    public static string PathFor(string dataDir, Guid id) => Path.Combine(dataDir, $"{Prefix}{id:N}.json");

    public static IEnumerable<string> All(string dataDir)
    {
        try { return Directory.EnumerateFiles(dataDir, Prefix + "*.json").ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>还算不算数：同一次开机（按分钟算的开机时刻差一分钟以内）、同一个会话、同一次登录。</summary>
    public bool StillApplies(long bootMinute, uint session, DateTime? logon)
        => Math.Abs(BootMinute - bootMinute) <= 1 && WindowsSession == session && LogonTime is { } a && logon is { } b && a == b;

    /// <summary>
    /// 写一份新的（先写临时文件再换过去）。磁盘上已经有更新的版本就不写（返回 false）：快照是锁里做的、写是锁外做的，旧的不能盖掉新的。
    /// 调用方要排队（RelockAtStart.Save 拿着一把锁调）。
    /// </summary>
    public bool SaveIfNewer(string dataDir)
    {
        if (Read(PathFor(dataDir, Id)) is { } saved && saved.Version > Version) return false;
        Save(dataDir);
        return true;
    }

    public void Save(string dataDir)
    {
        var path = PathFor(dataDir, Id);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }

    public static RelockMarker? Read(string path)
    {
        try { return JsonSerializer.Deserialize<RelockMarker>(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>删掉这一份（只删 Id 对得上的那个文件）。删不掉的话下次服务起来时再判一次。</summary>
    public static void Delete(string dataDir, Guid id)
    {
        var path = PathFor(dataDir, id);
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
    /// <summary>锁回去了（服务自己看到锁上了），电脑前的人解锁之后确实没人用过。</summary>
    Relocked,
    /// <summary>锁回去了，但不确定是不是远程解的锁、电脑前的人是不是回来过。</summary>
    RelockedUnsure,
    /// <summary>锁回去了，这台电脑看不到电脑前有没有人动键鼠。</summary>
    RelockedNoPresence,
    /// <summary>电脑前的人回来用了电脑，没锁。</summary>
    SkippedLocalUse,
    /// <summary>已经锁上了、控制台换了人：不用锁。</summary>
    SkippedNotNeeded,
    /// <summary>该锁但还没确认锁上（会接着试）。</summary>
    Failed,
}

internal static class RelockRules
{
    /// <summary>
    /// 远程替人解了锁（obligation），结束时要不要锁回去：之后电脑前有人用过就不锁；还要现在的控制台就是那个会话、同一次登录、而且没锁
    /// （已经锁上、换了人的不用管）。看不到电脑前有没有人（presence 不知道）也锁（宁可让人再解一次）。
    /// </summary>
    public static bool ShouldRelock(bool obligation, bool localUse, bool consoleIsSession, bool sessionUnlocked)
        => obligation && !localUse && consoleIsSession && sessionUnlocked;

    /// <summary>锁回去以后是哪一种说法。</summary>
    public static RelockOutcome Relocked(bool certain, bool presenceKnown)
        => !presenceKnown ? RelockOutcome.RelockedNoPresence : certain ? RelockOutcome.Relocked : RelockOutcome.RelockedUnsure;

    /// <summary>
    /// 给电脑前的人看的那段话（这次远程在锁屏上待过、或者替人解过锁时给）。lockSeconds 小于 0 = 不知道待了多久（服务重启后处理的）。
    /// operated：远程在锁屏上真的操作过（不是按这次远程的模式说）。
    /// </summary>
    public static string? Notice(string controller, bool operated, int lockSeconds, RelockOutcome outcome)
    {
        if (lockSeconds == 0 && outcome == RelockOutcome.NotNeeded) return null;
        var minutes = lockSeconds < 0 ? "" : lockSeconds < 60 ? "不到 1 分钟" : $" {(lockSeconds + 30) / 60} 分钟";
        var head = $"刚才你锁屏的时候，{controller} 远程{(operated ? "操作了" : "看了")}这台电脑{minutes}。";
        return head + outcome switch
        {
            RelockOutcome.Relocked => "替你解了锁，结束时已经重新锁上。",
            RelockOutcome.RelockedUnsure => "不确定你是不是回来了，所以重新锁上了，请再解一次锁。",
            RelockOutcome.RelockedNoPresence => "这台电脑看不出你是不是回来了，所以重新锁上了，请再解一次锁。",
            RelockOutcome.SkippedLocalUse => "你回来用了电脑，所以没有重新锁上。",
            RelockOutcome.Failed => "替你解了锁，结束时还没能重新锁上，会再试；你回来了的话请自己锁上或接着用。",
            _ => "",
        };
    }
}

/// <summary>
/// 给电脑前的人留的一段话（notice-{Id}.json，一段一个文件）：给那个 Windows 账户（UserSid），不管是哪个会话、哪一次登录，
/// 他下次登录或解锁时看到，他的界面进程说"看过了"才删这一个。重启电脑正是老人家从锁屏里出来的办法（2026-11-27 虚拟机：
/// 原来绑着那一次登录，重启以后就再也不显示了）。没记下账户的旧记录照旧只给原来那个会话、那一次登录。
/// </summary>
internal sealed record NoticeRecord(Guid Id, uint Session, DateTime? LogonTime, string Text, bool Ready = true, string? UserSid = null)
{
    public const string Prefix = "notice-";

    public static string PathFor(string dataDir, Guid id) => Path.Combine(dataDir, $"{Prefix}{id:N}.json");

    public void Save(string dataDir)
    {
        var path = PathFor(dataDir, Id);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }

    public static List<NoticeRecord> All(string dataDir)
    {
        var list = new List<NoticeRecord>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(dataDir, Prefix + "*.json"))
            {
                try
                {
                    if (JsonSerializer.Deserialize<NoticeRecord>(File.ReadAllText(path)) is { } notice) list.Add(notice);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return list;
    }

    /// <summary>这一段是不是给现在登录在这个会话里的这个人的：记了账户就看账户；没记的（旧记录）看会话和那一次登录。</summary>
    public bool For(uint session, DateTime? logon, string? userSid) => UserSid is { Length: > 0 } owner
        ? userSid is { Length: > 0 } && string.Equals(owner, userSid, StringComparison.OrdinalIgnoreCase)
        : Session == session && LogonTime is { } a && logon is { } b && a == b;

    public static void Delete(string dataDir, Guid id)
    {
        try { File.Delete(PathFor(dataDir, id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
