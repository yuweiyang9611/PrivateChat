using System.Security.AccessControl;
using System.Text.Json;
using Microsoft.Win32;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

// 私有记录保留核对过的旧数据。普通用户只读另一项里的事务号和结果，用于决定是否退出托盘。
internal sealed class InstallTransaction
{
    private const string Private = @"SOFTWARE\PrivateChat\InstallRecovery";
    private const string Public = @"SOFTWARE\PrivateChat\InstallState";
    private const string Access = "O:BAG:BAD:P(A;CI;KA;;;SY)(A;CI;KA;;;BA)";
    public Guid Id { get; init; }
    public required InstalledService Service { get; init; }
    public InstallData.Saved? Previous { get; set; }
    public int? Sas { get; init; }
    public Dictionary<string, SavedValue>? Apps { get; init; }
    public Guid? Marker { get; init; }
    public string? Owner { get; init; }
    public bool Handover { get; init; }
    public bool Uninstall { get; init; }
    public bool Deleting { get; set; }
    public bool StopAttempted { get; set; }
    public bool MachineSettings { get; set; }
    public bool ChangingService { get; set; }
    public bool ChangingImage { get; set; }
    public bool ReadyToResume { get; set; }
    public bool UnsafeImageRestored { get; set; }
    public bool UnsafeImageSaved { get; set; }
    public SavedValue? RawSas { get; init; }
    public InstallRecord? Installation { get; init; }
    public bool HadExe { get; init; }
    public bool HadParent { get; init; }
    public bool HadDirectory { get; init; }
    public string? UnsafeProgram { get; init; }
    public string? OriginalIdentity { get; set; }
    public string? StageIdentity { get; set; }
    public required string PlannedAside { get; init; }
    public bool Parked { get; set; }
    public string? Aside { get; set; }
    public string? RecoveryIdentity { get; set; }
    public required string Stage { get; init; }
    public required string RecoveryStage { get; init; }
    public required string Backup { get; init; }
    public required string RemovedImage { get; init; }
    public required string UnsafeBackup { get; init; }
    internal string Copy => Path.Combine(ServicePaths.ProgramDir, $"{Id:N}.tmp");
    public string ProgramAside => $"{Path.GetDirectoryName(ServicePaths.ProgramDir)}.{Id:N}.untrusted";

    internal sealed record SavedValue(RegistryValueKind Kind, JsonElement Value)
    {
        internal static SavedValue? Read(RegistryKey? key, string name)
        {
            var value = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return value is null ? null : new(key!.GetValueKind(name), JsonSerializer.SerializeToElement(value));
        }

        internal object Decode() => Kind switch
        {
            RegistryValueKind.MultiString => Value.Deserialize<string[]>()!,
            RegistryValueKind.Binary or RegistryValueKind.None => Value.GetBytesFromBase64(),
            RegistryValueKind.DWord => Value.GetInt32(),
            RegistryValueKind.QWord => Value.GetInt64(),
            RegistryValueKind.String or RegistryValueKind.ExpandString => Value.GetString()!,
            _ => throw new InvalidDataException("应用登记里有不能还原的值"),
        };
    }

    internal sealed record Permit(Guid Transaction, HandoverEndpoint Endpoint, long InstallerCreated, bool Replace);

    private static RegistryKey OpenWritable(string path, bool readable)
    {
        var security = new RegistrySecurity();
        security.SetSecurityDescriptorSddlForm(Access + (readable ? "(A;CI;KR;;;BU)" : ""));
        return Registry.LocalMachine.CreateSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree, security);
    }

    internal void Save() => Set(Private, "Recovery", JsonSerializer.Serialize(this));
    internal static InstallTransaction? Read()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Private);
        return key?.GetValue("Recovery") is string json
            ? JsonSerializer.Deserialize<InstallTransaction>(json) ?? throw new InvalidDataException("恢复记录读不出来") : null;
    }

    internal void Begin()
    {
        Save();
        Set(Public, "Current", Id.ToString("N"));
    }

    internal static Guid? Current()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Public);
        return key?.GetValue("Current") is string id ? Guid.ParseExact(id, "N") : null;
    }

    internal static int? Outcome(Guid id)
    {
        using var key = Registry.LocalMachine.OpenSubKey(Public);
        return key?.GetValue(id.ToString("N")) as int?;
    }

    internal static void Finish(Guid id, int code) => Set(Public, id.ToString("N"), code);
    internal static void Clear() { Set(Private, "Permit", null); Set(Private, "Recovery", null); }
    internal static void Claim(Guid id)
    {
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        Set(Public, id.ToString("N") + ".process", $"{process.Id}/{process.StartTime.ToFileTimeUtc()}");
    }

    internal static bool Importing(Guid id)
    {
        using var key = Registry.LocalMachine.OpenSubKey(Public);
        if (key?.GetValue(id.ToString("N") + ".process") is not string claim) return false;
        var parts = claim.Split('/');
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(int.Parse(parts[0]));
            return process.StartTime.ToFileTimeUtc() == long.Parse(parts[1]) && !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return ServiceControl.ProcessId(ServicePaths.ServiceName) == int.Parse(parts[0]); }
    }

    internal static void Grant(Permit permit) => Set(Private, "Permit", JsonSerializer.Serialize(permit));

    internal static Permit Consume(Guid id, HandoverEndpoint endpoint) => Locked(id, () =>
    {
        using var key = Registry.LocalMachine.OpenSubKey(Private, writable: true);
        if (key?.GetValue("Permit") is not string json || JsonSerializer.Deserialize<Permit>(json) is not { } permit
            || !RecoveryRules.Permit(id, Current(), permit.Transaction, endpoint.Name, permit.Endpoint.Name, endpoint.Pid, permit.Endpoint.Pid, Outcome(id)))
            throw new HandoverException();
        key.DeleteValue("Permit");
        key.Flush();
        return permit;
    });

    internal static string? ReadOwner()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Private);
        return key?.GetValue("OwnerSid") as string;
    }

    internal static void WriteOwner(string? sid) => Set(Private, "OwnerSid", sid);

    private static void Set(string path, string name, object? value)
    {
        using var key = OpenWritable(path, path == Public);
        if (value is null) key.DeleteValue(name, false);
        else key.SetValue(name, value);
        key.Flush();
    }

    // 只在同步写入配置、提交结果或撤回许可时持有。进程退出后内核释放锁，下一次恢复可以继续。
    internal static T Locked<T>(Guid id, Func<T> action)
    {
        using var handle = SafeDirectory.TransactionLock(id);
        return action();
    }
}
