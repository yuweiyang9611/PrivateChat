using PrivateChat.Api.Features.Telemetry;

namespace PrivateChat.Api.Tests;

/// <summary>页面事件的清理规则：只认白名单形状的代码，别的整条丢掉。</summary>
public class ClientEventSanitizerTests
{
    [Theory]
    [InlineData("js-error:TypeError")]
    [InlineData("js-error:TypeError@index-Ab3_x.js:12:345")]
    [InlineData("js-error:Error@vendor.element-plus-1a2b.js:1:99999")]
    [InlineData("unhandled-rejection:AbortError")]
    [InlineData("call-prejoin:denied")]
    [InlineData("call-prejoin:not-found")]
    [InlineData("call-prejoin:busy")]
    [InlineData("call-prejoin:unsupported")]
    [InlineData("call-prejoin:unknown")]
    [InlineData("call-prejoin:offline")]
    [InlineData("call-prejoin:http404")]
    [InlineData("call-prejoin:http-503")]
    [InlineData("pwa:deferred-busy")]
    [InlineData("pwa:applied")]
    [InlineData("pwa:stale-reload")]
    [InlineData("pwa:stale-cooldown")]
    [InlineData("pwa:stale-busy")]
    public void Whitelisted_codes_pass_unchanged(string code) => Assert.Equal(code, ClientEventSanitizer.Code(code));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("js-error:")]
    [InlineData("js-error:Type Error")]                         // 类名里有空格
    [InlineData("js-error:TypeError: x is undefined")]          // 报错正文
    [InlineData("js-error:TypeError@/assets/index.js:1:2")]     // 带路径
    [InlineData("js-error:TypeError@https://x.test/a.js:1:2")]  // 带地址
    [InlineData("js-error:TypeError@index.css:1:2")]            // 不是 js
    [InlineData("js-error:TypeError@..js:1:2")]
    [InlineData("js-error:TypeError@index.js:1")]               // 缺列
    [InlineData("js-error:TypeError@index.js:a:b")]
    [InlineData("js-error:TypeError\n")]                        // 结尾换行
    [InlineData("js-error:中文错误")]
    [InlineData("unhandled-rejection:a-b")]
    [InlineData("call-prejoin:http40")]
    [InlineData("call-prejoin:http4040")]
    [InlineData("call-prejoin:whatever")]
    [InlineData("pwa:other")]
    [InlineData("chunk-load")]
    [InlineData("PWA:applied")]
    public void Other_shapes_are_dropped(string? code) => Assert.Null(ClientEventSanitizer.Code(code));

    [Fact]
    public void Class_and_file_name_lengths_are_capped()
    {
        Assert.NotNull(ClientEventSanitizer.Code("js-error:" + new string('A', 40)));
        Assert.Null(ClientEventSanitizer.Code("js-error:" + new string('A', 41)));
        var file60 = new string('a', 57) + ".js";
        Assert.NotNull(ClientEventSanitizer.Code($"js-error:Error@{file60}:1:2"));
        Assert.Null(ClientEventSanitizer.Code($"js-error:Error@x{file60}:1:2"));
        Assert.Null(ClientEventSanitizer.Code("unhandled-rejection:" + new string('A', 200)));
    }

    [Theory]
    [InlineData(-5, 1)]
    [InlineData(0, 1)]
    [InlineData(7, 7)]
    [InlineData(10_000, 10_000)]
    [InlineData(int.MaxValue, 10_000)]
    public void Count_is_clamped(int input, int expected) => Assert.Equal(expected, ClientEventSanitizer.Count(input));

    [Theory]
    [InlineData("202612121530", "202612121530")]
    [InlineData("dev", "dev")]
    [InlineData("20261212153", "unknown")]
    [InlineData("2026121215300", "unknown")]
    [InlineData("abc", "unknown")]
    [InlineData("", "unknown")]
    [InlineData(null, "unknown")]
    public void Build_is_twelve_digits_or_dev(string? input, string expected) => Assert.Equal(expected, ClientEventSanitizer.BuildOf(input));

    [Fact]
    public void Text_drops_control_characters_and_truncates()
    {
        Assert.Equal("Chrome 131", ClientEventSanitizer.Text("  Chrome\u0000 131\n \t"));
        Assert.Equal("", ClientEventSanitizer.Text(null));
        Assert.Equal(64, ClientEventSanitizer.Text(new string('x', 500)).Length);
        // 截断点落在代理对中间时不留半个
        var text = ClientEventSanitizer.Text(new string('x', 63) + "😀");
        Assert.Equal(63, text.Length);
    }
}
