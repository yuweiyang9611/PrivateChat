using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests
{
    public class ScreenCaptureTests
    {
        [Fact]
        public void Denial_retry_uses_the_current_validated_output_when_the_old_one_disappears()
        {
            var old = new ScreenInfo(0, new(0, 0, 2, 2), true, @"\\.\DISPLAY1");
            var next = new ScreenInfo(1, new(0, 0, 4, 4), true, @"\\.\DISPLAY2");
            var unknown = next with { DeviceName = @"\\.\DISPLAY3" };
            using var source = new ScreenCapture(ScreenCaptures.CaptureMode.Auto, new HashSet<string> { old.DeviceName!, next.DeviceName! });
            source.DesktopChanged(3, RemoteDesktopKind.Unknown);
            Assert.Null(ScreenCaptures.SelectScreen([], 0));
            Assert.Same(old, source.DenialTarget([], 0, old));
            Assert.Same(next, source.DenialTarget([next], 0, old));
            Assert.Same(old, source.DenialTarget([unknown], 0, old));
        }

        [Fact]
        public void Reopening_duplication_without_an_image_does_not_resume_a_paused_desktop()
        {
            var screen = new ScreenInfo(0, new(0, 0, 2, 2), true, @"\\.\DISPLAY1");
            var dxgi = new DxgiScreenSource();
            using var source = new ScreenCapture(ScreenCaptures.CaptureMode.Dxgi, new HashSet<string>(), dxgi);
            source.DesktopChanged(2, RemoteDesktopKind.Unknown);
            source.Capture(screen, 2, 2);
            Assert.False(ScreenCaptures.Recovered(source, 2));
            dxgi.CaptureProblem = null;
            dxgi.WaitingForImage = true;
            source.Capture(screen, 2, 2);
            Assert.False(source.SecureDesktop);
            Assert.False(ScreenCaptures.Recovered(source, 2));
            dxgi.WaitingForImage = false;
            source.Capture(screen, 2, 2);
            Assert.False(ScreenCaptures.Recovered(source, 3));
            Assert.True(ScreenCaptures.Recovered(source, 2));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Denial_retry_waits_for_the_output_and_recovers_on_the_same_dxgi_source(bool service)
        {
            var screen = new ScreenInfo(0, new(0, 0, 2, 2), true, @"\\.\DISPLAY1");
            var dxgi = new DxgiScreenSource();
            using var source = new ScreenCapture(ScreenCaptures.CaptureMode.Dxgi, new HashSet<string>(), dxgi);
            if (service) source.DesktopChanged(1, RemoteDesktopKind.Unknown);
            source.Capture(screen, 2, 2);
            Assert.True(source.SecureDesktop);

            dxgi.CaptureProblem = "找不到显示器输出 DISPLAY1";
            source.RetryAfterDenial();
            Assert.Equal(1, dxgi.ReopenForDenialCalls);
            for (var retry = 0; retry < 12; retry++)
            {
                Assert.Equal(FrameFormat.Nv12, source.Capture(screen, 2, 2).Format);
                Assert.True(source.SecureDesktop);
                Assert.Equal("DXGI", source.Name);
                Assert.Equal(-1, source.ContentEpoch);
                Assert.Equal(dxgi.CaptureProblem, source.LastProblem);
            }

            // 持续被拒期间按退避再次触发重建，应继续调用同一 DXGI 来源重枚举而不回退 GDI。
            source.RetryAfterDenial();
            Assert.Equal(2, dxgi.ReopenForDenialCalls);
            Assert.Equal(FrameFormat.Nv12, source.Capture(screen, 2, 2).Format);
            Assert.True(source.SecureDesktop);
            Assert.Equal("DXGI", source.Name);

            dxgi.CaptureProblem = null;
            Assert.Equal(FrameFormat.Nv12, source.Capture(screen, 2, 2).Format);
            Assert.False(source.SecureDesktop);
            Assert.Equal("DXGI", source.Name);
            Assert.Equal(service ? 1 : -1, source.ContentEpoch);
        }

        [Fact]
        public void Denial_retry_with_unsupported_duplication_falls_back_to_gdi_for_the_session()
        {
            var screen = new ScreenInfo(0, new(0, 0, 2, 2), true, @"\\.\DISPLAY1");
            var dxgi = new DxgiScreenSource { ReopenFailure = "DuplicateOutput：DXGI_ERROR_UNSUPPORTED" };
            using var source = new ScreenCapture(ScreenCaptures.CaptureMode.Dxgi, new HashSet<string>(), dxgi);
            source.DesktopChanged(1, RemoteDesktopKind.Normal);
            source.Capture(screen, 2, 2);
            Assert.True(source.SecureDesktop);

            source.RetryAfterDenial();
            Assert.Equal(1, dxgi.ReopenForDenialCalls);
            Assert.True(dxgi.Disposed);
            Assert.False(source.SecureDesktop);
            Assert.Equal(dxgi.ReopenFailure, source.LastProblem);
            Assert.Equal(1, source.CaptureDeniedCount);
            source.DesktopChanged(2, RemoteDesktopKind.Normal);
            Assert.Equal(FrameFormat.Bgra, source.Capture(screen, 2, 2).Format);
            Assert.Equal($"GDI（桌面复制不能用：{dxgi.ReopenFailure}）", source.Name);
            source.RetryAfterDenial();
            Assert.Equal(1, dxgi.ReopenForDenialCalls);
        }

        [Theory]
        [InlineData(RemoteDesktopKind.Unknown, false)]
        [InlineData(RemoteDesktopKind.SignIn, false)]
        [InlineData(RemoteDesktopKind.Normal, false)]
        [InlineData(RemoteDesktopKind.SecurePrompt, true)]
        [InlineData(RemoteDesktopKind.LockScreen, true)]
        public void Denied_duplication_only_uses_temporary_gdi_on_recognized_secure_desktops(RemoteDesktopKind kind, bool useGdi)
        {
            var screen = new ScreenInfo(0, new(0, 0, 2, 2), true, "DISPLAY1");
            using var source = new ScreenCapture(ScreenCaptures.CaptureMode.Dxgi, new HashSet<string>());
            source.DesktopChanged(1, RemoteDesktopKind.Normal);
            source.Capture(screen, 2, 2);
            Assert.True(source.SecureDesktop);

            source.DesktopChanged(2, kind);
            for (var retry = 0; retry < 12; retry++)
            {
                source.Capture(screen, 2, 2);
                Assert.Equal(!useGdi, source.SecureDesktop);
                Assert.Equal(useGdi, source.Name == ScreenCapture.TemporaryGdi);
                Assert.Equal(useGdi ? 2 : -1, source.ContentEpoch);
            }
        }
    }
}

// 测试项目跨平台编译 ScreenCapture，只有下层的 Windows 抓屏实现换成替身。
namespace PrivateChat.Agent.Video
{
    internal sealed class DxgiScreenSource : IDisposable
    {
        public string Name => "DXGI";
        public bool WaitingForImage { get; set; }
        public bool HasDesktopImage => CaptureProblem is null && !WaitingForImage;
        public bool SecureDesktop => Denied;
        public bool Denied { get; private set; }
        public string? CaptureProblem { get; set; } = "DuplicateOutput1：E_ACCESSDENIED";
        public string? Problem => Denied ? CaptureProblem : null;
        public string? LastProblem { get; private set; }
        public int CaptureDeniedCount { get; private set; }
        public int ReopenForDenialCalls { get; private set; }
        public string? ReopenFailure { get; init; }
        public bool Disposed { get; private set; }
        public void DesktopChanged() => Denied = false;
        public void ReopenForDenial()
        {
            ReopenForDenialCalls++;
            if (ReopenFailure is not null) throw new CaptureFallbackException(ReopenFailure);
        }
        public CapturedFrame Capture(ScreenInfo screen, int width, int height)
        {
            Denied = CaptureProblem is not null;
            if (CaptureProblem is not null) LastProblem = CaptureProblem;
            if (CaptureProblem == "DuplicateOutput1：E_ACCESSDENIED") CaptureDeniedCount++;
            return new([], width, height, width, FrameFormat.Nv12);
        }
        public (int VendorId, string Adapter)? Adapter(string name) => null;
        public int AdapterVendorId(ScreenInfo screen) => 0;
        public bool LocalPointer { get; private set; }
        public bool ReportsPointer => true;
        public PointerSnapshot Pointer { get; set; }
        public void SetLocalPointer(bool local) => LocalPointer = local;
        public void PollPointer(ScreenInfo screen, int width, int height) { }
        public void Dispose() => Disposed = true;
    }

    internal sealed class GdiScreenSource : IDisposable
    {
        public const string GdiName = "GDI";
        public int ContentEpoch { get; private set; } = -1;
        public IReadOnlyList<ScreenInfo> Screens() => [];
        public void DesktopChanged(int epoch, RemoteDesktopKind kind) => ContentEpoch = epoch;
        public CapturedFrame Capture(ScreenInfo screen, int width, int height) => new([], width, height, width * 4);
        public bool LocalPointer { get; private set; }
        public bool ReportsPointer => true;
        public PointerSnapshot Pointer { get; set; }
        public void SetLocalPointer(bool local) => LocalPointer = local;
        public void PollPointer(ScreenInfo screen, int width, int height) { }
        public void Dispose() { }
    }

    internal sealed class CaptureFallbackException(string message) : Exception(message);
}
