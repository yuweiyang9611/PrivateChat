using System.Drawing;
using System.Text.Json;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Input;

// 这个文件不碰 Windows（测试项目把它直接编进去）。SendInput 那一层在 SendInputSink.cs。

/// <summary>真正把键鼠送进系统的那一层（SendInput，或测试时写日志）。坐标是虚拟桌面上的物理像素。</summary>
public interface IInputSink
{
    void MouseMove(int x, int y);
    void MouseButton(RemoteMouseButton button, bool down);
    void Wheel(int dx, int dy);
    void Key(ushort scanCode, bool down);
    void Text(string text);
}

/// <summary>
/// 控制端发来的输入 → 系统输入：归一化坐标按当前画面所在的显示器换算到虚拟桌面；
/// 记住按下没松开的键和鼠标键，控制端失焦、断开、会话结束时全部松开（不留"卡住的 Ctrl"）。
/// filter：服务模式的工作进程里才有（<see cref="InputTargetFilter"/>，管理员权限的窗口不收按下、滚轮、文字、特殊键）；
/// 被挡掉的按下不记下（全部松开时不去松它），它的松开照样发出去。普通模式是 null，和以前一样。
/// </summary>
public sealed class InputController(IInputSink sink, InputTargetFilter? filter = null)
{
    private readonly HashSet<ushort> _keys = [];
    private readonly HashSet<RemoteMouseButton> _buttons = [];
    /// <summary>按下被 filter 挡掉的鼠标键：它的松开照样发（没有 filter 时一直是空的）。</summary>
    private readonly HashSet<RemoteMouseButton> _dropped = [];
    private readonly Lock _gate = new();

    // 常用扫描码（集合 1；0xE0 前缀的是扩展键）
    private const ushort Ctrl = 0x1D, Shift = 0x2A, Alt = 0x38, Tab = 0x0F, Esc = 0x01, LeftWin = 0xE05B, PrintScreen = 0xE037;

    public void MouseMove(Rectangle screen, float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return;
        var px = screen.X + (int)Math.Round(Math.Clamp(x, 0f, 1f) * (screen.Width - 1));
        var py = screen.Y + (int)Math.Round(Math.Clamp(y, 0f, 1f) * (screen.Height - 1));
        filter?.Moved(px, py);
        sink.MouseMove(px, py);
    }

    public void MouseButton(RemoteMouseButton button, bool down)
    {
        var allowed = !down || filter is null || filter.Allows(InputEventKind.ButtonDown);
        lock (_gate)
        {
            if (down)
            {
                if (!allowed)
                {
                    _dropped.Add(button);
                    return;
                }
                _dropped.Remove(button);
                _buttons.Add(button);
            }
            else
            {
                var pressed = _buttons.Remove(button);
                var dropped = _dropped.Remove(button);
                if (!pressed && !dropped) return; // 没按下过的松开：忽略（避免凭空多一次点击）
            }
        }
        sink.MouseButton(button, down);
    }

    public void Wheel(short dx, short dy)
    {
        if ((dx != 0 || dy != 0) && (filter is null || filter.Allows(InputEventKind.Wheel))) sink.Wheel(dx, dy);
    }

    public void Key(ushort scanCode, bool down)
    {
        if (scanCode == 0) return;
        if (down && filter is not null && !filter.Allows(InputEventKind.KeyDown)) return; // 挡掉的按下不记下；松开照样发（下面）
        lock (_gate)
        {
            if (down) _keys.Add(scanCode);
            else _keys.Remove(scanCode); // 自动重复的按下、多余的松开都原样转发，系统能处理
        }
        sink.Key(scanCode, down);
    }

    public void Text(string text)
    {
        if (text.Length > 0 && (filter is null || filter.Allows(InputEventKind.Text))) sink.Text(text);
    }

    /// <summary>
    /// 浏览器拦不住的组合键，由控制端工具栏按钮触发。返回 false 表示做不到（Ctrl+Alt+Del 只有系统服务能发）。
    /// 被 filter 挡掉时返回 true（已经经 <see cref="InputTargetFilter.Blocked"/> 告诉控制端了，不是"做不到"）。
    /// </summary>
    public bool Special(RemoteSpecialKey key)
    {
        if (filter is not null && key is (RemoteSpecialKey.Win or RemoteSpecialKey.PrintScreen or RemoteSpecialKey.TaskManager or RemoteSpecialKey.AltTab)
            && !filter.Allows(InputEventKind.Special))
            return true;
        switch (key)
        {
            case RemoteSpecialKey.Win:
                Tap(LeftWin);
                return true;
            case RemoteSpecialKey.PrintScreen:
                Tap(PrintScreen);
                return true;
            case RemoteSpecialKey.TaskManager:
                Chord(Ctrl, Shift, Esc);
                return true;
            case RemoteSpecialKey.AltTab:
                Chord(Alt, Tab);
                return true;
            default:
                return false;
        }
    }

    private void Tap(ushort scan)
    {
        sink.Key(scan, true);
        sink.Key(scan, false);
    }

    private void Chord(params ushort[] scans)
    {
        foreach (var s in scans) sink.Key(s, true);
        for (var i = scans.Length - 1; i >= 0; i--) sink.Key(scans[i], false);
    }

    /// <summary>松开记着的（真发出去了的）按下；被挡掉的那些本来就没按下去。</summary>
    public void ReleaseAll()
    {
        List<ushort> keys;
        List<RemoteMouseButton> buttons;
        lock (_gate)
        {
            keys = [.. _keys];
            buttons = [.. _buttons];
            _keys.Clear();
            _buttons.Clear();
            _dropped.Clear();
        }
        foreach (var k in keys) sink.Key(k, false);
        foreach (var b in buttons) sink.MouseButton(b, false);
    }
}

/// <summary>测试用：不碰真实键鼠，每个输入写一行 JSON（e2e 读这个文件断言）。</summary>
public sealed class DryRunInputSink(string path) : IInputSink
{
    private readonly Lock _gate = new();

    private void Log(object entry)
    {
        lock (_gate) File.AppendAllText(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
    }

    public void MouseMove(int x, int y) => Log(new { t = "move", x, y });
    public void MouseButton(RemoteMouseButton button, bool down) => Log(new { t = "button", button = button.ToString(), down });
    public void Wheel(int dx, int dy) => Log(new { t = "wheel", dx, dy });
    public void Key(ushort scanCode, bool down) => Log(new { t = "key", scan = scanCode, down });
    public void Text(string text) => Log(new { t = "text", text });
}
