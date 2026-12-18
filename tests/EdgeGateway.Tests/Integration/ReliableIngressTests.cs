// 业务说明：验证可靠遥测快照直接进入 SQLite 通道入口，不经过可覆盖的 LatestOnly 内存队列，并检查停机排空边界。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Domain.DataPoints;
using Microsoft.Extensions.DependencyInjection;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.Data.Sqlite;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Application.Configuration;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>验证可靠遥测在通道入口和发送服务停机期间的接受语义。</summary>
public sealed class ReliableIngressTests
{
    [Fact]
    public async Task OfflineMqttBroker_DoesNotBlockReliableIngressReadiness()
    {
        var store = new InMemoryReliableStore();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "offline-mqtt-ingress",
            Name = "离线 MQTT 可靠通道",
            Protocol = SendProtocol.Mqtt,
            Endpoint = "mqtt://127.0.0.1:1",
            MqttTopic = "gateway/offline",
            MqttQos = 1,
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();

        // 本地配置与队列代际正常时，Broker 离线不应阻止入口就绪和 SQLite 提交。
        await context.Sender.InitializeChannelsAsync();
        var result = Assert.Single(await context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 31,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]));

        Assert.Equal(IngressStatus.Accepted, result.Status);
        Assert.True(context.Sender.IsChannelRuntimeRunning(channel.Id));
        Assert.Single(store.Messages);
    }

    /// <summary>验证 Broker 冷启动离线时，1000 个可靠快照都只在实际 SQLite 提交后报告已接受。</summary>
    [Fact]
    public async Task OfflineMqttBroker_PersistsOneThousandAcceptedSnapshotsToSqlite()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"gateway-queue-capacity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var store = new SqliteReliableMessageStore(Path.Combine(directory, "message-queue.db"), minimumFreeSpaceBytes: 0);
        var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        try
        {
            await store.InitializeAsync();
            var point = await context.AddPointAsync();
            var channel = new Channel
            {
                Code = "offline-mqtt-sqlite-capacity",
                Name = "离线 MQTT SQLite 容量验证",
                Protocol = SendProtocol.Mqtt,
                Endpoint = "mqtt://127.0.0.1:1",
                MqttTopic = "gateway/offline",
                MqttQos = 1,
                IsEnabled = true,
                EnableOfflineStorage = true,
                MaxRetries = 100
            };
            context.Db.Channels.Add(channel);
            await context.Db.SaveChangesAsync();
            context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
            {
                ChannelId = channel.Id,
                DataPointId = point.Id,
                IsEnabled = true
            });
            await context.Db.SaveChangesAsync();
            await context.Sender.InitializeChannelsAsync();

            var accepted = 0;
            for (var index = 0; index < 1000; index++)
            {
                var result = Assert.Single(await context.Sender.DispatchWithResultAsync([new CollectedData
                {
                    DataPointId = point.Id,
                    DeviceId = point.DeviceId,
                    Tag = point.Tag,
                    DataPointName = point.Name,
                    Value = index,
                    Quality = DataQuality.Good,
                    Timestamp = DateTime.UtcNow
                }]));
                Assert.Equal(IngressStatus.Accepted, result.Status);
                accepted++;
            }

            var statistics = await store.GetStatisticsAsync();
            var statuses = await ReadQueueStatusCountsAsync(Path.Combine(directory, "message-queue.db"));
            Assert.Equal(1000, accepted);
            Assert.Equal(1000, statistics.PendingCount + statistics.SendingCount + statistics.RetryCount);
            Assert.Equal(0, statistics.DeadLetterCount);
            Assert.Equal(0, statuses.GetValueOrDefault("Expired"));
        }
        finally
        {
            await context.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>验证 1000 个离线 Accepted 在发送服务重启后经本地 MQTT Broker 恢复并逐条得到 QoS1 发布确认。</summary>
    [Fact]
    public async Task OfflineMqttMessages_AreRestoredAfterServiceRestartAndAcknowledgedByLocalBroker()
    {
        const int messageCount = 1000;
        var directory = Path.Combine(Path.GetTempPath(), $"gateway-mqtt-recovery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "message-queue.db");
        var store = new SqliteReliableMessageStore(databasePath, minimumFreeSpaceBytes: 0);
        var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton<IReliableMessageStore>(store);
            services.Configure<GatewayOptions>(options =>
            {
                options.Send.StartupChannelInitializationBudgetMs = 1000;
                options.ReliableQueue.PollIntervalMs = 100;
                options.ReliableQueue.TerminalRetentionDays = 7;
                options.ReliableQueue.MessageTtlHours = 24;
            });
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        using var reservation = new TcpListener(IPAddress.Loopback, 0);
        reservation.Start();
        var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        reservation.Stop();

        var factory = new MqttFactory();
        using var server = factory.CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback)
            .WithDefaultEndpointPort(port)
            .Build());
        using var subscriber = factory.CreateMqttClient();
        var acceptedIds = new HashSet<string>(StringComparer.Ordinal);
        var receivedIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var deliveredCount = 0;
        var allMessagesReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DataSendService? restartedSender = null;
        var serverStarted = false;

        try
        {
            await store.InitializeAsync(timeout.Token);
            var point = await context.AddPointAsync();
            var topic = $"gateway/round6/{Guid.NewGuid():N}";
            var channel = new Channel
            {
                Code = "round6-mqtt-recovery",
                Name = "Round6 本地 Broker 恢复验证",
                Protocol = SendProtocol.Mqtt,
                Endpoint = $"mqtt://127.0.0.1:{port}",
                MqttTopic = topic,
                MqttQos = 1,
                IsEnabled = true,
                EnableOfflineStorage = true,
                MaxRetries = 100
            };
            context.Db.Channels.Add(channel);
            await context.Db.SaveChangesAsync(timeout.Token);
            context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
            {
                ChannelId = channel.Id,
                DataPointId = point.Id,
                IsEnabled = true
            });
            await context.Db.SaveChangesAsync(timeout.Token);

            // Broker 尚未启动时只验证本地配置、可靠队列代际和 SQLite 入队，不触发物理网络重试。
            await context.Sender.InitializeChannelsAsync(timeout.Token);
            for (var index = 0; index < messageCount; index++)
            {
                var result = Assert.Single(await context.Sender.DispatchWithResultAsync([new CollectedData
                {
                    DataPointId = point.Id,
                    DeviceId = point.DeviceId,
                    Tag = point.Tag,
                    DataPointName = point.Name,
                    Value = index,
                    Quality = DataQuality.Good,
                    Timestamp = DateTime.UtcNow
                }], timeout.Token));
                Assert.Equal(IngressStatus.Accepted, result.Status);
                Assert.False(string.IsNullOrWhiteSpace(result.MessageId));
                Assert.True(acceptedIds.Add(result.MessageId));
            }

            var offlineStatuses = await ReadQueueStatusCountsAsync(databasePath, timeout.Token);
            Assert.Equal(messageCount, offlineStatuses.GetValueOrDefault("Pending") + offlineStatuses.GetValueOrDefault("Sending") + offlineStatuses.GetValueOrDefault("Retry"));
            Assert.Equal(0, offlineStatuses.GetValueOrDefault("DeadLetter"));
            Assert.Equal(0, offlineStatuses.GetValueOrDefault("Expired"));

            // 关闭旧发送服务模拟网关进程重启，保留独立 SQLite 队列与数据库中的通道配置。
            await context.Sender.DisposeAllAsync();

            subscriber.ApplicationMessageReceivedAsync += args =>
            {
                Interlocked.Increment(ref deliveredCount);
                var json = Encoding.UTF8.GetString(args.ApplicationMessage.PayloadSegment);
                using var payload = JsonDocument.Parse(json);
                var messageId = payload.RootElement.GetProperty("messageId").GetString();
                if (!string.IsNullOrWhiteSpace(messageId) && receivedIds.TryAdd(messageId, 0) && receivedIds.Count == messageCount)
                    allMessagesReceived.TrySetResult();
                return Task.CompletedTask;
            };
            await server.StartAsync();
            serverStarted = true;
            await subscriber.ConnectAsync(new MqttClientOptionsBuilder()
                .WithTcpServer("127.0.0.1", port)
                .WithClientId("round6-test-subscriber")
                .Build(), timeout.Token);
            await subscriber.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(filter => filter
                    .WithTopic(topic)
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
                .Build(), timeout.Token);

            restartedSender = new DataSendService(
                context.Services,
                context.Services.GetRequiredService<ISendStrategyRegistry>(),
                context.Services.GetRequiredService<ILogger<DataSendService>>(),
                context.Services.GetRequiredService<IOptions<GatewayOptions>>(),
                store);
            await restartedSender.InitializeChannelsAsync(timeout.Token);
            await allMessagesReceived.Task.WaitAsync(timeout.Token);

            Assert.Equal(acceptedIds, receivedIds.Keys.ToHashSet(StringComparer.Ordinal));
            var acknowledgementDeadline = Stopwatch.StartNew();
            Dictionary<string, HashSet<string>> finalRows = new(StringComparer.Ordinal);
            while (acknowledgementDeadline.Elapsed < TimeSpan.FromSeconds(30))
            {
                finalRows = await ReadQueueMessageIdsByStatusAsync(databasePath, timeout.Token);
                var acknowledgedIds = finalRows.GetValueOrDefault("Acknowledged") ?? [];
                var inFlightCount = new[] { "Pending", "Sending", "Retry", "DeadLetter", "Expired" }
                    .Sum(status => finalRows.GetValueOrDefault(status)?.Count ?? 0);
                if (acknowledgedIds.SetEquals(acceptedIds) && inFlightCount == 0)
                    break;
                await Task.Delay(TimeSpan.FromMilliseconds(100), timeout.Token);
            }

            var actualAcknowledgedIds = finalRows.GetValueOrDefault("Acknowledged") ?? [];
            var missingAcknowledgements = acceptedIds.Except(actualAcknowledgedIds).Take(10).ToArray();
            Assert.True(acceptedIds.SetEquals(actualAcknowledgedIds),
                $"SQLite 未在 30 秒内持久化全部 Broker ACK。ack={actualAcknowledgedIds.Count}, accepted={acceptedIds.Count}, " +
                $"subscriberUnique={receivedIds.Count}, deliveryCount={Volatile.Read(ref deliveredCount)}, " +
                $"missing=[{string.Join(",", missingAcknowledgements)}], statuses={string.Join(",", finalRows.Select(pair => $"{pair.Key}:{pair.Value.Count}"))}");
            Assert.All(new[] { "Pending", "Sending", "Retry", "DeadLetter", "Expired" }, status =>
                Assert.Empty(finalRows.GetValueOrDefault(status) ?? []));
        }
        finally
        {
            if (restartedSender is not null)
                await restartedSender.DisposeAllAsync();
            if (subscriber.IsConnected)
                await subscriber.DisconnectAsync();
            if (serverStarted)
                await server.StopAsync();
            await context.DisposeAsync();
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>验证数据库中遗留的 QoS0 可靠通道被隔离，不能产生可靠队列 Accepted。</summary>
    [Fact]
    public async Task UnsupportedHistoricalReliableChannel_IsExcludedFromIngressAndReported()
    {
        var store = new InMemoryReliableStore();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "legacy-invalid-qos0",
            Name = "历史非法 QoS0 通道",
            Protocol = SendProtocol.Mqtt,
            MqttQos = 0,
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { Channel = channel, DataPoint = point, IsEnabled = true });
        await context.Db.SaveChangesAsync();

        await context.Sender.InitializeChannelsAsync();
        var status = context.Sender.GetChannelRuntimeStatus(channel.Id);
        var results = await context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 1,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]);

        Assert.Equal(ChannelCapabilityValidator.UnsupportedCode, status.ConfigurationErrorCode);
        Assert.False(status.IngressReady);
        Assert.DoesNotContain(results, result => result.Status == IngressStatus.Accepted);
        Assert.Empty(store.Messages);
    }

    /// <summary>验证可靠通道变为非法配置时保留既有消息，配置修复后也不会把旧代际重新绑定到新目标。</summary>
    [Fact]
    public async Task UnsupportedConfigurationTransition_PreservesOldMessagesWithoutRebinding()
    {
        var store = new InMemoryReliableStore();
        var strategy = new CountingSendStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(strategy);
        });
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<CountingSendStrategy>(SendProtocol.Mqtt);
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "reliable-capability-transition",
            Name = "可靠能力变更通道",
            Protocol = SendProtocol.Mqtt,
            Endpoint = "mqtt://old-target:1883",
            MqttTopic = "gateway/old-target",
            MqttQos = 1,
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { Channel = channel, DataPoint = point, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();
        var accepted = Assert.Single(await context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 5,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]));
        Assert.Equal(IngressStatus.Accepted, accepted.Status);
        var oldMessage = Assert.Single(store.Messages);

        channel.MqttQos = 0;
        await context.Db.SaveChangesAsync();
        await context.Sender.RefreshChannelsCacheForceAsync();

        Assert.Equal(ChannelCapabilityValidator.UnsupportedCode, context.Sender.GetChannelRuntimeStatus(channel.Id).ConfigurationErrorCode);
        Assert.Same(oldMessage, Assert.Single(store.Messages));
        Assert.Equal("Pending", oldMessage.Status);
        Assert.Equal(0, strategy.SendCount);

        channel.MqttQos = 1;
        channel.Endpoint = "mqtt://new-target:1883";
        channel.MqttTopic = "gateway/new-target";
        await context.Db.SaveChangesAsync();
        await context.Sender.RefreshChannelsCacheForceAsync();

        var repairedStatus = context.Sender.GetChannelRuntimeStatus(channel.Id);
        Assert.True(repairedStatus.IngressReady);
        Assert.Null(repairedStatus.ConfigurationErrorCode);
        Assert.NotEqual(oldMessage.ChannelGeneration, repairedStatus.Generation);
        Assert.Equal(1, Assert.Single(store.Messages).ChannelGeneration);
        Assert.Equal(0, strategy.SendCount);
    }

    /// <summary>验证慢网络策略初始化不占住启动路由准备，并且可靠入口可在连接恢复前持久化。</summary>
    [Fact]
    public async Task SlowChannelInitialization_DoesNotBlockStartupOrReliableIngress()
    {
        var store = new InMemoryReliableStore();
        var strategy = new BlockingInitializationStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(strategy);
            services.Configure<GatewayOptions>(options => options.Send.StartupChannelInitializationBudgetMs = 50);
        });
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "slow-channel-startup",
            Name = "慢连接启动通道",
            Protocol = SendProtocol.Mqtt,
            MqttQos = 1,
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { Channel = channel, DataPoint = point, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<BlockingInitializationStrategy>(SendProtocol.Mqtt);

        try
        {
            var startedAt = Stopwatch.GetTimestamp();
            await context.Sender.InitializeChannelsAsync();
            var elapsed = Stopwatch.GetElapsedTime(startedAt);
            await strategy.InitializationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.True(elapsed < TimeSpan.FromSeconds(2), $"启动等待了 {elapsed}，超过了慢连接预算。");
            Assert.True(context.Sender.GetChannelRuntimeStatus(channel.Id).IngressReady);
            var result = Assert.Single(await context.Sender.DispatchWithResultAsync([new CollectedData
            {
                DataPointId = point.Id,
                DeviceId = point.DeviceId,
                Tag = point.Tag,
                DataPointName = point.Name,
                Value = 27,
                Quality = DataQuality.Good,
                Timestamp = DateTime.UtcNow
            }]));
            Assert.Equal(IngressStatus.Accepted, result.Status);
            Assert.Single(store.Messages);
        }
        finally
        {
            strategy.ReleaseInitialization.TrySetResult();
        }
    }

    [Fact]
    public async Task PartialChannelRejectionDoesNotRetryAlreadyAcceptedChannel()
    {
        var store = new ChannelSelectiveFailureStore();
        var strategy = new CountingSendStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(strategy);
        });
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<SendStrategyRegistry>()
            .Register<CountingSendStrategy>(SendProtocol.Mqtt)
            .Register<CountingSendStrategy>(SendProtocol.LocalFile);

        var reliable = new Channel
        {
            Code = "partial-reliable",
            Name = "Partial reliable",
            Protocol = SendProtocol.Mqtt,
            IsEnabled = true,
            EnableOfflineStorage = true,
            MqttQos = 1
        };
        var latest = new Channel
        {
            Code = "partial-latest",
            Name = "Partial latest",
            Protocol = SendProtocol.LocalFile,
            Endpoint = "unused",
            IsEnabled = true
        };
        context.Db.Channels.AddRange(reliable, latest);
        await context.Db.SaveChangesAsync();
        store.RejectedChannelId = reliable.Id;
        context.Db.ChannelDataPointMappings.AddRange(
            new ChannelDataPointMapping { ChannelId = reliable.Id, DataPointId = point.Id, IsEnabled = true },
            new ChannelDataPointMapping { ChannelId = latest.Id, DataPointId = point.Id, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var results = await context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 31,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]);

        Assert.Equal(IngressStatus.Rejected, Assert.Single(results, result => result.ChannelId == reliable.Id).Status);
        Assert.Equal(IngressStatus.Accepted, Assert.Single(results, result => result.ChannelId == latest.Id).Status);
        await strategy.Sent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, strategy.SendCount);
        Assert.Empty(store.Messages);
    }

    [Fact]
    public async Task DisposeDefersQueueCheckpointWhileAChannelStillOwnsTheStore()
    {
        var store = new TrackingReliableStore();
        var strategy = new FailingDisposeStrategy();
        var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton<IReliableMessageStore>(store);
            services.AddSingleton(strategy);
        });
        try
        {
            var point = await context.AddPointAsync();
            context.Services.GetRequiredService<SendStrategyRegistry>().Register<FailingDisposeStrategy>(SendProtocol.Mqtt);
            context.Db.Channels.Add(new Channel
            {
                Code = "store-owner",
                Name = "Store owner",
                Protocol = SendProtocol.Mqtt,
                IsEnabled = true,
                EnableOfflineStorage = true,
                MqttQos = 1
            });
            await context.Db.SaveChangesAsync();
            context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
            {
                ChannelId = context.Db.Channels.Local.Single().Id,
                DataPointId = point.Id,
                IsEnabled = true
            });
            await context.Db.SaveChangesAsync();
            await context.Sender.InitializeChannelsAsync();
            var cleanupCountAfterInitialization = store.CleanupCount;

            await Assert.ThrowsAsync<AggregateException>(() => context.Sender.DisposeAllAsync());

            var channelId = context.Db.Channels.Local.Single().Id;
            Assert.Equal(1, context.Sender.ActiveChannelRuntimeCount);
            Assert.False(context.Sender.GetChannelRuntimeStatus(channelId).ResourcesReleased);
            Assert.Equal(cleanupCountAfterInitialization, store.CleanupCount);
            Assert.Equal(0, store.CheckpointCount);
        }
        finally
        {
            try { await context.DisposeAsync(); }
            catch (AggregateException) { /* The test intentionally keeps a failed strategy registered and verifies safe deferral. */ }
        }
    }

    [Fact]
    public async Task ReliableSnapshotsDoNotDisappearWhenManyArriveBeforeWorkerRuns()
    {
        var store = new InMemoryReliableStore();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "reliable-ingress",
            Name = "Reliable ingress",
            Protocol = SendProtocol.LocalFile,
            Endpoint = Path.Combine(Path.GetTempPath(), $"gateway-{Guid.NewGuid():N}.jsonl"),
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var results = await Task.WhenAll(Enumerable.Range(0, 100).Select(value =>
            context.Sender.DispatchWithResultAsync([new CollectedData
            {
                DataPointId = point.Id,
                DeviceId = point.DeviceId,
                Tag = point.Tag,
                DataPointName = point.Name,
                Value = value,
                Quality = DataQuality.Good,
                Timestamp = DateTime.UtcNow
            }])));

        Assert.All(results.SelectMany(result => result), result => Assert.Equal(IngressStatus.Accepted, result.Status));
        Assert.Equal(100, store.Messages.Count);
        Assert.Equal(100, store.Messages.Select(message => message.MessageId).Distinct().Count());
    }

    [Fact]
    public async Task AToBToARouteChangeDoesNotRebindAnAlreadyCapturedSnapshot()
    {
        var store = new InMemoryReliableStore();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "aba-reliable-route",
            Name = "ABA reliable route",
            Protocol = SendProtocol.LocalFile,
            Endpoint = "destination-a",
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var snapshot = new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            DataPointName = point.Name,
            Value = 42,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        };
        using var releaseEnumeration = new ManualResetEventSlim();
        var gatedInput = new GatedCollectedDataEnumerable(snapshot, releaseEnumeration);
        var dispatch = Task.Run(() => context.Sender.DispatchWithResultAsync(gatedInput));
        try
        {
            await gatedInput.EnumerationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            channel.Endpoint = "destination-b";
            await context.Db.SaveChangesAsync();
            await context.Sender.RefreshChannelsCacheForceAsync();

            channel.Endpoint = "destination-a";
            await context.Db.SaveChangesAsync();
            await context.Sender.RefreshChannelsCacheForceAsync();
        }
        finally
        {
            releaseEnumeration.Set();
        }

        var result = Assert.Single(await dispatch.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(IngressStatus.Rejected, result.Status);
        Assert.Contains("代际", result.Reason, StringComparison.Ordinal);
        Assert.Empty(store.Messages);
    }

    [Fact]
    public async Task DisposeWaitsForAcceptedReliableIngressAndRejectsLaterSnapshots()
    {
        var store = new InMemoryReliableStore(blockEnqueue: true);
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "reliable-drain",
            Name = "Reliable drain",
            Protocol = SendProtocol.LocalFile,
            Endpoint = Path.Combine(Path.GetTempPath(), $"gateway-{Guid.NewGuid():N}.jsonl"),
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var dispatch = context.Sender.DispatchWithResultAsync([new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            Value = 7,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        }]);
        await store.EnqueueStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposal = context.Sender.DisposeAllAsync();
        Assert.False(disposal.IsCompleted);

        store.ReleaseEnqueue.TrySetResult();
        var accepted = await dispatch.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(IngressStatus.Accepted, Assert.Single(accepted).Status);
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));

        var afterStop = await context.Sender.DispatchWithResultAsync([]);
        Assert.Equal(IngressStatus.NotRunning, Assert.Single(afterStop).Status);
    }

    [Fact]
    public async Task PersistenceFailureIsReportedAsRejectedInsteadOfSilentAcceptance()
    {
        var store = new InMemoryReliableStore(failEnqueue: true);
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton<IReliableMessageStore>(store));
        var point = await context.AddPointAsync();
        var channel = new Channel
        {
            Code = "reliable-persistence-failure",
            Name = "Reliable persistence failure",
            Protocol = SendProtocol.LocalFile,
            Endpoint = Path.Combine(Path.GetTempPath(), $"gateway-{Guid.NewGuid():N}.jsonl"),
            IsEnabled = true,
            EnableOfflineStorage = true
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping
        {
            ChannelId = channel.Id,
            DataPointId = point.Id,
            IsEnabled = true
        });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        var snapshot = new CollectedData
        {
            DataPointId = point.Id,
            DeviceId = point.DeviceId,
            Tag = point.Tag,
            Value = 9,
            Quality = DataQuality.Good,
            Timestamp = DateTime.UtcNow
        };
        var result = Assert.Single(await context.Sender.DispatchWithResultAsync([snapshot]));

        Assert.Equal(IngressStatus.Rejected, result.Status);
        Assert.Contains("可靠消息持久化失败", result.Reason);
        Assert.Empty(store.Messages);
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Sender.DispatchAsync([snapshot]));
    }

    [Fact]
    public async Task ConcurrentDisposeCallsShareOneCompletedShutdown()
    {
        await using var context = await GatewayTestContext.CreateAsync();

        await Task.WhenAll(
            context.Sender.DisposeAllAsync(),
            context.Sender.DisposeAllAsync(),
            context.Sender.DisposeAllAsync());

        var result = await context.Sender.DispatchWithResultAsync([]);
        Assert.Equal(IngressStatus.NotRunning, Assert.Single(result).Status);
    }

    /// <summary>为可靠入口测试保留已接受消息并提供可控的 SQLite 提交屏障。</summary>
    private sealed class InMemoryReliableStore(bool blockEnqueue = false, bool failEnqueue = false) : IReliableMessageStore
    {
        private readonly List<ReliableQueueMessage> _messages = [];
        private readonly Dictionary<int, (string Version, long Generation)> _activeGenerations = [];
        private readonly object _sync = new();
        public IReadOnlyList<ReliableQueueMessage> Messages { get { lock (_sync) return _messages.ToArray(); } }
        public TaskCompletionSource EnqueueStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseEnqueue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<long> ActivateChannelGenerationAsync(int channelId, string channelVersion, CancellationToken cancellationToken = default)
        {
            lock (_sync)
            {
                if (!_activeGenerations.TryGetValue(channelId, out var active))
                    active = (channelVersion, 1);
                else if (!string.Equals(active.Version, channelVersion, StringComparison.Ordinal))
                    active = (channelVersion, checked(active.Generation + 1));
                _activeGenerations[channelId] = active;
                return Task.FromResult(active.Generation);
            }
        }

        public async Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
        {
            EnqueueStarted.TrySetResult();
            if (blockEnqueue)
                await ReleaseEnqueue.Task.WaitAsync(cancellationToken);
            if (failEnqueue)
                throw new IOException("模拟可靠队列提交失败");
            lock (_sync) _messages.Add(message);
            return true;
        }

        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ReliableQueueStatistics(_messages.Count, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>在数据枚举开始处暂停派发，稳定复现缓存快照取得后发生的配置回滚时序。</summary>
    private sealed class GatedCollectedDataEnumerable(CollectedData data, ManualResetEventSlim release) : IEnumerable<CollectedData>
    {
        public TaskCompletionSource EnumerationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IEnumerator<CollectedData> GetEnumerator() => Enumerate().GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        private IEnumerable<CollectedData> Enumerate()
        {
            EnumerationStarted.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("测试未及时释放路由快照枚举屏障。");
            yield return data;
        }
    }

    /// <summary>只拒绝指定通道的持久化请求，用于核实其余已接受路由不会被重复提交。</summary>
    private sealed class ChannelSelectiveFailureStore : IReliableMessageStore
    {
        public int RejectedChannelId { get; set; }
        public IReadOnlyList<ReliableQueueMessage> Messages { get; private set; } = [];
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
        {
            if (message.ChannelId == RejectedChannelId)
                throw new IOException("测试模拟该通道的 SQLite 持久化失败");
            Messages = Messages.Append(message).ToArray();
            return Task.FromResult(true);
        }
        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ReliableQueueStatistics(Messages.Count, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    /// <summary>读取 SQLite 队列每种终态和在途状态的真实行数。</summary>
    private static async Task<Dictionary<string, long>> ReadQueueStatusCountsAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"Status\", COUNT(*) FROM \"ReliableMessages\" GROUP BY \"Status\"";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
            counts[reader.GetString(0)] = reader.GetInt64(1);
        return counts;
    }

    /// <summary>读取可靠队列各状态对应的真实消息 ID，用于把 Broker 投递与 SQLite ACK 提交分别核对。</summary>
    private static async Task<Dictionary<string, HashSet<string>>> ReadQueueMessageIdsByStatusAsync(
        string databasePath,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly }.ToString());
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"Status\", \"MessageId\" FROM \"ReliableMessages\"";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            var status = reader.GetString(0);
            if (!rows.TryGetValue(status, out var messageIds))
                rows[status] = messageIds = new HashSet<string>(StringComparer.Ordinal);
            messageIds.Add(reader.GetString(1));
        }
        return rows;
    }

    /// <summary>为启动解耦测试阻塞策略初始化，直到测试显式放行网络准备。</summary>
    private sealed class BlockingInitializationStrategy : ISendStrategy
    {
        public TaskCompletionSource InitializationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseInitialization { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "BlockingInitialization";

        public async Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default)
        {
            InitializationStarted.TrySetResult();
            await ReleaseInitialization.Task.WaitAsync(cancellationToken);
        }

        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) =>
            Task.FromResult(SendResult.Success(package.DataList.Count()));

        public Task DisposeAsync() => Task.CompletedTask;
    }

    /// <summary>记录非可靠通道的实际发送次数，确认部分拒绝不会触发已接受路由的隐式重放。</summary>
    private sealed class CountingSendStrategy : ISendStrategy
    {
        private int _sendCount;
        public int SendCount => Volatile.Read(ref _sendCount);
        public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "IngressTest";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _sendCount);
            Sent.TrySetResult();
            return Task.FromResult(SendResult.Success(package.DataList.Count()));
        }
        public Task DisposeAsync() => Task.CompletedTask;
    }

    /// <summary>记录存储维护调用，确保仍被发送运行时占用时跳过清理与 checkpoint。</summary>
    private sealed class TrackingReliableStore : IReliableMessageStore
    {
        private int _cleanupCount;
        private int _checkpointCount;
        public int CleanupCount => Volatile.Read(ref _cleanupCount);
        public int CheckpointCount => Volatile.Read(ref _checkpointCount);
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<bool> EnqueueAsync(ReliableQueueMessage message, long maxStorageBytes, TimeSpan terminalRetention, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<ReliableQueueMessage?> ClaimNextAsync(int channelId, DateTimeOffset now, DateTimeOffset leaseUntil, int maxRetries, CancellationToken cancellationToken = default) => Task.FromResult<ReliableQueueMessage?>(null);
        public Task MarkAcknowledgedAsync(string messageId, DateTimeOffset acknowledgedAt, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task MarkExpiredAsync(string messageId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ScheduleRetryAsync(string messageId, int retryCount, int maxRetries, DateTimeOffset nextRetryAt, string error, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExpireChannelAsync(int channelId, string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CleanupAsync(DateTimeOffset now, TimeSpan terminalRetention, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _cleanupCount);
            return Task.CompletedTask;
        }
        public Task<ReliableQueueStatistics> GetStatisticsAsync(CancellationToken cancellationToken = default) => Task.FromResult(new ReliableQueueStatistics(0, 0, 0, 0, 0));
        public Task CheckpointAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _checkpointCount);
            return Task.CompletedTask;
        }
    }

    /// <summary>模拟第三方策略清理失败，确认拥有存储的通道保持隔离而不被提前移除。</summary>
    private sealed class FailingDisposeStrategy : ISendStrategy
    {
        public string ProtocolName => "FailingDispose";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) => Task.FromResult(SendResult.Success(package.DataList.Count()));
        public Task DisposeAsync() => Task.FromException(new InvalidOperationException("测试模拟策略资源未能关闭"));
    }
}
