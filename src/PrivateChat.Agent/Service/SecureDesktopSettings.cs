using Microsoft.Win32;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

internal sealed class SecureDesktopSettings(AgentServiceHost.DevOptions? dev)
{
    internal const string Value = "SecureDesktopCeiling";
    internal const SecureDesktopLevel Default = SecureDesktopLevel.LockScreen;

    public SecureDesktopLevel Read()
    {
        if (dev is not null) return dev.Ceiling;
        try
        {
            using var key = ProductRegistry.OpenRead(ProductKey.Agent);
            return SecureDesktopRules.FromRegistry(key?.GetValue(Value));
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"读不到本机的远程上限，只允许平常桌面：{ex.Message}");
            return SecureDesktopLevel.None;
        }
    }

    public void Write(int level)
    {
        if (dev is not null || level is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(level));
        using var key = ProductRegistry.OpenWritable(ProductKey.Agent);
        key.SetValue(Value, level, RegistryValueKind.DWord);
        key.Flush();
    }

    public static SecureDesktopLevel Parse(string? value) => value switch
    {
        null or "lock" => Default,
        "none" => SecureDesktopLevel.None,
        "asked" => SecureDesktopLevel.UacWhenAsked,
        "always" => SecureDesktopLevel.UacAlways,
        _ => throw new ArgumentException("--secure-ceiling 只接受 none、asked、always 或 lock"),
    };
}
