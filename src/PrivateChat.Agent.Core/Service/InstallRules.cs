using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrivateChat.Agent.Service;

internal enum DirectoryVerdict { MoveAside, Ok }

internal readonly record struct DirectoryAce(string? Sid, bool PlainAllow, bool FullControl, bool InheritsToChildren);
internal readonly record struct FileAce(string? Sid, bool Deny, int Mask, bool InheritOnly = false);

internal static class SafeDirectoryRules
{
    internal const string Admins = "S-1-5-32-544";
    internal const string System = "S-1-5-18";
    internal const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    internal static bool Trusted(string? sid) => sid is Admins or System or TrustedInstaller;

    internal static DirectoryVerdict Verdict(string? ownerSid, bool isReparse, bool isProtected, IReadOnlyList<DirectoryAce> aces)
    {
        if (isReparse || !Trusted(ownerSid)) return DirectoryVerdict.MoveAside;
        if (isProtected && aces.Count == 2
            && aces.All(a => a.PlainAllow && a.FullControl && a.InheritsToChildren)
            && aces.Any(a => a.Sid == System) && aces.Any(a => a.Sid == Admins))
            return DirectoryVerdict.Ok;
        return DirectoryVerdict.MoveAside;
    }

    // 只认这个产品登记给 SCM 的完整命令行。路径和参数都是 0.8.13 安装程序写的。
    internal static bool PreviousInstall(string? image, string expectedCommand, DirectoryVerdict parent, DirectoryVerdict agent) =>
        string.Equals(image, expectedCommand, StringComparison.OrdinalIgnoreCase)
        && parent == DirectoryVerdict.Ok && agent == DirectoryVerdict.Ok;

    // 普通的读取、执行、同步可以共享；任何不认识的 ACE 或权限都不作为可信依据。
    internal static bool SafeAccess(string? owner, IReadOnlyList<FileAce>? aces) =>
        Trusted(owner) && aces is not null && aces.All(a => a.Sid is not null
            && (a.Deny || a.Sid is System or Admins || (a.Mask & ~unchecked((int)0xA01200A9)) == 0));

    // Program Files 允许用户读取程序，Windows 自己也会给 TrustedInstaller 和仅供子项继承的 CREATOR OWNER 授权。
    internal static bool ProgramAccess(string? owner, IReadOnlyList<FileAce>? aces) =>
        Trusted(owner) && aces is not null && SafeAccess(owner,
            aces.Where(a => a.Sid != TrustedInstaller && !(a.Sid == "S-1-3-0" && a.InheritOnly)).ToArray());

    internal static bool CarryFile(string name, bool regular, uint links, string? owner, IReadOnlyList<FileAce>? aces) =>
        name is "config.json" or "install.json" or "update-failed.json" or "pending-update-status.json"
        && regular && links == 1 && SafeAccess(owner, aces);
}

internal sealed record InstallRecord(
    [property: JsonPropertyName("sasOriginal")] int? Original,
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("installedAt")] DateTimeOffset? InstalledAt,
    [property: JsonPropertyName("sasKnown")] bool SasKnown = true)
{
    internal static int? SasOriginal(int? value) => value is >= 0 and <= 3 ? value : null;

    internal static InstallRecord Read(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("sasOriginal", out var value))
            throw new JsonException("安装记录里没有原来的系统策略");
        var original = value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? SasOriginal(n) : null;
        var version = doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        DateTimeOffset? installed = doc.RootElement.TryGetProperty("installedAt", out var at) && at.ValueKind == JsonValueKind.String
            && at.TryGetDateTimeOffset(out var date) ? date : null;
        var known = (value.ValueKind == JsonValueKind.Null || original.HasValue)
            && (!doc.RootElement.TryGetProperty("sasKnown", out var flag) || flag.ValueKind == JsonValueKind.True);
        return new(original, version, installed, known);
    }

    internal static string Write(int? original, string version, bool known = true) =>
        JsonSerializer.Serialize(new InstallRecord(SasOriginal(original), version, DateTimeOffset.Now, known));
}

internal static class InstallFiles
{
    internal static bool Known(string scope, string name, out bool directory)
    {
        directory = false;
        if (scope == "")
        {
            directory = name is "logs" or "runtime" or "update";
            return directory || name is "config.json" or "install.json" or "update-failed.json" or "pending-update-status.json"
                or "config.json.tmp" or "install.json.tmp" or "update-failed.json.tmp" or "pending-update-status.json.tmp" or "telemetry.json" or "telemetry.json.tmp"
                or "connection-log.json" or "connection-log.json.tmp"
                or "pending-session-finals.json" or "pending-session-finals.json.tmp"
                or "pending-session-finals.json.lock" or "pending-session-finals.json.sending"
                || Numbered(name, "telemetry-probe-", ".json") || Numbered(name, "telemetry-probe-", ".json.tmp");
        }
        if (scope == "logs")
        {
            var log = name.EndsWith(".old", StringComparison.Ordinal) ? name[..^4] : name;
            return log is "service.log" or "update.log" || Numbered(log, "worker-", ".log");
        }
        if (scope == "update")
        {
            // 下载到一半的 .part 和它旁边的续传记号 .part.json（PartialDownload）
            var exe = name.EndsWith(".part.json", StringComparison.Ordinal) ? name[..^10]
                : name.EndsWith(".part", StringComparison.Ordinal) ? name[..^5] : name;
            const string prefix = "PrivateChat.Agent-";
            return exe.StartsWith(prefix, StringComparison.Ordinal) && exe.EndsWith(".exe", StringComparison.Ordinal)
                && UpdateManifest.ParseVersion(exe[prefix.Length..^4]) is not null;
        }
        if (scope == "runtime") return directory = name == "PrivateChat.Agent";
        if (scope == "runtime/PrivateChat.Agent")
            // .NET 的正式解压目录是 12 位 Base64Url，临时目录是十六进制进程号。
            return directory = (name.Length == 12 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                || (name.Length is > 0 and <= 8 && name.All(Uri.IsHexDigit));
        return scope.StartsWith("runtime/PrivateChat.Agent/", StringComparison.Ordinal) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    private static bool Numbered(string name, string prefix, string suffix) =>
        name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(suffix, StringComparison.Ordinal)
        && int.TryParse(name.AsSpan(prefix.Length, name.Length - prefix.Length - suffix.Length), out var pid) && pid > 0;
}

internal sealed record FailedUpdate(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("at")] DateTimeOffset At)
{
    internal static FailedUpdate Parse(string text)
    {
        var record = JsonSerializer.Deserialize<FailedUpdate>(text);
        return record is { At: var time } && time != default && UpdateManifest.ParseVersion(record.Version) is not null
            ? record : throw new JsonException("更新失败记录读不出来");
    }
}

internal static class InstallCarry
{
    internal static (T? Value, bool Valid) Optional<T>(Func<string?> read, Func<string, T> parse) where T : class
    {
        try { return (read() is { } text ? parse(text) : null, true); }
        catch (Exception ex) when (RejectedRecord(ex)) { return (null, false); }
    }

    internal static bool RejectedRecord(Exception ex) => ex is JsonException or InvalidDataException
        or FileNotFoundException or DirectoryNotFoundException or System.ComponentModel.Win32Exception { NativeErrorCode: 2 or 3 };

    internal static bool ReadError(Exception ex) => ex is System.ComponentModel.Win32Exception or IOException or InvalidDataException or UnauthorizedAccessException or JsonException;
}

internal static class InstallProcessRules
{
    // 只对 SYSTEM 进程查询路径和启动方式。普通用户的进程即使被挂起也不会挡住安装。
    internal static bool Busy(string? owner, Func<string?> installedMode, bool updaterOnly)
    {
        if (owner != SafeDirectoryRules.System || installedMode() is not { } mode) return false;
        return updaterOnly ? mode == "--apply-update" : mode is not ("--install" or "--uninstall" or "--configure");
    }
}

internal enum RestoreTree { Original, RemovePublished, RewritePublished, BuildFresh, LeaveAlone }

internal enum RestoreImage { VerifyCurrent, RestoreBackup, RemoveNew, Missing, Reject }

internal static class UpdateReadiness
{
    internal static T? Open<T>(Func<(T Event, bool Created)> create, Action rememberFailure, Action restart, Action<Exception> report) where T : class, IDisposable
    {
        try
        {
            var (ready, created) = create();
            if (created) return ready;
            ready.Dispose();
            throw new IOException("更新使用的系统名称已被占用。");
        }
        catch (Exception ex)
        {
            try { rememberFailure(); }
            catch (Exception writeError) { report(writeError); }
            restart();
            report(ex);
            return null;
        }
    }
}

internal static class RecoveryRules
{
    internal static bool Pending(string? id, int? outcome) => id is not null && outcome != InstallerExit.Ok;

    internal static RestoreImage Image(string? current, string? original, string? staged, string? copy, bool backup, bool hadExe)
    {
        if (current is not null && (current == original || current == copy)) return RestoreImage.VerifyCurrent;
        if (staged is not null && current is not null && current != staged) return RestoreImage.Reject;
        if (backup) return RestoreImage.RestoreBackup;
        if (!hadExe) return current is null ? RestoreImage.Missing : RestoreImage.RemoveNew;
        return current is not null && staged is null ? RestoreImage.VerifyCurrent : RestoreImage.Reject;
    }

    internal static string[] Environment(string[]? current, IReadOnlyDictionary<string, string> changes) =>
        (current ?? []).Where(line => !changes.Keys.Any(k => line.StartsWith(k + "=", StringComparison.OrdinalIgnoreCase)))
            .Concat(changes.Select(v => $"{v.Key}={v.Value}")).ToArray();

    internal static RestoreTree Tree(bool registered, bool parked, string? current, string? original, string? staged, string? recovery)
    {
        if (!parked && current is not null && current == original) return RestoreTree.Original;
        if (!registered) return current is not null && current == staged ? RestoreTree.RemovePublished : RestoreTree.LeaveAlone;
        return current is not null && (current == staged || current == recovery) ? RestoreTree.RewritePublished : RestoreTree.BuildFresh;
    }

    internal static bool Permit(Guid requested, Guid? active, Guid granted, string pipe, string grantedPipe, int pid, int grantedPid, int? outcome) =>
        requested == active && requested == granted && pipe == grantedPipe && pid == grantedPid && outcome is null;


    internal static bool MayImport(long deadline, long now) => now < deadline;

    /// <summary>归属不明（记录不可信）：NULL SID，不会和任何登录的人对上，所以谁登录都先问。</summary>
    internal const string UnknownOwner = "S-1-0-0";

    internal static bool RestoredTree(string? current, string? original, string? restored) =>
        current is not null && current == (restored ?? original);

    internal static bool CanBoot(bool blocked, bool restored, bool published, bool special, int? outcome) =>
        !blocked && (restored || published && (!special && outcome is null || outcome == InstallerExit.Ok));

    /// <summary>
    /// 安装程序交接时启动的服务没拿到设置（exit）：发起安装的那个进程已经不在了（被结束、崩溃）的话，没人会来退回这次安装，
    /// 服务当场按开机时的规矩处理安装记录（<c>Installer.RecoverForBoot</c>，和重启电脑以后一样），不再停在退出码 5。
    /// 安装程序还在：照旧退出，由它退回（它拿着安装锁，开机那套也会照旧不跑）。
    /// </summary>
    internal static bool RecoverAfterHandover(int? exit, bool installerGone) => exit is > 0 && installerGone;

    /// <summary>
    /// 上面那次自己退回以后，程序文件还是不是新装的那份：这次安装换了程序（newImage：新程序的编号），退回以后 Program Files 里的还是它。
    /// 退回的就是正在跑的这个新程序，它换不掉自己（<c>RestoreMachine</c> 开机时的 runningNewImage），只放回了设置。
    /// </summary>
    internal static bool ProgramStaysNew(string? newImage, string? current) => newImage is not null && current == newImage;

    /// <summary>自己退回做完、接着运行时，日志和事件日志里记的那句（复查：程序没换回去时不能说成全都退回了）。</summary>
    internal static string SelfRollbackText(bool programStaysNew) => programStaysNew
        ? "安装程序中途退出了：服务已经把设置退回到安装之前；程序本身已经是新版本，没有换回去。服务接着运行。"
        : "安装程序中途退出了：服务已经退回到安装之前的设置，接着运行。";

    /// <summary>
    /// 双击程序问"上次安装没有完成，要恢复吗"、点了"是"以后（<c>--recover-install</c>，提权的那个人在电脑前）这次退不退回记录里那笔安装：
    /// 原来的规矩（首次运行装成服务没做完：退回到没有服务；卸载已经提交了删除：做完卸载），
    /// 加上装在已有的服务上、没做完的安装（升级、重装被打断）：退回到装之前的样子，原来的服务接着跑（2026-11-27 虚拟机第六轮：以前这种一律不动，什么都没发生）。
    /// 已经提交了的（结果是 0）不在这里动：交给服务和下次安装收尾。
    /// </summary>
    internal static bool RecoverOnRequest(bool sameAttempt, int? outcome, bool deletionPending, bool handover, bool hadService, bool uninstall) =>
        sameAttempt && outcome != InstallerExit.Ok && (deletionPending || handover && !hadService || hadService && !uninstall);

    /// <summary>
    /// 上面那次恢复做完以后要不要启动服务。退回了的：只在装之前服务是在跑的时候（记录里的 WasRunning）；没退回、也没有没做完的：照旧启动。
    /// 被设成禁用的一律不启动（复查：以前不管管理员是不是故意停的、禁用的都去启动）。
    /// </summary>
    internal static bool StartAfterRecover(bool rolledBack, bool wasRunning, bool stillPending, bool registered, bool disabled) =>
        registered && !stillPending && !disabled && (!rolledBack || wasRunning);

    /// <summary>
    /// 上面那次恢复做完以后跟电脑前的人说哪句（<see cref="RecoverText"/>）。没有服务了 = 退回成按用户运行，那边的托盘接着起来，不用另外说。
    /// 服务没在跑：被禁用的、装之前就停着又退回成停着的，照实说；本该跑起来的才说"没有运行起来"。
    /// </summary>
    internal static RecoverNotice AfterRecoverRequest(bool rolledBack, bool stillPending, bool registered, bool running,
        bool wasRunning = true, bool disabled = false) =>
        stillPending ? RecoverNotice.StillPending : !registered ? RecoverNotice.None
        : running ? rolledBack ? RecoverNotice.RolledBack : RecoverNotice.Running
        : disabled ? RecoverNotice.Disabled : rolledBack && !wasRunning ? RecoverNotice.RolledBackStopped : RecoverNotice.NotRunning;

    internal static string RecoverText(RecoverNotice notice) => notice switch
    {
        RecoverNotice.RolledBack => "上次没装完的已经撤回，恢复成了安装之前的样子，远程协助又在运行了。屏幕右下角的托盘图标过一会儿就会出来。",
        RecoverNotice.Running => "上次的安装已经处理好了，远程协助正在运行。屏幕右下角的托盘图标过一会儿就会出来。",
        RecoverNotice.NotRunning => "上次没装完的已经处理过了，但远程协助服务没有运行起来。请重启一次电脑；还不行的话，重新运行一次安装程序。",
        RecoverNotice.StillPending => "上次的安装还没有恢复完。请重启一次电脑；还不行的话，重新运行一次安装程序。",
        RecoverNotice.RolledBackStopped => "上次没装完的已经撤回，恢复成了安装之前的样子。远程协助服务在安装之前就是停着的，现在也停着，这里没有启动它。",
        RecoverNotice.Disabled => "上次没装完的已经处理过了。远程协助服务被设成了禁用，这里没有启动它；要用的话，请管理员把它改回自动启动，或者重新运行一次安装程序。",
        RecoverNotice.Busy => "现在有安装、卸载或恢复正在进行。请过一会儿再双击一次这个程序；如果开着安装或卸载的窗口，请先在那个窗口里做完或者把它关掉。",
        _ => "",
    };

    /// <summary>
    /// 安装、退回时挪开的旧数据目录（<c>C:\ProgramData\PrivateChat.&lt;32 位十六进制&gt;.untrusted</c>）：名字对得上才算我们挪的。
    /// 只删、不读也不合并；删之前还要看所有者和权限是不是和数据目录一样（<c>InstallData.Clear</c>），普通用户建的同名目录不碰。
    /// </summary>
    internal static bool QuarantineName(string name, string rootName) =>
        name.Length == rootName.Length + 1 + 32 + ".untrusted".Length
        && name.StartsWith(rootName + ".", StringComparison.OrdinalIgnoreCase)
        && name.EndsWith(".untrusted", StringComparison.OrdinalIgnoreCase)
        && Guid.TryParseExact(name.Substring(rootName.Length + 1, 32), "N", out _);
}

/// <summary>删挪开的旧数据目录时认哪些（<c>InstallData.Clear</c>、<c>InstallData.ClearQuarantine</c>）。</summary>
internal static class QuarantineRules
{
    /// <summary>
    /// 安装程序判定"这个挪开的目录可以删"（里面的记录已经核对过、写进了现在用的目录）、当场却没删掉时，在目录里放的记号，内容是目录自己的编号。
    /// 目录只有 SYSTEM 和管理员能写，记号也就只能是它们放的。
    /// </summary>
    internal const string Marker = "disposable.id";

    /// <summary>Scope：在 Agent 下的哪一层（和 <see cref="InstallFiles.Known"/> 一样，Agent 里面是 ""）；null = 目录最上面一层。</summary>
    internal sealed record Entry(string? Scope, string Name, bool Directory, bool Removable);

    /// <summary>
    /// 整棵树每一项都认得（最上面只有 Agent 和记号，Agent 里面是 <see cref="InstallFiles.Known"/> 认得的），所有者、权限、链接也都对（Removable），才删。
    /// 有一项不认得就一个都不删（复查：以前先删认得的，删到目录时才因为不空失败）。
    /// </summary>
    internal static bool OnlyKnown(IEnumerable<Entry> entries) => entries.All(e => e.Removable && (e.Scope is null
        ? e.Directory ? e.Name == "Agent" : string.Equals(e.Name, Marker, StringComparison.OrdinalIgnoreCase)
        : InstallFiles.Known(e.Scope, e.Name, out var directory) && directory == e.Directory));

    /// <summary>
    /// 以后清理时删不删这个旧数据目录：名字对得上、不是这次刚说过"保留在……"的、里面有记号而且记号写的就是这个目录的编号。
    /// 没有记号的不删：那是说过"已保留在……"的（原来的记录不完整、核对不了，里面可能是旧设置唯一的一份）、或者以前的版本留下的。
    /// </summary>
    internal static bool Sweep(bool nameMatches, bool keptThisTime, string? marker, string? identity) =>
        nameMatches && !keptThisTime && identity is not null && marker is not null && marker == identity;

    /// <summary>这次挪开的目录没删掉时说哪句。marked：已经放了记号，下次会再删。rollback：退回做完时说的。</summary>
    internal static string KeptText(string path, bool marked, bool rollback) => (marked, rollback) switch
    {
        (true, false) => $"有些旧文件暂时删不掉，留在 {path}，下次安装时会再试着删掉。",
        (true, true) => $"上次的旧文件暂时删不掉，留在 {path}，下次安装时会再试着删掉。",
        (false, false) => $"有些旧文件无法清理，已保留在 {path}。",
        (false, true) => $"上次的旧文件保留在 {path}。",
    };
}

internal enum RecoverNotice { None, RolledBack, Running, NotRunning, StillPending, RolledBackStopped, Disabled, Busy }

internal enum KeyVerdict { Ok, Repair, Reject }

/// <summary>
/// HKLM\SOFTWARE\PrivateChat 下各项的权限怎么看（ProductRegistry 用）。在这个产品的威胁模型里，只有 SYSTEM、管理员、
/// TrustedInstaller 能改的项不算威胁（普通用户既建不了它、也改不了它）。所以：
/// - Reject：所有者不是这三个之一，或者别的账户有改动类的权限（写值、建子项、删除、改权限、改所有者……）。只读的不算。
///   只对子项生效的 CREATOR OWNER（HKLM\SOFTWARE 默认就有的那条）不算：它只用在那三个账户自己建的子项上。认不出来的 ACE 一律算。
/// - Repair：不是安装程序本来会设的那一份（受保护、只有 SYSTEM 和管理员全权；公开的项再加 Users 只读），比如继承来的默认权限、
///   多出来的只读 ACE（应用容器、Users）、拒绝 ACE。打开它的是 SYSTEM 或提权后的管理员时就地改成本来的那一份。
/// - Ok：就是本来的那一份。
/// </summary>
internal static class RegistryKeyRules
{
    internal const string Users = "S-1-5-32-545";
    internal const string CreatorOwner = "S-1-3-0";
    /// <summary>KEY_ALL_ACCESS、KEY_READ。</summary>
    internal const int KeyAll = 0xF003F, KeyRead = 0x20019;
    /// <summary>只读的那些位：KEY_READ（READ_CONTROL、查询值、列举子项、通知）、SYNCHRONIZE、GENERIC_READ、GENERIC_EXECUTE（注册表上等于读）。</summary>
    private const int ReadOnly = unchecked((int)0xA0120019);

    internal static KeyVerdict Judge(string? owner, IReadOnlyList<FileAce> aces, bool isProtected, bool usersRead)
    {
        if (!SafeDirectoryRules.Trusted(owner)) return KeyVerdict.Reject;
        foreach (var ace in aces)
        {
            if (ace.Sid is null) return KeyVerdict.Reject;
            if (ace.Deny || SafeDirectoryRules.Trusted(ace.Sid) || ace.Sid == CreatorOwner && ace.InheritOnly) continue;
            if ((ace.Mask & ~ReadOnly) != 0) return KeyVerdict.Reject;
        }
        var intended = isProtected
            && aces.All(a => !a.Deny && !a.InheritOnly && (SafeDirectoryRules.Trusted(a.Sid) && a.Mask == KeyAll || usersRead && a.Sid == Users && a.Mask == KeyRead))
            && aces.Any(a => a.Sid == SafeDirectoryRules.System) && aces.Any(a => a.Sid == SafeDirectoryRules.Admins)
            && aces.Any(a => a.Sid == Users) == usersRead;
        return intended ? KeyVerdict.Ok : KeyVerdict.Repair;
    }
}

internal static class InstallerExit
{
    public const int Ok = 0, Failed = 1, Usage = 2, Signature = 3, Cancelled = 4, HandoverFailed = 5,
        ServiceStartFailed = 6, NotElevated = 7, OtherDevice = 8, DirectoryUntrusted = 9, RollbackIncomplete = 10, UnreadablePairing = 11;

    public static string Message(int code) => code switch
    {
        Ok => "操作已完成",
        Usage => "命令参数不对",
        Signature => "发布签名不对，没有安装",
        Cancelled => "已取消",
        HandoverFailed => "没能把设置交给系统服务",
        ServiceStartFailed => "系统服务没能启动",
        NotElevated => "要管理员同意才能继续",
        OtherDevice => "系统服务已经添加为另一台设备",
        UnreadablePairing => "系统服务无法使用这台电脑原来的配对，请检查原有设置",
        DirectoryUntrusted => "数据文件夹被占用或无法安全打开，请稍后再试",
        RollbackIncomplete => "上次安装还没有恢复完成，请重新运行安装或卸载程序",
        _ => "操作没有完成",
    };
}
