// 业务说明：本通信适配模块负责OPC UA 设备连接与订阅采集的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using Microsoft.Extensions.Logging;
using Opc.Ua;

namespace EdgeGateway.Infrastructure.Communication.OpcUa;
/// <summary>
/// 为 OPC UA 遥测发布维护网关级客户端、连接状态和发送上下文。
/// </summary>

internal sealed class GatewayOpcUaTelemetryContext : TelemetryContextBase
{
    public GatewayOpcUaTelemetryContext(ILoggerFactory loggerFactory) : base(loggerFactory) { }
}
