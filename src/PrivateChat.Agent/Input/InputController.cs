using System.Drawing;
using System.Text.Json;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Input;

// 这个文件不碰 Windows（测试项目把它直接编进去）。SendInput 那一层在 SendInputSink.cs。

/// <summary>
/// 真正把键鼠送进系统的那一层（SendInput，或测试时写日志）。坐标是虚拟桌面上的物理像素。
/// 返回 false = 系统没把这一下全收下（SendInput 返回的个数不够：多半是这个线程不在输入桌面上）。
/// 管理员权限的窗口挡掉的（UIPI）照样返回 true，看不出来。
/// </summary>
public interface IInputSink
{
    bool MouseMove(int x, int y);
    bool MouseButton(RemoteMouseButton button, bool down);
    bool Wheel(int dx, int dy);
    bool Key(ushort scanCode, bool down);
    bool Text(string text);
}

/// <summary>
/// 控制端发来的输入 → 系统输入：归一化坐标按当前画面所在的显示器换算到虚拟桌面；
/// 记住按下没松开的键和鼠标键，控制端失焦、断开、会话结束时全部松开（不留"卡住的 Ctrl"）。
/// filter：服务模式的工作进程里才有（<see cref="InputTargetFilter"/>，管理员权限的窗口不收按下、滚轮、文字、特殊键）；
/// 被挡掉的按下不记下（全部松开时不去松它），它的松开照样发出去。普通模式是 null，和以前一样。
/// keepFailedUps：服务模式（键鼠在 <see cref="InputPump"/> 的线程上发）才开：没送进去的松开还记着，
/// 之后 <see cref="TryReleaseAll"/> 再发一次（桌面换了一下、松开没送到，不留卡住的键）。普通模式 false，和以前一样。
/// 返回 bool 的那些：false = 有没送进系统的（见 <see cref="IInputSink"/>）；挡掉的、不用发的算 true。
/// </summary>
public sealed class InputController(IInputSink sink, InputTargetFilter? filter = null, bool keepFailedUps = false)
{
    private readonly HashSet<ushort> _keys = [];
    private readonly HashSet<RemoteMouseButton> _buttons = [];
    /// <summary>按下被 filter 挡掉的鼠标键：它的松开照样发（没有 filter 时一直是空的）。</summary>
    private readonly HashSet<RemoteMouseButton> _dropped = [];
    private readonly Lock _gate = new();

    private long _delivered;

    /// <summary>
    /// 真送进系统的按键、鼠标键、滚轮、文字、特殊键一共多少下（sink 收下了的才算；挡掉的、零滚动、不用发的不算）。
    /// 服务模式拿它认"锁屏上这一下真的送进去了"。
    /// </summary>
    public long Delivered => Interlocked.Read(ref _delivered);

    private bool Count(bool sent)
    {
        if (sent) Interlocked.Increment(ref _delivered);
        return sent;
    }

    private readonly Lock _localDialog = new();
    /// <summary>电脑前正开着几个要先回答的问题（托盘的"会断开，继续吗？"）。拿着 _localDialog 读写。</summary>
    private int _questions;

    /// <summary>
    /// 电脑前开了一个要先回答的问题：先松开按着的，之后远程的键鼠、文字都丢掉，直到返回的这个被 Dispose（只算一次，
    /// 几个问题叠着时最后一个关了才恢复）。用 using 拿着，出错、提前返回也不会一直停着。
    /// </summary>
    internal IDisposable SuspendForLocalQuestion()
    {
        lock (_localDialog)
        {
            _questions++;
            ReleaseHeldInputs();
        }
        return new LocalQuestion(this);
    }

    private sealed class LocalQuestion(InputController owner) : IDisposable
    {
        private int _closed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            lock (owner._localDialog) owner._questions--;
        }
    }

    /// <summary>远程来的一下：没有问题开着才发（和开问题排成一队）。返回 false = 丢掉了。</summary>
    internal bool ApplyRemote(Action send)
    {
        lock (_localDialog)
        {
            if (_questions > 0) return false;
            send();
            return true;
        }
    }

    // 常用扫描码（集合 1；0xE0 前缀的是扩展键）
    private const ushort Ctrl = 0x1D, Shift = 0x2A, Alt = 0x38, Tab = 0x0F, Esc = 0x01, LeftWin = 0xE05B, PrintScreen = 0xE037;

    public bool MouseMove(Rectangle screen, float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return true;
        var px = screen.X + (int)Math.Round(Math.Clamp(x, 0f, 1f) * (screen.Width - 1));
        var py = screen.Y + (int)Math.Round(Math.Clamp(y, 0f, 1f) * (screen.Height - 1));
        filter?.Moved(px, py);
        return sink.MouseMove(px, py);
    }

    public bool MouseButton(RemoteMouseButton button, bool down)
    {
        var allowed = !down || filter is null || filter.Allows(InputEventKind.ButtonDown);
        var pressed = false;
        lock (_gate)
        {
            if (down)
            {
                if (!allowed)
                {
                    _dropped.Add(button);
                    return true;
                }
                _dropped.Remove(button);
                _buttons.Add(button);
            }
            else
            {
                pressed = _buttons.Remove(button);
                var dropped = _dropped.Remove(button);
                if (!pressed && !dropped) return true; // 没按下过的松开：忽略（避免凭空多一次点击）
            }
        }
        var sent = Count(sink.MouseButton(button, down));
        if (!sent && !down && pressed && keepFailedUps)
            lock (_gate) _buttons.Add(button); // 松开没送进去：还记着，全部松开时再发
        return sent;
    }

    public bool Wheel(short dx, short dy)
        => (dx == 0 && dy == 0) || (filter is not null && !filter.Allows(InputEventKind.Wheel)) || Count(sink.Wheel(dx, dy));

    public bool Key(ushort scanCode, bool down)
    {
        if (scanCode == 0) return true;
        if (down && filter is not null && !filter.Allows(InputEventKind.KeyDown)) return true; // 挡掉的按下不记下；松开照样发（下面）
        lock (_gate)
        {
            if (down) _keys.Add(scanCode);
            else _keys.Remove(scanCode); // 自动重复的按下、多余的松开都原样转发，系统能处理
        }
        return down ? Count(sink.Key(scanCode, true)) : Up(scanCode);
    }

    public bool Text(string text) => Text(text, out _);

    /// <summary>同上；blocked = true：落在管理员权限的窗口上，挡掉了（没发，返回 true）。</summary>
    public bool Text(string text, out bool blocked)
    {
        blocked = text.Length > 0 && filter is not null && !filter.Allows(InputEventKind.Text);
        return text.Length == 0 || blocked || Count(sink.Text(text));
    }

    /// <summary>
    /// 浏览器拦不住的组合键，由控制端工具栏按钮触发。返回 false 表示做不到（Ctrl+Alt+Del 只有系统服务能发）。
    /// 被 filter 挡掉时返回 true（已经经 <see cref="InputTargetFilter.Blocked"/> 告诉控制端了，不是"做不到"）。
    /// </summary>
    public bool Special(RemoteSpecialKey key) => Special(key, out _);

    /// <summary>同上；delivered = false：有没送进系统的。</summary>
    public bool Special(RemoteSpecialKey key, out bool delivered)
    {
        delivered = true;
        if (filter is not null && key is (RemoteSpecialKey.Win or RemoteSpecialKey.PrintScreen or RemoteSpecialKey.TaskManager or RemoteSpecialKey.AltTab)
            && !filter.Allows(InputEventKind.Special))
            return true;
        switch (key)
        {
            case RemoteSpecialKey.Win:
                delivered = Tap(LeftWin);
                return true;
            case RemoteSpecialKey.PrintScreen:
                delivered = Tap(PrintScreen);
                return true;
            case RemoteSpecialKey.TaskManager:
                delivered = Chord(Ctrl, Shift, Esc);
                return true;
            case RemoteSpecialKey.AltTab:
                delivered = Chord(Alt, Tab);
                return true;
            default:
                return false;
        }
    }

    private bool Tap(ushort scan)
    {
        var down = Count(sink.Key(scan, true));
        return Up(scan) && down;
    }

    private bool Chord(params ushort[] scans)
    {
        var ok = true;
        foreach (var s in scans) ok &= Count(sink.Key(s, true));
        for (var i = scans.Length - 1; i >= 0; i--) ok &= Up(scans[i]);
        return ok;
    }

    /// <summary>发一个键的松开；没送进去、又是服务模式时记下来（全部松开时再发）。</summary>
    private bool Up(ushort scan)
    {
        var sent = Count(sink.Key(scan, false));
        if (!sent && keepFailedUps)
            lock (_gate) _keys.Add(scan);
        return sent;
    }

    /// <summary>松开记着的（真发出去了的）按下；被挡掉的那些本来就没按下去。</summary>
    public void ReleaseAll()
    {
        lock (_localDialog) ReleaseHeldInputs();
    }

    private void ReleaseHeldInputs()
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

    /// <summary>
    /// 服务模式的键鼠线程用：和 <see cref="ReleaseAll"/> 一样，只是松开没送进去的还记着（返回 false），之后再调一次再发。
    /// </summary>
    public bool TryReleaseAll()
    {
        List<ushort> keys;
        List<RemoteMouseButton> buttons;
        lock (_gate)
        {
            keys = [.. _keys];
            buttons = [.. _buttons];
            _dropped.Clear();
        }
        var ok = true;
        foreach (var k in keys)
        {
            if (sink.Key(k, false))
                lock (_gate) _keys.Remove(k);
            else ok = false;
        }
        foreach (var b in buttons)
        {
            if (sink.MouseButton(b, false))
                lock (_gate) _buttons.Remove(b);
            else ok = false;
        }
        return ok;
    }
}

/// <summary>测试用：不碰真实键鼠，每个输入写一行 JSON（e2e 读这个文件断言）。</summary>
public sealed class DryRunInputSink(string path) : IInputSink
{
    private readonly Lock _gate = new();

    private bool Log(object entry)
    {
        lock (_gate) File.AppendAllText(path, JsonSerializer.Serialize(entry) + Environment.NewLine);
        return true;
    }

    public bool MouseMove(int x, int y) => Log(new { t = "move", x, y });
    public bool MouseButton(RemoteMouseButton button, bool down) => Log(new { t = "button", button = button.ToString(), down });
    public bool Wheel(int dx, int dy) => Log(new { t = "wheel", dx, dy });
    public bool Key(ushort scanCode, bool down) => Log(new { t = "key", scan = scanCode, down });
    public bool Text(string text) => Log(new { t = "text", text });
}
