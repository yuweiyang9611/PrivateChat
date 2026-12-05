using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Media;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Ui;

/// <summary>
/// 托盘界面（WinForms，跑在主线程）。AgentService 在后台线程调用这里的方法，统一切回界面线程执行。
/// 面向的是爸妈：字大、话直白、按钮少；同意请求的窗口默认焦点在"拒绝"上，回车不会误同意。
/// </summary>
public sealed partial class TrayUi : IAgentUi, IDisposable
{
    private static readonly Font BodyFont = new("Microsoft YaHei UI", 11f);
    private static readonly Font TitleFont = new("Microsoft YaHei UI", 14f, FontStyle.Bold);
    private static readonly Color Accent = Color.FromArgb(0xE8, 0x87, 0x3A);
    private static readonly Color Danger = Color.FromArgb(0xD9, 0x30, 0x25);

    private readonly string _dataDir;
    private readonly Control _invoker;
    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _status = new("正在启动") { Enabled = false };
    private readonly ToolStripMenuItem _showCode = new("显示设备码") { Visible = false };
    private readonly ToolStripMenuItem _showProblem = new("为什么连不上…") { Visible = false };
    private readonly ToolStripMenuItem _disconnect = new("断开远程") { Visible = false };
    private readonly ToolStripMenuItem _autostart = new("开机自动启动");
    private readonly ToolStripMenuItem _checkUpdate = new("检查更新…") { Name = "CheckForUpdate", AccessibleName = "检查更新…", Enabled = false };
    private readonly Dictionary<AgentState, Icon> _icons = [];
    private HotkeyWindow? _hotkey;
    private DeviceCodeForm? _codeForm;
    private ProblemForm? _problemForm;
    private ConnectionProblem? _problem;
    private BannerForm? _banner;
    private AgentState _state = AgentState.Connecting;

    public ApplicationContext Context { get; } = new();
    public event Action? DisconnectRequested;
    public event Action? SetupRequested;
    public event Action? ExitRequested;

    /// <param name="serviceMode">装成系统服务后的界面进程：开机自启、退出由服务管（菜单里不放），"重新设置"要管理员（由调用方处理 SetupRequested）。</param>
    public TrayUi(string dataDir, bool serviceMode = false)
    {
        _dataDir = dataDir;
        _invoker = new Control();
        _invoker.CreateControl();
        _ = _invoker.Handle;

        foreach (var state in Enum.GetValues<AgentState>())
            _icons[state] = MakeIcon(state switch
            {
                AgentState.Online => Accent,
                AgentState.InSession => Danger,
                _ => Color.Gray,
            });

        var menu = new ContextMenuStrip { Font = BodyFont };
        _showCode.Click += (_, _) => _codeForm?.ShowAndActivate();
        _showProblem.Click += (_, _) => _problemForm?.ShowAndActivate();
        _disconnect.Click += (_, _) => DisconnectRequested?.Invoke();
        _autostart.Checked = SafeAutostart();
        _autostart.Click += (_, _) =>
        {
            try
            {
                Autostart.Enabled = !_autostart.Checked;
                _autostart.Checked = Autostart.Enabled;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"设置失败：{ex.Message}", "PrivateChat 远程协助");
            }
        };
        var setup = new ToolStripMenuItem("重新设置…");
        setup.Click += (_, _) =>
        {
            if (MessageBox.Show("换服务器后需要在网页上再输入设备码。还连原来的服务器就不用。继续吗？", "PrivateChat 远程协助", MessageBoxButtons.OKCancel) == DialogResult.OK)
                SetupRequested?.Invoke();
        };
        var logs = new ToolStripMenuItem("打开日志目录");
        logs.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_dataDir}\"") { UseShellExecute = true });
        var exit = new ToolStripMenuItem("退出") { Visible = !serviceMode };
        exit.Click += (_, _) => ExitRequested?.Invoke();
        _autostart.Visible = !serviceMode;
        // "检查更新"两种界面都有：按用户运行的自己查、自己换（BindUpdateCheckWithProgress）；服务模式下叫服务去查、由服务换（只装签过名的版本，BindServiceUpdateCheck）
        menu.Items.AddRange([_status, new ToolStripSeparator(), _showCode, _showProblem, _disconnect, _autostart, _checkUpdate, setup, logs, new ToolStripSeparator(), exit]);

        // 两种界面各多一项，都放在"重新设置"前面：按用户运行的有"装成系统服务…"（在"检查更新"后面），系统服务的有锁屏和管理员确认的设置
        AddInstallService(menu, serviceMode);
        if (serviceMode) AddSecureDesktopMenu(menu, before: setup);
        _tray = new NotifyIcon { Icon = _icons[AgentState.Connecting], Text = "PrivateChat 远程协助", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) =>
        {
            if (_problemForm is not null) _problemForm.ShowAndActivate();
            else if (_state == AgentState.Registering) _codeForm?.ShowAndActivate();
        };

        _hotkey = new HotkeyWindow(() => DisconnectRequested?.Invoke(), serviceMode);
    }

    internal Task SwitchVisibilityAsync(bool visible) => UiAsync(() =>
    {
        if (visible) _hotkey ??= new HotkeyWindow(() => DisconnectRequested?.Invoke(), true);
        else { _hotkey?.Dispose(); _hotkey = null; }
        _tray.Visible = visible;
        return true;
    });

    /// <summary>
    /// 把窗口带到最前面：后台程序 Activate() 常常不管用（Windows 不让它抢前台，2026-11-27 虚拟机上设备码窗口一直在资源管理器后面）。
    /// 先置顶一下、再放开（同意窗口一直置顶；这些窗口只是这一次弹到上面，之后电脑前的人点别的窗口照样能盖住它）。
    /// </summary>
    internal static void BringUp(Form form)
    {
        form.Show();
        form.WindowState = FormWindowState.Normal;
        form.TopMost = true;
        form.Activate();
        form.BeginInvoke(() => { if (!form.IsDisposed) form.TopMost = false; });
    }

    /// <summary>
    /// 装成系统服务这件事（人点过托盘菜单、或者没装成后重新起的这一份）的结果：弹一个看得见的框，不阻塞调用的一方（排到界面线程上，
    /// 消息循环还没开始时也行）。以前是托盘气泡，会被"专注助手"藏起来（虚拟机第三轮、第七轮）。
    /// </summary>
    internal void SwitchNotice(string message)
    {
        if (_invoker.IsDisposed) return;
        try { _invoker.BeginInvoke(() => FrontMessage.Show(message, icon: MessageBoxIcon.Information)); }
        catch (InvalidOperationException) { } // 正在关
    }

    private static bool SafeAutostart()
    {
        try { return Autostart.Enabled; }
        catch (Exception) { return false; }
    }

    private void Ui(Action action)
    {
        if (_invoker.IsDisposed) return;
        if (_invoker.InvokeRequired) _invoker.BeginInvoke(action);
        else action();
    }

    private Task<T> UiAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui(() =>
        {
            try { tcs.TrySetResult(func()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    public void Exit() => Ui(() =>
    {
        _updateForm?.Close();
        _autoUpdateForm?.Close();
        _tray.Visible = false;
        Context.ExitThread();
    });

    // ---- IAgentUi ----

    public void ShowDeviceCode(string? code, string? serverUrl) => Ui(() =>
    {
        if (code is null)
        {
            _codeForm?.Dispose();
            _codeForm = null;
            _showCode.Visible = false;
            return;
        }
        if (_codeForm is null || _codeForm.IsDisposed)
        {
            _codeForm = new DeviceCodeForm();
            _codeForm.ResetRequested += () => SetupRequested?.Invoke();
        }
        _codeForm.SetCode(code, serverUrl ?? "");
        _codeForm.ShowAndActivate();
        _showCode.Visible = true;
    });

    public void SetState(AgentState state, string detail) => Ui(() =>
    {
        _state = state;
        _tray.Icon = _icons[state];
        var text = state switch
        {
            AgentState.NeedsSetup => "未设置",
            AgentState.Registering => _problem is null ? "等待添加到家庭" : $"连不上服务器：{_problem.Summary}",
            AgentState.Online => $"{detail}，可以接受远程协助",
            _ => detail,
        };
        _status.Text = text;
        _stateTip = $"PrivateChat 远程协助：{text}";
        RefreshTip();
        _disconnect.Visible = state == AgentState.InSession;
        _codeForm?.SetStatus(state == AgentState.Registering ? detail : "");
    });

    public void ShowConnectionProblem(ConnectionProblem? problem, string? serverUrl) => Ui(() =>
    {
        var changed = problem?.Summary != _problem?.Summary;
        _problem = problem;
        if (problem is null)
        {
            _problemForm?.Dispose();
            _problemForm = null;
            _showProblem.Visible = false;
            return;
        }
        if (_problemForm is null || _problemForm.IsDisposed)
        {
            _problemForm = new ProblemForm(_dataDir);
            _problemForm.ResetRequested += () => SetupRequested?.Invoke();
            changed = true;
        }
        _problemForm.Set(problem, serverUrl ?? "");
        _showProblem.Visible = true;
        // 每 10 秒重试一次：只在原因第一次出现（或变了）时弹到前面，之后悄悄更新，不打扰
        if (changed) _problemForm.ShowAndActivate();
    });

    public async Task<bool?> AskConsentAsync(AgentSessionRequest request, CancellationToken ct)
        => (await AskConsentAsync(request, false, ct))?.Accept;

    public Task<ConsentAnswer?> AskConsentAsync(AgentSessionRequest request, bool offerUac, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<ConsentAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui(() =>
        {
            // 窗口还没建出来请求就已经结束了（对方取消、超时）：不弹
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetResult(null);
                return;
            }
            var form = new ConsentForm(request, offerUac);
            CancellationTokenRegistration registration = default;
            form.FormClosed += (_, _) =>
            {
                registration.Dispose();
                tcs.TrySetResult(form.Answer is { } accept ? new(accept, accept && form.AllowUac) : null);
            };
            form.Show();
            form.Activate();
            SystemSounds.Exclamation.Play();
            registration = ct.Register(() => Ui(() =>
            {
                if (!form.IsDisposed) form.Close();
            }));
            if (tcs.Task.IsCompleted) registration.Dispose();
        });
        return tcs.Task;
    }

    public void ShowBanner(AgentSessionRequest? request) => Ui(() =>
    {
        _controller = request?.ControllerName;
        _banner?.Close();
        _banner = null;
        if (request is null) return;
        _banner = new BannerForm(request, () => DisconnectRequested?.Invoke());
        _banner.Show();
        _tray.ShowBalloonTip(5000, "远程协助已开始",
            $"{request.ControllerName} 正在{(request.Mode == RemoteSessionMode.View ? "查看" : "控制")}这台电脑。随时可以点屏幕顶部的「断开」或按 Ctrl+Alt+Shift+Q。", ToolTipIcon.Info);
    });

    public Task<string?> ReadClipboardAsync() => ReadClipboardAsync(() => true);

    public Task<string?> ReadClipboardAsync(Func<bool> allowed) => UiAsync(() =>
    {
        if (!allowed()) return null;
        try { return Clipboard.ContainsText() ? Clipboard.GetText() : null; }
        catch (System.Runtime.InteropServices.ExternalException) { return null; } // 别的程序正占着剪贴板
    });

    public Task WriteClipboardAsync(string text) => WriteClipboardAsync(text, () => true);

    public Task WriteClipboardAsync(string text, Func<bool> allowed) => UiAsync(() =>
    {
        if (allowed()) Clipboard.SetText(text.Length == 0 ? " " : text);
        return true;
    });

    public void Dispose()
    {
        _updateForm?.Close();
        _autoUpdateForm?.Close();
        _hotkey?.Dispose();
        _tray.Dispose();
        foreach (var icon in _icons.Values) icon.Dispose();
        _invoker.Dispose();
    }

    /// <summary>托盘图标：圆角方块里画一台显示器。灰 = 未连接，橙 = 在线，红 = 正在被远程。</summary>
    private static Icon MakeIcon(Color color)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = RoundedRect(new Rectangle(1, 1, 30, 30), 7);
            using var fill = new SolidBrush(color);
            g.FillPath(fill, path);
            using var white = new Pen(Color.White, 2.5f);
            g.DrawRectangle(white, 7, 8, 18, 12);
            g.DrawLine(white, 16, 20, 16, 24);
            g.DrawLine(white, 11, 24.5f, 21, 24.5f);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    internal static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // ---- 窗口 ----

    private static Label Text(string text, Font? font = null, Color? color = null) => new()
    {
        Text = text,
        Font = font ?? BodyFont,
        ForeColor = color ?? SystemColors.ControlText,
        AutoSize = true,
        MaximumSize = new Size(460, 0),
        Margin = new Padding(0, 0, 0, 10),
    };

    private static Button Button(string text, bool primary = false) => new()
    {
        Text = text,
        Font = BodyFont,
        AutoSize = true,
        MinimumSize = new Size(96, 38),
        Padding = new Padding(10, 2, 10, 2),
        Margin = new Padding(8, 0, 0, 0),
        BackColor = primary ? Accent : SystemColors.Control,
        ForeColor = primary ? Color.White : SystemColors.ControlText,
        FlatStyle = primary ? FlatStyle.Flat : FlatStyle.Standard,
    };

    private static FlowLayoutPanel Column() => new() { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };

    private static FlowLayoutPanel Buttons(params Button[] buttons)
    {
        var row = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = new Padding(0, 10, 0, 0) };
        row.Controls.AddRange(buttons);
        return row;
    }

    private sealed class DeviceCodeForm : Form
    {
        private readonly Label _code = new() { Font = new Font("Consolas", 34f, FontStyle.Bold), ForeColor = Accent, AutoSize = true, Margin = new Padding(0, 4, 0, 4) };
        private readonly Label _server = TrayUi.Text("", color: Color.Gray);
        private readonly Label _status = TrayUi.Text("", color: Color.Gray);
        private string _raw = "";
        public event Action? ResetRequested;

        public DeviceCodeForm()
        {
            Text = "PrivateChat 远程协助 · 添加到家庭";
            Font = BodyFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(24);
            BackColor = Color.White;

            var col = Column();
            col.Controls.Add(TrayUi.Text("把这台电脑添加到家里", TitleFont));
            col.Controls.Add(TrayUi.Text("在 PrivateChat 网页上打开「设备」→「添加电脑」，输入下面的设备码："));
            col.Controls.Add(_code);
            col.Controls.Add(_server);
            col.Controls.Add(_status);
            var copy = Button("复制设备码", primary: true);
            copy.Click += (_, _) => Clipboard.SetText(_raw);
            var reset = Button("重新设置");
            reset.Click += (_, _) => ResetRequested?.Invoke();
            col.Controls.Add(Buttons(copy, reset));
            Controls.Add(col);
        }

        public void SetCode(string code, string server)
        {
            _raw = code;
            _code.Text = code.Length == 8 ? $"{code[..4]} {code[4..]}" : code;
            _server.Text = server.Length > 0 ? $"服务器：{server}" : "";
        }

        public void SetStatus(string text) => _status.Text = text;

        private System.Windows.Forms.Timer? _forward;
        private int _forwardTries;

        /// <summary>
        /// 服务开的界面进程没被人点过，BringUp 换不了前台（只闪任务栏）。刚装完时安装窗口会把换前台的权利让过来
        /// （<see cref="Platform.ForegroundGrant"/>），可能比这里晚一点：没到前面就隔一会儿再试，最多 20 秒，到了前面或窗口藏起来就停。
        /// 没人让过权利时（开机、自动升级后）Windows 不答应，和以前一样只闪任务栏。
        /// </summary>
        public void ShowAndActivate()
        {
            BringUp(this);
            _forwardTries = 0;
            if (Platform.ForegroundGrant.IsForeground(Handle)) return;
            if (_forward is null)
            {
                _forward = new System.Windows.Forms.Timer { Interval = Platform.ForegroundGrantRules.RetryMilliseconds };
                _forward.Tick += (_, _) =>
                {
                    if (!Platform.ForegroundGrantRules.KeepTrying(Visible, Platform.ForegroundGrant.IsForeground(Handle), ++_forwardTries))
                    {
                        _forward.Stop();
                        return;
                    }
                    if (Platform.ForegroundGrant.TrySet(Handle)) Activate();
                };
            }
            _forward.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _forward?.Dispose();
            base.Dispose(disposing);
        }

        // 关掉只是藏起来，托盘菜单"显示设备码"还能打开
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
            base.OnFormClosing(e);
        }
    }

    /// <summary>添加到家庭时连不上服务器：一句原因、该怎么办、给管理员看的详细信息（能复制）。程序在后台一直重试，连上了这个窗口自己关。</summary>
    private sealed class ProblemForm : Form
    {
        private readonly Label _summary = TrayUi.Text("", new Font("Microsoft YaHei UI", 12f, FontStyle.Bold), Danger);
        private readonly Label _advice = TrayUi.Text("");
        private readonly Label _server = TrayUi.Text("", color: Color.Gray);
        private readonly TextBox _technical = new()
        {
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Microsoft YaHei UI", 9f),
            ForeColor = Color.DimGray,
            BackColor = Color.FromArgb(0xF5, 0xF5, 0xF5),
            BorderStyle = BorderStyle.FixedSingle,
            Size = new Size(460, 96),
            Margin = new Padding(0, 0, 0, 10),
            TabStop = false,
        };
        private string _report = "";
        public event Action? ResetRequested;

        public ProblemForm(string dataDir)
        {
            Text = "PrivateChat 远程协助 · 连不上服务器";
            Font = BodyFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(24);
            BackColor = Color.White;

            var col = Column();
            col.Controls.Add(TrayUi.Text("这台电脑连不上家里的服务器", TitleFont));
            col.Controls.Add(_summary);
            col.Controls.Add(_advice);
            col.Controls.Add(_server);
            col.Controls.Add(TrayUi.Text("给管理员看的详细信息：", color: Color.Gray));
            col.Controls.Add(_technical);
            col.Controls.Add(TrayUi.Text("程序每 10 秒自动重试一次，连上之后这个窗口会自己关掉。", color: Color.Gray));
            var copy = Button("复制详细信息", primary: true);
            copy.Click += (_, _) =>
            {
                try { Clipboard.SetText(_report); }
                catch (System.Runtime.InteropServices.ExternalException) { } // 别的程序正占着剪贴板
            };
            var reset = Button("重新设置");
            reset.Click += (_, _) => ResetRequested?.Invoke();
            var logs = Button("打开日志目录");
            logs.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dataDir}\"") { UseShellExecute = true });
            col.Controls.Add(Buttons(copy, reset, logs));
            Controls.Add(col);
        }

        public void Set(ConnectionProblem problem, string server)
        {
            _summary.Text = problem.Summary;
            _advice.Text = problem.Advice;
            _server.Text = server.Length > 0 ? $"服务器：{server}" : "";
            _technical.Text = problem.Technical;
            _report = string.Join(Environment.NewLine,
                $"PrivateChat 远程协助 {AgentService.Version} 连不上服务器 {server}",
                $"原因：{problem.Summary}",
                problem.Advice,
                $"详细：{problem.Technical}",
                $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        }

        public void ShowAndActivate() => BringUp(this);

        // 关掉只是藏起来，托盘菜单"为什么连不上…"还能打开
        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
            base.OnFormClosing(e);
        }
    }

    private sealed class ConsentForm : Form
    {
        private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
        private readonly Label _countdown = TrayUi.Text("", color: Color.Gray);
        private int _left;
        public bool? Answer { get; private set; }

        private CheckBox? _uac;
        public bool AllowUac => _uac?.Checked == true;

        public ConsentForm(AgentSessionRequest request, bool offerUac)
        {
            Text = "PrivateChat 远程协助";
            Font = BodyFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(24);
            BackColor = Color.White;
            TopMost = true;
            ShowInTaskbar = true;

            var view = request.Mode == RemoteSessionMode.View;
            var col = Column();
            col.Controls.Add(TrayUi.Text(view ? $"{request.ControllerName} 想看看你的屏幕" : $"{request.ControllerName} 想远程控制这台电脑", TitleFont));
            col.Controls.Add(TrayUi.Text(view
                ? "同意后对方能看到你的屏幕、听到电脑播放的声音，但不能操作。"
                : "同意后对方能看到你的屏幕、听到电脑播放的声音，并用鼠标键盘帮你操作。"));
            col.Controls.Add(TrayUi.Text("随时可以点屏幕顶部红条上的「断开」，或按 Ctrl+Alt+Shift+Q 结束。", color: Color.DimGray));
            if (offerUac) _uac = AddConsentOption(col);
            col.Controls.Add(_countdown);
            var accept = Button("同意", primary: true);
            var decline = Button("拒绝");
            accept.Click += (_, _) =>
            {
                Answer = true;
                Close();
            };
            decline.Click += (_, _) =>
            {
                Answer = false;
                Close();
            };
            CancelButton = decline;
            col.Controls.Add(Buttons(accept, decline));
            Controls.Add(col);
            Shown += (_, _) => decline.Focus();

            _left = Math.Max(1, request.ExpiresInSeconds);
            UpdateCountdown();
            _timer.Tick += (_, _) =>
            {
                _left--;
                UpdateCountdown();
                if (_left <= 0) Close();
            };
            _timer.Start();
        }

        private void UpdateCountdown() => _countdown.Text = $"{_left} 秒后自动拒绝";

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _timer.Dispose();
            base.OnFormClosed(e);
        }
    }

    /// <summary>屏幕顶部正中的红条：不抢焦点、不进任务栏、始终在最上面。</summary>
    private sealed class BannerForm : Form
    {
        public BannerForm(AgentSessionRequest request, Action disconnect)
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Danger;
            StartPosition = FormStartPosition.Manual;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(14, 6, 6, 6);

            var row = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true, WrapContents = false, BackColor = Danger };
            row.Controls.Add(new Label
            {
                Text = $"● 正在被 {request.ControllerName} 远程{(request.Mode == RemoteSessionMode.View ? "查看" : "控制")}",
                Font = BodyFont,
                ForeColor = Color.White,
                AutoSize = true,
                Margin = new Padding(0, 7, 12, 0),
            });
            var button = new Button
            {
                Text = "断开",
                Font = BodyFont,
                AutoSize = true,
                BackColor = Color.White,
                ForeColor = Danger,
                FlatStyle = FlatStyle.Flat,
                Padding = new Padding(8, 0, 8, 0),
            };
            button.FlatAppearance.BorderSize = 0;
            button.Click += (_, _) => disconnect();
            row.Controls.Add(button);
            Controls.Add(row);
            Load += (_, _) =>
            {
                var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
                Location = new Point(area.X + (area.Width - Width) / 2, area.Y);
            };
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
    }

    /// <summary>全局快捷键 Ctrl+Alt+Shift+Q：立即断开。</summary>
    private sealed class HotkeyWindow : NativeWindow, IDisposable
    {
        private const int WM_HOTKEY = 0x0312, Id = 0x5043;
        private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
        private readonly Action _pressed;
        private System.Windows.Forms.Timer? _retry;

        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
        [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

        public HotkeyWindow(Action pressed, bool retry)
        {
            _pressed = pressed;
            CreateHandle(new CreateParams());
            if (Register()) return;
            AgentLog.Warn("快捷键 Ctrl+Alt+Shift+Q 注册失败（被别的程序占用了），仍可以点红条上的「断开」");
            if (!retry) return;
            _retry = new System.Windows.Forms.Timer { Interval = 5000 };
            _retry.Tick += (_, _) =>
            {
                if (!Register()) return;
                _retry?.Dispose();
                _retry = null;
                AgentLog.Info("快捷键 Ctrl+Alt+Shift+Q 已经可以用了");
            };
            _retry.Start();
        }

        private bool Register() => Handle != IntPtr.Zero && RegisterHotKey(Handle, Id, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, (uint)Keys.Q);

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam == Id) _pressed();
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            _retry?.Dispose();
            if (Handle != IntPtr.Zero) UnregisterHotKey(Handle, Id);
            DestroyHandle();
        }
    }
}
