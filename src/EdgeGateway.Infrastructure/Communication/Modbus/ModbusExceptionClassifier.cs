using System.IO;
using System.Net.Sockets;

namespace EdgeGateway.Infrastructure.Communication.Modbus;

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
