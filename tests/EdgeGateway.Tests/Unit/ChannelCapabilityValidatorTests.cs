// 业务说明：验证可靠队列只允许具备明确确认边界的发送协议和运行模式。
using EdgeGateway.Application.Sending;
using EdgeGateway.Domain.Channels;
using Xunit;

namespace EdgeGateway.Tests.Unit;

public sealed class ChannelCapabilityValidatorTests
{
    [Theory]
    [InlineData(SendProtocol.Mqtt, true, 1, "client", true)]
    [InlineData(SendProtocol.Mqtt, true, 2, "client", true)]
    [InlineData(SendProtocol.Mqtt, true, 0, "client", false)]
    [InlineData(SendProtocol.Mqtt, true, 3, "client", false)]
    [InlineData(SendProtocol.Http, true, 1, "client", true)]
    [InlineData(SendProtocol.Http, true, 1, "server", false)]
    [InlineData(SendProtocol.LocalFile, true, 0, "client", true)]
    [InlineData(SendProtocol.WebSocket, true, 1, "client", false)]
    [InlineData(SendProtocol.Kafka, true, 1, "client", false)]
    [InlineData(SendProtocol.WebSocket, false, 1, "client", true)]
    public void Validate_UsesProtocolConfirmationSemantics(
        SendProtocol protocol,
        bool reliableEnabled,
        int qos,
        string httpMode,
        bool expectedSupported)
    {
        var result = ChannelCapabilityValidator.Validate(protocol, reliableEnabled, qos, httpMode);

        Assert.Equal(expectedSupported, result.IsSupported);
        if (expectedSupported)
        {
            Assert.Null(result.ErrorCode);
            Assert.NotEqual("Unsupported", result.ConfirmationBoundary);
        }
        else
        {
            Assert.Equal(ChannelCapabilityValidator.UnsupportedCode, result.ErrorCode);
            Assert.Equal("Unsupported", result.ConfirmationBoundary);
        }
    }

    [Fact]
    public void Validate_RejectsMissingMqttQosWhenReliableQueueIsEnabled()
    {
        var result = ChannelCapabilityValidator.Validate(SendProtocol.Mqtt, true, null, "client");

        Assert.False(result.IsSupported);
        Assert.Equal(ChannelCapabilityValidator.UnsupportedCode, result.ErrorCode);
    }
}
