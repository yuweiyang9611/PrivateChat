using System.Text.Json.Nodes;
using PrivateChat.Agent.Ui;

namespace PrivateChat.Agent.Service;

/// <summary>界面进程这边：锁屏、多久没人动键鼠、给电脑前的人的那段话、剪贴板作废编号（见 HelperBridge.LockScreen.cs）。</summary>
internal static partial class HelperProcess
{
    /// <summary>服务说的剪贴板作废编号（只增）：带着更小编号的写入是换界面之前的，不写。</summary>
    private static int _clipboardEpoch;

    private static async Task WriteClipboardAsync(IAgentUi ui, JsonObject message)
    {
        var text = message["text"]?.GetValue<string>() ?? "";
        if (message["epoch"]?.GetValue<int>() is not { } epoch)
        {
            await ui.WriteClipboardAsync(text);
            return;
        }
        Raise(epoch);
        // 真写之前（托盘是在界面线程上）再对一次：这中间服务说作废了就不写
        await ui.WriteClipboardAsync(text, () => Volatile.Read(ref _clipboardEpoch) <= epoch);
    }

    private static void Raise(int epoch)
    {
        var current = Volatile.Read(ref _clipboardEpoch);
        while (epoch > current)
        {
            var seen = Interlocked.CompareExchange(ref _clipboardEpoch, epoch, current);
            if (seen == current) return;
            current = seen;
        }
    }

    private static async Task<JsonObject?> HandleLockScreen(IAgentUi ui, string cmd, JsonObject message)
    {
        var screen = ui as ILockScreenUi;
        switch (cmd)
        {
            case "clipboardEpoch":
                if (message["epoch"]?.GetValue<int>() is { } epoch) Raise(epoch);
                return null;
            case "lock":
                return new JsonObject { ["ok"] = screen is not null && await screen.LockWorkstationAsync() };
            case "lastInput":
                return new JsonObject { ["idleMs"] = screen?.IdleMs() };
            default:
                if (screen is not null) await screen.ShowRemoteNoticeAsync(message["text"]?.GetValue<string>() ?? "", CancellationToken.None);
                return new JsonObject { ["seen"] = screen is not null };
        }
    }
}
