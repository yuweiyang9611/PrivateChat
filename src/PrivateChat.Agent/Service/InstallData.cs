using System.ComponentModel;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Telemetry;

namespace PrivateChat.Agent.Service;

/// <summary>每次安装都换整棵树。旧内容先在内存里全部核对好，才写进新树。</summary>
internal sealed class InstallData
{
    internal sealed record Saved(AgentConfig Config, InstallRecord Installation, FailedUpdate? Failure, PendingUpdateStatus? Pending, bool Complete);

    internal static Saved? ReadPrevious(string? path, string? image, string? identity = null)
    {
        if (path is null || !string.Equals(image, InstalledService.Command, StringComparison.OrdinalIgnoreCase)) return null;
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
        catch (Exception ex) when (InstallCarry.RejectedRecord(ex)) { return null; }
        catch (Exception ex) when (InstallCarry.ReadError(ex)) { throw new DirectoryUntrustedException(ex, inUse: true); }
    }

    internal static AgentConfig? ReadConfig(string? image) => ReadVerified(image, "config.json", AgentConfig.Parse) is { HasServer: true } config ? config : null;
    internal static InstallRecord? ReadInstallation(string? image, string? path = null, string? identity = null) =>
        ReadVerified(image, "install.json", InstallRecord.Read, path, identity);

    private static T? ReadVerified<T>(string? image, string name, Func<string, T> parse, string? path = null, string? identity = null) where T : class
    {
        if (!string.Equals(image, InstalledService.Command, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var root = SafeDirectory.OpenRoot(path ?? ServicePaths.Root);
            if (identity is not null && SafeDirectory.Identity(root) != identity) return null;
            if (SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) return null;
            using var agent = SafeDirectory.OpenChild(root, "Agent");
            return agent is not null && SafeDirectory.Verdict(agent) == DirectoryVerdict.Ok && SafeDirectory.ReadRecord(agent, name) is { } text
                ? parse(text) : null;
        }
        catch (Exception ex) when (InstallCarry.RejectedRecord(ex)) { return null; }
        catch (Exception ex) when (InstallCarry.ReadError(ex)) { throw new DirectoryUntrustedException(ex, inUse: true); }
    }

    internal static void CheckRollbackRoot(string rootPath, string identity)
    {
        try
        {
            using var root = SafeDirectory.OpenRoot(rootPath);
            if (SafeDirectory.Identity(root) != identity || SafeDirectory.Verdict(root) != DirectoryVerdict.Ok)
                throw new DirectoryUntrustedException();
            using var agent = SafeDirectory.OpenChild(root, "Agent");
            if (agent is null || SafeDirectory.Verdict(agent) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
            CheckContents(agent, 0);
            if (SafeDirectory.ReadRecord(agent, "config.json") is { } text)
            {
                var config = AgentConfig.Parse(text);
                if (config.ServerUrl.Length != 0 && !config.HasServer) throw new DirectoryUntrustedException();
            }
        }
        catch (Exception ex) when (ex is not DirectoryUntrustedException && InstallCarry.ReadError(ex))
        { throw new DirectoryUntrustedException(ex, inUse: true); }

        static void CheckContents(SafeFileHandle directory, int depth)
        {
            if (depth > 8 || !SafeDirectory.CanRemove(directory) || !File.GetAttributes(directory).HasFlag(FileAttributes.Directory))
                throw new DirectoryUntrustedException();
            foreach (var name in SafeDirectory.Names(directory))
            {
                using var child = SafeDirectory.OpenChild(directory, name);
                if (child is null || !SafeDirectory.CanRemove(child)) throw new DirectoryUntrustedException();
                if (File.GetAttributes(child).HasFlag(FileAttributes.Directory)) CheckContents(child, depth + 1);
            }
        }
    }

    internal static void CopyLogs(string path, string identity, string stage)
    {
        using var root = SafeDirectory.OpenRoot(path);
        if (SafeDirectory.Identity(root) != identity || SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) return;
        using var agent = SafeDirectory.OpenChild(root, "Agent");
        if (agent is null || SafeDirectory.Verdict(agent) != DirectoryVerdict.Ok) return;
        using var logs = SafeDirectory.OpenChild(agent, "logs");
        if (logs is null || !SafeDirectory.CanRemove(logs)) return;
        foreach (var name in SafeDirectory.Names(logs))
        {
            if (!InstallFiles.Known("logs", name, out var folder) || folder) continue;
            using var entry = SafeDirectory.OpenChild(logs, name);
            if (entry is null || !SafeDirectory.CanRemove(entry) || File.GetAttributes(entry).HasFlag(FileAttributes.Directory))
                throw new DirectoryUntrustedException();
            using var input = new FileStream(entry, FileAccess.Read);
            using var output = SafeDirectory.CreateFile(Path.Combine(stage, "Agent", "logs", name));
            input.CopyTo(output);
            output.Flush(true);
        }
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

    internal static void WriteRecords(string root, Saved? saved, int? sas, bool known, bool restore, InstallRecord? priorInstall = null)
    {
        var dir = Path.Combine(root, "Agent");
        Write("config.json", saved?.Config, (stream, config) => config.Save(stream));
        Write("update-failed.json", saved?.Failure, (stream, record) => JsonSerializer.Serialize(stream, record));
        Write("pending-update-status.json", saved?.Pending, (stream, record) => JsonSerializer.Serialize(stream, record));
        var install = restore && (saved?.Installation ?? priorInstall) is { } previous ? previous :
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

    internal static string? Swap(string stage, string aside, Action<string> progress)
    {
        var root = ServicePaths.Root;
        var parked = SafeDirectory.Park(root, destination: aside);
        try { SafeDirectory.Publish(stage, root); }
        catch (DirectoryUntrustedException ex) when (ex.InnerException is Win32Exception { NativeErrorCode: 80 or 183 })
        {
            Publish(stage, progress);
        }
        return parked;
    }

    internal static void Publish(string stage, Action<string> progress, SafeFileHandle? original = null)
    {
        var aside = new List<string>();
        try
        {
            for (var tries = 0; ; tries++)
            {
                try
                {
                    if (original is null) SafeDirectory.Publish(stage, ServicePaths.Root);
                    else SafeDirectory.PublishOriginal(original, ServicePaths.Root);
                    return;
                }
                catch (DirectoryUntrustedException ex) when (tries < 64 && ex.InnerException is Win32Exception { NativeErrorCode: 80 or 183 })
                {
                    try
                    {
                        if (SafeDirectory.Park(ServicePaths.Root) is { } occupied) aside.Add(occupied);
                    }
                    catch (DirectoryUntrustedException held) when (held.InnerException is Win32Exception { NativeErrorCode: 32 or 33 })
                    {
                        Thread.Sleep(25);
                    }
                }
            }
        }
        finally { foreach (var path in aside) progress($"占用目录的文件已保留在 {path}。"); }
    }

    internal static void Discard(string path, string identity, Action<string> progress)
    {
        try { Clear(path, identity); }
        catch (Exception ex) when (InstallCarry.ReadError(ex))
        {
            if (SafeDirectory.Identity(path) != identity) throw;
            progress($"有些文件无法清理，已保留在 {SafeDirectory.Park(path)}。");
        }
    }

    /// <summary>
    /// 删一个旧数据目录（挪开的原目录、没用上的临时目录）。先把整棵树看一遍、每一项的句柄都拿在手里（不穿过联接，核对所有者、权限和链接数），
    /// 全都认得（<see cref="QuarantineRules.OnlyKnown"/>）才动手，子项先删、目录后删；有一项不认得就一个都不删，抛 DirectoryUntrustedException。
    /// </summary>
    internal static void Clear(string path, string identity)
    {
        using var root = SafeDirectory.OpenRoot(path, deleting: true);
        if (SafeDirectory.Identity(root) != identity || SafeDirectory.Verdict(root) != DirectoryVerdict.Ok)
            throw new DirectoryUntrustedException();
        var found = new List<(QuarantineRules.Entry Entry, SafeFileHandle Handle)>();
        try
        {
            Collect(root, null, 0, found);
            if (!QuarantineRules.OnlyKnown(found.Select(f => f.Entry))) throw new DirectoryUntrustedException();
            foreach (var (_, handle) in found)
            {
                SafeDirectory.Remove(handle);
                handle.Dispose(); // 关掉才真删：删父目录之前里面要已经空了
            }
        }
        finally { foreach (var (_, handle) in found) handle.Dispose(); }
        SafeDirectory.Remove(root);
    }

    /// <summary>逐层用已经打开的句柄往下看，子项排在父目录前面。遇到不认得的记下来就停（反正一个都不删了）。</summary>
    private static bool Collect(SafeFileHandle directory, string? scope, int depth, List<(QuarantineRules.Entry, SafeFileHandle)> found)
    {
        if (depth > 8) throw new DirectoryUntrustedException();
        foreach (var name in SafeDirectory.Names(directory).ToArray())
        {
            var handle = SafeDirectory.OpenChild(directory, name, deleting: true);
            if (handle is null) continue;
            try
            {
                var folder = File.GetAttributes(handle).HasFlag(FileAttributes.Directory);
                // 最上面的 Agent 还要和数据目录一样是受保护的那两条权限（和以前一样）
                var removable = SafeDirectory.CanRemove(handle) && (scope is not null || !folder || SafeDirectory.Verdict(handle) == DirectoryVerdict.Ok);
                var entry = new QuarantineRules.Entry(scope, name, folder, removable);
                var known = QuarantineRules.OnlyKnown([entry]);
                if (known && folder && !Collect(handle, scope is null ? "" : scope.Length == 0 ? name : $"{scope}/{name}", depth + 1, found)) known = false;
                found.Add((entry, handle));
                if (!known) return false;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        return true;
    }

    /// <summary>
    /// 这个挪开的目录确定可以删（原来的记录完整、核对过、已经写进了现在用的目录），只是这次没删掉（多半是有文件正开着）：
    /// 在里面放个记号（<see cref="QuarantineRules.Marker"/>，写上目录自己的编号），以后 <see cref="ClearQuarantine"/> 只删有这个记号的。放好了返回 true。
    /// </summary>
    internal static bool MarkDisposable(string path, string identity)
    {
        try
        {
            using var root = SafeDirectory.OpenRoot(path);
            if (SafeDirectory.Identity(root) != identity || SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) return false;
            if (ReadMarker(root) is { } existing) return existing == identity; // 上次收尾已经放过
            using var file = SafeDirectory.CreateFile(Path.Combine(path, QuarantineRules.Marker));
            file.Write(System.Text.Encoding.UTF8.GetBytes(identity));
            file.Flush(true);
            return true;
        }
        catch (Exception ex) when (InstallCarry.ReadError(ex))
        {
            AgentLog.Info($"没能在 {path} 里放可以删的记号（{ex.GetType().Name}）");
            return false;
        }
    }

    private static string? ReadMarker(SafeFileHandle root)
    {
        using var marker = SafeDirectory.OpenChild(root, QuarantineRules.Marker);
        if (marker is null || File.GetAttributes(marker).HasFlag(FileAttributes.Directory) || !SafeDirectory.CanRemove(marker)) return null;
        using var stream = new FileStream(marker, FileAccess.Read);
        if (stream.Length > 256) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// 删掉以前的安装、退回挪开后没删掉的旧数据目录（<c>C:\ProgramData\PrivateChat.&lt;编号&gt;.untrusted</c>；2026-11-27 虚拟机第六轮：每次被打断的安装留一个，越积越多）。
    /// 安装做完、退回做完、拿着安装锁的时候调。只删、不读也不合并，而且只删当时判定过可以删、放了记号的（<see cref="QuarantineRules.Sweep"/>）：
    /// 说过"已保留在……"的不删（复查：里面可能是旧设置唯一的一份）。所有者和权限要和数据目录一样，也要全都认得（<see cref="Clear"/>）；删不掉的留着、记一行。
    /// keep：这一次刚说过"留在……"的那个，这次先不删。
    /// </summary>
    internal static void ClearQuarantine(string? keep)
    {
        try
        {
            var root = ServicePaths.Root;
            var name = Path.GetFileName(root);
            foreach (var path in Directory.EnumerateDirectories(Path.GetDirectoryName(root)!, name + ".*.untrusted").ToArray())
            {
                if (!RecoveryRules.QuarantineName(Path.GetFileName(path), name)) continue;
                try
                {
                    string identity;
                    string? marker;
                    using (var folder = SafeDirectory.OpenRoot(path))
                    {
                        identity = SafeDirectory.Identity(folder);
                        marker = SafeDirectory.Verdict(folder) == DirectoryVerdict.Ok ? ReadMarker(folder) : null;
                    }
                    if (!QuarantineRules.Sweep(true, string.Equals(path, keep, StringComparison.OrdinalIgnoreCase), marker, identity)) continue;
                    Clear(path, identity);
                    AgentLog.Info($"删掉了以前留下的旧数据目录 {path}");
                }
                catch (Exception ex) { AgentLog.Info($"以前留下的旧数据目录 {path} 没删掉（{ex.GetType().Name}），先留着"); }
            }
        }
        catch (Exception ex) { AgentLog.Warn($"没能清理以前留下的旧数据目录：{ex.Message}"); }
    }

    internal static string? Uninstall(string rootPath, string? identity)
    {
        if (identity is null) return SafeDirectory.Park(rootPath);
        try
        {
            using var root = SafeDirectory.OpenRoot(rootPath, deleting: true);
            if (SafeDirectory.Identity(root) != identity || SafeDirectory.Verdict(root) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
            using (var agent = SafeDirectory.OpenChild(root, "Agent", deleting: true))
            {
                if (agent is null || SafeDirectory.Verdict(agent) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
                ClearAgent(agent);
            }
            SafeDirectory.Remove(root);
            return null;
        }
        catch (Exception ex) when (InstallCarry.ReadError(ex)) { return SafeDirectory.Park(rootPath); }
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
