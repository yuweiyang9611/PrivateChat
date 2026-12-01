using PrivateChat.Api.Features.Chat;

namespace PrivateChat.Api.Tests;

public class PresenceTrackerTests
{
    [Fact]
    public void Kick_includes_initializing_connections_without_counting_them_as_online()
    {
        var presence = new PresenceTracker();
        var member = Guid.NewGuid();
        var stopped = new List<string>();
        presence.Register(member, "first", () => stopped.Add("first"));
        Assert.False(presence.IsOnline(member));
        Assert.True(presence.Connected(member, "first"));
        presence.Register(member, "second", () => stopped.Add("second"));
        Assert.Equal(["first"], presence.ConnectionsOf(member));

        presence.Kick(member);
        Assert.Equal(["first", "second"], stopped.Order());
        Assert.False(presence.Disconnected(member, "second"));
        Assert.True(presence.Disconnected(member, "first"));
        Assert.False(presence.IsOnline(member));
        stopped.Clear();
        presence.Kick(member);
        Assert.Empty(stopped);
    }
}
