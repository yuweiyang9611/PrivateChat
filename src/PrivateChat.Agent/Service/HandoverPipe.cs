using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

internal sealed record HandoverEndpoint(string Name, int Pid)
{
    internal const string Prefix = "PrivateChat.Agent.Handover.";
    internal static HandoverEndpoint? Parse(string? name, string? pid) =>
        name is not null && name.StartsWith(Prefix, StringComparison.Ordinal) && Guid.TryParseExact(name[Prefix.Length..], "N", out _)
        && int.TryParse(pid, out var number) && number > 0 ? new(name, number) : null;

    internal Task<PipeChannel> ConnectAsync(CancellationToken ct) =>
        PipeChannel.ConnectAsync(Name, Pid, TokenImpersonationLevel.Identification, 30_000, ct);
}

// 先占好管道名字，才启动对方。如果启动失败或超时，同时收回等待连接和已经连上的句柄。
internal sealed class HandoverListener : IAsyncDisposable
{
    internal string Name { get; } = HandoverEndpoint.Prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly CancellationTokenSource _stop;
    internal Task<PipeChannel> Connection { get; }

    internal HandoverListener(PipeSecurity security, CancellationToken ct, Task<int?>? expected = null)
    {
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Connection = PipeChannel.ListenForProcessAsync(Name, security, expected ?? Task.FromResult<int?>(null), _stop.Token);
        if (Connection.IsFaulted)
        {
            _stop.Dispose();
            Connection.GetAwaiter().GetResult();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await (await Connection).DisposeAsync(); }
        catch (Exception) when (!Connection.IsCompletedSuccessfully) { }
        finally { _stop.Dispose(); }
    }
}

internal static class HandoverPipe
{
    internal static async Task<HandoverPayload> RequestAsync(PipeChannel channel, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        await channel.SendAsync(new JsonObject { ["cmd"] = "payload", ["id"] = 1 }, deadline.Token);
        var reply = await channel.ReceiveAsync(deadline.Token);
        if (reply?["re"]?.GetValue<int>() != 1 || reply.ContainsKey("error")) throw new HandoverException();
        return HandoverPayload.Parse(reply["payload"]);
    }

    // 依次处理，先收到 payload 请求才能交设置。即使对方紧接着关管道也能读到最后一条结果。
    internal static async Task<HandoverResult> ServeAsync(PipeChannel channel, Func<Task<HandoverPayload>> provide,
        IProgress<string>? progress, CancellationToken ct, Func<string, Guid, Task>? identify = null)
    {
        bool served = false;
        while (await channel.ReceiveAsync(ct) is { } message)
        {
            switch (message["cmd"]?.GetValue<string>())
            {
                case "identify" when identify is not null && !served:
                    await identify(message["pipe"]!.GetValue<string>(), message["transaction"]!.GetValue<Guid>());
                    identify = null;
                    break;
                case "payload" when message["id"]?.GetValue<int>() is { } id:
                    JsonObject reply = new() { ["re"] = id };
                    if (served) reply["error"] = "设置已经取过了";
                    else
                    {
                        served = true;
                        var payload = await provide().WaitAsync(ct);
                        reply["payload"] = PipePeer.With(payload.Validate());
                    }
                    await channel.SendAsync(reply, ct);
                    break;
                case "progress":
                    if (message["text"]?.GetValue<string>() is { } line) progress?.Report(line);
                    break;
                case "result":
                    if (message["code"]?.GetValue<int>() is not { } code || code is < 0 or > InstallerExit.RollbackIncomplete
                        || message["committed"]?.GetValue<bool>() != (code == InstallerExit.Ok) || (!served && code == InstallerExit.Ok))
                        throw new HandoverException();
                    return HandoverResult.FromCode(code, message["deviceId"]?.GetValue<Guid>(), message["serviceRemoved"]?.GetValue<bool>() == true);
                default:
                    throw new HandoverException();
            }
        }
        throw new EndOfStreamException();
    }

    internal static async Task SendResultAsync(PipeChannel channel, HandoverResult result, CancellationToken ct)
    {
        var message = PipePeer.With(result);
        message["cmd"] = "result";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try { await channel.SendAsync(message, deadline.Token); }
        catch (Exception) { AgentLog.Warn("交接结果没能送达"); }
    }
}
