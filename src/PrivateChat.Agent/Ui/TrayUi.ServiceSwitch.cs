using Microsoft.Win32;
using System.Security.Principal;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Service;

namespace PrivateChat.Agent.Ui;

public sealed partial class TrayUi
{
    private readonly ToolStripMenuItem _installService = new("装成系统服务…") { Visible = false };
    private bool _switchDialog;
    private string? _controller;
    internal event Func<Task>? InstallServiceRequested;

    private void AddInstallService(ContextMenuStrip menu, bool serviceMode)
    {
        if (serviceMode || !FirstRunInstall.Enabled) return;
        menu.Items.Insert(menu.Items.IndexOf(_checkUpdate) + 1, _installService);
        menu.Opening += async (_, _) =>
        {
            using var offer = new FirstRunInstall(_dataDir, existing: true);
            var available = await offer.CheckAsync(false, CancellationToken.None) == FirstRunOffer.Offer;
            if (menu.IsDisposed) return;
            _installService.Visible = available;
            _installService.Enabled = !_switchDialog && !SwitchCoordinator.InProgress;
        };
        _installService.Click += async (_, _) =>
        {
            if (_switchDialog || InstallServiceRequested is null) return;
            _switchDialog = true;
            _installService.Enabled = false;
            try { await InstallServiceRequested(); }
            catch (Exception ex) { SwitchNotice($"没能开始安装（{ex.GetType().Name}）。"); }
            finally { _switchDialog = false; }
        };
    }

    internal async Task InstallFromTrayAsync(SwitchCoordinator coordinator, CancellationToken ct)
    {
        using var offer = new FirstRunInstall(_dataDir, existing: true);
        var availability = await offer.CheckAsync(false, ct);
        if (availability != FirstRunOffer.Offer) { SwitchNotice(FirstRunRules.Refusal(availability)); return; }
        var config = AgentConfig.Parse(File.ReadAllText(Path.Combine(_dataDir, "config.json")));
        var address = FirstRunRules.SetupAddress(config.ServerUrl);
        var accounts = await Task.Run(OtherAccounts, ct);
        var prompt = SwitchDecision.InstallPrompt(address, accounts, _controller, FirstRunRules.Choice(Elevation.Current()).Instructions);
        if (MessageBox.Show(prompt, "装成系统服务", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var owner = _invoker.Handle;
        FirstRunOffer? refusal = null;
        var result = await Task.Run(() => coordinator.SwitchAsync(null, owner, start => offer.Launch(start, ct, out refusal), ct), ct);
        if (!result.Committed && !_invoker.IsDisposed)
            SwitchNotice(refusal is { } reason ? FirstRunRules.Refusal(reason) : result.Message);
    }

    internal static IReadOnlyList<string> Features(string dataDir, string? devDirectory = null)
    {
        if (!FirstRunInstall.Enabled || SwitchCoordinator.InProgress) return [];
        using var offer = new FirstRunInstall(dataDir, devDirectory, existing: true);
        return offer.CheckAsync(false, CancellationToken.None).GetAwaiter().GetResult() == FirstRunOffer.Offer ? ["serviceSwitch"] : [];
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
