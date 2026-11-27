using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace PrivateChat.Agent.Service;

/// <summary>HKLM\SOFTWARE\PrivateChat 下这个产品用的几项。</summary>
internal enum ProductKey
{
    /// <summary>SOFTWARE\PrivateChat 本身（普通用户只读）。</summary>
    Root,
    /// <summary>InstallRecovery：恢复记录、归属账户、交接许可（只有 SYSTEM 和管理员能读）。</summary>
    Recovery,
    /// <summary>InstallState：事务号和结果（普通用户只读，按用户运行的托盘要看）。</summary>
    State,
    /// <summary>Agent：本机上限（普通用户只读）。</summary>
    Agent,
}

/// <summary>这一项的权限让别的账户也能改（或者所有者不对），不能用它。</summary>
internal sealed class ProductRegistryException(string message) : IOException(message);

/// <summary>
/// HKLM\SOFTWARE\PrivateChat 下所有的项都从这里建、从这里开（别的地方不直接用 Registry.LocalMachine 碰它们）。
/// 每次打开都按 <see cref="RegistryKeyRules"/> 看一遍父项和这一项：
/// - 只是权限不是本来的那一份（比如 HKLM\SOFTWARE 继承来的默认权限：一个只对子项生效的 CREATOR OWNER、Users 只读）：
///   开它的是 SYSTEM 或提权后的管理员就当场改成本来的那一份接着用；普通用户只读着用（它改不了，也不是威胁）。
///   恢复记录那一项要先改好、普通用户读不到了，才往里写东西。
/// - 别的账户能改、所有者不对：抛 <see cref="ProductRegistryException"/>。安装、卸载程序（管理员要它做的）先用 <see cref="ResetUnsafe"/>
///   把这样的项删掉重建；服务开机时记下来、不用安装记录接着跑（AgentServiceHost）。
/// 新建的项一开始就带着本来的那一份权限（已经有的项 CreateSubKey 会忽略传进去的权限，所以建完照样再看一遍）。
/// </summary>
internal static class ProductRegistry
{
    internal const string RootPath = @"SOFTWARE\PrivateChat";
    private const string Owners = "(A;CI;KA;;;SY)(A;CI;KA;;;BA)";
    private const string UsersRead = "(A;CI;KR;;;BU)";

    internal static string PathOf(ProductKey kind) => kind switch
    {
        ProductKey.Root => RootPath,
        ProductKey.Recovery => RootPath + @"\InstallRecovery",
        ProductKey.State => RootPath + @"\InstallState",
        _ => RootPath + @"\Agent",
    };

    internal static string Describe(ProductKey kind) => @"HKLM\" + PathOf(kind);

    private static bool UsersMayRead(ProductKey kind) => kind != ProductKey.Recovery;

    private static string Dacl(ProductKey kind) => "D:P" + Owners + (UsersMayRead(kind) ? UsersRead : "");

    private static RegistrySecurity Intended(ProductKey kind, bool withOwner)
    {
        var security = new RegistrySecurity();
        if (withOwner) security.SetSecurityDescriptorSddlForm("O:BAG:BA" + Dacl(kind));
        else security.SetSecurityDescriptorSddlForm(Dacl(kind), AccessControlSections.Access);
        return security;
    }

    private static readonly Lazy<bool> CanRepairLazy = new(Platform.Elevation.IsElevatedAdministratorOrSystem);

    /// <summary>这个进程是 SYSTEM 或提权后的管理员（能改这些项的权限）。</summary>
    private static bool CanRepair => CanRepairLazy.Value;

    /// <summary>打开来读；没有这一项（或者父项）就是 null。</summary>
    internal static RegistryKey? OpenRead(ProductKey kind) => Open(kind, create: false, writable: false);

    /// <summary>打开来写，没有就建（父项一起建）。</summary>
    internal static RegistryKey OpenWritable(ProductKey kind) => Open(kind, create: true, writable: true)!;

    /// <summary>打开来写，没有就算了（删值用：不为了删一个值去建一项）。</summary>
    internal static RegistryKey? OpenExisting(ProductKey kind) => Open(kind, create: false, writable: true);

    private static RegistryKey? Open(ProductKey kind, bool create, bool writable)
    {
        if (kind != ProductKey.Root)
            using (var root = Open(ProductKey.Root, create, writable: false))
                if (root is null) return null;
        var path = PathOf(kind);
        var key = OpenKey(kind, writable);
        if (key is null && create)
        {
            Registry.LocalMachine.CreateSubKey(path, RegistryKeyPermissionCheck.ReadWriteSubTree, Intended(kind, withOwner: true)).Dispose();
            key = OpenKey(kind, writable);
        }
        if (key is null) return null;
        try
        {
            if (Check(key, kind, writable)) return key;
            key.Dispose();
            return null;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 按需要的权限打开（能改权限的进程顺便要 WRITE_DAC，好当场改好）。权限不够打不开：只读着再开一次看看是怎么回事，还打不开就是不能用。
    /// </summary>
    private static RegistryKey? OpenKey(ProductKey kind, bool writable)
    {
        var path = PathOf(kind);
        // 要当场改权限的话 .NET 只认按"可写"打开的项（不然 SetAccessControl 抛"Cannot write to the registry key."，2026-11-27 虚拟机上卸载就是这样失败的），
        // 不管实际要了什么权限；所以能改权限的进程一律按可写打开
        var check = writable || CanRepair ? RegistryKeyPermissionCheck.ReadWriteSubTree : RegistryKeyPermissionCheck.ReadSubTree;
        var rights = RegistryRights.ReadKey | (writable ? RegistryRights.WriteKey : 0);
        try { return Registry.LocalMachine.OpenSubKey(path, check, rights | (CanRepair ? RegistryRights.ChangePermissions : 0)); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { }
        // 读的是恢复记录、而且是普通用户：本来就该打不开，当作没有
        if (!CanRepair && !UsersMayRead(kind) && !writable) return null;
        RegistryKey? readOnly;
        try { readOnly = Registry.LocalMachine.OpenSubKey(path, RegistryKeyPermissionCheck.ReadSubTree, RegistryRights.ReadKey); }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException) { throw Unsafe(kind); }
        using (readOnly)
        {
            if (readOnly is null) return null;
            // 管理员都要不到这些权限：多半是被人改过权限，按不能用算（Judge 也会说 Reject）；真的只是缺个权限也一样不能用
            throw Unsafe(kind);
        }
    }

    /// <summary>能用就是 true；普通用户碰上普通用户本来不该读到的恢复记录是 false（当作没有）；不能用就抛。</summary>
    private static bool Check(RegistryKey key, ProductKey kind, bool writable)
    {
        switch (Judge(key, kind))
        {
            case KeyVerdict.Ok:
                return true;
            case KeyVerdict.Reject:
                throw Unsafe(kind);
        }
        if (!CanRepair)
        {
            // 普通用户：公开的项只读着用（它改不了，也不是威胁）；恢复记录不归它看；要写的一定是 SYSTEM 或管理员
            if (writable) throw Unsafe(kind);
            return UsersMayRead(kind);
        }
        key.SetAccessControl(Intended(kind, withOwner: false));
        key.Flush();
        if (Judge(key, kind) != KeyVerdict.Ok) throw Unsafe(kind);
        AgentLog.Info($"{Describe(kind)} 的权限不是安装程序设的那一份（多半是继承来的默认权限），已经改好");
        return true;
    }

    private static KeyVerdict Judge(RegistryKey key, ProductKey kind)
    {
        var security = key.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.DiscretionaryAcl is null) return KeyVerdict.Reject; // 空 DACL = 谁都能改
        var aces = descriptor.DiscretionaryAcl.Cast<GenericAce>().Select(a => a is CommonAce ace && ace.AceType is AceType.AccessAllowed or AceType.AccessDenied
            ? new FileAce(ace.SecurityIdentifier.Value, ace.AceType == AceType.AccessDenied, ace.AccessMask, (ace.AceFlags & AceFlags.InheritOnly) != 0)
            : default).ToArray();
        return RegistryKeyRules.Judge(descriptor.Owner?.Value, aces,
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) != 0, UsersMayRead(kind));
    }

    private static ProductRegistryException Unsafe(ProductKey kind) => new(
        $"注册表里的 {Describe(kind)} 被改成了别的账户也能修改，不能用来记安装信息。重新运行一次安装程序或卸载程序会把它删掉重建。");

    /// <summary>
    /// 安装、卸载程序（提权后的管理员要它做的）开始时调：每一项都打开看一遍（权限不对的顺手改好）；别的账户能改的删掉（父项不对就整个删掉），
    /// 之后按需要重建。删不掉时抛出的话里写着管理员下一步怎么做。
    /// </summary>
    internal static void ResetUnsafe(Action<string> progress)
    {
        foreach (var kind in new[] { ProductKey.Root, ProductKey.Recovery, ProductKey.State, ProductKey.Agent })
        {
            try
            {
                using var key = OpenRead(kind);
                if (key is null && kind == ProductKey.Root) return;
            }
            catch (ProductRegistryException)
            {
                var path = PathOf(kind);
                AgentLog.Warn($"{Describe(kind)} 的权限让别的账户也能修改，删掉重建");
                try { Registry.LocalMachine.DeleteSubKeyTree(path, throwOnMissingSubKey: false); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                {
                    throw new ProductRegistryException($"注册表里的 {Describe(kind)} 被改成了别的账户也能修改，而且删不掉（{ex.Message}）。" +
                        $"请以管理员身份打开命令提示符，运行 reg delete \"{Describe(kind)}\" /f，再重新运行；还是删不掉的话，" +
                        "先在注册表编辑器里把这一项的所有者改成 Administrators。");
                }
                progress(kind == ProductKey.Root
                    ? $"注册表里的 {Describe(kind)} 被改成了别的账户也能修改，已经删掉重建（里面的安装记录不能用了）。"
                    : $"注册表里的 {Describe(kind)} 被改成了别的账户也能修改，已经删掉重建。");
                if (kind == ProductKey.Root) return;
            }
        }
    }

    /// <summary>删掉一项（连同子项）；没有就算了。</summary>
    internal static void Delete(ProductKey kind) => Registry.LocalMachine.DeleteSubKeyTree(PathOf(kind), throwOnMissingSubKey: false);

    /// <summary>父项下什么都没有了就删掉它（卸载、退回用）。</summary>
    internal static void DeleteRootIfEmpty()
    {
        using (var root = Registry.LocalMachine.OpenSubKey(RootPath))
            if (root is null || root.SubKeyCount > 0 || root.ValueCount > 0) return;
        Registry.LocalMachine.DeleteSubKey(RootPath, throwOnMissingSubKey: false);
    }
}
