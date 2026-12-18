// 业务说明：验证遥测可靠队列的事务接受、稳定消息标识幂等和实际磁盘配额拒绝规则。
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
using System.Reflection;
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
        var activeGeneration = await store.ActivateChannelGenerationAsync(4, "channel-version-a");
        var message = CreateMessage("stable-message", "channel-version-a", "{\"value\":42}");
        message.ChannelGeneration = activeGeneration;

        Assert.True(await store.EnqueueAsync(message, 1_000_000, TimeSpan.FromDays(7)));
        Assert.True(await store.EnqueueAsync(message, 1, TimeSpan.FromDays(7)));

        var conflictingMessage = CreateMessage("stable-message", "channel-version-a", "{\"value\":43}", activeGeneration);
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
        var generation = await store.ActivateChannelGenerationAsync(4, "v1");

        var message = CreateMessage("over-quota", "v1", "{\"value\":1}");
        message.ChannelGeneration = generation;
        var accepted = await store.EnqueueAsync(message, 1, TimeSpan.FromDays(7));

        Assert.False(accepted);
        Assert.Equal(0, (await store.GetStatisticsAsync()).PendingCount);
    }

    /// <summary>消息达到配置的有效期后进入可查询的 Expired 终态，并保存明确过期原因。</summary>
    [Fact]
    public async Task MessageTtlExpiresWithRecordedReasonInsteadOfBeingCountedAsDelivery()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path);
        await store.InitializeAsync();
        var generation = await store.ActivateChannelGenerationAsync(4, "ttl-channel-v1");
        var now = DateTimeOffset.UtcNow;
        var message = CreateMessage("ttl-expired-message", "ttl-channel-v1", "{\"value\":42}", generation);
        message.CreatedAt = now.AddMinutes(-2);
        message.ExpiresAt = now.AddMinutes(-1);

        Assert.True(await store.EnqueueAsync(message, 1_000_000, TimeSpan.FromDays(7)));
        Assert.Null(await store.ClaimNextAsync(4, "ttl-channel-v1", generation, now, now.AddSeconds(30), 3));

        var statistics = await store.GetStatisticsAsync();
        Assert.Equal(1, statistics.ExpiredCount);
        Assert.Equal(0, statistics.PendingCount);
        Assert.Equal(0, statistics.DeadLetterCount);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"Status\", \"LastError\" FROM \"ReliableMessages\" WHERE \"MessageId\" = $messageId";
        command.Parameters.AddWithValue("$messageId", message.MessageId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Expired", reader.GetString(0));
        Assert.Equal("Message TTL expired", reader.GetString(1));
    }

    /// <summary>磁盘余量不足预留值时，可靠入口拒绝消息并保持队列中没有待发送记录。</summary>
    [Fact]
    public async Task DiskReserveRejectsNewMessageWithoutCreatingPendingAcceptance()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(
            path,
            writeLockWaitTimeoutMs: 5000,
            sqliteBusyTimeoutMs: 5000,
            minimumFreeSpaceBytes: 1_000_000,
            availableFreeSpaceProvider: _ => 999_999);
        await store.InitializeAsync();
        var generation = await store.ActivateChannelGenerationAsync(4, "v1");
        var message = CreateMessage("low-free-space", "v1", "{\"value\":1}", generation);

        Assert.False(await store.EnqueueAsync(message, 1_000_000, TimeSpan.FromDays(7)));
        Assert.Equal(0, (await store.GetStatisticsAsync()).PendingCount);
    }

    /// <summary>无法查询卷可用空间时保守拒绝可靠消息，避免把未能评估的负载报告为已接受。</summary>
    [Fact]
    public async Task UnknownDiskSpaceRejectsNewMessageWithoutCreatingPendingAcceptance()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(
            path,
            writeLockWaitTimeoutMs: 5000,
            sqliteBusyTimeoutMs: 5000,
            minimumFreeSpaceBytes: 0,
            availableFreeSpaceProvider: _ => null);
        await store.InitializeAsync();
        var generation = await store.ActivateChannelGenerationAsync(4, "v1");
        var message = CreateMessage("unknown-free-space", "v1", "{\"value\":1}", generation);

        Assert.False(await store.EnqueueAsync(message, 1_000_000, TimeSpan.FromDays(7)));
        Assert.Equal(0, (await store.GetStatisticsAsync()).PendingCount);
    }

    /// <summary>真实临时数据库目录可查询磁盘余量并允许入队，覆盖 Linux 挂载目录识别路径。</summary>
    [Fact]
    public async Task DatabaseParentDirectoryWithAvailableSpaceAcceptsReliableMessage()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path, minimumFreeSpaceBytes: 0);
        await store.InitializeAsync();
        var generation = await store.ActivateChannelGenerationAsync(4, "real-volume-v1");
        var message = CreateMessage("real-volume-message", "real-volume-v1", "{\"value\":42}", generation);

        Assert.True(await store.EnqueueAsync(message, 1_000_000, TimeSpan.FromDays(7)));
        Assert.Equal(1, (await store.GetStatisticsAsync()).PendingCount);
    }

    /// <summary>卷余量恰好覆盖系统预留和估算写入可接受，少 1 字节则必须拒绝。</summary>
    [Fact]
    public async Task DiskReserveBoundaryRequiresEstimatedGrowthPlusConfiguredReserve()
    {
        const string payload = "{\"value\":42}";
        const long reserveBytes = 1234;
        var growthBytes = System.Text.Encoding.UTF8.GetByteCount(payload) + 4096L;

        var exactPath = CreateDatabasePath();
        var exactStore = new SqliteReliableMessageStore(exactPath, 5000, 5000, reserveBytes, _ => reserveBytes + growthBytes);
        await exactStore.InitializeAsync();
        var exactGeneration = await exactStore.ActivateChannelGenerationAsync(4, "boundary-v1");
        var exactMessage = CreateMessage("exact-space", "boundary-v1", payload, exactGeneration);
        Assert.True(await exactStore.EnqueueAsync(exactMessage, 1_000_000, TimeSpan.FromDays(7)));

        var shortPath = CreateDatabasePath();
        var shortStore = new SqliteReliableMessageStore(shortPath, 5000, 5000, reserveBytes, _ => reserveBytes + growthBytes - 1);
        await shortStore.InitializeAsync();
        var shortGeneration = await shortStore.ActivateChannelGenerationAsync(4, "boundary-v1");
        var shortMessage = CreateMessage("one-byte-short", "boundary-v1", payload, shortGeneration);
        Assert.False(await shortStore.EnqueueAsync(shortMessage, 1_000_000, TimeSpan.FromDays(7)));
    }

    /// <summary>可靠队列进程内写锁等待超过配置上限时必须拒绝当前操作。</summary>
    [Fact]
    public async Task InProcessWriteLockWaitIsBounded()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path, writeLockWaitTimeoutMs: 75);
        await store.InitializeAsync();
        var writeLock = (SemaphoreSlim)typeof(SqliteReliableMessageStore)
            .GetField("_writeLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        await writeLock.WaitAsync();

        try
        {
            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            await Assert.ThrowsAsync<TimeoutException>(() => store.ActivateChannelGenerationAsync(4, "v1"));
            Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, 50, 1000);
        }
        finally
        {
            writeLock.Release();
        }
    }

    [Fact]
    public async Task SqliteWriterConflictRejectsAcceptanceAndAllowsRetryAfterRecovery()
    {
        var path = CreateDatabasePath();
        var store = new SqliteReliableMessageStore(path, sqliteBusyTimeoutMs: 75);
        await store.InitializeAsync();
        var generation = await store.ActivateChannelGenerationAsync(4, "v1");

        await using var competingConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            // 通过独立缓存争用文件级写锁，验证 SQLite busy_timeout，而不是 Shared Cache 的 SQLITE_LOCKED。
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString());
        await competingConnection.OpenAsync();
        await using (var transaction = await competingConnection.BeginTransactionAsync())
        {
            await using var lockCommand = competingConnection.CreateCommand();
            lockCommand.Transaction = (SqliteTransaction)transaction;
            lockCommand.CommandText = "INSERT INTO ReliableChannelState (ChannelId, ChannelVersion, Generation) VALUES (999, 'lock-holder', 1)";
            await lockCommand.ExecuteNonQueryAsync();

            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            await Assert.ThrowsAsync<SqliteException>(() => store.EnqueueAsync(
                CreateMessage("blocked-by-sqlite-lock", "v1", "{\"value\":1}", generation),
                1_000_000,
                TimeSpan.FromDays(7)).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.InRange(System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, 50, 1500);
        }

        Assert.True(await store.EnqueueAsync(
            CreateMessage("blocked-by-sqlite-lock", "v1", "{\"value\":1}", generation),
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
            var generation = await stores[0].ActivateChannelGenerationAsync(4, "channel-version-a");
            var message = CreateMessage("concurrent-stable-message", "channel-version-a", "{\"value\":42}", generation);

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
        await Assert.ThrowsAsync<StaleReliableMessageGenerationException>(() =>
            store.EnqueueAsync(oldMessage, 1_000_000, TimeSpan.FromDays(7)));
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

    private static ReliableQueueMessage CreateMessage(string messageId, string channelVersion, string payload, long generation = 1)
    {
        var now = DateTimeOffset.UtcNow;
        return new ReliableQueueMessage
        {
            MessageId = messageId,
            ChannelId = 4,
            ChannelVersion = channelVersion,
            ChannelGeneration = generation,
            Payload = payload,
            CreatedAt = now,
            ExpiresAt = now.AddHours(1)
        };
    }
}
