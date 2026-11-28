using PrivateChat.Agent.Service;
using PrivateChat.Agent.Ui;
using Xunit;

namespace PrivateChat.Api.Tests;

public class AgentFirstRunTests
{
    /// <summary>2026-11-27 虚拟机第三轮：装成系统服务没成时，首次运行窗口、托盘都要用一小句话说清原因。</summary>
    [Fact]
    public void A_failed_service_install_is_explained_in_one_short_sentence()
    {
        var reported = "没能把设置交给系统服务：读写文件或注册表时出错（0x80070522）。\r\n详细记录在「事件查看器 → Windows 日志 → 应用程序」里（来源 PrivateChatAgent）。";
        Assert.Equal("读写文件或注册表时出错（0x80070522）", FirstRunRules.ShortReason(reported, InstallerExit.HandoverFailed));
        Assert.Equal("读写文件或注册表时出错（0x80070522）", FirstRunRules.FailureReason(InstallerExit.HandoverFailed, InstallerExit.HandoverFailed, reported));
        var fellBack = FirstRunRules.FellBackToUser(FirstRunRules.FailureReason(InstallerExit.HandoverFailed, InstallerExit.HandoverFailed, reported));
        Assert.StartsWith("没能装成系统服务：读写文件或注册表时出错（0x80070522）。", fellBack);
        Assert.Contains("现在先只在这个账户里运行", fellBack);
        Assert.Contains("「装成系统服务…」", fellBack);
        // 只有退出码的说法、没有冒号、什么都没有
        Assert.Equal("没能把设置交给系统服务", FirstRunRules.ShortReason("没能把设置交给系统服务", InstallerExit.HandoverFailed));
        Assert.Equal(InstallerExit.Message(InstallerExit.ServiceStartFailed), FirstRunRules.ShortReason(null, InstallerExit.ServiceStartFailed));
        Assert.Equal(InstallerExit.Message(InstallerExit.Failed), FirstRunRules.ShortReason("  ", InstallerExit.Failed));
    }

    /// <summary>2026-11-27 虚拟机第五轮：只说"（已取消）"看不出是哪一步没点，分开说。</summary>
    [Fact]
    public void A_cancelled_service_install_says_which_step_was_not_confirmed()
    {
        // Windows 的管理员确认点了"否"：安装窗口没打开，没有回执
        Assert.Equal("Windows 弹出的管理员确认没有点「是」", FirstRunRules.FailureReason(InstallerExit.Cancelled, null, InstallerExit.Message(InstallerExit.Cancelled)));
        // 安装窗口点了「取消」或放着没点：回执是"已取消"
        Assert.Equal("安装窗口点了「取消」，或者放着没点、过两分钟自己关了",
            FirstRunRules.FailureReason(InstallerExit.Cancelled, InstallerExit.Cancelled, InstallerExit.Message(InstallerExit.Cancelled)));
        // 安装出错：用安装窗口自己说的原因
        Assert.Equal("系统服务没能启动", FirstRunRules.FailureReason(InstallerExit.ServiceStartFailed, InstallerExit.ServiceStartFailed, null));
        Assert.DoesNotContain("已取消", FirstRunRules.FellBackToUser(FirstRunRules.FailureReason(InstallerExit.Cancelled, null, null)));
    }

    /// <summary>
    /// 2026-11-28 虚拟机第七轮：首次运行没装成时叫人去点托盘里的「装成系统服务…」，可没配对的托盘里没有这一项（配好对才有）。
    /// </summary>
    [Fact]
    public void Fallback_message_says_to_add_the_pc_with_the_device_code_before_the_tray_item_exists()
    {
        var text = FirstRunRules.FellBackToUser(FirstRunRules.FailureReason(InstallerExit.Cancelled, null, null));
        var code = text.IndexOf("先用设备码在网页上把这台电脑添加好", StringComparison.Ordinal);
        var item = text.IndexOf("「装成系统服务…」", StringComparison.Ordinal);
        Assert.True(code >= 0 && item > code, text);
        Assert.Contains("现在先只在这个账户里运行，远程协助照样能用。", text);
    }

    /// <summary>2026-11-28 虚拟机第七轮：托盘里装成系统服务，UAC 点"否"以后什么都不说；安装窗口取消、放着没点也一样。</summary>
    [Fact]
    public void Tray_switch_that_was_not_confirmed_says_nothing_changed_and_it_can_be_tried_again()
    {
        var declined = FirstRunRules.TraySwitchFailed(InstallerExit.Cancelled, null, InstallerExit.Message(InstallerExit.Cancelled));
        Assert.StartsWith("没有装成系统服务：Windows 弹出的管理员确认没有点「是」。", declined);
        Assert.Contains("什么都没改", declined);
        Assert.Contains("照旧只在这个账户里运行", declined);
        Assert.Contains("再在托盘菜单里选「装成系统服务…」", declined);
        var cancelled = FirstRunRules.TraySwitchFailed(InstallerExit.Cancelled, InstallerExit.Cancelled, InstallerExit.Message(InstallerExit.Cancelled));
        Assert.StartsWith("没有装成系统服务：安装窗口点了「取消」，或者放着没点、过两分钟自己关了。", cancelled);
        Assert.Contains("什么都没改", cancelled);
        // 真出错的照旧说原因，不说"什么都没改"
        var failed = FirstRunRules.TraySwitchFailed(InstallerExit.ServiceStartFailed, InstallerExit.ServiceStartFailed, "没能把设置交给系统服务：系统服务没能启动。");
        Assert.Equal("没能装成系统服务（系统服务没能启动）。这台电脑照旧只在这个账户里运行。", failed);
    }

    [Theory]
    [InlineData(FirstRunOffer.Offer)]
    [InlineData(FirstRunOffer.Disabled)]
    [InlineData(FirstRunOffer.AlreadyConfigured)]
    [InlineData(FirstRunOffer.Reset)]
    [InlineData(FirstRunOffer.NotSingleFile)]
    [InlineData(FirstRunOffer.BadSignature)]
    [InlineData(FirstRunOffer.ServicePresent)]
    [InlineData(FirstRunOffer.NotConsole)]
    [InlineData(FirstRunOffer.NetworkDrive)]
    [InlineData(FirstRunOffer.RemovableDrive)]
    [InlineData(FirstRunOffer.SubstitutedDrive)]
    [InlineData(FirstRunOffer.OtherDrive)]
    [InlineData(FirstRunOffer.Busy)]
    public void AvailabilityChecksEachCondition(object reason)
    {
        var expected = (FirstRunOffer)reason;
        var drive = expected switch
        {
            FirstRunOffer.NetworkDrive => DriveType.Network,
            FirstRunOffer.RemovableDrive => DriveType.Removable,
            FirstRunOffer.OtherDrive => DriveType.Unknown,
            _ => DriveType.Fixed,
        };
        Assert.Equal(expected, FirstRunRules.Availability(
            enabled: expected != FirstRunOffer.Disabled,
            hasToken: expected == FirstRunOffer.AlreadyConfigured,
            isReset: expected == FirstRunOffer.Reset,
            singleFile: expected != FirstRunOffer.NotSingleFile,
            signed: expected != FirstRunOffer.BadSignature,
            servicePresent: expected == FirstRunOffer.ServicePresent,
            atConsole: expected != FirstRunOffer.NotConsole,
            drive, substituted: expected == FirstRunOffer.SubstitutedDrive, busy: expected == FirstRunOffer.Busy));
    }

    [Theory]
    [InlineData(ElevationKind.Full, "在安装窗口")]
    [InlineData(ElevationKind.Limited, "如果 Windows 弹出确认窗口，请点「是」。")]
    [InlineData(ElevationKind.Standard, "需要家里管电脑的人输入管理员密码。")]
    public void ServiceRemainsPrimaryAtEachElevation(object elevation, string expectedStart)
    {
        var choice = FirstRunRules.Choice((ElevationKind)elevation);
        Assert.Equal("装成系统服务（推荐）", choice.Primary);
        Assert.Equal("只在这个账户里运行（不用管理员）", choice.Secondary);
        Assert.StartsWith(expectedStart, choice.Instructions);
        Assert.EndsWith("在安装窗口核对服务器和发起安装的账户，再点「安装」。", choice.Instructions);
    }

    [Theory]
    [InlineData(InstallerExit.Ok, false, true, null, InstallerExit.Ok, false, FirstRunOutcome.Committed)]
    [InlineData(InstallerExit.Cancelled, true, false, null, null, true, FirstRunOutcome.Resume)]
    [InlineData(InstallerExit.Cancelled, true, true, InstallerExit.Cancelled, null, false, FirstRunOutcome.Resume)]
    [InlineData(InstallerExit.Failed, true, false, null, null, false, FirstRunOutcome.Resume)]
    [InlineData(InstallerExit.Failed, true, true, null, null, true, FirstRunOutcome.Stuck)]
    [InlineData(InstallerExit.Failed, true, true, null, InstallerExit.Failed, false, FirstRunOutcome.Stuck)]
    [InlineData(InstallerExit.Failed, true, true, InstallerExit.Failed, InstallerExit.Failed, false, FirstRunOutcome.Resume)]
    [InlineData(InstallerExit.Signature, true, true, InstallerExit.Signature, null, true, FirstRunOutcome.Resume)]
    [InlineData(InstallerExit.Failed, true, true, InstallerExit.Failed, null, false, FirstRunOutcome.Stuck)]
    [InlineData(InstallerExit.Failed, false, true, InstallerExit.Failed, InstallerExit.Failed, false, FirstRunOutcome.Stuck)]
    [InlineData(InstallerExit.RollbackIncomplete, true, true, InstallerExit.RollbackIncomplete, InstallerExit.RollbackIncomplete, false, FirstRunOutcome.Stuck)]
    public void FallbackRequiresConfirmedRemovalAndRollback(int code, bool noService, bool payloadRequested,
        int? receipt, int? transactionOutcome, bool noTransaction, object outcome) =>
        Assert.Equal((FirstRunOutcome)outcome,
            FirstRunRules.Outcome(HandoverResult.FromCode(code), noService, payloadRequested, receipt, transactionOutcome, noTransaction));

    [Fact]
    public void First_setup_resumes_after_verified_rollback_when_the_receipt_was_lost()
    {
        var result = HandoverResult.FromCode(InstallerExit.HandoverFailed) with { RolledBack = true };
        Assert.Equal(FirstRunOutcome.Resume, FirstRunRules.Outcome(result, true, true, null, 5, false));
        Assert.Equal(FirstRunOutcome.Stuck, FirstRunRules.Outcome(result, false, true, null, 5, false));
    }

    [Theory]
    [InlineData("https://example.org/", "https://example.org:443")]
    [InlineData("HTTPS://Example.ORG:8443/tenant/a?key=value", "https://example.org:8443/tenant/a")]
    [InlineData("http://[::1]/tenant", "http://[::1]:80/tenant")]
    [InlineData("PCA1.@@", "")]
    [InlineData("", "")]
    public void SetupPreviewShowsTheCanonicalAddress(string input, string expected) =>
        Assert.Equal(expected, FirstRunRules.SetupAddress(input));

    [Fact]
    public void SetupPreviewRejectsOversizedInputBeforeTrimming() =>
        Assert.Empty(FirstRunRules.SetupAddress("https://example.org/" + new string(' ', FirstRunRules.MaxSetupChars)));

    [Fact]
    public void SetupPreviewDecodesTheAddressFromTheSetupCode()
    {
        var json = System.Text.Encoding.UTF8.GetBytes("""{"v":1,"url":"https://example.org/family","id":"id","secret":"secret"}""");
        var code = "PCA1." + Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal("https://example.org:443/family", FirstRunRules.SetupAddress(code));
    }
}
