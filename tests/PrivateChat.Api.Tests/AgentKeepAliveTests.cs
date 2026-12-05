using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PrivateChat.Api.Features.Chat;
using PrivateChat.Api.Features.Remote;
using PrivateChat.Api.Tests.Integration;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 被控端的长连接等 90 秒才算断（<see cref="AgentKeepAlive"/>）：/hubs/agent 的 ClientTimeoutInterval，
/// /hubs/agent、/ws/remote/{会话}/agent 两条 WebSocket 等 Pong 的时间；网页的（/hubs/chat、/ws/remote/{会话}/controller）照旧 30 秒。
/// </summary>
public class AgentKeepAliveTests
{
    [Theory]
    [InlineData("/hubs/agent", true)]
    [InlineData("/hubs/agent/negotiate", true)]
    [InlineData("/HUBS/Agent", true)]
    [InlineData("/ws/remote/0f8fad5b-d9cb-469f-a165-70867728950e/agent", true)]
    [InlineData("/ws/remote/0f8fad5b-d9cb-469f-a165-70867728950e/agent/", true)]
    [InlineData("/ws/remote/0f8fad5b-d9cb-469f-a165-70867728950e/controller", false)]
    [InlineData("/ws/remote/0f8fad5b-d9cb-469f-a165-70867728950e/Agent", false)] // 中继只认小写的 agent，别的会 404
    [InlineData("/ws/remote/agent", false)]
    [InlineData("/ws/remote/x/y/agent", false)]
    [InlineData("/hubs/chat", false)]
    [InlineData("/hubs/agents", false)]
    [InlineData("/api/remote/agent/connection-log", false)]
    [InlineData("/", false)]
    public void Agent_paths_are_the_hub_and_the_agent_side_of_the_relay(string path, bool agent)
    {
        Assert.Equal(agent, AgentKeepAlive.IsAgentPath(new PathString(path)));
    }

    [Fact]
    public void Agent_websockets_wait_90_seconds_for_a_pong_and_browsers_30()
    {
        var agent = AgentKeepAlive.WebSocketOptionsFor(agent: true);
        var browser = AgentKeepAlive.WebSocketOptionsFor(agent: false);
        Assert.Equal(TimeSpan.FromSeconds(15), agent.KeepAliveInterval);
        Assert.Equal(TimeSpan.FromSeconds(90), agent.KeepAliveTimeout);
        Assert.Equal(TimeSpan.FromSeconds(15), browser.KeepAliveInterval);
        Assert.Equal(TimeSpan.FromSeconds(30), browser.KeepAliveTimeout);
    }

    [PgFact]
    public async Task Agent_hub_waits_90_seconds_for_the_agent_and_the_chat_hub_keeps_the_default()
    {
        await using var app = new ApiFactory();
        var agent = app.Services.GetRequiredService<IOptions<HubOptions<AgentHub>>>().Value;
        var chat = app.Services.GetRequiredService<IOptions<HubOptions<ChatHub>>>().Value;
        Assert.Equal(TimeSpan.FromSeconds(90), agent.ClientTimeoutInterval);
        // 网页的没设：SignalR 默认的 30 秒
        Assert.Equal(TimeSpan.FromSeconds(30), chat.ClientTimeoutInterval ?? TimeSpan.FromSeconds(30));
    }
}
