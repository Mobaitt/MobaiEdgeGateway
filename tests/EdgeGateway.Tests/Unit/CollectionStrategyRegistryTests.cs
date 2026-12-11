// 业务说明：本测试模块围绕设备采集、数据处理与实时快照验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EdgeGateway.Tests.Unit;
/// <summary>
/// 验证设备采集、数据处理与实时快照的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public sealed class CollectionStrategyRegistryTests
{
    [Fact]
    public async Task StrategyIsSharedWhileLeasedAndEvictedAfterLastRelease()
    {
        Interlocked.Exchange(ref LeaseTrackingStrategy.DisconnectCount, 0);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTransient<LeaseTrackingStrategy>();
        using var provider = services.BuildServiceProvider();
        var registry = new CollectionStrategyRegistry(provider, provider.GetRequiredService<ILogger<CollectionStrategyRegistry>>())
            .Register<LeaseTrackingStrategy>(CollectionProtocol.Simulator);

        var runtimeLease = registry.Resolve(CollectionProtocol.Simulator, 17);
        var controlLease = registry.Resolve(CollectionProtocol.Simulator, 17);
        Assert.Same(runtimeLease, controlLease);

        await registry.ReleaseAsync(CollectionProtocol.Simulator, 17, controlLease);
        Assert.Equal(0, LeaseTrackingStrategy.DisconnectCount);

        await registry.ReleaseAsync(CollectionProtocol.Simulator, 17, runtimeLease);
        Assert.Equal(1, LeaseTrackingStrategy.DisconnectCount);

        var nextRuntime = registry.Resolve(CollectionProtocol.Simulator, 17);
        Assert.NotSame(runtimeLease, nextRuntime);
        await registry.ReleaseAsync(CollectionProtocol.Simulator, 17, nextRuntime);
        Assert.Equal(2, LeaseTrackingStrategy.DisconnectCount);
    }
/// <summary>
/// 按配置协议完成设备采集、数据处理与实时快照交互，并将外部通信结果转换为网关统一业务结果。
/// </summary>

    public sealed class LeaseTrackingStrategy : ICollectionStrategy
    {
        public static int DisconnectCount;
        public string ProtocolName => "Simulator";
        public bool IsConnected => false;
        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref DisconnectCount);
            return Task.CompletedTask;
        }
        public Task ReadAsync(IEnumerable<DataPoint> dataPoints, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<object?> WriteAsync(DataPoint dataPoint, object? value, CancellationToken cancellationToken = default) => Task.FromResult(value);
    }
}
