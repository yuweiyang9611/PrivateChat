using PrivateChat.Agent.Realtime;
using PrivateChat.Api.Infrastructure.Realtime;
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
    public void After_a_turn_only_success_reconnects_start_with_turn()
    {
        var retry = new PublisherIceRetry();
        Assert.False(retry.TakeRelayOnly(Servers)); // 第一次照旧先直连
        retry.IceTimedOut(Servers);
        Assert.True(retry.TakeRelayOnly(Servers));
        retry.Connected(relayOnly: true);
        retry.Reset(); // 断了（停了快速线路）
        Assert.True(retry.TakeRelayOnly(Servers)); // 重连直接只走 TURN，不再白等直连超时
        retry.Connected(relayOnly: true);
        Assert.True(retry.TakeRelayOnly(Servers));
    }

    [Fact]
    public void A_direct_success_clears_the_turn_preference()
    {
        var retry = new PublisherIceRetry();
        Assert.True(retry.TakeRelayOnly(Servers, preferRelay: true));
        retry.IceTimedOut(Servers); // 先走 TURN 也超时了：再试一次直连
        Assert.False(retry.TakeRelayOnly(Servers, preferRelay: true));
        retry.Connected(relayOnly: false);
        Assert.False(retry.TakeRelayOnly(Servers));
    }

    [Fact]
    public void Server_hint_starts_with_turn_but_needs_turn_servers()
    {
        RemoteIceServer[] stunOnly = [new(["stun:example.test:3478"])];
        Assert.True(new PublisherIceRetry().TakeRelayOnly(Servers, preferRelay: true));
        Assert.False(new PublisherIceRetry().TakeRelayOnly(stunOnly, preferRelay: true));
        Assert.False(new PublisherIceRetry().TakeRelayOnly(Servers, preferRelay: false));
    }

    [Fact]
    public void Turn_first_then_direct_does_not_flip_back_and_forth_in_one_round()
    {
        var retry = new PublisherIceRetry();
        Assert.True(retry.TakeRelayOnly(Servers, preferRelay: true));
        retry.IceTimedOut(Servers);
        Assert.False(retry.TakeRelayOnly(Servers, preferRelay: true));
        retry.IceTimedOut(Servers);
        Assert.False(retry.TakeRelayOnly(Servers, preferRelay: true));
        retry.Reset(); // 新的一轮：照提示再先走 TURN
        Assert.True(retry.TakeRelayOnly(Servers, preferRelay: true));
    }

    [Fact]
    public void Ice_hint_follows_the_newest_session_with_a_connected_attempt()
    {
        static string Agent(params (string Strategy, string Outcome)[] attempts) => System.Text.Json.JsonSerializer.Serialize(new
        {
            publisherAttempts = attempts.Select((a, i) => new { attempt = i + 1, outcome = a.Outcome, strategy = a.Strategy, totalMs = 1000 }),
        });
        var weak = Agent(("all", "failed"), ("relay", "connected"));
        var good = Agent(("all", "connected"));
        var onlyFailures = Agent(("all", "failed"), ("relay", "failed"));
        Assert.True(Features.Remote.RealtimeIceHint.PreferRelay([weak]));
        Assert.False(Features.Remote.RealtimeIceHint.PreferRelay([good, weak]));
        Assert.True(Features.Remote.RealtimeIceHint.PreferRelay([onlyFailures, "{}", "坏的 JSON", weak, good]));
        Assert.False(Features.Remote.RealtimeIceHint.PreferRelay([]));
        Assert.False(Features.Remote.RealtimeIceHint.PreferRelay([onlyFailures]));
    }

    [Fact]
    public void Direct_attempt_uses_short_gather_budget_and_turn_retry_keeps_full_budget()
    {
        Assert.Equal(800, PublisherIceRetry.GatherTimeoutMs(false));
        Assert.Equal(1000, PublisherIceRetry.GatherWaitMs(false));
        Assert.Equal(PublisherIceRetry.RelayGatherTimeoutMs, PublisherIceRetry.GatherTimeoutMs(true));
        Assert.Equal(PublisherIceRetry.RelayGatherWaitMs, PublisherIceRetry.GatherWaitMs(true));
        Assert.True(PublisherIceRetry.GatherTimeoutMs(false) < PublisherIceRetry.GatherTimeoutMs(true));
        Assert.True(PublisherIceRetry.GatherWaitMs(false) < PublisherIceRetry.GatherWaitMs(true));
        Assert.True(PublisherIceRetry.UseIceUrl("stun:stun.cloudflare.com:3478", relayOnly: false));
        Assert.False(PublisherIceRetry.UseIceUrl("turn:turn.cloudflare.com:3478?transport=udp", relayOnly: false));
        Assert.False(PublisherIceRetry.UseIceUrl("stun:stun.cloudflare.com:3478", relayOnly: true));
        Assert.True(PublisherIceRetry.UseIceUrl("turns:turn.cloudflare.com:443?transport=tcp", relayOnly: true));
        Assert.Equal(TimeSpan.FromSeconds(6), PublisherIceRetry.ConnectTimeout(relayOnly: false, Servers));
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
