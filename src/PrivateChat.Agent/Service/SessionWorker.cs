using System.Collections.Frozen;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;
using PrivateChat.Agent.Audio;
using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Agent.Telemetry;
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
/// TestDesktopPath：假的输入桌面（<see cref="FileDesktopProbe"/>：每次都读这个文件，测试脚本改它来装成锁屏、UAC；里面的 physical 计数装成电脑前有人动了键鼠）。
/// LockGeneration、LockHeld：服务手里这个会话"按锁屏算"的那一份（见 Platform/SessionLockNotice），之后有变化经 sessionLock 通知。
/// AuthoritySeq、SecureSuspended：服务的权限状态（编号只增；暂停 = 和服务器的连接断了、重连后的补发还没用上），之后经 authority 通知，
/// 服务每秒再送一次当租约（4 秒收不到就当作暂停）。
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
    string? TestDesktopPath = null, int TestHoldFreshMs = 0, long LockGeneration = 0, bool LockHeld = false, bool SecureSuspended = false,
    long AuthoritySeq = 0, long GrantRevision = 0, long LeaseExpiresAt = long.MaxValue, string? Owner = null, ConsoleLogin? Approved = null,
    SessionFinalTarget? FinalTarget = null);

/// <summary>
/// 工作进程（PrivateChat.Agent.exe --session-worker 管道名 服务进程号）：服务每次远程以 SYSTEM 在控制台会话里起一个，
/// 里面跑的就是普通模式下的 <see cref="SessionRunner"/>（截屏、编码、中继和快速线路、声音、键鼠），剪贴板经服务转给界面进程。
/// 服务说停（stop）、管道断了、服务进程没了，都收掉会话退出——不会留下一个没人管的 SYSTEM 进程在截屏。
/// 管道协议（<see cref="PipePeer"/>）：服务 → 工作进程 start{WorkerStart}、quiesce（键鼠都不再发，回 {lastOperatedAt, permit}）、stop{unlockedByRemote, relocked}、
/// restrict{上限}、sessionLock{generation, held}、authority{seq, suspended}（通知，也是租约）；
/// 工作进程 → 服务 finished{reason}、desktop{generation, kind, see, operate}、lockOperated{at, permit}（这几样是通知），
/// lockOperating{at}（锁屏上操作之前问，回 {ok}）、secureFrame{kind}（回 {see}）、sendSas{actionId, expires, desktop, lockGeneration}（回 {ok, reason}）、
/// readClipboard{desktop}、writeClipboard{text, desktop}（desktop：工作进程最后报的是第几次桌面状态，服务对不上就不转）。
/// </summary>
internal static class SessionWorker
{
    internal const string LoginRefused = "当前账户没有同意这次远程。";
    public static int Run(string pipe, int servicePid, string logDir, bool console = false)
    {
        if (console) Console.OutputEncoding = System.Text.Encoding.UTF8;
        AgentLog.Init(logDir, console, fileName: $"worker-{Environment.ProcessId}.log");
        AgentLog.Info($"工作进程启动（进程 {Environment.ProcessId}，会话 {ConsoleSession.CurrentProcessSession()}）");
        bool systemWorker;
        using (var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query))
        {
            systemWorker = identity.IsSystem;
            LogPrivilegeCount(identity.AccessToken);
        }
        using var stop = new CancellationTokenSource();
        WatchService(servicePid, stop);
        SessionRunner? runner = null;
        SecureDesktopGrant? pendingLimit = null;
        long pendingRevision = 0;
        (long Generation, bool Held)? lockHold = null;
        (long Seq, bool Suspended, long Revision, long Expires)? authority = null;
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
                            var startRevision = Math.Max(pendingRevision, start.GrantRevision);
                            var ui = new WorkerUi(peer!);
                            runner = Create(start, ui, peer!, systemWorker, systemWorker ? ServicePaths.DataDir : logDir,
                                stop.Token, () => runner!.Finish(LoginRefused));
                            ui.DesktopSequence = () => runner?.DesktopSequence ?? -1;
                            runner.HoldLock(start.LockGeneration, start.LockHeld);
                            if (lockHold is { } hold) runner.HoldLock(hold.Generation, hold.Held);
                            runner.StartRevision(startRevision);
                            runner.ApplyAuthority(start.AuthoritySeq, start.SecureSuspended, start.GrantRevision, start.LeaseExpiresAt);
                            if (authority is { } a) runner.ApplyAuthority(a.Seq, a.Suspended, a.Revision, a.Expires);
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
                            var generation = message["generation"]!.GetValue<long>();
                            if (lockHold is not { } old || generation > old.Generation) lockHold = (generation, message["held"]!.GetValue<bool>());
                            runner?.HoldLock(lockHold.Value.Generation, lockHold.Value.Held);
                        }
                        finally { gate.Release(); }
                        return [];
                    case "authority":
                    {
                        var seq = message["seq"]!.GetValue<long>();
                        var held = message["suspended"]!.GetValue<bool>();
                        await gate.WaitAsync();
                        try
                        {
                            var revision = message["revision"]?.GetValue<long>() ?? 0;
                            var expires = message["expiresAt"]?.GetValue<long>() ?? long.MaxValue;
                            if (authority is not { } old || seq >= old.Seq) authority = (seq, held, revision, expires);
                            runner?.ApplyAuthority(seq, held, revision, expires);
                        }
                        finally { gate.Release(); }
                        return null;
                    }
                    case "quiesce":
                        await gate.WaitAsync();
                        try { return runner?.Quiesce() ?? []; }
                        finally { gate.Release(); }
                    case "restrict":
                        var reduction = PipePeer.Body<SecureDesktopGrant>(message);
                        await gate.WaitAsync();
                        try
                        {
                            pendingLimit = pendingLimit?.Restrict(reduction) ?? reduction;
                            var restrictRevision = message["revision"]?.GetValue<long>() ?? 0;
                            if (restrictRevision > pendingRevision) pendingRevision = restrictRevision;
                            runner?.RestrictGrant(pendingLimit, pendingRevision);
                            AgentLog.Info($"工作进程已收紧远程上限：服务器 {pendingLimit.ServerLevel}，本机 {pendingLimit.LocalCeiling}");
                        }
                        finally { gate.Release(); }
                        return [];
                    case "stop":
                        var report = await StopAsync(message["unlockedByRemote"]?.GetValue<bool>() == true, message["relocked"]?.GetValue<bool>() == true);
                        // 先让回答发出去再断
                        _ = Task.Delay(200).ContinueWith(_ => stop.Cancel(), TaskScheduler.Default);
                        return report;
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

        async Task<JsonObject> StopAsync(bool unlockedByRemote = false, bool relocked = false)
        {
            await gate.WaitAsync();
            try
            {
                if (runner is { } r)
                {
                    runner = null;
                    // 服务定下的锁屏结果写进最后的遥测
                    r.SetSecureOutcome(unlockedByRemote, relocked);
                    await r.DisposeAsync();
                }
                return [];
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private static void LogPrivilegeCount(SafeAccessTokenHandle token)
    {
        Native.GetTokenInformation(token, Native.TokenPrivileges, IntPtr.Zero, 0, out var size);
        if (size >= sizeof(int))
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (Native.GetTokenInformation(token, Native.TokenPrivileges, buffer, size, out _))
                {
                    AgentLog.Info($"工作进程令牌有 {Marshal.ReadInt32(buffer)} 项特权");
                    return;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        AgentLog.Warn($"查不到工作进程令牌的特权数（{Marshal.GetLastWin32Error()}）");
    }

    private static SessionRunner Create(WorkerStart start, IAgentUi ui, PipePeer peer, bool systemWorker, string dataDir, CancellationToken stop, Action refuse)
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
        if (start.Owner is { Length: > 0 } owner)
            probe = new LoginProbe(probe, own, owner, start.Approved, peer, stop, refuse);
        // 键鼠线程挂在哪个桌面上：真注入时是 DesktopFollower（这一步只认 Default，不切桌面）；键鼠只写日志、测试画面时用假的，不碰 SetThreadDesktop
        // （有假的输入桌面时，假的 attacher 也按它说现在的输入桌面叫什么）
        Func<IDesktopAttacher> attacher = dryInput is not null || pattern
            ? () => new FakeDesktopAttacher(desktopFile is null ? null : desktopFile.InputDesktopName)
            : () => new DesktopFollower();
        // 电脑前的人有没有动真的键鼠：测试钩子按文件里的 physical 计数；测试画面、键鼠只写日志时没有；真电脑上用原始输入（Raw Input）
        Func<IPresenceSource> presence = desktopFile is not null ? () => new FilePresence(desktopFile)
            : dryInput is not null || pattern ? () => new NoPresence() : () => new RawInputPresence();
        long sasAction = 0;
        IFrameSource Source() => !pattern ? ScreenCaptures.Create(outputs) : new DesktopPatternSource(
            start.BusyPattern ? new BusyPatternSource() : new TestPatternSource(), start.TestHoldFreshMs);
        IAudioSource Audio() => pattern ? new TestToneSource() : new WasapiLoopback();
        return new SessionRunner(start.Request, start.Server, Source, () => start.ValidatedEncoders, Audio, input, ui,
            new ServiceSession(filter, own, attacher, probe, start.Grant ?? SecureDesktopGrant.None,
                ct => ConfirmFrame(peer, RemoteDesktopKind.SecurePrompt, ct).See,
                (generation, kind, see, operate) => peer.NotifyAsync("desktop", new JsonObject
                {
                    ["generation"] = generation, ["kind"] = (int)kind, ["see"] = see, ["operate"] = operate,
                }, CancellationToken.None), async (desktop, lockGeneration, ct) =>
                {
                    // 带上第几次（和管道的请求编号分开）、几时过期、按的时候是第几次桌面状态、锁屏第几代：服务那边过期了、桌面或锁屏已经换了的都不按
                    // （等不到回音不等于没按下去）
                    var request = new JsonObject
                    {
                        ["actionId"] = Interlocked.Increment(ref sasAction), ["expires"] = Environment.TickCount64 + SasExpiryMs, ["desktop"] = desktop,
                        ["lockGeneration"] = lockGeneration,
                    };
                    JsonObject reply;
                    try { reply = await peer.CallAsync("sendSas", request, TimeSpan.FromSeconds(5), ct); }
                    catch (TimeoutException) { return "这台电脑没有回音，不知道 Ctrl+Alt+Del 按下去没有，请看一下画面"; }
                    return reply["ok"]?.GetValue<bool>() == true ? null : reply["reason"]?.GetValue<string>() ?? "这次远程不能按 Ctrl+Alt+Del";
                },
                (kind, ct) => ConfirmFrame(peer, kind, ct),
                presence,
                (cmd, body) => _ = peer.NotifyAsync(cmd, body, CancellationToken.None),
                (at, ct) => AnnounceLockOperation(peer, at, ct))
            {
                FullTokenValidatedOutputs = systemWorker ? outputs : null,
            }, saveFinal: start.FinalTarget is { } target
                ? (id, report) => new SessionFinalJournal(dataDir).Save(target, id, report) : null);
    }

    /// <summary>Ctrl+Alt+Del 的请求多久之后服务就不认了（等不到回音的话，过了这个时间也不会再按下去）。</summary>
    internal const int SasExpiryMs = 2000;

    /// <summary>锁屏上操作之前问服务（服务先记下来再回答）；问不到、超时都算不行。</summary>
    /// <summary>锁屏上操作之前向服务要许可（服务先记下来，给编号和到期时刻）；问不到、超时都算不行。</summary>
    private static LockPermit AnnounceLockOperation(PipePeer peer, long at, CancellationToken ct)
    {
        try
        {
            var reply = peer.CallAsync("lockOperating", new JsonObject { ["at"] = at }, TimeSpan.FromSeconds(2), ct).GetAwaiter().GetResult();
            return reply["ok"]?.GetValue<bool>() == true && reply["permit"]?.GetValue<long>() is { } permit && reply["expiresAt"]?.GetValue<long>() is { } expires
                ? new LockPermit(true, permit, expires) : default;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or PipeCallException or ObjectDisposedException) { return default; }
    }

    private static FrameApproval ConfirmFrame(PipePeer peer, RemoteDesktopKind kind, CancellationToken ct)
    {
        try
        {
            var reply = peer.CallAsync("secureFrame", new JsonObject { ["kind"] = (int)kind }, TimeSpan.FromSeconds(2), ct).GetAwaiter().GetResult();
            return new FrameApproval(reply["see"]?.GetValue<bool>() == true, reply["lockGeneration"]?.GetValue<long>() ?? -1, reply["observedAt"]?.GetValue<long>() ?? 0);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException or PipeCallException or ObjectDisposedException) { return default; }
    }

    /// <summary>
    /// 工作进程的测试钩子（测试画面、键鼠写日志、假的管理员窗口，以后加的也一样）只在 PRIVATECHAT_AGENT_TEST=1、
    /// 而且这个进程不是以 SYSTEM 跑的时候认：真服务起的工作进程都是 SYSTEM，机器级的环境变量漏进 SYSTEM 的环境里也打不开它们；
    /// 开发模式（--service-dev）的工作进程以当前用户跑。
    /// </summary>
    internal static bool TestSeamsAllowed() => SwitchRules.TestActions(Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST"), () =>
    {
        using var self = WindowsIdentity.GetCurrent();
        return self.IsSystem;
    });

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

        /// <summary>最后报给服务的是第几次桌面状态（剪贴板请求带上，服务对不上就不转）。</summary>
        public Func<int> DesktopSequence { get; set; } = () => -1;

        public event Action? DisconnectRequested { add { } remove { } }
        public event Action? SetupRequested { add { } remove { } }

        public async Task<string?> ReadClipboardAsync()
            => (await peer.CallAsync("readClipboard", new JsonObject { ["desktop"] = DesktopSequence() }, ClipboardTimeout, CancellationToken.None))["text"]?.GetValue<string>();

        public Task WriteClipboardAsync(string text)
            => peer.CallAsync("writeClipboard", new JsonObject { ["text"] = text, ["desktop"] = DesktopSequence() }, ClipboardTimeout, CancellationToken.None);

        public Task<string?> AskSetupAsync(string? error, CancellationToken ct) => Task.FromResult<string?>(null);
        public void ShowDeviceCode(string? code, string? serverUrl) { }
        public void SetState(AgentState state, string detail) { }
        public void ShowConnectionProblem(ConnectionProblem? problem, string? serverUrl) { }
        public Task<bool?> AskConsentAsync(AgentSessionRequest request, CancellationToken ct) => Task.FromResult<bool?>(null);
        public void ShowBanner(AgentSessionRequest? request) { }
    }

    // 在同一 Windows 会话登录的下一位用户也是一次新同意。等答复时沿用暂停画面。
    private sealed class LoginProbe(IDesktopProbe desktop, uint session, string owner, ConsoleLogin? approved,
        PipePeer peer, CancellationToken stop, Action refuse) : IDesktopProbe
    {
        private readonly Lock _gate = new();
        private ConsoleLogin? _approved = approved;
        private Task<ConsoleLogin?>? _answer;

        // desktop-watch 和声音线程都会来看（拿着 _gate 读写答复）
        public DesktopSnapshot Snapshot()
        {
            var snapshot = desktop.Snapshot();
            if (!snapshot.LoggedOn || !snapshot.OwnSessionIsConsole) return snapshot;
            var login = new ConsoleLogin(ConsoleSession.UserSid(session), ConsoleSession.Info(session).LogonTime);
            lock (_gate)
            {
                if (_answer is { IsCompletedSuccessfully: true } done)
                {
                    _approved = done.Result;
                    if (_approved is null) return snapshot with { Name = null, Locked = null, ConnectActive = null };
                    _answer = null;
                }
                if (_answer is null && SwitchDecision.ConsoleLoginAllowed(owner, login, _approved, loggedOn: true)) return snapshot;
                _answer ??= Ask(login);
            }
            return snapshot with { Name = null, Locked = null, ConnectActive = null };
        }

        private async Task<ConsoleLogin?> Ask(ConsoleLogin login)
        {
            try
            {
                var reply = await peer.CallAsync("askConsole", PipePeer.With(login), TimeSpan.FromSeconds(30), stop);
                if (reply["login"] is JsonObject accepted) return PipePeer.Body<ConsoleLogin>(accepted);
                if (reply["accepted"]?.GetValue<bool>() == true && login.Authorizes(login)) return login;
            }
            catch (Exception ex) { AgentLog.Warn($"没有收到本机同意（{ex.GetType().Name}）"); }
            if (!stop.IsCancellationRequested) refuse();
            return null;
        }
    }

    private static class Native
    {
        public const uint SYNCHRONIZE = 0x00100000;
        public const int TokenPrivileges = 3;

        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool GetTokenInformation(SafeAccessTokenHandle token, int infoClass, IntPtr info, int length, out int returned);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll")] public static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
    }
}
