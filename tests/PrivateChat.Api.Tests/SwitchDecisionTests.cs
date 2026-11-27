using PrivateChat.Agent;
using PrivateChat.Agent.Service;

namespace PrivateChat.Api.Tests;

public sealed class SwitchDecisionTests
{
    private static readonly Guid Mine = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(true, true, "正在检查或安装更新，请稍后再试。")]
    [InlineData(false, false, "正在检查或安装更新，请稍后再试。")]
    public void Retire_requires_idle_update_and_running_agent(bool taken, bool leaving, string? reason) =>
        Assert.Equal(reason, SwitchDecision.Refusal(taken, leaving));

    [Theory]
    [InlineData(true, true, "adopt")]
    [InlineData(true, false, "setup")]
    [InlineData(false, false, "setup")]
    public void Retire_selects_payload(bool id, bool token, string expected) =>
        Assert.Equal(expected, SwitchDecision.PayloadKind(id ? Mine : null, token));

    [Fact]
    public async Task Handover_and_update_wait_until_the_registration_reply_is_saved()
    {
        var poll = new RegistrationPoll();
        string? token = null;
        var reply = await poll.EnterAsync(CancellationToken.None);
        var waiting = poll.EnterAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        token = "approved";
        reply.Dispose();
        using var exclusive = await waiting.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Equal("approved", token);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll.EnterAsync(cancelled.Token));
    }

    [Theory]
    [InlineData("owner", "owner", false)]
    [InlineData("owner", "other", true)]
    [InlineData("owner", null, false)]
    [InlineData(null, "other", false)]
    [InlineData("owner", "", true)]
    public void Active_access_depends_on_the_console_account(string? owner, string? console, bool ask) =>
        Assert.Equal(ask, SwitchDecision.AskBeforeActive(owner, console));

    [Fact]
    public void Confirmation_names_destination_accounts_and_the_session_that_will_end()
    {
        var text = SwitchDecision.InstallPrompt("https://example.invalid/home", ["甲", "乙"], "家人", "请点是。");
        Assert.Contains("https://example.invalid/home", text);
        Assert.Contains("甲、乙", text);
        Assert.Contains("家人 在远程", text);
        Assert.Contains("远程会断开", text);
        var alone = SwitchDecision.InstallPrompt("https://example.invalid", [], null, "");
        Assert.DoesNotContain("Windows 账户", alone);
        Assert.DoesNotContain("现在是", alone);
    }

    [Fact]
    public void Interrupted_first_setup_can_continue_after_installer_has_gone() =>
        Assert.Equal(SwitchAction.Resume, SwitchDecision.Start(false, true, null, false, true, null, null, null, false));

    [Fact]
    public void Protected_bytes_alone_cannot_authorize_cleanup()
    {
        var service = new AgentConfig { DeviceId = Mine, ServerUrl = "https://example.invalid/home", DeviceTokenProtected = "bad" };
        var request = new HandoverPayload(1, "adopt", service.ServerUrl, "", "", Mine, "", null);
        Assert.False(SwitchDecision.CredentialMatches(service, request));
    }

    [Fact]
    public void Snapshot_refuses_unusable_token_without_erasing_it()
    {
        var config = new AgentConfig { ServerUrl = "https://example.invalid", DeviceTokenProtected = "c2VhbGVk" };
        Assert.Throws<InvalidDataException>(() => SwitchDecision.Snapshot(config));
        Assert.Equal("c2VhbGVk", config.DeviceTokenProtected);
    }

    [Theory]
    [InlineData(false, 0, false, "Clean")]
    [InlineData(true, 0, false, "Stuck")]
    [InlineData(true, 5, true, "Resume")]
    [InlineData(true, 10, true, "Stuck")]
    [InlineData(false, null, false, "Stuck")]
    [InlineData(false, null, true, "Resume")]
    public void Completion_requires_durable_success(bool failure, int? outcome, bool absent, string next) =>
        Assert.Equal(next, SwitchDecision.Decide(failure, outcome, absent).ToString());

    [Theory]
    [InlineData(true, false, 0, false, 1, true, "Clean")]
    [InlineData(true, false, null, false, 1, true, "Stuck")]
    [InlineData(true, false, 0, true, 1, true, "Stuck")]
    [InlineData(true, false, 0, false, 2, true, "Stuck")]
    [InlineData(true, false, 5, true, 0, true, "Retry")]
    [InlineData(true, false, 5, true, 0, false, "Stuck")]
    [InlineData(false, false, 5, true, 0, true, "Resume")]
    [InlineData(false, true, null, false, 0, true, "Retry")]
    [InlineData(null, false, null, false, 0, true, "Stuck")]
    public void Startup(bool? registered, bool pending, int? outcome, bool failed, int marker, bool token, string action)
    {
        var next = SwitchDecision.Start(registered, pending, outcome, failed, false, Mine, Mine,
            marker == 1 ? Mine : marker == 2 ? Other : null, token);
        Assert.Equal(action, next.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cleanup_only_clears_the_transferred_pair(bool same)
    {
        var config = new AgentConfig { DeviceId = Mine, DeviceTokenProtected = "token", ServerUrl = "https://example.invalid",
            AccessClientId = "id", AccessClientSecretProtected = "secret", OwnerSid = "owner" };
        SwitchDecision.ClearPairing(config, same ? Mine : Other);
        Assert.Equal(same ? null : (Guid?)Mine, config.DeviceId);
        Assert.Equal(same ? "" : "token", config.DeviceTokenProtected);
        Assert.Equal("https://example.invalid", config.ServerUrl);
        Assert.Equal("id", config.AccessClientId);
        Assert.Equal("secret", config.AccessClientSecretProtected);
        Assert.Equal("owner", config.OwnerSid);
    }
}
