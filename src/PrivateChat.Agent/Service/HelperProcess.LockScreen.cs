using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Ui;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 界面进程这边：锁屏、多久没人动键鼠、真键鼠（自己的原始输入）、给电脑前的人的那段话、剪贴板作废编号（见 HelperBridge.LockScreen.cs）。
/// 真的托盘界面在读写剪贴板之前还要自己看一眼：会话没锁、输入桌面是平常的桌面（服务放行以后到真读写之间可能锁了屏）。
/// </summary>
internal static partial class HelperProcess
{
    /// <summary>服务说的剪贴板作废编号（只增）：带着更小编号的读写是换界面之前放行的，不做。</summary>
    private static int _clipboardEpoch;
    /// <summary>真的托盘界面里看真键鼠的（无界面的开发模式没有：那里服务按测试文件看）。</summary>
    private static RawInputPresence? _presence;

    private static void StartPresence() => _presence ??= new RawInputPresence();

    private static bool DesktopStillFine(IAgentUi ui)
        => ui is not TrayUi || (Desktop.IsInputDesktopNormal() && ConsoleSession.Lock(ConsoleSession.CurrentProcessSession()) == ConsoleSession.LockState.Unlocked);

    private static async Task WriteClipboardAsync(IAgentUi ui, JsonObject message)
    {
        var text = message["text"]?.GetValue<string>() ?? "";
        if (message["epoch"]?.GetValue<int>() is not { } epoch)
        {
            await ui.WriteClipboardAsync(text);
            return;
        }
        Raise(epoch);
        // 真写之前（托盘是在界面线程上）再对一次：这中间服务说作废了、锁了屏、进了安全桌面就不写
        await ui.WriteClipboardAsync(text, () => Volatile.Read(ref _clipboardEpoch) <= epoch && DesktopStillFine(ui));
    }

    private static async Task<JsonObject> ReadClipboardAsync(IAgentUi ui, JsonObject message)
    {
        if (message["epoch"]?.GetValue<int>() is not { } epoch) return new JsonObject { ["text"] = await ui.ReadClipboardAsync() };
        Raise(epoch);
        return new JsonObject { ["text"] = await ui.ReadClipboardAsync(() => Volatile.Read(ref _clipboardEpoch) <= epoch && DesktopStillFine(ui)) };
    }

    private static void Raise(int epoch)
    {
        var current = Volatile.Read(ref _clipboardEpoch);
        while (epoch > current)
        {
            var seen = Interlocked.CompareExchange(ref _clipboardEpoch, epoch, current);
            if (seen == current) return;
            current = seen;
        }
    }

    private static async Task<JsonObject?> HandleLockScreen(IAgentUi ui, string cmd, JsonObject message)
    {
        var screen = ui as ILockScreenUi;
        switch (cmd)
        {
            case "clipboardEpoch":
                if (message["epoch"]?.GetValue<int>() is { } epoch) Raise(epoch);
                return null;
            case "lock":
                return new JsonObject { ["ok"] = screen is not null && await screen.LockWorkstationAsync() };
            case "lastInput":
                return new JsonObject { ["idleMs"] = screen?.IdleMs() };
            case "presence":
            {
                var presence = _presence;
                var at = presence?.LastPhysicalAt;
                return new JsonObject
                {
                    ["available"] = presence?.Available == true, ["agoMs"] = at is { } t ? Math.Max(0, Environment.TickCount64 - t) : null,
                };
            }
            default:
            {
                var id = message["notice"]?.GetValue<string>();
                if (screen is not null) await screen.ShowRemoteNoticeAsync(message["text"]?.GetValue<string>() ?? "", CancellationToken.None);
                return new JsonObject { ["seen"] = screen is not null, ["notice"] = id };
            }
        }
    }

    /// <summary>
    /// 无界面的界面进程（--headless-ui）只给开发模式用：测试钩子开着、自己不是 SYSTEM，而且起它的服务进程也不是 SYSTEM（真服务是 LocalSystem）。
    /// </summary>
    private static bool HeadlessAllowed(int servicePid)
    {
        if (!SessionWorker.TestSeamsAllowed()) return false;
        try
        {
            using var process = Process.GetProcessById(servicePid);
            if (!Native.OpenProcessToken(process.Handle, Native.TOKEN_QUERY, out var token)) return false;
            try
            {
                using var identity = new WindowsIdentity(token);
                return !identity.IsSystem;
            }
            finally { Native.CloseHandle(token); }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static class Native
    {
        public const uint TOKEN_QUERY = 0x0008;
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
    }
}
