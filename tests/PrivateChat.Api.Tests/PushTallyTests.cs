using System.Text.Json;
using PrivateChat.Api.Features.Calls;
using PrivateChat.Api.Features.Notifications;

namespace PrivateChat.Api.Tests;

/// <summary>来电推送的结果汇总：按推送服务归类只看主机名，endpoint 本身不进汇总。</summary>
public class PushTallyTests
{
    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc", "fcm")]
    [InlineData("https://android.googleapis.com/gcm/send/abc", "fcm")]
    [InlineData("https://web.push.apple.com/QGx", "apple")]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/x", "mozilla")]
    [InlineData("https://wns2-par02p.notify.windows.com/w/?token=x", "wns")]
    [InlineData("https://push.example.test/send/x", "other")]
    [InlineData("https://evilgoogleapis.com/x", "other")]
    [InlineData("not a url", "other")]
    [InlineData(null, "other")]
    public void Service_is_classified_by_host(string? endpoint, string expected) => Assert.Equal(expected, PushTally.ServiceOf(endpoint));

    [Fact]
    public void Summary_counts_results_and_services_without_endpoints()
    {
        var tally = new PushTally();
        tally.Add("https://fcm.googleapis.com/fcm/send/secret-token-1", PushSendResult.Sent);
        tally.Add("https://web.push.apple.com/secret-token-2", PushSendResult.Gone);
        tally.Add("https://push.example.test/secret-token-3", PushSendResult.Failed);
        tally.Add(null, PushSendResult.Gone);
        var summary = tally.Summary(2, 321);
        Assert.Equal(new PushDeliverySummary(2, 4, 1, 2, 1, new PushServiceCounts(1, 1, 0, 0, 2), 321), summary);

        var json = CallDiagnosticsStore.Serialize(summary);
        Assert.DoesNotContain("secret", json);
        Assert.Equal("""{"users":2,"devices":4,"sent":1,"gone":2,"failed":1,"services":{"fcm":1,"apple":1,"mozilla":0,"wns":0,"other":2},"ms":321}""", json);
        Assert.Equal(summary, CallDiagnosticsStore.Read($$"""{"ringPush":{{json}}}""").RingPush);
        Assert.Null(CallDiagnosticsStore.Read("not json").RingPush);
        Assert.Null(CallDiagnosticsStore.Read(null).RingPush);
    }
}
