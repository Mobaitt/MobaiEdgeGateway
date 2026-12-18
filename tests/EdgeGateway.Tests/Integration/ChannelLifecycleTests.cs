// 业务说明：本测试模块围绕发送通道的数据路由、排队与协议投递验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using System.Diagnostics;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Http;
using EdgeGateway.WebApi.Contracts.Channels;
using EdgeGateway.WebApi.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using Xunit;
using ChannelApiResponse = EdgeGateway.WebApi.Contracts.Common.ApiResponse<EdgeGateway.WebApi.Contracts.Channels.ChannelResponse>;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证发送通道的数据路由、排队与协议投递的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class ChannelLifecycleTests
{
    /// <summary>旧编辑表单不能覆盖已由另一请求提交的新通道配置。</summary>
    [Fact]
    public async Task UpdateChannelRejectsStaleConfigurationFingerprint()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var (channel, _) = await AddChannelAsync(context, SendProtocol.Mqtt);

        await Assert.ThrowsAsync<GatewayConflictException>(() =>
            context.Management.UpdateChannelAsync(channel, "stale-configuration-fingerprint"));

        var persisted = (await context.Management.GetAllChannelsAsync()).Single(item => item.Id == channel.Id);
        Assert.Equal(channel.Name, persisted.Name);
    }

    /// <summary>恢复任务只应用尚未完成的通道变更，完成后重复扫描不会再次改变状态。</summary>
    [Fact]
    public async Task PendingChannelMutationIsAppliedOnceAndRemovedFromRecoveryQueue()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var (channel, _) = await AddChannelAsync(context, SendProtocol.Mqtt);
        await context.Db.Entry(channel).Collection(item => item.DataPointMappings).LoadAsync();
        channel.IsEnabled = false;
        var repository = context.Scope.ServiceProvider.GetRequiredService<IChannelRepository>();
        var targetFingerprint = ChannelConfigurationVersion.ComputeState(channel);
        var operation = await repository.UpdateWithOperationAsync(channel, "Disable", "old", targetFingerprint);

        await context.Management.RecoverPendingChannelOperationsAsync();
        await context.Management.RecoverPendingChannelOperationsAsync();

        var stored = await context.Db.ChannelConfigurationOperations.AsNoTracking()
            .SingleAsync(item => item.OperationId == operation.OperationId);
        Assert.Equal("Applied", stored.Status);
        Assert.Equal(1, stored.Attempts);
        Assert.Empty(await repository.GetPendingOperationsAsync());
    }

    /// <summary>连续配置会提高目标代际，旧待应用操作终结为 Superseded，只有新目标进入恢复。</summary>
    [Fact]
    public async Task NewChannelRevisionSupersedesOlderOperationBeforeRecovery()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var (channel, _) = await AddChannelAsync(context, SendProtocol.Mqtt);
        await context.Db.Entry(channel).Collection(item => item.DataPointMappings).LoadAsync();
        var repository = context.Scope.ServiceProvider.GetRequiredService<IChannelRepository>();

        channel.Name = "Generation A";
        var firstFingerprint = ChannelConfigurationVersion.ComputeState(channel);
        var first = await repository.UpdateWithOperationAsync(channel, "Update", "old", firstFingerprint);
        channel.Name = "Generation B";
        var secondFingerprint = ChannelConfigurationVersion.ComputeState(channel);
        var second = await repository.UpdateWithOperationAsync(channel, "Update", firstFingerprint, secondFingerprint);

        Assert.Equal(first.TargetRevision + 1, second.TargetRevision);
        Assert.Equal(second.OperationId,
            (await repository.GetLatestOperationForChannelAsync(channel.Id))?.OperationId);
        var firstPersisted = await repository.GetOperationByIdAsync(first.OperationId);
        Assert.Equal("Superseded", firstPersisted!.Status);
        Assert.Equal("PendingApply", (await repository.GetOperationByIdAsync(second.OperationId))!.Status);
        Assert.Equal([second.OperationId], (await repository.GetPendingOperationsAsync()).Select(item => item.OperationId));

        await context.Management.RecoverPendingChannelOperationsAsync();

        Assert.Equal("Superseded", (await repository.GetOperationByIdAsync(first.OperationId))!.Status);
        Assert.Equal("Applied", (await repository.GetOperationByIdAsync(second.OperationId))!.Status);
        var latestStatus = Assert.Single(await context.Management.GetLatestChannelOperationStatusesAsync());
        Assert.Equal(second.OperationId, latestStatus.OperationId);
        var runtime = context.Sender.GetChannelRuntimeStatus(channel.Id);
        Assert.Equal(runtime.WorkerState, latestStatus.RuntimeWorkerState);
        Assert.Equal(runtime.TransportState, latestStatus.RuntimeTransportState);
        Assert.Equal(runtime.Generation, latestStatus.RuntimeGeneration);
    }

    /// <summary>恢复任务只捞到期重试，终态更新采用条件状态迁移且不能被旧工作回退。</summary>
    [Fact]
    public async Task ChannelRetryIsScheduledByDueTimeAndTerminalStateCannotRegress()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var (channel, _) = await AddChannelAsync(context, SendProtocol.Mqtt);
        await context.Db.Entry(channel).Collection(item => item.DataPointMappings).LoadAsync();
        var repository = context.Scope.ServiceProvider.GetRequiredService<IChannelRepository>();
        var targetFingerprint = ChannelConfigurationVersion.ComputeState(channel);
        var operation = await repository.UpdateWithOperationAsync(channel, "Update", "old", targetFingerprint);
        var dueAt = DateTime.UtcNow.AddMinutes(1);

        Assert.True(await repository.TryTransitionOperationAsync(
            operation.OperationId, operation.TargetRevision, "PendingApply", "RetryWaiting",
            "暂时不可用", dueAt, null));
        Assert.Empty(await repository.GetPendingOperationsAsync());

        var stored = await context.Db.ChannelConfigurationOperations.SingleAsync(item => item.OperationId == operation.OperationId);
        stored.NextAttemptAtUtc = DateTime.UtcNow.AddSeconds(-1);
        await context.Db.SaveChangesAsync();
        Assert.Contains(await repository.GetPendingOperationsAsync(), item => item.OperationId == operation.OperationId);

        Assert.True(await repository.TryTransitionOperationAsync(
            operation.OperationId, operation.TargetRevision, "RetryWaiting", "Applied", null, null, DateTime.UtcNow));
        Assert.False(await repository.TryTransitionOperationAsync(
            operation.OperationId, operation.TargetRevision, "RetryWaiting", "NeedsAttention",
            "迟到失败", null, DateTime.UtcNow));
        Assert.Equal("Applied", (await repository.GetOperationByIdAsync(operation.OperationId))!.Status);
    }

    [Fact]
    public async Task SwitchingToHttp_ReleasesOldStrategyAndPublishesAtNewEndpoint()
    {
        var recording = new RecordingStrategy();
        await using var context = await GatewayTestContext.CreateAsync(s => s.AddSingleton(recording));
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<RecordingStrategy>(SendProtocol.Mqtt);
        var (channel, data) = await AddChannelAsync(context, SendProtocol.Mqtt);
        await context.Sender.InitializeChannelsAsync();
        await context.Sender.DispatchAsync([data]);
        await WaitUntilAsync(() => recording.SendCount == 1);
        Assert.Equal(1, recording.SendCount);

        channel.Protocol = SendProtocol.Http;
        channel.HttpMode = "server";
        channel.Endpoint = "updated";
        await context.Management.UpdateChannelAsync(channel);
        await context.Sender.DispatchAsync([data]);
        var updatedEndpoint = await WaitForEndpointStatusAsync(context, "/api/http-data/updated", 200);

        Assert.True(recording.Disposed);
        Assert.Equal(1, recording.SendCount);
        Assert.Equal(200, updatedEndpoint.Status);
        Assert.Contains("test.value", updatedEndpoint.Body);
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("delete")]
    [InlineData("rename")]
    [InlineData("client")]
    public async Task ChangingHttpServer_RemovesOldEndpointAndCachedData(string action)
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var (channel, data) = await AddChannelAsync(context, SendProtocol.Http);
        await context.Sender.InitializeChannelsAsync();
        await context.Sender.DispatchAsync([data]);
        Assert.Equal(200, (await WaitForEndpointStatusAsync(context, "/api/http-data/original", 200)).Status);

        if (action == "delete") await context.Management.DeleteChannelAsync(channel.Id);
        else
        {
            if (action == "disable") channel.IsEnabled = false;
            if (action == "rename") channel.Endpoint = "new-path";
            if (action == "client") { channel.HttpMode = "client"; channel.Endpoint = "http://127.0.0.1:1"; }
            await context.Management.UpdateChannelAsync(channel);
        }
        // 客户端模式不实际请求外部地址；其他场景继续发送，确认旧缓存不会复活。
        if (action != "client") await context.Sender.DispatchAsync([data]);
        context.Services.GetRequiredService<HttpListenerService>().UpdateData("/api/http-data/original", new object(), "late data");
        var oldResponse = await ReadEndpointAsync(context, "/api/http-data/original");
        Assert.Equal(404, oldResponse.Status);
        Assert.Equal("Not Found", oldResponse.Body);
        if (action == "rename")
            Assert.Equal(200, (await WaitForEndpointStatusAsync(context, "/api/http-data/new-path", 200)).Status);
    }

    [Fact]
    public async Task UpdatingHttpAccessPolicy_ChangesOnlyTheConfiguredEndpoint()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var (channel, data) = await AddChannelAsync(context, SendProtocol.Http);
        const string path = "/api/http-data/original";
        const string otherPath = "/api/http-data/other";
        var listener = context.Services.GetRequiredService<HttpListenerService>();
        var otherOwner = new object();
        listener.RegisterEndpoint(otherPath, otherOwner, allowAnonymous: false);
        listener.UpdateData(otherPath, otherOwner, "other data");
        var controller = new ChannelsController(
            context.Management, context.Sender, context.Services.GetRequiredService<ILogger<ChannelsController>>());
        var request = new CreateChannelRequest
        {
            Name = channel.Name,
            Code = channel.Code,
            Protocol = SendProtocol.Http,
            Endpoint = channel.Endpoint,
            HttpMode = "server",
            IsEnabled = true
        };

        await context.Sender.InitializeChannelsAsync();
        await context.Sender.DispatchAsync([data]);
        await WaitForEndpointStatusAsync(context, path, 200);
        Assert.Equal(401, (await ReadEndpointAsync(context, path, hasValidKey: false)).Status);

        request.HttpAllowAnonymous = true;
        var result = Assert.IsType<OkObjectResult>(await controller.Update(channel.Id, request));
        Assert.True(Assert.IsType<ChannelApiResponse>(result.Value).Data!.HttpAllowAnonymous);
        await context.Sender.DispatchAsync([data]);
        await WaitForEndpointStatusAsync(context, path, 200);
        Assert.Equal(200, (await ReadEndpointAsync(context, path, hasValidKey: false)).Status);
        Assert.Equal(401, (await ReadEndpointAsync(context, path, hasValidKey: false, method: "POST")).Status);
        Assert.Equal(401, (await ReadEndpointAsync(context, otherPath, hasValidKey: false)).Status);

        request.HttpAllowAnonymous = false;
        result = Assert.IsType<OkObjectResult>(await controller.Update(channel.Id, request));
        Assert.False(Assert.IsType<ChannelApiResponse>(result.Value).Data!.HttpAllowAnonymous);
        await context.Sender.DispatchAsync([data]);
        await WaitForEndpointStatusAsync(context, path, 200);
        Assert.Equal(401, (await ReadEndpointAsync(context, path, hasValidKey: false)).Status);
    }

    [Fact]
    public async Task DuplicateHttpEndpoint_CannotChangeAccessPolicyOrReplaceCachedData()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var listener = context.Services.GetRequiredService<HttpListenerService>();
        const string path = "/api/http-data/test";
        var owner = new object();
        var duplicate = new object();
        listener.RegisterEndpoint(path, owner, allowAnonymous: false);
        listener.UpdateData(path, owner, "protected data");

        Assert.Throws<InvalidOperationException>(() => listener.RegisterEndpoint(path, duplicate, allowAnonymous: true));
        listener.UpdateData(path, duplicate, "other data");
        await listener.StopAsync(path, duplicate);

        Assert.Equal(401, (await ReadEndpointAsync(context, path, hasValidKey: false)).Status);
        Assert.Equal((200, "protected data"), await ReadEndpointAsync(context, path));
    }

    [Fact]
    public async Task Disable_WaitsForActiveSendAndDoesNotRecreateStrategy()
    {
        var recording = new RecordingStrategy { BlockSend = true };
        await using var context = await GatewayTestContext.CreateAsync(s => s.AddSingleton(recording));
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<RecordingStrategy>(SendProtocol.Mqtt);
        var (channel, data) = await AddChannelAsync(context, SendProtocol.Mqtt);
        await context.Sender.InitializeChannelsAsync();
        var sending = context.Sender.DispatchAsync([data]);
        await recording.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disabling = context.Management.DisableChannelAsync(channel.Id);
        try
        {
            Assert.False(disabling.IsCompleted);
            Assert.False(recording.Disposed);
        }
        finally { recording.Release.TrySetResult(); }
        await Task.WhenAll(sending, disabling).WaitAsync(TimeSpan.FromSeconds(5));
        await context.Sender.DispatchAsync([data]);
        Assert.True(recording.Disposed);
        Assert.Equal(1, recording.SendCount);
    }

    [Fact]
    public async Task SlowHttpInitialization_DoesNotBlockMqttIngress()
    {
        var fast = new FastIngressStrategy();
        var slow = new SlowInitializationStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton(fast);
            services.AddSingleton(slow);
        });
        context.Services.GetRequiredService<SendStrategyRegistry>()
            .Register<FastIngressStrategy>(SendProtocol.Mqtt)
            .Register<SlowInitializationStrategy>(SendProtocol.Http);

        var point = await context.AddPointAsync();
        var fastChannel = new Channel { Code = "fast-ingress", Name = "Fast ingress", Protocol = SendProtocol.Mqtt, IsEnabled = true };
        var slowChannel = new Channel { Code = "slow-http", Name = "Slow HTTP", Protocol = SendProtocol.Http, IsEnabled = false };
        context.Db.Channels.AddRange(fastChannel, slowChannel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.AddRange(
            new ChannelDataPointMapping { ChannelId = fastChannel.Id, DataPointId = point.Id, IsEnabled = true },
            new ChannelDataPointMapping { ChannelId = slowChannel.Id, DataPointId = point.Id, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        try
        {
            slowChannel.IsEnabled = true;
            await context.Db.SaveChangesAsync();
            await context.Sender.RefreshChannelsCacheForceAsync();

            var snapshot = new CollectedData { DataPointId = point.Id, Tag = point.Tag, Value = 8, Quality = DataQuality.Good };
            var first = await context.Sender.DispatchWithResultAsync([snapshot]).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains(first, result => result.Status == IngressStatus.Accepted);
            await slow.InitializeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await fast.SendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            var second = await context.Sender.DispatchWithResultAsync([snapshot]).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Contains(second, result => result.Status == IngressStatus.Accepted);
            Assert.False(slow.ReleaseInitialize.Task.IsCompleted);
        }
        finally
        {
            slow.ReleaseInitialize.TrySetResult();
        }
    }

    [Fact]
    public async Task ShutdownCancelsAndJoinsScheduledChannelInitialization()
    {
        var fast = new FastIngressStrategy();
        var slow = new SlowInitializationStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton(fast);
            services.AddSingleton(slow);
        });
        context.Services.GetRequiredService<SendStrategyRegistry>()
            .Register<FastIngressStrategy>(SendProtocol.Mqtt)
            .Register<SlowInitializationStrategy>(SendProtocol.Http);

        var point = await context.AddPointAsync();
        var fastChannel = new Channel { Code = "fast-shutdown", Name = "Fast shutdown", Protocol = SendProtocol.Mqtt, IsEnabled = true };
        var slowChannel = new Channel { Code = "slow-shutdown", Name = "Slow shutdown", Protocol = SendProtocol.Http, IsEnabled = false };
        context.Db.Channels.AddRange(fastChannel, slowChannel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.AddRange(
            new ChannelDataPointMapping { ChannelId = fastChannel.Id, DataPointId = point.Id, IsEnabled = true },
            new ChannelDataPointMapping { ChannelId = slowChannel.Id, DataPointId = point.Id, IsEnabled = true });
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        slowChannel.IsEnabled = true;
        await context.Db.SaveChangesAsync();
        await context.Sender.RefreshChannelsCacheForceAsync();
        var snapshot = new CollectedData { DataPointId = point.Id, Tag = point.Tag, Value = 8, Quality = DataQuality.Good };
        await context.Sender.DispatchWithResultAsync([snapshot]).WaitAsync(TimeSpan.FromSeconds(2));
        await slow.InitializeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await context.Sender.DisposeAllAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(slow.Disposed);
    }

    [Fact]
    public async Task IsolatedWorkerIsRecoveredWithoutWaitingForAnotherSnapshot()
    {
        var strategy = new NonCooperativeSendStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services =>
        {
            services.AddSingleton(strategy);
            services.Configure<GatewayOptions>(options => options.Send.DriverExitGraceMs = 20);
        });
        context.Services.GetRequiredService<SendStrategyRegistry>().Register<NonCooperativeSendStrategy>(SendProtocol.Mqtt);
        var (channel, data) = await AddChannelAsync(context, SendProtocol.Mqtt);
        channel.SendTimeoutMs = 100;
        await context.Db.SaveChangesAsync();
        await context.Sender.InitializeChannelsAsync();

        await context.Sender.DispatchAsync([data]);
        await strategy.FirstSendStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await strategy.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WaitUntilAsync(() => context.Sender.GetChannelRuntimeStatus(channel.Id).WorkerState == "Quarantined");
        strategy.ReleaseFirstSend.TrySetResult();

        var recoveryTimeout = Stopwatch.StartNew();
        await WaitUntilAsync(() =>
        {
            var current = context.Sender.GetChannelRuntimeStatus(channel.Id);
            // 初始化完成不代表新 Runtime 已发布；等入口、代际和 Worker 都就绪才视为恢复。
            return strategy.InitializeCount >= 2 &&
                   strategy.DisposeCount == 1 &&
                   current.IngressReady &&
                   current.Generation > 0 &&
                   current.WorkerState == "Running";
        });

        var status = context.Sender.GetChannelRuntimeStatus(channel.Id);
        Assert.True(status.IngressReady, $"通道恢复后入口未就绪：{status}");
        Assert.Equal("Running", status.WorkerState);
        Assert.True(status.Generation > 0, $"通道恢复后尚未注册有效代际：{status}");
        Assert.Equal(1, strategy.DisposeCount);
        Assert.True(recoveryTimeout.Elapsed < TimeSpan.FromSeconds(5), $"通道恢复耗时超出有界预期：{recoveryTimeout.Elapsed}; status={status}");
    }

    private static async Task<(Channel, CollectedData)> AddChannelAsync(GatewayTestContext context, SendProtocol protocol)
    {
        var point = await context.AddPointAsync();
        var channel = new Channel { Code = "test-channel", Name = "Test", Protocol = protocol, Endpoint = "original", HttpMode = "server" };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        context.Db.ChannelDataPointMappings.Add(new ChannelDataPointMapping { ChannelId = channel.Id, DataPointId = point.Id });
        await context.Db.SaveChangesAsync();
        return (channel, new CollectedData { DataPointId = point.Id, Tag = point.Tag, Value = 42, Quality = DataQuality.Good });
    }

    private static async Task<(int Status, string Body)> ReadEndpointAsync(
        GatewayTestContext context, string path, bool hasValidKey = true, string method = "GET")
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        using var stream = new MemoryStream();
        http.Response.Body = stream;
        await context.Services.GetRequiredService<HttpListenerService>().HandleRequestAsync(http, () => hasValidKey);
        stream.Position = 0;
        using var reader = new StreamReader(stream);
        return (http.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static async Task<(int Status, string Body)> WaitForEndpointStatusAsync(
        GatewayTestContext context,
        string path,
        int expectedStatus)
    {
        (int Status, string Body) response = default;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            response = await ReadEndpointAsync(context, path);
            if (response.Status == expectedStatus)
                return response;
            await Task.Delay(10);
        }
        return response;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (predicate())
                return;
            await Task.Delay(10);
        }
        Assert.True(predicate(), "Timed out waiting for the channel worker.");
    }
/// <summary>
/// 按配置协议完成发送通道的数据路由、排队与协议投递交互，并将外部通信结果转换为网关统一业务结果。
/// </summary>

    public sealed class RecordingStrategy : ISendStrategy
    {
        public bool Disposed { get; private set; }
        private int _sendCount;
        public int SendCount => Volatile.Read(ref _sendCount);
        public bool BlockSend { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "Mqtt";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            Assert.False(Disposed);
            Started.TrySetResult();
            if (BlockSend) await Release.Task.WaitAsync(cancellationToken);
            Assert.False(Disposed);
            Interlocked.Increment(ref _sendCount);
            return SendResult.Success(package.DataList.Count());
        }
        public Task DisposeAsync() { Disposed = true; return Task.CompletedTask; }
    }

    /// <summary>记录快速 MQTT 通道已启动发送，用于确认 HTTP 初始化期间其他通道仍然接收数据。</summary>
    public sealed class FastIngressStrategy : ISendStrategy
    {
        public TaskCompletionSource SendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "Mqtt";
        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            SendStarted.TrySetResult();
            return Task.FromResult(SendResult.Success(package.DataList.Count()));
        }
        public Task DisposeAsync() => Task.CompletedTask;
    }

    /// <summary>以可控屏障模拟迟迟未完成的 HTTP 初始化过程。</summary>
    public sealed class SlowInitializationStrategy : ISendStrategy
    {
        public TaskCompletionSource InitializeStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseInitialize { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed { get; private set; }
        public string ProtocolName => "Http";
        public async Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default)
        {
            InitializeStarted.TrySetResult();
            await ReleaseInitialize.Task.WaitAsync(cancellationToken);
        }
        public Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default) =>
            Task.FromResult(SendResult.Success(package.DataList.Count()));
        public Task DisposeAsync()
        {
            Disposed = true;
            return Task.CompletedTask;
        }
    }

    /// <summary>模拟忽略取消的外部发送调用，验证旧 Worker 退出后由独立监管循环安全恢复。</summary>
    public sealed class NonCooperativeSendStrategy : ISendStrategy
    {
        private int _initializeCount;
        private int _disposeCount;
        private int _sendCount;
        public int InitializeCount => Volatile.Read(ref _initializeCount);
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public TaskCompletionSource FirstSendStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirstSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ProtocolName => "Mqtt";

        public Task InitializeAsync(Channel channel, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _initializeCount);
            return Task.CompletedTask;
        }

        public async Task<SendResult> SendAsync(SendPackage package, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _sendCount) == 1)
            {
                FirstSendStarted.TrySetResult();
                using var registration = cancellationToken.Register(() => CancellationObserved.TrySetResult());
                await ReleaseFirstSend.Task;
            }
            return SendResult.Success(package.DataList.Count());
        }

        public Task DisposeAsync()
        {
            Interlocked.Increment(ref _disposeCount);
            return Task.CompletedTask;
        }
    }
}
