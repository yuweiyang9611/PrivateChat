using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 装成系统服务 / 卸载 / 重新设置（都要管理员；没提权的话以管理员身份重新起自己，电脑前的人点一次 UAC）：
///   --install [配置串]   拷到 Program Files、核对发布签名、建好只有 SYSTEM 和管理员能动的数据目录、打开 Ctrl+Alt+Del 的策略、
///                        装服务并启动、经管理管道把配置串交给服务（之后托盘会弹设备码）、登记到"设置 → 应用"里
///   --uninstall          停掉删掉服务、还原策略、删掉程序和数据
///   --configure          重新输入配置串（托盘"重新设置"起的）
/// 安全上要注意的（见 docs/DESIGN.md"远程协助：UAC、锁屏"）：
/// - 先拷进 Program Files 再核对那一份的签名：从"下载"文件夹运行时，点 UAC 的工夫里同一个用户的程序可以把那个 exe 换掉；
/// - ProgramData 下的目录可能是普通用户先建好的（他是所有者，能改权限）或者是个目录联接：这种的挪开、重建，所有者设成管理员组；
/// - 原来的 SoftwareSASGeneration 记在 install.json 里，卸载时还原（原来没设就删掉）。
/// </summary>
internal static class Installer
{
    private const string Title = "PrivateChat 远程协助";
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PrivateChatAgent";
    private const string Name = ServicePaths.ServiceName;

    public static int Run(string[] args)
    {
        // 父进程等提权结果期间也保持文件打开，安装窗口打开后一直使用同一份内容。
        try
        {
            var path = Environment.ProcessPath!;
            var share = string.Equals(path, ServicePaths.ProgramExe, StringComparison.OrdinalIgnoreCase) ? FileShare.Read | FileShare.Delete : FileShare.Read;
            using var source = args[0] == "--install" ? new FileStream(path, FileMode.Open, FileAccess.Read, share) : null;
            return Run(args, source);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"操作没有完成：{ex.Message}", Title);
            return InstallerExit.Failed;
        }
    }

    private static int Run(string[] args, FileStream? source)
    {
        var command = args[0];
        if (!ServiceControl.IsElevatedAdministrator())
        {
            try
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var child = Process.Start(start);
                if (child is null) return InstallerExit.Failed;
                child.WaitForExit();
                return child.ExitCode;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                MessageBox.Show("要管理员同意才能继续。", Title);
                return InstallerExit.Cancelled;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"没能以管理员身份启动：{ex.Message}", Title);
                return InstallerExit.Failed;
            }
        }
        ApplicationConfiguration.Initialize();
        switch (command)
        {
            case "--install":
                using (var form = new InstallForm(source!, args.Length > 1 ? args[1] : null))
                {
                    Application.Run(form);
                    return form.ExitCode;
                }
            case "--uninstall":
                if (MessageBox.Show("卸载后这台电脑就不能再被远程协助了（要再用得重新安装、重新添加）。继续吗？", Title, MessageBoxButtons.OKCancel) != DialogResult.OK) return InstallerExit.Cancelled;
                try
                {
                    var result = Uninstall();
                    MessageBox.Show(result, Title);
                    return InstallerExit.Ok;
                }
                catch (Exception ex)
                {
                    AgentLog.Error("卸载出错", ex);
                    MessageBox.Show($"卸载没有完成：{ex.Message}", Title);
                    return InstallerExit.Failed;
                }
            case "--configure":
                using (var form = new ConfigureForm())
                {
                    Application.Run(form);
                    return form.ExitCode;
                }
            default:
                return InstallerExit.Usage;
        }
    }

    /// <summary>安装的全过程（在后台线程上跑），每一步 progress 一句。setup：配置串（null = 服务已经设置过的话不改）。</summary>
    private static async Task InstallAsync(FileStream source, string? setup, Action<string> progress, CancellationToken ct)
    {
        if (setup is not null && !AgentConfig.TryParseSetup(setup, out _, out _, out _))
            throw new InvalidOperationException("配置串或服务器地址不对，请从网页「添加电脑」里复制");

        var dir = ServicePaths.ProgramDir;
        var exe = ServicePaths.ProgramExe;
        var parent = Path.GetDirectoryName(dir)!;
        using var installLock = LockInstaller();
        var old = new InstalledService();
        var unsafeProgram = UnsafeProgramFolder(parent, dir);
        bool newParent = false, newProgramDir = false;
        try
        {
            if (unsafeProgram is not null)
            {
                // 老安装在特殊所有者策略下可能把程序目录留给了个人账户。核对手里的程序后停服，
                // 把整个不可信对象改名；不在里面写日志、暂存、备份或删除文件。
                source.Position = 0;
                VerifyVersion(source);
                old.Stop();
                var parked = SafeDirectory.Park(unsafeProgram, parent);
                progress($"旧程序目录的权限不安全，已移到 {parked}。");
            }
            newParent = EnsureProgramFolder(parent);
            newProgramDir = EnsureProgramFolder(dir);
            var log = Path.Combine(dir, "install.log");
            bool newLog = !File.Exists(log);
            InitLog(dir);
            try { await InstallLocked(); }
            catch
            {
                if (newLog && newProgramDir) TryCleanup(() => File.Delete(log));
                throw;
            }
        }
        finally
        {
            if (newProgramDir) TryCleanup(() => RemoveIfEmpty(dir));
            if (newParent) TryCleanup(() => RemoveIfEmpty(parent));
        }

        async Task InstallLocked()
        {
            using var apps = Registry.LocalMachine.OpenSubKey(UninstallKey);
            var previousApps = apps?.GetValueNames().ToDictionary(name => name,
                name => (Value: apps.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!, Kind: apps.GetValueKind(name)));
            var data = new InstallData();
            var staged = Path.Combine(dir, $"{Guid.NewGuid():N}.tmp");
            string? backup = null;
            bool installedExe = false, createdService = false, enabledService = false, wroteSas = false, wroteApps = false;
            bool swapping = false;
            int? currentSas = SasPolicy.Read();
            try
            {
                progress("核对安装程序……");
                using (var copy = SafeDirectory.CreateFile(staged, SafeDirectory.ProgramFileSecurity))
                {
                    source.Position = 0;
                    source.CopyTo(copy);
                }
                VerifyVersion(staged);
                data.Prepare();
                progress("停下服务，准备新的数据目录……");
                if (unsafeProgram is null) old.Stop();
                swapping = true;
                var carried = data.Swap(old.Image, InstalledService.Command, currentSas);
                if (File.Exists(exe))
                {
                    var candidate = $"{exe}.{Guid.NewGuid():N}.old";
                    File.Move(exe, candidate);
                    backup = candidate;
                }
                File.Move(staged, exe);
                installedExe = true;
                RemoveDownloadMark(exe);
                VerifyVersion(exe);
                if (SafeDirectory.ProgramDirectory(parent) != true || SafeDirectory.ProgramDirectory(dir) != true)
                    throw new IOException("Program Files 里的程序目录没有通过核对。");

                progress("打开远程 Ctrl+Alt+Del 的系统策略……");
                SasPolicy.Write(SasPolicy.Allowing(data.OriginalSas));
                wroteSas = true;
                progress("安装服务……");
                if (!old.Registered)
                {
                    ServiceControl.Create(Name, "PrivateChat 远程协助", InstalledService.Command, autoStart: true,
                        "家人远程协助这台电脑（PrivateChat）。锁屏、管理员确认（UAC）时也能远程。");
                    createdService = true;
                }
                enabledService = true;
                ServiceControl.Configure(Name, InstalledService.Command);
                ServiceControl.SetEnvironment(Name, new Dictionary<string, string> { ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = ServicePaths.RuntimeDir });
                ServiceControl.Start(Name);
                var wait = Stopwatch.StartNew();
                while (ServiceControl.ProcessId(Name) is null && wait.Elapsed < TimeSpan.FromSeconds(30))
                {
                    if (ServiceControl.State(Name) is null or ServiceControl.Stopped) throw new IOException("服务没有启动成功");
                    await Task.Delay(100, ct);
                }
                {
                    var peer = await AdminPipe.ConnectAsync(TimeSpan.FromSeconds(30), ct);
                    await using var channel = peer.Channel;
                    if (setup is null) await peer.CallAsync("status", [], TimeSpan.FromSeconds(10), ct);
                    else
                    {
                        progress("把配置串交给服务……");
                        await peer.CallAsync("setup", new JsonObject { ["text"] = setup }, TimeSpan.FromSeconds(10), ct);
                    }
                }
                progress("登记到「设置 → 应用」……");
                wroteApps = true;
                RegisterApp();
                try { Autostart.Enabled = false; } catch (Exception) { }
                progress("装好了。");
                if (!carried && (old.Registered || data.Aside is not null))
                    progress("旧设置的来源无法确认，请在网页上重新添加这台电脑。");
                if (backup is not null) TryCleanup(() => DeleteOrDefer(backup));
            }
            catch
            {
                bool quiet = !enabledService || TryCleanup(() => new InstalledService().Stop());
                if (quiet)
                {
                    if (createdService) TryCleanup(() => ServiceControl.Delete(Name));
                    if (wroteSas) TryCleanup(() => SasPolicy.Write(currentSas));
                    if (wroteApps || (enabledService && previousApps is not null)) TryCleanup(() =>
                    {
                        if (previousApps is null) Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
                        else
                        {
                            using var key = Registry.LocalMachine.CreateSubKey(UninstallKey);
                            foreach (var name in key.GetValueNames().Except(previousApps.Keys)) key.DeleteValue(name, false);
                            foreach (var (name, value) in previousApps) key.SetValue(name, value.Value, value.Kind);
                        }
                    });
                    if (createdService) ServiceDeviceMarker.Remove();
                    bool restored = !installedExe || TryCleanup(() =>
                    {
                        var removed = $"{exe}.{Guid.NewGuid():N}.old";
                        File.Move(exe, removed);
                        TryCleanup(() => DeleteOrDefer(removed));
                    });
                    if (backup is not null) restored = TryCleanup(() => File.Move(backup, exe));
                    if (!old.Registered) TryCleanup(() => data.Cleanup(removePublished: true));
                    else if (restored && data.CanStart) restored = TryCleanup(data.RestoreRecords);
                    // 绝不在名字被抢的目录上启动旧程序。换好新树后，旧版也能用里面重写的配置。
                    if (restored && unsafeProgram is null && (!swapping || data.CanStart))
                        TryCleanup(() => old.Resume(mayStart: data.CanStart, restoreConfiguration: enabledService));
                    else if (old.Disabled) progress("数据目录或旧程序还没准备好，服务已停用，请重新运行安装程序。");
                }
                throw;
            }
            finally
            {
                TryCleanup(() => DeleteOrDefer(staged));
                TryCleanup(() => data.Cleanup(removePublished: false));
            }
        }
        bool TryCleanup(Action action)
        {
            try { action(); return true; }
            catch (Exception ex)
            {
                AgentLog.Warn($"安装收尾没有完成：{ex.Message}");
                try { progress($"安装收尾没有完成：{ex.Message}"); }
                catch (InvalidOperationException) { }
                return false;
            }
        }
    }

    private static void VerifyVersion(string file)
    {
        using var stream = File.OpenRead(file);
        VerifyVersion(stream);
    }

    private static void VerifyVersion(Stream file)
    {
#if DEBUG
        if (SessionWorker.TestSeamsAllowed() && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_UNSIGNED_INSTALL") == "1") return;
#endif
        var signed = ReleaseSignature.Verify(file);
        if (signed.Version != AgentService.Version)
            throw new ReleaseSignatureException("安装文件的签名版本和正在运行的程序不同，请重新下载。");
    }

    private static EventWaitHandle LockInstaller()
    {
        // 只用内核对象的存在表示正在安装，不等待、不发信号。预先占名只会让操作停下来。
        var guard = new EventWaitHandle(false, EventResetMode.ManualReset, @"Global\PrivateChat.Agent.Installer", out var created);
        if (created) return guard;
        guard.Dispose();
        throw new IOException("另一个安装或卸载程序正在运行，请稍后再试。");
    }

    private static string? UnsafeProgramFolder(string parent, string dir) => SafeDirectory.ProgramDirectory(parent) switch
    {
        false => parent,
        true when SafeDirectory.ProgramDirectory(dir) == false => dir,
        _ => null,
    };

    private static bool EnsureProgramFolder(string path)
    {
        if (SafeDirectory.ProgramDirectory(path) == true) return false;
        SafeDirectory.Create(path, programFolder: true);
        if (SafeDirectory.ProgramDirectory(path) != true) throw new IOException("Program Files 里的程序目录权限不对。");
        return true;
    }

    private static void RemoveIfEmpty(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    private static void InitLog(string directory)
    {
        AgentLog.CloseFile();
        try
        {
            var path = Path.Combine(directory, "install.log");
            // 旧日志只改名，绝不以管理员身份往旧文件里追加。日志同样在创建时设好所有者和权限。
            if (File.Exists(path)) File.Move(path, path + ".old", overwrite: true);
            using (SafeDirectory.CreateFile(path, SafeDirectory.LogFileSecurity)) { }
            AgentLog.Init(directory, console: false, fileName: "install.log");
        }
        catch (Exception ex) { AgentLog.Warn($"安装日志没法写入：{ex.Message}"); }
    }

    private static void RegisterApp()
    {
        using (var key = Registry.LocalMachine.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", "PrivateChat 远程协助");
            key.SetValue("DisplayVersion", AgentService.Version);
            key.SetValue("Publisher", "PrivateChat");
            key.SetValue("DisplayIcon", ServicePaths.ProgramExe);
            key.SetValue("InstallLocation", ServicePaths.ProgramDir);
            key.SetValue("UninstallString", $"{SessionLauncher.Quote(ServicePaths.ProgramExe)} --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)(new FileInfo(ServicePaths.ProgramExe).Length / 1024), RegistryValueKind.DWord);
        }

    }

    /// <summary>
    /// 服务每次启动时调：「设置 → 应用」里显示的版本号和大小跟上现在的程序（自动升级换了版本后，不然一直是安装时的版本）。
    /// 放在新版本的服务里做，不放在换版本的进程（旧版本的代码）里：2026-11-26 虚拟机里放在后者时没改成，原因没查清。出错只记日志。
    /// </summary>
    public static void RecordVersion(string version, string exe)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(UninstallKey, writable: true);
            if (key is null || key.GetValue("DisplayVersion") as string == version) return;
            key.SetValue("DisplayVersion", version);
            key.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
            AgentLog.Info($"「设置 → 应用」里的版本号改成了 {version}");
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"「设置 → 应用」里的版本号没改成：{ex.Message}");
        }
    }

    private static string Uninstall()
    {
        var errors = new List<string>();
        var parent = Path.GetDirectoryName(ServicePaths.ProgramDir)!;
        bool leftovers = false;
        string? aside = null, programAside = null;
        using var installLock = LockInstaller();
        {
            var old = new InstalledService();
            var unsafeProgram = UnsafeProgramFolder(parent, ServicePaths.ProgramDir);
            if (unsafeProgram is null && Directory.Exists(ServicePaths.ProgramDir))
                InitLog(ServicePaths.ProgramDir);
            try
            {
                old.Stop();
                if (old.Registered) ServiceControl.Delete(Name);
            }
            catch
            {
                try { old.Resume(mayStart: false); }
                catch (Exception ex) { AgentLog.Warn($"恢复服务失败：{ex.Message}"); }
                throw;
            }
            try
            {
                aside = InstallData.Uninstall(string.Equals(old.Image, InstalledService.Command, StringComparison.OrdinalIgnoreCase), value =>
                {
                    try { SasPolicy.Write(value); }
                    catch (Exception ex) { errors.Add($"还原 Ctrl+Alt+Del 的系统策略失败：{ex.Message}"); }
                });
            }
            catch (Exception ex) { errors.Add($"整理旧目录失败：{ex.Message}"); }
            ServiceDeviceMarker.Remove();
            Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
            if (unsafeProgram is not null) programAside = SafeDirectory.Park(unsafeProgram, parent);
            else if (Directory.Exists(ServicePaths.ProgramDir))
            {
                foreach (var file in Directory.EnumerateFiles(ServicePaths.ProgramDir).Where(IsProgramFile))
                {
                    try { leftovers |= DeleteOrDefer(file); }
                    catch (Exception ex) { errors.Add($"删除程序文件失败：{ex.Message}"); }
                }
                try { RemoveIfEmpty(ServicePaths.ProgramDir); }
                catch (IOException ex) { errors.Add(ex.Message); }
                if (leftovers) Native.MoveFileExW(ServicePaths.ProgramDir, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT);
            }
        }
        RemoveIfEmpty(parent);
        if (leftovers) Native.MoveFileExW(parent, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT);
        if (errors.Count > 0) throw new IOException(string.Join("；", errors) + (aside is null ? "" : $"。旧目录保留在 {aside}"));
        return "已卸载。" + (aside is null ? "" : $"有些旧文件无法确认来源，已保留在 {aside}。")
            + (programAside is null ? "" : $"旧程序目录的权限不安全，已保留在 {programAside}。")
            + (leftovers ? "还有几个程序文件正被占用，重启后会自动删掉。" : "");
    }

    private static bool IsProgramFile(string path)
    {
        var name = Path.GetFileName(path);
        var exe = Path.GetFileName(ServicePaths.ProgramExe);
        if (name == exe || name == exe + ".old" || name == exe + ".bad" || name is "install.log" or "install.log.old") return true;
        if (name.EndsWith(".tmp", StringComparison.Ordinal)) return Guid.TryParseExact(name[..^4], "N", out _);
        if (!name.StartsWith(exe + ".", StringComparison.Ordinal) || !name.EndsWith(".old", StringComparison.Ordinal)) return false;
        var suffix = name[(exe.Length + 1)..^4];
        return long.TryParse(suffix, out _) || Guid.TryParseExact(suffix, "N", out _);
    }

    private static bool DeleteOrDefer(string path)
    {
        try { File.Delete(path); return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!Native.MoveFileExW(path, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT)) throw;
            return true;
        }
    }

    private static void RemoveDownloadMark(string path)
    {
        try
        {
            if (Native.DeleteFileW(path + ":Zone.Identifier")) AgentLog.Info("已去掉程序副本的下载标记");
            else
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 2) AgentLog.Info("程序副本没有下载标记");
                else AgentLog.Warn($"没能去掉程序副本的下载标记：{new Win32Exception(error).Message}");
            }
        }
        catch (Exception ex) { AgentLog.Warn($"没能去掉程序副本的下载标记：{ex.Message}"); }
    }

    private sealed class InstallForm : Form
    {
        private readonly TextBox _setup = new() { Width = 520 };
        private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, Height = 150, Width = 520, ScrollBars = ScrollBars.Vertical };
        private readonly Button _install = new() { Text = "安装", AutoSize = true };
        private bool _installing;
        public int ExitCode { get; private set; } = InstallerExit.Cancelled;

        public InstallForm(FileStream source, string? setup)
        {
            Text = $"{Title} · 安装";
            Font = new Font("Microsoft YaHei UI", 10.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(20);
            var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            column.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(520, 0),
                Text = "把远程协助装成系统服务：以后锁屏、弹出管理员确认（UAC）时家人也能远程帮忙，开机还没登录也在线。\r\n\r\n" +
                       "在 PrivateChat 网页上打开「设备」→「添加电脑」，复制配置串粘贴到下面（升级已经配对的系统服务时可以留空）：",
            });
            _setup.Text = setup ?? "";
            column.Controls.Add(_setup);
            column.Controls.Add(_install);
            column.Controls.Add(_log);
            Controls.Add(column);
            AcceptButton = _install;
            FormClosing += (_, e) => { if (_installing) e.Cancel = true; };
            _install.Click += async (_, _) =>
            {
                _install.Enabled = false;
                _installing = true;
                _setup.Enabled = false;
                var text = _setup.Text.Trim();
                try
                {
                    await Task.Run(() => InstallAsync(source, text.Length == 0 ? null : text, line => BeginInvoke(() => _log.AppendText(line + "\r\n")), CancellationToken.None));
                    ExitCode = InstallerExit.Ok;
                    _log.AppendText("\r\n如果托盘显示设备码，请到网页上输入。这个窗口可以关了。\r\n");
                }
                catch (Exception ex)
                {
                    AgentLog.Error("安装出错", ex);
                    ExitCode = ex switch
                    {
                        ReleaseSignatureException => InstallerExit.Signature,
                        DirectoryUntrustedException => InstallerExit.DirectoryUntrusted,
                        _ => InstallerExit.Failed,
                    };
                    _log.AppendText($"\r\n安装没有完成：{ex.Message}\r\n");
                    _install.Enabled = _setup.Enabled = true;
                }
                finally { _installing = false; }
            };
        }
    }

    private sealed class ConfigureForm : Form
    {
        public int ExitCode { get; private set; } = InstallerExit.Cancelled;

        public ConfigureForm()
        {
            Text = $"{Title} · 重新设置";
            Font = new Font("Microsoft YaHei UI", 10.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(20);
            var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            var input = new TextBox { Width = 520 };
            var status = new Label { AutoSize = true, MaximumSize = new Size(520, 0) };
            var ok = new Button { Text = "确定", AutoSize = true };
            column.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(520, 0), Text = "在 PrivateChat 网页上打开「设备」→「添加电脑」，复制配置串粘贴到下面。之后托盘会弹出设备码。" });
            column.Controls.Add(input);
            column.Controls.Add(ok);
            column.Controls.Add(status);
            Controls.Add(column);
            AcceptButton = ok;
            var saving = false;
            FormClosing += (_, e) => { if (saving) e.Cancel = true; };
            ok.Click += async (_, _) =>
            {
                ok.Enabled = false;
                saving = true;
                try
                {
                    var text = input.Text.Trim();
                    if (!AgentConfig.TryParseSetup(text, out _, out _, out _)) throw new InvalidOperationException("配置串或服务器地址不对，请从网页「添加电脑」里复制");
                    var peer = await AdminPipe.ConnectAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    await peer.CallAsync("setup", new JsonObject { ["text"] = text }, TimeSpan.FromSeconds(10), CancellationToken.None);
                    await peer.Channel.DisposeAsync();
                    ExitCode = InstallerExit.Ok;
                    status.Text = "好了，托盘里会弹出设备码。这个窗口可以关了。";
                }
                catch (Exception ex)
                {
                    status.Text = $"没设置成：{ex.Message}";
                    ExitCode = ex is ReleaseSignatureException ? InstallerExit.Signature : InstallerExit.Failed;
                    ok.Enabled = true;
                }
                finally { saving = false; }
            };
        }
    }

    private static class Native
    {
        public const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)] public static extern bool DeleteFileW(string path);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern bool MoveFileExW(string existing, string? newName, int flags);
    }
}
