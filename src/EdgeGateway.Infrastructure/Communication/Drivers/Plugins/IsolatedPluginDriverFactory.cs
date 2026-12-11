// 业务说明：本通信适配模块负责驱动插件的发现、隔离加载与运行的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using EdgeGateway.DriverSdk;
using EdgeGateway.DriverSdk.Models;

namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;
/// <summary>
/// 启动隔离插件工作进程，并把远程驱动能力包装成宿主可用的驱动会话。
/// </summary>

internal sealed class IsolatedPluginDriverFactory(
    string driverId,
    DriverCapabilities capabilities,
    string pluginDirectory,
    string directorySha256,
    string entryAssembly,
    string entryType) : IDriverFactory
{
    public string DriverId => driverId;

    public async ValueTask<IDriverSession> CreateSessionAsync(
        DriverConnectionContext connection,
        CancellationToken cancellationToken = default)
    {
        var client = await PluginWorkerClient.StartAsync(
            pluginDirectory, directorySha256, entryAssembly, entryType, driverId, connection, cancellationToken)
            .ConfigureAwait(false);

        return IsolatedDriverSession.Create(client, capabilities);
    }
}
/// <summary>
/// 通过标准输入输出协议向隔离插件工作进程发送请求并接收响应。
/// </summary>

internal sealed class PluginWorkerClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _input;
    private readonly ConcurrentDictionary<string, Channel<PluginWorkerResponse>> _pending = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Task _readTask;
    private readonly Task _stderrTask;
    private readonly StringBuilder _stderrTail = new();
    private int _disposed;

    private PluginWorkerClient(Process process)
    {
        _process = process;
        _input = process.StandardInput;
        _readTask = ReadResponsesAsync();
        _stderrTask = DrainStderrAsync();
    }

    public static async Task<PluginWorkerClient> StartAsync(
        string pluginDirectory,
        string directorySha256,
        string entryAssembly,
        string entryType,
        string driverId,
        DriverConnectionContext connection,
        CancellationToken cancellationToken)
    {
        var startInfo = CreateStartInfo(pluginDirectory, directorySha256, entryAssembly, entryType, driverId);
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException($"Unable to start isolated driver worker for '{driverId}'.");

        var client = new PluginWorkerClient(process);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await client.InvokeAsync<bool>("create", connection, timeout.Token).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.TerminateAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<TResponse> InvokeAsync<TResponse>(string operation, object? payload, CancellationToken cancellationToken) =>
        InvokeAsync<object?, TResponse>(operation, payload, cancellationToken);

    public bool IsAlive
    {
        get
        {
            try { return !_process.HasExited; }
            catch (InvalidOperationException) { return false; }
        }
    }

    public async Task<TResponse> InvokeAsync<TRequest, TResponse>(
        string operation,
        TRequest payload,
        CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<PluginWorkerResponse>();
        if (!_pending.TryAdd(id, channel))
            throw new InvalidOperationException("Could not register plugin worker request.");

        using var cancellationRegistration = cancellationToken.Register(() => _ = SendCancelAsync(id));

        try
        {
            await SendAsync(PluginWorkerJson.CreateRequest(id, operation, payload), cancellationToken).ConfigureAwait(false);
            var response = await channel.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (response.Kind == "error")
                throw new InvalidOperationException(response.Error ?? "Isolated driver worker failed.");
            if (response.Kind != "success")
                throw new InvalidDataException($"Unexpected plugin worker response kind '{response.Kind}'.");
            return PluginWorkerJson.ReadPayload<TResponse>(response.Payload);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async IAsyncEnumerable<T> StreamAsync<TRequest, T>(
        string operation,
        TRequest payload,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        var channel = Channel.CreateUnbounded<PluginWorkerResponse>();
        if (!_pending.TryAdd(id, channel))
            throw new InvalidOperationException("Could not register plugin worker stream.");

        using var cancellationRegistration = cancellationToken.Register(() =>
        {
            _ = SendCancelAsync(id);
        });

        try
        {
            await SendAsync(PluginWorkerJson.CreateRequest(id, operation, payload), cancellationToken).ConfigureAwait(false);
            await foreach (var response in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (response.Kind == "item")
                {
                    var item = PluginWorkerJson.ReadPayload<T>(response.Payload);
                    yield return item;
                    await SendAcknowledgementAsync(id).ConfigureAwait(false);
                    continue;
                }
                if (response.Kind == "complete")
                    yield break;
                if (response.Kind == "error")
                    throw new InvalidOperationException(response.Error ?? "Isolated driver worker stream failed.");

                throw new InvalidDataException($"Unexpected plugin worker stream response kind '{response.Kind}'.");
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
            if (cancellationToken.IsCancellationRequested)
                await SendCancelAsync(id).ConfigureAwait(false);
        }
    }

    private static ProcessStartInfo CreateStartInfo(
        string pluginDirectory, string hash, string entryAssembly, string entryType, string driverId)
    {
        var processPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Unable to determine the current executable for isolated driver workers.");
        var entryAssemblyPath = System.Reflection.Assembly.GetEntryAssembly()?.Location;
        var isDotnetHost = string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase);
        if (isDotnetHost && string.IsNullOrWhiteSpace(entryAssemblyPath))
            throw new InvalidOperationException("Unable to determine the Web API assembly path for the isolated driver worker.");

        var startInfo = new ProcessStartInfo
        {
            FileName = processPath,
            WorkingDirectory = Environment.CurrentDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };
        if (isDotnetHost)
            startInfo.ArgumentList.Add(entryAssemblyPath!);
        startInfo.ArgumentList.Add("--driver-plugin-worker");
        startInfo.ArgumentList.Add(pluginDirectory);
        startInfo.ArgumentList.Add(hash);
        startInfo.ArgumentList.Add(entryAssembly);
        startInfo.ArgumentList.Add(entryType);
        startInfo.ArgumentList.Add(driverId);
        return startInfo;
    }

    private async Task SendAsync(PluginWorkerRequest request, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(request, PluginWorkerJson.Options);
            await _input.WriteLineAsync(json.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            throw new IOException($"Isolated driver worker is unavailable. {GetStderrTail()}", exception);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task SendCancelAsync(string requestId)
    {
        try
        {
            await SendAsync(PluginWorkerJson.CreateRequest(Guid.NewGuid().ToString("N"), "cancel", new { requestId }), CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException) { }
    }

    private Task SendAcknowledgementAsync(string subscriptionId) => SendAsync(
        PluginWorkerJson.CreateRequest(Guid.NewGuid().ToString("N"), "ack", new { subscriptionId }), CancellationToken.None);

    private async Task ReadResponsesAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                PluginWorkerResponse? response;
                try
                {
                    response = JsonSerializer.Deserialize<PluginWorkerResponse>(line, PluginWorkerJson.Options);
                }
                catch (JsonException exception)
                {
                    throw new InvalidDataException("Isolated driver worker wrote an invalid protocol response.", exception);
                }

                if (response is not null && _pending.TryGetValue(response.Id, out var channel))
                    await channel.Writer.WriteAsync(response).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
            foreach (var channel in _pending.Values)
                channel.Writer.TryWrite(new PluginWorkerResponse("", "error", Error: exception.Message));
        }
        finally
        {
            var message = $"Isolated driver worker exited with code {SafeExitCode()}. {GetStderrTail()}";
            foreach (var channel in _pending.Values)
                channel.Writer.TryWrite(new PluginWorkerResponse("", "error", Error: message));
        }
    }

    private async Task DrainStderrAsync()
    {
        while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            lock (_stderrTail)
            {
                _stderrTail.AppendLine(line);
                if (_stderrTail.Length > 4096)
                    _stderrTail.Remove(0, _stderrTail.Length - 4096);
            }
        }
    }

    private int SafeExitCode()
    {
        try { return _process.HasExited ? _process.ExitCode : -1; }
        catch (InvalidOperationException) { return -1; }
    }

    private string GetStderrTail()
    {
        lock (_stderrTail)
            return _stderrTail.ToString().Trim();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (!_process.HasExited)
        {
            try { await InvokeAsync<bool>("shutdown", new { }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch { }
        }
        await TerminateAsync().ConfigureAwait(false);
    }

    private async Task TerminateAsync()
    {
        try
        {
            if (!_process.HasExited)
                await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
        }
        catch (InvalidOperationException) { }

        try { await _readTask.ConfigureAwait(false); } catch { }
        try { await _stderrTask.ConfigureAwait(false); } catch { }
        _process.Dispose();
        _input.Dispose();
        _writeLock.Dispose();
    }
}
/// <summary>
/// 封装隔离插件会话共用的工作进程通信、连接状态和资源释放逻辑。
/// </summary>

internal abstract class IsolatedDriverSessionBase(PluginWorkerClient client) : IDriverSession
{
    protected PluginWorkerClient Client { get; } = client;
    private int _connected;

    public bool IsConnected => Volatile.Read(ref _connected) == 1 && Client.IsAlive;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await Client.InvokeAsync<bool>("connect", new { }, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _connected, 1);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
            return;
        await Client.InvokeAsync<bool>("disconnect", new { }, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _connected, 0);
    }

    public ValueTask DisposeAsync() => Client.DisposeAsync();
}
/// <summary>
/// 为隔离驱动会话提供远程轮询读取能力。
/// </summary>

internal interface IIsolatedPolling : IPollingReader { }
/// <summary>
/// 为隔离驱动会话提供远程订阅采集能力。
/// </summary>
internal interface IIsolatedSubscription : ISubscriptionReader { }
/// <summary>
/// 为隔离驱动会话提供远程点位写入能力。
/// </summary>
internal interface IIsolatedWriter : IDataPointWriter { }
/// <summary>
/// 组合隔离驱动的浏览、轮询、订阅和写入能力，供驱动注册表统一管理。
/// </summary>

internal static class IsolatedDriverSession
{
    public static IDriverSession Create(PluginWorkerClient client, DriverCapabilities capabilities)
    {
        var polling = capabilities.HasFlag(DriverCapabilities.Polling);
        var subscription = capabilities.HasFlag(DriverCapabilities.Subscription);
        var writer = capabilities.HasFlag(DriverCapabilities.Write);

        return (polling, subscription, writer) switch
        {
            (true, false, false) => new IsolatedPollingSession(client),
            (false, true, false) => new IsolatedSubscriptionSession(client),
            (false, false, true) => new IsolatedWriterSession(client),
            (true, true, false) => new IsolatedPollingSubscriptionSession(client),
            (true, false, true) => new IsolatedPollingWriterSession(client),
            (false, true, true) => new IsolatedSubscriptionWriterSession(client),
            (true, true, true) => new IsolatedPollingSubscriptionWriterSession(client),
            _ => new IsolatedDriverSessionOnly(client)
        };
    }
}
/// <summary>
/// 包装仅实现基础会话接口的隔离插件驱动。
/// </summary>

internal sealed class IsolatedDriverSessionOnly(PluginWorkerClient client) : IsolatedDriverSessionBase(client) { }
/// <summary>
/// 包装支持轮询采集的隔离插件驱动会话。
/// </summary>

internal sealed class IsolatedPollingSession(PluginWorkerClient client) : IsolatedDriverSessionBase(client), IIsolatedPolling
{
    public Task<DriverReadResult> ReadAsync(IReadOnlyList<DriverDataPoint> points, CancellationToken cancellationToken = default) =>
        Client.InvokeAsync<IReadOnlyList<DriverDataPoint>, DriverReadResult>("read", points, cancellationToken);
}
/// <summary>
/// 包装支持订阅采集的隔离插件驱动会话。
/// </summary>

internal sealed class IsolatedSubscriptionSession(PluginWorkerClient client) : IsolatedDriverSessionBase(client), IIsolatedSubscription
{
    public IAsyncEnumerable<DriverPointValue> ReadUpdatesAsync(IReadOnlyList<DriverDataPoint> points, CancellationToken cancellationToken = default) =>
        Client.StreamAsync<IReadOnlyList<DriverDataPoint>, DriverPointValue>("read-updates", points, cancellationToken);
}
/// <summary>
/// 包装支持点位写入的隔离插件驱动会话。
/// </summary>

internal sealed class IsolatedWriterSession(PluginWorkerClient client) : IsolatedDriverSessionBase(client), IIsolatedWriter
{
    public Task<DriverWriteResult> WriteAsync(DriverDataPoint point, object? targetValue, CancellationToken cancellationToken = default) =>
        Client.InvokeAsync<WriteRequest, DriverWriteResult>("write", new WriteRequest(point, targetValue), cancellationToken);
}
/// <summary>
/// 包装同时支持轮询和订阅采集的隔离插件驱动会话。
/// </summary>

internal sealed class IsolatedPollingSubscriptionSession(PluginWorkerClient client) : IsolatedDriverSessionBase(client), IIsolatedPolling, IIsolatedSubscription
{
    public Task<DriverReadResult> ReadAsync(IReadOnlyList<DriverDataPoint> points, CancellationToken cancellationToken = default) =>
        Client.InvokeAsync<IReadOnlyList<DriverDataPoint>, DriverReadResult>("read", points, cancellationToken);
    public IAsyncEnumerable<DriverPointValue> ReadUpdatesAsync(IReadOnlyList<DriverDataPoint> points, CancellationToken cancellationToken = default) =>
        Client.StreamAsync<IReadOnlyList<DriverDataPoint>, DriverPointValue>("read-updates", points, cancellationToken);
}
/// <summary>
/// 包装同时支持轮询采集和点位写入的隔离插件驱动会话。
/// </summary>

internal sealed class IsolatedPollingWriterSession(PluginWorkerClient client) : IsolatedDriverSessionBase(client), IIsolatedPolling, IIsolatedWriter
{
    public Task<DriverReadResult> ReadAsync(IReadOnlyList<DriverDataPoint> points, CancellationToken cancellationToken = default) =>
        Client.InvokeAsync<IReadOnlyList<DriverDataPoint>, DriverReadResult>("read", points, cancellationToken);
    public Task<DriverWriteResult> WriteAsync(DriverDataPoint point, object? targetValue, CancellationToken cancellationToken = default) =>
        Client.InvokeAsync<WriteRequest, DriverWriteResult>("write", new WriteRequest(point, targetValue), cancellationToken);
}
/// <summary>
/// 包装同时支持订阅采集和点位写入的隔离插件驱动会话。
/// </summary>

internal sealed class IsolatedSubscriptionWriterSession(PluginWorkerClient client) : IsolatedDriverSessionBase(client), IIsolatedSubscription, IIsolatedWriter
{
    public IAsyncEnumerable<DriverPointValue> ReadUpdatesAsync(IReadOnlyList<DriverDataPoint> points, CancellationToken cancellationToken = default) =>
        Client.StreamAsync<IReadOnlyList<DriverDataPoint>, DriverPointValue>("read-updates", points, cancellationToken);
    public Task<DriverWriteResult> WriteAsync(DriverDataPoint point, object? targetValue, CancellationToken cancellationToken = default) =>
        Client.InvokeAsync<WriteRequest, DriverWriteResult>("write", new WriteRequest(point, targetValue), cancellationToken);
}
/// <summary>
/// 包装支持轮询、订阅和写入的完整隔离插件驱动会话。
/// </summary>

internal sealed class IsolatedPollingSubscriptionWriterSession(PluginWorkerClient client) : IsolatedDriverSessionBase(client), IIsolatedPolling, IIsolatedSubscription, IIsolatedWriter
{
    public Task<DriverReadResult> ReadAsync(IReadOnlyList<DriverDataPoint> points, CancellationToken cancellationToken = default) =>
        Client.InvokeAsync<IReadOnlyList<DriverDataPoint>, DriverReadResult>("read", points, cancellationToken);
    public IAsyncEnumerable<DriverPointValue> ReadUpdatesAsync(IReadOnlyList<DriverDataPoint> points, CancellationToken cancellationToken = default) =>
        Client.StreamAsync<IReadOnlyList<DriverDataPoint>, DriverPointValue>("read-updates", points, cancellationToken);
    public Task<DriverWriteResult> WriteAsync(DriverDataPoint point, object? targetValue, CancellationToken cancellationToken = default) =>
        Client.InvokeAsync<WriteRequest, DriverWriteResult>("write", new WriteRequest(point, targetValue), cancellationToken);
}
/// <summary>
/// 定义驱动插件的发现、隔离加载与运行操作的请求数据契约，承载业务所需输入并作为接口校验边界。
/// </summary>

internal sealed record WriteRequest(DriverDataPoint Point, object? TargetValue);
