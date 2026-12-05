using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Ui;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 界面进程（PrivateChat.Agent.exe --helper 管道名 服务进程号）：服务以登录用户的身份在控制台会话里起，跑的就是普通模式的托盘界面
/// （<see cref="TrayUi"/>，服务模式：没有"退出"和"开机自启"）。服务通过管道叫它显示状态、设备码、同意窗口、红条、自动升级的"正在更新"，读写剪贴板；
/// 它把"断开"、显示器变化报回去，"检查更新"叫服务去查（服务下载、核对签名、换版本，进度发回来显示）。
/// "重新设置"要管理员：以管理员身份起 --configure（服务只认管理员给的服务器地址）。
/// 管道断了（服务停了、升级、换了控制台会话）就退出，服务会再起。日志在 %LOCALAPPDATA%\PrivateChat\Agent\helper.log。
/// </summary>
internal static partial class HelperProcess
{
    /// <param name="headlessDir">开发模式（--service-dev）：用无界面的 HeadlessUi，设备码、状态写到这个目录，同意由 consent 决定。</param>
    public static int Run(string pipe, int servicePid, string? headlessDir = null, string consent = "ignore")
    {
        var dataDir = headlessDir ?? AgentConfig.DefaultDirectory;
        if (headlessDir is not null) Console.OutputEncoding = System.Text.Encoding.UTF8;
        AgentLog.Init(dataDir, console: headlessDir is not null, fileName: "helper.log");
        AgentLog.Info($"界面进程启动（进程 {Environment.ProcessId}，会话 {ConsoleSession.CurrentProcessSession()}）");
        if (headlessDir is not null)
        {
            if (!HeadlessAllowed(servicePid))
            {
                AgentLog.Error("无界面的界面进程只给开发模式用（测试钩子没开、或者起它的是真服务），不启动", new InvalidOperationException("--headless-ui"));
                return 1;
            }
            return RunHeadless(pipe, servicePid, new HeadlessUi(headlessDir, null, consent));
        }
        ApplicationConfiguration.Initialize();
        using var tray = new TrayUi(dataDir, serviceMode: true);
        StartPresence();
        PipeChannel channel;
        try
        {
            // 放到线程池上连再等：这个线程上已经有托盘（WinForms 的同步上下文），ConnectAsync 里的 await 会想回到这个线程接着跑，
            // 而这个线程正堵在这里等它、消息循环还没开始 —— 互相等死，托盘一直"正在启动"、菜单点了不收（2026-11-26 在虚拟机里真装服务时碰到；
            // 开发模式 --service-dev 用的是没有同步上下文的 HeadlessUi，所以 e2e 没测出来）
            channel = Task.Run(() => PipeChannel.ConnectAsync(pipe, servicePid, TokenImpersonationLevel.Identification, 20_000, CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AgentLog.Error("连不上服务", ex);
            return 1;
        }
        // 下载进度（手动检查的、自动升级的"正在更新"）按收到的先后处理（别的通知各自排到线程池上，进度条会来回跳）
        var peer = new PipePeer(channel, (cmd, message) => Handle(tray, cmd, message, tray.Exit),
            orderedNotifications: [ServiceUpdateCheck.Progress, UpdateDisplayMessage.Command]);
        tray.DisconnectRequested += () => _ = Notify("disconnect", null);
        tray.SetupRequested += Configure;
        tray.BindServiceUpdateCheck(ct => CheckUpdateAsync(peer, ct), CancellationToken.None);
        EventHandler displayChanged = (_, _) => _ = Notify("screens", ScreenList());
        SystemEvents.DisplaySettingsChanged += displayChanged;
        _ = Notify("screens", ScreenList());
        _ = Task.Run(async () =>
        {
            await peer.RunAsync(CancellationToken.None);
            AgentLog.Info("和服务的管道断了，界面进程退出");
            tray.Exit();
        });
        Application.Run(tray.Context);
        SystemEvents.DisplaySettingsChanged -= displayChanged;
        channel.Dispose();
        return 0;

        async Task Notify(string cmd, JsonObject? body)
        {
            try { await peer.NotifyAsync(cmd, body, CancellationToken.None); }
            catch (Exception ex) { AgentLog.Warn($"发给服务失败（{cmd}）：{ex.Message}"); }
        }
    }

    /// <summary>开发模式：同样的管道协议，界面是 HeadlessUi（没有消息循环，管道断了就退出）。</summary>
    private static int RunHeadless(string pipe, int servicePid, IAgentUi ui)
    {
        try
        {
            using var channel = PipeChannel.ConnectAsync(pipe, servicePid, TokenImpersonationLevel.Identification, 20_000, CancellationToken.None).GetAwaiter().GetResult();
            var peer = new PipePeer(channel, (cmd, message) => Handle(ui, cmd, message, () => Environment.Exit(0)));
            ui.DisconnectRequested += () => _ = peer.NotifyAsync("disconnect", null, CancellationToken.None);
            _ = peer.NotifyAsync("screens", ScreenList(), CancellationToken.None);
            peer.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            AgentLog.Error("界面进程出错", ex);
            return 1;
        }
        return 0;
    }

    private static readonly Dictionary<Guid, CancellationTokenSource> Consents = [];
    private static readonly Lock ConsentGate = new();

    /// <summary>服务发来的一条（托盘和无界面两种界面共用）。</summary>
    private static async Task<JsonObject?> Handle(IAgentUi ui, string cmd, JsonObject message, Action quit)
    {
        switch (cmd)
        {
            case "setState":
                ui.SetState(Enum.Parse<AgentState>(message["state"]!.GetValue<string>()), message["detail"]?.GetValue<string>() ?? "");
                return null;
            case "showDeviceCode":
                ui.ShowDeviceCode(message["code"]?.GetValue<string>(), message["server"]?.GetValue<string>());
                return null;
            case "showConnectionProblem":
                ui.ShowConnectionProblem(message["problem"] is JsonObject problem ? PipePeer.Body<ConnectionProblem>(problem) : null, message["server"]?.GetValue<string>());
                return null;
            case "showBanner":
                ui.ShowBanner(message["request"] is JsonObject banner ? PipePeer.Body<AgentSessionRequest>(banner) : null);
                return null;
            case "secureDesktop":
                if (ui is TrayUi tray) tray.ShowSecureCeiling(message["ceiling"]?.GetValue<int>() ?? 0);
                return [];
            case ServiceUpdateCheck.Progress:
                if (ui is TrayUi updating && ServiceUpdateCheck.ReadProgress(message) is { } progress) updating.ReportServiceUpdate(progress);
                return null;
            case UpdateDisplayMessage.Command:
                // 自动升级的"正在更新"小窗口（经接口调：无界面的什么都不做）；格式不对的不显示
                if (UpdateDisplayMessage.Read(message) is { } display) ui.ShowUpdate(display);
                return null;
            case "askConsent":
            {
                var request = PipePeer.Body<AgentSessionRequest>((JsonObject)message["request"]!);
                using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, request.ExpiresInSeconds)));
                lock (ConsentGate) Consents[request.SessionId] = cancel;
                try
                {
                    var answer = await ui.AskConsentAsync(request, message["offerUac"]?.GetValue<bool>() == true, cancel.Token);
                    return new JsonObject { ["answer"] = answer?.Accept, ["allowUac"] = answer?.AllowUac ?? false };
                }
                finally
                {
                    lock (ConsentGate) Consents.Remove(request.SessionId);
                }
            }
            case "cancelConsent":
            {
                if (Guid.TryParse(message["sessionId"]?.GetValue<string>(), out var id))
                    lock (ConsentGate)
                        if (Consents.TryGetValue(id, out var cancel)) cancel.Cancel();
                return null;
            }
            case "readClipboard":
                return await ReadClipboardAsync(ui, message);
            case "writeClipboard":
                await WriteClipboardAsync(ui, message);
                return [];
            case "clipboardEpoch" or "lock" or "lastInput" or "presence" or "showRemoteNotice":
                return await HandleLockScreen(ui, cmd, message);
            case "quit":
                quit();
                return null;
            default:
                throw new InvalidOperationException($"不认识的命令 {cmd}");
        }
    }

    /// <summary>显示器列表（物理像素：Program 设了 Per-Monitor V2），和普通模式下远程用的那份一样（编号 = Screen.AllScreens 的顺序）。</summary>
    private static JsonObject ScreenList() => new()
    {
        ["screens"] = new JsonArray([.. GdiScreenSource.List().Select(s => (JsonNode)new JsonObject
        {
            ["x"] = s.Bounds.X, ["y"] = s.Bounds.Y, ["width"] = s.Bounds.Width, ["height"] = s.Bounds.Height,
            ["primary"] = s.IsPrimary, ["device"] = s.DeviceName,
        })]),
    };

    /// <summary>
    /// 托盘"检查更新…"：叫服务查一次（下载、核对签名、换版本都是服务以 SYSTEM 做的），等它回一句结果，进度另外发过来。
    /// 人关了窗口（ct）、或者等太久：叫服务把这次停下。不用 ct.Register 发（取消时先跑的是 CallAsync 里的回调，会把后注册的撤掉，
    /// 见 HelperBridgeUi.AskConsentAsync）。
    /// </summary>
    private static async Task<string> CheckUpdateAsync(PipePeer peer, CancellationToken ct)
    {
        JsonObject reply;
        try
        {
            reply = await peer.CallAsync(ServiceUpdateCheck.Request, null, ServiceUpdateCheck.ReplyTimeout, ct);
        }
        catch (Exception ex) when (ex is TimeoutException || (ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            try { await peer.NotifyAsync(ServiceUpdateCheck.Cancel, null, CancellationToken.None); }
            catch (Exception notify) { AgentLog.Warn($"发给服务失败（{ServiceUpdateCheck.Cancel}）：{notify.Message}"); }
            throw;
        }
        catch (IOException)
        {
            // 管道断了：多半是新版本装好了、服务正在重启（界面进程马上也会退出，服务会再起一个）
            throw new IOException("和服务的连接断了（服务可能正在重新启动），请稍后再看。");
        }
        return ServiceUpdateCheck.ReadReply(reply);
    }

    /// <summary>"重新设置"：以管理员身份起 --configure（要电脑前的人点一次 UAC）。</summary>
    private static void Configure()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--configure") { UseShellExecute = true, Verb = "runas" });
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            MessageBox.Show("重新设置要管理员同意（这台电脑的远程协助装成了系统服务，服务器地址只有管理员能改）。", "PrivateChat 远程协助");
        }
        catch (Exception ex)
        {
            AgentLog.Error("起不来设置程序", ex);
        }
    }
}
