using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Http;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeGateway.Tests;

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
}
