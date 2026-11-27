using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;

namespace PrivateChat.Agent.Service;

internal sealed class DirectoryUntrustedException(Exception? cause = null, bool inUse = false)
    : IOException(inUse || cause is Win32Exception { NativeErrorCode: 32 or 33 }
        ? "有程序正开着远程协助的数据目录，请关掉后再试。"
        : InstallerExit.Message(InstallerExit.DirectoryUntrusted), cause);

/// <summary>旧树只通过已打开的目录句柄逐层访问。新树由安装程序自己创建，整棵改名就位。</summary>
internal static class SafeDirectory
{
    private const uint ReadAccess = 0x120089, Delete = 0x10000;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private const int FileNotFound = 2, PathNotFound = 3;

    internal static unsafe void Create(string path, bool programFolder = false)
    {
        var sd = new RawSecurityDescriptor("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)" + (programFolder ? "(A;OICI;FRFX;;;BU)" : ""));
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        fixed (byte* descriptor = bytes)
        {
            var attrs = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = (nint)descriptor };
            if (!CreateDirectoryW(path, ref attrs)) throw new DirectoryUntrustedException(Error());
        }
    }

    internal static string? Park(string path, string? beside = null, string? destination = null)
    {
        var aside = destination ?? $"{beside ?? path}.{Guid.NewGuid():N}.untrusted";
        if (MoveFileExW(path, aside, 8)) return aside;
        var error = Error();
        if (error.NativeErrorCode == FileNotFound) return null;
        if (beside is not null) throw new IOException($"Program Files 里的旧程序目录挪不开：{error.Message}", error);
        throw new DirectoryUntrustedException(error);
    }

    // 所有者必须在创建调用里给出。默认所有者为个人 SID 时，事后再改会留下一个可预先打开的 WRITE_DAC 句柄。
    // 数据文件不提供 DACL，从刚建的私有目录继承。程序副本另给用户读取和执行权限。
    internal const string ProgramFileSecurity = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)";
    internal const string LogFileSecurity = "O:BAG:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)";

    internal static unsafe FileStream CreateFile(string path, string security = "O:BAG:BA")
    {
        var sd = new RawSecurityDescriptor(security);
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        fixed (byte* descriptor = bytes)
        {
            var attrs = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = (nint)descriptor };
            var handle = CreateFileW(path, 0x40000000, FileShare.Read, (nint)(&attrs), FileMode.CreateNew, 0x80, 0);
            if (!handle.IsInvalid) return new FileStream(handle, FileAccess.Write);
            var error = Error();
            handle.Dispose();
            throw error;
        }
    }

    // Program Files 的顶层不能由普通用户占名。内核在进程退出时释放锁并删除文件。
    internal static unsafe SafeFileHandle TransactionLock(Guid id, bool wait = true)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), $"PrivateChat.{id:N}.lock");
        var sd = new RawSecurityDescriptor(LogFileSecurity);
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        fixed (byte* descriptor = bytes)
        {
            var attrs = new SecurityAttributes { Length = sizeof(SecurityAttributes), Descriptor = (nint)descriptor };
            while (true)
            {
                var handle = CreateFileW(path, 0xc0010000, FileShare.None, (nint)(&attrs), FileMode.OpenOrCreate,
                    0x04000100 | OpenReparsePoint, 0); // FILE_FLAG_DELETE_ON_CLOSE | FILE_ATTRIBUTE_TEMPORARY
                if (!handle.IsInvalid) return handle;
                var error = Error();
                handle.Dispose();
                if (!wait && error.NativeErrorCode is 32 or 303) throw new IOException("另一个安装或卸载程序正在运行，请稍后再试。");
                if (error.NativeErrorCode is not (32 or 303)) throw error;
                Thread.Sleep(100);
            }
        }
    }

    internal static void Replace(string staged, string path)
    {
        if (!MoveFileExW(staged, path, 1 | 8)) throw new IOException("没能保存文件。", Error());
    }

    internal static void Publish(string staged, string path)
    {
        if (!MoveFileExW(staged, path, 8)) throw new DirectoryUntrustedException(Error());
    }

    internal static void PublishOriginal(SafeFileHandle original, string path)
    {
        // FILE_RENAME_INFO 的文件名跟在长度后，按原生指针宽度对齐。
        var name = System.Text.Encoding.Unicode.GetBytes(path);
        var offset = 2 * IntPtr.Size;
        var buffer = new byte[offset + sizeof(int) + name.Length + IntPtr.Size];
        BitConverter.GetBytes(name.Length).CopyTo(buffer, offset);
        name.CopyTo(buffer, offset + sizeof(int));
        if (!SetFileInformationByHandle(original, 3, buffer, buffer.Length)) throw new DirectoryUntrustedException(Error());
    }

    internal static SafeFileHandle OpenRoot(string path, bool deleting = false)
    {
        var handle = CreateFileW(path, ReadAccess | (deleting ? Delete : 0), FileShare.Read, 0, FileMode.Open, BackupSemantics | OpenReparsePoint, 0);
        if (!handle.IsInvalid) return handle;
        var error = Error();
        handle.Dispose();
        throw error;
    }

    // RootDirectory 指向查过的那一个对象。单个名字、OBJ_DONT_REPARSE 和 FILE_OPEN_REPARSE_POINT
    // 保证旧目录即便还留着能改属性或权限的句柄，也不能引导下一次打开去别的树。
    internal static unsafe SafeFileHandle? OpenChild(SafeFileHandle parent, string name, bool deleting = false)
    {
        if (name is "" or "." or ".." || name.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            throw new InvalidDataException("目录项的名字不对");
        fixed (char* chars = name)
        {
            var length = checked((ushort)(name.Length * 2));
            var unicode = new UnicodeString { Length = length, MaximumLength = length, Buffer = (nint)chars };
            var attrs = new ObjectAttributes
            {
                Length = sizeof(ObjectAttributes), Root = parent.DangerousGetHandle(), Name = (nint)(&unicode),
                Attributes = 0x40 | 0x1000, // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
            };
            var status = NtCreateFile(out var handle, ReadAccess | (deleting ? Delete : 0), ref attrs, out _, 0, 0,
                FileShare.Read, 1, OpenReparsePoint | 0x20, 0, 0); // FILE_OPEN, FILE_SYNCHRONOUS_IO_NONALERT
            GC.KeepAlive(parent);
            if (status >= 0) return handle;
            handle.Dispose();
            var error = RtlNtStatusToDosError(status);
            if (error is FileNotFound or PathNotFound) return null;
            throw new Win32Exception(error);
        }
    }

    internal static void Verify(string path)
    {
        try
        {
            using var handle = OpenRoot(path);
            if (Verdict(handle) != DirectoryVerdict.Ok) throw new DirectoryUntrustedException();
        }
        catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException || ex is IOException and not DirectoryUntrustedException)
        {
            throw new DirectoryUntrustedException(ex);
        }
    }

    internal static DirectoryVerdict Verdict(SafeFileHandle handle)
    {
        var flags = File.GetAttributes(handle);
        if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return DirectoryVerdict.MoveAside;
        var sd = Security(handle);
        var aces = sd.DiscretionaryAcl?.Cast<GenericAce>().Select(a => a is CommonAce ace
            ? new DirectoryAce(ace.SecurityIdentifier.Value, ace.AceType == AceType.AccessAllowed,
                ace.AccessMask == (int)FileSystemRights.FullControl, ace.AceFlags == (AceFlags.ContainerInherit | AceFlags.ObjectInherit))
            : default).ToArray() ?? [];
        return SafeDirectoryRules.Verdict(sd.Owner?.Value, false, sd.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected), aces);
    }

    internal static bool? ProgramDirectory(string path)
    {
        try
        {
            using var handle = OpenRoot(path);
            if ((File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return false;
            var sd = Security(handle);
            return SafeDirectoryRules.ProgramAccess(sd.Owner?.Value, Access(sd));
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is FileNotFound or PathNotFound) { return null; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5) { return false; }
    }

    internal static string? ReadRecord(SafeFileHandle directory, string name)
    {
        using var handle = OpenChild(directory, name);
        if (handle is null) return null;
        if (!GetFileInformationByHandle(handle, out var info)) throw Error();
        var sd = Security(handle);
        var regular = (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        if (!SafeDirectoryRules.CarryFile(name, regular, info.Links, sd.Owner?.Value, Access(sd)))
            throw new InvalidDataException("旧文件的所有者、权限或链接不符合要求");
        using var file = new FileStream(handle, FileAccess.Read);
        if (file.Length > (name == "pending-update-status.json" ? 4096 : 1024 * 1024)) throw new InvalidDataException("旧记录太大");
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    internal static string Identity(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw Error();
        return $"{info.Volume:X8}-{info.IndexHi:X8}{info.IndexLo:X8}";
    }

    internal static string? Identity(string path)
    {
        try { using var root = OpenRoot(path); return Identity(root); }
        catch (Win32Exception ex) when (ex.NativeErrorCode is FileNotFound or PathNotFound or 5) { return null; }
    }

    internal static void RestoreProgramAccess(string path, string expected)
    {
        const uint writeDacl = 0x40000;
        var descriptor = new RawSecurityDescriptor(ProgramFileSecurity);
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        using var handle = CreateFileW(path, ReadAccess | writeDacl, FileShare.Read, 0, FileMode.Open, OpenReparsePoint, 0);
        if (handle.IsInvalid) throw Error();
        if (Identity(handle) != expected || File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint))
            throw new DirectoryUntrustedException();
        if (!SetKernelObjectSecurity(handle, 0x80000004, bytes)) throw Error();
    }

    internal static bool CanRemove(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw Error();
        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 || info.Links > 1) return false;
        var sd = Security(handle);
        return SafeDirectoryRules.SafeAccess(sd.Owner?.Value, Access(sd));
    }

    private static FileAce[]? Access(RawSecurityDescriptor sd) => sd.DiscretionaryAcl?.Cast<GenericAce>().Select(a =>
        a is CommonAce ace && ace.AceType is AceType.AccessAllowed or AceType.AccessDenied
            ? new FileAce(ace.SecurityIdentifier.Value, ace.AceType == AceType.AccessDenied, ace.AccessMask, ace.AceFlags.HasFlag(AceFlags.InheritOnly))
            : default).ToArray();

    // 句柄在核对、列举和删除时都不共享删除。绝不重新按路径打开枚举出来的子树。
    internal static IEnumerable<string> Names(SafeFileHandle directory)
    {
        var buffer = new byte[16 * 1024];
        var count = 0;
        while (GetFileInformationByHandleEx(directory, 14, buffer, buffer.Length)) // FileFullDirectoryInfo
        {
            for (var offset = 0; ; )
            {
                var length = BitConverter.ToInt32(buffer, offset + 60);
                var name = System.Text.Encoding.Unicode.GetString(buffer, offset + 68, length);
                if (++count > 16384) throw new InvalidDataException("旧目录里的文件太多");
                if (name is not ("." or "..")) yield return name;
                var next = BitConverter.ToInt32(buffer, offset);
                if (next == 0) break;
                offset += next;
            }
        }
        var error = Error();
        if (error.NativeErrorCode != 18) throw error; // ERROR_NO_MORE_FILES
    }

    internal static void Remove(SafeFileHandle handle)
    {
        byte delete = 1;
        if (!SetFileInformationByHandle(handle, 4, ref delete, 1)) throw Error(); // FileDispositionInfo
    }

    private static RawSecurityDescriptor Security(SafeFileHandle handle)
    {
        const uint ownerAndDacl = 5;
        GetKernelObjectSecurity(handle, ownerAndDacl, null, 0, out var needed);
        if (needed == 0) throw Error();
        var buffer = new byte[needed];
        if (!GetKernelObjectSecurity(handle, ownerAndDacl, buffer, needed, out _)) throw Error();
        return new RawSecurityDescriptor(buffer, 0);
    }

    private static Win32Exception Error() => new(Marshal.GetLastPInvokeError());

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public nint Descriptor; public int InheritHandle; }
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public nint Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes { public int Length; public nint Root, Name; public uint Attributes; public nint Security, Quality; }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatus { public nint Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public FileAttributes Attributes;
        public uint CreatedLo, CreatedHi, AccessLo, AccessHi, WrittenLo, WrittenHi, Volume, SizeHi, SizeLo, Links, IndexHi, IndexLo;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool MoveFileExW(string source, string destination, uint flags);
    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes, out IoStatus io, nint allocation,
        uint fileAttributes, FileShare share, uint disposition, uint options, nint ea, uint eaLength);
    [DllImport("ntdll.dll")] private static extern int RtlNtStatusToDosError(int status);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, [Out] byte[] info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] info, int size);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint info, byte[] descriptor);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, uint info, [Out] byte[]? descriptor, uint size, out uint needed);
}
