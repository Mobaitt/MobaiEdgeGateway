// 业务说明：本通信适配模块负责驱动插件的发现、隔离加载与运行的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using EdgeGateway.Domain.Devices;
using EdgeGateway.DriverSdk;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;
/// <summary>
/// 标识驱动插件采用进程内加载还是隔离工作进程运行。
/// </summary>

internal enum DriverPluginExecutionMode { InProcess, IsolatedProcess }
/// <summary>
/// 记录插件目录加载后通过校验并可供驱动注册使用的清单信息。
/// </summary>

internal sealed record LoadedDriverPlugin(
    DriverDefinition Definition,
    CollectionProtocol LegacyProtocol,
    string Directory,
    string DirectorySha256,
    string EntryAssembly,
    string EntryType,
    DriverPluginExecutionMode ExecutionMode,
    Func<IServiceProvider, IDriverFactory> FactoryResolver);

/// <summary>负责驱动插件发现、隔离加载和运行相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Discovers and validates trusted plugin directories during host service registration.</summary>
internal static partial class DriverPluginCatalog
{
    private const string ManifestFileName = "plugin.json";
    private const int MaximumManifestBytes = 256 * 1024;
    private const int MaximumSchemaBytes = 128 * 1024;
    private static readonly Version CurrentSdkVersion = Version.Parse(DriverSdkVersion.Current);
    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static IReadOnlyList<LoadedDriverPlugin> Load(IConfiguration? configuration)
    {
        var options = configuration?.GetSection("DriverPlugins").Get<DriverPluginOptions>() ?? new DriverPluginOptions();
        if (!options.Enabled)
            return [];

        ArgumentException.ThrowIfNullOrWhiteSpace(options.Directory);
        var root = Path.GetFullPath(options.Directory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"DriverPlugins:Enabled is true but the plugin directory does not exist: {root}");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The configured plugin directory cannot be a symbolic link or reparse point.");

        var trustedHashes = (options.TrustedSha256 ?? [])
            .Select(NormalizeHash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (trustedHashes.Count == 0)
            throw new InvalidOperationException("DriverPlugins:Enabled requires at least one externally configured TrustedSha256 hash.");

        var plugins = new List<LoadedDriverPlugin>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pluginDirectory in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(pluginDirectory).StartsWith(".install-", StringComparison.OrdinalIgnoreCase))
                continue;

            var hash = DriverPluginPackageHasher.ComputeSha256(pluginDirectory);
            if (!trustedHashes.Contains(hash))
                throw new InvalidDataException(
                    $"Driver plugin '{Path.GetFileName(pluginDirectory)}' is not trusted. Package SHA-256: {hash}");

            var plugin = LoadPlugin(pluginDirectory, hash);
            if (!ids.Add(plugin.Definition.Id))
                throw new InvalidDataException($"Duplicate driver plugin ID '{plugin.Definition.Id}'.");
            plugins.Add(plugin);
        }

        return plugins;
    }

    private static LoadedDriverPlugin LoadPlugin(string directory, string directorySha256)
    {
        var manifestPath = Path.Combine(directory, ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new InvalidDataException($"Driver plugin folder '{Path.GetFileName(directory)}' is missing {ManifestFileName}.");
        var manifestInfo = new FileInfo(manifestPath);
        if (manifestInfo.Length is <= 0 or > MaximumManifestBytes)
            throw new InvalidDataException($"Driver plugin manifest must be between 1 and {MaximumManifestBytes} bytes.");

        using var manifestDocument = JsonDocument.Parse(File.ReadAllBytes(manifestPath), new JsonDocumentOptions { MaxDepth = 32 });
        var manifest = manifestDocument.RootElement.Deserialize<DriverPluginManifestDocument>(ManifestJsonOptions)
                       ?? throw new InvalidDataException("Driver plugin manifest is empty.");

        var id = RequiredString(manifest.Id, "id", 128);
        if (!DriverIdRegex().IsMatch(id))
            throw new InvalidDataException("Plugin id must contain only lowercase ASCII letters, digits, '.', '_' or '-'.");
        if (!string.Equals(Path.GetFileName(directory), id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The plugin folder name must match the manifest id.");

        var version = RequiredString(manifest.Version, "version", 64);
        if (!SemanticVersionRegex().IsMatch(version))
            throw new InvalidDataException("Plugin version must use major.minor.patch semantic version syntax.");

        var minimumSdk = ParseVersion(manifest.SdkMinVersion, "sdkMinVersion");
        var maximumSdk = ParseVersion(manifest.SdkMaxVersionExclusive, "sdkMaxVersionExclusive");
        if (minimumSdk >= maximumSdk || CurrentSdkVersion < minimumSdk || CurrentSdkVersion >= maximumSdk)
            throw new InvalidDataException(
                $"Plugin '{id}' does not support DriverSdk {DriverSdkVersion.Current}; expected [{minimumSdk}, {maximumSdk}).");

        var name = RequiredString(manifest.Name, "name", 128);
        var protocolId = RequiredString(manifest.ProtocolId, "protocolId", 64);
        if (!ProtocolIdRegex().IsMatch(protocolId))
            throw new InvalidDataException("protocolId must use lowercase ASCII letters, digits, '.' or '-'.");
        if (!Enum.TryParse<CollectionProtocol>(manifest.LegacyProtocol, ignoreCase: true, out var legacyProtocol) ||
            !Enum.IsDefined(legacyProtocol))
            throw new InvalidDataException($"Plugin '{id}' must map to a supported legacy protocol enum value.");

        if (manifest.ConfigurationVersion < 1)
            throw new InvalidDataException("configurationVersion must be at least 1.");
        if (manifest.ConfigurationSchema.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("configurationSchema must be a JSON object.");
        var configurationSchema = manifest.ConfigurationSchema.GetRawText();
        if (Encoding.UTF8.GetByteCount(configurationSchema) > MaximumSchemaBytes)
            throw new InvalidDataException($"configurationSchema cannot exceed {MaximumSchemaBytes} bytes.");

        var capabilities = ParseCapabilities(manifest.Capabilities);
        var entryAssembly = RequiredString(manifest.EntryAssembly, "entryAssembly", 128);
        if (!entryAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            entryAssembly.Contains('/') || entryAssembly.Contains('\\') || Path.GetFileName(entryAssembly) != entryAssembly)
            throw new InvalidDataException("entryAssembly must be a DLL filename in the plugin root directory.");
        var entryType = RequiredString(manifest.EntryType, "entryType", 512);
        var executionMode = manifest.ExecutionMode switch
        {
            null or "InProcess" => DriverPluginExecutionMode.InProcess,
            "IsolatedProcess" => DriverPluginExecutionMode.IsolatedProcess,
            _ => throw new InvalidDataException("executionMode must be 'InProcess' or 'IsolatedProcess'.")
        };
        var entryAssemblyPath = Path.Combine(directory, entryAssembly);
        if (!File.Exists(entryAssemblyPath))
            throw new FileNotFoundException($"Plugin entry assembly '{entryAssembly}' was not found.", entryAssemblyPath);

        var definition = new DriverDefinition(id, name, protocolId, capabilities, manifest.ConfigurationVersion, configurationSchema);
        if (executionMode == DriverPluginExecutionMode.IsolatedProcess)
        {
            return new LoadedDriverPlugin(
                definition, legacyProtocol, directory, directorySha256, entryAssembly, entryType, executionMode,
                _ => new IsolatedPluginDriverFactory(id, capabilities, directory, directorySha256, entryAssembly, entryType));
        }

        var loadContext = new DriverPluginLoadContext(entryAssemblyPath);
        var assembly = loadContext.LoadFromAssemblyPath(Path.GetFullPath(entryAssemblyPath));
        var factoryType = assembly.GetType(entryType, throwOnError: false, ignoreCase: false)
                         ?? throw new InvalidDataException($"Plugin '{id}' entry type '{entryType}' was not found.");
        if (!factoryType.IsClass || !factoryType.IsPublic || factoryType.IsAbstract || factoryType.ContainsGenericParameters ||
            !typeof(IDriverFactory).IsAssignableFrom(factoryType))
            throw new InvalidDataException($"Plugin '{id}' entry type must be a public, concrete IDriverFactory implementation.");

        return new LoadedDriverPlugin(
            definition, legacyProtocol, directory, directorySha256, entryAssembly, entryType, executionMode,
            provider => (IDriverFactory)ActivatorUtilities.CreateInstance(provider, factoryType));
    }

    private static DriverCapabilities ParseCapabilities(string[]? names)
    {
        if (names is not { Length: > 0 })
            throw new InvalidDataException("A plugin must declare at least one driver capability.");
        var capabilities = DriverCapabilities.None;
        foreach (var name in names)
        {
            if (!Enum.TryParse<DriverCapabilities>(name, ignoreCase: false, out var capability) ||
                capability == DriverCapabilities.None || !IsSingleCapability((int)capability) ||
                !Enum.IsDefined(capability))
                throw new InvalidDataException($"Unsupported driver capability '{name}'.");
            if ((capabilities & capability) != 0)
                throw new InvalidDataException($"Duplicate driver capability '{name}'.");
            capabilities |= capability;
        }
        return capabilities;
    }

    private static bool IsSingleCapability(int value) => (value & (value - 1)) == 0;

    private static Version ParseVersion(string? value, string field)
    {
        if (!Version.TryParse(value, out var version) || version.Build < 0 || version.Revision >= 0)
            throw new InvalidDataException($"{field} must be a numeric version such as 1.0.0.");
        return version;
    }

    private static string NormalizeHash(string? hash)
    {
        if (hash is null || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Each DriverPlugins:TrustedSha256 entry must be a 64-character SHA-256 hex string.");
        return hash.ToUpperInvariant();
    }

    private static string RequiredString(string? value, string field, int maxLength)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Length > maxLength)
            throw new InvalidDataException($"Plugin manifest field '{field}' is required and cannot exceed {maxLength} characters.");
        return normalized;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex DriverIdRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProtocolIdRegex();

    [GeneratedRegex("^[0-9]+\\.[0-9]+\\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex SemanticVersionRegex();
/// <summary>
/// 承载驱动插件清单中的协议、版本、入口程序集和兼容性声明。
/// </summary>

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class DriverPluginManifestDocument
    {
        public required string Id { get; init; }
        public required string Version { get; init; }
        public required string Name { get; init; }
        public required string ProtocolId { get; init; }
        public required string LegacyProtocol { get; init; }
        public required string SdkMinVersion { get; init; }
        public required string SdkMaxVersionExclusive { get; init; }
        public required string[] Capabilities { get; init; }
        public required int ConfigurationVersion { get; init; }
        public required JsonElement ConfigurationSchema { get; init; }
        public required string EntryAssembly { get; init; }
        public required string EntryType { get; init; }
        public string? ExecutionMode { get; init; }
    }
}
