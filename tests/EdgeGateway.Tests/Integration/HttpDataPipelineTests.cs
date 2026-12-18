// 业务说明：启动真实 Web API 子进程，验证 HTTP 数据入口在 Kestrel 路由、匿名端点策略和 Key 校验中的完整行为。
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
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
        var standardOutput = string.Empty;
        var standardError = string.Empty;
        Process? apiProcess = null;
        try
        {
            var apiExecutable = Path.Combine(AppContext.BaseDirectory, "EdgeGateway.WebApi.exe");
            Assert.True(File.Exists(apiExecutable), $"Web API 测试程序不存在：{apiExecutable}");
            var port = ReserveLoopbackPort();
            const string ingressKey = "round7-test-ingress-key-0123456789abcdef";
            var startInfo = new ProcessStartInfo(apiExecutable)
            {
                WorkingDirectory = temporaryDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
            startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            startInfo.Environment["Database__ConnectionString"] =
                $"Data Source={Path.Combine(temporaryDirectory, "gateway.db")};Pooling=False";
            startInfo.Environment["Authentication__HttpIngressApiKey"] = ingressKey;

            apiProcess = Process.Start(startInfo);
            Assert.NotNull(apiProcess);
            var outputTask = apiProcess!.StandardOutput.ReadToEndAsync();
            var errorTask = apiProcess.StandardError.ReadToEndAsync();
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                Timeout = TimeSpan.FromSeconds(3)
            };
            var baseAddress = new Uri($"http://127.0.0.1:{port}");
            using var startupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ready = false;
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

                await Task.Delay(100);
            }

            if (!ready)
            {
                standardOutput = await outputTask;
                standardError = await errorTask;
                Assert.Fail($"Web API 未能在 30 秒内启动。stdout={Limit(standardOutput)} stderr={Limit(standardError)}");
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
        finally
        {
            if (apiProcess is { HasExited: false })
            {
                apiProcess.Kill(entireProcessTree: true);
                await apiProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }

            apiProcess?.Dispose();
            DeleteTemporaryDirectory(temporaryDirectory);
        }
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string Limit(string value) => value.Length <= 3000 ? value : value[^3000..];

    /// <summary>等待 SQLite 在宿主退出后释放 WAL 文件，再清理本测试独占的临时目录。</summary>
    private static void DeleteTemporaryDirectory(string path)
    {
        for (var attempt = 0; attempt < 20 && Directory.Exists(path); attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (IOException) when (attempt < 19)
            {
                Thread.Sleep(100);
            }
        }

        Assert.False(Directory.Exists(path), $"临时 Web API 数据目录仍被占用：{path}");
    }
}
