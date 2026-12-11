using System.IO.Ports;
using System.Net.Sockets;
using EdgeGateway.Domain.Connections;
using EdgeGateway.Domain.Modbus;
using NModbus;
using NModbus.Serial;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

/// <summary>Creates the physical TCP or RTU transport and its NModbus master.</summary>
internal static class ConnectionSessionFactory
{
    private static readonly ModbusFactory ModbusFactory = new();

    public static async Task<ModbusConnectionResources> CreateAsync(
        Connection connection,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        if (connection.ModbusMode == ModbusConnectionMode.Rtu)
        {
            var serialPort = new SerialPort(
                ConnectionAddressNormalizer.NormalizeSerialAddress(connection.Address),
                connection.ModbusBaudRate,
                ToSerialParity(connection.ModbusParity),
                connection.ModbusDataBits,
                ToSerialStopBits(connection.ModbusStopBits))
            {
                ReadTimeout = timeoutMs,
                WriteTimeout = timeoutMs,
                Handshake = Handshake.None
            };

            try
            {
                serialPort.Open();
                cancellationToken.ThrowIfCancellationRequested();
                var master = ModbusFactory.CreateRtuMaster(serialPort);
                ConfigureMaster(master, timeoutMs);
                return new ModbusConnectionResources(null, serialPort, master);
            }
            catch
            {
                serialPort.Dispose();
                throw;
            }
        }

        if (connection.ModbusMode == ModbusConnectionMode.Tcp)
        {
            var tcpClient = new TcpClient
            {
                SendTimeout = timeoutMs,
                ReceiveTimeout = timeoutMs
            };

            try
            {
                await tcpClient.ConnectAsync(connection.Address, connection.Port ?? 502, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var master = ModbusFactory.CreateMaster(tcpClient);
                ConfigureMaster(master, timeoutMs);
                return new ModbusConnectionResources(tcpClient, null, master);
            }
            catch
            {
                tcpClient.Dispose();
                throw;
            }
        }

        throw new InvalidOperationException($"Unsupported Modbus connection mode: {connection.ModbusMode}");
    }

    private static void ConfigureMaster(IModbusMaster master, int timeoutMs)
    {
        master.Transport.ReadTimeout = timeoutMs;
        master.Transport.WriteTimeout = timeoutMs;
        master.Transport.Retries = 0;
    }

    private static Parity ToSerialParity(ModbusParity parity) => parity switch
    {
        ModbusParity.None => Parity.None,
        ModbusParity.Even => Parity.Even,
        ModbusParity.Odd => Parity.Odd,
        _ => throw new ArgumentOutOfRangeException(nameof(parity), parity, "Unsupported Modbus RTU parity")
    };

    private static StopBits ToSerialStopBits(ModbusStopBits stopBits) => stopBits switch
    {
        ModbusStopBits.One => StopBits.One,
        ModbusStopBits.Two => StopBits.Two,
        _ => throw new ArgumentOutOfRangeException(nameof(stopBits), stopBits, "Unsupported Modbus RTU stop bits")
    };
}

internal sealed class ModbusConnectionResources(
    TcpClient? tcpClient,
    SerialPort? serialPort,
    IModbusMaster master) : IDisposable
{
    public IModbusMaster Master { get; } = master;
    private TcpClient? TcpClient { get; } = tcpClient;
    private SerialPort? SerialPort { get; } = serialPort;

    public void Interrupt()
    {
        try { TcpClient?.Dispose(); } catch { }
        try { SerialPort?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        try { Master.Dispose(); } catch { }
        Interrupt();
    }
}
