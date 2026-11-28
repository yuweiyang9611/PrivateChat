using Microsoft.Win32;
using System.Security.Principal;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Service;

namespace PrivateChat.Agent.Ui;

public sealed partial class TrayUi
{
    private const string ElevatedSession = "这台电脑正以管理员身份运行远程协助，请先结束远程，再装成系统服务。";
    private bool _switchDialog;
    private string? _controller;
    internal event Func<Task>? InstallServiceRequested;
    internal Func<bool>? HasRemoteSession { private get; set; }
    internal bool LocalSwitchAvailable => SwitchDecision.CanOffer(Elevation.Current() == ElevationKind.Full,
        HasRemoteSession?.Invoke() ?? _controller is not null);

    private void AddInstallService(ContextMenuStrip menu, bool serviceMode)
    {
        if (serviceMode || !FirstRunInstall.Enabled) return;
        var installService = new ToolStripMenuItem("装成系统服务…") { Visible = false };
        menu.Items.Insert(menu.Items.IndexOf(_checkUpdate) + 1, installService);
        var paused = new ToolStripMenuItem(ElevatedSession) { Enabled = false, Visible = false };
        menu.Items.Insert(menu.Items.IndexOf(installService) + 1, paused);
        menu.Opening += async (_, _) =>
        {
            installService.Visible = paused.Visible = false;
            // 看能不能提供：出什么错都只是"不提供"（记下来），不能让右键菜单把托盘带崩（2026-11-27 虚拟机）
            try
            {
                using var offer = new FirstRunInstall(_dataDir, existing: true);
                var available = await offer.CheckAsync(false, CancellationToken.None) == FirstRunOffer.Offer;
                if (menu.IsDisposed) return;
                var localSwitch = LocalSwitchAvailable;
                installService.Visible = available && localSwitch;
                paused.Visible = available && !localSwitch;
                installService.Enabled = !_switchDialog && !SwitchCoordinator.InProgress;
            }
            catch (Exception ex) { AgentLog.Warn($"没能核对装成系统服务的条件，菜单里先不放：{ex.GetType().Name}：{ex.Message}"); }
        };
        installService.Click += async (_, _) =>
        {
            if (_switchDialog || InstallServiceRequested is null) return;
            _switchDialog = true;
            installService.Enabled = false;
            try { await InstallServiceRequested(); }
            catch (Exception ex) { AgentLog.Error("没能开始安装", ex); SwitchNotice("没能开始安装，请稍后再试。"); }
            finally { _switchDialog = false; }
        };
    }

    internal async Task InstallFromTrayAsync(SwitchCoordinator coordinator, AgentService agent, CancellationToken ct)
    {
        using var offer = new FirstRunInstall(_dataDir, existing: true);
        var availability = await offer.CheckAsync(false, ct);
        if (availability != FirstRunOffer.Offer) { SwitchNotice(FirstRunRules.Refusal(availability)); return; }
        var config = AgentConfig.Parse(File.ReadAllText(Path.Combine(_dataDir, "config.json")));
        var address = FirstRunRules.SetupAddress(config.ServerUrl);
        var accounts = await Task.Run(OtherAccounts, ct);
        var elevation = Elevation.Current();
        var session = agent.CurrentSessionId;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        // 问"会断开，继续吗？"到切换结束：远程的键鼠先停下（拿着 using，提前返回、出错都会恢复；几个叠着时最后一个结束才恢复）
        using var suspended = agent.SuspendRemoteInput();
        if (!SwitchDecision.CanOffer(elevation == ElevationKind.Full, agent.InSession))
        {
            SwitchNotice(ElevatedSession);
            return;
        }
        // 让暂停前已经送进 Windows 队列的键鼠消息先处理完，再创建确认窗口。
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnIdle(object? sender, EventArgs args) => drained.TrySetResult();
        Application.Idle += OnIdle;
        try { await drained.Task.WaitAsync(deadline.Token); }
        catch (OperationCanceledException) { return; }
        finally { Application.Idle -= OnIdle; }
        var prompt = SwitchDecision.InstallPrompt(address, accounts, _controller, FirstRunRules.Choice(elevation).Instructions);
        bool Current() => !deadline.IsCancellationRequested && session == agent.CurrentSessionId;
        if (!Current() || !AskInstall(prompt, Current) || !Current()) return;
        var owner = _invoker.Handle;
        FirstRunOffer? refusal = null;
        var result = await Task.Run(() => coordinator.SwitchAsync(null, owner, start =>
        {
            if (!SwitchDecision.CanOffer(elevation == ElevationKind.Full, agent.InSession)) return null;
            return offer.Launch(start, ct, out refusal);
        }, ct), ct);
        // 没装成要让人看见（托盘气泡可能被"专注助手"藏起来，2026-11-27 虚拟机上什么都没看到）：弹窗说原因。
        // Windows 的确认点了"否"、安装窗口点了「取消」或放着没点也要说一句（虚拟机第七轮：以前不算失败，什么都不说）。
        // 已经交出去的（这一份要退出）不在这里说：SwitchCoordinator 自己说，或者重新起的那一份说（--after-switch），这里再说"照旧运行"就不对了
        if (!result.Committed && !_invoker.IsDisposed && !agent.RetiredForHandover)
        {
            var text = refusal is { } reason ? FirstRunRules.Refusal(reason) : FirstRunRules.TraySwitchFailed(result.Code, result.ReceiptCode, result.Message);
            AgentLog.Warn($"托盘里装成系统服务没成：{result.Message}");
            FrontMessage.Show(text, icon: MessageBoxIcon.Information);
        }
    }

    private bool AskInstall(string prompt, Func<bool> current)
    {
        using var form = new Form
        {
            Text = "装成系统服务", Font = BodyFont, StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(20)
        };
        var column = Column();
        column.Controls.Add(Text(prompt));
        var yes = Button("是");
        var no = Button("否");
        yes.DialogResult = DialogResult.Yes;
        no.DialogResult = DialogResult.No;
        form.AcceptButton = form.CancelButton = no;
        column.Controls.Add(Buttons(yes, no));
        form.Controls.Add(column);
        form.Shown += (_, _) => no.Focus();
        using var timer = new System.Windows.Forms.Timer { Interval = 100 };
        timer.Tick += (_, _) => { if (!current()) form.DialogResult = DialogResult.No; };
        timer.Start();
        return form.ShowDialog(_invoker) == DialogResult.Yes;
    }

    internal const string SwitchingFeature = "serviceSwitching";

    internal static IReadOnlyList<string> Features(string dataDir, string? devDirectory = null)
    {
        try
        {
            if (!FirstRunInstall.Enabled) return [];
            // 正在装成系统服务（问过"是"以后，装好或没装成之前）：控制端的网页据此说"正在装"，不再叫人去点「装成系统服务…」
            if (SwitchCoordinator.InProgress) return [SwitchingFeature];
            using var offer = new FirstRunInstall(dataDir, devDirectory, existing: true);
            return offer.CheckAsync(false, CancellationToken.None).GetAwaiter().GetResult() == FirstRunOffer.Offer ? ["serviceSwitch"] : [];
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"没能核对装成系统服务的条件，不上报 serviceSwitch：{ex.GetType().Name}：{ex.Message}");
            return [];
        }
    }

    private static string[] OtherAccounts()
    {
        using var me = WindowsIdentity.GetCurrent();
        using var profiles = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        if (profiles is null) return [];
        var names = new List<string>();
        foreach (var sid in profiles.GetSubKeyNames())
        {
            if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) || sid == me.User?.Value) continue;
            try { names.Add(new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value); }
            catch (IdentityNotMappedException)
            {
                using var profile = profiles.OpenSubKey(sid);
                if (profile?.GetValue("ProfileImagePath") is string path) names.Add(Path.GetFileName(path));
            }
            catch (ArgumentException) { } // Windows 也可能留下 .bak 项。
        }
        return names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
