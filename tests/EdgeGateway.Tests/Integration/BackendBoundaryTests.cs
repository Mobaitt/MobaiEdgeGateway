// 业务说明：本测试模块围绕网关业务规则、异常处理与运行生命周期验证正常流程、异常处理和生命周期边界，确保问题能以自动化场景稳定复现。
using EdgeGateway.Application.DataPoints.Templates;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Application.Rules;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Rules;
using System.Text.Json;
using EdgeGateway.WebApi.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EdgeGateway.Tests;
/// <summary>
/// 验证网关业务规则、异常处理与运行生命周期的关键业务行为，重点覆盖输入边界、失败恢复和并发时的结果一致性。
/// </summary>

public class BackendBoundaryTests
{
    [Theory]
    [InlineData("validation", 400, "VALIDATION_ERROR")]
    [InlineData("missing", 404, "NOT_FOUND")]
    [InlineData("conflict", 409, "CONFLICT")]
    [InlineData("timeout", 504, "DEVICE_TIMEOUT")]
    [InlineData("communication", 502, "DEVICE_COMMUNICATION_ERROR")]
    [InlineData("unexpected", 500, "INTERNAL_ERROR")]
    public async Task ErrorsHaveStableStatusCodeAndTraceId(string kind, int status, string code)
    {
        Exception exception = kind switch {
            "validation" => new ArgumentException("Invalid address"),
            "missing" => new GatewayNotFoundException("Missing"),
            "conflict" => new GatewayConflictException("Duplicate"),
            "timeout" => new TimeoutException("Timed out"),
            "communication" => new DeviceCommunicationException("Disconnected"),
            _ => new Exception("Internal connection secret")
        };
        var middleware = new GlobalExceptionMiddleware(_ => Task.FromException(exception), NullLogger<GlobalExceptionMiddleware>.Instance);
        var context = new DefaultHttpContext { TraceIdentifier = "test-trace" };
        context.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(context);
        Assert.Equal(status, context.Response.StatusCode);
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.False(body.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(code, body.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("test-trace", body.RootElement.GetProperty("traceId").GetString());
        if (status == 500) Assert.DoesNotContain("secret", body.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task NewRuleRepositorySupportsCrudAndDisplayNames()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        var service = context.Scope.ServiceProvider.GetRequiredService<RuleManagementService>();
        var rule = await service.CreateRuleAsync(new DataPointRule { Name = "Range", DataPointIds = [point.Id], RuleType = RuleType.Validation, RuleConfig = "{}" });
        var loaded = Assert.Single(await service.GetRulesByDataPointIdAsync(point.Id));
        Assert.Contains("Test.Value", loaded.DataPointDisplayNames);
        await service.ToggleRuleAsync(rule.Id, false);
        Assert.False((await service.GetRuleByIdAsync(rule.Id))!.IsEnabled);
        rule.Name = "Changed";
        await service.UpdateRuleAsync(rule);
        Assert.Equal("Changed", (await service.GetRuleByIdAsync(rule.Id))!.Name);
        await service.DeleteRuleAsync(rule.Id);
        Assert.Null(await service.GetRuleByIdAsync(rule.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateRuleAsync(new DataPointRule { RuleConfig = "broken" }));
    }

    [Fact]
    public async Task TemplateApplyRemainsAtomicAndPersistsTransformSettings()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var target = new Device { Code = "target", Name = "Target", Protocol = CollectionProtocol.Modbus, IsEnabled = false };
        context.Db.Devices.Add(target);
        var valid = new DataPointTemplateItem { TagSuffix = "GOOD", Name = "Good", Address = "40001", DataType = DataValueType.Int16, Scale = 0.5, Offset = 10, ModbusSlaveId = 1 };
        var invalid = new DataPointTemplateItem { TagSuffix = "BAD", Name = "Bad", Address = "invalid", DataType = DataValueType.Int16 };
        var template = new DataPointTemplate { Name = "Atomic", Protocol = CollectionProtocol.Modbus,
            PointsJson = JsonSerializer.Serialize(new[] { valid, invalid }, new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
        context.Db.DataPointTemplates.Add(template);
        await context.Db.SaveChangesAsync();
        var service = context.Scope.ServiceProvider.GetRequiredService<DataPointTemplateService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(target.Id, template.Id));
        Assert.Equal(0, await context.Db.DataPoints.AsNoTracking().CountAsync());
        template.PointsJson = JsonSerializer.Serialize(new[] { valid }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        await context.Db.SaveChangesAsync();
        await service.ApplyAsync(target.Id, template.Id);
        var saved = await context.Db.DataPoints.AsNoTracking().SingleAsync();
        Assert.Equal("target.GOOD", saved.Tag);
        Assert.Equal(0.5, saved.Scale);
        Assert.Equal(10, saved.Offset);
    }

    [Fact]
    public async Task ConcurrentUniquenessConstraintBecomesConflict()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        context.Db.DataPoints.Add(new DataPoint { DeviceId = point.DeviceId, Name = "Duplicate", Tag = point.Tag });
        await Assert.ThrowsAsync<GatewayConflictException>(() => context.Db.SaveChangesAsync());
    }
}
