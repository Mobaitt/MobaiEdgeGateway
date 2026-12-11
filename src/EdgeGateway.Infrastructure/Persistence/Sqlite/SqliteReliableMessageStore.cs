using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Sending.Models;
using Microsoft.Data.Sqlite;
using System.Globalization;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>独立于配置库的 SQLite 持久化遥测队列。</summary>
public sealed class SqliteReliableMessageStore : IReliableMessageStore
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SqliteReliableMessageStore(string databasePath)
    {
        var fullPath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await ExecuteAsync(connection, null, "PRAGMA journal_mode=WAL;", cancellationToken);
        await ExecuteAsync(connection, null, "PRAGMA synchronous=FULL;", cancellationToken);
        await ExecuteAsync(connection, null,
            """
            CREATE TABLE IF NOT EXISTS "ReliableMessages" (
                "MessageId" TEXT NOT NULL PRIMARY KEY,
                "ChannelId" INTEGER NOT NULL,
                "ChannelVersion" TEXT NOT NULL,
                "Payload" TEXT NOT NULL,
                "PayloadBytes" INTEGER NOT NULL,
                "Status" TEXT NOT NULL,
                "RetryCount" INTEGER NOT NULL DEFAULT 0,
                "CreatedAt" TEXT NOT NULL,
                "ExpiresAt" TEXT NOT NULL,
                "LeaseUntil" TEXT NULL,
                "NextRetryAt" TEXT NULL,
                "AcknowledgedAt" TEXT NULL,
                "LastError" TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ReliableMessages_Schedule"
                ON "ReliableMessages" ("ChannelId", "Status", "NextRetryAt", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_ReliableMessages_Lease"
                ON "ReliableMessages" ("Status", "LeaseUntil");
            CREATE INDEX IF NOT EXISTS "IX_ReliableMessages_Expiry"
                ON "ReliableMessages" ("Status", "ExpiresAt");
            """, cancellationToken);
    }

    public async Task<bool> EnqueueAsync(
        ReliableQueueMessage message,
        long maxPayloadBytes,
        TimeSpan terminalRetention,
        CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = connection.BeginTransaction();
            await CleanupWithinTransactionAsync(connection, transaction, message.CreatedAt, terminalRetention, cancellationToken);

            var payloadBytes = System.Text.Encoding.UTF8.GetByteCount(message.Payload);
            await using (var quotaCommand = connection.CreateCommand())
            {
                quotaCommand.Transaction = transaction;
                quotaCommand.CommandText = "SELECT COALESCE(SUM(\"PayloadBytes\"), 0) FROM \"ReliableMessages\"";
                var currentBytes = Convert.ToInt64(await quotaCommand.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
                if (maxPayloadBytes > 0 && currentBytes + payloadBytes > maxPayloadBytes)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return false;
                }
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO "ReliableMessages"
                    ("MessageId", "ChannelId", "ChannelVersion", "Payload", "PayloadBytes", "Status", "RetryCount", "CreatedAt", "ExpiresAt", "NextRetryAt")
                VALUES ($messageId, $channelId, $channelVersion, $payload, $payloadBytes, 'Pending', 0, $createdAt, $expiresAt, $createdAt);
                """;
            command.Parameters.AddWithValue("$messageId", message.MessageId);
            command.Parameters.AddWithValue("$channelId", message.ChannelId);
            command.Parameters.AddWithValue("$channelVersion", message.ChannelVersion);
            command.Parameters.AddWithValue("$payload", message.Payload);
            command.Parameters.AddWithValue("$payloadBytes", payloadBytes);
            command.Parameters.AddWithValue("$createdAt", Format(message.CreatedAt));
            command.Parameters.AddWithValue("$expiresAt", Format(message.ExpiresAt));
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<ReliableQueueMessage?> ClaimNextAsync(
        int channelId,
        DateTimeOffset now,
        DateTimeOffset leaseUntil,
        int maxRetries,
        CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = connection.BeginTransaction();
            await RecoverExpiredLeasesAsync(connection, transaction, channelId, now, maxRetries, cancellationToken);
            await ExpireDueMessagesAsync(connection, transaction, channelId, now, cancellationToken);

            string? messageId;
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText =
                    """
                    SELECT "MessageId" FROM "ReliableMessages"
                    WHERE "ChannelId" = $channelId
                      AND "Status" IN ('Pending', 'Retry')
                      AND "NextRetryAt" <= $now
                      AND "ExpiresAt" > $now
                    ORDER BY "CreatedAt", "MessageId"
                    LIMIT 1;
                    """;
                select.Parameters.AddWithValue("$channelId", channelId);
                select.Parameters.AddWithValue("$now", Format(now));
                messageId = await select.ExecuteScalarAsync(cancellationToken) as string;
            }

            if (messageId is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            await using (var claim = connection.CreateCommand())
            {
                claim.Transaction = transaction;
                claim.CommandText =
                    """
                    UPDATE "ReliableMessages"
                    SET "Status" = 'Sending', "LeaseUntil" = $leaseUntil, "NextRetryAt" = NULL
                    WHERE "MessageId" = $messageId AND "Status" IN ('Pending', 'Retry');
                    """;
                claim.Parameters.AddWithValue("$leaseUntil", Format(leaseUntil));
                claim.Parameters.AddWithValue("$messageId", messageId);
                if (await claim.ExecuteNonQueryAsync(cancellationToken) != 1)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return null;
                }
            }

            ReliableQueueMessage message;
            await using (var read = connection.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText =
                    "SELECT \"ChannelId\", \"ChannelVersion\", \"Payload\", \"RetryCount\", \"CreatedAt\", \"ExpiresAt\" FROM \"ReliableMessages\" WHERE \"MessageId\" = $messageId";
                read.Parameters.AddWithValue("$messageId", messageId);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                message = new ReliableQueueMessage
                {
                    MessageId = messageId,
                    ChannelId = reader.GetInt32(0),
                    ChannelVersion = reader.GetString(1),
                    Payload = reader.GetString(2),
                    RetryCount = reader.GetInt32(3),
                    CreatedAt = Parse(reader.GetString(4)),
                    ExpiresAt = Parse(reader.GetString(5)),
                    LeaseUntil = leaseUntil,
                    Status = "Sending"
                };
            }

            await transaction.CommitAsync(cancellationToken);
            return message;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(
            "UPDATE \"ReliableMessages\" SET \"Status\" = 'Acknowledged', \"AcknowledgedAt\" = $now, \"LeaseUntil\" = NULL, \"LastError\" = NULL WHERE \"MessageId\" = $messageId AND \"Status\" = 'Sending'",
            command => { command.Parameters.AddWithValue("$now", Format(acknowledgedAt)); command.Parameters.AddWithValue("$messageId", messageId); },
            cancellationToken);

    public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(
            "UPDATE \"ReliableMessages\" SET \"Status\" = 'Expired', \"LeaseUntil\" = NULL, \"NextRetryAt\" = NULL, \"LastError\" = $reason WHERE \"MessageId\" = $messageId AND \"Status\" NOT IN ('Acknowledged', 'DeadLetter', 'Expired')",
            command => { command.Parameters.AddWithValue("$reason", LimitError(reason)); command.Parameters.AddWithValue("$messageId", messageId); },
            cancellationToken);

    public Task ScheduleRetryAsync(
        string messageId,
        int retryCount,
        int maxRetries,
        DateTimeOffset nextRetryAt,
        string error,
        CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(
            """
            UPDATE "ReliableMessages"
            SET "RetryCount" = $retryCount,
                "Status" = CASE WHEN $retryCount > $maxRetries THEN 'DeadLetter' ELSE 'Retry' END,
                "NextRetryAt" = CASE WHEN $retryCount > $maxRetries THEN NULL ELSE $nextRetryAt END,
                "LeaseUntil" = NULL,
                "LastError" = $error
            WHERE "MessageId" = $messageId AND "Status" = 'Sending';
            """,
            command =>
            {
                command.Parameters.AddWithValue("$retryCount", retryCount);
                command.Parameters.AddWithValue("$maxRetries", maxRetries);
                command.Parameters.AddWithValue("$nextRetryAt", Format(nextRetryAt));
                command.Parameters.AddWithValue("$error", LimitError(error));
                command.Parameters.AddWithValue("$messageId", messageId);
            },
            cancellationToken);

    public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) =>
        ExecuteWriteAsync(
            "UPDATE \"ReliableMessages\" SET \"Status\" = 'Expired', \"LeaseUntil\" = NULL, \"NextRetryAt\" = NULL, \"LastError\" = $reason WHERE \"ChannelId\" = $channelId AND \"Status\" NOT IN ('Acknowledged', 'DeadLetter', 'Expired')",
            command => { command.Parameters.AddWithValue("$reason", LimitError(reason)); command.Parameters.AddWithValue("$channelId", channelId); },
            cancellationToken);

    public async Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var transaction = connection.BeginTransaction();
            await ExpireDueMessagesAsync(connection, transaction, null, now, cancellationToken);
            await DeleteTerminalMessagesAsync(connection, transaction, now - terminalRetention, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                COALESCE(SUM(CASE WHEN "Status" = 'Pending' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN "Status" = 'Sending' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN "Status" = 'Retry' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN "Status" = 'DeadLetter' THEN 1 ELSE 0 END), 0),
                COALESCE(SUM("PayloadBytes"), 0)
            FROM "ReliableMessages";
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new ReliableQueueStatistics(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4));
    }

    public async Task CheckpointAsync(CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await ExecuteAsync(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);", cancellationToken);
        }
        finally { _writeLock.Release(); }
    }

    private async Task ExecuteWriteAsync(string sql, Action<SqliteCommand> configure, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            configure(command);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally { _writeLock.Release(); }
    }

    private static async Task RecoverExpiredLeasesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int channelId,
        DateTimeOffset now,
        int maxRetries,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE "ReliableMessages"
            SET "RetryCount" = "RetryCount" + 1,
                "Status" = CASE WHEN "RetryCount" + 1 > $maxRetries THEN 'DeadLetter' ELSE 'Retry' END,
                "NextRetryAt" = CASE WHEN "RetryCount" + 1 > $maxRetries THEN NULL ELSE $now END,
                "LeaseUntil" = NULL,
                "LastError" = 'Delivery lease expired; recovered after worker restart'
            WHERE "ChannelId" = $channelId AND "Status" = 'Sending' AND "LeaseUntil" <= $now;
            """;
        command.Parameters.AddWithValue("$maxRetries", maxRetries);
        command.Parameters.AddWithValue("$now", Format(now));
        command.Parameters.AddWithValue("$channelId", channelId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task ExpireDueMessagesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        int? channelId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE "ReliableMessages"
            SET "Status" = 'Expired', "LeaseUntil" = NULL, "NextRetryAt" = NULL, "LastError" = 'Message TTL expired'
            WHERE "Status" IN ('Pending', 'Retry', 'Sending') AND "ExpiresAt" <= $now
              AND ($channelId IS NULL OR "ChannelId" = $channelId);
            """;
        command.Parameters.AddWithValue("$now", Format(now));
        command.Parameters.AddWithValue("$channelId", channelId.HasValue ? channelId.Value : DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DeleteTerminalMessagesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DateTimeOffset createdBefore,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM \"ReliableMessages\" WHERE \"Status\" IN ('Acknowledged', 'DeadLetter', 'Expired') AND \"CreatedAt\" <= $createdBefore";
        command.Parameters.AddWithValue("$createdBefore", Format(createdBefore));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CleanupWithinTransactionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DateTimeOffset now,
        TimeSpan terminalRetention,
        CancellationToken cancellationToken)
    {
        await ExpireDueMessagesAsync(connection, transaction, null, now, cancellationToken);
        await DeleteTerminalMessagesAsync(connection, transaction, now - terminalRetention, cancellationToken);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await ExecuteAsync(connection, null, "PRAGMA busy_timeout=5000;", cancellationToken);
        await ExecuteAsync(connection, null, "PRAGMA synchronous=FULL;", cancellationToken);
        return connection;
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Format(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string LimitError(string value) => value.Length <= 1000 ? value : value[..1000];
}
