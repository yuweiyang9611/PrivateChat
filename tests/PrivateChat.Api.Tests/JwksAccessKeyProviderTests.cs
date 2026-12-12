using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Infrastructure;

namespace PrivateChat.Api.Tests;

/// <summary>JWKS 缓存 / 后台刷新 / 钥匙轮换的纯单元测试：假 HttpMessageHandler + 假时间。</summary>
public sealed class JwksAccessKeyProviderTests
{
    private const string Team = "https://family.cloudflareaccess.com";
    private const string Aud = "aud-tag-1234";

    private sealed class FakeTime : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan d) => _now += d;
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Func<HttpResponseMessage> Respond { get; set; } = () => throw new HttpRequestException("未设置");
        public Task ResponseReady { get; set; } = Task.CompletedTask;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            await ResponseReady.WaitAsync(ct);
            return Respond();
        }
    }

    private static string B64(byte[] b) => Base64UrlEncoder.Encode(b);

    private static RsaSecurityKey NewKey(string kid) => new(RSA.Create(2048)) { KeyId = kid };

    private static string Jwks(params RsaSecurityKey[] keys)
    {
        var items = keys.Select(k =>
        {
            var p = k.Rsa!.ExportParameters(false);
            return $"{{\"kty\":\"RSA\",\"use\":\"sig\",\"alg\":\"RS256\",\"kid\":\"{k.KeyId}\",\"n\":\"{B64(p.Modulus!)}\",\"e\":\"{B64(p.Exponent!)}\"}}";
        });
        return "{\"keys\":[" + string.Join(",", items) + "]}";
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static (JwksAccessKeyProvider Provider, FakeHandler Handler, FakeTime Time) Make(string initialJwks)
    {
        var handler = new FakeHandler { Respond = () => Ok(initialJwks) };
        var time = new FakeTime();
        var provider = new JwksAccessKeyProvider(
            new HttpClient(handler),
            Options.Create(new CloudflareAccessOptions { TeamDomain = Team, Audience = Aud }),
            NullLogger<JwksAccessKeyProvider>.Instance,
            time);
        return (provider, handler, time);
    }

    private static async Task WaitUntilAsync(Func<bool> cond)
    {
        for (var i = 0; i < 200 && !cond(); i++) await Task.Delay(10);
        Assert.True(cond(), "等待条件超时");
    }

    private static string Sign(RsaSecurityKey key, string email = "mom@example.com", string aud = Aud)
        => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Team,
            Audience = aud,
            Subject = new ClaimsIdentity([new Claim("email", email)]),
            NotBefore = DateTime.UtcNow.AddMinutes(-5),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
        });

    private static CloudflareAccessTokenValidator Validator(IAccessKeyProvider p)
        => new(p, Options.Create(new CloudflareAccessOptions { TeamDomain = Team, Audience = Aud }));

    [Fact]
    public async Task Cold_start_fetches_synchronously_once()
    {
        var (p, h, _) = Make(Jwks(NewKey("k1")));
        var keys = await p.GetKeysAsync();
        Assert.Single(keys);
        Assert.Equal(1, h.Calls);
    }

    [Fact]
    public async Task Cold_start_failure_throws_and_validation_fails()
    {
        var (p, h, _) = Make("");
        h.Respond = () => throw new HttpRequestException("down");
        await Assert.ThrowsAnyAsync<Exception>(() => p.GetKeysAsync());
        var result = await Validator(p).ValidateAsync(Sign(NewKey("k1")));
        Assert.False(result.IsValid);
    }

    [Fact]
    public async Task Within_fresh_window_makes_no_request()
    {
        var (p, h, t) = Make(Jwks(NewKey("k1")));
        await p.GetKeysAsync();
        t.Advance(TimeSpan.FromMinutes(29));
        await p.GetKeysAsync();
        await p.GetKeysAsync();
        await Task.Delay(50);
        Assert.Equal(1, h.Calls);
    }

    [Fact]
    public async Task After_fresh_window_returns_old_keys_and_triggers_exactly_one_background_refresh()
    {
        var (p, h, t) = Make(Jwks(NewKey("k1")));
        await p.GetKeysAsync();
        t.Advance(TimeSpan.FromMinutes(31));
        var nextKeys = Jwks(NewKey("k2"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.ResponseReady = release.Task;
        h.Respond = () => Ok(nextKeys);

        // 明确让刷新保持在途，验证所有读取都能立刻拿到旧钥匙。
        try
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => p.GetKeysAsync())).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.All(results, r => Assert.Equal("k1", r.Single().KeyId));
            await WaitUntilAsync(() => h.Calls >= 2);
            Assert.Equal(2, h.Calls);
        }
        finally { release.TrySetResult(); }

        // 请求发出和新钥匙写入缓存有时间差，只等到缓存真正更新。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while ((await p.GetKeysAsync(timeout.Token)).Single().KeyId != "k2")
            await Task.Delay(10, timeout.Token);
        Assert.Equal(2, h.Calls);
    }

    [Fact]
    public async Task Background_refresh_failure_keeps_old_keys_and_does_not_throw()
    {
        var (p, h, t) = Make(Jwks(NewKey("k1")));
        await p.GetKeysAsync();
        t.Advance(TimeSpan.FromMinutes(31));
        h.Respond = () => throw new HttpRequestException("down");
        var keys = await p.GetKeysAsync();
        Assert.Equal("k1", keys.Single().KeyId);
        await WaitUntilAsync(() => h.Calls >= 2);
        await Task.Delay(50);
        Assert.Equal("k1", (await p.GetKeysAsync()).Single().KeyId);
        // 冷却期内的请求不会再发起拉取
        Assert.Equal(2, h.Calls);
    }

    [Fact]
    public async Task Empty_or_garbage_jwks_does_not_overwrite_old_keys()
    {
        var (p, h, t) = Make(Jwks(NewKey("k1")));
        await p.GetKeysAsync();

        h.Respond = () => Ok("{\"keys\":[]}");
        await Assert.ThrowsAnyAsync<Exception>(() => p.RefreshAsync());
        h.Respond = () => Ok("not json");
        await Assert.ThrowsAnyAsync<Exception>(() => p.RefreshAsync());

        Assert.Equal("k1", (await p.GetKeysAsync()).Single().KeyId);
        t.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal("k1", (await p.GetKeysAsync()).Single().KeyId);
    }

    [Fact]
    public async Task Beyond_24_hours_refreshes_synchronously()
    {
        var (p, h, t) = Make(Jwks(NewKey("k1")));
        await p.GetKeysAsync();
        t.Advance(TimeSpan.FromHours(25));
        h.Respond = () => Ok(Jwks(NewKey("k2")));
        var keys = await p.GetKeysAsync();
        Assert.Equal("k2", keys.Single().KeyId);
        Assert.Equal(2, h.Calls);
    }

    [Fact]
    public async Task Beyond_24_hours_and_refresh_fails_means_validation_fails()
    {
        var key = NewKey("k1");
        var (p, h, t) = Make(Jwks(key));
        var validator = Validator(p);
        Assert.True((await validator.ValidateAsync(Sign(key))).IsValid);

        t.Advance(TimeSpan.FromHours(25));
        h.Respond = () => throw new HttpRequestException("down");
        var result = await validator.ValidateAsync(Sign(key));
        Assert.False(result.IsValid);

        // 刚失败过：不会每个请求都再打一次出站请求
        var calls = h.Calls;
        await validator.ValidateAsync(Sign(key));
        Assert.Equal(calls, h.Calls);
    }

    [Fact]
    public async Task Between_30min_and_24h_with_failing_refresh_still_validates_with_old_keys()
    {
        var key = NewKey("k1");
        var (p, h, t) = Make(Jwks(key));
        var validator = Validator(p);
        await validator.ValidateAsync(Sign(key));
        t.Advance(TimeSpan.FromHours(5));
        h.Respond = () => throw new HttpRequestException("down");
        Assert.True((await validator.ValidateAsync(Sign(key))).IsValid);
    }

    [Fact]
    public async Task Unknown_kid_forces_one_refresh_and_succeeds_after_rotation()
    {
        var oldKey = NewKey("k1");
        var newKey = NewKey("k2");
        var (p, h, _) = Make(Jwks(oldKey));
        var validator = Validator(p);
        Assert.True((await validator.ValidateAsync(Sign(oldKey))).IsValid);

        h.Respond = () => Ok(Jwks(oldKey, newKey));
        var result = await validator.ValidateAsync(Sign(newKey));
        Assert.True(result.IsValid, result.Error);
        Assert.Equal(2, h.Calls);
    }

    [Fact]
    public async Task Unknown_kid_forced_refresh_is_rate_limited()
    {
        var good = NewKey("k1");
        var (p, h, t) = Make(Jwks(good));
        var validator = Validator(p);
        await validator.ValidateAsync(Sign(good));

        var rogue = NewKey("evil");
        for (var i = 0; i < 20; i++) Assert.False((await validator.ValidateAsync(Sign(rogue))).IsValid);
        Assert.Equal(2, h.Calls); // 冷启动 1 次 + 强制刷新 1 次

        // 限流期内，合法令牌不受影响，缓存也没被清
        Assert.True((await validator.ValidateAsync(Sign(good))).IsValid);

        t.Advance(TimeSpan.FromSeconds(61));
        Assert.False((await validator.ValidateAsync(Sign(rogue))).IsValid);
        Assert.Equal(3, h.Calls);
    }

    [Fact]
    public async Task Forced_refresh_with_empty_keyset_keeps_old_keys()
    {
        var good = NewKey("k1");
        var (p, h, _) = Make(Jwks(good));
        var validator = Validator(p);
        await validator.ValidateAsync(Sign(good));

        h.Respond = () => Ok("{\"keys\":[]}");
        Assert.False((await validator.ValidateAsync(Sign(NewKey("k9")))).IsValid);
        Assert.True((await validator.ValidateAsync(Sign(good))).IsValid);
    }

    [Fact]
    public async Task Other_failures_do_not_trigger_refresh()
    {
        var key = NewKey("k1");
        var (p, h, _) = Make(Jwks(key));
        var validator = Validator(p);
        await validator.ValidateAsync(Sign(key));

        Assert.False((await validator.ValidateAsync(Sign(key, aud: "other-app"))).IsValid);
        Assert.False((await validator.ValidateAsync("not.a.jwt")).IsValid);
        // 同 kid 但签名不对
        var forged = Sign(new RsaSecurityKey(RSA.Create(2048)) { KeyId = "k1" });
        Assert.False((await validator.ValidateAsync(forged)).IsValid);
        Assert.Equal(1, h.Calls);
    }
}
