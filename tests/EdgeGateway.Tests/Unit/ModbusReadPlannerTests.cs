using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Infrastructure.Communication.Modbus;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class ModbusReadPlannerTests
{
    [Fact]
    public void PlanGroupsPointsBySlaveAndFunctionAndSortsByOffset()
    {
        var planner = new ModbusReadPlanner();
        var holdingAtTwo = new DataPoint { Id = 1, Address = "40003", ModbusSlaveId = 1, RegisterLength = 1 };
        var holdingAtZero = new DataPoint { Id = 2, Address = "40001", ModbusSlaveId = 1, RegisterLength = 1 };
        var otherSlave = new DataPoint { Id = 3, Address = "40002", ModbusSlaveId = 2, RegisterLength = 1 };
        var coil = new DataPoint { Id = 4, Address = "00001", ModbusSlaveId = 1, RegisterLength = 1 };

        var groups = planner.GetReadPlan([holdingAtTwo, holdingAtZero, otherSlave, coil]);

        Assert.Equal(3, groups.Count);
        var holding = Assert.Single(groups, group => group.SlaveId == 1 && group.FunctionCode == 3);
        Assert.Equal(new[] { holdingAtZero, holdingAtTwo }, holding.Points);
        Assert.Contains(groups, group => group.SlaveId == 2 && group.FunctionCode == 3);
        Assert.Contains(groups, group => group.SlaveId == 1 && group.FunctionCode == 1);
    }

    [Fact]
    public void AddressRangesMergeAdjacentRegistersAndRespectRequestLimit()
    {
        var points = new[]
        {
            new DataPoint { Address = "40001", RegisterLength = 2 },
            new DataPoint { Address = "40003", RegisterLength = 1 },
            new DataPoint { Address = "40005", RegisterLength = 2 }
        };

        var ranges = ModbusReadPlanner.CreateAddressRanges(points, maxReadCount: 3);

        Assert.Equal(2, ranges.Count);
        Assert.Equal((ushort)0, ranges[0].StartAddress);
        Assert.Equal(3, ranges[0].Count);
        Assert.Equal(2, ranges[0].Points.Count);
        Assert.Equal((ushort)4, ranges[1].StartAddress);
        Assert.Equal(2, ranges[1].Count);
    }

    [Fact]
    public void SharedRegisterBitsUseOneRange()
    {
        var points = new[]
        {
            new DataPoint { Address = "40001.0", RegisterLength = 1 },
            new DataPoint { Address = "40001.15", RegisterLength = 1 }
        };

        var ranges = ModbusReadPlanner.CreateAddressRanges(points, maxReadCount: 125);

        var range = Assert.Single(ranges);
        Assert.Equal((ushort)0, range.StartAddress);
        Assert.Equal(1, range.Count);
        Assert.Equal(2, range.Points.Count);
    }
}
