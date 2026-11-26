using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 锁屏、UAC 时能不能看 / 操作（SecureDesktopRules，被控端和服务器共用）：四级（None、UacWhenAsked、UacAlways、LockScreen），
/// 取服务器、本机上限、这个版本三样里最低的；点同意的那种要勾选、只限控制模式；锁屏只给 PIN、免同意；看不了时说清楚为什么；
/// 级别改低了只结束真少了能到的界面的那些远程。
/// </summary>
public class SecureDesktopRulesTests
{
    private const RemoteSessionMode Control = RemoteSessionMode.Control;
    private const RemoteSessionMode View = RemoteSessionMode.View;
    private const RemoteConsentType Prompt = RemoteConsentType.Prompt;
    private const RemoteConsentType Unattended = RemoteConsentType.Unattended;
    private const RemoteConsentType Trusted = RemoteConsentType.Trusted;

    private static DesktopAccess Decide(RemoteDesktopKind kind, RemoteConsentType consent, SecureDesktopLevel level, RemoteSessionMode mode = Control, bool allowUac = false)
        => SecureDesktopRules.Decide(kind, mode, consent, level, allowUac);

    [Fact]
    public void Effective_is_the_lowest_of_server_local_and_cap()
    {
        Assert.Equal(SecureDesktopLevel.UacWhenAsked, SecureDesktopRules.Effective(3, SecureDesktopLevel.UacWhenAsked, SecureDesktopLevel.LockScreen));
        Assert.Equal(SecureDesktopLevel.UacAlways, SecureDesktopRules.Effective(3, SecureDesktopLevel.LockScreen, SecureDesktopLevel.UacAlways));
        Assert.Equal(SecureDesktopLevel.None, SecureDesktopRules.Effective(0, SecureDesktopLevel.LockScreen, SecureDesktopLevel.LockScreen));
        // 老服务器不给级别：当 None（关着失效）
        Assert.Equal(SecureDesktopLevel.None, SecureDesktopRules.Effective(null, SecureDesktopLevel.LockScreen, SecureDesktopLevel.LockScreen));
        // 服务器给的数夹到 0..3
        Assert.Equal(SecureDesktopLevel.LockScreen, SecureDesktopRules.Effective(99, SecureDesktopLevel.LockScreen, SecureDesktopLevel.LockScreen));
        Assert.Equal(SecureDesktopLevel.None, SecureDesktopRules.Effective(-5, SecureDesktopLevel.LockScreen, SecureDesktopLevel.LockScreen));
    }

    [Theory]
    [InlineData(SecureDesktopLevel.None)]
    [InlineData(SecureDesktopLevel.LockScreen)]
    public void The_normal_desktop_is_always_seen_and_view_mode_never_operates(SecureDesktopLevel level)
    {
        foreach (var consent in Enum.GetValues<RemoteConsentType>())
        {
            Assert.Equal(new DesktopAccess(true, true), Decide(RemoteDesktopKind.Normal, consent, level));
            Assert.Equal(new DesktopAccess(true, false), Decide(RemoteDesktopKind.Normal, consent, level, View));
        }
    }

    [Fact]
    public void Uac_for_a_prompt_session_needs_control_the_checkbox_and_uac_when_asked()
    {
        Assert.Equal(new DesktopAccess(true, true), Decide(RemoteDesktopKind.SecurePrompt, Prompt, SecureDesktopLevel.UacWhenAsked, allowUac: true));
        Assert.Equal(DesktopAccess.None, Decide(RemoteDesktopKind.SecurePrompt, Prompt, SecureDesktopLevel.UacWhenAsked, allowUac: false));
        Assert.Equal(DesktopAccess.None, Decide(RemoteDesktopKind.SecurePrompt, Prompt, SecureDesktopLevel.None, allowUac: true));
        // 只看模式点同意的：哪一级都不给（没有可勾的）
        Assert.Equal(DesktopAccess.None, Decide(RemoteDesktopKind.SecurePrompt, Prompt, SecureDesktopLevel.LockScreen, View, allowUac: true));
    }

    [Theory]
    [InlineData(Unattended)]
    [InlineData(Trusted)]
    public void Uac_for_pin_or_trusted_needs_uac_always(RemoteConsentType consent)
    {
        Assert.Equal(DesktopAccess.None, Decide(RemoteDesktopKind.SecurePrompt, consent, SecureDesktopLevel.UacWhenAsked, allowUac: true));
        Assert.Equal(new DesktopAccess(true, true), Decide(RemoteDesktopKind.SecurePrompt, consent, SecureDesktopLevel.UacAlways));
        Assert.Equal(new DesktopAccess(true, false), Decide(RemoteDesktopKind.SecurePrompt, consent, SecureDesktopLevel.UacAlways, View));
    }

    [Fact]
    public void The_lock_screen_is_pin_or_trusted_only_at_lock_screen_level()
    {
        Assert.Equal(DesktopAccess.None, Decide(RemoteDesktopKind.LockScreen, Prompt, SecureDesktopLevel.LockScreen, allowUac: true));
        Assert.Equal(DesktopAccess.None, Decide(RemoteDesktopKind.LockScreen, Unattended, SecureDesktopLevel.UacAlways));
        Assert.Equal(new DesktopAccess(true, true), Decide(RemoteDesktopKind.LockScreen, Unattended, SecureDesktopLevel.LockScreen));
        Assert.Equal(new DesktopAccess(true, false), Decide(RemoteDesktopKind.LockScreen, Trusted, SecureDesktopLevel.LockScreen, View));
    }

    [Theory]
    [InlineData(RemoteDesktopKind.SignIn)]
    [InlineData(RemoteDesktopKind.Unknown)]
    [InlineData((RemoteDesktopKind)77)]
    public void Sign_in_unknown_and_unnamed_kinds_are_never_followed(RemoteDesktopKind kind)
    {
        foreach (var consent in Enum.GetValues<RemoteConsentType>())
            Assert.Equal(DesktopAccess.None, Decide(kind, consent, SecureDesktopLevel.LockScreen, allowUac: true));
    }

    private static RemoteDesktopReason Reason(RemoteDesktopKind kind, RemoteConsentType consent, int? server = 3,
        SecureDesktopLevel local = SecureDesktopLevel.LockScreen, SecureDesktopLevel cap = SecureDesktopLevel.LockScreen, RemoteSessionMode mode = Control, bool allowUac = false)
        => SecureDesktopRules.Reason(kind, mode, consent, server, local, cap, allowUac);

    [Fact]
    public void Reasons_tell_the_cases_apart()
    {
        var uac = RemoteDesktopKind.SecurePrompt;
        var locked = RemoteDesktopKind.LockScreen;
        // 能看：没有原因
        Assert.Equal(RemoteDesktopReason.None, Reason(uac, Prompt, allowUac: true));
        Assert.Equal(RemoteDesktopReason.None, Reason(RemoteDesktopKind.Normal, Prompt, server: 0, local: SecureDesktopLevel.None, cap: SecureDesktopLevel.None));
        // 只有这个版本挡着：别的都放开了也一样
        Assert.Equal(RemoteDesktopReason.NotYet, Reason(uac, Unattended, cap: SecureDesktopLevel.UacWhenAsked));
        Assert.Equal(RemoteDesktopReason.NotYet, Reason(locked, Unattended, cap: SecureDesktopLevel.UacAlways));
        // 版本挡着时先说版本（本机、服务器也没开，说了也没用）
        Assert.Equal(RemoteDesktopReason.NotYet, Reason(uac, Prompt, server: 0, local: SecureDesktopLevel.None, cap: SecureDesktopLevel.None));
        // 锁屏不给点同意的那种
        Assert.Equal(RemoteDesktopReason.LockNeedsPin, Reason(locked, Prompt, allowUac: true));
        Assert.Equal(RemoteDesktopReason.LockNeedsPin, Reason(locked, Prompt, local: SecureDesktopLevel.UacAlways));
        // 本机没开
        Assert.Equal(RemoteDesktopReason.LocalOff, Reason(uac, Prompt, local: SecureDesktopLevel.None, allowUac: true));
        Assert.Equal(RemoteDesktopReason.LocalOff, Reason(uac, Unattended, local: SecureDesktopLevel.None));
        Assert.Equal(RemoteDesktopReason.LocalOff, Reason(locked, Unattended, local: SecureDesktopLevel.UacAlways));
        // 本机只给"电脑前的人同意并勾选"：PIN、免同意的不行
        Assert.Equal(RemoteDesktopReason.UnattendedUacOff, Reason(uac, Unattended, local: SecureDesktopLevel.UacWhenAsked));
        Assert.Equal(RemoteDesktopReason.UnattendedUacOff, Reason(uac, Trusted, local: SecureDesktopLevel.UacWhenAsked));
        // 服务器上主人关了；老服务器（没给级别）不算主人关的
        Assert.Equal(RemoteDesktopReason.ServerOff, Reason(uac, Prompt, server: 0, allowUac: true));
        Assert.Equal(RemoteDesktopReason.ServerOff, Reason(uac, Unattended, server: (int)SecureDesktopLevel.UacWhenAsked));
        Assert.Equal(RemoteDesktopReason.NotYet, Reason(uac, Unattended, server: null));
        // 级别都够，只是没勾
        Assert.Equal(RemoteDesktopReason.NeedsUacConsent, Reason(uac, Prompt, allowUac: false));
        // 只看模式点同意的：没有可勾的，用默认的提示
        Assert.Equal(RemoteDesktopReason.None, Reason(uac, Prompt, mode: View, allowUac: true));
        // 界面本身
        Assert.Equal(RemoteDesktopReason.SignIn, Reason(RemoteDesktopKind.SignIn, Unattended));
        Assert.Equal(RemoteDesktopReason.Unknown, Reason(RemoteDesktopKind.Unknown, Unattended));
    }

    [Fact]
    public void Reachable_lists_the_kinds_a_session_can_see()
    {
        RemoteDesktopKind[] Reach(RemoteSessionMode mode, RemoteConsentType consent, bool allowUac, SecureDesktopLevel level)
            => [.. SecureDesktopRules.Reachable(mode, consent, allowUac, level).Order()];
        RemoteDesktopKind[] normal = [RemoteDesktopKind.Normal];
        RemoteDesktopKind[] uac = [RemoteDesktopKind.Normal, RemoteDesktopKind.SecurePrompt];
        Assert.Equal(normal, Reach(View, Prompt, false, SecureDesktopLevel.LockScreen));
        Assert.Equal(normal, Reach(Control, Prompt, false, SecureDesktopLevel.LockScreen));
        Assert.Equal(uac, Reach(Control, Prompt, true, SecureDesktopLevel.LockScreen));
        Assert.Equal(normal, Reach(Control, Unattended, false, SecureDesktopLevel.UacWhenAsked));
        Assert.Equal(uac, Reach(View, Unattended, false, SecureDesktopLevel.UacAlways));
        Assert.Equal([RemoteDesktopKind.Normal, RemoteDesktopKind.SecurePrompt, RemoteDesktopKind.LockScreen], Reach(Control, Trusted, false, SecureDesktopLevel.LockScreen));
    }

    [Fact]
    public void Lowering_ends_only_sessions_that_lose_a_screen()
    {
        bool Ends(RemoteSessionMode mode, RemoteConsentType consent, bool allowUac, SecureDesktopLevel before, SecureDesktopLevel after)
            => SecureDesktopRules.EndsOnLowering(mode, consent, allowUac, before, after);
        // 只看、点同意的：本来就只有平常的桌面
        Assert.False(Ends(View, Prompt, false, SecureDesktopLevel.LockScreen, SecureDesktopLevel.None));
        // 点同意、没勾：同上
        Assert.False(Ends(Control, Prompt, false, SecureDesktopLevel.LockScreen, SecureDesktopLevel.None));
        // 点同意、勾了：降到 UacWhenAsked 以下才结束
        Assert.False(Ends(Control, Prompt, true, SecureDesktopLevel.LockScreen, SecureDesktopLevel.UacWhenAsked));
        Assert.True(Ends(Control, Prompt, true, SecureDesktopLevel.UacWhenAsked, SecureDesktopLevel.None));
        // PIN：少了锁屏、少了 UAC 都结束；本来就用不上的那一级降了不结束
        Assert.True(Ends(Control, Unattended, false, SecureDesktopLevel.LockScreen, SecureDesktopLevel.UacAlways));
        Assert.True(Ends(View, Unattended, false, SecureDesktopLevel.UacAlways, SecureDesktopLevel.UacWhenAsked));
        Assert.False(Ends(Control, Unattended, false, SecureDesktopLevel.UacWhenAsked, SecureDesktopLevel.None));
        // 没变、放开了：不结束
        Assert.False(Ends(Control, Trusted, false, SecureDesktopLevel.UacAlways, SecureDesktopLevel.UacAlways));
        Assert.False(Ends(Control, Trusted, false, SecureDesktopLevel.None, SecureDesktopLevel.LockScreen));
    }
}
