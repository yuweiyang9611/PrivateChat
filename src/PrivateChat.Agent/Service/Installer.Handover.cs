using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

internal static partial class Installer
{
    private static int SwitchFromCli(string text, string? devDirectory)
    {
        if (!AgentConfig.TryParseSetup(text, out var url, out var id, out var secret)) return InstallerExit.Usage;
        HandoverPayload payload;
        try { payload = new HandoverPayload(1, "setup", url, id ?? "", secret ?? "", null, null, null, Environment.MachineName).Validate(); }
        catch (HandoverException) { return InstallerExit.Usage; }
        var result = Task.Run(() => ServiceSwitch.RunAsync(() => Task.FromResult(payload), new Progress<string>(Console.WriteLine),
            0, CancellationToken.None, devDirectory, preview: () => HandoverPreview.From(payload))).GetAwaiter().GetResult();
        // 装好了：前台可能回到发起安装的这一方，退出前把换前台的权利让给服务开的界面进程（设备码窗口，见 ForegroundGrant）
        if (result.Committed && devDirectory is null) ForegroundGrant.GrantToInstalled(ServicePaths.ProgramExe);
        if (result.Code == InstallerExit.Cancelled) Ui.FrontMessage.Show("要管理员同意才能继续。", Title);
        // 没装成都要说一声（以前只有"操作失败"才弹窗，交接失败时提权后的窗口一关就什么都没有了）
        else if (result.Code != InstallerExit.Ok && devDirectory is null)
        {
            var shown = result.Message.Contains(InstallerFailure.WhereToLook, StringComparison.Ordinal) ? result.Message : $"{result.Message}{Environment.NewLine}{InstallerFailure.WhereToLook}";
            ShowOnTop($"安装没有完成：{shown}");
        }
        return result.Code;
    }

    private sealed class InstallerHandover(HandoverPayload payload, Guid id, HandoverApproval approval)
    {
        internal Guid Id => id;
        internal HandoverPayload Payload => payload;
        internal HandoverResult? Result { get; private set; }
        internal void Recovered() => Result = HandoverResult.FromCode(0, payload.DeviceId) with { Message = "设置已保存" };

        internal void CheckApproval(AgentConfig? previous, bool registered)
        {
            if (registered && previous is null && payload.Kind == "adopt" && ServiceDeviceMarker.Read() == payload.DeviceId)
                throw new HandoverException(InstallerExit.UnreadablePairing);
            if (!approval.Covers(HandoverApproval.Describe(previous, payload, registered)))
                throw new IOException("原有配对刚刚发生了变化，请重新运行安装程序并确认。");
        }

        internal async Task StartAsync(ServiceControl.Recovery recovery, CancellationToken ct)
        {
            if (InstallTransaction.Expired(id)) throw new HandoverException();
            await using var listener = new HandoverListener(PipeChannel.Security(PipeChannel.LocalSystem), ct);
            using var installer = Process.GetCurrentProcess();
            InstallTransaction.Grant(new(id, new(listener.Name, installer.Id), installer.StartTime.ToFileTimeUtc(), approval.Replace));
            // 在拿到第一次启动的进程句柄之前暂不开故障重启。之后一直核对这个进程。
            ServiceControl.WriteRecovery(Name, new(0, null, null, [], false));
            try { ServiceControl.Start(Name, ["--transaction", id.ToString("N"), "--handover-pipe", listener.Name, "--handover-pid", installer.Id.ToString()]); }
            catch (Win32Exception) { throw new HandoverException(InstallerExit.ServiceStartFailed); }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            int? pid;
            while ((pid = ServiceControl.ProcessId(Name)) is null)
            {
                if (ServiceControl.State(Name) is null or ServiceControl.Stopped || deadline.IsCancellationRequested)
                    throw new HandoverException(InstallerExit.ServiceStartFailed);
                await Task.Delay(50, ct);
            }
            ObservedProcess first;
            try { first = new ObservedProcess(pid.Value); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 5 && ProcessList.EnableDebugPrivilege())
            {
                try { first = new ObservedProcess(pid.Value); }
                catch (Win32Exception) when (ServiceControl.ProcessId(Name) != pid) { throw new HandoverException(InstallerExit.ServiceStartFailed); }
            }
            catch (Win32Exception) when (ServiceControl.ProcessId(Name) != pid) { throw new HandoverException(InstallerExit.ServiceStartFailed); }
            using var service = first;
            while (!listener.Connection.IsCompleted && !first.HasExited)
            {
                deadline.Token.ThrowIfCancellationRequested();
                await Task.WhenAny(listener.Connection, Task.Delay(100, deadline.Token));
            }
            if (first.HasExited) throw new HandoverException(InstallerExit.ServiceStartFailed);
            var channel = await listener.Connection;
            if (channel.RemoteProcessId != pid) throw new HandoverException(InstallerExit.ServiceStartFailed);
            ServiceControl.WriteRecovery(Name, recovery);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            try { Result = await HandoverPipe.ServeAsync(channel, Provide, null, deadline.Token); }
            catch (Exception)
            {
                var outcome = InstallTransaction.Outcome(id);
                if (outcome == 0) { Recovered(); return; }
                throw new HandoverException(outcome ?? (first.HasExited ? InstallerExit.ServiceStartFailed : InstallerExit.HandoverFailed));
            }
            if (!Result.Committed) throw new HandoverException(Result.Code, refused: true);
            if (InstallTransaction.Outcome(id) != 0) throw new HandoverException();

            Task<HandoverPayload> Provide()
            {
                // 来要配置的是 SYSTEM（服务）：从管道上看它的令牌（不在模拟着它的时候跑托管代码，见 PipeClientIdentity）
                if (!channel.Client().System || first.HasExited) throw new HandoverException();
                return Task.FromResult(payload);
            }
        }
    }

    private sealed class HandoverForm : Form
    {
        private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical };
        private readonly Button _install = new() { Text = "安装", AutoSize = true, Enabled = false };
        private readonly Button _cancel = new() { Text = "取消", AutoSize = true };
        private readonly TaskCompletionSource<bool> _choice = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _reading = new();
        private readonly System.Windows.Forms.Timer _close = new() { Interval = 10_000 };
        private bool _started, _finished;
        internal int ExitCode { get; private set; } = InstallerExit.Cancelled;

        internal HandoverForm(FileStream source, HandoverEndpoint tray)
        {
            Text = $"{Title} · 安装";
            Font = new Font("Microsoft YaHei UI", 10.5f);
            ClientSize = new Size(570, 290);
            StartPosition = FormStartPosition.CenterScreen;
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
            buttons.Controls.AddRange([_cancel, _install]);
            Controls.Add(_log);
            Controls.Add(buttons);
            AcceptButton = CancelButton = _cancel;
            _cancel.DialogResult = DialogResult.None;
            _cancel.Click += (_, _) => { if (_finished) Close(); else Cancel(); };
            _install.Click += (_, _) =>
            {
                _started = true;
                _install.Enabled = _cancel.Enabled = false;
                _choice.TrySetResult(true);
            };
            FormClosing += (_, e) => { if (_finished) return; e.Cancel = true; if (!_started) Cancel(); };
            _close.Tick += (_, _) => Close();
            Shown += async (_, _) =>
            {
                _cancel.Focus();
                var result = await Task.Run(() => RunAsync(source, tray));
                ExitCode = result.Code;
                _finished = true;
                if (ExitCode == InstallerExit.Cancelled) { Close(); return; }
                _log.AppendText(result.Message + "。\r\n");
                _install.Visible = false;
                _cancel.Text = "好";
                _cancel.Enabled = true;
                _cancel.Focus();
                if (!result.Committed && result.Code != InstallerExit.RollbackIncomplete) Close();
                else _close.Start();
                if (result.Committed) GrantForeground();
            };
        }

        /// <summary>
        /// 装好了：这个窗口刚被点过「安装」，拿着前台。服务在用户桌面上开的界面进程马上要弹设备码窗口，
        /// 但它没有换前台的权利。这个窗口开着、还在最前面的这几秒里，每隔一会儿把权利让给它（它可能还没起来），见 <see cref="ForegroundGrant"/>。
        /// </summary>
        private void GrantForeground()
        {
            var timer = new System.Windows.Forms.Timer { Interval = 300 };
            void Grant()
            {
                if (IsDisposed || !ForegroundGrant.IsForeground(Handle)) return;
                ForegroundGrant.GrantToInstalled(ServicePaths.ProgramExe);
            }
            timer.Tick += (_, _) => Grant();
            FormClosing += (_, _) => { Grant(); timer.Dispose(); };
            Grant();
            timer.Start();
        }

        private void Cancel() { _choice.TrySetResult(false); _reading.Cancel(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _close.Dispose(); _reading.Dispose(); }
            base.Dispose(disposing);
        }

        private async Task<HandoverResult> RunAsync(FileStream source, HandoverEndpoint tray)
        {
            PipeChannel? channel = null;
            var id = Guid.NewGuid();
            HandoverResult result;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(_reading.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(90));
                channel = await tray.ConnectAsync(handshake.Token);
                // 调用方以 Identification 回连并发一条消息。从该消息的 Windows 身份读取 SID。
                var acl = PipeChannel.Security(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
                await channel.SendAsync(new JsonObject { ["cmd"] = "account" }, handshake.Token);
                var hint = (await channel.ReceiveAsync(handshake.Token))?["sid"]?.GetValue<string>() ?? throw new HandoverException();
                var expectedSid = new SecurityIdentifier(hint);
                acl.AddAccessRule(new PipeAccessRule(expectedSid, PipeAccessRights.ReadWrite, AccessControlType.Allow));
                // 没提权的发起方要往这个管道里写：管道带"中"的完整性标签，在建的那一下用原生接口写进去（mediumLabel，不要特权）。
                // 以前用 .NET 的 Audit 那一节写，要 SeSecurityPrivilege，建管道直接失败（0x80070522，2026-11-27 虚拟机第三轮：
                // 命令行安装、首次运行、托盘切换都卡在这里）。谁能连还是看 DACL（这个账户 + 管理员）、进程号和管道上的身份
                string? sid = null;
                await using (var identity = new HandoverListener(acl, handshake.Token, Task.FromResult<int?>(tray.Pid), mediumLabel: true))
                {
                    using var self = Process.GetCurrentProcess();
                    await channel.SendAsync(new JsonObject { ["created"] = self.StartTime.ToFileTimeUtc(), ["cmd"] = "identify", ["pipe"] = identity.Name, ["transaction"] = id }, handshake.Token);
                    var client = await identity.Connection;
                    if ((await client.ReceiveAsync(handshake.Token))?["cmd"]?.GetValue<string>() != "identity") throw new HandoverException();
                    // 从管道上看发起方的账户（Windows 核对的）；以前在模拟着它的时候用 WindowsIdentity，第一次装程序集失败（虚拟机第四轮）
                    sid = client.Client().Sid;
                }
                if (expectedSid.Value != sid) throw new HandoverException();
                var preview = await HandoverPipe.PreviewAsync(channel, handshake.Token);
                var account = sid;
                try { account = new SecurityIdentifier(sid!).Translate(typeof(NTAccount)).Value; } catch (IdentityNotMappedException) { }
                var old = InstalledService.Capture();
                var unfinished = InstallTransaction.Read();
                var previous = CarriedConfig(unfinished, old);
                var approval = HandoverApproval.Describe(previous, preview, old.Registered);
                var sourceAddress = AgentConfig.DisplayServer(preview.ServerUrl) + new Uri(preview.ServerUrl).AbsolutePath.TrimEnd('/');
                var pairing = approval.PairingText(previous);
                // 托盘切换过来的：说清楚配对留着、这个账户里的那一份会关掉（虚拟机第七轮：只写了设备编号）
                var handedOver = approval.HandoverText(preview);
                if (handedOver.Length > 0) pairing = pairing.Length == 0 ? handedOver : pairing + "\r\n" + handedOver;
                BeginInvoke(() =>
                {
                    _log.Text = (unfinished?.RestoreBlocked == true ? BlockedMessage + "\r\n" : "") + $"这台电脑将连接到：{approval.Address}\r\n发起安装的 Windows 账户：{account}（{sid}）\r\n"
                        + (sourceAddress == approval.Address ? "" : $"原程序使用的服务器：{sourceAddress}\r\n")
                        + $"电脑名称：{preview.DeviceName}\r\n设备编号：{approval.DeviceText(previous, preview)}\r\n"
                        + (pairing.Length == 0 ? "" : pairing + "\r\n");
                    _install.Enabled = true;
                    _cancel.Focus();
                });
                using var confirmation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                using var timeout = confirmation.Token.Register(() => _choice.TrySetResult(false));
                if (!await _choice.Task) throw new HandoverException(InstallerExit.Cancelled);
                using var guard = SafeDirectory.TransactionLock(Guid.Empty, wait: false);
                RecoverPrevious(Progress);
                var reservation = Capture(InstalledService.Capture(), id, handover: true, uninstall: false);
                reservation.Begin(new(1, preview.Kind, preview.ServerUrl, "", "", preview.DeviceId, null, sid));
                try
                {
                    var supplied = await HandoverPipe.RequestAsync(channel, TimeSpan.FromSeconds(60), _reading.Token);
                    var payload = (supplied with { RequesterSid = sid ?? throw new HandoverException() }).Validate();
                    if (HandoverPreview.From(payload) != preview) throw new HandoverException();
                    var handover = new InstallerHandover(payload, id, approval);
                    using var watchdog = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                    await InstallAsync(source, null, Progress, watchdog.Token, handover, reservation: reservation);
                    result = handover.Result ?? throw new HandoverException();
                }
                finally
                {
                    if (InstallTransaction.Read() is { } left && left.Id == id && !left.StopAttempted && !left.ChangingImage && !left.ChangingService)
                        RecoverPrevious(Progress);
                }
            }
            catch (Exception ex)
            {
                int code = ex switch
                {
                    _ when _reading.IsCancellationRequested => InstallerExit.Cancelled,
                    HandoverException error => error.Code,
                    ReleaseSignatureException => InstallerExit.Signature,
                    DirectoryUntrustedException => InstallerExit.DirectoryUntrusted,
                    TimeoutException or OperationCanceledException or EndOfStreamException => InstallerExit.HandoverFailed,
                    _ => _started ? InstallerExit.Failed : InstallerExit.HandoverFailed,
                };
                // 原因记下来（带堆栈、事件日志），回给发起的那一方的话是说得清的中文
                result = HandoverResult.FromCode(code);
                if (code != InstallerExit.Cancelled)
                {
                    var reason = InstallerFailure.Report("安装", ex);
                    Progress(reason);
                    result = result with { Message = $"{InstallerExit.Message(code)}：{reason}" };
                }
            }
            if (channel is not null)
            {
                await using (channel) await HandoverPipe.SendResultAsync(channel, result, CancellationToken.None);
            }
            return result;

            void Progress(string line)
            {
                BeginInvoke(() => _log.AppendText(line + "\r\n"));
                if (channel is null) return;
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { channel.SendAsync(new JsonObject { ["cmd"] = "progress", ["text"] = line }, deadline.Token).GetAwaiter().GetResult(); }
                catch (Exception) { }
            }
        }
    }
}
