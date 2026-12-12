using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Features.Telemetry;

namespace PrivateChat.Api.Tests.Integration;

/// <summary>
/// 页面事件（client_events）：登录的人能报、设备令牌不行、只有管理员能看；按（用户、日期、版本、浏览器、代码）upsert 累加；
/// 白名单以外的代码丢掉；请求体 8 KiB；一个用户一天 200 个不同的代码；30 天后清理；跟着用户删。对真实数据库跑。
/// </summary>
public class ClientEventsTests
{
    private const string Url = "/api/telemetry/client-events";

    private static object Report(string code, int count = 1, string build = "202612121530", string browser = "Chrome 131")
        => new { build, browser, platform = "Windows", events = new[] { new { code, count } } };

    private static Task<HttpResponseMessage> PostAsync(HttpClient c, object body) => c.PostAsJsonAsync(Url, body, ApiFactory.Json);

    private sealed record Ctx(ApiFactory App, HttpClient Admin, User Bob, HttpClient BobClient) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => App.DisposeAsync();
    }

    private static async Task<Ctx> SetupAsync()
    {
        var app = new ApiFactory();
        var admin = await app.LoginAsync("admin@example.com");
        var bob = await app.AddUserAsync("bob", UserRole.Member);
        return new Ctx(app, admin, bob, await app.LoginAsync("bob"));
    }

    /// <summary>走一遍设备码，拿一个设备令牌的客户端（同 RemoteTests）。</summary>
    private static async Task<HttpClient> DeviceClientAsync(Ctx x)
    {
        var anon = x.App.Anonymous();
        var code = await (await anon.PostJsonAsync("/api/auth/device/code", new { name = "测试电脑", platform = "windows" })).ReadAsync<DeviceCodeResponse>();
        await (await x.BobClient.PostJsonAsync("/api/auth/device/confirm", new { code = code.Code })).ReadAsync<DeviceConfirmResponse>();
        var poll = await (await anon.GetAsync($"/api/auth/device/poll?code={code.Code}&pollToken={code.PollToken}")).ReadAsync<DevicePollResponse>();
        var http = x.App.Anonymous();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", poll.DeviceToken);
        return http;
    }

    private static Task<List<ClientEvent>> RowsAsync(Ctx x) => x.App.WithDbAsync(db => db.ClientEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync());

    [PgFact]
    public async Task Members_report_admin_reads_anonymous_and_devices_are_refused()
    {
        await using var x = await SetupAsync();
        var device = await DeviceClientAsync(x);

        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(x.App.Anonymous(), Report("pwa:applied"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(device, Report("pwa:applied"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await device.GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await x.App.Anonymous().GetAsync(Url)).StatusCode);
        Assert.Empty(await RowsAsync(x));

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, Report("pwa:applied"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await x.BobClient.GetAsync(Url)).StatusCode);

        var rows = await (await x.Admin.GetAsync(Url)).ReadAsync<List<ClientEventDto>>();
        var row = Assert.Single(rows);
        Assert.Equal((x.Bob.Id, "pwa:applied", "202612121530", "Chrome 131", "Windows", 1), (row.UserId, row.Code, row.Build, row.Browser, row.Platform, row.Count));
        Assert.Equal(x.Bob.DisplayName, row.DisplayName);
        Assert.DoesNotContain("@", await (await x.Admin.GetAsync(Url)).Content.ReadAsStringAsync()); // 不带邮箱
    }

    [PgFact]
    public async Task Reports_add_up_per_user_day_build_browser_and_code()
    {
        await using var x = await SetupAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, Report("js-error:TypeError@index-a1.js:3:4", 2))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, Report("js-error:TypeError@index-a1.js:3:4", 3))).StatusCode);
        // 版本、浏览器、代码、用户任何一项不同都是另一行
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, Report("js-error:TypeError@index-a1.js:3:4", 1, build: "202612130000"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, Report("js-error:TypeError@index-a1.js:3:4", 1, browser: "Edge 131"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, Report("pwa:stale-reload"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.Admin, Report("js-error:TypeError@index-a1.js:3:4"))).StatusCode);

        var rows = await RowsAsync(x);
        Assert.Equal(5, rows.Count);
        var merged = rows.Single(r => r.UserId == x.Bob.Id && r.Build == "202612121530" && r.Browser == "Chrome 131" && r.Code.StartsWith("js-error"));
        Assert.Equal(5, merged.Count);
        Assert.True(merged.LastAt >= merged.FirstAt);

        // 一份里同一个代码出现两次也合起来；count 夹到 1–10000
        await PostAsync(x.BobClient, new { build = "dev", browser = "Chrome 131", platform = "Windows", events = new[] { new { code = "pwa:applied", count = 5 }, new { code = "pwa:applied", count = 99_999 } } });
        Assert.Equal(10_000, (await RowsAsync(x)).Single(r => r.Build == "dev").Count);
        await PostAsync(x.BobClient, new { build = "dev", browser = "Chrome 131", platform = "Windows", events = new[] { new { code = "pwa:stale-busy", count = -3 } } });
        Assert.Equal(1, (await RowsAsync(x)).Single(r => r.Code == "pwa:stale-busy").Count);
    }

    [PgFact]
    public async Task Bad_codes_are_dropped_and_text_fields_are_cleaned()
    {
        await using var x = await SetupAsync();
        var body = new
        {
            build = "not-a-build", browser = "Chrome\u0001 131" + new string('x', 200), platform = "Win\ndows",
            events = new[]
            {
                new { code = "js-error:TypeError: boom at https://x.test/", count = 1 },
                new { code = "pwa:other", count = 1 },
                new { code = "call-prejoin:http503", count = 1 },
            },
        };
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, body)).StatusCode);
        var row = Assert.Single(await RowsAsync(x));
        Assert.Equal(("call-prejoin:http503", "unknown", "Windows"), (row.Code, row.Build, row.Platform));
        Assert.Equal(64, row.Browser.Length);
        Assert.DoesNotContain('\u0001', row.Browser);

        // 全是坏的：照样 204、没有新行
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, Report("whatever"))).StatusCode);
        Assert.Single(await RowsAsync(x));
    }

    [PgFact]
    public async Task Body_must_be_json_and_at_most_8_KiB_and_50_events()
    {
        await using var x = await SetupAsync();
        // 跨站表单发不了 JSON：不是 JSON 的 415
        var form = new StringContent("build=dev", Encoding.UTF8, "application/x-www-form-urlencoded");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await x.BobClient.PostAsync(Url, form)).StatusCode);
        var broken = new StringContent("{not json", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.BadRequest, (await x.BobClient.PostAsync(Url, broken)).StatusCode);

        var big = new StringContent("{\"build\":\"dev\",\"browser\":\"" + new string('x', 9 * 1024) + "\",\"events\":[]}", Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await x.BobClient.PostAsync(Url, big)).StatusCode);
        // 没有 Content-Length（分块）的也数着读
        var chunked = new StringContent("{\"build\":\"dev\",\"browser\":\"" + new string('x', 9 * 1024) + "\",\"events\":[]}", Encoding.UTF8, "application/json");
        var req = new HttpRequestMessage(HttpMethod.Post, Url) { Content = new StreamContent(await chunked.ReadAsStreamAsync()) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.TransferEncodingChunked = true;
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await x.BobClient.SendAsync(req)).StatusCode);
        Assert.Empty(await RowsAsync(x));

        // 多于 50 条：只收前 50 条
        var many = Enumerable.Range(0, 60).Select(i => new { code = $"js-error:E{i}", count = 1 }).ToArray();
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, new { build = "dev", browser = "Chrome 131", platform = "Windows", events = many })).StatusCode);
        Assert.Equal(50, (await RowsAsync(x)).Count);
    }

    [PgFact]
    public async Task A_user_can_have_at_most_200_distinct_codes_a_day()
    {
        await using var x = await SetupAsync();
        async Task SendBatchAsync(int start, int size)
        {
            var events = Enumerable.Range(start, size).Select(i => new { code = $"unhandled-rejection:E{i}", count = 1 }).ToArray();
            Assert.Equal(HttpStatusCode.NoContent, (await PostAsync(x.BobClient, new { build = "dev", browser = "Chrome 131", platform = "Windows", events })).StatusCode);
        }
        for (var start = 0; start < 150; start += 50) await SendBatchAsync(start, 50);
        await Task.WhenAll(SendBatchAsync(150, 35), SendBatchAsync(185, 35));
        Assert.Equal(200, (await RowsAsync(x)).Count);
        // 已有的代码照常累加；别的用户不受影响
        await PostAsync(x.BobClient, Report("unhandled-rejection:E0", 4, build: "dev"));
        Assert.Equal(5, (await RowsAsync(x)).Single(r => r.Code == "unhandled-rejection:E0").Count);
        await PostAsync(x.Admin, Report("unhandled-rejection:E219", 1, build: "dev"));
        Assert.Equal(201, (await RowsAsync(x)).Count);
    }

    [PgFact]
    public async Task Admin_list_is_newest_first_limited_by_days_and_rows_older_than_30_days_are_purged()
    {
        await using var x = await SetupAsync();
        await PostAsync(x.BobClient, Report("pwa:applied"));
        await PostAsync(x.BobClient, Report("pwa:stale-reload"));
        var now = DateTimeOffset.UtcNow;
        await x.App.WithDbAsync(async db =>
        {
            await db.ClientEvents.Where(e => e.Code == "pwa:applied").ExecuteUpdateAsync(s => s.SetProperty(e => e.LastAt, now.AddDays(-10)));
            await db.ClientEvents.Where(e => e.Code == "pwa:stale-reload").ExecuteUpdateAsync(s => s.SetProperty(e => e.LastAt, now.AddDays(-40)));
        });

        Assert.Equal(["pwa:applied"], (await (await x.Admin.GetAsync(Url)).ReadAsync<List<ClientEventDto>>()).Select(r => r.Code)); // 默认 30 天
        Assert.Empty(await (await x.Admin.GetAsync(Url + "?days=5")).ReadAsync<List<ClientEventDto>>());
        Assert.Equal(["pwa:applied", "pwa:stale-reload"], (await (await x.Admin.GetAsync(Url + "?days=90")).ReadAsync<List<ClientEventDto>>()).Select(r => r.Code));

        using var scope = x.App.Services.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<ClientEventService>().PurgeAsync(DateTimeOffset.UtcNow, default));
        Assert.Equal(["pwa:applied"], (await RowsAsync(x)).Select(r => r.Code));
    }

    [PgFact]
    public async Task Rows_are_deleted_with_the_user()
    {
        await using var x = await SetupAsync();
        await PostAsync(x.BobClient, Report("pwa:applied"));
        await x.App.WithDbAsync(db => db.Users.Where(u => u.Id == x.Bob.Id).ExecuteDeleteAsync());
        Assert.Empty(await RowsAsync(x));
    }
}
