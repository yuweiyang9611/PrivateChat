using System.Net;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

/// <summary>
/// 把攒在本地的连接记录（<see cref="ConnectionJournal"/>）报给服务器：连上服务器时报一次，在线期间每 5 分钟再看一次。
/// 服务器收下了就删掉正好送出去的那些；服务器是老版本（404 / 405）就这次运行里不再试；别的失败留着下次再送。
/// 全在后台，出错只写日志（同样的错只写一次），不碍着连接。
/// </summary>
internal sealed class ConnectionLogReporter(ConnectionJournal journal)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    /// <summary>一次最多送几批：本地最多留 300 条，两批就送完了。</summary>
    private const int MaxRounds = 3;

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private ServerInfo? _server;
    private bool _unsupported;
    private string? _lastProblem;

    public void Start(CancellationToken ct) => _ = Task.Run(() => RunAsync(ct), CancellationToken.None);

    /// <summary>长连接连上了（第一次连上、自动重连上）：马上送一次。</summary>
    public void Connected(ServerInfo server)
    {
        lock (_gate) _server = server;
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    public void Disconnected()
    {
        lock (_gate) _server = null;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await _wake.WaitAsync(Interval, ct);
                ServerInfo? server;
                lock (_gate) server = _unsupported ? null : _server;
                if (server is null || journal.Count == 0) continue;
                await SendAsync(server, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AgentLog.Warn($"连接记录的上报停了：{ex.Message}");
        }
    }

    private async Task SendAsync(ServerInfo server, CancellationToken ct)
    {
        try
        {
            using var api = new ServerApi(server);
            for (var round = 0; round < MaxRounds && journal.Pending() is { } batch; round++)
            {
                try
                {
                    if (!await api.PutConnectionLogAsync(new AgentConnectionLogReport(batch.Events), ct))
                    {
                        lock (_gate) _unsupported = true;
                        AgentLog.Info("服务器还不收连接记录（旧版本），这次运行里不再上报");
                        return;
                    }
                    journal.Remove(batch);
                    _lastProblem = null;
                }
                catch (ServerException ex) when (ex.Status == HttpStatusCode.BadRequest)
                {
                    // 服务器说这批不对：留着也只会一直被拒，扔掉
                    journal.Remove(batch);
                    Problem($"服务器不收这批连接记录，已丢弃：{ex.Message}");
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 网络不好、服务器暂时不可用、令牌刚失效：留着，下次连上或者 5 分钟后再送
            Problem($"上报连接记录失败（留着下次再送）：{ex.Message}");
        }
    }

    private void Problem(string message)
    {
        if (message == _lastProblem) return;
        _lastProblem = message;
        AgentLog.Warn(message);
    }
}
