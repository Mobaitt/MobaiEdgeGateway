namespace EdgeGateway.DriverSdk.Models;

public sealed record DriverBrowseNode(
    string NodeId,
    string DisplayName,
    string? DataType,
    bool HasChildren);
