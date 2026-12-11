using EdgeGateway.Application.Collection.Models;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Application.Sending;

/// <summary>Consumes processed snapshots and delegates mapping/dispatch to the channel manager.</summary>
internal sealed class DataRouter : IAsyncDisposable
{
    private readonly ProcessedDataBus _bus;
    private readonly Func<IReadOnlyList<CollectedData>, CancellationToken, Task> _route;
    private readonly ILogger _logger;
    private readonly Task _worker;

    public DataRouter(
        ProcessedDataBus bus,
        Func<IReadOnlyList<CollectedData>, CancellationToken, Task> route,
        ILogger logger)
    {
        _bus = bus;
        _route = route;
        _logger = logger;
        _worker = Task.Run(ProcessAsync);
    }

    public async Task StopAsync()
    {
        _bus.Complete();
        await _worker.ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task ProcessAsync()
    {
        await foreach (var batch in _bus.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                batch.CancellationToken.ThrowIfCancellationRequested();
                await _route(batch.Values, batch.CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (batch.CancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Processed snapshot {Sequence} was cancelled before routing", batch.Sequence);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Failed to route processed snapshot {Sequence}", batch.Sequence);
            }
        }
    }
}
