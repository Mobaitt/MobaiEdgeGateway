// 业务说明：本测试模块围绕网关业务规则、异常处理与运行生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using System.Reflection;
using EdgeGateway.Application.Abstractions.Collection;
using EdgeGateway.Application.Collection;
using EdgeGateway.Application.Devices;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Host.Hosting;
using EdgeGateway.Infrastructure.Communication;
using EdgeGateway.Runtime.Collection;
using EdgeGateway.WebApi.Controllers;
using Xunit;

namespace EdgeGateway.Tests.Architecture;
/// <summary>
/// 验证网关业务规则、异常处理与运行生命周期的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class LayerBoundaryTests
{
    [Fact]
    public void DomainHasNoApplicationOrFrameworkDependencies()
    {
        AssertDependencies(typeof(Device).Assembly, "EdgeGateway.Application", "EdgeGateway.Infrastructure",
            "EdgeGateway.Host", "EdgeGateway.WebApi", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore");
    }

    [Fact]
    public void ApplicationDoesNotDependOnAdaptersOrHosting()
    {
        AssertDependencies(typeof(DeviceManagementService).Assembly, "EdgeGateway.Runtime", "EdgeGateway.Infrastructure", "EdgeGateway.Host",
            "EdgeGateway.WebApi", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore", "NModbus", "MQTTnet");
        Assert.Equal("EdgeGateway.Application.Abstractions.Collection", typeof(ICollectionStrategyRegistry).Namespace);
    }

    [Fact]
    public void RuntimeDependsOnApplicationButNotAdaptersOrHosting()
    {
        AssertDependencies(typeof(DataCollectionService).Assembly, "EdgeGateway.Infrastructure", "EdgeGateway.Host",
            "EdgeGateway.WebApi", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore", "NModbus", "MQTTnet");
        Assert.Contains(typeof(DataCollectionService).Assembly.GetReferencedAssemblies(),
            dependency => dependency.Name == "EdgeGateway.Application");
        Assert.DoesNotContain(typeof(DataCollectionService).Assembly.GetTypes(),
            type => type.Name is "CollectionStrategyRegistry" or "SendStrategyRegistry");
    }

    [Fact]
    public void InfrastructureDoesNotDependOnEntryProjects()
    {
        AssertDependencies(typeof(CollectionStrategyRegistry).Assembly, "EdgeGateway.Host", "EdgeGateway.WebApi");
    }

    [Fact]
    public void HostContainsNoPersistenceImplementation()
    {
        AssertDependencies(typeof(GatewayWorker).Assembly, "Microsoft.EntityFrameworkCore", "Microsoft.Data.Sqlite",
            "NModbus", "MQTTnet");
        Assert.DoesNotContain(typeof(GatewayWorker).Assembly.GetTypes(),
            type => type.Name is "DatabaseSeeder" or "GatewayDbContext");
    }

    [Fact]
    public void ControllersDoNotInjectInfrastructureImplementations()
    {
        var controllers = typeof(DevicesController).Assembly.GetTypes()
            .Where(type => type.Namespace == "EdgeGateway.WebApi.Controllers");
        foreach (var controller in controllers)
        foreach (var parameter in controller.GetConstructors().SelectMany(ctor => ctor.GetParameters()))
            Assert.False(parameter.ParameterType.Namespace?.StartsWith("EdgeGateway.Infrastructure") == true,
                $"{controller.Name} must depend on application services or ports, not {parameter.ParameterType.Name}.");
    }

    private static void AssertDependencies(Assembly assembly, params string[] forbidden)
    {
        foreach (var dependency in assembly.GetReferencedAssemblies())
            Assert.DoesNotContain(forbidden, prefix => dependency.Name!.StartsWith(prefix, StringComparison.Ordinal));
    }
}
