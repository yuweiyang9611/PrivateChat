using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 装成系统服务后的路径和名字。程序在 Program Files（普通用户只能读），数据在 ProgramData 下的固定目录（只有 SYSTEM 和管理员能动，见 Installer）。
/// </summary>
internal static class ServicePaths
{
    public const string ServiceName = "PrivateChatAgent";

    public static string ProgramDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PrivateChat", "Agent");
    public static string ProgramExe => Path.Combine(ProgramDir, "PrivateChat.Agent.exe");
    internal static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PrivateChat");
    public static string DataDir => Path.Combine(Root, "Agent");
    public static string LogDir => Path.Combine(DataDir, "logs");
    /// <summary>单文件程序解压原生库的地方（DOTNET_BUNDLE_EXTRACT_BASE_DIR）：SYSTEM 进程别解压到普通用户能写的临时目录里。</summary>
    public static string RuntimeDir => Path.Combine(DataDir, "runtime");

    /// <summary>新服务起来了：--apply-update 等的就是它（见 <see cref="ServiceUpdate"/>）。</summary>
    public const string ReadyEvent = @"Global\PrivateChat.Agent.ServiceReady";

    /// <summary>SYSTEM 子进程（工作进程、探测）的环境变量：使用服务登记的解压目录。</summary>
    public static IReadOnlyDictionary<string, string?> SystemChildEnvironment() => new Dictionary<string, string?>
    {
        ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = SessionLauncher.CurrentUserOnly ? Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR") : RuntimeDir,
    };
}
