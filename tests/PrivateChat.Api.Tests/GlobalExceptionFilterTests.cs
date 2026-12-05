using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PrivateChat.Api.Infrastructure;

namespace PrivateChat.Api.Tests;

public sealed class GlobalExceptionFilterTests
{
    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class Capture : ILogger<GlobalExceptionFilter>
    {
        public List<LogLevel> Levels = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private static (ExceptionContext Context, Capture Log) Run(Exception ex)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = "/api/remote/agent/connection-log";
        var context = new ExceptionContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []) { Exception = ex };
        var log = new Capture();
        new GlobalExceptionFilter(log, new Env()).OnException(context);
        return (context, log);
    }

    [Fact]
    public void A_request_body_that_never_finished_is_a_client_error_logged_as_a_warning()
    {
        // 被控端补报连接记录时被结束进程 / 弱网上传得太慢：Kestrel 抛 BadHttpRequestException（408），不是服务器错误
        var (context, log) = Run(new BadHttpRequestException("Reading the request body timed out due to data arriving too slowly.", StatusCodes.Status408RequestTimeout));
        Assert.True(context.ExceptionHandled);
        Assert.Equal(408, Assert.IsType<ObjectResult>(context.Result).StatusCode);
        Assert.Equal([LogLevel.Warning], log.Levels);
    }

    [Fact]
    public void Other_exceptions_are_still_500_and_logged_as_errors()
    {
        var (context, log) = Run(new InvalidOperationException("boom"));
        Assert.Equal(500, Assert.IsType<ObjectResult>(context.Result).StatusCode);
        Assert.Contains(LogLevel.Error, log.Levels);
    }
}
