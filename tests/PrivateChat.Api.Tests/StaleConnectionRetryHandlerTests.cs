using System.Net;
using System.Net.Http.Json;
using PrivateChat.Agent;

namespace PrivateChat.Api.Tests;

/// <summary>共用连接池拿到一条对方已经关掉的空闲连接时，换新连接重发一次（StaleConnectionRetryHandler）。</summary>
public sealed class StaleConnectionRetryHandlerTests
{
    private sealed class Inner(params Func<HttpRequestMessage, Task<HttpResponseMessage>>[] replies) : HttpMessageHandler
    {
        public int Calls;
        public List<string?> Bodies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            return await replies[Math.Min(Calls++, replies.Length - 1)](request);
        }
    }

    private static Task<HttpResponseMessage> Stale(HttpRequestMessage _) =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException(HttpRequestError.ConnectionError, "An error occurred while sending the request.", new IOException("closed")));

    private static Task<HttpResponseMessage> Ok(HttpRequestMessage _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));

    private static HttpMessageInvoker Client(Inner inner, Func<long>? clock = null) => new(new StaleConnectionRetryHandler(inner, clock));

    [Fact]
    public async Task A_quick_connection_failure_is_retried_once_with_the_same_json_body()
    {
        var inner = new Inner(Stale, Ok);
        var request = new HttpRequestMessage(HttpMethod.Post, "http://server/api/remote/sessions/1/consent") { Content = JsonContent.Create(new { accept = true }) };
        var response = await Client(inner).SendAsync(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(2, inner.Calls);
        Assert.Equal(inner.Bodies[0], inner.Bodies[1]);
        Assert.Contains("accept", inner.Bodies[1]);
    }

    [Fact]
    public async Task Only_one_retry()
    {
        var inner = new Inner(Stale, Stale, Ok);
        await Assert.ThrowsAsync<HttpRequestException>(() => Client(inner).SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://server/x"), CancellationToken.None));
        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task A_slow_failure_is_not_retried()
    {
        // 建连接 21 秒超时这种：再试一次只会再等 21 秒
        var now = 0L;
        var inner = new Inner(_ => { now += 21_000; return Stale(_); }, Ok);
        await Assert.ThrowsAsync<HttpRequestException>(() => Client(inner, () => now).SendAsync(new HttpRequestMessage(HttpMethod.Get, "http://server/x"), CancellationToken.None));
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public void Http_status_failures_name_resolution_and_unreplayable_bodies_are_not_retried()
    {
        var get = new HttpRequestMessage(HttpMethod.Get, "http://server/x");
        Assert.True(StaleConnectionRetryHandler.ShouldRetry(new HttpRequestException(HttpRequestError.ConnectionError), 5, get));
        Assert.True(StaleConnectionRetryHandler.ShouldRetry(new HttpRequestException(HttpRequestError.ResponseEnded), 5, get));
        Assert.False(StaleConnectionRetryHandler.ShouldRetry(new HttpRequestException(HttpRequestError.Unknown, "x", null, HttpStatusCode.BadGateway), 5, get));
        Assert.False(StaleConnectionRetryHandler.ShouldRetry(new HttpRequestException(HttpRequestError.NameResolutionError), 5, get));
        Assert.False(StaleConnectionRetryHandler.ShouldRetry(new HttpRequestException(HttpRequestError.ConnectionError), 5_000, get));
        var stream = new HttpRequestMessage(HttpMethod.Put, "http://server/x") { Content = new StreamContent(new MemoryStream([1, 2, 3])) };
        Assert.False(StaleConnectionRetryHandler.ShouldRetry(new HttpRequestException(HttpRequestError.ConnectionError), 5, stream));
    }
}
