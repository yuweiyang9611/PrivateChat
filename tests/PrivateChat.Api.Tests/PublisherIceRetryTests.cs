using PrivateChat.Agent.Realtime;
using PrivateChat.Api.Features.Calls;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

public class PublisherIceRetryTests
{
    private static readonly RemoteIceServer[] Servers =
        [new(["stun:example.test:3478"]), new(["turn:example.test:3478?transport=udp"], "test", "test")];

    [Fact]
    public void Publisher_ice_timeout_uses_an_advertised_turn_relay_for_one_retry()
    {
        var retry = new PublisherIceRetry();
        Assert.False(retry.TakeRelayOnly(Servers));
        retry.IceTimedOut(Servers);
        Assert.True(retry.TakeRelayOnly(Servers));
        retry.IceTimedOut(Servers);
        Assert.False(retry.TakeRelayOnly(Servers));
        retry.IceTimedOut(Servers);
        Assert.False(retry.TakeRelayOnly(Servers));
    }

    [Fact]
    public void Losing_turn_or_changing_peer_does_not_carry_a_relay_only_request_forward()
    {
        RemoteIceServer[] stunOnly = [new(["stun:example.test:3478"])];
        var retry = new PublisherIceRetry();
        retry.IceTimedOut(stunOnly);
        Assert.False(retry.TakeRelayOnly(Servers));
        retry.IceTimedOut(Servers);
        Assert.False(retry.TakeRelayOnly(stunOnly));
        Assert.False(retry.TakeRelayOnly(Servers));
        retry.IceTimedOut(Servers);
        retry.Reset();
        Assert.False(retry.TakeRelayOnly(Servers));
    }

    [Fact]
    public void Direct_attempt_uses_short_gather_budget_and_turn_retry_keeps_full_budget()
    {
        Assert.Equal(PublisherIceRetry.DirectGatherTimeoutMs, PublisherIceRetry.GatherTimeoutMs(false));
        Assert.Equal(PublisherIceRetry.DirectGatherWaitMs, PublisherIceRetry.GatherWaitMs(false));
        Assert.Equal(PublisherIceRetry.RelayGatherTimeoutMs, PublisherIceRetry.GatherTimeoutMs(true));
        Assert.Equal(PublisherIceRetry.RelayGatherWaitMs, PublisherIceRetry.GatherWaitMs(true));
        Assert.True(PublisherIceRetry.GatherTimeoutMs(false) < PublisherIceRetry.GatherTimeoutMs(true));
        Assert.True(PublisherIceRetry.GatherWaitMs(false) < PublisherIceRetry.GatherWaitMs(true));
        Assert.True(PublisherIceRetry.UseIceUrl("stun:stun.cloudflare.com:3478", relayOnly: false));
        Assert.False(PublisherIceRetry.UseIceUrl("turn:turn.cloudflare.com:3478?transport=udp", relayOnly: false));
        Assert.False(PublisherIceRetry.UseIceUrl("stun:stun.cloudflare.com:3478", relayOnly: true));
        Assert.True(PublisherIceRetry.UseIceUrl("turns:turn.cloudflare.com:443?transport=tcp", relayOnly: true));
        Assert.Equal(PublisherIceRetry.DirectConnectTimeout, PublisherIceRetry.ConnectTimeout(relayOnly: false, Servers));
        Assert.Equal(PublisherIceRetry.FullConnectTimeout, PublisherIceRetry.ConnectTimeout(relayOnly: true, Servers));
        Assert.Equal(PublisherIceRetry.FullConnectTimeout, PublisherIceRetry.ConnectTimeout(relayOnly: false, [new(["stun:example.test:3478"])]));
    }

    [Fact]
    public async Task TurnIceCache_reuses_successful_credentials_and_does_not_cache_failures()
    {
        var cache = new TurnIceCache();
        var calls = 0;
        var fallback = () => new List<IceServer> { new([CloudflareRealtimeClient.PublicStun]) };

        // 失败返回 fallback 且不缓存
        var first = await cache.GetOrFetchAsync("k1", TimeSpan.FromMinutes(5), _ => { calls++; return Task.FromResult<List<IceServer>?>(null); }, fallback, CancellationToken.None);
        Assert.Equal([CloudflareRealtimeClient.PublicStun], Assert.Single(first).Urls);
        Assert.Equal(1, calls);

        // 成功后缓存命中，后续不重复调用
        var second = await cache.GetOrFetchAsync("k1", TimeSpan.FromMinutes(5), _ =>
        {
            calls++;
            return Task.FromResult<List<IceServer>?>([new(["turn:turn.example:3478?transport=udp"], "u", "p")]);
        }, fallback, CancellationToken.None);
        var third = await cache.GetOrFetchAsync("k1", TimeSpan.FromMinutes(5), _ =>
        {
            calls++;
            return Task.FromResult<List<IceServer>?>([new(["turn:other:3478?transport=udp"], "u2", "p2")]);
        }, fallback, CancellationToken.None);
        Assert.Equal(2, calls);
        Assert.Equal("u", Assert.Single(second).Username);
        Assert.Equal("u", Assert.Single(third).Username);
    }
}
