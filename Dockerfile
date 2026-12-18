# =========================
# 前端构建阶段
# =========================
# 使用 Node 构建管理端静态资源，随后复制到 ASP.NET Core 的 wwwroot。
FROM node:22.16.0-bookworm-slim AS frontend-build

WORKDIR /src
RUN npm install --global pnpm@11.25.0
COPY src/EdgeGateway.Web/package.json src/EdgeGateway.Web/pnpm-lock.yaml ./src/EdgeGateway.Web/
RUN pnpm --dir ./src/EdgeGateway.Web install --frozen-lockfile

COPY src/EdgeGateway.Web/ ./src/EdgeGateway.Web/
RUN pnpm --dir ./src/EdgeGateway.Web build

# =========================
# .NET 发布阶段
# =========================
# 先恢复后端依赖，再发布 Web API；前端产物与 API 一起进入最终镜像。
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS backend-build

WORKDIR /src
COPY global.json ./
COPY EdgeGateway.sln ./
COPY src/EdgeGateway.Application/EdgeGateway.Application.csproj ./src/EdgeGateway.Application/
COPY src/EdgeGateway.Domain/EdgeGateway.Domain.csproj ./src/EdgeGateway.Domain/
COPY src/EdgeGateway.Host/EdgeGateway.Host.csproj ./src/EdgeGateway.Host/
COPY src/EdgeGateway.Runtime/EdgeGateway.Runtime.csproj ./src/EdgeGateway.Runtime/
COPY src/EdgeGateway.DriverSdk/EdgeGateway.DriverSdk.csproj ./src/EdgeGateway.DriverSdk/
COPY src/EdgeGateway.Infrastructure/EdgeGateway.Infrastructure.csproj ./src/EdgeGateway.Infrastructure/
COPY src/EdgeGateway.WebApi/EdgeGateway.WebApi.csproj ./src/EdgeGateway.WebApi/
COPY tests/EdgeGateway.Tests/EdgeGateway.Tests.csproj ./tests/EdgeGateway.Tests/
RUN dotnet restore src/EdgeGateway.WebApi/EdgeGateway.WebApi.csproj

COPY . ./
COPY --from=frontend-build /src/src/EdgeGateway.WebApi/wwwroot ./src/EdgeGateway.WebApi/wwwroot
RUN dotnet publish src/EdgeGateway.WebApi/EdgeGateway.WebApi.csproj \
    --configuration Release \
    --output /app/publish \
    --no-restore \
    /p:UseAppHost=false

# =========================
# 运行阶段
# =========================
# 只保留 ASP.NET Core 运行时，避免把构建工具带入生产镜像。
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

WORKDIR /app
# 容器内 API 监听全部网卡的 5000 端口，由宿主端口映射决定外部访问入口。
ENV ASPNETCORE_URLS=http://+:5000
# 配置数据库放在独立数据卷，容器升级或回滚时保留设备和点位数据。
ENV Database__ConnectionString="Data Source=/data/gateway.db"
# 镜像默认开启只读演示模式；正式部署通过受控环境配置显式关闭。
ENV DemoMode__Enabled=true

# 容器就绪检查依赖 curl；数据卷与日志目录在构建镜像时预先建立。
# curl 用于容器健康检查。
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data /app/output

COPY --from=backend-build /app/publish ./

EXPOSE 5000

# 明确通知 Generic Host 执行后台服务的有界关停流程。
STOPSIGNAL SIGTERM

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl --fail --silent http://localhost:5000/health/ready > /dev/null || exit 1

ENTRYPOINT ["dotnet", "EdgeGateway.WebApi.dll"]
