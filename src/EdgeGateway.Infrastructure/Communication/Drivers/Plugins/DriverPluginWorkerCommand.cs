// 业务说明：本通信适配模块负责驱动插件的发现、隔离加载与运行的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EdgeGateway.DriverSdk;
using EdgeGateway.DriverSdk.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;

/// <summary>负责驱动插件发现、隔离加载和运行相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Entry point for the isolated plugin worker process. Standard output is reserved for its JSON-lines protocol.</summary>
public static class DriverPluginWorkerCommand
{
    public static async Task<int> ExecuteAsync(string[] args)
    {
        if (args.Length != 6)
        {
            Console.Error.WriteLine("Usage: --driver-plugin-worker <plugin-directory> <directory-sha256> <entry-assembly> <entry-type> <driver-id>");
            return 2;
        }

        try
        {
            return await RunAsync(args[1], args[2], args[3], args[4], args[5]).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Driver plugin worker failed: {exception.GetType().Name}: {exception.Message}");
            return 1;
        }
    }

    private static async Task<int> RunAsync(
        string pluginDirectory,
        string expectedHash,
        string entryAssembly,
        string entryTypeName,
        string expectedDriverId)
    {
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        Console.SetOut(Console.Error);

        var directory = Path.GetFullPath(pluginDirectory);
        var actualHash = DriverPluginPackageHasher.ComputeSha256(directory);
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(actualHash), Convert.FromHexString(expectedHash)))
            throw new InvalidDataException("Plugin directory hash changed after gateway startup; worker refused to load it.");

        var assemblyPath = Path.Combine(directory, entryAssembly);
        var loadContext = new DriverPluginLoadContext(assemblyPath);
        var assembly = loadContext.LoadFromAssemblyPath(Path.GetFullPath(assemblyPath));
        var factoryType = assembly.GetType(entryTypeName, throwOnError: false, ignoreCase: false)
                         ?? throw new InvalidDataException($"Plugin entry type '{entryTypeName}' was not found.");
        if (!factoryType.IsClass || !factoryType.IsPublic || factoryType.IsAbstract || factoryType.ContainsGenericParameters ||
            !typeof(IDriverFactory).IsAssignableFrom(factoryType))
            throw new InvalidDataException("Plugin entry type must be a public, concrete IDriverFactory implementation.");

        using var services = new ServiceCollection().AddLogging(logging => logging.AddConsole()).BuildServiceProvider();
        var factory = (IDriverFactory)ActivatorUtilities.CreateInstance(services, factoryType);
        if (!string.Equals(factory.DriverId, expectedDriverId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Plugin factory driver ID '{factory.DriverId}' does not match manifest ID '{expectedDriverId}'.");

        await using var worker = new WorkerSession(factory, stdout);
        return await worker.RunAsync(Console.In).ConfigureAwait(false);
    }
/// <summary>
/// 维护与隔离插件工作进程的会话生命周期及其请求通信通道。
/// </summary>

    private sealed class WorkerSession(IDriverFactory factory, StreamWriter output) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _outputLock = new(1, 1);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _subscriptions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _subscriptionAcks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _subscriptionCompletions = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _requests = new(StringComparer.Ordinal);
        private readonly List<Task> _backgroundTasks = [];
        private IDriverSession? _session;

        public async Task<int> RunAsync(TextReader input)
        {
            var serialRequests = Task.CompletedTask;
            try
            {
                while (await input.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    PluginWorkerRequest? request;
                    try
                    {
                        request = JsonSerializer.Deserialize<PluginWorkerRequest>(line, PluginWorkerJson.Options);
                    }
                    catch (JsonException exception)
                    {
                        throw new InvalidDataException("Gateway sent an invalid worker request.", exception);
                    }

                    if (request is null)
                        throw new InvalidDataException("Gateway sent an empty worker request.");

                    if (request.Operation == "cancel")
                    {
                        if (request.Payload.TryGetProperty("requestId", out var requestId))
                        {
                            var targetId = requestId.GetString() ?? "";
                            if (_subscriptions.TryGetValue(targetId, out var subscription))
                                CancelNoThrow(subscription);
                            if (_requests.TryGetValue(targetId, out var pendingRequest))
                                CancelNoThrow(pendingRequest);
                        }
                        continue;
                    }

                    if (request.Operation == "ack")
                    {
                        if (request.Payload.TryGetProperty("subscriptionId", out var subscriptionId) &&
                            _subscriptionAcks.TryGetValue(subscriptionId.GetString() ?? "", out var acknowledgement))
                        {
                            try
                            {
                                if (acknowledgement.CurrentCount == 0)
                                    acknowledgement.Release();
                            }
                            catch (ObjectDisposedException) { }
                        }
                        continue;
                    }

                    if (request.Operation == "read-updates")
                    {
                        await StartSubscriptionAsync(request).ConfigureAwait(false);
                        continue;
                    }

                    if (request.Operation == "shutdown")
                    {
                        await serialRequests.ConfigureAwait(false);
                        foreach (var subscription in _subscriptions.Values)
                            CancelNoThrow(subscription);
                        await Task.WhenAll(_backgroundTasks).ConfigureAwait(false);
                        await SuccessAsync(request.Id, true).ConfigureAwait(false);
                        break;
                    }

                    var queued = HandleQueuedRequestAsync(serialRequests, request);
                    serialRequests = queued;
                    _backgroundTasks.Add(queued);
                }
            }
            finally
            {
                foreach (var subscription in _subscriptions.Values)
                    CancelNoThrow(subscription);
                await Task.WhenAll(_backgroundTasks).ConfigureAwait(false);
                if (_session is not null)
                {
                    try { await _session.DisconnectAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                    await _session.DisposeAsync().ConfigureAwait(false);
                    _session = null;
                }
            }
            return 0;
        }

        private async Task HandleQueuedRequestAsync(Task previous, PluginWorkerRequest request)
        {
            await previous.ConfigureAwait(false);
            using var cancellation = new CancellationTokenSource();
            if (!_requests.TryAdd(request.Id, cancellation))
            {
                await WriteAsync(new PluginWorkerResponse(request.Id, "error", Error: "Duplicate worker request ID.")).ConfigureAwait(false);
                return;
            }

            try
            {
                await HandleRequestAsync(request, cancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                _requests.TryRemove(request.Id, out _);
            }
        }

        private async Task HandleRequestAsync(PluginWorkerRequest request, CancellationToken cancellationToken)
        {
            try
            {
                switch (request.Operation)
                {
                    case "create":
                    {
                        if (_session is not null)
                            throw new InvalidOperationException("Plugin session has already been created.");
                        var connection = PluginWorkerJson.ReadPayload<DriverConnectionContext>(request.Payload);
                        _session = await factory.CreateSessionAsync(connection, cancellationToken).ConfigureAwait(false);
                        await WriteAsync(new PluginWorkerResponse(request.Id, "success", JsonSerializer.SerializeToElement(true, PluginWorkerJson.Options))).ConfigureAwait(false);
                        return;
                    }
                    case "connect":
                        await RequiredSession().ConnectAsync(cancellationToken).ConfigureAwait(false);
                        await SuccessAsync(request.Id, true).ConfigureAwait(false);
                        return;
                    case "disconnect":
                        await StopSubscriptionsAsync().ConfigureAwait(false);
                        await RequiredSession().DisconnectAsync(cancellationToken).ConfigureAwait(false);
                        await SuccessAsync(request.Id, true).ConfigureAwait(false);
                        return;
                    case "read":
                    {
                        var reader = RequiredSession() as IPollingReader
                            ?? throw new NotSupportedException("Plugin session does not implement IPollingReader.");
                        var points = PluginWorkerJson.ReadPayload<DriverDataPoint[]>(request.Payload);
                        var result = await reader.ReadAsync(points, cancellationToken).ConfigureAwait(false);
                        await SuccessAsync(request.Id, result).ConfigureAwait(false);
                        return;
                    }
                    case "write":
                    {
                        var writer = RequiredSession() as IDataPointWriter
                            ?? throw new NotSupportedException("Plugin session does not implement IDataPointWriter.");
                        var write = PluginWorkerJson.ReadPayload<WriteRequest>(request.Payload);
                        await SuccessAsync(request.Id, await writer.WriteAsync(write.Point, ToValue(write.TargetValue), cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
                        return;
                    }
                    default:
                        throw new NotSupportedException($"Unknown plugin worker operation '{request.Operation}'.");
                }
            }
            catch (Exception exception)
            {
                await WriteAsync(new PluginWorkerResponse(request.Id, "error", Error: $"{exception.GetType().Name}: {exception.Message}")).ConfigureAwait(false);
            }
        }

        private async Task StartSubscriptionAsync(PluginWorkerRequest request)
        {
            await StopSubscriptionsAsync().ConfigureAwait(false);
            var subscription = new CancellationTokenSource();
            if (!_subscriptions.TryAdd(request.Id, subscription))
            {
                subscription.Dispose();
                _ = WriteAsync(new PluginWorkerResponse(request.Id, "error", Error: "Duplicate subscription request ID."));
                return;
            }

            _subscriptionAcks[request.Id] = new SemaphoreSlim(0, 1);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _subscriptionCompletions[request.Id] = completion;
            var task = PumpSubscriptionAsync(request, subscription, completion);
            _backgroundTasks.Add(task);
        }

        private async Task PumpSubscriptionAsync(
            PluginWorkerRequest request,
            CancellationTokenSource subscription,
            TaskCompletionSource completion)
        {
            try
            {
                var reader = RequiredSession() as ISubscriptionReader
                    ?? throw new NotSupportedException("Plugin session does not implement ISubscriptionReader.");
                var points = PluginWorkerJson.ReadPayload<DriverDataPoint[]>(request.Payload);
                await foreach (var update in reader.ReadUpdatesAsync(points, subscription.Token)
                                   .WithCancellation(subscription.Token).ConfigureAwait(false))
                {
                    await WriteAsync(new PluginWorkerResponse(request.Id, "item", JsonSerializer.SerializeToElement(update, PluginWorkerJson.Options))).ConfigureAwait(false);
                    await _subscriptionAcks[request.Id].WaitAsync(subscription.Token).ConfigureAwait(false);
                }
                await WriteAsync(new PluginWorkerResponse(request.Id, "complete")).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (subscription.IsCancellationRequested)
            {
                await WriteAsync(new PluginWorkerResponse(request.Id, "complete")).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                await WriteAsync(new PluginWorkerResponse(request.Id, "error", Error: $"{exception.GetType().Name}: {exception.Message}")).ConfigureAwait(false);
            }
            finally
            {
                _subscriptions.TryRemove(request.Id, out _);
                _subscriptionCompletions.TryRemove(request.Id, out _);
                completion.TrySetResult();
                if (_subscriptionAcks.TryRemove(request.Id, out var acknowledgement))
                    acknowledgement.Dispose();
                subscription.Dispose();
            }
        }

        private IDriverSession RequiredSession() =>
            _session ?? throw new InvalidOperationException("Plugin session has not been created.");

        private async Task StopSubscriptionsAsync()
        {
            foreach (var subscription in _subscriptions.Values)
                CancelNoThrow(subscription);
            await Task.WhenAll(_subscriptionCompletions.Values.Select(completion => completion.Task)).ConfigureAwait(false);
        }

        private static void CancelNoThrow(CancellationTokenSource cancellation)
        {
            try { cancellation.Cancel(); } catch (Exception exception) when (exception is AggregateException or ObjectDisposedException) { }
        }

        private Task SuccessAsync<T>(string id, T result) =>
            WriteAsync(new PluginWorkerResponse(id, "success", JsonSerializer.SerializeToElement(result, PluginWorkerJson.Options)));

        private async Task WriteAsync(PluginWorkerResponse response)
        {
            await _outputLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(response, PluginWorkerJson.Options)).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _outputLock.Release();
            }
        }

        private static object? ToValue(object? value)
        {
            if (value is not JsonElement element)
                return value;
            return element.ValueKind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
                JsonValueKind.Number => element.GetDouble(),
                _ => element.Clone()
            };
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var subscription in _subscriptions.Values)
                CancelNoThrow(subscription);
            if (_session is not null)
            {
                try { await _session.DisconnectAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
                await _session.DisposeAsync().ConfigureAwait(false);
            }
            _outputLock.Dispose();
        }
    }
}
