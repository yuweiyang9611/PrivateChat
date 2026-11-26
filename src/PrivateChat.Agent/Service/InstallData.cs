using System.ComponentModel;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Telemetry;

namespace PrivateChat.Agent.Service;

/// <summary>每次安装都换整棵树。旧内容先在内存里全部核对好，才写进新树。</summary>
internal sealed class InstallData
{
    internal static readonly string Root = Path.GetDirectoryName(ServicePaths.DataDir)!;
    private readonly string _stage = $"{Root}.{Guid.NewGuid():N}.new";
    private bool _created;
    internal bool Published { get; private set; }
    internal bool CanStart { get; private set; }
    internal int? OriginalSas { get; private set; }
    internal string? Aside { get; private set; }

    internal void Prepare()
    {
        SafeDirectory.Create(_stage);
        _created = true;
        var agent = Path.Combine(_stage, "Agent");
        foreach (var path in new[] { agent, Path.Combine(agent, "logs"), Path.Combine(agent, "runtime"), Path.Combine(agent, "update") })
            SafeDirectory.Create(path);
    }

    private sealed record Saved(AgentConfig Config, InstallRecord Installation, FailedUpdate? Failure, PendingUpdateStatus? Pending);
    private Saved? _previous;

    private static Saved? ReadPrevious(string? image, string command)
    {
        if (!string.Equals(image, command, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var root = SafeDirectory.OpenRoot(Root);
            var parent = SafeDirectory.Verdict(root);
            if (parent != DirectoryVerdict.Ok) return null;
            using var agent = SafeDirectory.OpenChild(root, "Agent");
            if (agent is null || !SafeDirectoryRules.PreviousInstall(image, command, parent, SafeDirectory.Verdict(agent))) return null;
            var config = AgentConfig.Parse(SafeDirectory.ReadRecord(agent, "config.json") ?? throw new InvalidDataException("没有旧配置"));
            if (!config.HasServer) throw new InvalidDataException("原来的服务器地址不对");
            var original = InstallRecord.Read(SafeDirectory.ReadRecord(agent, "install.json") ?? throw new InvalidDataException("没有安装记录"));
            var failure = SafeDirectory.ReadRecord(agent, "update-failed.json");
            var pending = SafeDirectory.ReadRecord(agent, "pending-update-status.json");
            return new(config, original, failure is null ? null : FailedUpdate.Parse(failure),
                pending is null ? null : PendingUpdateStatus.Parse(pending));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            AgentLog.Warn($"没有沿用旧设置：{ex.Message}");
            return null;
        }
    }

    internal bool Swap(string? image, string command, int? currentSas)
    {
        var saved = ReadPrevious(image, command);
        _previous = saved;
        var dir = Path.Combine(_stage, "Agent");
        if (saved is not null)
        {
            // 安装程序不能解开 SYSTEM 的 DPAPI 令牌；由配置类原样保存加密字段。
            using (var file = SafeDirectory.CreateFile(Path.Combine(dir, "config.json"))) saved.Config.Save(file);
            if (saved.Failure is not null) Write("update-failed.json", JsonSerializer.Serialize(saved.Failure));
            if (saved.Pending is not null) Write("pending-update-status.json", JsonSerializer.Serialize(saved.Pending));
        }
        OriginalSas = saved is null ? currentSas : saved.Installation.Original;
        Write("install.json", InstallRecord.Write(OriginalSas, AgentService.Version));
        Aside = SafeDirectory.Park(Root);
        if (Aside is not null) AgentLog.Info($"原来的目录已移到 {Aside}");
        SafeDirectory.Publish(_stage, Root);
        Published = true;
        foreach (var path in new[] { Root, ServicePaths.DataDir, ServicePaths.RuntimeDir, ServicePaths.LogDir, Path.Combine(ServicePaths.DataDir, "update") })
            SafeDirectory.Verify(path);
        CanStart = true;
        return saved is not null;

        void Write(string name, string text)
        {
            using var file = SafeDirectory.CreateFile(Path.Combine(dir, name));
            using var writer = new StreamWriter(file);
            writer.Write(text);
        }
    }

    // 服务可能在管理管道超时之前就保存了设置。旧版重启前，在已经换好的私有目录里恢复原记录。
    internal void RestoreRecords()
    {
        if (!CanStart || _previous is not { } saved) return;
        Restore("config.json", saved.Config.Save);
        Restore("install.json", file => JsonSerializer.Serialize(file, saved.Installation));
        Restore("update-failed.json", saved.Failure is null ? null : file => JsonSerializer.Serialize(file, saved.Failure));
        Restore("pending-update-status.json", saved.Pending is null ? null : file => JsonSerializer.Serialize(file, saved.Pending));

        static void Restore(string name, Action<Stream>? write)
        {
            var path = Path.Combine(ServicePaths.DataDir, name);
            if (write is null) { File.Delete(path); return; }
            var temporary = path + ".tmp";
            File.Delete(temporary);
            using (var file = SafeDirectory.CreateFile(temporary)) write(file);
            File.Move(temporary, path, overwrite: true);
        }
    }

    internal void Cleanup(bool removePublished)
    {
        if (!_created || (Published && !removePublished)) return;
        var path = Published ? Root : _stage;
        using var root = SafeDirectory.OpenRoot(path, deleting: true);
        if (SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
        using (var agent = SafeDirectory.OpenChild(root, "Agent", deleting: true))
        {
            if (agent is not null)
            {
                if (SafeDirectory.Verdict(agent) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
                ClearAgent(agent);
            }
        }
        SafeDirectory.Remove(root);
        _created = false;
    }

    // 通过核对的两层目录一直持有句柄，按句柄删除。认不出来的树只改名；历史旁置目录从不打开。
    internal static string? Uninstall(bool registeredHere, Action<int?> restore)
    {
        if (!registeredHere) return SafeDirectory.Park(Root);
        try
        {
            using var root = SafeDirectory.OpenRoot(Root, deleting: true);
            if (SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) throw new InvalidDataException("旧目录的权限不对");
            using (var agent = SafeDirectory.OpenChild(root, "Agent", deleting: true))
            {
                if (agent is null || SafeDirectory.Verdict(agent) != DirectoryVerdict.Ok) throw new InvalidDataException("旧数据目录无法确认");
                // 另开文件时只读；ReadRecord 核对和读取都用同一文件句柄。
                if (SafeDirectory.ReadRecord(agent, "install.json") is { } text) restore(InstallRecord.Read(text).Original);
                ClearAgent(agent);
            }
            SafeDirectory.Remove(root);
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            AgentLog.Warn($"原来的目录无法清理：{ex.Message}");
            return SafeDirectory.Park(Root);
        }
    }

    private static void ClearAgent(SafeFileHandle agent)
    {
        foreach (var name in SafeDirectory.Names(agent).ToArray())
        {
            if (!InstallFiles.Known("", name, out var folder)) continue;
            RemoveChild(agent, "", name, folder);
        }
        SafeDirectory.Remove(agent); // 里面有未知文件时，Windows 拒绝删除非空目录。
    }

    private static void RemoveChild(SafeFileHandle parent, string scope, string name, bool folder)
    {
        using var entry = SafeDirectory.OpenChild(parent, name, deleting: true);
        if (entry is null || !SafeDirectory.CanRemove(entry) || File.GetAttributes(entry).HasFlag(FileAttributes.Directory) != folder) return;
        if (folder)
        {
            var childScope = scope.Length == 0 ? name : $"{scope}/{name}";
            foreach (var child in SafeDirectory.Names(entry).ToArray())
                if (InstallFiles.Known(childScope, child, out var subdir)) RemoveChild(entry, childScope, child, subdir);
        }
        SafeDirectory.Remove(entry);
    }
}
