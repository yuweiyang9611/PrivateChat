using System.Text;

namespace PrivateChat.Agent.Service;

internal static class AuditFields
{
    // 审计通知按状态变化连续编号，与键鼠或显示器引起的桌面换代分开。
    internal static bool Next(int previous, int next) => next >= 0 && (long)next == (long)previous + 1;

    internal static string Controller(string name)
    {
        var text = new System.Text.StringBuilder(64);
        foreach (var rune in name.EnumerateRunes())
        {
            if (System.Text.Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029) continue;
            if (text.Length + rune.Utf16SequenceLength > 64) break;
            text.Append(rune.Value == '%' ? "％" : rune.ToString());
        }
        return text.ToString();
    }
}
