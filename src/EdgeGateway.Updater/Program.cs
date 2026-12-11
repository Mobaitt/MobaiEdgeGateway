using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args is ["--config", var configPath])
    Environment.SetEnvironmentVariable("GatewayUpdater__ConfigPath", configPath);

var options = UpdaterOptions.Load();
using var instanceLock = UpdaterInstanceLock.Acquire(options.GatewayId);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.AgentToken);
var agent = new GatewayUpdateAgent(httpClient, options);

Console.WriteLine($"网关更新代理已启动：{options.GatewayId}，轮询间隔 {options.PollIntervalSeconds} 秒。");
while (!cancellation.IsCancellationRequested)
{
    try
    {
        await agent.RunOnceAsync(cancellation.Token);
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        break;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"更新轮询失败：{exception.Message}");
    }

    try
    {
        await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds), cancellation.Token);
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        break;
    }
}

Console.WriteLine("网关更新代理已停止。");

internal sealed class UpdaterOptions
{
    public required Uri CoordinatorUrl { get; init; }
    public required string GatewayId { get; init; }
    public required string AgentToken { get; init; }
    public required IReadOnlyDictionary<string, string> SigningPublicKeys { get; init; }
    public required HashSet<string> AllowedRegistries { get; init; }
    public required string DeploymentScriptPath { get; init; }
    public int PollIntervalSeconds { get; init; }
    public int CommandTimeoutSeconds { get; init; }

    public static UpdaterOptions Load()
    {
        var configPath = Environment.GetEnvironmentVariable("GatewayUpdater__ConfigPath");
        var fileConfig = string.IsNullOrWhiteSpace(configPath)
            ? new UpdaterFileConfiguration()
            : JsonSerializer.Deserialize<UpdaterFileConfiguration>(File.ReadAllText(configPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))
              ?? throw new InvalidOperationException("The updater JSON configuration is empty.");
        string Read(string environmentName, string? fileValue = null) =>
            Environment.GetEnvironmentVariable(environmentName) is { Length: > 0 } value ? value.Trim() : fileValue?.Trim() ?? string.Empty;
        string Required(string environmentName, string? fileValue = null) =>
            Read(environmentName, fileValue) is { Length: > 0 } value
                ? value
                : throw new InvalidOperationException($"Required updater setting {environmentName} is not configured.");

        var coordinatorValue = Required("GatewayUpdater__CoordinatorUrl", fileConfig.CoordinatorUrl);
        if (!Uri.TryCreate(coordinatorValue, UriKind.Absolute, out var coordinatorUrl) ||
            coordinatorUrl.Scheme is not ("https" or "http") ||
            !string.IsNullOrEmpty(coordinatorUrl.Query) || !string.IsNullOrEmpty(coordinatorUrl.Fragment) ||
            (coordinatorUrl.Scheme == "http" && !IsLoopback(coordinatorUrl.Host)))
        {
            throw new InvalidOperationException("GatewayUpdater__CoordinatorUrl must use HTTPS; HTTP is only allowed for loopback development.");
        }

        var gatewayId = Required("GatewayUpdater__GatewayId", fileConfig.GatewayId);
        if (gatewayId.Length > 128 || gatewayId.Any(char.IsControl))
            throw new InvalidOperationException("GatewayUpdater__GatewayId is invalid.");

        var agentToken = Required("GatewayUpdater__AgentToken", fileConfig.AgentToken);
        if (agentToken.Length < 32)
            throw new InvalidOperationException("GatewayUpdater__AgentToken must be at least 32 characters.");

        var signingKeyPaths = fileConfig.SigningKeys is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(fileConfig.SigningKeys, StringComparer.Ordinal);
        var signingKeyPrefix = "GatewayUpdater__SigningKeys__";
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && key.StartsWith(signingKeyPrefix, StringComparison.Ordinal) && entry.Value is string value)
                signingKeyPaths[key[signingKeyPrefix.Length..]] = value.Trim();
        }
        if (signingKeyPaths.Count == 0 &&
            !string.IsNullOrWhiteSpace(fileConfig.SigningKeyId) &&
            !string.IsNullOrWhiteSpace(fileConfig.SigningPublicKeyPath))
            signingKeyPaths[fileConfig.SigningKeyId] = fileConfig.SigningPublicKeyPath;

        if (signingKeyPaths.Count == 0)
            throw new InvalidOperationException("Configure at least one GatewayUpdater signingKeys public key.");

        var signingPublicKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (keyId, configuredPath) in signingKeyPaths)
        {
            if (string.IsNullOrWhiteSpace(keyId) || keyId.Length > 64 ||
                keyId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
                throw new InvalidOperationException("Signing key IDs must contain 1-64 ASCII letters, digits, dots, underscores, or hyphens.");

            var publicKeyPem = File.ReadAllText(ResolveConfiguredPath(configuredPath, configPath));
            using var rsa = RSA.Create();
            rsa.ImportFromPem(publicKeyPem);
            if (rsa.KeySize < 3072)
                throw new InvalidOperationException($"The update signing public key '{keyId}' must be at least 3072 bits.");
            signingPublicKeys[keyId] = publicKeyPem;
        }

        var allowedRegistries = Read("GatewayUpdater__AllowedRegistries") is { Length: > 0 } registryValue
            ? registryValue
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
            : (fileConfig.AllowedRegistries ?? [])
                .Where(registry => !string.IsNullOrWhiteSpace(registry))
                .Select(registry => registry.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowedRegistries.Count == 0 || allowedRegistries.Any(registry => registry.Contains('/') || registry.Contains('@')))
            throw new InvalidOperationException("GatewayUpdater__AllowedRegistries must contain one or more registry host names, separated by commas.");

        var scriptPath = ResolveConfiguredPath(Required("GatewayUpdater__DeploymentScriptPath", fileConfig.DeploymentScriptPath), configPath);
        if (!File.Exists(scriptPath))
            throw new FileNotFoundException("The configured deployment script does not exist.", scriptPath);

        return new UpdaterOptions
        {
            CoordinatorUrl = coordinatorUrl,
            GatewayId = gatewayId,
            AgentToken = agentToken,
            SigningPublicKeys = signingPublicKeys,
            AllowedRegistries = allowedRegistries,
            DeploymentScriptPath = scriptPath,
            PollIntervalSeconds = ReadBoundedInt("GatewayUpdater__PollIntervalSeconds", fileConfig.PollIntervalSeconds ?? 30, 5, 3600),
            CommandTimeoutSeconds = ReadBoundedInt("GatewayUpdater__CommandTimeoutSeconds", fileConfig.CommandTimeoutSeconds ?? 1800, 60, 7200)
        };
    }

    private static int ReadBoundedInt(string name, int fileValue, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            return fileValue;
        if (!int.TryParse(value, out var parsed) || parsed < minimum || parsed > maximum)
            throw new InvalidOperationException($"{name} must be between {minimum} and {maximum}.");
        return parsed;
    }

    private static bool IsLoopback(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        System.Net.IPAddress.TryParse(host, out var address) && System.Net.IPAddress.IsLoopback(address);

    private static string ResolveConfiguredPath(string value, string? configPath) =>
        Path.GetFullPath(value, string.IsNullOrWhiteSpace(configPath) ? Environment.CurrentDirectory : Path.GetDirectoryName(Path.GetFullPath(configPath))!);
}

internal sealed class GatewayUpdateAgent(HttpClient httpClient, UpdaterOptions options)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex ImageReferencePattern = new(
        "^(?<registry>[a-z0-9][a-z0-9.-]*(?::[0-9]+)?)/[a-z0-9][a-z0-9._/-]*@sha256:(?<digest>[a-f0-9]{64})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var endpoint = new Uri(options.CoordinatorUrl.ToString().TrimEnd('/') + "/" + Uri.EscapeDataString(options.GatewayId));
        using var response = await httpClient.GetAsync(endpoint, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
            return;
        response.EnsureSuccessStatusCode();

        var apiResponse = await response.Content.ReadFromJsonAsync<ApiResponse<GatewayUpdateEnvelope>>(JsonOptions, cancellationToken);
        if (apiResponse is not { Success: true, Data: not null })
            throw new InvalidOperationException(apiResponse?.Message ?? "Coordinator returned an invalid update response.");

        await ApplyAssignmentAsync(apiResponse.Data, cancellationToken);
    }

    private async Task ApplyAssignmentAsync(GatewayUpdateEnvelope envelope, CancellationToken cancellationToken)
    {
        GatewayUpdateManifestPayload manifest;
        try
        {
            manifest = VerifyAndValidate(envelope);
        }
        catch (Exception exception)
        {
            if (Regex.IsMatch(envelope.ReleaseId, "^[a-f0-9]{32}$", RegexOptions.CultureInvariant))
            {
                try
                {
                    await ReportStatusAsync(envelope.ReleaseId, "Failed", Truncate(exception.Message), cancellationToken);
                }
                catch (Exception reportException)
                {
                    Console.Error.WriteLine($"无法上报无效更新清单：{reportException.Message}");
                }
            }

            throw;
        }
        var status = envelope.Status;
        if (status == "Pending")
        {
            await ReportStatusAsync(manifest.ReleaseId, "Downloading", null, cancellationToken);
            status = "Downloading";
        }

        Console.WriteLine($"处理更新 {manifest.Version}（{manifest.ReleaseId}），当前状态：{status}。");
        await RunCommandAsync("docker", ["pull", manifest.ImageReference], cancellationToken);

        if (status == "Downloading")
        {
            await ReportStatusAsync(manifest.ReleaseId, "Verifying", null, cancellationToken);
            status = "Verifying";
        }

        await VerifyPulledDigestAsync(manifest.ImageReference, cancellationToken);
        if (status is "Verifying" or "Downloading")
        {
            await ReportStatusAsync(manifest.ReleaseId, "Applying", null, cancellationToken);
            status = "Applying";
        }
        else if (status != "Applying")
        {
            throw new InvalidOperationException($"Unsupported update assignment state '{status}'.");
        }

        var deployment = await RunDeploymentAsync(manifest.ImageReference, cancellationToken);
        if (deployment.ExitCode == 0 && deployment.Output.Contains("REMOTE_UPDATE_RESULT=applied", StringComparison.Ordinal))
        {
            await ReportStatusAsync(manifest.ReleaseId, "Applied", null, cancellationToken);
            Console.WriteLine($"更新 {manifest.Version} 已通过就绪检查。");
            return;
        }

        if (deployment.Output.Contains("REMOTE_UPDATE_RESULT=rolled-back", StringComparison.Ordinal))
        {
            await ReportStatusAsync(manifest.ReleaseId, "RolledBack", Truncate(deployment.Output), cancellationToken);
            Console.Error.WriteLine($"更新 {manifest.Version} 未通过就绪检查，旧版本已恢复。");
            return;
        }

        var error = Truncate(deployment.Output);
        await ReportStatusAsync(manifest.ReleaseId, "Failed", error, cancellationToken);
        throw new InvalidOperationException($"Deployment failed (exit {deployment.ExitCode}): {error}");
    }

    private GatewayUpdateManifestPayload VerifyAndValidate(GatewayUpdateEnvelope envelope)
    {
        if (envelope.Status is not ("Pending" or "Downloading" or "Verifying" or "Applying"))
            throw new InvalidOperationException($"Coordinator returned a non-actionable update state '{envelope.Status}'.");

        byte[] payloadBytes;
        byte[] signatureBytes;
        try
        {
            payloadBytes = Convert.FromBase64String(envelope.SignedPayloadBase64);
            signatureBytes = Convert.FromBase64String(envelope.SignatureBase64);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException("The signed update envelope contains invalid Base64.", exception);
        }

        if (payloadBytes.Length is 0 or > 16_384)
            throw new InvalidOperationException("The signed update payload size is invalid.");

        var manifest = JsonSerializer.Deserialize<GatewayUpdateManifestPayload>(payloadBytes, JsonOptions)
            ?? throw new InvalidOperationException("The signed update payload is empty.");
        if (manifest.KeyId is null || !options.SigningPublicKeys.TryGetValue(manifest.KeyId, out var publicKeyPem))
            throw new InvalidOperationException($"The update signing key ID '{manifest.KeyId}' is not trusted on this gateway.");

        using (var rsa = RSA.Create())
        {
            rsa.ImportFromPem(publicKeyPem);
            if (!rsa.VerifyData(payloadBytes, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw new InvalidOperationException("The update manifest signature is invalid.");
        }

        if (manifest.SchemaVersion != "1" || manifest.GatewayId != options.GatewayId || manifest.ReleaseId != envelope.ReleaseId)
            throw new InvalidOperationException("The signed update manifest targets a different gateway or release.");
        if (!Regex.IsMatch(manifest.ReleaseId, "^[a-f0-9]{32}$", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(manifest.Version, "^[A-Za-z0-9][A-Za-z0-9.+_-]{0,63}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException("The signed update manifest has an invalid release ID or version.");

        var match = ImageReferencePattern.Match(manifest.ImageReference);
        if (!match.Success || !string.Equals(manifest.Digest, "sha256:" + match.Groups["digest"].Value, StringComparison.Ordinal))
            throw new InvalidOperationException("The signed update image reference or digest is invalid.");
        if (!options.AllowedRegistries.Contains(match.Groups["registry"].Value))
            throw new InvalidOperationException("The signed update references a registry that is not allow-listed on this gateway.");
        if (manifest.IssuedAtUtc > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new InvalidOperationException("The signed update manifest was issued too far in the future.");

        return manifest;
    }

    private async Task VerifyPulledDigestAsync(string imageReference, CancellationToken cancellationToken)
    {
        var result = await RunCommandAsync(
            "docker",
            ["image", "inspect", "--format", "{{json .RepoDigests}}", imageReference],
            cancellationToken);
        var repositoryDigests = JsonSerializer.Deserialize<string[]>(result.Output.Trim(), JsonOptions) ?? [];
        if (!repositoryDigests.Contains(imageReference, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Pulled image digest does not match the signed release reference.");
    }

    private async Task<ProcessResult> RunDeploymentAsync(string imageReference, CancellationToken cancellationToken)
    {
        var startInfo = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Environment.GetEnvironmentVariable("GatewayUpdater__PowerShellPath") ?? "powershell.exe")
            : new ProcessStartInfo("bash");
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.CreateNoWindow = true;

        if (OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(options.DeploymentScriptPath);
            startInfo.ArgumentList.Add("-Image");
            startInfo.ArgumentList.Add(imageReference);
        }
        else
        {
            startInfo.ArgumentList.Add(options.DeploymentScriptPath);
            startInfo.ArgumentList.Add("--image");
            startInfo.ArgumentList.Add(imageReference);
        }

        return await RunProcessAsync(startInfo, cancellationToken);
    }

    private async Task<ProcessResult> RunCommandAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        var result = await RunProcessAsync(startInfo, cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"{fileName} command failed (exit {result.ExitCode}): {Truncate(result.Output)}");
        return result;
    }

    private async Task<ProcessResult> RunProcessAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException($"Could not start process '{startInfo.FileName}'.");

        var standardOutput = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var standardError = process.StandardError.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.CommandTimeoutSeconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            if (cancellationToken.IsCancellationRequested)
                throw;
            throw new TimeoutException($"Process '{startInfo.FileName}' exceeded the {options.CommandTimeoutSeconds}-second timeout.");
        }

        return new ProcessResult(process.ExitCode, (await standardOutput) + Environment.NewLine + (await standardError));
    }

    private async Task ReportStatusAsync(string releaseId, string status, string? message, CancellationToken cancellationToken)
    {
        var endpoint = new Uri(options.CoordinatorUrl.ToString().TrimEnd('/') + "/" +
                               Uri.EscapeDataString(options.GatewayId) + "/" + releaseId + "/status");
        using var response = await httpClient.PostAsJsonAsync(endpoint, new GatewayUpdateStatusRequest(status, message), JsonOptions, cancellationToken);
        var apiResponse = await response.Content.ReadFromJsonAsync<ApiResponse<object>>(JsonOptions, cancellationToken);
        if (!response.IsSuccessStatusCode || apiResponse is not { Success: true })
            throw new InvalidOperationException(apiResponse?.Message ?? $"Coordinator rejected update status '{status}' ({(int)response.StatusCode}).");
    }

    private static string Truncate(string value) =>
        value.Length <= 500 ? value.Trim() : value[..500].Trim();
}

internal sealed class UpdaterFileConfiguration
{
    public string? CoordinatorUrl { get; set; }
    public string? GatewayId { get; set; }
    public string? AgentToken { get; set; }
    public string? SigningKeyId { get; set; }
    public string? SigningPublicKeyPath { get; set; }
    public Dictionary<string, string>? SigningKeys { get; set; }
    public string[]? AllowedRegistries { get; set; }
    public string? DeploymentScriptPath { get; set; }
    public int? PollIntervalSeconds { get; set; }
    public int? CommandTimeoutSeconds { get; set; }
}

internal sealed record ApiResponse<T>(bool Success, string Message, T? Data);
internal sealed record GatewayUpdateEnvelope(string ReleaseId, string SignedPayloadBase64, string SignatureBase64, string Status);
internal sealed record GatewayUpdateManifestPayload(
    string SchemaVersion,
    string KeyId,
    string GatewayId,
    string ReleaseId,
    string Version,
    string ImageReference,
    string Digest,
    DateTimeOffset IssuedAtUtc,
    string ReleaseNotes);
internal sealed record GatewayUpdateStatusRequest(string Status, string? Message);
internal sealed record ProcessResult(int ExitCode, string Output);

internal static class UpdaterInstanceLock
{
    public static FileStream Acquire(string gatewayId)
    {
        var gatewayHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(gatewayId)));
        var path = Path.Combine(Path.GetTempPath(), $"mobai-edge-gateway-updater-{gatewayHash}.lock");
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException exception)
        {
            throw new InvalidOperationException("Another update agent is already running for this gateway ID.", exception);
        }
    }
}
