using System.Text.Json.Nodes;

namespace PrivateChat.Agent.Service;

internal sealed class SecureDesktopForm : Form
{
    internal static string LevelName(int level) => level switch
    {
        1 => "电脑前的人同意并勾选时，可以处理管理员确认（UAC）",
        2 => "PIN 和免同意名单里的家人不用问也能处理管理员确认",
        3 => "再加上锁屏时也能远程（只限输了 PIN 或在免同意名单里的家人）",
        _ => "只在平常桌面",
    };

    public SecureDesktopForm()
    {
        Text = "锁屏和管理员确认时的远程";
        Font = new Font("Microsoft YaHei UI", 10.5f);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Padding = new Padding(18) };
        var current = new Label { Text = "正在读取…", AutoSize = true };
        column.Controls.Add(current);
        RadioButton[] choices = [.. Enumerable.Range(0, 4).Select(i => new RadioButton { Text = LevelName(i), AutoSize = true, Enabled = false })];
        foreach (var option in choices) column.Controls.Add(option);
        var save = new Button { Text = "保存", AutoSize = true, Enabled = false };
        var cancel = new Button { Text = "关闭", AutoSize = true, DialogResult = DialogResult.Cancel };
        column.Controls.Add(save);
        column.Controls.Add(cancel);
        Controls.Add(column);
        CancelButton = cancel;
        var original = -1;
        Shown += async (_, _) => await Run(async () =>
        {
            var reply = await Call("getSecureDesktop", null);
            if (IsDisposed) return;
            original = reply["ceiling"]!.GetValue<int>();
            current.Text = $"当前设置：{LevelName(original)}";
            foreach (var option in choices) option.Enabled = true;
            if (original is >= 0 and < 4) choices[original].Checked = true;
            foreach (var option in choices)
                option.CheckedChanged += (_, _) =>
                {
                    var index = Array.FindIndex(choices, c => c.Checked);
                    save.Enabled = index >= 0 && index != original;
                };
        });
        save.Click += async (_, _) => await Run(async () =>
        {
            var selected = Array.FindIndex(choices, c => c.Checked);
            if (selected < 0 || selected == original) return;
            column.Enabled = false;
            try
            {
                JsonObject reply;
                try { reply = await Call("setSecureDesktop", new JsonObject { ["ceiling"] = selected }); }
                catch (Exception ex) when (ex is TimeoutException or IOException)
                {
                    reply = await Call("getSecureDesktop", null);
                    if (reply["ceiling"]?.GetValue<int>() != selected)
                    {
                        current.Text = $"当前设置：{LevelName(reply["ceiling"]!.GetValue<int>())}。尚未确认保存，请稍后查看。";
                        return;
                    }
                }
                if (reply["propagated"]?.GetValue<bool>() != true)
                    MessageBox.Show(this, "本机设置已保存。远程会话和网页可能还在更新。");
                Close();
            }
            finally { if (!IsDisposed) column.Enabled = true; }
        });
    }

    private static async Task<JsonObject> Call(string cmd, JsonObject? body)
    {
        var timeout = TimeSpan.FromSeconds(3);
        var peer = await AdminPipe.ConnectAsync(timeout, CancellationToken.None);
        await using var channel = peer.Channel;
        return await peer.CallAsync(cmd, body, timeout, CancellationToken.None);
    }

    private async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) when (ex is TimeoutException || ex is IOException && (ex.HResult & 0xffff) == 231)
        {
            if (!IsDisposed) MessageBox.Show(this, "正在处理别的设置，请稍后再试");
        }
        catch (Exception ex)
        {
            var reason = InstallerFailure.Report("保存本机设置", ex);
            if (!IsDisposed) MessageBox.Show(this, $"设置没有完成：{reason}");
        }
    }
}
