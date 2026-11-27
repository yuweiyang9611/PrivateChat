using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PrivateChat.Agent.Platform;

internal sealed class FirstRunSource(string path, FileStream file) : IDisposable
{
    internal static FirstRunSource Open(string path) =>
        new(path, new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));

    internal ReleaseSignature.Signed Verify() => ReleaseSignature.Verify(file);
    public void Dispose() => file.Dispose();

    internal bool MatchesPath()
    {
        // 提权用的路径不能绕过这个句柄保护的文件和目录。
        var final = new StringBuilder(32768);
        var handle = file.SafeFileHandle;
        var length = GetFinalPathNameByHandle(handle, final, (uint)final.Capacity, 0);
        if (length == 0 || length >= final.Capacity
            || !string.Equals(final.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase)) return false;
        for (var part = path; part is not null; part = Path.GetDirectoryName(part))
            if ((File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) return false;

        using var fresh = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        const int fileIdInfo = 18;
        var size = (uint)Marshal.SizeOf<FileIdentity>();
        return GetFileInformationByHandleEx(handle, fileIdInfo, out var pinned, size)
            && GetFileInformationByHandleEx(fresh, fileIdInfo, out var resolved, size)
            && pinned == resolved;
    }

    internal static (DriveType Type, bool Substituted) PathDrive(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (root?.StartsWith(@"\\", StringComparison.Ordinal) == true) return (DriveType.Network, false);
            if (root is not { Length: 3 } || root[1] != ':') return (DriveType.Unknown, false);
            var type = new DriveInfo(root).DriveType;
            if (type != DriveType.Fixed) return (type, false);

            // SUBST 指向另一个 DOS 路径；真正的盘符直接指向 Windows 设备。
            var target = new StringBuilder(32768);
            if (QueryDosDevice(root[..2], target, target.Capacity) == 0) return (DriveType.Unknown, false);
            if (!target.ToString().StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return (DriveType.Fixed, true);
            return (DriveType.Fixed, false);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return (DriveType.Unknown, false); }
    }

    internal DriveType VolumeDrive()
    {
        // 文件夹里也能挂载卷；USB 硬盘还可能被 Windows 标为固定磁盘。检查程序所在的实际卷。
        var final = new StringBuilder(32768);
        const uint volumeNameGuid = 1, fileNameOpened = 8;
        var length = GetFinalPathNameByHandle(file.SafeFileHandle, final, (uint)final.Capacity, volumeNameGuid | fileNameOpened);
        if (length == 0 || length >= final.Capacity) return DriveType.Unknown;
        var resolved = final.ToString();
        int end = resolved.IndexOf('}');
        if (!resolved.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || end < 0) return DriveType.Unknown;

        var volumeName = resolved[..(end + 1)];
        var type = (DriveType)GetDriveType(volumeName + "\\");
        if (type != DriveType.Fixed) return type;

        const uint shareReadWrite = 3, openExisting = 3, storageQueryProperty = 0x002D1400;
        using var volume = CreateFile(volumeName, 0, shareReadWrite, 0, openExisting, 0, 0);
        byte[] query = new byte[12]; // STORAGE_PROPERTY_QUERY：StorageDeviceProperty、PropertyStandardQuery。
        byte[] descriptor = new byte[4096];
        const int busTypeOffset = 28, usb = 7;
        if (volume.IsInvalid || !DeviceIoControl(volume, storageQueryProperty, query, query.Length,
            descriptor, descriptor.Length, out var bytes, 0) || bytes < busTypeOffset + sizeof(int)) return DriveType.Unknown;
        return BinaryPrimitives.ReadInt32LittleEndian(descriptor.AsSpan(busTypeOffset)) == usb ? DriveType.Removable : type;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string device, StringBuilder target, int capacity);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong VolumeSerial, ulong FileIdLow, ulong FileIdHigh);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileIdentity identity, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveType(string root);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint mode, uint flags, nint template);

    [DllImport("kernel32.dll")]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, [Out] byte[] output, int outputSize,
        out int bytes, nint overlapped);
}
