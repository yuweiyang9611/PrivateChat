using System.Drawing;

namespace PrivateChat.Agent.Input;

// 这个文件不碰 Windows（测试项目把它直接编进去）。真电脑上找窗口、问权限的那部分在 WindowsTargetProbe.cs。

/// <summary>交给 <see cref="InputTargetFilter"/> 判断的是哪一种输入。</summary>
public enum InputEventKind
{
    MouseMove,
    ButtonDown,
    ButtonUp,
    Wheel,
    KeyDown,
    KeyUp,
    Text,
    /// <summary>工具栏上的特殊键（Win、任务管理器、Alt+Tab、PrintScreen）。</summary>
    Special,
    ReleaseAll,
}

/// <summary>窗口所在进程的完整性级别（Low 含 Untrusted、AppContainer；Medium 是平常的程序；High 是管理员权限的；System 是系统进程）。</summary>
public enum TargetIntegrity { Unknown, Low, Medium, High, System }

/// <summary>
/// 输入会落到的窗口。Window：顶层窗口（同一个窗口只提醒一次用的；0 = 没有）；IsConsent：是 %SystemRoot%\System32\consent.exe（UAC 提示）；
/// Image：进程的文件名（只写日志用）；ConsentRunning：这个会话里有 consent.exe 在跑（UAC 提示弹出来了，或者马上要弹），不管落在哪个窗口上。
/// </summary>
public readonly record struct TargetInfo(nint Window, TargetIntegrity Integrity, bool IsConsent = false, string? Image = null, bool ConsentRunning = false)
{
    /// <summary>认不出来（找不到窗口、打不开进程）：当作管理员权限的。</summary>
    public static readonly TargetInfo Unknown = new(0, TargetIntegrity.Unknown);
}

/// <summary>
/// 服务模式里管理员权限的窗口收不收远程的键鼠（docs/DESIGN.md"远程协助：UAC、锁屏"）。
/// 普通模式下被控端以登录用户的身份注入，Windows 自己（UIPI）就不让它点管理员权限的窗口；装成服务后注入的是 SYSTEM 的工作进程，
/// Windows 不再挡，这里按同样的规矩挡：
/// - 移动、松开（键和鼠标键）、全部松开一律放行：不会有键卡在按下、记着的状态也对得上；
/// - 按下、滚轮、文字、特殊键：落在管理员权限（High、System）的窗口、consent.exe 上、或者认不出来的，这次远程不能处理 UAC 时挡掉。
/// - consent.exe 在跑的时候，按下、滚轮、文字、特殊键不管落在哪个窗口上都挡：先看窗口、再 SendInput，中间有空子，
///   控制端能自己弄出 UAC 提示、同时连着发按键，赶在它弹到前台的那一刻按到"是"。consent.exe 比它的窗口早出来，这样就赶不上了。
///   任务管理器、提权的命令行还有这个空子（每弹到前台一次最多漏过去一两下），记在 docs/DESIGN.md。
/// </summary>
public static class InputTargetPolicy
{
    public static bool AlwaysPasses(InputEventKind kind)
        => kind is InputEventKind.MouseMove or InputEventKind.ButtonUp or InputEventKind.KeyUp or InputEventKind.ReleaseAll;

    public static bool Allows(InputEventKind kind, TargetInfo target, bool uacAllowed)
        => AlwaysPasses(kind) || uacAllowed
            || (target.Integrity is TargetIntegrity.Low or TargetIntegrity.Medium && !target.IsConsent && !target.ConsentRunning);

    /// <summary>令牌里完整性级别那个 SID 的最后一段（SECURITY_MANDATORY_*_RID）→ 级别。</summary>
    public static TargetIntegrity FromRid(uint rid) => rid switch
    {
        < 0x2000 => TargetIntegrity.Low,
        < 0x3000 => TargetIntegrity.Medium,
        < 0x4000 => TargetIntegrity.High,
        _ => TargetIntegrity.System,
    };
}

/// <summary>输入会落到哪个窗口上。坐标是虚拟桌面上的物理像素（工作进程按每个显示器的 DPI 算）。</summary>
public interface IInputTargetProbe
{
    /// <summary>鼠标按下、滚轮会落到的窗口。lastInjected：最后一次注入的鼠标位置（还没移过时 null）。</summary>
    TargetInfo Pointer(Point? lastInjected);

    /// <summary>按键、文字、特殊键会到的窗口（前台窗口）。</summary>
    TargetInfo Keyboard(Point? lastInjected);
}

/// <summary>键鼠只写日志（DryRunInputSink）时用：一律当作平常的窗口，自动化测试不受开发用电脑上开着什么窗口影响。</summary>
public sealed class FixedTargetProbe : IInputTargetProbe
{
    private static readonly TargetInfo Normal = new(0, TargetIntegrity.Medium);

    public TargetInfo Pointer(Point? lastInjected) => Normal;
    public TargetInfo Keyboard(Point? lastInjected) => Normal;
}

/// <summary>
/// 测试用（--service-dev --test-elevated right）：主显示器的右半边当作一个管理员权限的窗口，左半边是平常的窗口；
/// 键盘落在鼠标最后在的那一半上（当作那一半是前台窗口）。还没移过鼠标时算左半边。
/// </summary>
public sealed class RegionTargetProbe(Rectangle primary) : IInputTargetProbe
{
    public const nint LeftWindow = 1, RightWindow = 2;

    public TargetInfo Pointer(Point? lastInjected) => At(lastInjected);
    public TargetInfo Keyboard(Point? lastInjected) => At(lastInjected);

    private TargetInfo At(Point? p)
        => p is { } q && q.X >= primary.X + primary.Width / 2 && q.X < primary.Right && q.Y >= primary.Y && q.Y < primary.Bottom
            ? new TargetInfo(RightWindow, TargetIntegrity.High, Image: "测试：主显示器右半边")
            : new TargetInfo(LeftWindow, TargetIntegrity.Medium, Image: "测试：主显示器左半边");
}

/// <summary>
/// 服务模式的工作进程里，<see cref="InputController"/> 每次按下、滚轮、按键、文字、特殊键之前问一声（规矩见 <see cref="InputTargetPolicy"/>）。
/// 挡掉时触发 <see cref="Blocked"/>，同一个窗口只触发一次（换到别的窗口上又被挡才再触发；UAC 提示出来、没了也算换了）。普通模式不用它（Windows 自己挡）。
/// </summary>
public sealed class InputTargetFilter(IInputTargetProbe probe)
{
    private readonly Lock _gate = new();
    private Point? _last;
    private (nint Window, bool ConsentRunning)? _noticed;

    /// <summary>这次远程能不能处理 UAC（能在 UAC 上操作，见 SessionRunner.UpdateElevatedFilter）：能的话什么都不挡；上限调低、暂停时马上变回不能。</summary>
    public bool UacAllowed { get; set; }

    /// <summary>挡掉了一个输入（同一个窗口只说一次）。在调用 <see cref="Allows"/> 的线程上触发。</summary>
    public event Action<TargetInfo>? Blocked;

    /// <summary>注入了一次鼠标移动（物理像素）：之后的按下、滚轮按这里找窗口。</summary>
    public void Moved(int x, int y)
    {
        lock (_gate) _last = new Point(x, y);
    }

    public bool Allows(InputEventKind kind)
    {
        if (InputTargetPolicy.AlwaysPasses(kind) || UacAllowed) return true;
        Point? last;
        lock (_gate) last = _last;
        var target = kind is InputEventKind.ButtonDown or InputEventKind.Wheel ? probe.Pointer(last) : probe.Keyboard(last);
        if (InputTargetPolicy.Allows(kind, target, UacAllowed))
        {
            // 上次说的是 UAC 提示、现在它没了：下次再弹出来时（落在同一个窗口上也）重新说
            lock (_gate)
            {
                if (_noticed is { ConsentRunning: true }) _noticed = null;
            }
            return true;
        }
        bool notify;
        lock (_gate)
        {
            notify = _noticed != (target.Window, target.ConsentRunning);
            _noticed = (target.Window, target.ConsentRunning);
        }
        if (notify) Blocked?.Invoke(target);
        return false;
    }

    /// <summary>换了控制端：之后再被挡时重新说一次。</summary>
    public void ResetNotice()
    {
        lock (_gate) _noticed = null;
    }
}
