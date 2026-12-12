using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using PrivateChat.Api.Infrastructure;

namespace PrivateChat.Api.Features.Auth;

/// <summary>提供 Access 签名公钥（JWKS）。生产实现从 {TeamDomain}/cdn-cgi/access/certs 拉取，后台定时刷新，请求路径上基本不等网络。</summary>
public interface IAccessKeyProvider
{
    Task<IReadOnlyCollection<SecurityKey>> GetKeysAsync(CancellationToken ct = default);

    /// <summary>主动拉一次最新公钥（启动预热 / 定时刷新用）。失败抛异常。默认实现什么都不做，给固定公钥的测试替身。</summary>
    Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// 令牌的 kid 不在手里的公钥里（可能是 Cloudflare 轮换了钥匙）时，强制同步刷新一次并返回新钥匙集。
    /// 被限流或刷新失败返回 null，调用方不应重试。默认实现返回 null。
    /// </summary>
    Task<IReadOnlyCollection<SecurityKey>?> RefreshForUnknownKeyAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyCollection<SecurityKey>?>(null);
}

public sealed class JwksAccessKeyProvider(
    HttpClient http,
    IOptions<CloudflareAccessOptions> options,
    ILogger<JwksAccessKeyProvider> logger,
    TimeProvider? timeProvider = null)
    : IAccessKeyProvider
{
    /// <summary>超过这个年龄，请求路径上改为触发后台刷新（请求仍用旧钥匙）。</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(30);
    /// <summary>旧钥匙最多信任这么久；再老就必须同步刷新成功，否则校验失败。</summary>
    public static readonly TimeSpan MaxStale = TimeSpan.FromHours(24);
    /// <summary>未知 kid 触发的强制刷新，两次之间至少隔这么久，防伪造令牌刷出站请求。</summary>
    public static readonly TimeSpan ForcedRefreshInterval = TimeSpan.FromSeconds(60);
    // 刷新失败后的冷却：期间请求路径不再自己发起拉取，避免服务端出站被打满
    private static readonly TimeSpan SyncRetryCooldown = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BackgroundRetryCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WarnInterval = TimeSpan.FromMinutes(5);

    private sealed record Snapshot(IReadOnlyCollection<SecurityKey> Keys, DateTimeOffset FetchedAt);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _gate = new();
    private volatile Snapshot? _snapshot;
    private int _backgroundRunning;
    private DateTimeOffset _lastFailureAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastForcedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastWarnAt = DateTimeOffset.MinValue;

    public async Task<IReadOnlyCollection<SecurityKey>> GetKeysAsync(CancellationToken ct = default)
    {
        var snap = _snapshot;
        if (snap is not null)
        {
            var age = _time.GetUtcNow() - snap.FetchedAt;
            if (age < FreshFor) return snap.Keys;
            if (age < MaxStale)
            {
                StartBackgroundRefresh();
                return snap.Keys;
            }
        }

        // 冷启动或旧钥匙超过上限：只能同步拉
        await _refreshLock.WaitAsync(ct);
        try
        {
            // 排队期间别人可能已经拉好了
            snap = _snapshot;
            if (snap is not null && _time.GetUtcNow() - snap.FetchedAt < FreshFor) return snap.Keys;
            // 刚失败过就别每个请求都再试一遍（每次最多 8 秒）
            if (_time.GetUtcNow() - _lastFailureAt < SyncRetryCooldown)
                throw new InvalidOperationException("Cloudflare Access 公钥暂时拉取失败");
            return (await FetchLockedAsync(ct)).Keys;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _refreshLock.WaitAsync(ct);
        try
        {
            await FetchLockedAsync(ct);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public async Task<IReadOnlyCollection<SecurityKey>?> RefreshForUnknownKeyAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (now - _lastForcedAt < ForcedRefreshInterval) return null;
            _lastForcedAt = now;
        }
        try
        {
            await RefreshAsync(ct);
            return _snapshot?.Keys;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null; // 已在 FetchLockedAsync 里记过日志；旧钥匙保留
        }
    }

    private void StartBackgroundRefresh()
    {
        if (_time.GetUtcNow() - _lastFailureAt < BackgroundRetryCooldown) return;
        if (Interlocked.CompareExchange(ref _backgroundRunning, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                // 失败已记录，旧钥匙保留；这里吞掉以免变成未观察的任务异常
            }
            finally
            {
                Volatile.Write(ref _backgroundRunning, 0);
            }
        });
    }

    /// <summary>调用方必须已持有 _refreshLock。成功才替换缓存；失败（网络、解析、空钥匙集）保留旧钥匙并抛出。</summary>
    private async Task<Snapshot> FetchLockedAsync(CancellationToken ct)
    {
        try
        {
            var url = options.Value.TeamDomain.TrimEnd('/') + "/cdn-cgi/access/certs";
            var json = await http.GetStringAsync(url, ct);
            var keys = new JsonWebKeySet(json).GetSigningKeys().ToList();
            if (keys.Count == 0) throw new InvalidOperationException("JWKS 里没有可用的签名公钥");
            var snap = new Snapshot(keys, _time.GetUtcNow());
            _snapshot = snap;
            _lastFailureAt = DateTimeOffset.MinValue;
            logger.LogInformation("已刷新 Cloudflare Access JWKS，{Count} 个密钥", keys.Count);
            return snap;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var now = _time.GetUtcNow();
            _lastFailureAt = now;
            // 连续失败只每隔几分钟记一次警告，其余降为调试
            if (now - _lastWarnAt >= WarnInterval)
            {
                _lastWarnAt = now;
                logger.LogWarning(ex, "刷新 Cloudflare Access JWKS 失败，继续使用旧公钥（{State}）",
                    _snapshot is null ? "手里没有公钥" : "已有旧公钥");
            }
            else
            {
                logger.LogDebug(ex, "刷新 Cloudflare Access JWKS 失败");
            }
            throw;
        }
    }
}

/// <summary>启动后立刻预热 Access 公钥，之后每 30 分钟刷新，让请求路径永远碰不到刷新。失败按 5 / 15 / 60 秒退避。</summary>
public sealed class AccessKeyRefreshWorker(
    IAccessKeyProvider provider,
    IOptions<CloudflareAccessOptions> options,
    ILogger<AccessKeyRefreshWorker> logger,
    TimeProvider? timeProvider = null) : BackgroundService
{
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)];
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                await provider.RefreshAsync(stoppingToken);
                failures = 0;
                delay = JwksAccessKeyProvider.FreshFor;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                delay = Backoff[Math.Min(failures, Backoff.Length - 1)];
                failures++;
                logger.LogDebug(ex, "预热 / 定时刷新 Access 公钥失败，{Delay} 秒后重试", delay.TotalSeconds);
            }
            try
            {
                await Task.Delay(delay, _time, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}

public sealed record AccessTokenResult(bool IsValid, string? Email, string? Error)
{
    public static AccessTokenResult Fail(string error) => new(false, null, error);
}

/// <summary>校验 Cf-Access-Jwt-Assertion：签名（JWKS）、iss = 团队域名、aud = 应用 AUD、未过期。</summary>
public sealed class CloudflareAccessTokenValidator(IAccessKeyProvider keys, IOptions<CloudflareAccessOptions> options)
{
    private readonly JsonWebTokenHandler _handler = new();

    public async Task<AccessTokenResult> ValidateAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return AccessTokenResult.Fail("令牌为空");
        var opt = options.Value;
        if (!opt.Enabled) return AccessTokenResult.Fail("未配置 CloudflareAccess");

        IReadOnlyCollection<SecurityKey> signingKeys;
        try
        {
            signingKeys = await keys.GetKeysAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // 拿不到公钥（冷启动或旧钥匙超过 24 小时又刷新失败）一律当校验失败，不放行
            return AccessTokenResult.Fail("无法获取 Access 签名公钥");
        }

        var result = await ValidateWithAsync(token, opt, signingKeys);
        // 只有"令牌的 kid 不在手里的公钥里"才可能是钥匙轮换，才值得强制刷新一次（提供方会限流）；
        // 过期、受众不对、签名不对都不触发，伪造令牌无法借此放大对外请求
        if (!result.IsValid && HasUnknownKid(token, signingKeys))
        {
            IReadOnlyCollection<SecurityKey>? fresh = null;
            try
            {
                fresh = await keys.RefreshForUnknownKeyAsync(ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
            }
            if (fresh is { Count: > 0 }) result = await ValidateWithAsync(token, opt, fresh);
        }
        if (!result.IsValid) return AccessTokenResult.Fail(result.Exception?.Message ?? "令牌无效");

        var email = result.Claims.TryGetValue("email", out var e) ? e?.ToString() : null;
        // 服务令牌（Agent）没有 email，只有 common_name；由设备令牌层再识别用户
        if (string.IsNullOrWhiteSpace(email))
        {
            var cn = result.Claims.TryGetValue("common_name", out var c) ? c?.ToString() : null;
            return string.IsNullOrWhiteSpace(cn)
                ? AccessTokenResult.Fail("令牌缺少 email")
                : new AccessTokenResult(true, null, null);
        }
        return new AccessTokenResult(true, email.ToLowerInvariant(), null);
    }

    private Task<TokenValidationResult> ValidateWithAsync(string token, CloudflareAccessOptions opt, IReadOnlyCollection<SecurityKey> signingKeys)
        => _handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = opt.TeamDomain.TrimEnd('/'),
            ValidateAudience = true,
            ValidAudience = opt.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = signingKeys,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
        });

    private static bool HasUnknownKid(string token, IReadOnlyCollection<SecurityKey> signingKeys)
    {
        try
        {
            var kid = new JsonWebToken(token).Kid;
            return !string.IsNullOrEmpty(kid) && !signingKeys.Any(k => k.KeyId == kid);
        }
        catch (Exception)
        {
            return false; // 解析不了的令牌不触发刷新
        }
    }
}