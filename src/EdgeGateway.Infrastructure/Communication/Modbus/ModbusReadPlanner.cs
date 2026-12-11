// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>按设备、从站和功能码合并可连续读取的点位地址，减少报文数量并遵守协议读取上限。</summary>
public sealed class ModbusReadPlanner
{
    public const int MaxRegisterReadCount = 125;
    public const int MaxCoilReadCount = 2000;

    private readonly object _sync = new();
    private string? _cachedKey;
    private IReadOnlyList<ModbusReadGroup>? _cachedPlan;

    public IReadOnlyList<ModbusReadGroup> GetReadPlan(IReadOnlyList<DataPoint> dataPoints)
    {
        var key = string.Join("|", dataPoints
            .Select(point => $"{point.Scale}:{point.Offset}:{point.Tag}:{point.Name}:{point.Id}:{point.DeviceId}:{point.Address}:{point.DataType}:{point.RegisterLength}:{point.ModbusSlaveId ?? 1}:{ModbusAddress.Parse(point.Address).FunctionCode}:{point.ModbusByteOrder ?? ModbusByteOrder.ABCD}:{ModbusAddress.Parse(point.Address).BitIndex?.ToString() ?? "-"}:{point.Unit ?? "-"}")
            .OrderBy(value => value, StringComparer.Ordinal));

        lock (_sync)
        {
            if (_cachedPlan is not null && string.Equals(_cachedKey, key, StringComparison.Ordinal))
                return _cachedPlan;

            _cachedPlan = dataPoints
                .GroupBy(point => new
                {
                    SlaveId = point.ModbusSlaveId ?? 1,
                    FunctionCode = ModbusAddress.Parse(point.Address).FunctionCode
                })
                .Select(group => new ModbusReadGroup(
                    group.Key.SlaveId,
                    group.Key.FunctionCode,
                    group.OrderBy(point => ParseAddress(point.Address)).ToList()))
                .ToArray();
            _cachedKey = key;
            return _cachedPlan;
        }
    }

    public static IReadOnlyList<ModbusAddressRange> CreateAddressRanges(
        IReadOnlyList<DataPoint> points,
        int maxReadCount)
    {
        if (maxReadCount <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxReadCount));

        var sortedPoints = points.OrderBy(point => ParseAddress(point.Address)).ToList();
        if (sortedPoints.Count == 0)
            return Array.Empty<ModbusAddressRange>();

        var ranges = new List<ModbusAddressRange>();
        var firstPoint = sortedPoints[0];
        var currentStart = ParseAddress(firstPoint.Address);
        var currentCount = (int)firstPoint.RegisterLength;
        var currentPoints = new List<DataPoint> { firstPoint };

        for (var index = 1; index < sortedPoints.Count; index++)
        {
            var point = sortedPoints[index];
            var currentAddress = ParseAddress(point.Address);
            var currentEnd = currentStart + currentCount;
            var pointEnd = currentAddress + point.RegisterLength;

            // Multiple bit points may share a register. Adjacent points merge while the protocol limit holds.
            if (currentAddress <= currentEnd && pointEnd - currentStart <= maxReadCount)
            {
                currentCount = Math.Max(currentCount, pointEnd - currentStart);
                currentPoints.Add(point);
                continue;
            }

            ranges.Add(new ModbusAddressRange(currentStart, currentCount, currentPoints));
            currentStart = currentAddress;
            currentCount = point.RegisterLength;
            currentPoints = [point];
        }

        ranges.Add(new ModbusAddressRange(currentStart, currentCount, currentPoints));
        return ranges;
    }

    private static ushort ParseAddress(string address) => ModbusAddress.Parse(address).Offset;
}
/// <summary>
/// 将可连续读取的 Modbus 点位合并为一组请求，减少设备通信次数。
/// </summary>

public sealed record ModbusReadGroup(byte SlaveId, int FunctionCode, List<DataPoint> Points);
/// <summary>
/// 表示一次 Modbus 连续读取请求覆盖的起始偏移和寄存器数量。
/// </summary>

public sealed record ModbusAddressRange(ushort StartAddress, int Count, List<DataPoint> Points);
