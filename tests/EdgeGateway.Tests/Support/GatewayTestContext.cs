// 业务说明：本测试模块围绕网关业务规则、异常处理与运行生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Host;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using EdgeGateway.Application.Collection;
using EdgeGateway.Application.Devices;
using EdgeGateway.Application.Sending;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Tests;
/// <summary>
/// 为网关业务规则、异常处理与运行生命周期场景提供测试夹具或替身，帮助验证边界行为而不依赖真实设备。
/// </summary>

internal sealed class GatewayTestContext : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    public ServiceProvider Services { get; }
    public IServiceScope Scope { get; }
    public GatewayDbContext Db => Scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
    public DataSendService Sender => Services.GetRequiredService<DataSendService>();
    public DeviceManagementService Management => Scope.ServiceProvider.GetRequiredService<DeviceManagementService>();
    public DataCollectionService Collection => Services.GetRequiredService<DataCollectionService>();

    private GatewayTestContext(SqliteConnection connection, ServiceProvider services)
    {
        _connection = connection;
        Services = services;
        Scope = services.CreateScope();
    }

    public static async Task<GatewayTestContext> CreateAsync(Action<IServiceCollection>? configure = null)
    {
        var name = $"gateway-test-{Guid.NewGuid():N}";
        var connection = new SqliteConnection($"Data Source={name};Mode=Memory;Cache=Shared");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEdgeGateway($"{name};Mode=Memory;Cache=Shared");
        configure?.Invoke(services);
        var context = new GatewayTestContext(connection, services.BuildServiceProvider());
        await context.Db.Database.EnsureCreatedAsync();
        return context;
    }

    public async Task<DataPoint> AddPointAsync()
    {
        var device = new Device { Code = "test-device", Name = "Test", Protocol = CollectionProtocol.Simulator, IsEnabled = true };
        var point = new DataPoint
        {
            Device = device,
            Name = "Value",
            Tag = "test.value",
            DataType = DataValueType.Int16,
            IsEnabled = true,
            IsControllable = true,
            ControlPolicyConfirmed = true,
            ControlPolicyVersion = 1,
            ControlMin = "-32768",
            ControlMax = "32767",
            ControlTolerance = "0"
        };
        Db.DataPoints.Add(point);
        await Db.SaveChangesAsync();
        return point;
    }

    public async ValueTask DisposeAsync()
    {
        Exception? shutdownFailure = null;
        try
        {
            await Sender.DisposeAllAsync();
        }
        catch (Exception exception)
        {
            shutdownFailure = exception;
        }
        finally
        {
            Scope.Dispose();
            await Services.DisposeAsync();
            await _connection.DisposeAsync();
        }

        if (shutdownFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(shutdownFailure).Throw();
    }
}
