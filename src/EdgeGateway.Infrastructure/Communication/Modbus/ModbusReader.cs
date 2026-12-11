// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Application.Collection.Models;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Infrastructure.Communication.Conversion;
using Microsoft.Extensions.Logging;
using NModbus;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>按从站、功能码和连续地址读取寄存器，并将每个点位转换为带质量状态的采样结果。</summary>
internal sealed class ModbusReader
{
    private readonly ILogger _logger;
    private readonly ModbusReadPlanner _readPlanner;

    public ModbusReader(ILogger logger, ModbusReadPlanner readPlanner)
    {
        _logger = logger;
        _readPlanner = readPlanner;
    }

    public async Task<List<CollectedData>> ReadAsync(
        IModbusMaster master,
        IEnumerable<DataPoint> dataPoints,
        CancellationToken cancellationToken)
    {
        var samples = new List<CollectedData>();
        var dataList = dataPoints.ToList();
        var firstPoint = dataList.FirstOrDefault();
        if (firstPoint is null)
            return samples;

        var deviceCode = firstPoint.Device?.Code ?? $"Device_{firstPoint.DeviceId}";
        var readPlan = _readPlanner.GetReadPlan(dataList);
        foreach (var group in readPlan)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                samples.AddRange(await ReadGroupAsync(
                    master, group.Points, group.SlaveId, group.FunctionCode, deviceCode, cancellationToken));
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ModbusExceptionClassifier.IsConnectionLevel(exception))
                    throw;

                _logger.LogWarning(
                    exception,
                    "Failed to read Modbus group SlaveId={SlaveId}, FunctionCode={FunctionCode}",
                    group.SlaveId,
                    group.FunctionCode);

                foreach (var point in group.Points)
                    samples.Add(ModbusValueConverter.CreateCollectedData(point, deviceCode, null, error: exception.Message));
            }
        }

        return samples;
    }

    private async Task<List<CollectedData>> ReadGroupAsync(
        IModbusMaster master,
        List<DataPoint> points,
        byte slaveId,
        int functionCode,
        string deviceCode,
        CancellationToken cancellationToken)
    {
        var samples = new List<CollectedData>();
        var maxReadCount = functionCode is 1 or 2
            ? ModbusReadPlanner.MaxCoilReadCount
            : ModbusReadPlanner.MaxRegisterReadCount;
        var addressRanges = ModbusReadPlanner.CreateAddressRanges(points, maxReadCount);

        foreach (var range in addressRanges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                switch (functionCode)
                {
                    case 1:
                    case 2:
                        var bits = functionCode == 1
                            ? await master.ReadCoilsAsync(slaveId, range.StartAddress, (ushort)range.Count)
                            : await master.ReadInputsAsync(slaveId, range.StartAddress, (ushort)range.Count);
                        foreach (var point in range.Points)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var offset = ModbusAddress.Parse(point.Address).Offset - range.StartAddress;
                            samples.Add(ModbusValueConverter.CreateCollectedData(
                                point, deviceCode, offset < bits.Length ? bits[offset] : null));
                        }
                        continue;

                    case 3:
                    case 4:
                    default:
                        var registers = functionCode == 4
                            ? await master.ReadInputRegistersAsync(slaveId, range.StartAddress, (ushort)range.Count)
                            : await master.ReadHoldingRegistersAsync(slaveId, range.StartAddress, (ushort)range.Count);

                        foreach (var point in range.Points)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var registerIndex = ModbusAddress.Parse(point.Address).Offset - range.StartAddress;
                            var parsedValue = ModbusValueConverter.ParseRegisterValue(point, registers, registerIndex);
                            samples.Add(ModbusValueConverter.CreateCollectedData(
                                point,
                                deviceCode,
                                parsedValue,
                                registers.Skip(registerIndex).Take(point.RegisterLength).ToArray()));
                        }
                        break;
                }
            }
            catch (Exception exception)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ModbusExceptionClassifier.IsConnectionLevel(exception))
                    throw;

                _logger.LogWarning(
                    exception,
                    "Failed to read range [{StartAddress}-{EndAddress}]",
                    range.StartAddress,
                    range.StartAddress + range.Count - 1);

                foreach (var point in range.Points)
                    samples.Add(ModbusValueConverter.CreateCollectedData(point, deviceCode, null, error: exception.Message));
            }
        }

        return samples;
    }
}
