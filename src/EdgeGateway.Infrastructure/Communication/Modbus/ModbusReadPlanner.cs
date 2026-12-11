using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>Builds cached Modbus device/function groups and protocol-limited contiguous address ranges.</summary>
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

public sealed record ModbusReadGroup(byte SlaveId, int FunctionCode, List<DataPoint> Points);

public sealed record ModbusAddressRange(ushort StartAddress, int Count, List<DataPoint> Points);
