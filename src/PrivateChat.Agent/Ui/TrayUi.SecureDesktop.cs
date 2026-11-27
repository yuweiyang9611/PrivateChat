using System.Diagnostics;
using PrivateChat.Agent.Service;

namespace PrivateChat.Agent.Ui;

public sealed partial class TrayUi
{
    private ToolStripMenuItem? _secureMenu;

    private void AddSecureDesktopMenu(ContextMenuStrip menu, ToolStripItem before)
    {
        _secureMenu = new ToolStripMenuItem("锁屏和管理员确认时的远程…");
        _secureMenu.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo(ServicePaths.ProgramExe, "--secure-desktop") { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show($"打不开设置：{ex.Message}", "PrivateChat 远程协助"); }
        };
        menu.Items.Insert(menu.Items.IndexOf(before), _secureMenu);
    }

    internal void ShowSecureCeiling(int ceiling) => Ui(() =>
    {
        if (_secureMenu is not null) _secureMenu.Text = $"锁屏和管理员确认时的远程…（现在：{SecureDesktopForm.LevelName(ceiling)}）";
    });

    private static CheckBox AddConsentOption(Control col)
    {
        var check = new CheckBox { Text = "也允许处理管理员确认（UAC）", AutoSize = true };
        col.Controls.Add(check);
        col.Controls.Add(Text("勾上后，对方能替你在「你要允许此应用对你的设备进行更改吗？」上点「是」。", color: Color.DimGray));
        return check;
    }
}
