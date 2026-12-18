// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.Application.DataPoints;
using NModbus;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>根据点位类型和地址编码控制值，并通过共享会话执行 Modbus 线圈或寄存器写入。</summary>
internal sealed class ModbusWriter
{
    public async Task<object?> WriteAsync(IModbusMaster master, DataPoint dataPoint, object? value)
    {
        var slaveId = dataPoint.ModbusSlaveId ?? 1;
        var parsedAddress = ModbusAddress.Parse(dataPoint.Address);
        var functionCode = parsedAddress.FunctionCode;
        var address = parsedAddress.Offset;
        var typedValue = ControlValueNormalizer.Normalize(dataPoint, value);

        // 整字 Bool 采集按非零判真，但写整字会覆盖共享寄存器的其他位，因此协议调用前一律拒绝。
        if (dataPoint.DataType == DataValueType.Bool && functionCode == 3 && !parsedAddress.BitIndex.HasValue)
            throw new InvalidOperationException("整寄存器 Bool 仅支持读取，不能写入整个寄存器。");

        if (parsedAddress.BitIndex is { } bitIndex)
        {
            if (functionCode != 3)
                throw new InvalidOperationException("Register bit writes require function code 03.");

            if (typedValue is not bool bitValue)
                throw new InvalidOperationException("Register bit writes only support boolean values.");

            // Keep read-modify-write within the strategy's serialized protocol transaction.
            var current = await master.ReadHoldingRegistersAsync(slaveId, address, 1);
            var wireBitIndex = dataPoint.ModbusByteOrder == ModbusByteOrder.BADC ? bitIndex ^ 8 : bitIndex;
            var mask = (ushort)(1 << wireBitIndex);
            var updated = bitValue
                ? (ushort)(current[0] | mask)
                : (ushort)(current[0] & ~mask);

            await master.WriteSingleRegisterAsync(slaveId, address, updated);
            return bitValue;
        }

        switch (functionCode)
        {
            case 1:
                if (typedValue is not bool coilValue)
                    throw new InvalidOperationException("Coil writes only support boolean values.");

                await master.WriteSingleCoilAsync(slaveId, address, coilValue);
                return coilValue;

            case 2:
            case 4:
                throw new InvalidOperationException($"Function code {functionCode} is read-only.");

            case 3:
            default:
                var registers = ModbusValueConverter.ConvertToRegisters(dataPoint, typedValue);
                if (registers.Length == 1 && dataPoint.ModbusByteOrder == ModbusByteOrder.BADC)
                    registers[0] = ModbusValueConverter.SwapRegisterBytes(registers[0]);

                if (registers.Length == 1)
                    await master.WriteSingleRegisterAsync(slaveId, address, registers[0]);
                else
                    await master.WriteMultipleRegistersAsync(slaveId, address, registers);

                return typedValue;
        }
    }
}
