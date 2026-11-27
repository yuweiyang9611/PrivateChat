using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 管理管道（\\.\pipe\PrivateChat.Agent.Admin）：安装程序、"重新设置"（--configure）、卸载程序跟服务说话的地方。
/// 只有 SYSTEM 和提权后的管理员能连（DACL 里的 Administrators 只对提权后的令牌生效；连上后还以对方身份再核对一次是不是提权的管理员）。
/// 服务器地址决定服务装哪个版本、以 SYSTEM 跑什么，所以只能从这里改。命令：
///   status → {version, state, ceiling}；setup {text} → 换成这个配置串（核对、保存好才回 {saved}）；
///   getSecureDesktop → {ceiling, sasAllowed}；setSecureDesktop {ceiling} → 存本机上限，回 {ceiling, propagated}。
/// 一次只处理一个连接；名字被别人先占了（服务重启的空档里）建不起来就过一会儿再试，不让服务崩。
/// </summary>
internal sealed class AdminPipe(HelperBridgeUi bridge, Func<string> state, SecureDesktopSettings settings, Func<PrivateChat.Contracts.Remote.SecureDesktopLevel, Task> changed)
{
    public const string Name = "PrivateChat.Agent.Admin";

    public async Task RunAsync(CancellationToken ct)
    {
        var security = PipeChannel.Security(PipeChannel.LocalSystem, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        while (!ct.IsCancellationRequested)
        {
            try { await ServeOwnedAsync(security, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                AgentLog.Warn($"管理管道出错，1 秒后再试：{ex.Message}");
                await Task.Delay(1000, ct);
            }
        }
    }

    private async Task ServeOwnedAsync(PipeSecurity security, CancellationToken ct)
    {
        NamedPipeServerStream Listen(bool first) => NamedPipeServerStreamAcl.Create(Name, PipeDirection.InOut, 2,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None),
            64 * 1024, 64 * 1024, security);
        var next = Listen(true);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await next.WaitForConnectionAsync(ct);
                await using var channel = new PipeChannel(next);
                // 已连接的一端还开着时先占好下一端。普通用户没有创建同名实例的权限。
                next = Listen(false);
                try
                {
                    if (ElevatedRequester(channel) is not { } requester)
                    {
                        AgentLog.Warn($"管理管道：进程 {channel.RemoteProcessId} 不是提权后的管理员，断开");
                        continue;
                    }
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromMinutes(2));
                    var peer = new PipePeer(channel, (cmd, message) => HandleAsync(cmd, message, requester, timeout.Token));
                    await peer.RunAsync(timeout.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AgentLog.Warn($"管理管道出错：{ex.Message}");
                }
            }
        }
        finally { await next.DisposeAsync(); }
    }

    private async Task<JsonObject?> HandleAsync(string cmd, JsonObject message, string requester, CancellationToken ct)
    {
        switch (cmd)
        {
            case "status":
                return new JsonObject { ["version"] = AgentService.Version, ["state"] = state(), ["ceiling"] = (int)settings.Read() };
            case "getSecureDesktop":
                return new JsonObject { ["ceiling"] = (int)settings.Read(), ["sasAllowed"] = SasPolicy.AllowsServices(SasPolicy.Read()) };
            case "setSecureDesktop":
                return await SetCeilingAsync(message["ceiling"]?.GetValue<int>() ?? -1);
            case "setup":
            {
                var text = message["text"]?.GetValue<string>() ?? "";
                if (!AgentConfig.TryParseSetup(text, out _, out _, out _)) throw new InvalidOperationException("配置串或服务器地址不对");
                AgentLog.Info("管理员给了新的配置串，重新设置");
                await bridge.AdminSetup(text, requester).WaitAsync(ct);
                return new JsonObject { ["saved"] = true };
            }
            default:
                throw new InvalidOperationException($"不认识的命令 {cmd}");
        }
    }

    private readonly Lock _settingsLock = new();

    /// <summary>
    /// 存好上限，再等正在跑的远程用上（工作进程确认了新的上限、或者没确认就收掉了这次远程），最多等 5 秒；
    /// "propagated" 只在等到了才是 true（等不到的话工作进程手里的租约带着旧版本号，几秒内自己就停）。
    /// </summary>
    private async Task<JsonObject?> SetCeilingAsync(int level)
    {
        Task<bool> notify;
        lock (_settingsLock)
        {
            settings.Write(level);
            var saved = settings.Read();
            if ((int)saved != level) throw new IOException("没有读回刚保存的上限");
            SessionAudit.Write($"本机的远程上限改为 {level}");
            bridge.SecureDesktopChanged(saved);
            notify = PropagateAsync(saved);
        }
        var done = await Task.WhenAny(notify, Task.Delay(TimeSpan.FromSeconds(5))) == notify && await notify;
        return new JsonObject { ["ceiling"] = level, ["propagated"] = done };
    }

    private async Task<bool> PropagateAsync(PrivateChat.Contracts.Remote.SecureDesktopLevel saved)
    {
        try { await changed(saved); return true; }
        catch (Exception ex)
        {
            AgentLog.Warn($"上限已保存，通知远程会话或服务器失败：{ex.Message}");
            return false;
        }
    }

    /// <summary>以连上来的进程的身份看它的令牌：提权了、而且是管理员组的。</summary>
    private static string? ElevatedRequester(PipeChannel channel)
    {
        string? sid = null;
        channel.RunAsClient(() =>
        {
            // 以对方的身份查（CheckTokenMembership 用这个线程现在的模拟令牌，不用复制令牌）
            using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (Elevation.IsAdministrator() == true || identity.IsSystem)
                sid = identity.User?.Value;
        });
        return sid;
    }

    /// <summary>管理员这边（安装程序、--configure）：连上服务的管理管道（等它起来，最多 timeout）。</summary>
    public static async Task<PipePeer> ConnectAsync(TimeSpan timeout, CancellationToken ct)
    {
        // 服务端必须是服务进程本身：服务没在跑的空档里别人先占了这个名字，配置串（含 Access 密钥）就会交到它手里
        var servicePid = ServiceControl.ProcessId(ServicePaths.ServiceName) ?? throw new InvalidOperationException("远程协助服务没在运行");
        var channel = await PipeChannel.ConnectAsync(Name, servicePid, TokenImpersonationLevel.Identification, (int)timeout.TotalMilliseconds, ct);
        var peer = new PipePeer(channel, (_, _) => Task.FromResult<JsonObject?>(null));
        _ = peer.RunAsync(ct);
        return peer;
    }
}
