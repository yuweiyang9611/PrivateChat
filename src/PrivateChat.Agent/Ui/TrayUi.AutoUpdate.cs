namespace PrivateChat.Agent.Ui;

public sealed partial class TrayUi
{
    private AutoUpdateForm? _autoUpdateForm;
    private string? _autoUpdateHiddenFor;
    private string _stateTip = "PrivateChat 远程协助";
    private string? _updateTip;

    /// <summary>
    /// 自动升级的进度：屏幕右下角弹一个小窗口（不抢焦点、不进任务栏、一直在最上面），托盘图标的提示也跟着变。后台线程调，切回界面线程。
    /// 点了"隐藏"：升级照常进行，这个进程里同一个版本不再弹，托盘提示照样更新。托盘里手动"检查更新…"的窗口开着时不新弹（那边有自己的进度）。
    /// 失败 20 秒、完成 8 秒后自己关；"正在换上新版本"一直开着（这个进程马上退出、新版本重新打开）。
    /// </summary>
    public void ShowUpdate(UpdateDisplay update) => Ui(() =>
    {
        _updateTip = UpdateDisplayText.Tooltip(update);
        RefreshTip();
        var form = _autoUpdateForm is { IsDisposed: false } open ? open : null;
        if (form is null)
        {
            if (_updateForm is not null || update.Version == _autoUpdateHiddenFor) return;
            var created = new AutoUpdateForm();
            created.HiddenByUser += version => _autoUpdateHiddenFor = version;
            created.FormClosed += (_, _) =>
            {
                if (_autoUpdateForm == created) _autoUpdateForm = null;
            };
            _autoUpdateForm = form = created;
        }
        form.Set(update);
    });

    // 正在自动升级时托盘提示说升级到哪了，否则是平常的状态（SetState）
    private void RefreshTip()
    {
        var tip = _updateTip is { } updating ? $"PrivateChat 远程协助：{updating}" : _stateTip;
        _tray.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    /// <summary>右下角的"正在更新"小窗口：和顶部红条一样不抢焦点、不进任务栏、一直在最上面；只有一个"隐藏"按钮，隐藏不影响升级。</summary>
    private sealed class AutoUpdateForm : Form
    {
        private const int ContentWidth = 380;
        private static readonly Font HeadFont = new("Microsoft YaHei UI", 12f, FontStyle.Bold);
        private static readonly Font SmallFont = new("Microsoft YaHei UI", 9.5f);
        private readonly Label _title = Line("", HeadFont);
        private readonly ProgressBar _bar = new()
        {
            Name = "AutoUpdateProgress", Height = 10, Margin = new Padding(0, 2, 0, 10), AccessibleName = "更新进度",
        };
        private readonly Label _main = Line("");
        private readonly Label _detail = Line("", SmallFont, Color.DimGray);
        private readonly System.Windows.Forms.Timer _autoClose = new();
        private string _version = "";

        /// <summary>电脑前的人点了"隐藏"（参数是这个窗口在显示的版本）。</summary>
        public event Action<string>? HiddenByUser;

        public AutoUpdateForm()
        {
            Name = "AutoUpdateForm";
            Text = UpdateDisplayText.Caption;
            Font = BodyFont;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(18, 14, 18, 14);
            BackColor = Color.White;
            ResizeRedraw = true;

            _title.Name = "AutoUpdateTitle";
            _main.Name = "AutoUpdateStatus";
            _detail.Name = "AutoUpdateDetails";
            var hide = Button("隐藏");
            hide.Name = "HideAutoUpdate";
            hide.Click += (_, _) =>
            {
                HiddenByUser?.Invoke(_version);
                Close();
            };
            // 宽度固定：下载进度每半秒变一次，窗口不跟着忽宽忽窄。字是按点算的、高 DPI 下会变大，宽度跟着按 DPI 放大，免得一行字折成两行
            var width = LogicalToDeviceUnits(ContentWidth);
            var caption = Line(UpdateDisplayText.Caption, SmallFont, Color.Gray);
            foreach (var label in new[] { caption, _title, _main, _detail }) label.MaximumSize = new Size(width, 0);
            _bar.Width = width;
            var col = Column();
            col.MinimumSize = new Size(width, 0);
            col.Controls.Add(caption);
            col.Controls.Add(_title);
            col.Controls.Add(_bar);
            col.Controls.Add(_main);
            col.Controls.Add(_detail);
            col.Controls.Add(Buttons(hide));
            Controls.Add(col);

            _autoClose.Tick += (_, _) =>
            {
                _autoClose.Stop();
                Close();
            };
            Load += (_, _) => PlaceBottomRight();
            SizeChanged += (_, _) => PlaceBottomRight();
        }

        public void Set(UpdateDisplay update)
        {
            _version = update.Version;
            var lines = UpdateDisplayText.Lines(update);
            _title.Text = lines.Title;
            _main.Text = lines.Main;
            _detail.Text = lines.Detail ?? "";
            _detail.Visible = lines.Detail is not null;

            // 下载时按百分比走；核对、换版本时来回走（不知道要多久）；失败、完成时不要进度条
            _bar.Visible = update.Stage is not (UpdateDisplayStage.Failed or UpdateDisplayStage.Done or UpdateDisplayStage.Waiting);
            if (UpdateDisplayText.Percent(update) is { } percent)
            {
                if (_bar.Style != ProgressBarStyle.Continuous) _bar.Style = ProgressBarStyle.Continuous;
                _bar.Value = percent;
            }
            else if (_bar.Visible && _bar.Style != ProgressBarStyle.Marquee) _bar.Style = ProgressBarStyle.Marquee;

            _autoClose.Stop();
            if (UpdateDisplayText.AutoCloseSeconds(update.Stage) is { } seconds)
            {
                _autoClose.Interval = seconds * 1000;
                _autoClose.Start();
            }
            if (!Visible) Show(); // ShowWithoutActivation：不抢正在打字的那个窗口的焦点
            PlaceBottomRight();
        }

        private static Label Line(string text, Font? font = null, Color? color = null)
        {
            var label = TrayUi.Text(text, font, color);
            label.Margin = new Padding(0, 0, 0, 6);
            return label;
        }

        private void PlaceBottomRight()
        {
            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
            Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
        }

        // 没有标题栏：画一圈细边，免得白窗口贴在白色的窗口上看不出边
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using var pen = new Pen(Color.FromArgb(0xC8, 0xC8, 0xC8));
            e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
        }

        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                const int WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
                var cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _autoClose.Dispose();
            base.OnFormClosed(e);
        }
    }
}
