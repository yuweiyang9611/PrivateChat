using System.Runtime.InteropServices;
using System.Security.Principal;
using PrivateChat.Agent.Ui;

namespace PrivateChat.Agent.Platform;

internal static class Elevation
{
    internal static ElevationKind Current()
    {
        const int tokenElevationType = 18, limited = 3;
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return ElevationKind.Full;
        return GetTokenInformation(identity.AccessToken, tokenElevationType, out int type, sizeof(int), out _) && type == limited
            ? ElevationKind.Limited : ElevationKind.Standard;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token, int informationClass,
        out int information, int length, out int returnedLength);
}
