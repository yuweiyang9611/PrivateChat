using System.Data.Common;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Features.Calls;
using PrivateChat.Api.Features.Chat;
using PrivateChat.Api.Features.Family;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Api.Tests.Integration;

namespace PrivateChat.Api.Tests;

public class CallCompletionTests
{
    private sealed class FaultingTransport() : DefaultHubLifetimeManager<ChatHub>(NullLogger<DefaultHubLifetimeManager<ChatHub>>.Instance)
    {
        public List<(string Event, IReadOnlyList<string> Groups, object? Payload, CancellationToken Token)> Sent { get; } = [];

        public override Task SendGroupsAsync(IReadOnlyList<string> groupNames, string methodName, object?[] args, CancellationToken cancellationToken = default)
        {
            Sent.Add((methodName, groupNames, args.Single(), cancellationToken));
            throw new IOException("groups unavailable");
        }

        public override Task SendGroupAsync(string groupName, string methodName, object?[] args, CancellationToken cancellationToken = default)
        {
            Sent.Add((methodName, [groupName], args.Single(), cancellationToken));
            return Task.FromException(new IOException("group unavailable"));
        }
    }

    [Fact]
    public async Task Broadcast_failures_do_not_suppress_the_record_or_later_members_read_receipts()
    {
        var transport = new FaultingTransport();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        services.AddSingleton<HubLifetimeManager<ChatHub>>(transport);
        services.AddScoped<CallCompletionEvents>();
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var events = scope.ServiceProvider.GetRequiredService<CallCompletionEvents>();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var conv = Guid.NewGuid();
        var call = CallDto.From(new CallSession { ConversationId = conv, EndedAt = DateTimeOffset.UtcNow, EndReason = CallEndReason.Completed });
        var record = MessageDto.From(new Message { ConversationId = conv, ClientMessageId = call.Id, Seq = 7, Type = MessageType.Call });

        await events.BroadcastAsync(call, [alice, bob], record, [alice, bob]);

        Assert.Equal([ChatEvents.CallUpdated, ChatEvents.MessageReceived, ChatEvents.ReadReceipt, ChatEvents.ReadReceipt], transport.Sent.Select(s => s.Event));
        Assert.All(transport.Sent, s => Assert.False(s.Token.CanBeCanceled));
        var groups = new[] { ChatEvents.UserGroup(alice), ChatEvents.UserGroup(bob) };
        Assert.Equal(groups, transport.Sent[0].Groups);
        Assert.Same(call, transport.Sent[0].Payload);
        Assert.Equal(groups, transport.Sent[1].Groups);
        Assert.Same(record, transport.Sent[1].Payload);
        Assert.Equal([groups[0]], transport.Sent[2].Groups);
        Assert.Equal(new ReadReceiptDto(conv, alice, 7), transport.Sent[2].Payload);
        Assert.Equal([groups[1]], transport.Sent[3].Groups);
        Assert.Equal(new ReadReceiptDto(conv, bob, 7), transport.Sent[3].Payload);
    }

    private sealed class RejectCallRecord : SaveChangesInterceptor
    {
        public bool Armed { get; set; } = true;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<Message>().Any(e => e.State == EntityState.Added && e.Entity.Type == MessageType.Call))
                throw new InvalidOperationException("call record write rejected");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [PgFact]
    public async Task Rolled_back_end_leaves_the_scoped_context_clean_so_a_retry_on_it_succeeds()
    {
        var reject = new RejectCallRecord();
        await using var app = new ApiFactory(interceptor: reject);
        var admin = await app.LoginAsync("admin@example.com");
        var adminId = (await (await admin.GetAsync("/api/auth/me")).ReadAsync<UserDto>()).Id;
        var bob = await app.AddUserAsync("bob", UserRole.Member);
        var conv = (await (await admin.PostJsonAsync("/api/conversations",
            new CreateConversationRequest(ConversationType.Direct, null, [bob.Id]))).ReadAsync<ConversationDto>()).Id;
        var call = await (await admin.PostJsonAsync("/api/calls", new StartCallRequest(conv, CallType.Audio))).ReadAsync<CallDto>();
        await (await admin.PostAsync($"/api/calls/{call.Id}/join", null)).ReadAsync<JoinResponse>();

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<CallService>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.EndAsync(adminId, UserRole.Admin, call.Id, default));
        Assert.Equal("call record write rejected", error.Message);

        // 回滚之后同一个 DbContext 里不留"已结束"的通话和没写进去的通话记录：带跟踪地再查，看到的是库里的样子
        Assert.Empty(db.ChangeTracker.Entries());
        var reloaded = await db.CallSessions.Include(c => c.Participants).SingleAsync(c => c.Id == call.Id);
        Assert.Null(reloaded.EndedAt);
        Assert.Null(reloaded.EndReason);
        Assert.Null(Assert.Single(reloaded.Participants).LeftAt);
        Assert.Empty(await db.Messages.Where(m => m.ConversationId == conv).ToListAsync());

        // 同一个作用域里重试：能结束，通话记录只有一条
        reject.Armed = false;
        await service.EndAsync(adminId, UserRole.Admin, call.Id, default);
        await app.WithDbAsync(async fresh =>
        {
            var ended = await fresh.CallSessions.Include(c => c.Participants).AsNoTracking().SingleAsync(c => c.Id == call.Id);
            Assert.NotNull(ended.EndedAt);
            Assert.Equal(CallEndReason.Cancelled, ended.EndReason);
            Assert.Equal(ended.EndedAt, Assert.Single(ended.Participants).LeftAt);
            var record = await fresh.Messages.AsNoTracking().SingleAsync(m => m.ConversationId == conv);
            Assert.Equal((MessageType.Call, call.Id, 1L), (record.Type, record.ClientMessageId, record.Seq));
        });
    }

    [PgFact]
    public async Task Call_record_retries_reuse_the_same_row_when_the_starter_used_the_call_id_for_text()
    {
        await using var app = new ApiFactory();
        var admin = await app.LoginAsync("admin@example.com");
        var bob = await app.AddUserAsync("bob", UserRole.Member);
        var conv = (await (await admin.PostJsonAsync("/api/conversations",
            new CreateConversationRequest(ConversationType.Direct, null, [bob.Id]))).ReadAsync<ConversationDto>()).Id;
        var call = await (await admin.PostJsonAsync("/api/calls", new StartCallRequest(conv, CallType.Audio))).ReadAsync<CallDto>();
        var text = await (await admin.PostJsonAsync($"/api/conversations/{conv}/messages",
            new SendMessageRequest(conv, call.Id, MessageType.Text, "在吗"))).ReadAsync<MessageDto>();

        async Task<(Message Message, bool Created)> AddCallRecordAsync()
        {
            using var scope = app.Services.CreateScope();
            var messages = scope.ServiceProvider.GetRequiredService<MessageService>();
            return await messages.AddServerMessageAsync(conv, call.StartedBy, call.Id, MessageType.Call, "已取消的语音通话", null, default);
        }

        var first = await AddCallRecordAsync();
        Assert.True(first.Created);
        Assert.Equal(MessageType.Call, first.Message.Type);
        Assert.NotEqual(call.Id, first.Message.ClientMessageId);

        var retry = await AddCallRecordAsync();
        Assert.False(retry.Created);
        Assert.Equal(first.Message.Id, retry.Message.Id);
        Assert.Equal(first.Message.ClientMessageId, retry.Message.ClientMessageId);
        var ids = await app.WithDbAsync(db => db.Messages.Where(m => m.ConversationId == conv)
            .OrderBy(m => m.Seq).Select(m => m.Id).ToListAsync());
        Assert.Equal([text.Id, first.Message.Id], ids);
    }

    private sealed class RejectRemoteSessionQueries : DbCommandInterceptor
    {
        /// <summary>只拦这一个 DbContext 上的查询：后台任务用的是别的。</summary>
        public DbContext? Target { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Target is not null && ReferenceEquals(eventData.Context, Target) && command.CommandText.Contains("remote_sessions"))
                throw new InvalidOperationException("remote sessions unavailable");
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [PgFact]
    public async Task Disabling_a_member_drops_their_connections_even_when_ending_their_remote_sessions_fails()
    {
        var reject = new RejectRemoteSessionQueries();
        await using var app = new ApiFactory(interceptor: reject);
        var alice = await app.AddUserAsync("alice", UserRole.Admin);
        var bob = await app.AddUserAsync("bob", UserRole.Member);
        var kicked = 0;
        app.Services.GetRequiredService<PresenceTracker>().Register(bob.Id, "bob-connection", () => kicked++);

        using var scope = app.Services.CreateScope();
        reject.Target = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var family = scope.ServiceProvider.GetRequiredService<FamilyService>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => family.PatchMemberAsync(alice.Id, bob.Id, new PatchMemberRequest(null, null, null, true), default));
        Assert.Equal("remote sessions unavailable", error.Message);

        // 停用已经存进去了：连接照样掐断
        Assert.Equal(1, kicked);
        Assert.NotNull(await app.WithDbAsync(fresh => fresh.Users.Where(u => u.Id == bob.Id).Select(u => u.DisabledAt).SingleAsync()));
    }
}
