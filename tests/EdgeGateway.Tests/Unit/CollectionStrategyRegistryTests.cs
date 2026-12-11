using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EdgeGateway.Tests.Unit;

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
