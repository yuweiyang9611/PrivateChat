using PrivateChat.Api.Features.Notifications;

namespace PrivateChat.Api.Tests;

public class MessagePushBatchesTests
{
    [Fact]
    public void Taking_a_due_batch_leaves_new_arrivals_in_their_own_batch()
    {
        var queue = new MessagePushBatches();
        var now = DateTimeOffset.UtcNow;
        var user = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        queue.Add(user, first, now);
        var taken = Assert.Single(queue.TakeDue(now.AddSeconds(3)));
        queue.Add(user, second, now.AddSeconds(4));
        Assert.Equal([first], taken.Ids);
        Assert.Empty(queue.TakeDue(now.AddSeconds(6)));
        Assert.Equal([second], Assert.Single(queue.TakeDue(now.AddSeconds(7))).Ids);
        Assert.Empty(queue.TakeDue(now.AddSeconds(8)));
    }

    [Fact]
    public void Concurrent_enqueue_and_flush_deliver_every_id_once()
    {
        var queue = new MessagePushBatches();
        var now = DateTimeOffset.UtcNow;
        var user = Guid.NewGuid();
        var ids = Enumerable.Range(0, 1000).Select(_ => Guid.NewGuid()).ToList();
        var delivered = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        void Flush()
        {
            foreach (var batch in queue.TakeDue(now.AddSeconds(3)))
                foreach (var id in batch.Ids) delivered.Add(id);
        }
        Parallel.ForEach(ids, id =>
        {
            queue.Add(user, id, now);
            Flush();
        });
        Flush();
        Assert.Equal(ids.Order(), delivered.Order());
    }
}
