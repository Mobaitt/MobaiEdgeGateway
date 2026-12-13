// 业务说明：验证发送通道管理接口不泄露认证凭证，并确保凭证只能通过明确的更新意图替换或清除。
using System.Text.Json;
using EdgeGateway.Domain.Channels;
using EdgeGateway.WebApi.Contracts.Channels;
using EdgeGateway.WebApi.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace EdgeGateway.Tests;

/// <summary>验证通道凭证在 API 查询、编辑和清除过程中的保密与保留语义。</summary>
public class ChannelCredentialSecurityTests
{
    [Fact]
    public async Task GetAll_RedactsConfiguredCredentialsAndReportsPresence()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var channel = new Channel
        {
            Name = "测试通道",
            Code = "credential-test",
            Protocol = SendProtocol.Mqtt,
            Endpoint = "mqtt://localhost:1883",
            MqttPassword = "mqtt-private-value",
            HttpToken = "http-private-value",
            IsEnabled = false
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();

        var result = await CreateController(context).GetAll();
        var responseBody = Assert.IsType<OkObjectResult>(result).Value;
        var json = JsonSerializer.Serialize(responseBody);

        Assert.Contains("\"HasMqttPassword\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"HasHttpToken\":true", json, StringComparison.Ordinal);
        Assert.Contains("\"MqttPassword\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"HttpToken\":null", json, StringComparison.Ordinal);
        Assert.DoesNotContain("mqtt-private-value", json, StringComparison.Ordinal);
        Assert.DoesNotContain("http-private-value", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_BlankCredentialsPreserveSecretsAndExplicitClearRemovesThem()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var channel = new Channel
        {
            Name = "测试通道",
            Code = "credential-update-test",
            Protocol = SendProtocol.Mqtt,
            Endpoint = "mqtt://localhost:1883",
            MqttPassword = "mqtt-private-value",
            HttpToken = "http-private-value",
            IsEnabled = false
        };
        context.Db.Channels.Add(channel);
        await context.Db.SaveChangesAsync();
        var controller = CreateController(context);

        await controller.Update(channel.Id, CreateUpdateRequest(channel));
        Assert.Equal("mqtt-private-value", channel.MqttPassword);
        Assert.Equal("http-private-value", channel.HttpToken);

        var clearRequest = CreateUpdateRequest(channel);
        clearRequest.ClearMqttPassword = true;
        clearRequest.ClearHttpToken = true;
        await controller.Update(channel.Id, clearRequest);

        Assert.Null(channel.MqttPassword);
        Assert.Null(channel.HttpToken);
    }

    private static ChannelsController CreateController(GatewayTestContext context) =>
        new(
            context.Management,
            context.Sender,
            context.Services.GetRequiredService<ILogger<ChannelsController>>());

    private static CreateChannelRequest CreateUpdateRequest(Channel channel) => new()
    {
        Name = channel.Name,
        Code = channel.Code,
        Protocol = channel.Protocol,
        Endpoint = channel.Endpoint,
        IsEnabled = false,
        SendTimeoutMs = channel.SendTimeoutMs
    };
}
