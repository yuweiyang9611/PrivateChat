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
    internal sealed record Saved(AgentConfig Config, InstallRecord Installation, FailedUpdate? Failure, PendingUpdateStatus? Pending, bool Complete);

    internal static Saved? ReadPrevious(string path, string? image, string? identity = null)
    {
        if (!string.Equals(image, InstalledService.Command, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var root = SafeDirectory.OpenRoot(path);
            if (identity is not null && SafeDirectory.Identity(root) != identity) return null;
            if (SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) return null;
            using var agent = SafeDirectory.OpenChild(root, "Agent");
            if (agent is null || SafeDirectory.Verdict(agent) != DirectoryVerdict.Ok) return null;
            var config = AgentConfig.Parse(SafeDirectory.ReadRecord(agent, "config.json") ?? throw new InvalidDataException());
            if (!config.HasServer) return null;
            var install = InstallRecord.Read(SafeDirectory.ReadRecord(agent, "install.json") ?? throw new InvalidDataException());
            var failure = InstallCarry.Optional(() => SafeDirectory.ReadRecord(agent, "update-failed.json"), FailedUpdate.Parse);
            var pending = InstallCarry.Optional(() => SafeDirectory.ReadRecord(agent, "pending-update-status.json"), PendingUpdateStatus.Parse);
            return new(config, install, failure.Value, pending.Value, failure.Valid && pending.Valid);
        }
        catch (Exception ex) when (InstallCarry.ReadError(ex)) { return null; }
    }

    internal static AgentConfig? ReadConfig(string? image) => ReadVerified(image, "config.json", AgentConfig.Parse) is { HasServer: true } config ? config : null;
    internal static InstallRecord? ReadInstallation(string? image) => ReadVerified(image, "install.json", InstallRecord.Read);

    private static T? ReadVerified<T>(string? image, string name, Func<string, T> parse) where T : class
    {
        if (!string.Equals(image, InstalledService.Command, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var root = SafeDirectory.OpenRoot(Root);
            if (SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) return null;
            using var agent = SafeDirectory.OpenChild(root, "Agent");
            return agent is not null && SafeDirectory.Verdict(agent) == DirectoryVerdict.Ok && SafeDirectory.ReadRecord(agent, name) is { } text
                ? parse(text) : null;
        }
        catch (Exception ex) when (InstallCarry.ReadError(ex)) { return null; }
    }

    internal static void Prepare(string stage, Action<string> created)
    {
        SafeDirectory.Create(stage);
        created(SafeDirectory.Identity(stage) ?? throw new DirectoryUntrustedException());
        CompleteStage(stage);
    }

    internal static void CompleteStage(string stage)
    {
        SafeDirectory.Verify(stage);
        var agent = Path.Combine(stage, "Agent");
        foreach (var path in new[] { agent, Path.Combine(agent, "logs"), Path.Combine(agent, "runtime"), Path.Combine(agent, "update") })
        {
            if (!Directory.Exists(path)) SafeDirectory.Create(path);
            SafeDirectory.Verify(path);
        }
    }

    internal static void WriteRecords(string root, Saved? saved, int? sas, bool known, bool restore)
    {
        var dir = Path.Combine(root, "Agent");
        Write("config.json", saved?.Config, (stream, config) => config.Save(stream));
        Write("update-failed.json", saved?.Failure, (stream, record) => JsonSerializer.Serialize(stream, record));
        Write("pending-update-status.json", saved?.Pending, (stream, record) => JsonSerializer.Serialize(stream, record));
        var install = restore && saved is not null ? saved.Installation :
            new InstallRecord(sas, AgentService.Version, DateTimeOffset.Now, known);
        Write("install.json", install, (stream, record) => JsonSerializer.Serialize(stream, record));

        void Write<T>(string name, T? value, Action<Stream, T> serialize) where T : class
        {
            var path = Path.Combine(dir, name);
            var tmp = path + ".tmp";
            File.Delete(tmp);
            if (value is null) { File.Delete(path); return; }
            using (var file = SafeDirectory.CreateFile(tmp)) { serialize(file, value); file.Flush(true); }
            SafeDirectory.Replace(tmp, path);
        }
    }

    internal static void Publish(string stage, Action<string> progress)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { SafeDirectory.Publish(stage, Root); break; }
            catch (DirectoryUntrustedException ex) when (attempt < 3 && ex.InnerException is Win32Exception { NativeErrorCode: 80 or 183 })
            {
                var other = SafeDirectory.Park(Root);
                if (other is not null) progress($"占用目录的文件已保留在 {other}。");
            }
        }
        foreach (var path in new[] { Root, ServicePaths.DataDir, ServicePaths.RuntimeDir, ServicePaths.LogDir, Path.Combine(ServicePaths.DataDir, "update") })
            SafeDirectory.Verify(path);
    }

    internal static void Clear(string path, string identity)
    {
        using var root = SafeDirectory.OpenRoot(path, deleting: true);
        if (SafeDirectory.Identity(root) != identity || SafeDirectory.Verdict(root) != DirectoryVerdict.Ok)
            throw new DirectoryUntrustedException();
        using (var agent = SafeDirectory.OpenChild(root, "Agent", deleting: true))
        {
            if (agent is not null)
            {
                if (SafeDirectory.Verdict(agent) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
                ClearAgent(agent);
            }
        }
        SafeDirectory.Remove(root);
    }

    internal static string? Uninstall(string? identity)
    {
        if (identity is null) return SafeDirectory.Park(Root);
        try
        {
            using var root = SafeDirectory.OpenRoot(Root, deleting: true);
            if (SafeDirectory.Identity(root) != identity || SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
            using (var agent = SafeDirectory.OpenChild(root, "Agent", deleting: true))
            {
                if (agent is null || SafeDirectory.Verdict(agent) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
                ClearAgent(agent);
            }
            SafeDirectory.Remove(root);
            return null;
        }
        catch (Exception ex) when (InstallCarry.ReadError(ex)) { return SafeDirectory.Park(Root); }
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
