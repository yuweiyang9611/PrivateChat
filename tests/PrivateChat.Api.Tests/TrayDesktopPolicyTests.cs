using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;
using static PrivateChat.Contracts.Remote.RemoteDesktopKind;

namespace PrivateChat.Api.Tests;

public class TrayDesktopPolicyTests
{
    [Theory]
    [InlineData("dEfAuLt", true, Normal, SecurePrompt, Unknown)]
    [InlineData("Default", false, LockScreen, LockScreen, LockScreen)]
    [InlineData("Default", null, Unknown, SecurePrompt, Unknown)]
    [InlineData("wINlOGON", true, SecurePrompt, SecurePrompt, SecurePrompt)]
    [InlineData("Winlogon", false, LockScreen, LockScreen, LockScreen)]
    [InlineData("Winlogon", null, SecurePrompt, SecurePrompt, SecurePrompt)]
    [InlineData("Other", true, Unknown, SecurePrompt, Unknown)]
    [InlineData("Other", false, LockScreen, LockScreen, LockScreen)]
    [InlineData("Other", null, Unknown, SecurePrompt, Unknown)]
    [InlineData(null, true, Unknown, SecurePrompt, Unknown)]
    [InlineData(null, false, LockScreen, LockScreen, LockScreen)]
    [InlineData(null, null, Unknown, SecurePrompt, Unknown)]
    [InlineData("", true, Unknown, SecurePrompt, Unknown)]
    [InlineData("", false, LockScreen, LockScreen, LockScreen)]
    [InlineData("", null, Unknown, SecurePrompt, Unknown)]
    public void Desktop_and_foreground_evidence_gate_only_real_screens(string? name, bool? unlocked,
        RemoteDesktopKind ordinary, RemoteDesktopKind consent, RemoteDesktopKind unidentified)
    {
        foreach (var (foreground, expected) in new[]
        {
            (ForegroundConsentState.NotConsent, ordinary), (ForegroundConsentState.Consent, consent),
            (ForegroundConsentState.Unknown, unidentified),
        })
        foreach (var sourceDenied in new[] { false, true })
        {
            var synthetic = TrayDesktopPolicy.Evaluate(false, name, unlocked, foreground, sourceDenied);
            Assert.Equal((true, false, false, Normal, RemoteDesktopReason.None),
                (synthetic.Allowed, synthetic.Locked, synthetic.Denied, synthetic.Kind, synthetic.Reason));

            var real = TrayDesktopPolicy.Evaluate(true, name, unlocked, foreground, sourceDenied);
            var denied = expected == Normal && sourceDenied;
            var allowed = expected == Normal && !sourceDenied;
            Assert.Equal((allowed, expected != Normal, denied, denied ? Unknown : expected,
                    allowed ? RemoteDesktopReason.None : RemoteDesktopReason.Unknown),
                (real.Allowed, real.Locked, real.Denied, real.Kind, real.Reason));
        }
    }
}
