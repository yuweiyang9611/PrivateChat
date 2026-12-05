using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 装成系统服务后托盘里的"检查更新…"：界面进程（登录用户）经管道叫服务（SYSTEM）查一次，服务下载、核对签名、换版本，
/// 把进度发回来、最后回一句结果。两头的消息格式、服务这边同一时间只跑一次、关窗时取消，都在这里（能单独测）。
/// 请求不带任何参数：只是叫服务按平常的规矩查一次（配置的服务器、版本清单、发布签名核对、正在远程时推迟），
/// 界面进程不能指定版本、下载地址或文件。
/// </summary>
internal sealed class ServiceUpdateCheck
{
    /// <summary>界面进程 → 服务：查一次（请求，等回答）。</summary>
    public const string Request = "checkUpdate";
    /// <summary>界面进程 → 服务：人关了窗口，把这次停下（通知）。</summary>
    public const string Cancel = "cancelUpdate";
    /// <summary>服务 → 界面进程：下载进度（通知，按顺序处理）。</summary>
    public const string Progress = "updateProgress";

    /// <summary>
    /// 界面进程等回答最多等多久：几十 MB 的安装包在慢网络上要下很久（卡住不动由下载那边 60 秒判断），进度一直会发过来，
    /// 这里只是兜底。到时间了也叫服务停下。
    /// </summary>
    public static readonly TimeSpan ReplyTimeout = TimeSpan.FromHours(2);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private CancellationTokenSource? _running;

    /// <summary>
    /// 服务这边处理一次请求：check 是 AgentService 的手动检查。正在跑着一次就不再起第二次；没成的（抛异常）回原因，
    /// 由界面进程显示"更新未完成"。返回回复的正文。
    /// </summary>
    public async Task<JsonObject> RunAsync(Func<IProgress<UpdateProgress>, CancellationToken, Task<string>>? check, Action<UpdateProgress> report)
    {
        if (check is null) return Failed("服务还没准备好，请稍后再试。");
        using var cancel = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _running, cancel, null) is not null) return Done("正在检查或安装更新，请稍后再试。");
        try
        {
            return Done(await check(new Reporter(report), cancel.Token));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            AgentLog.Info("托盘上关了检查更新的窗口，这次手动检查停下");
            return Done("已取消检查更新。");
        }
        catch (OperationCanceledException)
        {
            return Failed("服务正在停止，请稍后再试。");
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"托盘上的手动更新没有完成：{ex.Message}");
            return Failed(ex.Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _running, null, cancel);
        }
    }

    /// <summary>界面进程说关了窗口：停下正在跑的这一次（没有就什么都不做）。只停托盘叫的这一次，自动检查不受影响。</summary>
    public void CancelRunning()
    {
        try { Volatile.Read(ref _running)?.Cancel(); }
        catch (ObjectDisposedException) { } // 刚好跑完
    }

    /// <summary>界面进程这边：服务的回答 → 给人看的一句话；没成的抛 <see cref="ServiceUpdateFailedException"/>（窗口显示"更新未完成"和原因）。</summary>
    public static string ReadReply(JsonObject reply)
    {
        if (reply["failure"]?.GetValue<string>() is { } failure) throw new ServiceUpdateFailedException(failure);
        return reply["message"]?.GetValue<string>() ?? throw new InvalidDataException("服务没有说检查的结果");
    }

    /// <summary>进度通知的正文。</summary>
    public static JsonObject ProgressBody(UpdateProgress progress) => new() { ["progress"] = JsonSerializer.SerializeToNode(progress, Json) };

    /// <summary>进度通知 → 进度（格式不对返回 null，不显示就是了）。</summary>
    public static UpdateProgress? ReadProgress(JsonObject message)
    {
        if (message["progress"] is not JsonObject body) return null;
        try { return body.Deserialize<UpdateProgress>(Json); }
        catch (JsonException) { return null; }
    }

    private static JsonObject Done(string message) => new() { ["message"] = message };
    private static JsonObject Failed(string reason) => new() { ["failure"] = reason };

    /// <summary>同步转发：Progress&lt;T&gt; 在服务里（没有同步上下文）会排到线程池上，先后顺序会乱。</summary>
    private sealed class Reporter(Action<UpdateProgress> report) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value)
        {
            try { report(value); }
            catch (Exception) { } // 只是显示，发不出去不影响升级
        }
    }
}

/// <summary>服务那边的手动检查没成（原因是给人看的话）。</summary>
internal sealed class ServiceUpdateFailedException(string message) : Exception(message);
