using System.Text.Json;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 锁屏那一步要界面进程（登录用户的身份）做的：锁屏（LockWorkStation）、问多久没人动键鼠（GetLastInputInfo）、给电脑前的人看一段话。
/// 那段话先存在数据目录里（notice.json），那个会话里的界面进程说"看过了"（点了"知道了"）才删；界面进程重连、服务重启后再补发，只发给那个会话。
/// 剪贴板：界面进程那边还排着没写的剪贴板，换了界面（不在平常桌面上能操作了）就作废（clipboardEpoch）。
/// </summary>
internal sealed partial class HelperBridgeUi
{
    private const string NoticeFile = "notice.json";
    private int _clipboardEpoch;
    private int _noticeSending;

    /// <summary>服务的数据目录（存要给电脑前的人看的那段话）。</summary>
    public string DataDir { get; init; } = ServicePaths.DataDir;

    private sealed record SavedNotice(uint Session, string Text);

    /// <summary>界面进程还排着、没写进去的剪贴板都作废（之后发的不受影响）。</summary>
    public void InvalidateClipboard()
    {
        var epoch = Interlocked.Increment(ref _clipboardEpoch);
        Notify("clipboardEpoch", new JsonObject { ["epoch"] = epoch });
    }

    private int ClipboardEpoch => Volatile.Read(ref _clipboardEpoch);

    /// <summary>请 session 会话里的界面进程锁屏。不在那个会话、没回话、失败都是 false。</summary>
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

    /// <summary>session 会话里多久没人动键鼠了（毫秒；界面进程不在那个会话里、问不到是 null）。</summary>
    public async Task<long?> IdleMsAsync(uint session)
    {
        if (PeerIn(session) is not { } peer) return null;
        try { return (await peer.CallAsync("lastInput", null, TimeSpan.FromSeconds(5), CancellationToken.None))["idleMs"]?.GetValue<long>(); }
        catch (Exception ex) when (ex is IOException or TimeoutException or PipeCallException or ObjectDisposedException) { return null; }
    }

    /// <summary>给 session 会话里电脑前的人留一段话（先存下来，看过了才删）。</summary>
    public void ShowRemoteNotice(string text, uint session)
    {
        try { File.WriteAllText(Path.Combine(DataDir, NoticeFile), JsonSerializer.Serialize(new SavedNotice(session, text))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AgentLog.Warn($"存不下给电脑前的人的提示：{ex.Message}"); }
        AgentLog.Info($"给电脑前的人留了一段话（会话 {session}）：{text}");
        ReplayNotice(session);
    }

    /// <summary>界面进程（重新）连上了：存着的那段话是给这个会话的就发过去。</summary>
    private void ReplayNotice(uint session)
    {
        SavedNotice? notice;
        try { notice = JsonSerializer.Deserialize<SavedNotice>(File.ReadAllText(Path.Combine(DataDir, NoticeFile))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return; }
        if (notice is null || notice.Session != session || PeerIn(session) is not { } peer) return;
        if (Interlocked.Exchange(ref _noticeSending, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // 等电脑前的人解锁、点"知道了"：可能要很久
                var reply = await peer.CallAsync("showRemoteNotice", new JsonObject { ["text"] = notice.Text }, TimeSpan.FromHours(12), CancellationToken.None);
                if (reply["seen"]?.GetValue<bool>() == true) File.Delete(Path.Combine(DataDir, NoticeFile));
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or PipeCallException or ObjectDisposedException or UnauthorizedAccessException)
            {
                AgentLog.Info($"给电脑前的人的提示还没看过，下次界面进程连上再给：{ex.Message}");
            }
            finally { Volatile.Write(ref _noticeSending, 0); }
        });
    }
}
