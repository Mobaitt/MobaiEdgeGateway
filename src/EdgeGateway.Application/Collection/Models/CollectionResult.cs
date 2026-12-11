namespace EdgeGateway.Application.Collection.Models;

/// <summary>Describes one polling cycle, including partial point failures and link health.</summary>
public sealed record CollectionResult(
    IReadOnlyList<CollectedData> Values,
    int RequestedCount,
    int SuccessCount,
    int FailureCount,
    bool ConnectionHealthy,
    TimeSpan Duration)
{
    public static CollectionResult Create(
        IReadOnlyList<CollectedData> values,
        int requestedCount,
        bool connectionHealthy,
        TimeSpan duration)
    {
        requestedCount = Math.Max(0, requestedCount);
        var successCount = Math.Min(requestedCount, values.Count(value => value.Quality == DataQuality.Good));
        return new CollectionResult(
            values,
            requestedCount,
            successCount,
            Math.Max(0, requestedCount - successCount),
            connectionHealthy,
            duration);
    }
}
