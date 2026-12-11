using EdgeGateway.Application.Collection.Models;

namespace EdgeGateway.Runtime.Collection.Processing;

internal enum DataProcessingDisposition
{
    Accepted,
    Rejected,
    Failed
}

internal sealed record DataProcessingResult(
    DataProcessingDisposition Disposition,
    object? Value,
    DataQuality Quality,
    string? ErrorMessage,
    Exception? Exception = null);
