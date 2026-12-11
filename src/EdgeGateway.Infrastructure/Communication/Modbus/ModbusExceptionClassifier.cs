// 业务说明：本通信适配模块负责Modbus 点位地址、寄存器读写与设备连接的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.IO;
using System.Net.Sockets;

namespace EdgeGateway.Infrastructure.Communication.Modbus;
/// <summary>
/// 将 Modbus 通信异常归类为连接、超时、协议或设备响应问题，供重试和诊断使用。
/// </summary>

internal static class ModbusExceptionClassifier
{
    public static bool IsTimeout(Exception exception) => exception is TimeoutException ||
        exception is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.WouldBlock } ||
        (exception.InnerException is not null && IsTimeout(exception.InnerException));

    public static bool IsConnectionLevel(Exception exception)
    {
        if (exception is SocketException or IOException or ObjectDisposedException or TimeoutException)
            return true;

        if (exception is InvalidOperationException invalidOperationException)
        {
            var message = invalidOperationException.Message;
            if (!string.IsNullOrWhiteSpace(message) &&
                (message.Contains("non-connected sockets", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("not connected", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("port is closed", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("port is not open", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return exception.InnerException is not null && IsConnectionLevel(exception.InnerException);
    }
}
