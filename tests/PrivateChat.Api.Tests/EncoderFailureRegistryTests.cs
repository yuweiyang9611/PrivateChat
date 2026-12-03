using PrivateChat.Agent.Video;

namespace PrivateChat.Api.Tests;

public class EncoderFailureRegistryTests
{
    private static List<string> PlannedNames(EncoderFailureRegistry failures, int width, int height)
        => EncoderChoice.Plan(EncoderSwitch.Hardware, [new(EncoderChoice.DisplayName("GPU"), 0, true, false)],
            [("GPU", 0), ("other", 0)], 0,
            name => failures.TryGetEncoderFailure(name, out _) || failures.TryGetSizeFailure(name, width, height, out _))
            .Select(attempt => attempt.Name).ToList();

    [Fact]
    public void FailedStartsExcludeOnlyThatSizeFromThePlanUntilAnInstanceStarts()
    {
        var failures = new EncoderFailureRegistry();
        var name = PlannedNames(failures, 1920, 1080)[0];
        var reasons = new List<string>();
        var failed = failures.Sizes.StartFirst<string, string>(name, 1920, 1080, ["adapter A", "adapter B"],
            adapter => throw new InvalidOperationException(adapter), ex => ex.Message, reasons.Add);

        Assert.Null(failed);
        Assert.Equal(["adapter A", "adapter B"], reasons);
        Assert.True(failures.TryGetSizeFailure(name, 1920, 1080, out var reason));
        Assert.Equal("adapter B", reason);
        Assert.Equal(["other"], PlannedNames(failures, 1920, 1080));
        Assert.Equal(["GPU", "other"], PlannedNames(failures, 1280, 1080));
        Assert.Equal(["GPU", "other"], PlannedNames(failures, 1920, 720));

        var started = failures.Sizes.StartFirst<string, string>(name, 1920, 1080, ["adapter B"],
            adapter => adapter, ex => ex.Message, reasons.Add);

        Assert.Equal("adapter B", started);
        Assert.False(failures.TryGetSizeFailure(name, 1920, 1080, out _));
        Assert.Equal(["GPU", "other"], PlannedNames(failures, 1920, 1080));
    }

    [Fact]
    public void RuntimeFailureWithDisplayNameExcludesEverySizeFromThePlanUntilReset()
    {
        var failures = new EncoderFailureRegistry();
        failures.MarkFailed(EncoderChoice.DisplayName("GPU"), "device removed");

        Assert.Equal(["other"], PlannedNames(failures, 1920, 1080));
        Assert.Equal(["other"], PlannedNames(failures, 1280, 720));

        failures.Reset();

        Assert.Equal(["GPU", "other"], PlannedNames(failures, 1920, 1080));
        Assert.Equal(["GPU", "other"], PlannedNames(failures, 1280, 720));
    }

    [Fact]
    public void EncoderFailureExcludesEverySizeAndReportsTheRuntimeReason()
    {
        var failures = new EncoderFailureRegistry();
        failures.MarkSizeFailed("GPU", 1920, 1080, "format rejected");
        failures.MarkFailed(EncoderChoice.DisplayName("GPU"), "device removed");

        Assert.True(failures.TryGetEncoderFailure("GPU", out var reason));
        Assert.Equal("device removed", reason);
        Assert.True(failures.IsExcluded("GPU", 1920, 1080, out reason));
        Assert.Equal("device removed", reason);
        Assert.True(failures.IsExcluded("GPU", 1280, 720, out reason));
        Assert.Equal("device removed", reason);
    }

    [Fact]
    public void SizeFailureExcludesOnlyTheMatchingEncoderWidthAndHeight()
    {
        var failures = new EncoderFailureRegistry();
        failures.MarkSizeFailed("GPU", 1920, 1080, "format rejected");

        Assert.True(failures.TryGetSizeFailure("GPU", 1920, 1080, out var reason));
        Assert.Equal("format rejected", reason);
        Assert.True(failures.IsExcluded("GPU", 1920, 1080, out reason));
        Assert.Equal("format rejected", reason);
        Assert.False(failures.IsExcluded("GPU", 1280, 1080, out _));
        Assert.False(failures.IsExcluded("GPU", 1920, 720, out _));
        Assert.False(failures.IsExcluded("other", 1920, 1080, out _));
    }

    [Fact]
    public void RegistriesKeepIndependentFailuresAndCanResetBothKinds()
    {
        var first = new EncoderFailureRegistry();
        var second = new EncoderFailureRegistry();
        first.MarkFailed("A", "device removed");
        first.MarkSizeFailed("B", 640, 480, "format rejected");
        Assert.False(second.IsExcluded("A", 640, 480, out _));
        Assert.False(second.IsExcluded("B", 640, 480, out _));

        second.MarkFailed("A", "timeout");
        first.Reset();

        Assert.False(first.IsExcluded("A", 640, 480, out _));
        Assert.False(first.IsExcluded("B", 640, 480, out _));
        Assert.True(second.IsExcluded("A", 640, 480, out var reason));
        Assert.Equal("timeout", reason);
    }
}
