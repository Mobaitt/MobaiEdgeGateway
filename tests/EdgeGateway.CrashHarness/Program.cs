// 业务说明：子进程提交或确认可靠消息后保持存活，由父测试强制终止以模拟真实崩溃。
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Host;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

if (args.Length == 2 && args[0] == "migrate")
{
    await using var services = new ServiceCollection()
        .AddLogging()
        .AddEdgeGateway(args[1])
        .BuildServiceProvider();
    await services.InitializeDatabaseAsync();
    await using var scope = services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
    Console.WriteLine($"MIGRATED devices={await db.Devices.CountAsync()} points={await db.DataPoints.CountAsync()} channels={await db.Channels.CountAsync()}");
    return 0;
}

if (args.Length != 2 || args[0] is not ("precommit" or "commit" or "sent-before-ack" or "ack"))
    return 2;

var store = new SqliteReliableMessageStore(args[1]);
await store.InitializeAsync();
var now = DateTimeOffset.UtcNow;
var message = new ReliableQueueMessage
{
    MessageId = "crash-window-stable-id",
    ChannelId = 17,
    ChannelVersion = "test-channel-v1",
    Payload = "{\"value\":42}",
    CreatedAt = now,
    ExpiresAt = now.AddHours(1)
};

message.ChannelGeneration = await store.ActivateChannelGenerationAsync(message.ChannelId, message.ChannelVersion);

if (args[0] == "precommit")
{
    // 在真实队列数据库中写入未提交记录，供父进程在事务提交前强制终止本进程。
    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = args[1],
        Mode = SqliteOpenMode.ReadWrite,
        Cache = SqliteCacheMode.Shared
    }.ToString());
    await connection.OpenAsync();
    await using var transaction = await connection.BeginTransactionAsync();
    await using var command = connection.CreateCommand();
    command.Transaction = (SqliteTransaction)transaction;
    command.CommandText = "INSERT INTO ReliableMessages (MessageId, ChannelId, ChannelVersion, ChannelGeneration, Payload, PayloadBytes, Status, RetryCount, CreatedAt, ExpiresAt, NextRetryAt) VALUES ($messageId, $channelId, $version, $generation, $payload, $payloadBytes, 'Pending', 0, $createdAt, $expiresAt, $createdAt)";
    command.Parameters.AddWithValue("$messageId", message.MessageId);
    command.Parameters.AddWithValue("$channelId", message.ChannelId);
    command.Parameters.AddWithValue("$version", message.ChannelVersion);
    command.Parameters.AddWithValue("$generation", message.ChannelGeneration);
    command.Parameters.AddWithValue("$payload", message.Payload);
    command.Parameters.AddWithValue("$payloadBytes", System.Text.Encoding.UTF8.GetByteCount(message.Payload));
    command.Parameters.AddWithValue("$createdAt", message.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    command.Parameters.AddWithValue("$expiresAt", message.ExpiresAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
    await command.ExecuteNonQueryAsync();
    Console.WriteLine("PRECOMMIT");
    Console.Out.Flush();
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}

if (!await store.EnqueueAsync(message, 1024 * 1024, TimeSpan.FromDays(1)))
    return 3;

if (args[0] == "sent-before-ack")
{
    var claimed = await store.ClaimNextAsync(17, message.ChannelVersion, message.ChannelGeneration, now, now.AddMilliseconds(250), 3);
    if (claimed is null)
        return 4;

    // 用本地标记模拟外部系统已完成副作用，但网关尚未来得及持久化 ACK。
    await File.WriteAllTextAsync(args[1] + ".send-marker", claimed.MessageId);
    Console.WriteLine("SENT_BEFORE_ACK");
}
else if (args[0] == "ack")
{
    var claimed = await store.ClaimNextAsync(17, message.ChannelVersion, message.ChannelGeneration, now, now.AddSeconds(30), 3);
    if (claimed is null)
        return 4;
    await store.MarkAcknowledgedAsync(claimed.MessageId, DateTimeOffset.UtcNow);
    Console.WriteLine("ACKNOWLEDGED");
}
else
{
    Console.WriteLine("COMMITTED");
}

Console.Out.Flush();
await Task.Delay(Timeout.InfiniteTimeSpan);
return 0;
