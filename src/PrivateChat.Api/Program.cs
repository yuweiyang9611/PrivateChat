using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Features.Blobs;
using PrivateChat.Api.Features.Drive;
using PrivateChat.Api.Features.Family;
using PrivateChat.Api.Features.Moments;
using PrivateChat.Api.Features.Calls;
using PrivateChat.Api.Features.Chat;
using PrivateChat.Api.Features.Notifications;
using PrivateChat.Api.Features.Remote;
using PrivateChat.Api.Features.Search;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Api.Infrastructure.Blobs;
using PrivateChat.Api.Infrastructure.Keys;
using PrivateChat.Api.Infrastructure.Realtime;
using Scalar.AspNetCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((ctx, cfg) =>
{
    cfg.ReadFrom.Configuration(ctx.Configuration)
        .Enrich.FromLogContext()
        .WriteTo.Console();
    // 一天内可能滚动出多个文件，按时间保留 14 天。
    if (ctx.Configuration["App:LogDir"] is { Length: > 0 } logDir)
        cfg.WriteTo.File(Path.Combine(logDir, "api-.log"), rollingInterval: RollingInterval.Day,
            retainedFileCountLimit: null, retainedFileTimeLimit: TimeSpan.FromDays(14),
            fileSizeLimitBytes: 50L * 1024 * 1024, rollOnFileSizeLimit: true);
});

// ---- 配置 ----
builder.Services.Configure<AppOptions>(builder.Configuration.GetSection(AppOptions.Section));
builder.Services.Configure<CloudflareAccessOptions>(builder.Configuration.GetSection(CloudflareAccessOptions.Section));
builder.Services.Configure<CloudflareRealtimeOptions>(builder.Configuration.GetSection(CloudflareRealtimeOptions.Section));
builder.Services.Configure<WebPushOptions>(builder.Configuration.GetSection(WebPushOptions.Section));
builder.Services.Configure<RemoteOptions>(builder.Configuration.GetSection(RemoteOptions.Section));

// nginx 转发；tus 分片 8 MB，放宽到 64 MB
builder.Services.Configure<KestrelServerOptions>(o => o.Limits.MaxRequestBodySize = 64 * 1024 * 1024);
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedFor;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

// ---- 数据 ----
var connectionString = builder.Configuration.GetConnectionString("Default")
                       ?? "Host=localhost;Database=privatechat;Username=privatechat;Password=privatechat";
builder.Services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString).UseSnakeCaseNamingConvention());
builder.Services.AddSingleton<IBlobStore, FileSystemBlobStore>();

// Cookie 加密密钥持久化到数据卷，否则容器重启后所有本地登录 Cookie 失效
var dataRoot = builder.Configuration.GetValue<string>("App:DataRoot") ?? "data";
builder.Services.AddDataProtection()
    .SetApplicationName("PrivateChat")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataRoot, "keys", "dataprotection")));
builder.Services.AddSingleton<KeyStore>();

// ---- 认证：默认 Smart 方案按请求特征转发到 Access / DeviceToken / Local ----
// 拉 JWKS 8 秒超时：线上出现过一次 19.7 秒，不能让登录跟着等默认的 100 秒
builder.Services.AddHttpClient<JwksAccessKeyProvider>(c => c.Timeout = TimeSpan.FromSeconds(8));
builder.Services.AddSingleton<IAccessKeyProvider>(sp => sp.GetRequiredService<JwksAccessKeyProvider>());
builder.Services.AddHostedService<AccessKeyRefreshWorker>();
builder.Services.AddSingleton<CloudflareAccessTokenValidator>();
builder.Services.AddSingleton<DeviceTokenService>();
builder.Services.AddScoped<UserProvisioningService>();
builder.Services.AddScoped<FamilyService>();

builder.Services.AddAuthentication(AuthSchemes.Smart)
    .AddPolicyScheme(AuthSchemes.Smart, "Smart", o => o.ForwardDefaultSelector = ctx =>
    {
        // Agent 带 Access 服务令牌过门禁，请求上也有 Access 头（但没有邮箱）：有 Bearer 设备令牌时优先认它
        if (ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return AuthSchemes.DeviceToken;
        if (ctx.Request.Headers.ContainsKey(AuthSchemes.AccessHeader)) return AuthSchemes.CloudflareAccess;
        return AuthSchemes.Local;
    })
    .AddScheme<AuthenticationSchemeOptions, CloudflareAccessAuthenticationHandler>(AuthSchemes.CloudflareAccess, null)
    .AddScheme<AuthenticationSchemeOptions, DeviceTokenAuthenticationHandler>(AuthSchemes.DeviceToken, null)
    .AddCookie(AuthSchemes.Local, o =>
    {
        o.Cookie.Name = "pc_local";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromDays(30);
        o.SlidingExpiration = true;
        // 停用、改角色要马上生效，不能等 Cookie 过期
        o.Events.OnValidatePrincipal = LocalCookieEvents.ValidatePrincipalAsync;
        o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AuthPolicies.Admin, p => p.RequireRole(nameof(UserRole.Admin)))
    .AddPolicy(AuthPolicies.Member, p => p.RequireRole(nameof(UserRole.Admin), nameof(UserRole.Member)));

// ---- Web ----
builder.Services.AddControllers(o => o.Filters.Add<GlobalExceptionFilter>())
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
// OpenAPI 文档走 HttpJsonOptions，这里也注册字符串枚举，保证生成的前端类型是字符串联合而非整数
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    // 默认 AllowReadingFromString 会让文档里的 long 变成 integer | string，前端类型随之变脏
    o.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict;
});
builder.Services.AddSignalR().AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()))
    // 被控端的 /hubs/agent：90 秒收不到它的任何消息才算掉线（默认 30 秒，见 AgentKeepAlive）；网页用的 /hubs/chat 不变
    .AddHubOptions<AgentHub>(o => o.ClientTimeoutInterval = AgentKeepAlive.AgentTimeout);
builder.Services.AddOpenApi("v1");
builder.Services.AddHealthChecks().AddNpgSql(connectionString, name: "postgres");
builder.Services.AddSingleton<TurnIceCache>();
builder.Services.AddHttpClient<CloudflareRealtimeClient>();
builder.Services.AddSingleton<CallCleanupQueue>();
builder.Services.AddHostedService<CallCleanupWorker>();

// ---- Features ----
builder.Services.AddSingleton<PresenceTracker>();
builder.Services.AddScoped<MessageService>();
builder.Services.AddSingleton<DerivedStore>();
builder.Services.AddSingleton<MediaQueue>();
builder.Services.AddSingleton<PrivateChat.Api.Infrastructure.Media.Ffmpeg>();
builder.Services.AddScoped<BlobIngestService>();
builder.Services.AddScoped<BlobAccessService>();
builder.Services.AddScoped<BlobServing>();
builder.Services.AddHostedService<MediaWorker>();
builder.Services.AddScoped<DriveAccess>();
builder.Services.AddScoped<DriveService>();
builder.Services.AddScoped<DriveSharing>();
builder.Services.AddScoped<GalleryService>();
builder.Services.AddScoped<MomentsNotifier>();
builder.Services.AddScoped<MomentsService>();
builder.Services.AddScoped<AlbumService>();
builder.Services.AddHostedService<StorageMaintenanceWorker>();
builder.Services.AddHostedService<TusCleanupService>();
builder.Services.AddHttpClient(nameof(PushService));
builder.Services.AddSingleton<PushService>();
builder.Services.AddHostedService<PushWorker>();
builder.Services.AddSingleton<CallLocks>();
builder.Services.AddScoped<CallService>();
builder.Services.AddScoped<CallCompletion>();
builder.Services.AddScoped<CallEvents>();
builder.Services.AddHostedService<CallMaintenanceWorker>();
builder.Services.AddSingleton<AgentRegistry>();
builder.Services.AddSingleton<RemoteRelay>();
builder.Services.AddSingleton<RemoteNotifier>();
builder.Services.AddSingleton<RemoteRealtimeStore>();
builder.Services.AddScoped<RemoteRealtimeService>();
builder.Services.AddScoped<RemoteService>();
builder.Services.AddScoped<RemoteTelemetryService>();
builder.Services.AddScoped<PrivateChat.Api.Features.Telemetry.ClientEventService>();
builder.Services.AddScoped<DeviceUpdateStatusService>();
builder.Services.AddScoped<DeviceConnectionLogService>();
builder.Services.AddScoped<SearchService>();
builder.Services.AddHostedService<RemoteMaintenanceWorker>();
builder.Services.AddHostedService<RemoteTelemetryRetentionWorker>();

var app = builder.Build();

app.UseForwardedHeaders();
// WebSocket（/hubs、/ws/remote）：15 秒一次 ping（Cloudflare 约 100 秒空闲就断）；收不到 pong 就当对端已经没了
// （手机掉线、笔记本合盖时不会有 FIN，不设超时的话连接会一直挂着，会话永远是"进行中"）。
// 等多久分两种（AgentKeepAlive）：被控端的 /hubs/agent、/ws/remote/{会话}/agent 等 90 秒（熬过家里网络整段断网），网页的照旧 30 秒。
// 两个分支互斥，每个请求只经过一个 UseWebSockets：不依赖"中间件注册两次时谁说了算"
// （按 WebSocketMiddleware 的源码，它只在请求上还没有 IHttpWebSocketFeature 时才装自己的，叠着注册的话应该是外层的生效）
app.UseWhen(c => AgentKeepAlive.IsAgentPath(c.Request.Path), b => b.UseWebSockets(AgentKeepAlive.WebSocketOptionsFor(agent: true)));
app.UseWhen(c => !AgentKeepAlive.IsAgentPath(c.Request.Path), b => b.UseWebSockets(AgentKeepAlive.WebSocketOptionsFor(agent: false)));
app.UseSerilogRequestLogging();
// 浏览器在请求途中跳走 / 关页面：和 GlobalExceptionFilter 一样当成 499、不记成错误。
// 取消也可能发生在进控制器之前（登录 cookie 校验要查库），那里的异常过滤器管不到，日志里就成了一条"responded 500"的 ERR
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        if (!context.Response.HasStarted) context.Response.StatusCode = 499;
    }
});
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapUploads();
app.MapHub<ChatHub>("/hubs/chat");
app.MapHub<AgentHub>("/hubs/agent");
app.MapOpenApi("/openapi/{documentName}.json");
app.MapScalarApiReference("/scalar", o => o.WithOpenApiRoutePattern("/openapi/{documentName}.json"));
app.MapHealthChecks("/healthz");

// 启动时自动迁移；首次启动生成密钥
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (db.Database.IsNpgsql() && !app.Configuration.GetValue<bool>("App:SkipMigrate"))
        await db.Database.MigrateAsync();
    var keys = scope.ServiceProvider.GetRequiredService<KeyStore>();
    _ = keys.DeviceTokenKey;
    _ = keys.Vapid;
}
await AdminBootstrap.RunAsync(app.Services);

app.Run();

public partial class Program;
