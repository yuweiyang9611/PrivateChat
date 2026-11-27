using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 现在是哪种界面（DesktopPolicy.Classify）：拿不准就是 Unknown——控制台不是自己的会话、会话不是 Active、问不到锁屏标志都算；
/// 平常桌面上前台是 consent.exe 算 UAC。再加上这个版本的限制（Cap、CapOperate）；假的输入桌面文件怎么读。
/// </summary>
public class DesktopPolicyTests
{
    [Theory]
    [InlineData(null, 0)]
    [InlineData("2", 0)]
    [InlineData(2L, 0)]
    [InlineData(-1, 0)]
    [InlineData(4, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    public void Registry_ceiling_requires_a_valid_dword(object? value, int expected)
        => Assert.Equal((SecureDesktopLevel)expected, SecureDesktopRules.FromRegistry(value));

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void Install_default_is_written_only_once(bool recorded, bool exists, bool write)
        => Assert.Equal(write, SecureDesktopRules.NeedsInstallDefault(recorded, exists));

    [Theory]
    [InlineData(RemoteConsentType.Prompt, true, 1, false)]
    [InlineData(RemoteConsentType.Prompt, false, 0, false)]
    [InlineData(RemoteConsentType.Prompt, true, 0, true)]
    [InlineData(RemoteConsentType.Unattended, false, 1, true)]
    [InlineData(RemoteConsentType.Trusted, false, 2, true)]
    [InlineData(RemoteConsentType.Trusted, false, 3, false)]
    public void Version_cap_and_session_reductions(RemoteConsentType consent, bool checkbox, int local, bool ends)
    {
        var request = new AgentSessionRequest(Guid.NewGuid(), "家人", RemoteSessionMode.Control, consent, default, true, 0, 3, checkbox);
        var grant = SecureDesktopGrant.ForSession(request, SecureDesktopLevel.LockScreen);
        var next = grant.Restrict(grant with { LocalCeiling = (SecureDesktopLevel)local });
        Assert.Equal(ends, grant.EndsWhenChangedTo(next, request));
        Assert.Equal(next, next.Restrict(grant));
        // 这个版本：UAC 上能操作（点同意的要勾选），锁屏只给 PIN、免同意
        Assert.Equal(consent != RemoteConsentType.Prompt || checkbox, DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, request.Mode, consent, grant).Operate);
        Assert.Equal(consent != RemoteConsentType.Prompt, DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, request.Mode, consent, grant).Operate);
        var server = grant.Restrict(grant with { ServerLevel = 0, AllowUac = false });
        Assert.Equal(server, server.Restrict(grant));
        Assert.False(DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, request.Mode, consent, server).See);
    }

    private static DesktopSnapshot Snap(string? name = "Default", bool? locked = false, bool console = true, bool? active = true, bool loggedOn = true, bool consent = false)
        => new(name, locked, console, active, loggedOn, consent);

    [Fact]
    public void A_request_from_an_old_server_keeps_its_reason_through_replay_and_restriction()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            SessionId = Guid.NewGuid(), ControllerName = "家人", Mode = RemoteSessionMode.Control, Consent = RemoteConsentType.Trusted,
            ExpiresAt = DateTimeOffset.UtcNow, Active = true, ExpiresInSeconds = 0,
        });
        var request = System.Text.Json.JsonSerializer.Deserialize<AgentSessionRequest>(json)!;
        var old = SecureDesktopGrant.ForSession(request, SecureDesktopLevel.LockScreen);
        var off = old with { ServerLevel = 0 };
        var higher = old with { ServerLevel = 3 };
        foreach (var grant in new[] { old, old.Restrict(higher), higher.Restrict(old), off.Restrict(old) })
        {
            Assert.Null(grant.ServerLevel);
            Assert.Equal(SecureDesktopLevel.None, grant.Effective);
            Assert.Equal(RemoteDesktopReason.NotYet, DesktopPolicy.Reason(RemoteDesktopKind.SecurePrompt,
                RemoteSessionMode.Control, RemoteConsentType.Trusted, grant));
        }
        Assert.Equal(RemoteDesktopReason.ServerOff, DesktopPolicy.Reason(RemoteDesktopKind.SecurePrompt,
            RemoteSessionMode.Control, RemoteConsentType.Trusted, off.Restrict(higher)));
    }

    [Theory]
    [InlineData("Default", false, RemoteDesktopKind.Normal)]
    [InlineData("default", false, RemoteDesktopKind.Normal)]
    [InlineData("Winlogon", false, RemoteDesktopKind.SecurePrompt)]
    [InlineData("Screen-saver", false, RemoteDesktopKind.LockScreen)]
    // Windows 11 锁屏时输入桌面有时还叫 Default：以锁屏标志为准
    [InlineData("Default", true, RemoteDesktopKind.LockScreen)]
    [InlineData("Winlogon", true, RemoteDesktopKind.LockScreen)]
    // 问不到锁屏标志：哪个桌面都不敢认（Default 可能是锁屏幕布，Winlogon 可能是锁屏的密码框）
    [InlineData("Default", null, RemoteDesktopKind.Unknown)]
    [InlineData("Winlogon", null, RemoteDesktopKind.Unknown)]
    [InlineData("Screen-saver", null, RemoteDesktopKind.Unknown)]
    [InlineData(null, false, RemoteDesktopKind.Unknown)]
    [InlineData("Disconnect", false, RemoteDesktopKind.Unknown)]
    public void Classify_by_desktop_name_and_lock_flag(string? name, bool? locked, RemoteDesktopKind expected)
        => Assert.Equal(expected, DesktopPolicy.Classify(Snap(name, locked)));

    [Fact]
    public void Nobody_logged_on_is_the_sign_in_screen()
    {
        Assert.Equal(RemoteDesktopKind.SignIn, DesktopPolicy.Classify(Snap("Winlogon", loggedOn: false, active: false)));
        Assert.Equal(RemoteDesktopKind.SignIn, DesktopPolicy.Classify(Snap("Default", true, loggedOn: false)));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, null)]
    [InlineData(false, null)]
    public void Not_the_console_or_not_active_is_unknown(bool console, bool? active)
    {
        // 哪个桌面都一样：切换了用户、远程桌面接管、问不到时都不认
        foreach (var (name, locked) in new (string?, bool?)[] { ("Default", false), ("Winlogon", false), ("Default", true) })
            Assert.Equal(RemoteDesktopKind.Unknown, DesktopPolicy.Classify(Snap(name, locked, console, active)));
    }

    [Fact]
    public void Consent_in_the_foreground_on_default_is_a_secure_prompt()
    {
        // PromptOnSecureDesktop=0：UAC 提示（consent.exe）就在平常的桌面上
        Assert.Equal(RemoteDesktopKind.SecurePrompt, DesktopPolicy.Classify(Snap(consent: true)));
        // 问不到锁屏标志时还是认不出来；锁着屏时是锁屏
        Assert.Equal(RemoteDesktopKind.Unknown, DesktopPolicy.Classify(Snap(locked: null, consent: true)));
        Assert.Equal(RemoteDesktopKind.LockScreen, DesktopPolicy.Classify(Snap(locked: true, consent: true)));
    }

    [Fact]
    public void Unknown_says_why_and_known_kinds_have_no_cause()
    {
        Assert.Null(DesktopPolicy.UnknownCause(Snap()));
        Assert.Null(DesktopPolicy.UnknownCause(Snap("Winlogon")));
        Assert.Contains("控制台", DesktopPolicy.UnknownCause(Snap(console: false)));
        Assert.Contains("Active", DesktopPolicy.UnknownCause(Snap(active: false)));
        Assert.Contains("打不开", DesktopPolicy.UnknownCause(Snap(null)));
        Assert.Contains("锁屏标志", DesktopPolicy.UnknownCause(Snap("Winlogon", null)));
        Assert.Contains("Disconnect", DesktopPolicy.UnknownCause(Snap("Disconnect")));
    }

    private static readonly SecureDesktopGrant All = new(3, SecureDesktopLevel.LockScreen, true, true, SecureDesktopLevel.LockScreen, true);

    [Fact]
    public void Nothing_off_the_normal_desktop_is_granted_by_default_and_the_reason_is_not_yet()
    {
        foreach (var kind in new[] { RemoteDesktopKind.SecurePrompt, RemoteDesktopKind.LockScreen })
        foreach (var consent in Enum.GetValues<RemoteConsentType>())
        foreach (var mode in Enum.GetValues<RemoteSessionMode>())
        {
            Assert.Equal(DesktopAccess.None, DesktopPolicy.Decide(kind, mode, consent, SecureDesktopGrant.None));
            Assert.Equal(RemoteDesktopReason.NotYet, DesktopPolicy.Reason(kind, mode, consent, SecureDesktopGrant.None));
        }
        Assert.Equal(new DesktopAccess(true, true), DesktopPolicy.Decide(RemoteDesktopKind.Normal, RemoteSessionMode.Control, RemoteConsentType.Prompt, SecureDesktopGrant.None));
        Assert.Equal(RemoteDesktopReason.None, DesktopPolicy.Reason(RemoteDesktopKind.Normal, RemoteSessionMode.Control, RemoteConsentType.Prompt, SecureDesktopGrant.None));
        Assert.Equal(RemoteDesktopReason.SignIn, DesktopPolicy.Reason(RemoteDesktopKind.SignIn, RemoteSessionMode.Control, RemoteConsentType.Unattended, SecureDesktopGrant.None));
        Assert.Equal(RemoteDesktopReason.Unknown, DesktopPolicy.Reason(RemoteDesktopKind.Unknown, RemoteSessionMode.Control, RemoteConsentType.Unattended, SecureDesktopGrant.None));
    }

    [Fact]
    public void The_version_cap_limits_the_level_and_cap_operate_makes_secure_screens_view_only()
    {
        // 本机、服务器都放开了，这个版本只做到 UAC 能看
        var seeOnly = All with { Cap = SecureDesktopLevel.UacAlways, CapOperate = false };
        Assert.Equal(new DesktopAccess(true, false), DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, RemoteSessionMode.Control, RemoteConsentType.Unattended, seeOnly));
        Assert.Equal(new DesktopAccess(true, true), DesktopPolicy.Decide(RemoteDesktopKind.Normal, RemoteSessionMode.Control, RemoteConsentType.Unattended, seeOnly));
        Assert.Equal(DesktopAccess.None, DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, RemoteConsentType.Unattended, seeOnly));
        Assert.Equal(RemoteDesktopReason.NotYet, DesktopPolicy.Reason(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, RemoteConsentType.Unattended, seeOnly));
        Assert.Equal(new DesktopAccess(true, true), DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, RemoteSessionMode.Control, RemoteConsentType.Unattended, All));
        Assert.Equal(new DesktopAccess(true, true), DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, RemoteConsentType.Trusted, All));
    }

    [Fact]
    public void The_test_desktop_file_fills_in_normal_values_and_keeps_nulls()
    {
        var s = FileDesktopProbe.Parse("""{"name":"Winlogon"}""", 3);
        Assert.Equal(new DesktopSnapshot("Winlogon", false, true, true, true, false) { ActiveConsole = 3, ConnectState = 0 }, s);
        Assert.Equal(RemoteDesktopKind.SecurePrompt, DesktopPolicy.Classify(s));

        var unknown = FileDesktopProbe.Parse("""{"name":null,"locked":null,"active":null}""", 3);
        Assert.Equal(new DesktopSnapshot(null, null, true, null, true, false) { ActiveConsole = 3, ConnectState = -1 }, unknown);

        // 控制台换了：控制台会话号不是自己的；会话断开了 / 没人登录的登录界面（Connected）
        var switched = FileDesktopProbe.Parse("""{"console":false}""", 3);
        Assert.False(switched.OwnSessionIsConsole);
        Assert.NotEqual(3u, switched.ActiveConsole);
        Assert.Equal(4, FileDesktopProbe.Parse("""{"active":false}""", 3).ConnectState);
        Assert.Equal(1, FileDesktopProbe.Parse("""{"active":false,"loggedOn":false}""", 3).ConnectState);
        Assert.True(FileDesktopProbe.Parse("""{"consent":true}""", 3).ConsentForeground);
    }

    [Fact]
    public void The_test_desktop_file_keeps_the_last_good_read()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pc-desktop-{Guid.NewGuid():N}.json");
        try
        {
            var probe = new FileDesktopProbe(path, 1);
            // 还没有文件：平常的桌面
            Assert.Equal(DesktopSnapshot.Normal(1), probe.Snapshot());
            File.WriteAllText(path, """{"name":"Winlogon","locked":false}""");
            Assert.Equal("Winlogon", probe.Snapshot().Name);
            // 写到一半读到坏的：还用上一次读到的
            File.WriteAllText(path, """{"name":"Defa""");
            Assert.Equal("Winlogon", probe.InputDesktopName());
            File.WriteAllText(path, """{"locked":"yes"}""");
            Assert.Equal("Winlogon", probe.Snapshot().Name);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
