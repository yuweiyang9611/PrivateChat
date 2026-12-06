using PrivateChat.Agent.Session;

namespace PrivateChat.Api.Tests;

/// <summary>快速线路刚接通、控制端还没出画面时先编小画面：不超过 960×600、按屏幕等比缩，本来就更小的不动；预算、码率封顶。</summary>
public class LineStartTests
{
    [Theory]
    [InlineData(1920, 1080, 1920, 1080, 960, 540)]
    [InlineData(1920, 1080, 1280, 720, 960, 540)]
    [InlineData(1920, 1200, 1920, 1200, 960, 600)]
    [InlineData(2560, 1440, 1920, 1080, 960, 540)]
    public void Shrinks_to_the_small_box_keeping_the_screen_shape(int screenW, int screenH, int normalW, int normalH, int w, int h)
        => Assert.Equal((w, h), LineStart.Size((normalW, normalH), screenW, screenH));

    [Theory]
    [InlineData(1920, 1080, 960, 540)]
    [InlineData(1920, 1080, 800, 450)]
    [InlineData(1280, 720, 640, 360)]
    public void Already_small_pictures_stay_as_they_are(int screenW, int screenH, int normalW, int normalH)
        => Assert.Equal((normalW, normalH), LineStart.Size((normalW, normalH), screenW, screenH));

    [Fact]
    public void Budget_and_bitrate_are_capped_but_never_raised()
    {
        Assert.Equal(LineStart.BudgetBytes, LineStart.Budget(200_000));
        Assert.Equal(9_000, LineStart.Budget(9_000));
        Assert.Equal(LineStart.MaxKbps, LineStart.Kbps(6_000));
        Assert.Equal(250, LineStart.Kbps(250));
    }
}
