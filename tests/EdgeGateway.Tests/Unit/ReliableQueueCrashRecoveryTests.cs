// 业务说明：使用独立 SQLite 文件和可强制终止的子进程验证可靠消息提交、ACK 与租约恢复边界。
using System.Diagnostics;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;

namespace EdgeGateway.Tests.Unit;

/// <summary>验证真实进程崩溃后的可靠消息持久化和幂等恢复行为。</summary>
public sealed class ReliableQueueCrashRecoveryTests
{
    [Fact]
    public async Task CrashAfterCommit_ReplaysCommittedMessage()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "reliable.db");
        try
        {
            await KillAfterSignalAsync("commit", databasePath, "COMMITTED");

            var restartedStore = new SqliteReliableMessageStore(databasePath);
            await restartedStore.InitializeAsync();
            var replayed = await restartedStore.ClaimNextAsync(17, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30), 3);

            Assert.NotNull(replayed);
            Assert.Equal("crash-window-stable-id", replayed.MessageId);
            Assert.Equal("{\"value\":42}", replayed.Payload);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CrashAfterAcknowledgement_ReusesStableMessageIdWithoutRequeue()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "reliable.db");
        try
        {
            await KillAfterSignalAsync("ack", databasePath, "ACKNOWLEDGED");

            var restartedStore = new SqliteReliableMessageStore(databasePath);
            await restartedStore.InitializeAsync();
            Assert.Null(await restartedStore.ClaimNextAsync(17, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30), 3));

            var sameMessage = CreateMessage(DateTimeOffset.UtcNow);
            Assert.True(await restartedStore.EnqueueAsync(sameMessage, 1024 * 1024, TimeSpan.FromDays(1)));
            Assert.Null(await restartedStore.ClaimNextAsync(17, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30), 3));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ExpiredLease_IsRecoveredAndMessageCanBeClaimedAgain()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "reliable.db");
        try
        {
            var store = new SqliteReliableMessageStore(databasePath);
            await store.InitializeAsync();
            var createdAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            Assert.True(await store.EnqueueAsync(CreateMessage(createdAt), 1024 * 1024, TimeSpan.FromDays(1)));
            Assert.NotNull(await store.ClaimNextAsync(17, createdAt, createdAt.AddSeconds(5), 3));

            var leaseRecoveredAt = createdAt.AddSeconds(6);
            var recovered = await store.ClaimNextAsync(17, leaseRecoveredAt, leaseRecoveredAt.AddSeconds(30), 3);

            Assert.NotNull(recovered);
            Assert.Equal("crash-window-stable-id", recovered.MessageId);
            Assert.Equal(1, recovered.RetryCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task StatisticsExposeDatabaseUsageAndOldestPendingAge()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "reliable.db");
        try
        {
            var store = new SqliteReliableMessageStore(databasePath);
            await store.InitializeAsync();
            Assert.True(await store.EnqueueAsync(CreateMessage(DateTimeOffset.UtcNow.AddMinutes(-2)), 1024 * 1024, TimeSpan.FromDays(1)));

            var statistics = await store.GetStatisticsAsync();

            Assert.True(statistics.StorageBytes > 0);
            Assert.InRange(statistics.OldestPendingAgeSeconds, 100, 180);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task KillAfterSignalAsync(string mode, string databasePath, string expectedSignal)
    {
        var harnessPath = Path.Combine(AppContext.BaseDirectory, "EdgeGateway.CrashHarness.dll");
        Assert.True(File.Exists(harnessPath), $"可靠队列崩溃测试子程序未复制到输出目录：{harnessPath}");
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ResolveDotnetHost(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add(harnessPath);
        process.StartInfo.ArgumentList.Add(mode);
        process.StartInfo.ArgumentList.Add(databasePath);

        try
        {
            Assert.True(process.Start(), "可靠队列崩溃测试子进程启动失败。");
            var outputTask = process.StandardOutput.ReadLineAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            var signal = await outputTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(expectedSignal, signal);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            _ = await errorTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            process.Dispose();
        }
    }

    private static string ResolveDotnetHost()
    {
        var configuredHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(configuredHost) && File.Exists(configuredHost))
            return configuredHost;

        var runtimeDirectory = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
        var dotnetRoot = runtimeDirectory.Parent?.Parent?.Parent?.FullName;
        var hostName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var rootHost = dotnetRoot is null ? null : Path.Combine(dotnetRoot, hostName);
        return rootHost is not null && File.Exists(rootHost) ? rootHost : hostName;
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gateway-crash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static ReliableQueueMessage CreateMessage(DateTimeOffset createdAt) => new()
    {
        MessageId = "crash-window-stable-id",
        ChannelId = 17,
        ChannelVersion = "test-channel-v1",
        Payload = "{\"value\":42}",
        CreatedAt = createdAt,
        ExpiresAt = createdAt.AddHours(1)
    };
}
