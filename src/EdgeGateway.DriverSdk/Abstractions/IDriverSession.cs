namespace EdgeGateway.DriverSdk;

/// <summary>Owns one protocol session. Implementations must release sockets, subscriptions, and serial resources on disposal.</summary>
public interface IDriverSession : IAsyncDisposable
{
    bool IsConnected { get; }

    Task ConnectAsync(CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);
}
