using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.DriverSdk;

/// <summary>Optional capability for browsing address spaces such as OPC UA nodes.</summary>
public interface IDataPointBrowser
{
    Task<IReadOnlyList<DriverBrowseNode>> BrowseAsync(
        string? parentNodeId,
        CancellationToken cancellationToken = default);
}
