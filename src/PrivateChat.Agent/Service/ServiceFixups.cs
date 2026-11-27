using System.Text.Json.Nodes;
using Microsoft.Win32;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务每次启动时补上的两样（安装程序不写，由新装、升级后第一次启动的服务写）：事件日志的来源、本机上限（没有这个值、也没记过就写成默认，只写一次）。
/// 安装事务动手之前记下这两样原来的样子（<see cref="InstallTransaction"/> 的 RawCeiling、HadEventSource），
/// 退回时照原样放回：全新安装退回不留下，升级退回不动管理员设过的上限。卸载时只删本机上限（<see cref="Remove"/>）：
/// 事件日志来源留着（几个值，指向系统自带的 .NET EventLogMessages.dll），不然以前记下的事件在事件查看器里只剩"操作成功完成。"
/// （2026-11-27 虚拟机第三轮）；只有全新安装没装成、退回时才删它（那时还没有记过我们的事件）。
/// </summary>
internal static class ServiceFixups
{
    private const string EventKey = @"SYSTEM\CurrentControlSet\Services\EventLog\Application\PrivateChatAgent";

    public static void Apply()
    {
        TryRepair(RegisterEventSource, "事件日志");
        TryRepair(InitializeCeiling, "远程上限");
    }

    private static void TryRepair(Action repair, string setting)
    {
        try { repair(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or System.Text.Json.JsonException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            AgentLog.Error($"未能完成{setting}的设置", ex);
        }
    }

    private static void RegisterEventSource()
    {
        using var source = Registry.LocalMachine.CreateSubKey(EventKey);
        const string dll = @"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\EventLogMessages.dll";
        if (File.Exists(Environment.ExpandEnvironmentVariables(dll)))
            source.SetValue("EventMessageFile", dll, RegistryValueKind.ExpandString);
        else source.DeleteValue("EventMessageFile", false);
        source.SetValue("TypesSupported", 7, RegistryValueKind.DWord);
    }

    private static void InitializeCeiling()
    {
        var path = Path.Combine(ServicePaths.DataDir, "install.json");
        var info = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))?.AsObject() ?? throw new InvalidDataException("安装记录为空") : new JsonObject();
        var recorded = info.ContainsKey("secureDesktopDefault");
        if (recorded) return;
        using var key = ProductRegistry.OpenWritable(ProductKey.Agent);
        if (SecureDesktopRules.NeedsInstallDefault(recorded, key.GetValueNames().Contains(SecureDesktopSettings.Value, StringComparer.OrdinalIgnoreCase)))
        {
            key.SetValue(SecureDesktopSettings.Value, (int)SecureDesktopSettings.Default, RegistryValueKind.DWord);
            key.Flush();
            SessionAudit.Write($"本机的远程上限设成了默认的 {(int)SecureDesktopSettings.Default}（装好或升级后第一次启动）");
        }
        info["secureDesktopDefault"] = (int)SecureDesktopSettings.Default;
        info["version"] = AgentService.Version;
        File.WriteAllText(path + ".tmp", info.ToJsonString());
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public static void Remove()
    {
        // 事件日志来源故意不删（见上面）
        ProductRegistry.Delete(ProductKey.Agent);
        ProductRegistry.DeleteRootIfEmpty();
    }

    internal static bool EventSourceExists()
    {
        using var key = Registry.LocalMachine.OpenSubKey(EventKey);
        return key is not null;
    }

    internal static InstallTransaction.SavedValue? ReadCeiling()
    {
        using var key = ProductRegistry.OpenRead(ProductKey.Agent);
        return InstallTransaction.SavedValue.Read(key, SecureDesktopSettings.Value);
    }

    /// <summary>安装事务退回时：上限和事件日志来源放回动手之前的样子（原来没有的删掉，原来有的写回原值）。</summary>
    internal static void Restore(InstallTransaction.SavedValue? ceiling, bool hadEventSource)
    {
        if (!hadEventSource) Registry.LocalMachine.DeleteSubKeyTree(EventKey, false);
        if (ceiling is not null)
        {
            using var key = ProductRegistry.OpenWritable(ProductKey.Agent);
            key.SetValue(SecureDesktopSettings.Value, ceiling.Decode(), ceiling.Kind);
            key.Flush();
            return;
        }
        using (var key = ProductRegistry.OpenExisting(ProductKey.Agent))
        {
            if (key is null) return;
            key.DeleteValue(SecureDesktopSettings.Value, false);
            key.Flush();
            if (key.ValueCount > 0 || key.SubKeyCount > 0) return;
        }
        ProductRegistry.Delete(ProductKey.Agent);
        ProductRegistry.DeleteRootIfEmpty();
    }
}
