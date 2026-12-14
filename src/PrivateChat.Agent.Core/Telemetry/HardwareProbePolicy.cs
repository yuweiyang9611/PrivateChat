using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

/// <summary>区分系统中断与驱动故障，并把控制台报来的屏幕尺寸合到探测时的显示器资料里。</summary>
internal static class HardwareProbePolicy
{
    // 识别旧缓存里带有阶段、补充说明的退出码。真正的驱动崩溃、超时仍应缓存，避免反复触发。
    internal static bool Interrupted(IReadOnlyList<string> problems) => problems.Any(p =>
        p.StartsWith("探测进程退出码 0x40010004", StringComparison.OrdinalIgnoreCase)
        || p.StartsWith("探测进程退出码 0xC000013A", StringComparison.OrdinalIgnoreCase));

    internal static IReadOnlyList<TelemetryDisplay> ConsoleDisplays(
        IReadOnlyList<ScreenInfo> screens, IReadOnlyList<TelemetryDisplay> previous)
    {
        // 界面进程尚未上线、切换桌面时一时没有屏幕：保留控制台最后的拓扑，不能拿会话 0 的 WinDisc 补齐。
        if (screens.Count == 0 || screens.Any(s => string.IsNullOrWhiteSpace(s.DeviceName)
            || string.Equals(s.DeviceName, "WinDisc", StringComparison.OrdinalIgnoreCase)
            || s.Bounds.Width <= 0 || s.Bounds.Height <= 0))
            return previous;

        return screens.Select(s =>
        {
            var known = previous.FirstOrDefault(d => string.Equals(d.DeviceName, s.DeviceName, StringComparison.OrdinalIgnoreCase));
            return new TelemetryDisplay(known?.DeviceName ?? s.DeviceName!, s.Bounds.Width, s.Bounds.Height,
                known?.RefreshHz ?? 0, known?.DpiScalePercent ?? 0, s.IsPrimary, known?.Adapter);
        }).ToArray();
    }
}
