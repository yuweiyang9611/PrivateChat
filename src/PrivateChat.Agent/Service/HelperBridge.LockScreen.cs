using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 锁屏那一步要界面进程（登录用户的身份）做的：锁屏（LockWorkStation）、看电脑前的人有没有动真的键鼠（它自己的原始输入）、给电脑前的人看一段话。
/// 那段话一段一个文件（notice-{Id}.json，绑着那个 Windows 账户），那个账户的界面进程说"看过了"才删那一个；
/// 界面进程重连（那个人下次登录、重启电脑后登录）、服务重启后再补发。剪贴板：每次读写都带着服务放行时的作废编号，界面进程真读写之前再对一次（换了界面就作废）。
/// </summary>
internal sealed partial class HelperBridgeUi
{
    private int _clipboardEpoch;
    private readonly HashSet<Guid> _noticeSending = [];

    /// <summary>服务的数据目录（存要给电脑前的人看的那几段话）。</summary>
    public string DataDir { get; init; } = ServicePaths.DataDir;

    /// <summary>界面进程还排着、没读写的剪贴板都作废（之后放行的不受影响）。返回新的编号。</summary>
    public int InvalidateClipboard()
    {
        var epoch = Interlocked.Increment(ref _clipboardEpoch);
        Notify("clipboardEpoch", new JsonObject { ["epoch"] = epoch });
        return epoch;
    }

    /// <summary>现在的作废编号（放行一次剪贴板读写时取，跟着请求走）。</summary>
    public int ClipboardEpoch => Volatile.Read(ref _clipboardEpoch);

    /// <summary>请 session 会话里的界面进程锁屏。不在那个会话、没回话、失败都是 false（成功也只是"发起了"，要服务自己看到锁上才算）。</summary>
    public async Task<bool> LockAsync(uint session)
    {
        if (PeerIn(session) is not { } peer) return false;
        try { return (await peer.CallAsync("lock", null, TimeSpan.FromSeconds(5), CancellationToken.None))["ok"]?.GetValue<bool>() == true; }
        catch (Exception ex) when (ex is IOException or TimeoutException or PipeCallException or ObjectDisposedException)
        {
            AgentLog.Warn($"请界面进程锁屏没成：{ex.Message}");
            return false;
        }
    }

    /// <summary>session 会话里多久没人动键鼠了（GetLastInputInfo，含注入的；毫秒；问不到是 null）。</summary>
    public async Task<long?> IdleMsAsync(uint session)
    {
        if (PeerIn(session) is not { } peer) return null;
        try { return (await peer.CallAsync("lastInput", null, TimeSpan.FromSeconds(5), CancellationToken.None))["idleMs"]?.GetValue<long>(); }
        catch (Exception ex) when (ex is IOException or TimeoutException or PipeCallException or ObjectDisposedException) { return null; }
    }

    /// <summary>
    /// session 会话里的界面进程看得到真键鼠没有、最近一次真键鼠是什么时刻（绝对时刻：SleepClock，含睡眠、各进程一样；没有过是 null）。
    /// 界面进程不在、问不到：看不到。
    /// </summary>
    public async Task<(bool Available, long? At)> PresenceAsync(uint session)
    {
        if (PeerIn(session) is not { } peer) return (false, null);
        try
        {
            var reply = await peer.CallAsync("presence", null, TimeSpan.FromSeconds(3), CancellationToken.None);
            return (reply["available"]?.GetValue<bool>() == true, reply["at"]?.GetValue<long>());
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or PipeCallException or ObjectDisposedException) { return (false, null); }
    }

    /// <summary>第一次让远程看到锁屏时先记一段（还不发：Ready = false），服务崩了、重启了也知道要告诉电脑前的人。返回它的编号。</summary>
    public Guid NoteDisclosure(string text, uint session, DateTime? logon)
    {
        var notice = new NoticeRecord(Guid.NewGuid(), session, logon, text, Ready: false, UserSid: ConsoleSession.UserSid(session));
        try { notice.Save(DataDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AgentLog.Warn($"记不下给电脑前的人的提示：{ex.Message}"); }
        return notice.Id;
    }

    /// <summary>服务起来时：上次没来得及发的（服务崩了、停了）都按记下的那段话发。</summary>
    public void ReadyLeftoverNotices()
    {
        foreach (var notice in NoticeRecord.All(DataDir))
            if (!notice.Ready)
            {
                try { (notice with { Ready = true }).Save(DataDir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
    }

    /// <summary>给现在登录在 session 会话里的那个人（他的 Windows 账户）留一段话（先存下来，他看过了才删这一段）。</summary>
    public void ShowRemoteNotice(string text, uint session, DateTime? logon, Guid? id = null)
    {
        // 先记下的那一段（NoteDisclosure）已经有账户了：用那个（收尾时会话里可能已经换了人）
        var sid = (id is { } known ? NoticeRecord.All(DataDir).FirstOrDefault(n => n.Id == known)?.UserSid : null) ?? ConsoleSession.UserSid(session);
        var notice = new NoticeRecord(id ?? Guid.NewGuid(), session, logon, text, UserSid: sid);
        try { notice.Save(DataDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AgentLog.Warn($"存不下给电脑前的人的提示：{ex.Message}"); }
        AgentLog.Info($"给电脑前的人留了一段话（会话 {session}）：{text}");
        ReplayNotice(session);
    }

    /// <summary>界面进程（重新）连上了：存着的、给这个会话这一次登录的那几段都发过去（每段只在发着的时候发一次）。</summary>
    private void ReplayNotice(uint session)
    {
        if (PeerIn(session) is not { } peer) return;
        var logon = ConsoleSession.Info(session).LogonTime;
        var sid = ConsoleSession.UserSid(session);
        foreach (var notice in NoticeRecord.All(DataDir))
        {
            if (!notice.Ready || !notice.For(session, logon, sid)) continue;
            lock (_noticeSending)
                if (!_noticeSending.Add(notice.Id)) continue;
            _ = Task.Run(async () =>
            {
                try
                {
                    // 等电脑前的人解锁、点"知道了"：可能要很久
                    var reply = await peer.CallAsync("showRemoteNotice", new JsonObject { ["notice"] = notice.Id.ToString("N"), ["text"] = notice.Text },
                        TimeSpan.FromHours(12), CancellationToken.None);
                    if (reply["seen"]?.GetValue<bool>() == true && reply["notice"]?.GetValue<string>() == notice.Id.ToString("N"))
                        NoticeRecord.Delete(DataDir, notice.Id);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException or PipeCallException or ObjectDisposedException or UnauthorizedAccessException)
                {
                    AgentLog.Info($"给电脑前的人的提示还没看过，下次界面进程连上再给：{ex.Message}");
                }
                finally
                {
                    lock (_noticeSending) _noticeSending.Remove(notice.Id);
                }
            });
        }
    }
}
