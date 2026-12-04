using EdgeGateway.Host;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using EdgeGateway.Infrastructure.Communication.WebSocket;
using EdgeGateway.Host.Hosting;
using EdgeGateway.Application.Collection;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Sending;
using EdgeGateway.Infrastructure.Communication.Http;
using EdgeGateway.WebApi.Contracts.Common;
using EdgeGateway.WebApi.Middleware;
using Microsoft.OpenApi.Models;

// =============================================
// 边缘采集网关 - Web API 入口
// =============================================
var builder = WebApplication.CreateBuilder(args);

// ========== 从配置文件读取网关配置 ==========
var gatewayOptions = builder.Configuration.GetSection("GatewayOptions").Get<GatewayOptions>() ?? new GatewayOptions();
builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection("GatewayOptions"));

// 注册演示模式配置（从根目录读取）
builder.Services.Configure<DemoModeOptions>(builder.Configuration.GetSection("DemoMode"));

// 从配置获取数据库连接字符串
var dbPath = "gateway.db";
var connectionString = builder.Configuration["Database:ConnectionString"];
if (!string.IsNullOrEmpty(connectionString))
{
    // 解析连接字符串中的 Data Source
    var dsIndex = connectionString.IndexOf("Data Source=", StringComparison.OrdinalIgnoreCase);
    if (dsIndex >= 0)
    {
        var dsPart = connectionString.Substring(dsIndex + "Data Source=".Length).Split(';')[0].Trim();
        if (!string.IsNullOrEmpty(dsPart))
            dbPath = dsPart;
    }
}

// ========== 注册网关核心服务（设备仓储、策略、采集/发送服务）==========
builder.Services.AddEdgeGateway(dbPath: dbPath);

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

// ========== CORS（开发环境允许所有来源）==========
builder.Services.AddCors(opt =>
{
    opt.AddPolicy("AllowAll", policy =>
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
});

// ========== 后台采集服务 ==========
builder.Services.AddHostedService<GatewayWorker>();

var app = builder.Build();

// ========== 初始化数据库 ==========
await app.Services.InitializeDatabaseAsync();

// ========== 全局异常中间件（最先注册）==========
app.UseMiddleware<GlobalExceptionMiddleware>();

// ========== 演示模式中间件（在 CORS 之前，拦截修改请求）==========
app.UseMiddleware<DemoModeMiddleware>();

// ========== CORS ==========
app.UseCors("AllowAll");

// ========== 启用静态文件服务（wwwroot）- 必须在 Swagger 和 Routing 之前 ==========
// 前端尚未构建时也要保证目录存在，否则 PhysicalFileProvider 会在启动阶段抛异常。
var webRootPath = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
Directory.CreateDirectory(webRootPath);
var webRootProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(webRootPath);
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webRootProvider });
app.UseStaticFiles(new StaticFileOptions { FileProvider = webRootProvider });

// ========== 启用 ASP.NET Core WebSocket 支持（必须在自定义 WebSocket 中间件之前） ==========
app.UseWebSockets();

// ========== WebSocket 服务端中间件（必须在 UseRouting 之前） ==========
app.UseWebSocketServer();

// ========== Swagger UI（在静态文件之后，Routing 之前）==========
app.UseSwagger();
app.UseSwaggerUI(opt =>
{
    opt.SwaggerEndpoint("/swagger/v1/swagger.json", "EdgeGateway API v1");
    opt.RoutePrefix = "swagger"; // Swagger 在 /swagger 路径
    opt.DocumentTitle = "边缘采集网关 API 文档";
});

app.UseRouting();

// HTTP 服务端模式数据端点中间件（必须在 MapControllers 之前）
// 拦截所有以 /api/http-data 开头的请求
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value;

    // 这类请求不经过控制器，直接交给监听服务处理，便于实现设备主动上报模式。
    // 检查是否是 HTTP 服务端模式的请求
    if (!string.IsNullOrEmpty(path) && path.StartsWith("/api/http-data", StringComparison.OrdinalIgnoreCase))
    {
        var httpListenerService = context.RequestServices.GetRequiredService<HttpListenerService>();
        await httpListenerService.HandleRequestAsync(context);
        return;
    }

    await next();
});

app.MapControllers();

// ========== SPA 回退路由（必须在 MapControllers 之后，处理 Vue Router 前端路由）==========
// 所有非 API 请求且不是静态文件的，都返回 index.html
// 排除：/api/*、/swagger/*、/ws
app.MapFallbackToFile("index.html", new StaticFileOptions
{
    FileProvider = webRootProvider
});

// 根路径重定向到 Swagger（可选）
app.MapGet("/api", () => Results.Redirect("/swagger")).ExcludeFromDescription();

app.Run();
