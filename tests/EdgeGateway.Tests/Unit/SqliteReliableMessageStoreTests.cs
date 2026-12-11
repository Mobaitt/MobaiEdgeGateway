// 业务说明：验证遥测可靠队列的事务接受、稳定消息标识幂等和实际磁盘配额拒绝规则。
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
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
    public async Task SqliteWriterConflictRejectsAcceptanceAndAllowsRetryAfterRecovery()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path);
        await store.InitializeAsync();

        await using var competingConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        }.ToString());
        await competingConnection.OpenAsync();
        await using (var transaction = await competingConnection.BeginTransactionAsync())
        {
            await using var lockCommand = competingConnection.CreateCommand();
            lockCommand.Transaction = (SqliteTransaction)transaction;
            lockCommand.CommandText = "INSERT INTO ReliableChannelState (ChannelId, ChannelVersion, Generation) VALUES (999, 'lock-holder', 1)";
            await lockCommand.ExecuteNonQueryAsync();

            await Assert.ThrowsAsync<SqliteException>(() => store.EnqueueAsync(
                CreateMessage("blocked-by-sqlite-lock", "v1", "{\"value\":1}"),
                1_000_000,
                TimeSpan.FromDays(7)).WaitAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.True(await store.EnqueueAsync(
            CreateMessage("blocked-by-sqlite-lock", "v1", "{\"value\":1}"),
            1_000_000,
            TimeSpan.FromDays(7)));
        Assert.Equal(1, (await store.GetStatisticsAsync()).PendingCount);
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

    [Fact]
    public async Task ExpiredLeaseTokenCannotAcknowledgeOrRetryReplacementClaim()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path);
        await store.InitializeAsync();
        var version = await store.ActivateChannelGenerationAsync(4, "destination-a");
        var message = CreateMessage("lease-token-message", "destination-a", "{\"value\":9}");
        message.ChannelGeneration = version;
        Assert.True(await store.EnqueueAsync(message, 1_000_000, TimeSpan.FromDays(7)));
        var now = DateTimeOffset.UtcNow.AddSeconds(1);

        var firstLease = await store.ClaimNextAsync(4, "destination-a", version, now, now.AddSeconds(1), 3);
        Assert.NotNull(firstLease);
        Assert.False(string.IsNullOrWhiteSpace(firstLease.LeaseToken));

        var replacementLease = await store.ClaimNextAsync(4, "destination-a", version, now.AddSeconds(2), now.AddSeconds(32), 3);
        Assert.NotNull(replacementLease);
        Assert.NotEqual(firstLease.LeaseToken, replacementLease.LeaseToken);

        Assert.False(await store.MarkAcknowledgedAsync(firstLease, now.AddSeconds(3)));
        Assert.False(await store.ScheduleRetryAsync(firstLease, 2, 3, now.AddSeconds(4), "late worker"));
        Assert.True(await store.MarkAcknowledgedAsync(replacementLease, now.AddSeconds(5)));
        Assert.Null(await store.ClaimNextAsync(4, "destination-a", version, now.AddSeconds(6), now.AddSeconds(36), 3));
    }

    [Fact]
    public async Task ConfigurationGenerationQuarantinesOldMessagesAndDistinguishesAtoBtoA()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path);
        await store.InitializeAsync();
        var now = DateTimeOffset.UtcNow;

        var generationA = await store.ActivateChannelGenerationAsync(4, "destination-a");
        Assert.Equal(1, generationA);
        var oldMessage = CreateMessage("old-destination", "destination-a", "{\"value\":1}");
        oldMessage.ChannelGeneration = generationA;
        Assert.True(await store.EnqueueAsync(oldMessage, 1_000_000, TimeSpan.FromDays(7)));

        var generationB = await store.ActivateChannelGenerationAsync(4, "destination-b");
        Assert.Equal(2, generationB);
        Assert.Null(await store.ClaimNextAsync(4, "destination-b", generationB, now, now.AddSeconds(30), 3));
        Assert.Null(await store.ClaimNextAsync(4, "destination-a", generationA, now, now.AddSeconds(30), 3));

        var newMessage = CreateMessage("new-destination", "destination-b", "{\"value\":2}");
        newMessage.ChannelGeneration = generationB;
        Assert.True(await store.EnqueueAsync(newMessage, 1_000_000, TimeSpan.FromDays(7)));
        var claimAt = DateTimeOffset.UtcNow.AddSeconds(1);
        Assert.Null(await store.ClaimNextAsync(4, "destination-a", generationA, claimAt, claimAt.AddSeconds(30), 3));
        var claimed = await store.ClaimNextAsync(4, "destination-b", generationB, claimAt, claimAt.AddSeconds(30), 3);
        Assert.Equal("new-destination", claimed?.MessageId);

        var generationAAgain = await store.ActivateChannelGenerationAsync(4, "destination-a");
        Assert.Equal(3, generationAAgain);
    }

    [Fact]
    public async Task InitializeMigratesPreviousQueueSchemaBeforeCreatingGenerationIndex()
    {
        var path = CreateDatabasePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var createdAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "CREATE TABLE \"ReliableMessages\" (\"MessageId\" TEXT PRIMARY KEY, \"ChannelId\" INTEGER NOT NULL, \"ChannelVersion\" TEXT NOT NULL, \"Payload\" TEXT NOT NULL, \"PayloadBytes\" INTEGER NOT NULL, \"Status\" TEXT NOT NULL, \"RetryCount\" INTEGER NOT NULL DEFAULT 0, \"CreatedAt\" TEXT NOT NULL, \"ExpiresAt\" TEXT NOT NULL, \"LeaseUntil\" TEXT NULL, \"NextRetryAt\" TEXT NULL, \"AcknowledgedAt\" TEXT NULL, \"LastError\" TEXT NULL);";
            await command.ExecuteNonQueryAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = "INSERT INTO ReliableMessages (MessageId, ChannelId, ChannelVersion, Payload, PayloadBytes, Status, RetryCount, CreatedAt, ExpiresAt, NextRetryAt) VALUES ('legacy-pending', 4, 'legacy-version', '{\"value\":3}', 11, 'Pending', 0, $createdAt, $expiresAt, $createdAt)";
            seed.Parameters.AddWithValue("$createdAt", createdAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            seed.Parameters.AddWithValue("$expiresAt", createdAt.AddHours(1).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            await seed.ExecuteNonQueryAsync();
        }

        var store = new SqliteReliableMessageStore(path);
        await store.InitializeAsync();
        var generation = await store.ActivateChannelGenerationAsync(4, "legacy-version");
        Assert.Equal(1, generation);
        var recovered = await store.ClaimNextAsync(4, "legacy-version", generation, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30), 3);
        Assert.NotNull(recovered);
        Assert.Equal("legacy-pending", recovered.MessageId);
        Assert.Equal("{\"value\":3}", recovered.Payload);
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
