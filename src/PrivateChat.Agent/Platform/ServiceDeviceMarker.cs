using Microsoft.Win32;
using PrivateChat.Agent.Service;

namespace PrivateChat.Agent.Platform;

internal static class ServiceDeviceMarker
{
    private const string Parent = @"SOFTWARE\PrivateChat";
    private const string Key = Installer.UninstallKey;
    internal static Action<Guid?>? Publisher(bool developmentService)
    {
        if (!developmentService) return Publish;
#if DEBUG
        if (TestDirectory is { } dir)
            return id => PublishTestFile(Path.Combine(dir, "device-id"), id);
#endif
        return null;
    }

    internal static Guid? ReadChecked()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Key);
        return key?.GetValue("DeviceId") is { } value ? Guid.Parse((string)value) : null;
    }

    public static Guid? Read(string? developmentDirectory = null)
    {
        try
        {
#if DEBUG
            if (developmentDirectory is { } dir && SessionWorker.TestSeamsAllowed())
                return Guid.TryParse(File.ReadAllText(Path.Combine(dir, "device-id")), out var testId) ? testId : null;
#endif
            return ReadChecked();
        }
        catch (Exception) { return null; }
    }

#if DEBUG
    internal static string? TestDirectory => SessionWorker.TestSeamsAllowed()
        && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SERVICE_STATE") is { Length: > 0 } dir ? dir : null;

    private static void PublishTestFile(string file, Guid? id)
    {
        if (!SessionWorker.TestSeamsAllowed()) return;
        if (id is null)
        {
            if (Directory.Exists(Path.GetDirectoryName(file))) File.Delete(file);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file + ".tmp", id.Value.ToString("D"));
        File.Move(file + ".tmp", file, overwrite: true);
    }
#endif

    internal static void Publish(Guid? id)
    {
        if (id is null)
        {
            using var existing = Registry.LocalMachine.OpenSubKey(Key, writable: true);
            existing?.DeleteValue("DeviceId", throwOnMissingValue: false);
            existing?.Flush();
            return;
        }
        using var key = Registry.LocalMachine.OpenSubKey(Key, writable: true) ?? throw new IOException("找不到系统服务的应用登记。");
        key.SetValue("DeviceId", id.Value.ToString("D"), RegistryValueKind.String);
        key.Flush();
    }

    internal static void ClearRegistration()
    {
        Publish(null);
        Registry.LocalMachine.DeleteSubKeyTree(Parent + @"\Agent", throwOnMissingSubKey: false);
        using var parent = Registry.LocalMachine.OpenSubKey(Parent);
        if (parent is { SubKeyCount: 0, ValueCount: 0 })
            Registry.LocalMachine.DeleteSubKey(Parent, throwOnMissingSubKey: false);
    }
}
