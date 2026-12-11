using Microsoft.Extensions.Logging;
using Opc.Ua;

namespace EdgeGateway.Infrastructure.Communication.OpcUa;

internal sealed class GatewayOpcUaTelemetryContext : TelemetryContextBase
{
    public GatewayOpcUaTelemetryContext(ILoggerFactory loggerFactory) : base(loggerFactory) { }
}
