using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrivateChat.Agent;

/// <summary>
/// 本机配置：%LOCALAPPDATA%\PrivateChat\Agent\config.json（测试时 --data-dir 指定）。
/// 设备令牌和 Access 服务令牌密钥用 DPAPI（当前用户）加密，换个 Windows 账户或拷到别的电脑上都解不开。
/// </summary>
public sealed class AgentConfig
{
    public string ServerUrl { get; set; } = "";
    public string AccessClientId { get; set; } = "";
    public string AccessClientSecretProtected { get; set; } = "";
    public string DeviceTokenProtected { get; set; } = "";
    public Guid? DeviceId { get; set; }
    public Guid? Adoption { get; set; }
    public Guid? RetiredSession { get; set; }
    public List<Guid>? PendingEnds { get; set; }
    internal const int MaxPendingEnds = 128;

    internal bool MustEnd(Guid id) => RetiredSession == id || PendingEnds?.Contains(id) == true;

    internal void RememberEnd(Guid id)
    {
        PendingEnds?.Remove(id);
        if (RetiredSession is { } previous && previous != id)
        {
            (PendingEnds ??= []).Add(previous);
            if (PendingEnds.Count > MaxPendingEnds) PendingEnds.RemoveAt(0);
        }
        RetiredSession = id;
    }

    internal void AcknowledgeEnd(Guid id)
    {
        if (RetiredSession == id) RetiredSession = null;
        PendingEnds?.Remove(id);
    }

    public string? OwnerSid { get; set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal static string DisplayServer(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return "";
        return $"{uri.Scheme}://{(uri.HostNameType == UriHostNameType.IPv6 ? "[" + uri.IdnHost.Trim('[', ']') + "]" : uri.IdnHost)}:{uri.Port}";
    }

    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PrivateChat", "Agent");

    internal AgentConfig Copy()
    {
        var copy = (AgentConfig)MemberwiseClone();
        copy.PendingEnds = PendingEnds is null ? null : [.. PendingEnds];
        return copy;
    }

    public static AgentConfig Load(string dir, bool strict = false)
    {
        var path = Path.Combine(dir, "config.json");
        try
        {
            var text = File.ReadAllText(path);
            var config = Parse(text);
            // 旧版本把解密后的令牌也写进了文件：读到就立刻重写一遍，去掉明文
            using (var doc = JsonDocument.Parse(text))
                if (doc.RootElement.TryGetProperty("DeviceToken", out _) || doc.RootElement.TryGetProperty("AccessClientSecret", out _))
                    config.Save(dir);
            return config;
        }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
        catch (Exception ex) when (!strict && ex is (IOException or JsonException))
        {
            AgentLog.Warn($"配置文件读不出来，重新开始：{ex.Message}");
            return new();
        }
    }

    internal static AgentConfig Parse(string text)
    {
        var config = JsonSerializer.Deserialize<AgentConfig>(text) ?? throw new JsonException("配置是空的");
        if (config.PendingEnds is { } pending)
            config.PendingEnds = pending.Where(id => id != Guid.Empty && id != config.RetiredSession)
                .Distinct().TakeLast(MaxPendingEnds).ToList();
        return config;
    }

    internal void Save(Stream file) => JsonSerializer.Serialize(file, this, Json);

    public void Save(string dir)
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "config.json");
        using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Save(file);
            file.Flush(true);
        }
        File.Move(path + ".tmp", path, overwrite: true);
    }

    /// <summary>解密后的值只在内存里用，不序列化（落盘的只有 DPAPI 加密过的 *Protected）。</summary>
    [JsonIgnore]
    public string AccessClientSecret
    {
        get => Dpapi.Unprotect(AccessClientSecretProtected);
        set => AccessClientSecretProtected = Dpapi.Protect(value);
    }

    [JsonIgnore]
    public string DeviceToken
    {
        get => Dpapi.Unprotect(DeviceTokenProtected);
        set => DeviceTokenProtected = Dpapi.Protect(value);
    }

    [JsonIgnore]
    public bool HasServer => Uri.TryCreate(ServerUrl, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    /// <summary>
    /// 网页"添加电脑"给的配置串：PCA1.&lt;base64url(JSON {v, url, id, secret})&gt;；也接受直接粘一个服务器地址。
    /// </summary>
    public static bool TryParseSetup(string text, out string url, out string? clientId, out string? clientSecret)
    {
        url = "";
        clientId = clientSecret = null;
        text = text.Trim();
        if (text.StartsWith("PCA1.", StringComparison.Ordinal))
        {
            try
            {
                var b64 = text[5..].Replace('-', '+').Replace('_', '/');
                b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
                using var doc = JsonDocument.Parse(Convert.FromBase64String(b64));
                var root = doc.RootElement;
                url = root.GetProperty("url").GetString() ?? "";
                clientId = root.TryGetProperty("id", out var id) ? id.GetString() : null;
                clientSecret = root.TryGetProperty("secret", out var s) ? s.GetString() : null;
            }
            catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return false;
            }
        }
        else
        {
            url = text;
        }
        url = url.TrimEnd('/');
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";
    }
}

/// <summary>Windows DPAPI（CryptProtectData，当前用户范围）。</summary>
internal static class Dpapi
{
    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        return Convert.ToBase64String(Transform(Encoding.UTF8.GetBytes(plain), protect: true));
    }

    public static string Unprotect(string protectedText)
    {
        if (string.IsNullOrEmpty(protectedText)) return "";
        try
        {
            return Encoding.UTF8.GetString(Transform(Convert.FromBase64String(protectedText), protect: false));
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException)
        {
            AgentLog.Warn("本地保存的令牌解不开（换了 Windows 账户？），需要重新添加");
            return "";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    private const int UiForbidden = 0x1;

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private static byte[] Transform(byte[] data, bool protect)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI 仅适用于 Windows。");
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new DataBlob { Size = data.Length, Data = handle.AddrOfPinnedObject() };
            DataBlob output;
            var ok = protect
                ? CryptProtectData(ref input, "PrivateChat Agent", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out output);
            if (!ok) throw new InvalidOperationException($"DPAPI 失败：{Marshal.GetLastPInvokeError()}");
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            handle.Free();
        }
    }
}

/// <summary>极简日志：写到数据目录下的 agent.log（超过 2 MB 换新），无界面模式同时打到控制台。</summary>
public static class AgentLog
{
    private static readonly Lock Gate = new();
    private static string? _path;
    private static bool _console;
    /// <summary>服务启动时日志文件还没打开（数据目录可能还要恢复）：先攒在这里，打开时补写；没打开就退出时写进事件日志。</summary>
    private static List<string>? _early;
    private const int EarlyLimit = 400;

    /// <summary>从现在起、到 <see cref="Init"/> 之前写的日志先攒着（服务用）。</summary>
    internal static void HoldUntilInit()
    {
        lock (Gate) _early ??= [];
    }

    /// <summary>日志文件打开了没有。</summary>
    internal static bool FileOpen
    {
        get { lock (Gate) return _path is not null; }
    }

    /// <summary>日志文件打开之前攒下的最后几行（服务没打开日志就要退出时写进事件日志）。</summary>
    internal static string EarlyText(int lines = 30)
    {
        lock (Gate) return _early is { } early ? string.Join(Environment.NewLine, early.TakeLast(lines)) : "";
    }

    /// <summary>日志写到 dirileName（超过 2 MB 换成 .old）；console：同时打印到标准输出（无界面模式）。</summary>
    public static void Init(string dir, bool console, string fileName = "agent.log")
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, fileName);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 2 << 20) File.Move(path, path + ".old", overwrite: true);
        }
        catch (IOException) { }
        lock (Gate)
        {
            _path = path;
            _console = console;
            if (_early is { Count: > 0 } early)
            {
                try { File.AppendAllLines(path, early); }
                catch (Exception) { }
            }
            _early = null;
        }
    }

    public static void Info(string message) => Write("INF", message);
    internal static void CloseFile() { lock (Gate) _path = null; }
    public static void Warn(string message) => Write("WRN", message);
    public static void Error(string message, Exception? ex = null) => Write("ERR", ex is null ? message : $"{message}：{ex}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        lock (Gate)
        {
            if (_console) Console.WriteLine(line);
            if (_path is null)
            {
                System.Diagnostics.Trace.WriteLine(line);
                if (_early is { Count: < EarlyLimit } early) early.Add(line);
                return;
            }
            // 写不进日志不能把调用的线程带崩（有些调用来自别的库的线程，异常漏出去整个程序就退了）
            try { File.AppendAllText(_path, line + Environment.NewLine); }
            catch (Exception) { }
        }
    }
}
