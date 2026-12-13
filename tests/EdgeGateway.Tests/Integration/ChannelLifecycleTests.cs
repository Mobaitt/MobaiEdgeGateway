// 业务说明：本测试模块围绕发送通道的数据路由、排队与协议投递验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证发送通道的数据路由、排队与协议投递的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class ChannelLifecycleTests
{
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
        context.Services.GetRequiredService<HttpListenerService>().UpdateData("/api/http-data/original", "late data");
        var oldResponse = await ReadEndpointAsync(context, "/api/http-data/original");
        Assert.Equal(404, oldResponse.Status);
        Assert.Equal("Not Found", oldResponse.Body);
        if (action == "rename")
            Assert.Equal(200, (await WaitForEndpointStatusAsync(context, "/api/http-data/new-path", 200)).Status);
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

        await WaitUntilAsync(() => strategy.InitializeCount >= 2);

        var status = context.Sender.GetChannelRuntimeStatus(channel.Id);
        Assert.True(status.IngressReady);
        Assert.Equal("Running", status.WorkerState);
        Assert.Equal(1, strategy.DisposeCount);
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

    private static async Task<(int Status, string Body)> ReadEndpointAsync(GatewayTestContext context, string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "GET";
        http.Request.Path = path;
        using var stream = new MemoryStream();
        http.Response.Body = stream;
        await context.Services.GetRequiredService<HttpListenerService>().HandleRequestAsync(http);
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
