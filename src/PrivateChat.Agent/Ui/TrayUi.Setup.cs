using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Ui;

public sealed partial class TrayUi
{
    private FirstRunInstall? _firstRun;
    internal event Action? ServiceTookOver;

    internal void BindFirstRun(FirstRunInstall firstRun) => _firstRun = firstRun;

    public Task<string?> AskSetupAsync(string? error, CancellationToken ct) => AskSetupAsync(error, isReset: false, ct);

    public async Task<string?> AskSetupAsync(string? error, bool isReset, CancellationToken ct)
    {
        var prefill = _firstRun is not null && !isReset && string.IsNullOrEmpty(error) ? ReadSetupClipboardAsync(ct) : Task.FromResult<string?>(null);
        var offer = _firstRun is { } firstRun && await firstRun.CheckAsync(isReset, ct) == FirstRunOffer.Offer;
        var initialText = await prefill;
        var show = await UiAsync(() => ShowSetupAsync(error, isReset, offer, initialText, ct)).WaitAsync(ct);
        return await show.WaitAsync(ct);
    }

    private static async Task<string?> ReadSetupClipboardAsync(CancellationToken ct)
    {
        try
        {
            // 刚启动时线程池、剪贴板都可能慢一点（虚拟机上 200 ms 不够）：最多等 1 秒
            var text = await Task.Run(FirstRunClipboard.ReadSetup, ct).WaitAsync(TimeSpan.FromSeconds(1), ct);
            // 只认网页「添加电脑」里复制的配置串（PCA1. 开头、解得出服务器地址）：剪贴板里别的东西（包括单独一个网址）不往窗口里填
            if (text is not null && text.StartsWith("PCA1.", StringComparison.Ordinal) && FirstRunRules.SetupAddress(text).Length > 0) return text;
            AgentLog.Info(text is null ? "剪贴板里没有文字，不预先填配置串" : "剪贴板里不是网页「添加电脑」里的配置串，不预先填");
            return null;
        }
        catch (TimeoutException)
        {
            AgentLog.Info("读剪贴板超过 1 秒，不预先填配置串");
            return null;
        }
    }

    private async Task<string?> ShowSetupAsync(string? error, bool isReset, bool offer, string? initialText, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return null;
        bool serviceTakesOver = false;
        using var form = new SetupForm(error, initialText, offer ? InstallAsync : null);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        form.FormClosed += (_, _) => closed.TrySetResult();
        using (ct.Register(() => Ui(() => { if (!form.IsDisposed) form.Close(); })))
        {
            if (ct.IsCancellationRequested) return null;
            form.Show();
            form.Activate();
            await closed.Task;
        }
        if (ct.IsCancellationRequested) return null;
        if (serviceTakesOver)
        {
            _firstRun?.Dispose();
            ServiceTookOver?.Invoke();
        }
        else if (form.Value is { } value && AgentConfig.TryParseSetup(value, out _, out _, out _))
            _firstRun?.Dispose(); // 继续按用户运行后，自动更新可以换掉程序文件。
        return form.Value;

        async Task<string?> InstallAsync(SetupForm setup, string text)
        {
            var firstRun = _firstRun!;
            var check = await firstRun.CheckAsync(isReset, ct);
            if (ct.IsCancellationRequested || setup.IsDisposed) return null;
            if (check != FirstRunOffer.Offer) return FirstRunRules.Refusal(check);

            using var installing = new Form
            {
                Text = "正在装成系统服务…",
                Font = BodyFont,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                ControlBox = false,
                StartPosition = FormStartPosition.CenterScreen,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(24),
            };
            var column = Column();
            column.Controls.Add(Text(FirstRunRules.Choice(Elevation.Current()).Instructions));
            installing.Controls.Add(column);
            bool finished = false;
            installing.FormClosing += (_, e) => e.Cancel = !finished;
            (FirstRunOutcome Outcome, FirstRunOffer? Refusal, string? Reason) result;
            setup.Hide();
            try
            {
                installing.Show();
                installing.Activate();
                result = await firstRun.RunAsync(text, installing.Handle, ct);
            }
            finally
            {
                finished = true;
                installing.Close();
            }

            if (ct.IsCancellationRequested || setup.IsDisposed) return null;
            if (result.Refusal is { } refusal)
            {
                setup.Show();
                setup.Activate();
                return FirstRunRules.Refusal(refusal);
            }
            if (result.Outcome == FirstRunOutcome.Resume)
            {
                // 点的是"装成系统服务"：没装成要说清楚再接着按用户运行，不能悄悄换成别的（2026-11-27 虚拟机第三轮）
                setup.Show();
                MessageBox.Show(setup, FirstRunRules.FellBackToUser(result.Reason ?? FirstRunRules.ShortReason(null, Service.InstallerExit.HandoverFailed)),
                    setup.Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                setup.Choose(text);
                return null;
            }
            if (result.Outcome == FirstRunOutcome.Stuck)
                MessageBox.Show("还没确定装好没有。请让家里管电脑的人重新运行安装程序，或卸载后再装。", setup.Text);
            // 装好了：安装窗口关掉后前台可能回到这里，退出前把换前台的权利让给服务开的界面进程，设备码窗口才能到最前面
            else Platform.ForegroundGrant.GrantToInstalled(Service.ServicePaths.ProgramExe);
            serviceTakesOver = true;
            setup.Close();
            return null;
        }

    }

    private sealed class SetupForm : Form
    {
        private const string InvalidSetup = "配置串或服务器地址不对，请从网页「添加电脑」里复制";
        private readonly TextBox _input = new() { Font = BodyFont, Width = 460, MaxLength = FirstRunRules.MaxSetupChars + 1 };
        public string? Value { get; private set; }

        public SetupForm(string? error, string? initialText, Func<SetupForm, string, Task<string?>>? install)
        {
            Text = "PrivateChat 远程协助 · 设置";
            Font = BodyFont;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(24);
            BackColor = Color.White;
            TopMost = true;

            var col = Column();
            col.Controls.Add(TrayUi.Text("连接到家里的 PrivateChat", TitleFont));
            col.Controls.Add(TrayUi.Text("在 PrivateChat 网页上打开「设备」→「添加电脑」，复制里面的配置串，粘贴到下面："));
            col.Controls.Add(_input);
            var addressLabel = TrayUi.Text("服务器地址");
            var address = new TextBox { Font = BodyFont, Width = _input.Width, ReadOnly = true, AccessibleName = addressLabel.Text };
            addressLabel.Visible = address.Visible = false;
            col.Controls.Add(addressLabel);
            col.Controls.Add(address);
            _input.TextChanged += (_, _) =>
            {
                var server = FirstRunRules.SetupAddress(_input.Text);
                address.Text = server;
                addressLabel.Visible = address.Visible = server.Length > 0;
            };
            _input.Text = initialText ?? "";
            var message = TrayUi.Text(error ?? "", color: Danger);
            message.Visible = !string.IsNullOrEmpty(error);
            col.Controls.Add(message);
            var cancel = Button("取消");
            cancel.Click += (_, _) => Close();
            CancelButton = cancel;
            if (install is not null)
            {
                var (primary, secondary, instructions) = FirstRunRules.Choice(Elevation.Current());
                var service = Button(primary, primary: true);
                var perUser = Button(secondary);
                service.Click += async (_, _) =>
                {
                    var text = _input.Text;
                    if (!FirstRunInstall.TryPayload(text, out _))
                    {
                        ShowError("这份配置串不能用来装系统服务，请从家里的网页重新复制。");
                        _input.Focus();
                        return;
                    }
                    Enabled = false;
                    try
                    {
                        if (await install(this, text) is { } refusal) ShowError(refusal);
                    }
                    catch (OperationCanceledException) { }
                    finally { if (!IsDisposed) Enabled = true; }
                };
                perUser.Click += (_, _) => ChooseForUser();
                col.Controls.Add(service);
                col.Controls.Add(TrayUi.Text(FirstRunRules.ServiceBenefit));
                col.Controls.Add(TrayUi.Text(instructions));
                col.Controls.Add(Buttons(perUser, cancel));
                AcceptButton = service;
            }
            else
            {
                var ok = Button("下一步", primary: true);
                ok.Click += (_, _) => ChooseForUser();
                AcceptButton = ok;
                col.Controls.Add(Buttons(ok, cancel));
            }
            Controls.Add(col);

            void ChooseForUser()
            {
                if (_input.TextLength > FirstRunRules.MaxSetupChars)
                {
                    ShowError(InvalidSetup);
                    _input.Focus();
                }
                else Choose(_input.Text);
            }

            void ShowError(string text)
            {
                message.Text = text;
                message.Visible = true;
            }
        }

        public void Choose(string text)
        {
            Value = text.Trim();
            Close();
        }
    }
}
