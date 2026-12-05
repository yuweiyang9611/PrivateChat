using PrivateChat.Agent;
using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;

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
    [InlineData("0.8.20", "0.8.15", true)]
    [InlineData("0.8.20", "0.8.19.1", true)]
    [InlineData("0.8.20", "0.8.20", false)]
    [InlineData("0.8.20", "0.8.21", false)]
    [InlineData("0.8.20", null, false)]
    [InlineData("0.8.20", "不是版本", false)]
    public void Upgrade_is_offered_only_when_the_opened_program_is_newer(string running, string? installed, bool offered)
    {
        var prompt = SwitchDecision.UpgradePrompt(running, installed, stopped: false);
        Assert.Equal(offered, prompt is not null);
        if (prompt is null) return;
        Assert.Contains($"版本是 {installed}；", prompt);
        Assert.Contains($"升级到 {running}", prompt);
        Assert.Contains("安装窗口里会写明", prompt);
    }

    [Fact]
    public void Upgrade_prompt_says_when_the_service_is_stopped() =>
        Assert.Contains("（现在没有在运行）", SwitchDecision.UpgradePrompt("0.8.20", "0.8.15", stopped: true));

    [Theory]
    [InlineData(true, true, "adopt")]
    [InlineData(true, false, "setup")]
    [InlineData(false, false, "setup")]
    public void Retire_selects_payload(bool id, bool token, string expected) =>
        Assert.Equal(expected, SwitchDecision.PayloadKind(id ? Mine : null, token));

    [Fact]
    public async Task Handover_and_update_see_the_persisted_delayed_approval()
    {
        var directory = Directory.CreateTempSubdirectory();
        using var settings = new SemaphoreSlim(1);
        var poll = new RegistrationPoll();
        var reply = new TaskCompletionSource<DevicePoll?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var config = new AgentConfig { ServerUrl = "https://example.invalid" };
            var saving = poll.PollAndSaveAsync(() => reply.Task, () => false, config, directory.FullName,
                settings, CancellationToken.None, value => "sealed-" + value);
            var preview = new HandoverPreview("setup", config.ServerUrl, null, "test");
            var handover = poll.RetireAsync(config, preview, "test", () => false,
                () => throw new Exception("不能把刚配对的设备当成首次设置"), settings, CancellationToken.None);
            AgentConfig? replaced = null;
            var update = poll.ApplyUpdateAsync(() => false,
                () => replaced = AgentConfig.Load(directory.FullName, strict: true), settings, CancellationToken.None);
            Assert.False(handover.IsCompleted);
            Assert.False(update.IsCompleted);
            reply.SetResult(new("approved", "accepted", Mine));
            await saving;
            // 测试密文不能解开。真实移交必须看到新令牌并拒绝，不能交出较早的空配对。
            await Assert.ThrowsAsync<InvalidDataException>(() => handover);
            Assert.True(await update);
            Assert.Equal(Mine, replaced!.DeviceId);
            Assert.Equal("sealed-accepted", replaced.DeviceTokenProtected);
        }
        finally { directory.Delete(true); }

    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData("0", false, false)]
    [InlineData("1", true, false)]
    [InlineData("1", false, true)]
    public void A_local_marker_cannot_enable_test_actions(string? flag, bool system, bool expected) =>
        Assert.Equal(expected, SwitchRules.TestActions(flag, () => system));

    [Fact]
    public async Task Retirement_retries_submitted_decline_but_skips_unanswered_dialog()
    {
        var replies = new ConsentReplies<string>();
        using var dialog = new CancellationTokenSource();
        var closed = new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = dialog.Token.Register(() => closed.TrySetResult(null));
        closed.SetResult(false);
        await dialog.CancelAsync();
        var clicked = await closed.Task;
        var calls = 0;
        Task<string?> Send(bool answer, CancellationToken ct)
        {
            Assert.False(answer);
            Assert.False(ct.IsCancellationRequested);
            if (++calls == 1) throw new IOException();
            return Task.FromResult<string?>("declined");
        }
        Assert.Null(await replies.SubmitAsync(Mine, null, Send));
        await Assert.ThrowsAsync<IOException>(() => replies.SubmitAsync(Mine, clicked, Send));
        await replies.SettleAsync(CancellationToken.None);
        await replies.SettleAsync(CancellationToken.None);
        Assert.Equal(2, calls);
    }

    private sealed class DelayedWorker(Task finish) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(finish);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public async Task A_replacement_releases_the_session_lock_and_revalidates_after_teardown(bool cancel, bool current, bool start)
    {
        var teardown = new RunnerTeardown();
        using var gate = new SemaphoreSlim(1);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await gate.WaitAsync();
        _ = teardown.DisposeOutsideGate(new DelayedWorker(finish.Task));
        var waiting = teardown.WaitForReplacementAsync(Mine, gate, () => current);
        Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(Mine, teardown.Replacement);
        if (cancel) teardown.Invalidate();
        gate.Release();
        finish.SetResult();
        Assert.Equal(start, await waiting.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Null(teardown.Replacement);
        gate.Release();
    }

    [Fact]
    public void Pending_ends_survive_multiple_refusals_and_individual_acknowledgements()
    {
        var config = new AgentConfig { RetiredSession = Mine };
        config.RememberEnd(Other);
        var copy = AgentConfig.Parse(System.Text.Json.JsonSerializer.Serialize(config));
        Assert.True(copy.MustEnd(Mine));
        Assert.True(copy.MustEnd(Other));
        copy.AcknowledgeEnd(Mine);
        Assert.False(copy.MustEnd(Mine));
        Assert.True(copy.MustEnd(Other));
    }

    [Fact]
    public async Task Timed_out_replacement_leaves_the_old_worker_as_the_exit_barrier()
    {
        var teardown = new RunnerTeardown();
        using var gate = new SemaphoreSlim(1);
        var exit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await gate.WaitAsync();
        _ = teardown.DisposeOutsideGate(new DelayedWorker(exit.Task));
        await Assert.ThrowsAsync<TimeoutException>(() => teardown.WaitForReplacementAsync(Mine, gate, () => true));
        Assert.False(teardown.Drained.IsCompleted);
        Assert.Null(teardown.Replacement);
        var next = teardown.WaitForReplacementAsync(Other, gate, () => true);
        Assert.True(await gate.WaitAsync(TimeSpan.FromSeconds(1)));
        gate.Release();
        exit.SetResult();
        Assert.True(await next.WaitAsync(TimeSpan.FromSeconds(1)));
        gate.Release();
    }

    [Fact]
    public void Approval_is_for_the_same_account_and_logon()
    {
        var login = new ConsoleLogin("owner", DateTime.UnixEpoch);
        Assert.True(login.Authorizes(login));
        Assert.False(login.Authorizes(login with { Sid = "other" }));
        Assert.False(login.Authorizes(login with { Logon = DateTime.UnixEpoch.AddMinutes(1) }));
        Assert.False(new ConsoleLogin("", null).Authorizes(new("", null)));
        Assert.False(SwitchDecision.CanOffer(true, true));
        Assert.True(SwitchDecision.CanOffer(false, true));
        Assert.True(SwitchDecision.CanOffer(true, false));
    }

    [Fact]
    public void Service_startup_distinguishes_absence_from_unreadable_config()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Assert.False(AgentConfig.Load(directory.FullName, strict: true).HasServer);
            var file = Path.Combine(directory.FullName, "config.json");
            File.WriteAllText(file, "{}");
            using var held = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Assert.Throws<IOException>(() => AgentConfig.Load(directory.FullName, strict: true));
        }
        finally { directory.Delete(true); }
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
    public void A_running_session_keeps_the_console_only_for_the_owner_or_the_approved_logon()
    {
        var logon = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        var other = new ConsoleLogin("S-1-5-21-9-9-9-1002", logon);
        const string owner = "S-1-5-21-1-2-3-1001";
        // 没记下归属账户（没切换过的电脑、开发模式）、没人登录：不问
        Assert.True(SwitchDecision.ConsoleLoginAllowed(null, other, null, loggedOn: true));
        Assert.True(SwitchDecision.ConsoleLoginAllowed("", other, null, loggedOn: true));
        Assert.True(SwitchDecision.ConsoleLoginAllowed(owner, new ConsoleLogin(null, null), null, loggedOn: false));
        // 有人登录却查不到是谁：要问
        Assert.False(SwitchDecision.ConsoleLoginAllowed(owner, new ConsoleLogin(null, null), null, loggedOn: true));
        // 归属账户（不分大小写），哪一次登录都行
        Assert.True(SwitchDecision.ConsoleLoginAllowed("s-1-5-21-1-2-3-1001", new ConsoleLogin(owner, null), null, loggedOn: true));
        // 别的账户：只有答应过的那一次登录才行；同一个账户换了一次登录、或者查不到登录时间，都要再问
        Assert.False(SwitchDecision.ConsoleLoginAllowed(owner, other, null, loggedOn: true));
        Assert.True(SwitchDecision.ConsoleLoginAllowed(owner, other, other, loggedOn: true));
        Assert.False(SwitchDecision.ConsoleLoginAllowed(owner, other with { Logon = logon.AddMinutes(5) }, other, loggedOn: true));
        Assert.False(SwitchDecision.ConsoleLoginAllowed(owner, other with { Logon = null }, other with { Logon = null }, loggedOn: true));
    }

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
        Assert.Equal(SwitchAction.Resume, SwitchDecision.Start(false, true, null, true, null, null, null, false));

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
    [InlineData(0, false, "Clean")]
    [InlineData(5, true, "Resume")]
    [InlineData(10, true, "Stuck")]
    [InlineData(null, false, "Stuck")]
    [InlineData(null, true, "Resume")]
    public void Completion_requires_durable_success(int? outcome, bool absent, string next) =>
        Assert.Equal(next, SwitchDecision.Decide(outcome, absent).ToString());

    [Theory]
    [InlineData(true, false, 0, 1, true, "Clean")]
    [InlineData(true, false, null, 1, true, "Stuck")]
    [InlineData(true, false, 0, 2, true, "Stuck")]
    [InlineData(true, false, 5, 0, true, "Retry")]
    [InlineData(true, false, 5, 0, false, "Stuck")]
    [InlineData(false, false, 5, 0, true, "Resume")]
    [InlineData(false, true, null, 0, true, "Retry")]
    [InlineData(null, false, null, 0, true, "Stuck")]
    public void Startup(bool? registered, bool pending, int? outcome, int marker, bool token, string action)
    {
        var next = SwitchDecision.Start(registered, pending, outcome, false, Mine, Mine,
            marker == 1 ? Mine : marker == 2 ? Other : null, token);
        Assert.Equal(action, next.ToString());
    }

    // 双击、这个账户认领不了记录里那笔安装时（虚拟机第八轮：托盘换成系统服务后留下的 config.json 只剩服务器地址，
    // 安装程序被结束在停服务以后，双击三次都说"已经装成系统服务了"，不问恢复）
    [Theory]
    [InlineData(true, true, false, true, "Recover")]       // 记录还在、安装程序没了、服务停着：问恢复（第八轮的情形）
    [InlineData(true, true, false, false, "Recover")]      // 服务还在跑也一样（被结束在停服务之前）
    [InlineData(true, true, true, true, "InProgress")]     // 安装程序还在：说正在安装，不问恢复
    [InlineData(true, true, true, false, "InProgress")]
    [InlineData(true, false, false, false, "Installed")]   // 没有没做完的、服务在跑："已经装成系统服务了"
    [InlineData(true, false, false, true, "InstalledStopped")] // 没有没做完的、服务停着：照实说停着
    [InlineData(false, true, false, true, "PerUser")]      // 没有服务：照旧按用户运行
    [InlineData(false, false, false, false, "PerUser")]
    [InlineData(null, true, false, false, "Installed")]    // 查不到登记：和以前一样
    [InlineData(null, true, true, false, "InProgress")]
    public void Double_click_without_a_claim_on_the_pending_install(bool? registered, bool pending, bool installerActive, bool stopped, string expected) =>
        Assert.Equal(expected, SwitchDecision.Unclaimed(registered, pending, installerActive, stopped).ToString());

    [Fact]
    public void Installed_text_only_points_at_the_tray_while_the_service_runs()
    {
        Assert.Contains("看看屏幕右下角的托盘图标", SwitchDecision.InstalledText(stopped: false));
        var stopped = SwitchDecision.InstalledText(stopped: true);
        Assert.DoesNotContain("看看屏幕右下角的托盘图标", stopped);
        Assert.Contains("没有在运行", stopped);
        Assert.Contains("重新运行一次安装程序", stopped);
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
