// 业务说明：本测试模块围绕设备配置、运行状态与生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.Devices.Runtime;
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Runtime.Devices;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证设备配置、运行状态与生命周期的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class DeviceRuntimeStateStoreTests
{
    [Fact]
    public void GetSnapshot_ReturnsStopped_WhenDeviceHasNoState()
    {
        var store = new DeviceRuntimeStateStore();

        var snapshot = store.GetSnapshot(1);

        Assert.Equal(DeviceRuntimeStatus.Stopped, snapshot.Status);
        Assert.Equal("未运行", snapshot.StatusMessage);
        Assert.False(snapshot.IsConnected);
    }

    [Fact]
    public void GetOrAddState_ReusesExistingState_AndUpdatesDeviceName()
    {
        var store = new DeviceRuntimeStateStore();

        var first = store.GetOrAddState(10, "Pump-A");
        var second = store.GetOrAddState(10, "Pump-B");

        Assert.Same(first, second);
        Assert.Equal("Pump-B", second.DeviceName);
    }

    [Fact]
    public void RuntimeState_TracksFailureRateAndReconnectThreshold()
    {
        var state = RuntimeDeviceState.Create(1, "Boiler-01");

        state.MarkReadFailure("read-1", 1);
        state.MarkReadSuccess();
        state.MarkReadFailure("read-2", 1);
        state.MarkReadFailure("read-3", 2);

        Assert.Equal(75d, state.ReadFailureRatePercent);
        Assert.True(state.ShouldReconnectByFailureRate(4, 50));
        Assert.False(state.ShouldReconnectByFailureRate(5, 50));
    }

    [Fact]
    public void RuntimeState_TracksPartialPointFailuresWithoutMarkingConnectionDown()
    {
        var state = RuntimeDeviceState.Create(1, "Boiler-01");

        state.MarkReadBatchResult(90, 10, "sensor-1 timeout", connectionHealthy: true);
        state.MarkReadBatchResult(80, 20, "sensor-2 timeout", connectionHealthy: true);

        Assert.True(state.IsConnected);
        Assert.Equal(DeviceRuntimeStatus.Warning, state.Status);
        Assert.Equal("sensor-2 timeout", state.LastError);
        Assert.Equal(15d, state.ReadFailureRatePercent);
        Assert.Equal(0, state.ConsecutiveReadFailures);
    }

    /// <summary>点位规则失败摘要保留最近固定数量，累计计数仍反映全部失败。</summary>
    [Fact]
    public void RuntimeState_KeepsBoundedRecentProcessingFailureSummaries()
    {
        var state = RuntimeDeviceState.Create(1, "Boiler-01");
        for (var index = 0; index < 125; index++)
            state.RecordProcessingFailure(new ProcessingFailureSummary(DateTimeOffset.UtcNow, "InvalidOperationException", $"failure-{index}"));

        var snapshot = state.ToSnapshot();
        Assert.Equal(125, snapshot.TotalProcessingFailures);
        Assert.Equal(125, snapshot.ConsecutiveProcessingFailures);
        Assert.Equal(100, snapshot.RecentProcessingFailures.Count);
        Assert.Equal("failure-25", snapshot.RecentProcessingFailures[0].Message);
        Assert.Equal("failure-124", snapshot.LastProcessingFailure?.Message);
    }

    [Fact]
    public void MarkAllStopped_UpdatesEveryTrackedDevice()
    {
        var store = new DeviceRuntimeStateStore();
        store.GetOrAddState(1, "A").MarkConnected();
        store.GetOrAddState(2, "B").MarkConnected();

        store.MarkAllStopped("全部停止");

        var snapshots = store.GetAllSnapshots();
        Assert.All(snapshots.Values, snapshot =>
        {
            Assert.Equal(DeviceRuntimeStatus.Stopped, snapshot.Status);
            Assert.Equal("全部停止", snapshot.StatusMessage);
        });
    }
}
