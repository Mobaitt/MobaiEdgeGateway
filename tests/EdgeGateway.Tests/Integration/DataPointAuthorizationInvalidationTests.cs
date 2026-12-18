// 业务说明：验证点位目标或设备生命周期变化后，必须重新显式开启允许控制开关。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Application.DataPoints.Templates;
using EdgeGateway.Domain.Devices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Xunit;

namespace EdgeGateway.Tests.Integration;

public sealed class DataPointAuthorizationInvalidationTests
{
    [Fact]
    public async Task TargetChangeCannotReauthorizeInSameUpdate_ButSeparatePermissionToggleCan()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        point.Address = "40002";
        point.IsControllable = true;

        await context.Management.UpdateDataPointAsync(point);

        var afterTargetChange = await context.Db.DataPoints.AsNoTracking().SingleAsync(item => item.Id == point.Id);
        Assert.False(afterTargetChange.IsControllable);
        Assert.Equal(2, afterTargetChange.ControlPolicyVersion);

        afterTargetChange.IsControllable = true;
        await context.Management.UpdateDataPointAsync(afterTargetChange);

        var afterExplicitToggle = await context.Db.DataPoints.AsNoTracking().SingleAsync(item => item.Id == point.Id);
        Assert.True(afterExplicitToggle.IsControllable);
        Assert.Equal(3, afterExplicitToggle.ControlPolicyVersion);
    }

    [Fact]
    public async Task DeviceDisableRevokesPermission_AndEnableDoesNotRestoreIt()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();

        await context.Management.DisableDeviceAsync(point.DeviceId);
        var disabled = await context.Db.DataPoints.AsNoTracking().SingleAsync(item => item.Id == point.Id);
        Assert.False(disabled.IsControllable);
        Assert.Equal(2, disabled.ControlPolicyVersion);

        await context.Management.EnableDeviceAsync(point.DeviceId);
        try
        {
            var enabled = await context.Db.DataPoints.AsNoTracking().SingleAsync(item => item.Id == point.Id);
            Assert.True(enabled.IsEnabled);
            Assert.False(enabled.IsControllable);
            Assert.Equal(2, enabled.ControlPolicyVersion);
        }
        finally
        {
            await context.Collection.StopDeviceAsync(point.DeviceId);
        }
    }

    [Fact]
    public async Task DeviceConnectionChangeRevokesAllPointPermissionsInSameSave()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        var device = await context.Management.GetDeviceAsync(point.DeviceId);
        Assert.NotNull(device);
        device!.Address = "127.0.0.2";

        await context.Management.UpdateDeviceAsync(device);

        var saved = await context.Db.DataPoints.AsNoTracking().SingleAsync(item => item.Id == point.Id);
        Assert.False(saved.IsControllable);
        Assert.Equal(2, saved.ControlPolicyVersion);
    }

    /// <summary>CSV 与历史模板即使携带允许控制标记，也不能创建或覆盖出已授权点位。</summary>
    [Fact]
    public async Task CsvImportAndTemplateApplicationCannotGrantControlPermission()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var point = await context.AddPointAsync();
        var device = await context.Management.GetDeviceAsync(point.DeviceId);
        Assert.NotNull(device);

        var imported = new DataPoint
        {
            Name = "CSV point", Tag = "test-device.csv-point", Address = "40002",
            DataType = DataValueType.Int16, IsEnabled = true, IsControllable = true
        };
        await context.Management.ImportDataPointsAsync(device!, [imported]);
        var importedPoint = await context.Db.DataPoints.AsNoTracking()
            .SingleAsync(item => item.Tag == imported.Tag);
        Assert.False(importedPoint.IsControllable);

        device!.Code = "test";
        await context.Db.SaveChangesAsync();

        var template = new DataPointTemplate
        {
            Name = "Legacy control template",
            Protocol = CollectionProtocol.Simulator,
            PointsJson = JsonSerializer.Serialize(new[]
            {
                new DataPointTemplateItem
                {
                    Name = point.Name, TagSuffix = "value", Address = point.Address,
                    DataType = point.DataType, IsEnabled = true, IsControllable = true,
                    ControlMin = point.ControlMin, ControlMax = point.ControlMax,
                    ControlTolerance = point.ControlTolerance
                }
            })
        };
        context.Db.DataPointTemplates.Add(template);
        await context.Db.SaveChangesAsync();
        var templateService = context.Scope.ServiceProvider.GetRequiredService<DataPointTemplateService>();

        await templateService.ApplyAsync(point.DeviceId, template.Id, overwriteExisting: true);

        var overwritten = await context.Db.DataPoints.AsNoTracking().SingleAsync(item => item.Id == point.Id);
        Assert.False(overwritten.IsControllable);
        Assert.Equal(2, overwritten.ControlPolicyVersion);
    }
}
