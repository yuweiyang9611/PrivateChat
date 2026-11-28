namespace PrivateChat.Agent.Ui;

/// <summary>
/// 电脑前的人刚点过（双击、UAC 点了"是"、托盘菜单）的那一步，最后说结果的框：一定要看得见。
/// 普通的 MessageBox 没有主人时，进程拿不到前台就压在别的窗口后面（2026-11-28 虚拟机第七轮：卸载的"已卸载。"每次都在后面，
/// 从后台控制台起的恢复，结果框在资源管理器后面、任务栏上也没有按钮；以前的办法是让一个看不见的置顶窗口当主人，框照样在后面）。
/// 这里用自己的小窗口：先置顶、在任务栏上有按钮，人一点到它（成了活动窗口）就不再置顶，之后和普通窗口一样。
/// 不模拟按键、不借别的线程的输入（不用 AttachThreadInput），拿不到前台时任务栏按钮闪。
/// 样子跟着各处原来的 Windows 框：有没有图标、按钮的字和顺序（确定 / 取消，是(Y) / 否(N)）都和以前一样。
/// Esc 和右上角的 × 都是不改东西的那个答案（取消 / 否）；默认按钮由调用的一方定，会删掉东西的问话（卸载）默认"取消"（虚拟机第八轮）。
/// </summary>
internal static class FrontMessage
{
    internal const string Title = "PrivateChat 远程协助";

    internal static DialogResult Show(string text, string caption = Title, MessageBoxButtons buttons = MessageBoxButtons.OK,
        MessageBoxIcon icon = MessageBoxIcon.None, MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1)
    {
        // 后台线程上（没接住的异常、Task.Run 里）也能用：窗口放到自己的 STA 线程上
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return ShowHere(text, caption, buttons, icon, defaultButton);
        var result = DialogResult.None;
        var thread = new Thread(() => result = ShowHere(text, caption, buttons, icon, defaultButton)) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static DialogResult ShowHere(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon, MessageBoxDefaultButton defaultButton)
    {
        var font = new Font("Microsoft YaHei UI", 10.5f);
        using var form = new Form
        {
            Text = caption, Font = font, StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = true, TopMost = true,
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(20, 20, 20, 14),
        };
        var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
        var line = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        if (IconFor(icon) is { } image)
            line.Controls.Add(new PictureBox { Image = image.ToBitmap(), SizeMode = PictureBoxSizeMode.AutoSize, Margin = new Padding(0, 0, 14, 0) });
        line.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(480, 0), Margin = new Padding(0, 4, 0, 0) });
        column.Controls.Add(line);
        // 按钮的字和顺序和 Windows 的框一样（是(Y) / 否(N) 也能按 Y、N）；Esc 和 × 是后一个（取消 / 否；只有"确定"时就是它）
        var (first, second) = buttons switch
        {
            MessageBoxButtons.OKCancel => (("确定", DialogResult.OK), ("取消", DialogResult.Cancel)),
            MessageBoxButtons.YesNo => (("是(&Y)", DialogResult.Yes), ("否(&N)", DialogResult.No)),
            _ => (("确定", DialogResult.OK), ((string, DialogResult)?)null),
        };
        Button Make((string Text, DialogResult Result) spec) =>
            new() { Text = spec.Text, AutoSize = true, MinimumSize = new Size(88, 32), DialogResult = spec.Result, Margin = new Padding(8, 0, 0, 0) };
        var ok = Make(first);
        var chosen = ok;
        var dismissed = first.Item2;
        var row = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = new Padding(0, 18, 0, 0) };
        if (second is { } other)
        {
            var cancel = Make(other);
            row.Controls.Add(cancel);
            form.CancelButton = cancel;
            dismissed = other.Item2;
            if (defaultButton == MessageBoxDefaultButton.Button2) chosen = cancel;
        }
        else form.CancelButton = ok;
        row.Controls.Add(ok);
        column.Controls.Add(row);
        form.Controls.Add(column);
        form.AcceptButton = chosen;
        // 置顶只为了第一次露面：成了活动窗口（拿到前台、或者人点了它）就放开，不一直压在别的窗口上面
        form.Activated += (_, _) => { if (form.TopMost) form.TopMost = false; };
        form.Shown += (_, _) => { form.Activate(); chosen.Focus(); };
        // 右上角的 × 和 Esc 一样：没点按钮就关掉的（ShowDialog 回 Cancel）按后一个按钮的答案算
        try { return form.ShowDialog() is var result && result == DialogResult.Cancel ? dismissed : result; }
        finally { font.Dispose(); }
    }

    private static Icon? IconFor(MessageBoxIcon icon) => icon switch
    {
        MessageBoxIcon.Information => SystemIcons.Information,
        MessageBoxIcon.Warning => SystemIcons.Warning,
        MessageBoxIcon.Error => SystemIcons.Error,
        _ => null,
    };
}
