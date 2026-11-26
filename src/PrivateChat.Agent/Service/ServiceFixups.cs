using System.Text.Json.Nodes;
using Microsoft.Win32;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

internal static class ServiceFixups
{
    private const string EventKey = @"SYSTEM\CurrentControlSet\Services\EventLog\Application\PrivateChatAgent";

    public static void AtStartup()
    {
        try { Apply(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            AgentLog.Error("启动时未能完成远程上限和事件日志的设置", ex);
        }
    }

    public static void Apply()
    {
        using var source = Registry.LocalMachine.CreateSubKey(EventKey);
        const string dll = @"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\EventLogMessages.dll";
        if (File.Exists(Environment.ExpandEnvironmentVariables(dll)))
            source.SetValue("EventMessageFile", dll, RegistryValueKind.ExpandString);
        else source.DeleteValue("EventMessageFile", false);
        source.SetValue("TypesSupported", 7, RegistryValueKind.DWord);

        var path = Path.Combine(ServicePaths.DataDir, "install.json");
        var info = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new InvalidDataException("安装记录为空") : new JsonObject();
        var recorded = info.ContainsKey("secureDesktopDefault");
        if (recorded) return;
        using var key = Registry.LocalMachine.CreateSubKey(SecureDesktopSettings.Key);
        if (SecureDesktopRules.NeedsInstallDefault(recorded, key.GetValueNames().Contains(SecureDesktopSettings.Value, StringComparer.OrdinalIgnoreCase)))
            key.SetValue(SecureDesktopSettings.Value, (int)SecureDesktopSettings.Default, RegistryValueKind.DWord);
        info["secureDesktopDefault"] = (int)SecureDesktopSettings.Default;
        info["version"] = AgentService.Version;
        File.WriteAllText(path + ".tmp", info.ToJsonString());
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public static void Remove()
    {
        Registry.LocalMachine.DeleteSubKeyTree(EventKey, false);
        using var key = Registry.LocalMachine.OpenSubKey(SecureDesktopSettings.Key, writable: true);
        key?.DeleteValue(SecureDesktopSettings.Value, false);
    }
}
