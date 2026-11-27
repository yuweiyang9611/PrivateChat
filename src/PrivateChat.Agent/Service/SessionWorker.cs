using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Audio;
using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Agent.Ui;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务开始一次远程时交给工作进程的东西（管道只有 SYSTEM 能连，设备令牌只在内存里过）。
/// UsePattern / BusyPattern / DryInputPath / TestElevatedRegion / TestDesktopPath 是自动化测试用的（测试脚本扮演服务；--service-dev 的参数），
/// 工作进程只在 PRIVATECHAT_AGENT_TEST=1、而且自己不是以 SYSTEM 跑的时候认（见 <see cref="SessionWorker.TestSeamsAllowed"/>）。
/// TestElevatedRegion："right" = 主显示器的右半边当作管理员权限的窗口（<see cref="RegionTargetProbe"/>）。
/// Grant：这次远程在锁屏、UAC 上最多能到哪一步（服务定的；没给 = 什么都不给，只有平常的桌面）。
/// TestDesktopPath：假的输入桌面（<see cref="FileDesktopProbe"/>：每次都读这个文件，测试脚本改它来装成锁屏、UAC）。
/// 后加的字段都放在最后、带默认值（服务和工作进程是同一个 exe，缺了就是 null）。
/// </summary>
internal sealed record WorkerStart(
    AgentSessionRequest Request,
    ServerInfo Server,
    IReadOnlyList<string> ValidatedOutputs,
    IReadOnlyList<ValidatedEncoder> ValidatedEncoders,
    bool UsePattern = false,
    bool BusyPattern = false,
    string? DryInputPath = null,
    string? TestElevatedRegion = null,
    SecureDesktopGrant? Grant = null,
    string? TestDesktopPath = null, int TestHoldFreshMs = 0, long LockUntil = 0);

/// <summary>
/// 工作进程（PrivateChat.Agent.exe --session-worker 管道名 服务进程号）：服务每次远程以 SYSTEM 在控制台会话里起一个，
/// 里面跑的就是普通模式下的 <see cref="SessionRunner"/>（截屏、编码、中继和快速线路、声音、键鼠），剪贴板经服务转给界面进程。
/// 服务说停（stop）、管道断了、服务进程没了，都收掉会话退出——不会留下一个没人管的 SYSTEM 进程在截屏。
/// 管道协议（<see cref="PipePeer"/>）：服务 → 工作进程 start{WorkerStart}、stop；工作进程 → 服务 finished{reason}（通知）、readClipboard、writeClipboard{text}。
/// </summary>
internal static class SessionWorker
{
    public static int Run(string pipe, int servicePid, string logDir, bool console = false)
    {
        if (console) Console.OutputEncoding = System.Text.Encoding.UTF8;
        AgentLog.Init(logDir, console, fileName: $"worker-{Environment.ProcessId}.log");
        AgentLog.Info($"工作进程启动（进程 {Environment.ProcessId}，会话 {ConsoleSession.CurrentProcessSession()}）");
        using var stop = new CancellationTokenSource();
        WatchService(servicePid, stop);
        SessionRunner? runner = null;
        SecureDesktopGrant? pendingLimit = null;
        long lockUntil = 0;
        var gate = new SemaphoreSlim(1, 1);
        try
        {
            using var channel = PipeChannel.ConnectAsync(pipe, servicePid, TokenImpersonationLevel.Identification, 20_000, stop.Token).GetAwaiter().GetResult();
            PipePeer? peer = null;
            peer = new PipePeer(channel, async (cmd, message) =>
            {
                switch (cmd)
                {
                    case "start":
                    {
                        var start = PipePeer.Body<WorkerStart>(message);
                        await gate.WaitAsync();
                        try
                        {
                            if (runner is not null) throw new InvalidOperationException("已经在远程了");
                            if (pendingLimit is { } limit) start = start with { Grant = (start.Grant ?? SecureDesktopGrant.None).Restrict(limit) };
                            runner = Create(start, new WorkerUi(peer!), peer!);
                            runner.AnnounceLock(Math.Max(lockUntil, start.LockUntil));
                            runner.Start();
                        }
                        finally
                        {
                            gate.Release();
                        }
                        var started = runner;
                        _ = started.Finished.ContinueWith(async t =>
                        {
                            try { await peer!.NotifyAsync("finished", new JsonObject { ["reason"] = t.Result }, CancellationToken.None); }
                            catch (Exception) { }
                        }, TaskScheduler.Default);
                        AgentLog.Info($"远程会话开始：{start.Request.SessionId}（{start.Request.ControllerName}，{start.Request.Mode}）");
                        return [];
                    }
                    case "sessionLock":
                        await gate.WaitAsync();
                        try
                        {
                            lockUntil = Math.Max(lockUntil, message["until"]!.GetValue<long>());
                            runner?.AnnounceLock(lockUntil);
                        }
                        finally { gate.Release(); }
                        return [];
                    case "restrict":
                        var reduction = PipePeer.Body<SecureDesktopGrant>(message);
                        await gate.WaitAsync();
                        try
                        {
                            pendingLimit = pendingLimit?.Restrict(reduction) ?? reduction;
                            runner?.RestrictGrant(pendingLimit);
                            AgentLog.Info($"工作进程已收紧远程上限：服务器 {pendingLimit.ServerLevel}，本机 {pendingLimit.LocalCeiling}");
                        }
                        finally { gate.Release(); }
                        return [];
                    case "stop":
                        await StopAsync();
                        // 先让回答发出去再断
                        _ = Task.Delay(200).ContinueWith(_ => stop.Cancel(), TaskScheduler.Default);
                        return [];
                    default:
                        throw new InvalidOperationException($"不认识的命令 {cmd}");
                }
            });
            peer.RunAsync(stop.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AgentLog.Error("工作进程出错", ex);
        }
        catch (OperationCanceledException) { }
        StopAsync().GetAwaiter().GetResult();
        AgentLog.Info("工作进程退出");
        return 0;

        async Task StopAsync()
        {
            await gate.WaitAsync();
            try
            {
                if (runner is { } r)
                {
                    runner = null;
                    await r.DisposeAsync();
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private static SessionRunner Create(WorkerStart start, IAgentUi ui, PipePeer peer)
    {
        var test = TestSeamsAllowed();
        var pattern = test && (start.UsePattern || start.BusyPattern);
        var dryInput = test ? start.DryInputPath : null;
        var outputs = start.ValidatedOutputs.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
        // 以 SYSTEM 注入时 Windows 不再挡管理员权限的窗口：按普通模式的规矩自己挡（InputTargetFilter）
        var filter = new InputTargetFilter(TargetProbe(test ? start.TestElevatedRegion : null, dryInput is not null, pattern));
        // 键鼠在单独的线程上注入（InputPump）：没送进去的松开记着，之后再发
        var input = new InputController(dryInput is not null ? new DryRunInputSink(dryInput) : new SendInputSink(), filter, keepFailedUps: true);
        var own = ConsoleSession.CurrentProcessSession();
        // desktop-watch 怎么看输入桌面：测试钩子按文件来；测试画面一直是平常的桌面（和以前一样，测试画面不查锁屏）；真屏幕问 Windows
        var desktopFile = test && start.TestDesktopPath is { Length: > 0 } path ? new FileDesktopProbe(path, own) : null;
        if (desktopFile is not null) AgentLog.Info($"测试：输入桌面按文件 {start.TestDesktopPath} 来（--test-desktop）");
        IDesktopProbe probe = desktopFile is not null ? desktopFile : pattern ? new ConstantProbe(own) : new SystemDesktopProbe(own);
        // 键鼠线程挂在哪个桌面上：真注入时是 DesktopFollower（这一步只认 Default，不切桌面）；键鼠只写日志、测试画面时用假的，不碰 SetThreadDesktop
        // （有假的输入桌面时，假的 attacher 也按它说现在的输入桌面叫什么）
        Func<IDesktopAttacher> attacher = dryInput is not null || pattern
            ? () => new FakeDesktopAttacher(desktopFile is null ? null : desktopFile.InputDesktopName)
            : () => new DesktopFollower();
        IFrameSource Source() => !pattern ? ScreenCaptures.Create(outputs) : new DesktopPatternSource(
            start.BusyPattern ? new BusyPatternSource() : new TestPatternSource(), start.TestHoldFreshMs);
        IAudioSource Audio() => pattern ? new TestToneSource() : new WasapiLoopback();
        return new SessionRunner(start.Request, start.Server, Source, () => start.ValidatedEncoders, Audio, input, ui,
            new ServiceSession(filter, own, attacher, probe, start.Grant ?? SecureDesktopGrant.None,
                ct => ConfirmFrame(peer, ct),
                (generation, kind, see, operate) => peer.NotifyAsync("desktop", new JsonObject
                {
                    ["generation"] = generation, ["kind"] = (int)kind, ["see"] = see, ["operate"] = operate,
                }, CancellationToken.None), async ct =>
                {
                    var reply = await peer.CallAsync("sendSas", null, TimeSpan.FromSeconds(5), ct);
                    return reply["ok"]?.GetValue<bool>() == true ? null : reply["reason"]?.GetValue<string>() ?? "这次远程不能按 Ctrl+Alt+Del";
                }));
    }

    private static bool ConfirmFrame(PipePeer peer, CancellationToken ct)
    {
        try { return peer.CallAsync("secureFrame", null, TimeSpan.FromSeconds(2), ct).GetAwaiter().GetResult()["see"]?.GetValue<bool>() == true; }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or PipeCallException or ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// 工作进程的测试钩子（测试画面、键鼠写日志、假的管理员窗口，以后加的也一样）只在 PRIVATECHAT_AGENT_TEST=1、
    /// 而且这个进程不是以 SYSTEM 跑的时候认：真服务起的工作进程都是 SYSTEM，机器级的环境变量漏进 SYSTEM 的环境里也打不开它们；
    /// 开发模式（--service-dev）的工作进程以当前用户跑。
    /// </summary>
    internal static bool TestSeamsAllowed()
    {
        if (Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST") != "1") return false;
        using var self = WindowsIdentity.GetCurrent();
        return !self.IsSystem;
    }

    /// <summary>键鼠落到哪个窗口上：真电脑上问 Windows；键鼠只写日志时一律当平常的窗口；测试钩子 right 时右半边是假的管理员窗口。</summary>
    private static IInputTargetProbe TargetProbe(string? elevated, bool dryInput, bool pattern)
    {
        if (elevated == "right")
        {
            // 测试画面的主显示器在 (0, 0)、1280×720；真屏幕用系统的主显示器（这个进程按每个显示器的 DPI 算，是物理像素）
            var primary = pattern ? TestPatternSource.PrimaryBounds : Screen.PrimaryScreen?.Bounds ?? Rectangle.Empty;
            AgentLog.Info($"测试：主显示器的右半边当作管理员权限的窗口（--test-elevated right，主显示器 {primary.Width}×{primary.Height}）");
            return new RegionTargetProbe(primary);
        }
        if (elevated is not null) AgentLog.Warn($"测试：不认识的 --test-elevated {elevated}（只有 right），不装假的管理员窗口");
        return dryInput ? new FixedTargetProbe() : new WindowsTargetProbe();
    }

    /// <summary>服务进程没了就退出（会话 0 的作业对象装不了控制台会话里的进程，只能自己看着）。</summary>
    private static void WatchService(int servicePid, CancellationTokenSource stop)
    {
        var handle = Native.OpenProcess(Native.SYNCHRONIZE, false, (uint)servicePid);
        if (handle == IntPtr.Zero)
        {
            AgentLog.Warn($"打不开服务进程 {servicePid}（{Marshal.GetLastWin32Error()}），只靠管道断开来退出");
            return;
        }
        var thread = new Thread(() =>
        {
            Native.WaitForSingleObject(handle, -1);
            Native.CloseHandle(handle);
            AgentLog.Warn("服务进程没了，工作进程退出");
            stop.Cancel();
            // 收尾最多等 5 秒，还不走就直接退出
            Thread.Sleep(5000);
            Environment.Exit(2);
        }) { IsBackground = true, Name = "service-watch" };
        thread.Start();
    }

    /// <summary>工作进程里的"界面"：只有剪贴板用得上，经服务转给登录用户的界面进程（没人登录时读不到、写不了）。</summary>
    private sealed class WorkerUi(PipePeer peer) : IAgentUi
    {
        private static readonly TimeSpan ClipboardTimeout = TimeSpan.FromSeconds(5);

        public event Action? DisconnectRequested { add { } remove { } }
        public event Action? SetupRequested { add { } remove { } }

        public async Task<string?> ReadClipboardAsync()
            => (await peer.CallAsync("readClipboard", null, ClipboardTimeout, CancellationToken.None))["text"]?.GetValue<string>();

        public Task WriteClipboardAsync(string text)
            => peer.CallAsync("writeClipboard", new JsonObject { ["text"] = text }, ClipboardTimeout, CancellationToken.None);

        public Task<string?> AskSetupAsync(string? error, CancellationToken ct) => Task.FromResult<string?>(null);
        public void ShowDeviceCode(string? code, string? serverUrl) { }
        public void SetState(AgentState state, string detail) { }
        public void ShowConnectionProblem(ConnectionProblem? problem, string? serverUrl) { }
        public Task<bool?> AskConsentAsync(AgentSessionRequest request, CancellationToken ct) => Task.FromResult<bool?>(null);
        public void ShowBanner(AgentSessionRequest? request) { }
    }

    private static class Native
    {
        public const uint SYNCHRONIZE = 0x00100000;

        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll")] public static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
    }
}
