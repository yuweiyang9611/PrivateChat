using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

public class SecureAttentionTests
{
    [Theory]
    [InlineData(RemoteSessionMode.Control, RemoteConsentType.Prompt, 1, true, true)]
    [InlineData(RemoteSessionMode.Control, RemoteConsentType.Prompt, 2, false, false)]
    [InlineData(RemoteSessionMode.Control, RemoteConsentType.Trusted, 1, true, false)]
    [InlineData(RemoteSessionMode.Control, RemoteConsentType.Unattended, 2, false, true)]
    [InlineData(RemoteSessionMode.View, RemoteConsentType.Unattended, 2, false, false)]
    public void Needs_both_the_operating_grant_and_the_sas_feature(RemoteSessionMode mode, RemoteConsentType consent,
        int level, bool checkedLocally, bool available)
    {
        var request = new AgentSessionRequest(Guid.NewGuid(), "家人", mode, consent, DateTimeOffset.UtcNow, true, 0, level, checkedLocally);
        var grant = SecureDesktopGrant.ForSession(request, SecureDesktopLevel.UacAlways);
        Assert.False(SecureAttention.Granted(request, grant));
        Assert.False(SecureAttention.Granted(request, grant with { CanSendSas = true }));
        Assert.False(SecureAttention.Granted(request, grant with { CapOperate = true }));
        Assert.Equal(available, SecureAttention.Granted(request, grant with { CapOperate = true, CanSendSas = true }));
    }

    [Fact]
    public void Requires_live_console_policy_and_separate_two_second_throttles()
    {
        Assert.True(SecureAttention.ConsoleAllows(2, 2, true, true, true));
        Assert.False(SecureAttention.ConsoleAllows(2, 3, true, true, true));
        Assert.False(SecureAttention.ConsoleAllows(uint.MaxValue, uint.MaxValue, true, true, true));
        Assert.False(SecureAttention.ConsoleAllows(2, 2, false, true, true));
        Assert.False(SecureAttention.ConsoleAllows(2, 2, true, false, true));
        Assert.False(SecureAttention.ConsoleAllows(2, 2, true, true, false));
        var throttle = new SasThrottle();
        Assert.True(throttle.TryTake(0));
        Assert.False(throttle.TryTake(1999));
        Assert.True(throttle.TryTake(2000));
    }
}
