using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

public sealed partial class SessionRunner
{
    private readonly SasThrottle _sas = new();
    private long _winlogonObservedAt = -1;
    private int _sasPresses;

    private RemoteFeatures SecureAttentionFeature()
    {
        if (_service?.SendSas is null) return RemoteFeatures.None;
        lock (_desktop) return SecureAttention.Granted(Request, _grant) ? RemoteFeatures.SecureAttention : RemoteFeatures.None;
    }

    private void RequestSecureAttention(GateStamp stamp)
    {
        var send = _service?.SendSas;
        int desktop;
        long lockGeneration;
        lock (_desktop)
        {
            var gate = _gate!;
            if (send is null || !gate.ViewerAcks || !_peer || _cts.IsCancellationRequested || !SecureAttention.Granted(Request, _grant)
                || !stamp.FenceOpen || stamp != gate.Snapshot() || !gate.Access.Operate || !gate.CanSee())
            {
                Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, "这次远程不允许按 Ctrl+Alt+Del"));
                return;
            }
            if (!_sas.TryTake(Environment.TickCount64))
            {
                Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, "请稍等两秒再按 Ctrl+Alt+Del"));
                return;
            }
            // 按的时候报给服务的是第几次桌面状态：服务那边已经收到更新的（换了界面）就不发
            ReportDesktop(gate);
            desktop = _auditSequence - 1;
            lockGeneration = _lockGeneration;
            _sasPresses++;
        }
        _ = DispatchAsync();

        async Task DispatchAsync()
        {
            try
            {
                var sentAt = Environment.TickCount64;
                if (await send(desktop, lockGeneration, _cts.Token) is { } reason)
                    Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, reason));
                else
                {
                    await Task.Delay(SasThrottle.IntervalMs, _cts.Token);
                    lock (_desktop)
                        if (_winlogonObservedAt < sentAt) AgentLog.Info("请求 Ctrl+Alt+Del 后两秒未观察到 Windows 安全界面");
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            catch (Exception) { Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, "这台电脑没有确认 Ctrl+Alt+Del 请求")); }
        }
    }
}
