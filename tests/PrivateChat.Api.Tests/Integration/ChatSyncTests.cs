using Microsoft.AspNetCore.SignalR.Client;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Chat;

namespace PrivateChat.Api.Tests.Integration;

public class ChatSyncTests
{
    [PgFact]
    public async Task Reconnect_pages_old_recalls_and_excludes_other_conversations()
    {
        await using var app = new ApiFactory();
        var admin = await app.LoginAsync("admin@example.com");
        var bob = await app.AddUserAsync("bob", UserRole.Member);
        var carol = await app.AddUserAsync("carol", UserRole.Member);
        async Task<Guid> Direct(Guid other) =>
            (await (await admin.PostJsonAsync("/api/conversations", new { type = "Direct", memberIds = new[] { other } })).ReadAsync<ConversationDto>()).Id;
        var mine = await Direct(bob.Id);
        var other = await Direct(carol.Id);
        var recalled = Enumerable.Range(1, 201).Select(seq => new Message
        {
            SenderId = bob.Id, ConversationId = mine, Seq = seq, ClientMessageId = Guid.NewGuid(),
            Type = MessageType.Text, Body = "old", DeletedAt = DateTimeOffset.UtcNow,
        }).ToList();
        await app.WithDbAsync(async db =>
        {
            db.Messages.AddRange(recalled);
            db.Messages.Add(new Message { SenderId = carol.Id, ConversationId = other, Seq = 1, ClientMessageId = Guid.NewGuid(), DeletedAt = DateTimeOffset.UtcNow });
            db.Messages.Add(new Message { SenderId = bob.Id, ConversationId = mine, Seq = 202, ClientMessageId = Guid.NewGuid(), Type = MessageType.Text, Body = "keep" });
            (await db.Conversations.FindAsync(mine))!.LastSeq = 202;
            (await db.Conversations.FindAsync(other))!.LastSeq = 1;
            await db.SaveChangesAsync();
        });
        await using var hub = await app.ConnectHubAsync("bob");
        var sync = await hub.Connection.InvokeAsync<SyncResultDto>("Sync", new Dictionary<Guid, long> { [mine] = 202 });
        Assert.False(sync.Messages.ContainsKey(mine));
        var first = Assert.IsType<RecallPageDto>(sync.Recalls);
        Assert.Equal(200, first.Items.Count);
        Assert.Equal(first.Items[^1].MessageId, first.NextId);
        var last = await hub.Connection.InvokeAsync<RecallPageDto>("SyncRecalls", first.NextId!.Value);
        Assert.Null(last.NextId);
        Assert.Equal(recalled.Select(m => m.Id).Order(), first.Items.Concat(last.Items).Select(m => m.MessageId));
    }
}
