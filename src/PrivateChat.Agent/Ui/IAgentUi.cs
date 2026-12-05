using System.Runtime.InteropServices;
using System.Text;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Ui;

/// <summary>
/// 同意窗口的回答。WindowsSession、LogonTime：回答的界面进程在哪个 Windows 会话、那一次登录是什么时候（服务模式才有）：
/// 勾了"也允许处理管理员确认"只对这个人这一次登录算数，起工作进程时控制台换了人就不认（见 Service/ConsoleState.cs 的 ConsentBinding）。
/// </summary>
public sealed record ConsentAnswer(bool Accept, bool AllowUac = false, uint? WindowsSession = null, DateTime? LogonTime = null);

public enum AgentState { NeedsSetup, Registering, Connecting, Online, InSession }

/// <summary>Agent 的界面：托盘 + 窗口（<see cref="TrayUi"/>），或无界面模式（<see cref="HeadlessUi"/>，自动化测试用）。</summary>
public interface IAgentUi
{
    /// <summary>首次运行（或用户点"重新设置"）：要配置串 / 服务器地址。null = 用户关掉了窗口。</summary>
    Task<string?> AskSetupAsync(string? error, CancellationToken ct);
    Task<string?> AskSetupAsync(string? error, bool isReset, CancellationToken ct) => AskSetupAsync(error, ct);

    /// <summary>显示设备码（null 收起）。</summary>
    void ShowDeviceCode(string? code, string? serverUrl);

    void SetState(AgentState state, string detail);

    /// <summary>
    /// 添加到家庭时连不上服务器：把原因和该怎么办告诉电脑前的人（null 收起——连上了，或用户要重新设置）。
    /// 以前这时候什么窗口都没有，托盘里只写着"等待添加到家庭"，原因只在日志里。
    /// </summary>
    void ShowConnectionProblem(ConnectionProblem? problem, string? serverUrl);

    /// <summary>"XX 请求远程控制"：true 同意、false 拒绝、null 没回答（超时或请求被取消，ct 触发）。</summary>
    Task<bool?> AskConsentAsync(AgentSessionRequest request, CancellationToken ct);

    async Task<ConsentAnswer?> AskConsentAsync(AgentSessionRequest request, bool offerUac, CancellationToken ct)
        => await AskConsentAsync(request, ct) is { } accept ? new(accept) : null;

    /// <summary>屏幕顶部的红条"正在被 XX 远程控制 [断开]"（null 收起）。</summary>
    void ShowBanner(AgentSessionRequest? request);

    /// <summary>自动升级的进度（被控端自己弹"正在更新"小窗口）。默认不显示：无界面运行、工作进程用不着。</summary>
    void ShowUpdate(UpdateDisplay update) { }

    Task<string?> ReadClipboardAsync();
    Task WriteClipboardAsync(string text);

    // 普通托盘在 UI 线程真正读写时再检查一次，避免排队期间锁屏或更换控制端。
    Task<string?> ReadClipboardAsync(Func<bool> allowed) => allowed() ? ReadClipboardAsync() : Task.FromResult<string?>(null);
    Task WriteClipboardAsync(string text, Func<bool> allowed) => allowed() ? WriteClipboardAsync(text) : Task.CompletedTask;

    /// <summary>剪贴板变了没有（GetClipboardSequenceNumber，同一个窗口站共用）：变了才去读，会话循环里经常问，要便宜。</summary>
    uint ClipboardSequence => Desktop.ClipboardSequence;

    /// <summary>用户在本机要求断开（红条上的按钮、Ctrl+Alt+Shift+Q、托盘菜单）。</summary>
    event Action? DisconnectRequested;

    /// <summary>托盘菜单"重新设置"。</summary>
    event Action? SetupRequested;
}

/// <summary>
/// 无界面模式（--headless）：设备码打印到标准输出并写到数据目录的 device-code.txt，
/// 同意与否由 --consent 决定（accept / decline / ignore；wait = 像没人点的同意窗口那样挂着，直到请求被取消或超时），剪贴板只在内存里。
/// </summary>
public sealed partial class HeadlessUi(string dataDir, string? serverUrl, string consent) : IAgentUi
{
    private string _clipboard = "";

    public event Action? DisconnectRequested { add { } remove { } }
    public event Action? SetupRequested;

    private FirstRunInstall? _firstRun;
    private Action? _serviceTookOver;
    private bool _resetOnOnline;

    internal void BindFirstRun(FirstRunInstall firstRun, Action serviceTookOver, bool resetOnOnline)
    {
        _firstRun = firstRun;
        _serviceTookOver = serviceTookOver;
        _resetOnOnline = resetOnOnline;
    }

    public Task<string?> AskSetupAsync(string? error, CancellationToken ct)
    {
        if (error is not null) AgentLog.Warn($"配置无效：{error}");
        return Task.FromResult(error is null ? serverUrl : null);
    }

    public async Task<string?> AskSetupAsync(string? error, bool isReset, CancellationToken ct)
    {
        if (_firstRun is not { } firstRun || serverUrl is null || (error is not null && !(isReset && error.Length == 0)))
            return await AskSetupAsync(error, ct);
        if (isReset) File.WriteAllText(Path.Combine(dataDir, "reset-setup.txt"), "");
        if (await firstRun.CheckAsync(isReset, ct) != FirstRunOffer.Offer) return serverUrl;
        var (outcome, refusal, reason) = await firstRun.RunAsync(serverUrl, 0, ct);
        if (outcome == FirstRunOutcome.Resume && reason is not null) AgentLog.Info(FirstRunRules.FellBackToUser(reason));
        if (outcome == FirstRunOutcome.Resume || refusal is not null) return serverUrl;
        _serviceTookOver?.Invoke();
        return null;
    }

    public void ShowDeviceCode(string? code, string? server)
    {
        if (code is null) return;
        Console.WriteLine($"DEVICE-CODE: {code}");
        File.WriteAllText(Path.Combine(dataDir, "device-code.txt"), code);
    }

    public void SetState(AgentState state, string detail)
    {
        AgentLog.Info($"状态：{state} {detail}");
        File.WriteAllText(Path.Combine(dataDir, "state.txt"), state.ToString());
        if (state == AgentState.Online && _resetOnOnline)
        {
            _resetOnOnline = false;
            SetupRequested?.Invoke();
        }
    }

    public void ShowConnectionProblem(ConnectionProblem? problem, string? server)
    {
        var path = Path.Combine(dataDir, "problem.txt");
        if (problem is null) File.Delete(path);
        else File.WriteAllLines(path, [problem.Summary, problem.Advice, problem.Technical]);
    }

    public async Task<ConsentAnswer?> AskConsentAsync(AgentSessionRequest request, bool offerUac, CancellationToken ct)
    {
        if (consent == "accept-uac" && Service.SessionWorker.TestSeamsAllowed()) return new(true, offerUac);
        return await AskConsentAsync(request, ct) is { } accept ? new(accept) : null;
    }

    public async Task<bool?> AskConsentAsync(AgentSessionRequest request, CancellationToken ct)
    {
        var what = request.Mode == RemoteSessionMode.View ? "查看" : "控制";
        if (consent == "wait")
        {
            // 像真的同意窗口那样一直开着没人点：直到请求被取消或超时才关
            AgentLog.Info($"同意窗口打开：{request.ControllerName} 请求{what}");
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using (ct.Register(() => closed.TrySetResult())) await closed.Task;
            AgentLog.Info($"同意窗口关闭：{request.ControllerName} 的{what}请求已取消或超时");
            return null;
        }
        AgentLog.Info($"{request.ControllerName} 请求{what}，自动回复：{consent}");
        return consent switch { "accept" => true, "decline" => false, _ => null };
    }

    public void ShowBanner(AgentSessionRequest? request)
        => AgentLog.Info(request is null ? "红条收起" : $"红条：正在被 {request.ControllerName} 远程{(request.Mode == RemoteSessionMode.View ? "查看" : "控制")}");

    public Task<string?> ReadClipboardAsync() => Task.FromResult<string?>(_clipboard);

    public Task WriteClipboardAsync(string text)
    {
        _clipboard = text;
        AgentLog.Info($"剪贴板写入 {text.Length} 字");
        return Task.CompletedTask;
    }
}

/// <summary>桌面状态：剪贴板序号、当前输入桌面是不是普通桌面（锁屏、UAC 提示在安全桌面上，截不到也注入不了）。</summary>
public static class Desktop
{
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetUserObjectInformationW(IntPtr obj, int index, byte[] info, int length, out int needed);

    private const int UOI_NAME = 2;
    private const uint DESKTOP_READOBJECTS = 0x0001;

    public static uint ClipboardSequence => GetClipboardSequenceNumber();

    public static bool IsInputDesktopNormal()
    {
        var desktop = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (desktop == IntPtr.Zero) return false; // 锁屏 / 安全桌面时普通进程打不开
        try
        {
            var buffer = new byte[256];
            if (!GetUserObjectInformationW(desktop, UOI_NAME, buffer, buffer.Length, out var needed)) return true;
            var name = Encoding.Unicode.GetString(buffer, 0, Math.Max(0, Math.Min(needed, buffer.Length) - 2));
            return name.Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }
}
