using PrivateChat.Agent.Session;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 服务模式：控制台离开了工作进程的会话（切换用户、远程桌面接管）、或者自己的会话断开了就结束远程——连着两次才算，正在切换（0xFFFFFFFF）的那次不算，
/// 控制台上没人登录（自己的会话是 Connected）不算；
/// 剪贴板只在界面进程、工作进程都在现在的控制台会话里时转。
/// </summary>
public class ConsoleOwnershipTests
{
    private const uint Own = 1, Other = 3, Switching = ConsoleOwnership.NoSession;
    private const int Active = 0, Disconnected = 4, Unknown = -1;

    [Fact]
    public async Task Consent_waits_for_the_selected_session_after_each_detach()
    {
        var bridge = new ConsoleHelper<object>();
        var peer = new object();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var first = bridge.WaitAsync(Own, deadline.Token);
        bridge.Attach(Other, new());
        Assert.False(first.IsCompleted);
        bridge.Attach(Own, peer);
        Assert.Same(peer, (await first).Peer);
        bridge.Attach(Own, null);
        var replacement = bridge.WaitAsync(Own, deadline.Token);
        Assert.False(replacement.IsCompleted);
        await deadline.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replacement);
    }

    [Fact]
    public void The_console_staying_in_the_worker_session_never_ends_the_session()
    {
        var rule = new ConsoleOwnership(Own);
        for (var i = 0; i < 10; i++) Assert.False(rule.Lost(Own, Active));
    }

    [Fact]
    public void Two_consecutive_checks_on_another_session_end_it()
    {
        var rule = new ConsoleOwnership(Own);
        Assert.False(rule.Lost(Other, Active));
        Assert.True(rule.Lost(Other, Active));
        Assert.True(rule.Lost(Other, Active));
    }

    [Fact]
    public void One_bad_check_followed_by_a_good_one_is_forgotten()
    {
        var rule = new ConsoleOwnership(Own);
        Assert.False(rule.Lost(Other, Active));
        Assert.False(rule.Lost(Own, Active));
        Assert.False(rule.Lost(Other, Active));
        Assert.False(rule.Lost(Own, Active));
    }

    [Fact]
    public void A_switching_flicker_neither_counts_nor_resets()
    {
        var rule = new ConsoleOwnership(Own);
        for (var i = 0; i < 5; i++) Assert.False(rule.Lost(Switching, Unknown));
        Assert.False(rule.Lost(Other, Disconnected));
        Assert.False(rule.Lost(Switching, Disconnected));
        Assert.True(rule.Lost(Other, Disconnected));
        // 已经算结束了：之后再闪一下也还是结束
        Assert.True(rule.Lost(Switching, Disconnected));
    }

    [Theory]
    [InlineData(Disconnected)] // 快速切换用户后旧会话断开
    [InlineData(Unknown)] // 问不到：拿不准就当断开了
    [InlineData(8)] // 别的状态（Down）也算
    public void The_worker_session_being_disconnected_counts_even_on_the_console(int state)
    {
        var rule = new ConsoleOwnership(Own);
        Assert.False(rule.Lost(Own, state));
        Assert.True(rule.Lost(Own, state));
    }

    [Fact]
    public void The_sign_in_screen_on_the_worker_session_does_not_end_it()
    {
        // 控制台上没人登录（Connected）：和 0.8.13 一样停在遮罩上；有人在这个会话里登录（变成 Active）后接着远程
        var rule = new ConsoleOwnership(Own);
        for (var i = 0; i < 5; i++) Assert.False(rule.Lost(Own, ConsoleOwnership.Connected));
        for (var i = 0; i < 5; i++) Assert.False(rule.Lost(Own, Active));
    }

    [Fact]
    public void The_console_moving_to_a_sign_in_screen_in_another_session_still_ends_it()
    {
        // 切换用户：控制台换到一个没人登录的新会话（Connected 是那个会话的，自己的会话断开了）
        var rule = new ConsoleOwnership(Own);
        Assert.False(rule.Lost(Other, Disconnected));
        Assert.True(rule.Lost(Other, Disconnected));
    }

    [Theory]
    [InlineData(Own, Own, Own, true)]
    [InlineData(Other, Own, Own, false)] // 界面进程已经是新用户的了
    [InlineData(Own, Own, Other, false)] // 控制台换了人，界面进程还没换
    [InlineData(Other, Own, Other, false)]
    [InlineData(Switching, Own, Own, false)] // 没有界面进程
    [InlineData(Own, Switching, Own, false)]
    [InlineData(Switching, Switching, Switching, false)]
    public void The_clipboard_goes_through_only_when_helper_worker_and_console_agree(uint helper, uint worker, uint console, bool expected)
        => Assert.Equal(expected, ConsoleOwnership.OwnsClipboard(helper, worker, console));
}
