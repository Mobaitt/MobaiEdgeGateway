// 业务说明：验证遥测可靠队列的事务接受、稳定消息标识幂等和实际磁盘配额拒绝规则。
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Xunit;

namespace EdgeGateway.Tests.Unit;

/// <summary>覆盖 SQLite 可靠遥测队列的消息接受和容量边界。</summary>
public sealed class SqliteReliableMessageStoreTests
{
    [Fact]
    public async Task RepeatedMessageIdIsAcceptedOnceAndCannotBeReusedForDifferentPayload()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path);
        await store.InitializeAsync();
        var message = CreateMessage("stable-message", "channel-version-a", "{\"value\":42}");

        Assert.True(await store.EnqueueAsync(message, 1_000_000, TimeSpan.FromDays(7)));
        Assert.True(await store.EnqueueAsync(message, 1, TimeSpan.FromDays(7)));

        var conflictingMessage = CreateMessage("stable-message", "channel-version-b", "{\"value\":43}");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.EnqueueAsync(conflictingMessage, 1_000_000, TimeSpan.FromDays(7)));

        var statistics = await store.GetStatisticsAsync();
        Assert.Equal(1, statistics.PendingCount);
        Assert.Equal(0, statistics.SendingCount);
    }

    [Fact]
    public async Task StorageQuotaRejectsNewMessageWithoutCreatingPendingAcceptance()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path);
        await store.InitializeAsync();

        var accepted = await store.EnqueueAsync(CreateMessage("over-quota", "v1", "{\"value\":1}"), 1, TimeSpan.FromDays(7));

        Assert.False(accepted);
        Assert.Equal(0, (await store.GetStatisticsAsync()).PendingCount);
    }

    [Fact]
    public async Task ConcurrentStoresTreatSameMessageIdAsOneIdempotentAcceptance()
    {
        var path = CreateDatabasePath();
        try
        {
            var stores = Enumerable.Range(0, 8).Select(_ => new SqliteReliableMessageStore(path)).ToArray();
            await Task.WhenAll(stores.Select(store => store.InitializeAsync()));
            var message = CreateMessage("concurrent-stable-message", "channel-version-a", "{\"value\":42}");

            var results = await Task.WhenAll(stores.Select(store =>
                store.EnqueueAsync(message, 1_000_000, TimeSpan.FromDays(7))));

            Assert.All(results, result => Assert.True(result));
            Assert.Equal(1, (await stores[0].GetStatisticsAsync()).PendingCount);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + "*"))
                File.Delete(file);
        }
    }

    private static string CreateDatabasePath() =>
        Path.Combine(Path.GetTempPath(), $"gateway-reliable-{Guid.NewGuid():N}.db");

    private static ReliableQueueMessage CreateMessage(string messageId, string channelVersion, string payload)
    {
        var now = DateTimeOffset.UtcNow;
        return new ReliableQueueMessage
        {
            MessageId = messageId,
            ChannelId = 4,
            ChannelVersion = channelVersion,
            Payload = payload,
            CreatedAt = now,
            ExpiresAt = now.AddHours(1)
        };
    }
}
