// 业务说明：组装网关 API、认证授权、跨域与防伪中间件、设备上报、健康检查及前端静态资源服务。
using EdgeGateway.Host;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using EdgeGateway.Infrastructure.Communication.WebSocket;
using EdgeGateway.Host.Hosting;
using EdgeGateway.Application.Collection;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Sending;
using EdgeGateway.Application.Devices;
using EdgeGateway.Infrastructure.Communication.Http;
using EdgeGateway.Infrastructure.Communication.Drivers.Plugins;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Configuration;
using EdgeGateway.WebApi.Health;
using EdgeGateway.WebApi.Middleware;
using EdgeGateway.WebApi.Operations;
using EdgeGateway.WebApi.Security;
using EdgeGateway.Runtime.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

if (args.Length > 0 && string.Equals(args[0], "--driver-plugin-worker", StringComparison.OrdinalIgnoreCase))
    return await DriverPluginWorkerCommand.ExecuteAsync(args);

// 离线或在线 SQLite 备份命令在创建 Web Host 前处理，避免备份工具启动 API 和采集后台服务。
if (args.Length > 0 && string.Equals(args[0], "--backup-db", StringComparison.OrdinalIgnoreCase))
    return await SqliteBackupCommand.ExecuteAsync(args);
if (args.Length > 0 && string.Equals(args[0], "--restore-db", StringComparison.OrdinalIgnoreCase))
    return await SqliteRestoreCommand.ExecuteAsync(args);
if (args.Length > 0 && string.Equals(args[0], "--hash-driver-plugin", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 2)
    {
        Console.Error.WriteLine("Usage: EdgeGateway.WebApi --hash-driver-plugin <plugin-directory>");
        return 2;
    }
    Console.WriteLine(DriverPluginPackageHasher.ComputeSha256(args[1]));
    return 0;
}
if (args.Length > 0 && string.Equals(args[0], "--install-driver-plugin", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 4)
    {
        Console.Error.WriteLine("Usage: EdgeGateway.WebApi --install-driver-plugin <archive.zip> <trusted-archive-sha256> <plugin-root>");
        return 2;
    }
    var result = DriverPluginInstaller.Install(args[1], args[3], args[2]);
    Console.WriteLine($"Plugin installed: {result.PluginDirectory}");
    Console.WriteLine($"Archive SHA-256: {result.ArchiveSha256}");
    Console.WriteLine($"Configure this directory SHA-256 in DriverPlugins:TrustedSha256: {result.DirectorySha256}");
    return 0;
}

// =============================================
// 边缘采集网关 - Web API 入口
// =============================================
var builder = WebApplication.CreateBuilder(args);

var telemetryConfiguration = builder.Configuration.GetSection("OpenTelemetry");
if (telemetryConfiguration.GetValue<bool>("Enabled"))
{
    var serviceName = telemetryConfiguration["ServiceName"]
        ?? builder.Configuration["OTEL_SERVICE_NAME"]
        ?? "mobai-edge-gateway";
    var endpointText = telemetryConfiguration["OtlpEndpoint"];
    Uri? otlpEndpoint = null;
    if (!string.IsNullOrWhiteSpace(endpointText))
    {
        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out otlpEndpoint) ||
            (otlpEndpoint.Scheme != Uri.UriSchemeHttp && otlpEndpoint.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("OpenTelemetry:OtlpEndpoint must be an absolute HTTP or HTTPS URL.");
    }

    var traceSamplingRatio = telemetryConfiguration.GetValue("TraceSamplingRatio", 0.1);
    if (!double.IsFinite(traceSamplingRatio) || traceSamplingRatio is < 0 or > 1)
        throw new InvalidOperationException("OpenTelemetry:TraceSamplingRatio must be between 0 and 1.");

    builder.Services.AddOpenTelemetry()
        .ConfigureResource(resource => resource.AddService(serviceName))
        .WithMetrics(metrics => metrics
            .AddMeter(GatewayMetrics.MeterName)
            .AddAspNetCoreInstrumentation()
            .AddRuntimeInstrumentation()
            .AddOtlpExporter(options =>
            {
                if (otlpEndpoint is not null)
                    options.Endpoint = otlpEndpoint;
            }))
        .WithTracing(tracing => tracing
            .AddSource(GatewayMetrics.ActivitySourceName)
            .AddAspNetCoreInstrumentation(options =>
                options.Filter = context => !context.Request.QueryString.HasValue)
            .AddHttpClientInstrumentation(options =>
                options.FilterHttpRequestMessage = request => string.IsNullOrEmpty(request.RequestUri?.Query))
            .SetSampler(new TraceIdRatioBasedSampler(traceSamplingRatio))
            .AddOtlpExporter(options =>
            {
                if (otlpEndpoint is not null)
                    options.Endpoint = otlpEndpoint;
            }));
}

// ========== 从配置文件读取网关配置 ==========
var gatewayOptions = builder.Configuration.GetSection("GatewayOptions").Get<GatewayOptions>() ?? new GatewayOptions();
var gatewayIdentity = gatewayOptions.Identity;
if (gatewayIdentity is null || string.IsNullOrWhiteSpace(gatewayIdentity.Id) || gatewayIdentity.Id.Length > 128 ||
    string.IsNullOrWhiteSpace(gatewayIdentity.Name) || gatewayIdentity.Name.Length > 128)
    throw new InvalidOperationException("GatewayOptions:Identity must define a non-empty ID and name, each no longer than 128 characters.");
builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection("GatewayOptions"));
// 宿主外层等待时间略大于网关内部共享预算，预留日志和 HostedService 返回时间。
builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(Math.Clamp(gatewayOptions.Shutdown.TotalTimeoutSeconds, 1, 3600) + 15));

var gatewayManagement = builder.Configuration.GetSection("GatewayManagement").Get<GatewayManagementOptions>() ?? new GatewayManagementOptions();
gatewayManagement.AgentTokens ??= new Dictionary<string, string>(StringComparer.Ordinal);
gatewayManagement.AgentToken ??= string.Empty;
if (gatewayManagement.HeartbeatIntervalSeconds is < 5 or > 3600 ||
    gatewayManagement.OfflineThresholdSeconds < gatewayManagement.HeartbeatIntervalSeconds)
    throw new InvalidOperationException("GatewayManagement heartbeat interval must be 5-3600 seconds and offline threshold must be at least one interval.");
if (gatewayManagement.AgentTokens.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 128 ||
                                               string.IsNullOrWhiteSpace(pair.Value) || pair.Value.Length < 32))
    throw new InvalidOperationException("Each GatewayManagement:AgentTokens entry needs a gateway ID and a token of at least 32 characters.");
if (string.IsNullOrWhiteSpace(gatewayManagement.ReleaseSigningKeyId) ||
    gatewayManagement.ReleaseSigningKeyId.Length > 64 ||
    gatewayManagement.ReleaseSigningKeyId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
    throw new InvalidOperationException("GatewayManagement:ReleaseSigningKeyId must contain 1-64 ASCII letters, digits, dots, underscores, or hyphens.");
if (!string.IsNullOrWhiteSpace(gatewayManagement.ReleaseSigningPrivateKeyPem))
{
    using var signingKey = System.Security.Cryptography.RSA.Create();
    signingKey.ImportFromPem(gatewayManagement.ReleaseSigningPrivateKeyPem);
    if (signingKey.KeySize < 3072 || signingKey.ExportParameters(true).D is null)
        throw new InvalidOperationException("GatewayManagement:ReleaseSigningPrivateKeyPem must be an RSA private key of at least 3072 bits.");
}
if (!string.IsNullOrWhiteSpace(gatewayManagement.CoordinatorHeartbeatUrl))
{
    if (!Uri.TryCreate(gatewayManagement.CoordinatorHeartbeatUrl, UriKind.Absolute, out var heartbeatUri) ||
        (heartbeatUri.Scheme != Uri.UriSchemeHttps &&
         !(builder.Environment.IsDevelopment() && heartbeatUri.Scheme == Uri.UriSchemeHttp && heartbeatUri.IsLoopback)))
        throw new InvalidOperationException("GatewayManagement:CoordinatorHeartbeatUrl must use HTTPS (HTTP is allowed only for localhost in development).");
    if (gatewayManagement.AgentToken.Length < 32)
        throw new InvalidOperationException("GatewayManagement:AgentToken must contain at least 32 characters when a coordinator URL is configured.");
}
builder.Services.Configure<GatewayManagementOptions>(builder.Configuration.GetSection("GatewayManagement"));
builder.Services.AddSingleton<GatewayAgentTokenValidator>();
builder.Services.AddHttpClient("GatewayManagement", client => client.Timeout = TimeSpan.FromSeconds(10))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<GatewayManagementHeartbeatService>();

// 注册演示模式配置（从根目录读取）
builder.Services.Configure<DemoModeOptions>(builder.Configuration.GetSection("DemoMode"));

// 从配置获取数据库连接字符串
var databaseSection = builder.Configuration.GetSection("Database");
var legacyDatabaseSection = builder.Configuration.GetSection("GatewayOptions:Database");
var databaseOptions = (databaseSection.Exists() ? databaseSection : legacyDatabaseSection)
                      .Get<EdgeGateway.Application.Configuration.DatabaseOptions>()
                      ?? new EdgeGateway.Application.Configuration.DatabaseOptions();
var databaseConnection = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(
    string.IsNullOrWhiteSpace(databaseOptions.ConnectionString) ? "Data Source=gateway.db" : databaseOptions.ConnectionString);
databaseConnection.DefaultTimeout = Math.Clamp(databaseOptions.BusyTimeoutSeconds, 1, 120);
var dbPath = string.IsNullOrWhiteSpace(databaseConnection.DataSource) ? "gateway.db" : databaseConnection.DataSource;

// ========== 注册网关核心服务（设备仓储、策略、采集/发送服务）==========
builder.Services.AddEdgeGateway(dbPath: dbPath, configuration: builder.Configuration,
    databaseConnectionString: databaseConnection.ToString());

// ========== Web API 相关服务 ==========
builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options => options.InvalidModelStateResponseFactory = context =>
        new Microsoft.AspNetCore.Mvc.BadRequestObjectResult(new EdgeGateway.WebApi.Contracts.Common.ApiResponse {
            Success = false, Message = "请求参数格式错误，请检查必填字段和数值类型", ErrorCode = "VALIDATION_ERROR", TraceId = context.HttpContext.TraceIdentifier
        }))
    .AddJsonOptions(opt =>
    {
        // 返回 JSON 使用驼峰命名
        opt.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        // 枚举序列化为字符串（方便前端展示）
        opt.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });

// ========== Swagger / OpenAPI ==========
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(opt =>
{
    opt.SwaggerDoc("v1", new OpenApiInfo
    {
        Title       = "边缘采集网关 API",
        Version     = "v1",
        Description = "提供设备管理、数据点配置、发送通道管理及映射关系配置接口",
        Contact     = new OpenApiContact { Name = "EdgeGateway", Email = "admin@edge.local" }
    });

    // 读取 XML 注释（需要在 csproj 中启用 GenerateDocumentationFile）
    var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
        opt.IncludeXmlComments(xmlPath);
});

// ========== CORS：只允许 Cors:AllowedOrigins 中配置的来源 ==========
builder.Services.AddConfiguredCors(builder.Configuration);
builder.Services.AddGatewayAuthentication(builder.Configuration, builder.Environment);
builder.Services.AddSingleton<HttpIngressApiKeyValidator>();

// ========== 健康检查：存活探针不依赖外部资源，就绪探针检查数据库 ===========
builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
    .AddCheck<DatabaseReadinessHealthCheck>("database", tags: ["ready"])
    .AddCheck<SendChannelReadinessHealthCheck>("sending-channels", tags: ["ready"]);

// ========== 后台采集服务 ==========
builder.Services.AddHostedService<GatewayWorker>();

var app = builder.Build();

// ========== 初始化数据库 ==========
await app.Services.InitializeDatabaseAsync();

// 发送工作器启动前先应用上次进程留下的通道变更，避免新旧配置短暂交叉投递。
await using (var recoveryScope = app.Services.CreateAsyncScope())
    await recoveryScope.ServiceProvider.GetRequiredService<DeviceManagementService>()
        .RecoverPendingChannelOperationsAsync();

// ========== 全局异常中间件（最先注册）==========
app.UseMiddleware<GlobalExceptionMiddleware>();

// ========== 启用静态文件服务（wwwroot）- 必须在 Swagger 和 Routing 之前 ==========
// 前端尚未构建时也要保证目录存在，否则 PhysicalFileProvider 会在启动阶段抛异常。
var webRootPath = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
Directory.CreateDirectory(Path.Combine(webRootPath, "井场"));
var webRootProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(webRootPath);
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webRootProvider });
app.UseStaticFiles(new StaticFileOptions { FileProvider = webRootProvider });

// ========== Swagger UI 仅在开发环境开放，避免生产环境暴露 API 文档 ==========
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(opt =>
    {
        opt.SwaggerEndpoint("/swagger/v1/swagger.json", "EdgeGateway API v1");
        opt.RoutePrefix = "swagger"; // Swagger 在 /swagger 路径
        opt.DocumentTitle = "边缘采集网关 API 文档";
    });
}

app.UseRouting();

// CORS 在路由后、身份认证前执行，确保跨域登录及 401/403 响应也带白名单头。
app.UseCors(CorsRegistration.PolicyName);

// 先解析 Cookie 身份，后续授权和请求限流均使用同一请求上下文。
app.UseAuthentication();

// Cookie 身份验证同时要求防伪令牌；agent 上报使用独立 Bearer Token。
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var isGatewayUpdateReport =
        HttpMethods.IsPost(context.Request.Method) &&
        path.StartsWithSegments("/api/gateway-management/updates", out var updatePath) &&
        updatePath.Value?.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries) is { Length: 3 } updateSegments &&
        string.Equals(updateSegments[2], "status", StringComparison.Ordinal);
    var usesIndependentAccessPolicy = path.StartsWithSegments("/api/http-data") ||
                                      path.StartsWithSegments("/api/gateway-management/heartbeats") ||
                                      isGatewayUpdateReport;
    var isUnsafeMethod = !HttpMethods.IsGet(context.Request.Method) &&
                         !HttpMethods.IsHead(context.Request.Method) &&
                         !HttpMethods.IsOptions(context.Request.Method) &&
                         !HttpMethods.IsTrace(context.Request.Method);

    if (isUnsafeMethod && path.StartsWithSegments("/api") && !usesIndependentAccessPolicy)
    {
        try
        {
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
        }
        catch (AntiforgeryValidationException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new
            {
                success = false,
                message = "请求防伪校验失败，请刷新页面后重试",
                errorCode = "ANTIFORGERY_VALIDATION_FAILED",
                traceId = context.TraceIdentifier
            });
            return;
        }
    }

    await next();
});

// 先拒绝防伪令牌无效的写请求，避免页面令牌过期时消耗登录尝试次数；有效请求仍受全局和登录限流保护。
app.UseRateLimiter();
app.UseAuthorization();

// 演示模式拦截需授权的修改请求。
app.UseMiddleware<DemoModeMiddleware>();

// ASP.NET Core WebSocket 支持及连接处理。
app.UseWebSockets();
app.UseWebSocketServer();

// HTTP 数据通道走独立匿名端点身份策略，读取数据所需的通道 Key 仍由 listener 校验。
app.Map("/api/http-data/{**path}", async (
    HttpContext context,
    HttpListenerService listener,
    HttpIngressApiKeyValidator validator) =>
{
    context.Response.Headers.CacheControl = "no-store";
    await listener.HandleRequestAsync(
        context,
        () => validator.IsValid(context.Request.Headers["X-API-Key"].FirstOrDefault()));
})
    .AllowAnonymous()
    .ExcludeFromDescription();

app.MapControllers();

// 井场文件由静态文件中间件提供，找不到文件时返回 404。
app.Map("/井场/{**filePath}", () => Results.NotFound()).AllowAnonymous().ExcludeFromDescription();

// 仅返回探针名称和状态，不把数据库异常、路径或连接信息暴露给探针调用方。
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live"),
    ResponseWriter = HealthResponseWriter.WriteAsync
}).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteAsync
}).AllowAnonymous();

// ========== SPA 回退路由（必须在 MapControllers 之后，处理 Vue Router 前端路由）==========
// 所有非 API 请求且不是静态文件的，都返回 index.html
// 排除：/api/*、/swagger/*、/ws
app.MapFallbackToFile("index.html", new StaticFileOptions
{
    FileProvider = webRootProvider
}).AllowAnonymous();

// 根路径重定向到 Swagger（可选）
app.MapGet("/api", () => Results.Redirect("/swagger")).AllowAnonymous().ExcludeFromDescription();

app.Run();
return 0;
