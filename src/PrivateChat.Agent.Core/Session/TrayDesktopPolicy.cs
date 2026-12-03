using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

internal enum ForegroundConsentState { Unknown, NotConsent, Consent }

internal readonly record struct TrayDesktopDecision(bool Locked, bool Denied, RemoteDesktopKind Kind)
{
    public bool Allowed => !Locked && !Denied;
    public RemoteDesktopReason Reason => Allowed ? RemoteDesktopReason.None : RemoteDesktopReason.Unknown;
}

internal static class TrayDesktopPolicy
{
    public static TrayDesktopDecision Evaluate(bool realScreen, string? desktopName, bool? unlocked,
        ForegroundConsentState foreground, bool sourceSecureDesktop)
    {
        if (!realScreen) return new(false, false, RemoteDesktopKind.Normal);
        if (unlocked == false) return new(true, false, RemoteDesktopKind.LockScreen);
        if (foreground == ForegroundConsentState.Consent ||
            string.Equals(desktopName, DesktopPolicy.WinlogonDesktop, StringComparison.OrdinalIgnoreCase))
            return new(true, false, RemoteDesktopKind.SecurePrompt);
        if (unlocked != true || foreground != ForegroundConsentState.NotConsent ||
            !string.Equals(desktopName, DesktopPolicy.DefaultDesktop, StringComparison.OrdinalIgnoreCase))
            return new(true, false, RemoteDesktopKind.Unknown);
        return sourceSecureDesktop ? new(false, true, RemoteDesktopKind.Unknown) : new(false, false, RemoteDesktopKind.Normal);
    }
}
