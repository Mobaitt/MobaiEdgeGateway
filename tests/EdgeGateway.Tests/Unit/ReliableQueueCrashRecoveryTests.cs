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
    /// <summary>事务提交前强制终止子进程后，重启必须看不到未确认接受的消息。</summary>
    [Fact]
    public async Task CrashBeforeCommit_DoesNotExposeUncommittedMessage()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "reliable.db");
        try
        {
            await KillAfterSignalAsync("precommit", databasePath, "PRECOMMIT");

            var restartedStore = new SqliteReliableMessageStore(databasePath);
            await restartedStore.InitializeAsync();
            var generation = await restartedStore.ActivateChannelGenerationAsync(17, "test-channel-v1");
            var recovered = await restartedStore.ClaimNextAsync(17, "test-channel-v1", generation, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30), 3);

            Assert.Null(recovered);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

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
            var generation = await restartedStore.ActivateChannelGenerationAsync(17, "test-channel-v1");
            var replayed = await restartedStore.ClaimNextAsync(17, "test-channel-v1", generation, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30), 3);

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

    /// <summary>外部发送已成功而 ACK 尚未落库时崩溃，队列必须保留消息并允许至少一次重投。</summary>
    [Fact]
    public async Task CrashAfterExternalSendBeforeAcknowledgement_AllowsExpectedDuplicateDelivery()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "reliable.db");
        try
        {
            await KillAfterSignalAsync("sent-before-ack", databasePath, "SENT_BEFORE_ACK");

            Assert.Equal("crash-window-stable-id", await File.ReadAllTextAsync(databasePath + ".send-marker"));

            var restartedStore = new SqliteReliableMessageStore(databasePath);
            await restartedStore.InitializeAsync();
            var generation = await restartedStore.ActivateChannelGenerationAsync(17, "test-channel-v1");
            var recoveryTime = DateTimeOffset.UtcNow.AddSeconds(5);
            var redelivered = await restartedStore.ClaimNextAsync(
                17, "test-channel-v1", generation, recoveryTime, recoveryTime.AddSeconds(30), 3);

            Assert.NotNull(redelivered);
            Assert.Equal("crash-window-stable-id", redelivered.MessageId);
            Assert.Equal(1, redelivered.RetryCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>恢复旧队列备份后激活新目标时，旧代际可靠消息不得被投递到新目标。</summary>
    [Fact]
    public async Task RestoredQueueWithOldGeneration_IsQuarantinedBeforeNewTargetCanClaim()
    {
        var directory = CreateTemporaryDirectory();
        var sourcePath = Path.Combine(directory, "source-queue.db");
        var restoredPath = Path.Combine(directory, "restored-queue.db");
        try
        {
            var sourceStore = new SqliteReliableMessageStore(sourcePath);
            await sourceStore.InitializeAsync();
            var oldGeneration = await sourceStore.ActivateChannelGenerationAsync(17, "target-a-v1");
            var message = CreateMessage(DateTimeOffset.UtcNow);
            message.ChannelVersion = "target-a-v1";
            message.ChannelGeneration = oldGeneration;
            Assert.True(await sourceStore.EnqueueAsync(message, 1024 * 1024, TimeSpan.FromDays(1)));

            SqliteConnection.ClearAllPools();
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = sourcePath,
                Pooling = false
            }.ToString()))
            await using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = restoredPath,
                Pooling = false
            }.ToString()))
            {
                await source.OpenAsync();
                await backup.OpenAsync();
                source.BackupDatabase(backup);
            }

            SqliteConnection.ClearAllPools();
            var restoredStore = new SqliteReliableMessageStore(restoredPath);
            await restoredStore.InitializeAsync();
            var newGeneration = await restoredStore.ActivateChannelGenerationAsync(17, "target-b-v1");
            var statistics = await restoredStore.GetStatisticsAsync();

            Assert.Equal(oldGeneration + 1, newGeneration);
            Assert.Equal(1, statistics.DeadLetterCount);
            Assert.Equal(0, statistics.PendingCount);
            Assert.Null(await restoredStore.ClaimNextAsync(
                17,
                "target-b-v1",
                newGeneration,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow.AddSeconds(30),
                3));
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
            var generation = await restartedStore.ActivateChannelGenerationAsync(17, "test-channel-v1");
            Assert.Null(await restartedStore.ClaimNextAsync(17, "test-channel-v1", generation, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30), 3));

            var sameMessage = CreateMessage(DateTimeOffset.UtcNow);
            sameMessage.ChannelGeneration = generation;
            Assert.True(await restartedStore.EnqueueAsync(sameMessage, 1024 * 1024, TimeSpan.FromDays(1)));
            Assert.Null(await restartedStore.ClaimNextAsync(17, "test-channel-v1", generation, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddSeconds(30), 3));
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
            var generation = await store.ActivateChannelGenerationAsync(17, "test-channel-v1");
            var createdAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            var message = CreateMessage(createdAt);
            message.ChannelGeneration = generation;
            Assert.True(await store.EnqueueAsync(message, 1024 * 1024, TimeSpan.FromDays(1)));
            Assert.NotNull(await store.ClaimNextAsync(17, "test-channel-v1", generation, createdAt, createdAt.AddSeconds(5), 3));

            var leaseRecoveredAt = createdAt.AddSeconds(6);
            var recovered = await store.ClaimNextAsync(17, "test-channel-v1", generation, leaseRecoveredAt, leaseRecoveredAt.AddSeconds(30), 3);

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
            var generation = await store.ActivateChannelGenerationAsync(17, "test-channel-v1");
            var message = CreateMessage(DateTimeOffset.UtcNow.AddMinutes(-2));
            message.ChannelGeneration = generation;
            Assert.True(await store.EnqueueAsync(message, 1024 * 1024, TimeSpan.FromDays(1)));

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

        var processStarted = false;
        try
        {
            Assert.True(process.Start(), "可靠队列崩溃测试子进程启动失败。");
            processStarted = true;
            var outputTask = process.StandardOutput.ReadLineAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            var signal = await outputTask.WaitAsync(TimeSpan.FromSeconds(15));
            if (signal is null)
            {
                // stdout EOF 只说明管道关闭；先确认子进程结束，才能读取退出码作为失败诊断。
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var error = await errorTask.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Fail($"可靠队列崩溃测试子进程未发出信号，退出码={process.ExitCode}，stderr={error}");
            }
            Assert.Equal(expectedSignal, signal);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            _ = await errorTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            if (processStarted && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            process.Dispose();
        }
    }

    private static string ResolveDotnetHost()
    {
        var configuredHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(configuredHost) && File.Exists(configuredHost))
            return configuredHost;

        // 崩溃子进程应复用当前测试进程实际启动它的 .NET Host，避免 PATH 指向另一套运行时。
        var currentHost = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(currentHost) &&
            File.Exists(currentHost) &&
            string.Equals(Path.GetFileNameWithoutExtension(currentHost), "dotnet", StringComparison.OrdinalIgnoreCase))
            return currentHost;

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
