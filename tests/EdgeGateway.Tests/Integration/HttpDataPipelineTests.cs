// 业务说明：启动真实 Web API 子进程，验证 HTTP 数据入口在 Kestrel 路由、匿名端点策略和 Key 校验中的完整行为。
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using EdgeGateway.Tests.Support;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>验证带点号的 HTTP 数据路径进入专用监听器，同时管理 API 仍要求登录。</summary>
public sealed class HttpDataPipelineTests
{
    /// <summary>通过真实 Kestrel 验证点号数据路径的匿名路由策略、访问 Key 和管理 API 隔离。</summary>
    [Fact]
    public async Task DottedHttpDataPathUsesIngressKeyAndLeavesManagementApiProtected()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), $"mobai-http-pipeline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporaryDirectory);
        Exception? testFailure = null;
        Process? apiProcess = null;
        BoundedProcessOutputCapture? standardOutput = null;
        BoundedProcessOutputCapture? standardError = null;
        try
        {
            var apiAssembly = Path.Combine(AppContext.BaseDirectory, "EdgeGateway.WebApi.dll");
            Assert.True(File.Exists(apiAssembly), $"Web API 测试程序集不存在：{apiAssembly}");
            Assert.True(File.Exists(Path.ChangeExtension(apiAssembly, ".deps.json")), $"Web API 依赖清单不存在：{apiAssembly}");
            Assert.True(File.Exists(Path.ChangeExtension(apiAssembly, ".runtimeconfig.json")), $"Web API 运行时配置不存在：{apiAssembly}");
            var port = ReserveLoopbackPort();
            const string ingressKey = "round7-test-ingress-key-0123456789abcdef";
            var startInfo = TestProcessHost.CreateDotnetAssemblyStartInfo(apiAssembly, temporaryDirectory);
            startInfo.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
            startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            startInfo.Environment["ASPNETCORE_CONTENTROOT"] = temporaryDirectory;
            startInfo.Environment["Database__ConnectionString"] =
                $"Data Source={Path.Combine(temporaryDirectory, "gateway.db")};Pooling=False";
            startInfo.Environment["Authentication__HttpIngressApiKey"] = ingressKey;

            apiProcess = Process.Start(startInfo);
            Assert.NotNull(apiProcess);
            standardOutput = new BoundedProcessOutputCapture(apiProcess!.StandardOutput);
            standardError = new BoundedProcessOutputCapture(apiProcess.StandardError);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(3)
            };
            var baseAddress = new Uri($"http://127.0.0.1:{port}");
            using var startupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ready = false;
            var retryDelay = TimeSpan.FromMilliseconds(50);
            while (!startupDeadline.IsCancellationRequested && !apiProcess.HasExited)
            {
                try
                {
                    using var response = await client.GetAsync(new Uri(baseAddress, "/health/live"), startupDeadline.Token);
                    if (response.StatusCode == HttpStatusCode.OK)
                    {
                        ready = true;
                        break;
                    }
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) when (!startupDeadline.IsCancellationRequested) { }

                try
                {
                    await Task.Delay(retryDelay, startupDeadline.Token);
                }
                catch (OperationCanceledException) when (startupDeadline.IsCancellationRequested)
                {
                    break;
                }
                retryDelay = TimeSpan.FromMilliseconds(Math.Min(retryDelay.TotalMilliseconds * 1.5, 500));
            }

            if (!ready)
            {
                Assert.Fail($"Web API 未能在 30 秒内启动；退出码={TryGetExitCode(apiProcess)}。stdout={standardOutput.Tail} stderr={standardError.Tail}");
            }

            var dottedEndpoint = new Uri(baseAddress, "/api/http-data/pipeline.v1");
            using var denied = await client.GetAsync(dottedEndpoint);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.Contains("no-store", denied.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            using var keyedRead = new HttpRequestMessage(HttpMethod.Get, dottedEndpoint);
            keyedRead.Headers.Add("X-API-Key", ingressKey);
            using var listenerResponse = await client.SendAsync(keyedRead);
            Assert.Equal(HttpStatusCode.NotFound, listenerResponse.StatusCode);
            Assert.Contains("no-store", listenerResponse.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            using var keyedPost = new HttpRequestMessage(HttpMethod.Post, dottedEndpoint)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
            keyedPost.Headers.Add("X-API-Key", ingressKey);
            using var methodResponse = await client.SendAsync(keyedPost);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, methodResponse.StatusCode);
            var allowValue = methodResponse.Headers.TryGetValues("Allow", out var allowedMethods)
                ? string.Join(",", allowedMethods)
                : methodResponse.Content.Headers.TryGetValues("Allow", out var contentAllowedMethods)
                    ? string.Join(",", contentAllowedMethods)
                    : methodResponse.Headers.ToString();
            Assert.Contains("GET", allowValue, StringComparison.OrdinalIgnoreCase);

            using var managementResponse = await client.GetAsync(new Uri(baseAddress, "/api/channels"));
            Assert.Equal(HttpStatusCode.Unauthorized, managementResponse.StatusCode);
        }
        catch (Exception exception)
        {
            testFailure = exception;
            throw;
        }
        finally
        {
            var cleanupErrors = new List<string>();
            if (apiProcess is { HasExited: false })
            {
                try
                {
                    apiProcess.Kill(entireProcessTree: true);
                    await apiProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch (Exception exception)
                {
                    cleanupErrors.Add($"停止 Web API 子进程失败：{exception.Message}");
                }
            }

            if (standardOutput is not null)
                await ObserveOutputCompletionAsync(standardOutput, "stdout", cleanupErrors);
            if (standardError is not null)
                await ObserveOutputCompletionAsync(standardError, "stderr", cleanupErrors);
            apiProcess?.Dispose();
            try
            {
                if (Directory.Exists(temporaryDirectory))
                    Directory.Delete(temporaryDirectory, recursive: true);
            }
            catch (Exception exception)
            {
                cleanupErrors.Add($"清理独立 Web API 测试目录失败：{temporaryDirectory}；{exception.Message}");
            }

            if (cleanupErrors.Count > 0)
            {
                var cleanupFailure = string.Join(Environment.NewLine, cleanupErrors);
                if (testFailure is not null)
                    testFailure.Data["子进程清理失败"] = cleanupFailure;
                else
                    throw new InvalidOperationException(cleanupFailure);
            }
        }
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static int? TryGetExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>有界等待异步日志管道排空；失败时保留已捕获的诊断尾部。</summary>
    private static async Task ObserveOutputCompletionAsync(
        BoundedProcessOutputCapture capture,
        string streamName,
        ICollection<string> cleanupErrors)
    {
        try
        {
            await capture.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception exception)
        {
            cleanupErrors.Add($"等待 Web API {streamName} 排空失败：{exception.Message}；已捕获日志：{capture.Tail}");
        }
    }
}
