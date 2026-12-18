// 业务说明：本测试模块围绕点位配置、实时值、诊断与控制验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Application.DataPoints;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Rules;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Infrastructure.Communication.Simulator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证点位配置、实时值、诊断与控制的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class DataPointControlTests
{
    [Fact]
    public async Task NonControllablePointIsRejectedBeforeConnectingOrWriting()
    {
        var strategy = new FailedReadBackStrategy { ConfirmWrite = true };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        point.IsControllable = false;
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => control.ControlAsync(point.DeviceId, point.Id, 123));
        Assert.Equal(0, strategy.ConnectCount);
        Assert.Equal(0, strategy.WriteAttempts);
    }

    [Fact]
    public async Task Simulator_ControlledValueIsTypedAndVisibleToOtherConnections()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();
        var value = await control.ControlAsync(point.DeviceId, point.Id, 123L);
        Assert.Equal((short)123, Assert.IsType<short>(value));

        var reader = context.Services.GetRequiredService<SimulatorCollectionStrategy>();
        await reader.ConnectAsync(point.Device);
        for (var i = 0; i < 30; i++)
        {
            CollectedData? result = null;
            await reader.ReadAsync([point], data => { result = data; return Task.CompletedTask; });
            Assert.Equal((short)123, result!.Value);
            Assert.Equal(DataQuality.Good, result.Quality);
        }
        await reader.DisconnectAsync();
        Assert.Equal((short)123, Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId)).Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.ControlAsync(point.DeviceId, point.Id, 100000));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FailedReadBack_LeavesPreviousGoodSnapshotUntouchedAndReportsUnconfirmedWrite(bool throws, bool uncertain)
    {
        var strategy = new FailedReadBackStrategy { ThrowOnRead = throws, Uncertain = uncertain };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        await context.Collection.OverrideDataPointValueAsync(point, (short)55, point.Device.Code);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        var error = await Assert.ThrowsAsync<UnknownControlOutcomeException>(() => control.ControlAsync(point.DeviceId, point.Id, 123));
        Assert.Contains("Write completed", error.Message);
        var snapshot = Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId));
        Assert.Equal((short)55, snapshot.Value);
        Assert.Equal(DataQuality.Good, snapshot.Quality);
        Assert.True(strategy.Written);
        Assert.True(strategy.Disconnected);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public async Task UntrustedReadBackIdentityOrBatchCannotReplaceGoodSnapshot(
        bool wrongDeviceId, bool wrongPointId, bool wrongTag, bool duplicate)
    {
        var strategy = new FailedReadBackStrategy
        {
            ConfirmWrite = true,
            WrongDeviceId = wrongDeviceId,
            WrongPointId = wrongPointId,
            WrongTag = wrongTag,
            DuplicateReadBack = duplicate
        };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        await context.Collection.OverrideDataPointValueAsync(point, (short)55, point.Device!.Code);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        await Assert.ThrowsAsync<UnknownControlOutcomeException>(() => control.ControlAsync(point.DeviceId, point.Id, 123));

        var snapshot = Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId));
        Assert.Equal((short)55, snapshot.Value);
        Assert.Equal(DataQuality.Good, snapshot.Quality);
        Assert.Equal(1, strategy.WriteAttempts);
    }

    [Fact]
    public async Task WriteTimeoutReportsUnknownOutcomeWithoutRetryingCommand()
    {
        var strategy = new FailedReadBackStrategy { ThrowOnWrite = true };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        var error = await Assert.ThrowsAsync<UnknownControlOutcomeException>(() =>
            control.ControlAsync(point.DeviceId, point.Id, 123, actor: "operator", commandId: "write-timeout-1"));
        var replay = await Assert.ThrowsAsync<UnknownControlOutcomeException>(() =>
            control.ControlAsync(point.DeviceId, point.Id, 123, actor: "operator", commandId: "write-timeout-1"));

        Assert.Contains("设备是否执行未知", error.Message);
        Assert.Contains("设备是否执行未知", replay.Message);
        Assert.Equal(1, strategy.WriteAttempts);
    }

    [Fact]
    public async Task ConfirmedCommandId_ReplaysAuditResultWithoutWritingTwice()
    {
        var strategy = new FailedReadBackStrategy { ConfirmWrite = true };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        var first = await control.ControlWithResultAsync(point.DeviceId, point.Id, 123, actor: "operator", commandId: "confirmed-command-1");
        context.Db.DataPoints.Remove(point);
        await context.Db.SaveChangesAsync();
        var duplicate = await control.ControlWithResultAsync(point.DeviceId, point.Id, 123, actor: "operator", commandId: "confirmed-command-1");

        Assert.Equal((short)123, first.DisplayValue);
        Assert.True(duplicate.IsReplay);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(first with { IsReplay = false }),
            System.Text.Json.JsonSerializer.Serialize(duplicate with { IsReplay = false }));
        Assert.Equal(1, strategy.WriteAttempts);
        var audit = await context.Db.ControlCommandAudits.AsNoTracking().SingleAsync();
        Assert.Equal("Confirmed", audit.Status);
        Assert.Equal("operator", audit.Actor);
        Assert.NotNull(audit.TargetFingerprint);
        Assert.Equal("123", audit.TargetValueJson);
        Assert.Contains("schemaVersion", audit.ResultValueJson);
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Scope.ServiceProvider
            .GetRequiredService<IControlCommandAuditStore>()
            .UpdateAsync(audit.CommandId, "Rejected", audit.Tag, null, null, null, "LATE", "late result", CancellationToken.None));
    }

    [Fact]
    public async Task StructuredControlResultKeepsRawEngineeringAndDisplayValuesSeparate()
    {
        var strategy = new FailedReadBackStrategy
        {
            ConfirmWrite = true,
            DisplayReadBackValue = 0.5d,
            RawReadBackValue = (short)5,
            ReadBackTimestamp = DateTime.UtcNow.AddMilliseconds(-25)
        };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        point.Scale = 0.1;
        point.ControlMin = "-10";
        point.ControlMax = "10";
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        var result = await control.ControlWithResultAsync(point.DeviceId, point.Id, 5, actor: "operator", commandId: "scaled-readback-1");

        Assert.Equal("Confirmed", result.Outcome);
        Assert.Equal((short)5, result.TargetRawValue);
        Assert.Equal((short)5, result.ActualRawValue);
        Assert.Equal("0.5", result.TargetEngineeringValue);
        Assert.Equal("0.5", result.ActualEngineeringValue);
        Assert.Equal(0.5d, result.DisplayValue);
        Assert.Equal("Good", result.Quality);
        Assert.Equal(strategy.ReadBackTimestamp, result.ReadBackAt!.Value.UtcDateTime);
        var cached = Assert.Single(context.Collection.GetDeviceRealtimeData(point.DeviceId));
        Assert.Equal((short)5, cached.RawValue);
        Assert.Equal(strategy.ReadBackTimestamp, cached.Timestamp);
    }

    [Fact]
    public async Task GoodRawReadBackMismatch_IsAuditedAndReplayedWithoutAnotherWrite()
    {
        var strategy = new FailedReadBackStrategy { ConfirmWrite = true, ReadBackValue = (short)90 };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        var error = await Assert.ThrowsAsync<ControlValueMismatchException>(() =>
            control.ControlAsync(point.DeviceId, point.Id, 100, actor: "operator", commandId: "mismatch-command-1"));
        var replay = await Assert.ThrowsAsync<ControlValueMismatchException>(() =>
            control.ControlAsync(point.DeviceId, point.Id, 100, actor: "operator", commandId: "mismatch-command-1"));

        Assert.Equal((short)100, error.TargetRawValue);
        Assert.Equal((short)90, error.ActualRawValue);
        Assert.Equal("90", replay.ActualRawValue?.ToString());
        Assert.Equal(1, strategy.WriteAttempts);
        var audit = await context.Db.ControlCommandAudits.AsNoTracking().SingleAsync();
        Assert.Equal("Mismatch", audit.Status);
        Assert.Contains("actualRawValue", audit.ResultValueJson);
    }

    [Fact]
    public async Task GoodReadBackWithoutRawValue_IsUnknownAndCannotBeReplayed()
    {
        var strategy = new FailedReadBackStrategy { GoodReadBackWithoutRaw = true };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        await Assert.ThrowsAsync<UnknownControlOutcomeException>(() =>
            control.ControlAsync(point.DeviceId, point.Id, 123, commandId: "missing-raw-1"));
        await Assert.ThrowsAsync<UnknownControlOutcomeException>(() =>
            control.ControlAsync(point.DeviceId, point.Id, 123, commandId: "missing-raw-1"));

        Assert.Equal(1, strategy.WriteAttempts);
    }

    [Fact]
    public async Task EngineeringModeUsesExactReverseScalingAndValidatesBusinessRange()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        point.Scale = 0.01;
        point.ControlMin = "0";
        point.ControlMax = "20";
        await context.Db.SaveChangesAsync();
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        var result = await control.ControlAsync(point.DeviceId, point.Id, "15.0", valueMode: ControlValueMode.Engineering);

        Assert.Equal((short)1500, result);
        Assert.Equal((short)15, await control.ControlAsync(point.DeviceId, point.Id, "15", valueMode: ControlValueMode.Raw));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            control.ControlAsync(point.DeviceId, point.Id, "21", valueMode: ControlValueMode.Engineering));
    }

    [Fact]
    public void UInt64JsonNumberRemainsExactThroughRawNormalization()
    {
        var point = new DataPoint
        {
            DataType = DataValueType.UInt64,
            RegisterLength = 4,
            Scale = 1,
            ControlMin = "0",
            ControlMax = "18446744073709551615",
            IsControllable = true
        };
        using var json = System.Text.Json.JsonDocument.Parse("18446744073709551615");

        var value = ControlValueNormalizer.Normalize(point, json.RootElement);

        Assert.Equal(ulong.MaxValue, Assert.IsType<ulong>(value));
        Assert.Equal("18446744073709551615", ControlPolicyValidator.ToEngineeringValue(point, value).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ReusingCommandIdForDifferentValue_IsRejectedWithoutAnotherWrite()
    {
        var strategy = new FailedReadBackStrategy { ConfirmWrite = true };
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        await control.ControlAsync(point.DeviceId, point.Id, 123, actor: "operator", commandId: "same-id-1");

        await Assert.ThrowsAsync<GatewayConflictException>(() =>
            control.ControlAsync(point.DeviceId, point.Id, 124, actor: "operator", commandId: "same-id-1"));
        Assert.Equal(1, strategy.WriteAttempts);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public async Task NonFiniteFloatControlValueIsRejectedBeforeConnecting(float value)
    {
        var strategy = new FailedReadBackStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        point.DataType = DataValueType.Float32;
        await context.Db.SaveChangesAsync();
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => control.ControlAsync(point.DeviceId, point.Id, value));

        Assert.Equal(0, strategy.ConnectCount);
        Assert.Equal(0, strategy.WriteAttempts);
    }

    [Fact]
    public async Task ConfigurationChangedDuringConnect_IsRejectedBeforePhysicalWrite()
    {
        var strategy = new FailedReadBackStrategy();
        await using var context = await GatewayTestContext.CreateAsync(services => services.AddSingleton(strategy));
        var point = await context.AddPointAsync();
        strategy.OnConnect = () =>
        {
            point.Address = "40002";
            context.Db.SaveChanges();
        };
        context.Services.GetRequiredService<CollectionStrategyRegistry>().Register<FailedReadBackStrategy>(CollectionProtocol.Simulator);
        var control = context.Scope.ServiceProvider.GetRequiredService<DataPointControlService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => control.ControlAsync(point.DeviceId, point.Id, 123));

        Assert.Equal(0, strategy.WriteAttempts);
    }

    [Fact]
    public async Task FreshPointRead_SeesAnotherDbContextsCommittedConfiguration()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        var repository = context.Scope.ServiceProvider.GetRequiredService<IDataPointRepository>();
        var tracked = await repository.GetByIdAsync(point.Id);
        Assert.Equal(point.Address, tracked!.Address);

        var factory = context.Services.GetRequiredService<IDbContextFactory<EdgeGateway.Infrastructure.Persistence.Sqlite.GatewayDbContext>>();
        await using (var secondContext = await factory.CreateDbContextAsync())
        {
            var freshEntity = await secondContext.DataPoints.SingleAsync(item => item.Id == point.Id);
            freshEntity.Address = "fresh-address";
            await secondContext.SaveChangesAsync();
        }

        Assert.Equal(point.Address, tracked.Address);
        var fresh = await repository.GetFreshByIdAsync(point.Id);
        Assert.Equal("fresh-address", fresh!.Address);
    }

    [Fact]
    public async Task RejectedSampleIsNullAndRejectedWithoutReplacingAcceptedSnapshot()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        context.Db.DataPointRules.Add(new DataPointRule
        {
            DataPointIds = [point.Id],
            Name = "Range check",
            RuleType = RuleType.Validation,
            RuleConfig = "{\"ValidationType\":1,\"MinValue\":0,\"MaxValue\":100}",
            OnFailure = FailureAction.Reject
        });
        await context.Db.SaveChangesAsync();

        await context.Collection.OverrideDataPointValueAsync(point, (short)20, point.Device.Code);
        await context.Collection.OverrideDataPointValueAsync(point, (short)131, point.Device.Code);

        var accepted = Assert.Single(context.Collection.GetDeviceSnapshotData(point.DeviceId));
        Assert.Equal((short)20, accepted.Value);
        Assert.Equal(DataQuality.Good, accepted.Quality);

        var observed = Assert.Single(context.Collection.GetDeviceRealtimeData(point.DeviceId));
        Assert.Null(observed.Value);
        Assert.Equal(DataQuality.Rejected, observed.Quality);
    }
/// <summary>
/// 按配置协议完成点位配置、实时值、诊断与控制交互，并将外部通信结果转换为网关统一业务结果。
/// </summary>

    public sealed class FailedReadBackStrategy : ICollectionStrategy, IPollingReader
    {
        private object? _writtenValue;

        public bool ConfirmWrite { get; init; }
        public bool ThrowOnRead { get; init; }
        public bool ThrowOnWrite { get; init; }
        public bool Uncertain { get; init; }
        public bool GoodReadBackWithoutRaw { get; init; }
        public bool WrongDeviceId { get; init; }
        public bool WrongPointId { get; init; }
        public bool WrongTag { get; init; }
        public bool DuplicateReadBack { get; init; }
        public object? ReadBackValue { get; init; }
        public object? DisplayReadBackValue { get; init; }
        public object? RawReadBackValue { get; init; }
        public DateTime ReadBackTimestamp { get; init; } = DateTime.UtcNow;
        public Action? OnConnect { get; set; }
        public bool Written { get; private set; }
        public int ConnectCount { get; private set; }
        public int WriteAttempts { get; private set; }
        public bool Disconnected { get; private set; }
        public string ProtocolName => "Simulator";
        public bool IsConnected => true;
        public Task ConnectAsync(Device device, CancellationToken cancellationToken = default)
        {
            ConnectCount++;
            OnConnect?.Invoke();
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            Disconnected = true;
            throw new IOException("Cleanup failure must not hide read-back failure");
        }
        public Task<object?> WriteAsync(DataPoint point, object? value, CancellationToken cancellationToken = default)
        {
            WriteAttempts++;
            Written = true;
            _writtenValue = value;
            if (ThrowOnWrite)
                throw new IOException("Simulated write acknowledgement loss after device execution");
            return Task.FromResult(value);
        }
        public async Task ReadAsync(IEnumerable<DataPoint> points, Func<CollectedData, Task> callback, CancellationToken cancellationToken = default)
        {
            var result = await ReadBatchAsync(points.ToArray(), cancellationToken);
            foreach (var value in result.Values)
                await callback(value);
        }

        public Task<CollectionResult> ReadBatchAsync(IReadOnlyList<DataPoint> points, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ThrowOnRead) throw new IOException("Read failed");
            var point = Assert.Single(points);
            CollectedData CreateSample(object? value, DataQuality quality, object? rawValue) => new()
            {
                Tag = WrongTag ? "other.point" : point.Tag,
                DataPointName = point.Name,
                DataPointId = WrongPointId ? point.Id + 1000 : point.Id,
                DeviceId = WrongDeviceId ? point.DeviceId + 1000 : point.DeviceId,
                DeviceName = point.Device?.Code ?? "test-device",
                Value = value,
                RawValue = GoodReadBackWithoutRaw ? null : RawReadBackValue ?? rawValue,
                Quality = quality,
                Timestamp = ReadBackTimestamp
            };

            IReadOnlyList<CollectedData> values;
            if (ConfirmWrite && Written)
            {
                var actual = ReadBackValue ?? _writtenValue;
                var sample = CreateSample(DisplayReadBackValue ?? actual, DataQuality.Good, actual);
                values = DuplicateReadBack ? [sample, CreateSample(DisplayReadBackValue ?? actual, DataQuality.Good, actual)] : [sample];
            }
            else if (GoodReadBackWithoutRaw && Written)
            {
                values = [CreateSample(_writtenValue, DataQuality.Good, _writtenValue)];
            }
            else
            {
                values = [CreateSample(Uncertain ? 12 : null, Uncertain ? DataQuality.Uncertain : DataQuality.Bad, null)];
            }

            return Task.FromResult(CollectionResult.Create(values, points.Count, true, TimeSpan.Zero));
        }
    }
}
