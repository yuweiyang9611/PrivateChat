using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务这边自己说了算的几样（工作进程说的只作参考，不能靠它放宽）：
/// - 批安全界面、锁屏上的每一帧画面（secureFrame）：按服务手里的上限；UAC 那种还要服务这边也看到会话没锁（锁屏通知、锁屏标志）；
///   先停一下（和服务器的连接断了）时一律不批。
/// - 工作进程报的桌面状态（desktop）记下最后一次的编号和样子：剪贴板、Ctrl+Alt+Del 的请求要带着同一个编号，样子也要对（平常桌面、能操作）。
///   换了界面就让界面进程那边还排着的剪贴板写入作废。
/// - 勾选"也允许处理管理员确认"的是哪个人、哪一次登录：起工作进程时控制台换了人就不认。
/// </summary>
internal sealed partial class WorkerSessionHost
{
    private bool _suspended;
    private IConsoleState _console = WindowsConsoleState.Instance;
    private int _desktopSequence = -1;
    private (RemoteDesktopKind Kind, bool See, bool Operate)? _desktopState;

    /// <summary>起工作进程之前：点同意的远程勾了"也允许处理管理员确认"，要是控制台现在不是勾的那个人那一次登录，就不认这个勾选。</summary>
    private void CheckConsentBinding(uint session)
    {
        lock (_authority)
        {
            if (Request.Consent != RemoteConsentType.Prompt || !_grant.AllowUac) return;
            var logon = _console.Info(session).LogonTime;
            if (ConsentBinding.Take(Id, session, logon)) return;
            _grant = _grant with { AllowUac = false };
            Request = Request with { AllowUac = false };
        }
        AgentLog.Warn($"远程 {Id}：勾选\"也允许处理管理员确认\"的不是现在控制台上的这个人（或者这一次登录），这次远程不能处理管理员确认");
    }

    /// <summary>和服务器的连接断了（重连后补发的请求用上之前）：安全界面、锁屏先都不给。</summary>
    public async Task SuspendSecureAsync(bool on)
    {
        PipePeer? peer;
        lock (_authority)
        {
            if (_suspended == on) return;
            _suspended = on;
            peer = _peer;
        }
        AgentLog.Info(on ? $"远程 {Id}：和服务器的连接断了，安全界面、锁屏先暂停" : $"远程 {Id}：重连后补发的请求用上了，安全界面、锁屏照常");
        if (peer is null) return;
        try { await peer.CallAsync("suspend", new JsonObject { ["on"] = on }, CallTimeout, _cts.Token); }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AgentLog.Warn($"工作进程没有确认暂停安全界面：{ex.Message}");
            if (on) Finish("工作进程没有确认暂停安全界面");
        }
    }

    /// <summary>这一帧安全界面、锁屏的画面（或声音）能不能发。</summary>
    private bool ApprovesFrame(RemoteDesktopKind kind)
    {
        lock (_authority)
        {
            if (_finished.Task.IsCompleted || _suspended || kind is not (RemoteDesktopKind.SecurePrompt or RemoteDesktopKind.LockScreen)) return false;
            if (!DesktopPolicy.Decide(kind, Request.Mode, Request.Consent, _grant).See) return false;
            // UAC 只给没锁的会话：服务收到了锁定通知（还没确认解锁）、或者锁屏标志不是"没锁"，都不批（那可能是锁屏，这次远程不一定能看）
            return kind != RemoteDesktopKind.SecurePrompt
                || !SessionLockNotice.IsHeld(_session) && _console.Info(_session).Lock == ConsoleSession.LockState.Unlocked;
        }
    }

    private void OnDesktopReport(JsonObject message)
    {
        var sequence = message["generation"]!.GetValue<int>();
        var kind = (RemoteDesktopKind)message["kind"]!.GetValue<int>();
        DesktopAccess access;
        bool invalidate;
        lock (_authority)
        {
            access = DesktopPolicy.Decide(kind, Request.Mode, Request.Consent, _grant);
            if (_suspended && kind != RemoteDesktopKind.Normal) access = DesktopAccess.None;
            if (!AuditFields.Next(_desktopSequence, sequence)) invalidate = false;
            else
            {
                _desktopSequence = sequence;
                var state = (kind, access.See && message["see"]!.GetValue<bool>(), access.Operate && message["operate"]?.GetValue<bool>() == true);
                invalidate = state != (RemoteDesktopKind.Normal, true, true);
                _desktopState = state;
            }
        }
        // 不在平常桌面上能操作了：界面进程那边还排着没写的剪贴板作废
        if (invalidate) ui.InvalidateClipboard();
        _audit.Desktop(sequence, kind, access.See && message["see"]!.GetValue<bool>(), access.Operate && message["operate"]?.GetValue<bool>() == true);
    }

    /// <summary>剪贴板请求：控制模式、这次远程还在、带的桌面状态编号就是最后报的那次、那次是平常桌面上能操作。</summary>
    private bool ClipboardAllowed(JsonObject message)
    {
        lock (_authority)
            return !_finished.Task.IsCompleted && Request.Mode == RemoteSessionMode.Control
                && message["desktop"]?.GetValue<int>() is { } sequence && sequence == _desktopSequence
                && _desktopState == (RemoteDesktopKind.Normal, true, true);
    }
}
