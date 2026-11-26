using Microsoft.Win32;
using PrivateChat.Agent.Service;

namespace PrivateChat.Agent.Platform;

internal static class ServiceDeviceMarker
{
    private const string Parent = @"SOFTWARE\PrivateChat";
    private const string Key = Parent + @"\Agent";
    internal static Action<Guid?>? Publisher(bool developmentService)
    {
        if (!developmentService) return Publish;
#if DEBUG
        if (SessionWorker.TestSeamsAllowed() && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SERVICE_STATE") is { Length: > 0 } dir)
            return id => PublishTestFile(Path.Combine(dir, "device-id"), id);
#endif
        return null;
    }

    public static Guid? Read()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(Key);
            return Guid.TryParse(key?.GetValue("DeviceId") as string, out var value) ? value : null;
        }
        catch (Exception) { return null; }
    }

#if DEBUG
    private static void PublishTestFile(string file, Guid? id)
    {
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

    private static void Publish(Guid? id)
    {
        if (id is null)
        {
            using var existing = Registry.LocalMachine.OpenSubKey(Key, writable: true);
            existing?.DeleteValue("DeviceId", throwOnMissingValue: false);
            return;
        }
        using var key = Registry.LocalMachine.CreateSubKey(Key);
        key.SetValue("DeviceId", id.Value.ToString("D"), RegistryValueKind.String);
    }

    public static void Remove()
    {
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(Key, throwOnMissingSubKey: false);
            using var parent = Registry.LocalMachine.OpenSubKey(Parent);
            if (parent is { SubKeyCount: 0, ValueCount: 0 })
                Registry.LocalMachine.DeleteSubKey(Parent, throwOnMissingSubKey: false);
        }
        catch (Exception ex) { AgentLog.Warn($"没能清除服务的设备编号：{ex.Message}"); }
    }
}
