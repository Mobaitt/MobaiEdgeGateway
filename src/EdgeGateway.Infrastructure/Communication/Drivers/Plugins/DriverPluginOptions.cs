namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;

/// <summary>Configuration for trusted, startup-loaded driver plugins.</summary>
public sealed class DriverPluginOptions
{
    public bool Enabled { get; set; }

    public string Directory { get; set; } = "plugins";

    /// <summary>SHA-256 hashes of complete plugin directories, configured outside the plugin package.</summary>
    public string[] TrustedSha256 { get; set; } = [];
}
