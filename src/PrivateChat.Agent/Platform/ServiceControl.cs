using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32;

namespace PrivateChat.Agent.Platform;

/// <summary>装 / 起 / 停 / 删 Windows 服务（OpenSCManager、CreateService……）。除了查状态都要管理员权限（提权后的进程）。</summary>
internal static class ServiceControl
{
    public const int Stopped = 1;
    public const int Running = 4;

    /// <summary>装一个以 LocalSystem 跑的服务。commandLine：带引号的完整路径和参数（路径里有空格不加引号会被劫持）。</summary>
    public static void Create(string name, string displayName, string commandLine, bool autoStart, string? description = null)
    {
        using var manager = OpenManager(Native.SC_MANAGER_CREATE_SERVICE);
        var service = Native.CreateServiceW(manager.Handle, name, displayName, Native.SERVICE_ALL_ACCESS, Native.SERVICE_WIN32_OWN_PROCESS,
            autoStart ? Native.SERVICE_AUTO_START : Native.SERVICE_DEMAND_START, Native.SERVICE_ERROR_NORMAL, commandLine, null, IntPtr.Zero, null, null, null);
        if (service == IntPtr.Zero) throw Failed($"CreateService({name})");
        try
        {
            if (description is not null)
            {
                var info = new Native.SERVICE_DESCRIPTIONW { lpDescription = description };
                Native.ChangeServiceConfig2W(service, Native.SERVICE_CONFIG_DESCRIPTION, ref info);
            }
        }
        finally
        {
            Native.CloseServiceHandle(service);
        }
    }

    /// <summary>服务进程的额外环境变量（服务注册表项下的 Environment，REG_MULTI_SZ），下次启动生效。</summary>
    public static void SetEnvironment(string name, IReadOnlyDictionary<string, string> variables)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}", writable: true)
            ?? throw new InvalidOperationException($"服务 {name} 的注册表项不存在");
        key.SetValue("Environment", Service.RecoveryRules.Environment(key.GetValue("Environment") as string[], variables), RegistryValueKind.MultiString);
        key.Flush();
    }

    public static bool Exists(string name) => State(name) is not null;

    // 只有 SCM 明确说没有服务时才能恢复按用户运行；查不到状态时留待重试。
    internal static bool Registered(string name)
    {
        try { using var service = OpenService(name, Native.SERVICE_QUERY_STATUS); return true; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1060) { return false; }
    }

    internal static bool MarkedForDeletion(string name)
    {
        try { _ = Registered(name); return false; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Native.ERROR_SERVICE_MARKED_FOR_DELETE) { return true; }
    }

    internal static void SetStartType(string name, uint startType, string? image = null)
    {
        using var service = OpenService(name, Native.SERVICE_ALL_ACCESS);
        if (!Native.ChangeServiceConfigW(service.Handle, Native.SERVICE_NO_CHANGE, startType, Native.SERVICE_NO_CHANGE,
                image, null, IntPtr.Zero, null, null, null, null)) throw Failed($"ChangeServiceConfig({name})");
    }

    /// <summary>服务现在的状态（1 停止、2 正在启动、3 正在停止、4 运行中……）；没有这个服务时 null。普通用户也能查。</summary>
    public static int? State(string name)
    {
        using var manager = OpenManager(Native.SC_MANAGER_CONNECT);
        var service = Native.OpenServiceW(manager.Handle, name, Native.SERVICE_QUERY_STATUS);
        if (service == IntPtr.Zero)
        {
            var error = Failed($"OpenService({name})");
            if (error.NativeErrorCode == 1060) return null;
            throw error;
        }
        try
        {
            return Native.QueryServiceStatus(service, out var status) ? status.dwCurrentState : throw Failed($"QueryServiceStatus({name})");
        }
        finally
        {
            Native.CloseServiceHandle(service);
        }
    }

    /// <summary>
    /// 改成开机自动启动、换成这个命令行；崩了（或者非正常退出）5 秒、30 秒、2 分钟后自动重启，一天没再出事就从头计。
    /// </summary>
    public static void Configure(string name, string commandLine, Recovery recovery)
    {
        using var service = OpenService(name, Native.SERVICE_ALL_ACCESS);
        if (!Native.ChangeServiceConfigW(service.Handle, Native.SERVICE_NO_CHANGE, Native.SERVICE_AUTO_START, Native.SERVICE_NO_CHANGE, commandLine,
                null, IntPtr.Zero, null, null, null, null))
            throw Failed($"ChangeServiceConfig({name})");
        WriteRecovery(name, recovery);
    }

    internal static readonly Recovery DefaultRecovery = new(86400, null, null, [1, 5000, 1, 30000, 1, 120000], true);

    internal sealed record Recovery(int Reset, string? Message, string? Command, int[] Actions, bool OnError);

    internal static Recovery ReadRecovery(string name)
    {
        using var service = OpenService(name, 1); // SERVICE_QUERY_CONFIG
        var buffer = Query(Native.SERVICE_CONFIG_FAILURE_ACTIONS);
        try
        {
            var info = Marshal.PtrToStructure<Native.SERVICE_FAILURE_ACTIONSW>(buffer);
            var actions = new int[checked(info.cActions * 2)];
            if (actions.Length > 0) Marshal.Copy(info.lpsaActions, actions, 0, actions.Length);
            var flag = Query(Native.SERVICE_CONFIG_FAILURE_ACTIONS_FLAG);
            try { return new(info.dwResetPeriod, info.lpRebootMsg, info.lpCommand, actions, Marshal.ReadInt32(flag) != 0); }
            finally { Marshal.FreeHGlobal(flag); }
        }
        finally { Marshal.FreeHGlobal(buffer); }

        IntPtr Query(int level)
        {
            Native.QueryServiceConfig2W(service.Handle, level, 0, 0, out var size);
            if (size <= 0) throw Failed("查询服务恢复设置");
            var memory = Marshal.AllocHGlobal(size);
            if (Native.QueryServiceConfig2W(service.Handle, level, memory, size, out _)) return memory;
            var error = Failed("查询服务恢复设置");
            Marshal.FreeHGlobal(memory);
            throw error;
        }
    }

    internal static void WriteRecovery(string name, Recovery value)
    {
        using var service = OpenService(name, Native.SERVICE_ALL_ACCESS);
        // 空数组也要传非空指针，SCM 才会移除现有的恢复动作。
        var actions = Marshal.AllocHGlobal(Math.Max(1, checked(value.Actions.Length * 4)));
        try
        {
            Marshal.Copy(value.Actions, 0, actions, value.Actions.Length);
            var info = new Native.SERVICE_FAILURE_ACTIONSW { dwResetPeriod = value.Reset, lpRebootMsg = value.Message ?? "",
                lpCommand = value.Command ?? "", cActions = value.Actions.Length / 2, lpsaActions = actions };
            if (!Native.ChangeServiceConfig2W(service.Handle, Native.SERVICE_CONFIG_FAILURE_ACTIONS, ref info)) throw Failed("设置服务恢复动作");
            var flag = new Native.SERVICE_FAILURE_ACTIONS_FLAG { fFailureActionsOnNonCrashFailures = value.OnError ? 1 : 0 };
            if (!Native.ChangeServiceConfig2W(service.Handle, Native.SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, ref flag)) throw Failed("设置服务恢复方式");
        }
        finally { Marshal.FreeHGlobal(actions); }
    }

    // 新装和覆盖安装使用同一份服务权限。交互用户只能查询和读取，不能启动或改服务。
    internal static void Secure(string name)
    {
        const string acl = "O:BAD:(A;;0x201fd;;;SY)(A;;0xf01ff;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)";
        var descriptor = new System.Security.AccessControl.RawSecurityDescriptor(acl);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        SetAccess(name, bytes);
    }

    internal static byte[] ReadAccess(string name)
    {
        using var service = OpenService(name, 0x20000); // READ_CONTROL
        return ReadAccess(service.Handle);
    }

    private static byte[] ReadAccess(nint handle)
    {
        Native.QueryServiceObjectSecurity(handle, 5, null, 0, out var size);
        if (size <= 0) throw Failed("查询服务权限");
        var actual = new byte[size];
        if (!Native.QueryServiceObjectSecurity(handle, 5, actual, actual.Length, out _)) throw Failed("核对服务权限");
        return actual;
    }

    internal static void SetAccess(string name, byte[] bytes)
    {
        using var service = OpenService(name, Native.SERVICE_ALL_ACCESS);
        var expected = new System.Security.AccessControl.RawSecurityDescriptor(bytes, 0);
        var changes = Differences();
        if (changes == 0) return;
        if (!Native.SetServiceObjectSecurity(service.Handle, changes, bytes)) throw Failed("设置服务权限");
        if (Differences() != 0) throw new IOException("服务权限没有恢复");

        uint Differences()
        {
            var actual = new System.Security.AccessControl.RawSecurityDescriptor(ReadAccess(service.Handle), 0);
            uint owner = actual.Owner == expected.Owner ? 0u : 1u;
            var current = actual.DiscretionaryAcl;
            var wanted = expected.DiscretionaryAcl;
            bool same = current is null ? wanted is null : wanted is not null && current.Cast<System.Security.AccessControl.GenericAce>()
                .SequenceEqual(wanted.Cast<System.Security.AccessControl.GenericAce>());
            return owner | (same ? 0u : 4u);
        }
    }

    /// <summary>服务进程的进程号；没在跑（或者没有这个服务）时 null。</summary>
    public static int? ProcessId(string name)
    {
        using var manager = OpenManager(Native.SC_MANAGER_CONNECT);
        var service = Native.OpenServiceW(manager.Handle, name, Native.SERVICE_QUERY_STATUS);
        if (service == IntPtr.Zero)
        {
            var error = Failed($"OpenService({name})");
            if (error.NativeErrorCode == 1060) return null;
            throw error;
        }
        try
        {
            var buffer = new byte[36];
            if (!Native.QueryServiceStatusEx(service, Native.SC_STATUS_PROCESS_INFO, buffer, buffer.Length, out _)) throw Failed($"QueryServiceStatusEx({name})");
            // SERVICE_STATUS_PROCESS：7 个 DWORD 的 SERVICE_STATUS，第 8 个是 dwProcessId
            var pid = BitConverter.ToInt32(buffer, 28);
            return pid > 0 ? pid : null;
        }
        finally
        {
            Native.CloseServiceHandle(service);
        }
    }

    public static void Start(string name, IReadOnlyList<string>? args = null)
    {
        using var service = OpenService(name, Native.SERVICE_START);
        if (!Native.StartServiceW(service.Handle, args?.Count ?? 0, args?.ToArray())) throw Failed($"StartService({name})");
    }

    /// <summary>叫它停、最多等 wait；停了（或者本来就没在跑）返回 true。</summary>
    public static bool Stop(string name, TimeSpan wait)
    {
        using var service = OpenService(name, Native.SERVICE_STOP | Native.SERVICE_QUERY_STATUS);
        if (!Native.QueryServiceStatus(service.Handle, out var status)) throw Failed($"QueryServiceStatus({name})");
        if (status.dwCurrentState == Stopped) return true;
        Native.ControlService(service.Handle, Native.SERVICE_CONTROL_STOP, out _);
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < wait)
        {
            if (Native.QueryServiceStatus(service.Handle, out status) && status.dwCurrentState == Stopped) return true;
            Thread.Sleep(200);
        }
        return false;
    }

    /// <summary>删掉（还在跑的话要等它停了才真的没了）。</summary>
    public static void Delete(string name, Action? accepted = null, bool wait = true)
    {
        try
        {
            using var service = OpenService(name, Native.DELETE);
            if (!Native.DeleteService(service.Handle) && Marshal.GetLastWin32Error() != Native.ERROR_SERVICE_MARKED_FOR_DELETE) throw Failed($"DeleteService({name})");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1060) { accepted?.Invoke(); return; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Native.ERROR_SERVICE_MARKED_FOR_DELETE) { }
        accepted?.Invoke();
        if (!wait) return;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            try { if (!Registered(name)) return; }
            catch (Win32Exception ex) when (ex.NativeErrorCode == Native.ERROR_SERVICE_MARKED_FOR_DELETE) { }
            Thread.Sleep(200);
        }
        throw new IOException("系统还没有删掉服务，程序文件仍保留，请稍后再试。");
    }

    /// <summary>这个进程是提权后的管理员（UAC 下没提权的管理员算 false）。</summary>
    public static bool IsElevatedAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static ScHandle OpenManager(uint access)
    {
        var manager = Native.OpenSCManagerW(null, null, access);
        return manager == IntPtr.Zero ? throw Failed("OpenSCManager") : new ScHandle(manager);
    }

    private static ScHandle OpenService(string name, uint access)
    {
        using var manager = OpenManager(Native.SC_MANAGER_CONNECT);
        var service = Native.OpenServiceW(manager.Handle, name, access);
        return service == IntPtr.Zero ? throw Failed($"OpenService({name})") : new ScHandle(service);
    }

    private static Win32Exception Failed(string what)
    {
        var error = Marshal.GetLastWin32Error();
        return new Win32Exception(error, $"{what} 失败：{new Win32Exception(error).Message}（{error}）");
    }

    private sealed class ScHandle(IntPtr handle) : IDisposable
    {
        public IntPtr Handle { get; } = handle;

        public void Dispose() => Native.CloseServiceHandle(Handle);
    }

    private static class Native
    {
        [DllImport("advapi32.dll", SetLastError = true)] internal static extern bool QueryServiceConfig2W(IntPtr service, int level, IntPtr buffer, int size, out int needed);
        [DllImport("advapi32.dll", SetLastError = true)] internal static extern bool SetServiceObjectSecurity(IntPtr service, uint info, byte[] descriptor);
        [DllImport("advapi32.dll", SetLastError = true)] internal static extern bool QueryServiceObjectSecurity(IntPtr service, uint info, byte[]? descriptor, int size, out int needed);
        public const uint SC_MANAGER_CONNECT = 0x0001;
        public const uint SC_MANAGER_CREATE_SERVICE = 0x0002;
        public const uint SERVICE_QUERY_STATUS = 0x0004;
        public const uint SERVICE_START = 0x0010;
        public const uint SERVICE_STOP = 0x0020;
        public const uint DELETE = 0x00010000;
        public const uint SERVICE_ALL_ACCESS = 0x000F01FF;
        public const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
        public const uint SERVICE_AUTO_START = 2;
        public const uint SERVICE_DEMAND_START = 3;
        public const uint SERVICE_ERROR_NORMAL = 1;
        public const int SERVICE_CONTROL_STOP = 1;
        public const int SERVICE_CONFIG_DESCRIPTION = 1;
        public const int ERROR_SERVICE_MARKED_FOR_DELETE = 1072;

        [StructLayout(LayoutKind.Sequential)]
        public struct SERVICE_STATUS
        {
            public int dwServiceType, dwCurrentState, dwControlsAccepted, dwWin32ExitCode, dwServiceSpecificExitCode, dwCheckPoint, dwWaitHint;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SERVICE_DESCRIPTIONW { public string? lpDescription; }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateServiceW(IntPtr manager, string name, string displayName, uint access, uint serviceType, uint startType, uint errorControl,
            string binaryPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern bool ChangeServiceConfig2W(IntPtr service, int infoLevel, ref SERVICE_DESCRIPTIONW info);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        public static extern bool StartServiceW(IntPtr service, int argc, [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[]? argv);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool ControlService(IntPtr service, int control, out SERVICE_STATUS status);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool DeleteService(IntPtr service);
        public const int SC_STATUS_PROCESS_INFO = 0;
        public const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
        public const int SERVICE_CONFIG_FAILURE_ACTIONS = 2;
        public const int SERVICE_CONFIG_FAILURE_ACTIONS_FLAG = 4;
        public const int SC_ACTION_RESTART = 1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SERVICE_FAILURE_ACTIONSW
        {
            public int dwResetPeriod;
            public string? lpRebootMsg;
            public string? lpCommand;
            public int cActions;
            public IntPtr lpsaActions;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SERVICE_FAILURE_ACTIONS_FLAG { public int fFailureActionsOnNonCrashFailures; }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType, uint errorControl, string? binaryPath, string? loadOrderGroup,
            IntPtr tagId, string? dependencies, string? account, string? password, string? displayName);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern bool ChangeServiceConfig2W(IntPtr service, int infoLevel, ref SERVICE_FAILURE_ACTIONSW info);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool ChangeServiceConfig2W(IntPtr service, int infoLevel, ref SERVICE_FAILURE_ACTIONS_FLAG info);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, byte[] buffer, int size, out int needed);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool CloseServiceHandle(IntPtr handle);
    }
}

/// <summary>
/// 远程发 Ctrl+Alt+Del：SendSAS（sas.dll）。要本机策略允许软件产生 SAS（SoftwareSASGeneration，HKLM 策略）：
/// 0 谁都不行、1 服务、2 轻松使用（屏幕键盘之类）、3 服务和轻松使用；没设时 Windows 按"只有轻松使用"处理。
/// 我们要打开时：没设就写 3（不丢掉轻松使用的默认），设了就把"服务"那一位或上去；原来的值记下来，卸载时还原。
/// </summary>
internal static class SasPolicy
{
    internal const string KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    internal const string ValueName = "SoftwareSASGeneration";

    /// <summary>现在的值；没设时 null。</summary>
    public static int? Read()
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
        return Service.InstallRecord.SasOriginal(key?.GetValue(ValueName) as int?);
    }

    /// <summary>写回某个值；null = 删掉（回到没设）。要管理员 / SYSTEM。</summary>
    public static void Write(int? value)
    {
        using var key = Registry.LocalMachine.CreateSubKey(KeyPath, writable: true);
        if (value is { } v) key.SetValue(ValueName, v, RegistryValueKind.DWord);
        else key.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>要让服务能发 SAS，这个值该是多少（见类说明）。</summary>
    public static int Allowing(int? current) => current is { } v ? v | 1 : 3;

    public static bool AllowsServices(int? current) => current is { } v && (v & 1) != 0;

    /// <summary>asUser：调用方是不是以当前用户的身份跑（服务里是 false）。没有返回值：成没成要看输入桌面有没有换成 Winlogon。</summary>
    [DllImport("sas.dll")] public static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);
}
