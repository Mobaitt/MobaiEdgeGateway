// 业务说明：子进程提交或确认可靠消息后保持存活，由父测试强制终止以模拟真实崩溃。
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Host;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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

if (args.Length != 2 || args[0] is not ("commit" or "ack"))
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

if (!await store.EnqueueAsync(message, 1024 * 1024, TimeSpan.FromDays(1)))
    return 3;

if (args[0] == "ack")
{
    var claimed = await store.ClaimNextAsync(17, now, now.AddSeconds(30), 3);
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
