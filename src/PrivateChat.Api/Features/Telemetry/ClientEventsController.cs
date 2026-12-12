using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Features.Remote;
using PrivateChat.Api.Infrastructure;

namespace PrivateChat.Api.Features.Telemetry;

/// <summary>
/// 页面事件的上报和查看（<see cref="ClientEventService"/>）。/api/telemetry 不在设备令牌能用的路径里（认证那一步就是 401），
/// 这里照 TelemetryController 的做法再拦一道。
/// </summary>
[ApiController]
[Route("api/telemetry/client-events")]
[Authorize]
public sealed class ClientEventsController(ClientEventService events, ILogger<ClientEventsController> logger) : ControllerBase
{
    /// <summary>请求体上限；一份正常的报告只有几百字节。</summary>
    public const int MaxBodyBytes = 8 * 1024;

    /// <summary>
    /// 登录的人都能报。请求体复用 <see cref="TelemetryBody"/>（要 JSON、格式不对 400），再把上限收到 8 KiB：
    /// 它自己的上限是 64 KB，所以先给请求体套一层限长的流。入库出错回 503（网页会把队列留着下次再发），不回 500。
    /// </summary>
    [HttpPost]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Post(CancellationToken ct)
    {
        if (User.DeviceId() is not null) throw ApiException.Forbidden("设备不能上报页面事件");
        if (Request.ContentLength > MaxBodyBytes) throw TooLarge();
        Request.Body = new LimitedStream(Request.Body, MaxBodyBytes);
        var report = await TelemetryBody.ReadAsync<ClientEventsReport>(Request, ct);
        try
        {
            await events.ReportAsync(User.UserId(), report, DateTimeOffset.UtcNow, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "页面事件：写库失败");
            return StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        return NoContent();
    }

    /// <summary>管理员看最近 days 天（1–90，默认 30）的事件，按最后出现的时间倒序，最多 1000 行。</summary>
    [HttpGet]
    [Authorize(Policy = AuthPolicies.Admin)]
    public Task<List<ClientEventDto>> Get(CancellationToken ct, [FromQuery] int days = ClientEventService.DefaultDays)
    {
        if (User.DeviceId() is not null) throw ApiException.Forbidden("设备不能查看遥测");
        return events.ListAsync(days, DateTimeOffset.UtcNow, ct);
    }

    private static ApiException TooLarge() => new(StatusCodes.Status413PayloadTooLarge, "请求太大", $"页面事件最多 {MaxBodyBytes / 1024} KB");

    /// <summary>读超过 limit 字节就抛 413（分块传、没有 Content-Length 的也数着）。</summary>
    private sealed class LimitedStream(Stream inner, int limit) : Stream
    {
        private long _read;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct);
            _read += n;
            if (_read > limit) throw TooLarge();
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
