using System.Runtime.InteropServices;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Ui;

/// <summary>服务模式的界面进程（登录用户的身份）替服务做的：锁屏、多久没人动键鼠、给电脑前的人看一段话。</summary>
internal interface ILockScreenUi
{
    /// <summary>锁屏（LockWorkStation）。返回 false = 没锁上。</summary>
    Task<bool> LockWorkstationAsync();
    /// <summary>多久没人动键鼠了（毫秒，GetLastInputInfo；问不到 null）。</summary>
    long? IdleMs();
    /// <summary>等电脑前的人解了锁再弹出来，点了"知道了"才返回。</summary>
    Task ShowRemoteNoticeAsync(string text, CancellationToken ct);
}

internal static class LastInput
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("kernel32.dll")] private static extern uint GetTickCount();
    [DllImport("user32.dll", SetLastError = true)] internal static extern bool LockWorkStation();

    /// <summary>这个会话里多久没人动键鼠了（毫秒；GetLastInputInfo 也算注入的，远程结束以后问才有意义）。</summary>
    public static long? IdleMs()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return null;
        return unchecked(GetTickCount() - info.dwTime);
    }
}

public sealed partial class HeadlessUi : ILockScreenUi
{
    /// <summary>开发、自动化测试：只写一行日志，不真锁这台电脑。</summary>
    public Task<bool> LockWorkstationAsync()
    {
        AgentLog.Info("重新锁屏（开发模式，没有真锁）");
        return Task.FromResult(true);
    }

    public long? IdleMs() => LastInput.IdleMs();

    public Task ShowRemoteNoticeAsync(string text, CancellationToken ct)
    {
        AgentLog.Info($"给电脑前的人的提示：{text}");
        return Task.CompletedTask;
    }
}

public sealed partial class TrayUi : ILockScreenUi
{
    public Task<bool> LockWorkstationAsync()
    {
        var ok = LastInput.LockWorkStation();
        if (!ok) AgentLog.Warn($"锁屏失败（LockWorkStation：{Marshal.GetLastWin32Error()}）");
        return Task.FromResult(ok);
    }

    public long? IdleMs() => LastInput.IdleMs();

    public async Task ShowRemoteNoticeAsync(string text, CancellationToken ct)
    {
        // 锁着屏的时候弹了也看不到：等解锁（每 2 秒看一次自己会话的锁屏标志）
        var own = ConsoleSession.CurrentProcessSession();
        while (ConsoleSession.Lock(own) != ConsoleSession.LockState.Unlocked) await Task.Delay(2000, ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui(() =>
        {
            var form = new Form
            {
                Text = "PrivateChat 远程协助",
                Font = new Font("Microsoft YaHei UI", 10.5f),
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                StartPosition = FormStartPosition.CenterScreen,
                TopMost = true,
                ShowInTaskbar = true,
            };
            var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(18) };
            column.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(420, 0) });
            var ok = new Button { Text = "知道了", AutoSize = true };
            // 窗口是 Show() 打开的（不是对话框）：DialogResult 关不掉它，要自己关（2026-11-27 虚拟机：点"知道了"没反应）
            ok.Click += (_, _) => form.Close();
            column.Controls.Add(ok);
            form.Controls.Add(column);
            form.AcceptButton = ok;
            form.FormClosed += (_, _) => closed.TrySetResult();
            form.Show();
            form.Activate();
        });
        await closed.Task.WaitAsync(ct);
    }
}
