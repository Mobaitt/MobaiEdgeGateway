namespace EdgeGateway.DriverSdk;

[Flags]
public enum DriverCapabilities
{
    None = 0,
    Polling = 1,
    Read = 2,
    Write = 4,
    TcpTransport = 8,
    SerialTransport = 16,
    Simulation = 32,
    SharedConnections = 64,
    Subscription = 128
}
