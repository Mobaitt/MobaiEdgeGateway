# =========================
# 前端构建阶段
# =========================
FROM node:22-bookworm-slim AS frontend-build

WORKDIR /src
COPY src/EdgeGateway.Web/package*.json ./src/EdgeGateway.Web/
RUN npm ci --prefix ./src/EdgeGateway.Web

COPY src/EdgeGateway.Web/ ./src/EdgeGateway.Web/
RUN npm run build --prefix ./src/EdgeGateway.Web

# =========================
# .NET 发布阶段
# =========================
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
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

WORKDIR /app
ENV ASPNETCORE_URLS=http://+:5000
ENV Database__ConnectionString="Data Source=/data/gateway.db"
ENV DemoMode__Enabled=true

# curl 用于容器健康检查。
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data /app/output

COPY --from=backend-build /app/publish ./

EXPOSE 5000

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl --fail --silent http://localhost:5000/health/ready > /dev/null || exit 1

ENTRYPOINT ["dotnet", "EdgeGateway.WebApi.dll"]
