using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 安装、卸载、恢复、重新设置、本机上限窗口里出的错：记下完整的异常（日志、应用程序事件日志），给人看的话一律是我们自己写的中文。
/// 框架、COM、Win32 抛出来的原话（"未指定的错误""Cannot write to the registry key."）不直接给人看：它们说不清是哪一步、该怎么办
/// （2026-11-27 虚拟机上安装、卸载都只显示了"未指定的错误"，哪里都查不到原因）。
/// </summary>
internal static class InstallerFailure
{
    internal const string WhereToLook = "详细记录在「事件查看器 → Windows 日志 → 应用程序」里（来源 PrivateChatAgent）。";

    /// <summary>记下来（日志带堆栈、事件日志带上之前攒下的记录），返回给人看的那句话。what：在做什么（"安装""卸载"……）。</summary>
    internal static string Report(string what, Exception ex)
    {
        var text = Describe(ex);
        AgentLog.Error($"{what}出错：{text}", ex);
        try
        {
            var early = AgentLog.FileOpen ? "" : $"{Environment.NewLine}之前的记录：{Environment.NewLine}{AgentLog.EarlyText()}";
            EventLogWriter.Write($"PrivateChat 远程协助{what}没有完成：{text}{Environment.NewLine}{ex}{early}", EventLogWriter.Error);
        }
        catch (Exception) { }
        return $"{text}{Environment.NewLine}{WhereToLook}";
    }

    /// <summary>
    /// 给人看的原因。我们自己抛的（异常在本程序的代码里抛出、话是我们写的）照原话；框架、系统给的按类型换成说得清的话，带上错误码。
    /// </summary>
    internal static string Describe(Exception ex)
    {
        if (ex is AggregateException { InnerExceptions.Count: 1 } aggregate) return Describe(aggregate.InnerExceptions[0]);
        if (Ours(ex)) return ex.Message.TrimEnd('。') + "。";
        return ex switch
        {
            COMException com => $"Windows 的一个系统组件出错了（0x{com.HResult:X8}）。",
            Win32Exception win32 => $"Windows 拒绝了这一步（错误 {win32.NativeErrorCode}）。",
            UnauthorizedAccessException or System.Security.SecurityException => "没有改动这项系统设置的权限：请确认是以管理员身份运行的。",
            FileNotFoundException or DirectoryNotFoundException => "找不到要用的文件或文件夹。",
            IOException io when (io.HResult & 0xffff) is 32 or 33 => "有文件正被别的程序占着，请关掉相关程序或重启电脑后再试。",
            IOException io => $"读写文件或注册表时出错（0x{io.HResult:X8}）。",
            TimeoutException => "等了太久没有回音，请稍后再试。",
            OperationCanceledException => "已取消。",
            _ => $"出了没有预料到的错误（{ex.GetType().Name}）。",
        };
    }

    /// <summary>异常是这个程序自己的代码抛的（话是我们写的）。</summary>
    private static bool Ours(Exception ex)
    {
        static bool IsAgentAssembly(Assembly? assembly) =>
            assembly == typeof(InstallerFailure).Assembly || assembly == typeof(HandoverException).Assembly;

        var type = ex.GetType();
        if (IsAgentAssembly(type.Assembly)) return true; // ProductRegistryException、HandoverException 这些
        // 我们自己 throw new IOException("……") 的：抛出它的方法在本程序里（框架方法抛的，TargetSite 是框架的方法）
        return IsAgentAssembly(ex.TargetSite?.DeclaringType?.Assembly)
            && (type == typeof(IOException) || type == typeof(InvalidOperationException) || type == typeof(InvalidDataException) || type == typeof(TimeoutException));
    }

    /// <summary>
    /// 提权后的各种模式都先装上：WinForms 事件里、后台线程上没接住的异常也记下来、弹个窗，进程不会一声不响地退出。
    /// </summary>
    internal static void InstallLastResort(string what)
    {
        AgentLog.HoldUntilInit();
        try { Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException); }
        catch (InvalidOperationException) { } // 已经有窗口了：照样装下面两个
        Application.ThreadException += (_, e) => Show(what, e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception ex) Show(what, ex); };
    }

    internal static void Show(string what, Exception ex)
    {
        var text = Report(what, ex);
        try { Ui.FrontMessage.Show($"{what}没有完成：{text}", "PrivateChat 远程协助"); }
        catch (Exception) { }
    }
}
