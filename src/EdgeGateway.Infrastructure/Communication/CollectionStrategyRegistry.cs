// 业务说明：本通信适配模块负责设备采集、数据处理与实时快照的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Abstractions.Drivers;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Communication.Drivers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Infrastructure.Communication;

/// <summary>
/// 维护设备数据采集、处理和快照实现的注册与解析，供运行时按设备或通道配置选取能力。
/// Holds only short-lived, reference-counted strategy instances. Driver IDs, capabilities,
/// schemas, and implementation factories belong to <see cref="DriverRegistry"/>.
/// </summary>
public sealed class CollectionStrategyRegistry : ICollectionStrategyRegistry
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CollectionStrategyRegistry> _logger;
    private readonly DriverRegistry _drivers;
    private readonly DriverFactory _factory;
    private readonly object _sync = new();
    private readonly Dictionary<(string DriverId, int DeviceId), StrategyEntry> _deviceStrategies = new();

    /// <summary>Compatibility constructor for tests and legacy callers that register enum drivers locally.</summary>
    public CollectionStrategyRegistry(IServiceProvider serviceProvider, ILogger<CollectionStrategyRegistry> logger)
        : this(serviceProvider, logger, new DriverRegistry(), new DriverFactory())
    {
    }

    public CollectionStrategyRegistry(
        IServiceProvider serviceProvider,
        ILogger<CollectionStrategyRegistry> logger,
        DriverRegistry drivers,
        DriverFactory factory)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _drivers = drivers;
        _factory = factory;
    }

    /// <summary>Compatibility bridge. New registrations should be added to DriverRegistry directly.</summary>
    [Obsolete("Register stable driver IDs through DriverRegistry instead.")]
    public CollectionStrategyRegistry Register<TStrategy>(CollectionProtocol protocol)
        where TStrategy : ICollectionStrategy
    {
        _drivers.RegisterLegacy<TStrategy>(protocol);
        _logger.LogInformation("Legacy collection strategy registration mapped {Protocol} to a stable driver ID", protocol);
        return this;
    }

    public ICollectionStrategy Resolve(Device device)
    {
        var registration = _drivers.ResolveRegistration(device);
        return Resolve(registration, device.Protocol, device.Id, device);
    }

    public ICollectionStrategy Resolve(CollectionProtocol protocol, int deviceId)
    {
        var registration = _drivers.ResolveRegistration(protocol);
        return Resolve(registration, protocol, deviceId, device: null);
    }

    private ICollectionStrategy Resolve(
        DriverRegistration registration,
        CollectionProtocol protocol,
        int deviceId,
        Device? device)
    {
        var key = (registration.Definition.Id, deviceId);
        _factory.Validate(registration, device);
        lock (_sync)
        {
            if (_deviceStrategies.TryGetValue(key, out var existing))
            {
                if (existing.IsDisposing)
                    throw new InvalidOperationException($"设备 ID={deviceId} 的驱动实例正在释放，请稍后重试。");

                existing.ReferenceCount++;
                return existing.Strategy;
            }

            var scope = _serviceProvider.CreateAsyncScope();
            try
            {
                var strategy = _factory.Create(scope.ServiceProvider, registration, device);
                _deviceStrategies.Add(key, new StrategyEntry(protocol, deviceId, strategy, scope));
                return strategy;
            }
            catch
            {
                scope.DisposeAsync().AsTask().GetAwaiter().GetResult();
                throw;
            }
        }
    }

    public async ValueTask ReleaseAsync(CollectionProtocol protocol, int deviceId, ICollectionStrategy strategy)
    {
        (string DriverId, int DeviceId) key = default;
        StrategyEntry? entryToDispose = null;
        lock (_sync)
        {
            var match = _deviceStrategies.FirstOrDefault(pair =>
                pair.Value.Protocol == protocol && pair.Value.DeviceId == deviceId &&
                ReferenceEquals(pair.Value.Strategy, strategy));
            if (match.Value is null)
                return;

            key = match.Key;
            var entry = match.Value;
            if (entry.ReferenceCount <= 0)
                throw new InvalidOperationException($"设备 ID={deviceId} 的驱动实例引用计数无效。");

            entry.ReferenceCount--;
            if (entry.ReferenceCount == 0)
            {
                entry.IsDisposing = true;
                entryToDispose = entry;
            }
        }

        if (entryToDispose is null)
            return;

        try
        {
            await entryToDispose.Scope.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (_deviceStrategies.TryGetValue(key, out var current) && ReferenceEquals(current, entryToDispose))
                    _deviceStrategies.Remove(key);
            }
        }
    }
/// <summary>
/// 缓存按设备协议和采集模式选出的采集策略，供运行期快速复用。
/// </summary>

    private sealed class StrategyEntry(
        CollectionProtocol protocol,
        int deviceId,
        ICollectionStrategy strategy,
        AsyncServiceScope scope)
    {
        public CollectionProtocol Protocol { get; } = protocol;
        public int DeviceId { get; } = deviceId;
        public ICollectionStrategy Strategy { get; } = strategy;
        public AsyncServiceScope Scope { get; } = scope;
        public int ReferenceCount { get; set; } = 1;
        public bool IsDisposing { get; set; }
    }
}
