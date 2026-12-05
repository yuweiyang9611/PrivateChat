using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using PrivateChat.Agent.Ui;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

/// <summary>
/// 一次检查的状态。托盘获得字节进度，管理员只收到阶段变化。
/// 自动检查时还交给 <see cref="AutoUpdateDisplay"/>，给电脑前的人弹"正在更新"小窗口（手动检查不给：托盘那边有自己的窗口）。
/// </summary>
internal sealed class UpdateCheckTrace(string source, string currentVersion, Action<AgentUpdateStatusReport>? publish,
    IProgress<UpdateProgress>? display, AutoUpdateDisplay? autoDisplay = null) : IProgress<UpdateProgress>
{
    private readonly Guid _id = Guid.NewGuid();
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly string? _current = UpdateManifest.ParseVersion(currentVersion)?.ToString();
    private string? _lastState;
    private string _stage = "check";
    private string? _target;
    private UpdateProgress? _lastProgress;

    public void Found(string version)
    {
        _target = UpdateManifest.ParseVersion(version)?.ToString();
        autoDisplay?.Found(version);
    }

    public void State(string state)
    {
        if (_lastState == state) return;
        _lastState = state;
        Send(state, null, null);
        autoDisplay?.State(state);
    }

    public void Report(UpdateProgress progress)
    {
        _lastProgress = progress;
        switch (progress.Stage)
        {
            case UpdateStage.CheckingCache:
                _stage = "verify";
                break;
            case UpdateStage.Connecting:
            case UpdateStage.Downloading:
                _stage = "download";
                State("downloading");
                break;
            case UpdateStage.CacheHit:
            case UpdateStage.Verifying:
            case UpdateStage.Verified:
                _stage = "verify";
                State("verifying");
                break;
        }
        display?.Report(progress);
        autoDisplay?.Report(progress);
    }

    public void Installing()
    {
        _stage = "install";
        State("restarting");
        if (_lastProgress is { } p) display?.Report(p with { Stage = UpdateStage.Installing });
        autoDisplay?.Installing();
    }

    public void Failed(Exception ex)
    {
        if (_lastState == "failed") return;
        _lastState = "failed";
        var code = Classify(ex, _stage);
        Send("failed", _stage, code);
        autoDisplay?.Failed(code);
    }

    /// <summary>失败的分类（报给管理员的 errorCode；"正在更新"小窗口也按它说原因，见 <see cref="UpdateDisplayText.FailureReason"/>）。stage：check / download / verify / install。</summary>
    internal static string Classify(Exception ex, string stage)
    {
        if (ex is UpdateIntegrityException) return "integrity";
        if (ex is ReleaseSignatureException) return "signature"; // 服务模式拒装没签名 / 签名不对的版本（2026-11-26 虚拟机里原来报成 unknown）
        if (ex is OperationCanceledException or TimeoutException) return "timeout";
        if (stage == "check" && ex is InvalidDataException) return "invalidManifest";
        if (ex is ServerException { Status: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden }) return "permission";
        if (ex is ServerException) return "server";
        if (ex.GetBaseException() is UnauthorizedAccessException) return "permission";
        if (ex is HttpRequestException or HttpIOException || ex.GetBaseException() is SocketException) return "network";
        if (ex.GetBaseException() is IOException) return "storage";
        if (stage == "install" && ex is Win32Exception or InvalidOperationException) return "launch";
        return "unknown";
    }

    private void Send(string state, string? failureStage, string? errorCode)
    {
        if (_current is not null)
            publish?.Invoke(new(_id, _started, source, _current, _target, state,
                (int)Math.Min(_elapsed.ElapsedMilliseconds, int.MaxValue), failureStage, errorCode));
    }
}
