using PrivateChat.Agent.Session;

namespace PrivateChat.Api.Tests;

public class CaptureDenialWarningTests
{
    [Fact]
    public void Continuous_denial_retries_after_ten_then_thirty_then_sixty_seconds()
    {
        var warning = new CaptureDenialWarning();
        const long start = 50_000;
        Assert.False(warning.Observe(true, start).Retry);
        var now = start;
        var attempt = 0;
        foreach (var delay in new[] { 10, 30, 60, 60, 60 })
        {
            now += delay * 1000;
            Assert.Equal(default, warning.Observe(true, now - 1));
            attempt++;
            Assert.Equal(new CaptureDenialAction(attempt == 1, attempt, delay), warning.Observe(true, now));
            Assert.Equal(default, warning.Observe(true, now));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovery_or_explicit_reset_starts_a_new_episode_but_preserves_the_session_warning(bool disconnected)
    {
        var warning = new CaptureDenialWarning();
        warning.Observe(true, 0);
        Reset(9_999);
        Assert.Equal(default, warning.Observe(true, 20_000));
        Assert.Equal(default, warning.Observe(true, 29_999));
        Assert.Equal(new CaptureDenialAction(true, 1, 10), warning.Observe(true, 30_000));
        Assert.Equal(new CaptureDenialAction(false, 2, 30), warning.Observe(true, 60_000));
        Reset(70_000);
        Assert.Equal(default, warning.Observe(true, 200_000));
        Assert.Equal(default, warning.Observe(true, 209_999));
        Assert.Equal(new CaptureDenialAction(false, 1, 10), warning.Observe(true, 210_000));
        Assert.Equal(new CaptureDenialAction(false, 2, 30), warning.Observe(true, 240_000));

        void Reset(long now)
        {
            if (disconnected) warning.ResetInterval();
            else Assert.Equal(default, warning.Observe(false, now));
        }
    }

    [Fact]
    public void A_late_poll_performs_one_retry_and_waits_the_full_delay_before_the_next()
    {
        var warning = new CaptureDenialWarning();
        warning.Observe(true, 0);
        Assert.Equal(new CaptureDenialAction(true, 1, 10), warning.Observe(true, 180_000));
        Assert.Equal(default, warning.Observe(true, 209_999));
        Assert.Equal(new CaptureDenialAction(false, 2, 30), warning.Observe(true, 210_000));
    }
}
