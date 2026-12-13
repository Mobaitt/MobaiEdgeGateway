// 业务说明：本测试模块验证 WebSocket 广播只报告真实写入结果，并保证共享主题连接不会被单个通道释放。
using System.Net.WebSockets;
using EdgeGateway.Application.Abstractions.Sending;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Infrastructure.Communication.WebSocket;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>覆盖 WebSocket 单连接并发、广播结果和通道资源所有权边界。</summary>
public sealed class WebSocketDeliveryTests
{
    [Fact]
    public async Task ConcurrentWritesToSameClient_AreSerialized()
    {
        var socket = new ControlledWebSocket();
        var client = new WebSocketClient(socket, "client-1", NullLogger.Instance);
        client.SetSubscribeTopic("telemetry");

        var results = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(index => client.TrySendAsync($"frame-{index}")));

        Assert.All(results, result => Assert.Equal(SocketSendStatus.Sent, result.Status));
        Assert.Equal(12, socket.SendCount);
        Assert.Equal(1, socket.MaximumConcurrentSends);
        await client.CloseAsync();
    }

    [Fact]
    public async Task BroadcastCountsOnlySuccessfulSocketWrites_AndRemovesFailedClient()
    {
        var manager = new WebSocketConnectionManager(NullLogger<WebSocketConnectionManager>.Instance);
        var failedSocket = new ControlledWebSocket(failSend: true);
        var failedClient = new WebSocketClient(failedSocket, "failed-client", NullLogger.Instance);
        failedClient.SetSubscribeTopic("telemetry");
        Assert.True(manager.TryAddClient(failedClient.ClientId, failedClient, maximumClients: 10));

        var result = await manager.BroadcastToTopicAsync("telemetry", "frame");

        Assert.Equal(new BroadcastResult(1, 0, 1), result);
        Assert.Equal(0, manager.Count);
        Assert.Equal(WebSocketState.Closed, failedSocket.State);
    }

    [Fact]
    public async Task StoppingOneChannelStrategy_DoesNotCloseClientsSharedByTopic()
    {
        var manager = new WebSocketConnectionManager(NullLogger<WebSocketConnectionManager>.Instance);
        var socket = new ControlledWebSocket();
        var client = new WebSocketClient(socket, "shared-client", NullLogger.Instance);
        client.SetSubscribeTopic("shared-topic");
        Assert.True(manager.TryAddClient(client.ClientId, client, maximumClients: 10));
        var strategy = new WebSocketSendStrategy(
            NullLogger<WebSocketSendStrategy>.Instance,
            manager,
            new EmptySendStrategyRegistry());
        await strategy.InitializeAsync(new Channel { Name = "channel-a", WsSubscribeTopic = "shared-topic" });

        await strategy.DisposeAsync();

        Assert.Equal(1, manager.Count);
        Assert.Equal(WebSocketState.Open, socket.State);
        await manager.CloseAllAsync();
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Fact]
    public async Task WebSocketStrategy_RejectsReliableQueueWithoutApplicationAcknowledgement()
    {
        var strategy = new WebSocketSendStrategy(
            NullLogger<WebSocketSendStrategy>.Instance,
            new WebSocketConnectionManager(NullLogger<WebSocketConnectionManager>.Instance),
            new EmptySendStrategyRegistry());

        await Assert.ThrowsAsync<InvalidOperationException>(() => strategy.InitializeAsync(new Channel
        {
            Name = "legacy-reliable-channel",
            EnableOfflineStorage = true
        }));
        await strategy.DisposeAsync();
    }

    /// <summary>提供可控制成功、失败和并发数的 WebSocket，稳定复现发送时序。</summary>
    private sealed class ControlledWebSocket(bool failSend = false) : WebSocket
    {
        private int _activeSends;
        private int _maximumConcurrentSends;
        private int _sendCount;
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeStatusDescription;

        public int SendCount => Volatile.Read(ref _sendCount);
        public int MaximumConcurrentSends => Volatile.Read(ref _maximumConcurrentSends);
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => _closeStatusDescription;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeStatusDescription = statusDescription;
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromCanceled<WebSocketReceiveResult>(new CancellationToken(canceled: true));

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _activeSends);
            Interlocked.Increment(ref _sendCount);
            UpdateMaximum(active);
            try
            {
                await Task.Delay(20, cancellationToken);
                if (failSend)
                    throw new WebSocketException("模拟客户端写入失败");
            }
            finally
            {
                Interlocked.Decrement(ref _activeSends);
            }
        }

        private void UpdateMaximum(int active)
        {
            while (true)
            {
                var current = Volatile.Read(ref _maximumConcurrentSends);
                if (active <= current || Interlocked.CompareExchange(ref _maximumConcurrentSends, active, current) == current)
                    return;
            }
        }
    }

    /// <summary>策略初始化测试不解析其他发送协议。</summary>
    private sealed class EmptySendStrategyRegistry : ISendStrategyRegistry
    {
        public ISendStrategy Resolve(SendProtocol protocol) => throw new NotSupportedException();
    }
}
