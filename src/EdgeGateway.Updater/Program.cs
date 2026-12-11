// 业务说明：本升级代理负责向协调服务领取网关升级任务，验证发布签名后调用受控部署流程并回报结果。
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// 支持由 systemd 或 Windows 计划任务指定独立配置文件，避免把代理凭据写入命令行参数。
if (args is ["--config", var configPath])
    Environment.SetEnvironmentVariable("GatewayUpdater__ConfigPath", configPath);

// 一个网关身份只允许一个升级代理实例运行，避免重复领取任务或并发切换容器。
var options = UpdaterOptions.Load();
using var instanceLock = UpdaterInstanceLock.Acquire(options.GatewayId);
using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

// 使用当前网关专属令牌访问协调服务；部署命令使用独立超时，避免网络请求时限与升级时限混淆。
using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", options.AgentToken);
var agent = new GatewayUpdateAgent(httpClient, options);

Console.WriteLine($"网关更新代理已启动：{options.GatewayId}，轮询间隔 {options.PollIntervalSeconds} 秒。");
// 每轮只领取并执行协调服务分配给本网关的任务；失败时保留代理进程并在下一轮重试。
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
/// <summary>
/// 声明网关版本发布、签名校验与远程升级运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

internal sealed class UpdaterOptions
{
    /// <summary>领取本网关升级任务并回报部署结果的协调中心地址。</summary>
    public required Uri CoordinatorUrl { get; init; }
    /// <summary>中心登记的唯一网关 ID，限制代理只能领取发给本机的任务。</summary>
    public required string GatewayId { get; init; }
    /// <summary>当前网关专属的代理令牌，用于向中心证明设备身份。</summary>
    public required string AgentToken { get; init; }
    /// <summary>按 KeyId 索引的可信发布公钥，代理使用这些密钥验证清单签名。</summary>
    public required IReadOnlyDictionary<string, string> SigningPublicKeys { get; init; }
    /// <summary>允许拉取升级镜像的容器注册表域名白名单。</summary>
    public required HashSet<string> AllowedRegistries { get; init; }
    /// <summary>本机执行镜像备份、切换、健康检查和回滚的部署脚本。</summary>
    public required string DeploymentScriptPath { get; init; }
    /// <summary>代理连续轮询中心任务的间隔。</summary>
    public int PollIntervalSeconds { get; init; }
    /// <summary>单次部署脚本的最长运行时间，超时后按部署失败流程回报。</summary>
    public int CommandTimeoutSeconds { get; init; }

    /// <summary>
    /// 从指定配置来源读取并校验升级代理运行参数。
    /// </summary>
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
/// <summary>
/// 作为独立更新进程轮询网关更新任务，并协调下载、校验与安装流程。
/// </summary>

internal sealed class GatewayUpdateAgent(HttpClient httpClient, UpdaterOptions options)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex ImageReferencePattern = new(
        "^(?<registry>[a-z0-9][a-z0-9.-]*(?::[0-9]+)?)/[a-z0-9][a-z0-9._/-]*@sha256:(?<digest>[a-f0-9]{64})$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// 执行一轮升级任务轮询、下载校验和部署状态上报。
    /// </summary>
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

    internal GatewayUpdateManifestPayload VerifyAndValidate(GatewayUpdateEnvelope envelope)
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
/// <summary>
/// 声明网关版本发布、签名校验与远程升级运行所需的配置项，并集中表达默认值及其业务用途。
/// </summary>

internal sealed class UpdaterFileConfiguration
{
    /// <summary>协调中心任务 API 地址；正式部署使用 HTTPS。</summary>
    public string? CoordinatorUrl { get; set; }
    /// <summary>中心登记的网关身份标识。</summary>
    public string? GatewayId { get; set; }
    /// <summary>该网关专属的代理认证令牌。</summary>
    public string? AgentToken { get; set; }
    /// <summary>兼容单公钥配置时使用的密钥标识。</summary>
    public string? SigningKeyId { get; set; }
    /// <summary>兼容单公钥配置时的 PEM 公钥文件路径。</summary>
    public string? SigningPublicKeyPath { get; set; }
    /// <summary>多个发布密钥映射表，键为清单 KeyId，值为对应公钥文件路径。</summary>
    public Dictionary<string, string>? SigningKeys { get; set; }
    /// <summary>可拉取升级镜像的注册表域名白名单。</summary>
    public string[]? AllowedRegistries { get; set; }
    /// <summary>本机受控部署脚本路径。</summary>
    public string? DeploymentScriptPath { get; set; }
    /// <summary>代理检查中心更新任务的周期秒数。</summary>
    public int? PollIntervalSeconds { get; set; }
    /// <summary>单次部署命令允许执行的最长秒数。</summary>
    public int? CommandTimeoutSeconds { get; set; }
}
/// <summary>
/// 定义网关版本发布、签名校验与远程升级操作的响应数据契约，向调用方呈现稳定且与内部实体解耦的结果。
/// </summary>

internal sealed record ApiResponse<T>(bool Success, string Message, T? Data);
/// <summary>
/// 封装控制面分配给网关的一次更新任务及其目标版本信息。
/// </summary>
internal sealed record GatewayUpdateEnvelope(string ReleaseId, string SignedPayloadBase64, string SignatureBase64, string Status);
/// <summary>
/// 定义参与签名校验的更新清单字段，确保下载内容与发布信息一致。
/// </summary>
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
/// <summary>
/// 定义网关版本发布、签名校验与远程升级操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>
internal sealed record GatewayUpdateStatusRequest(string Status, string? Message);
/// <summary>
/// 承载网关版本发布、签名校验与远程升级操作的结果及状态，使调用方能够区分成功、拒绝和可恢复失败。
/// </summary>
internal sealed record ProcessResult(int ExitCode, string Output);
/// <summary>
/// 通过进程级锁保证同一台网关只运行一个更新代理实例。
/// </summary>

internal static class UpdaterInstanceLock
{
    /// <summary>
    /// 为当前网关获取独占升级代理锁，阻止并发执行部署任务。
    /// </summary>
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
