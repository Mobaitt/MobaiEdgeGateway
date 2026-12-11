// 业务说明：本通信适配模块负责设备驱动能力、会话与宿主交互契约的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using EdgeGateway.Application.Abstractions.Drivers;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Domain.Modbus;
using EdgeGateway.DriverSdk;
using EdgeGateway.Infrastructure.Communication.Modbus;
using EdgeGateway.Infrastructure.Communication.Mqtt;
using EdgeGateway.Infrastructure.Communication.OpcUa;
using EdgeGateway.Infrastructure.Communication.Simulator;

namespace EdgeGateway.Infrastructure.Communication.Drivers;
/// <summary>
/// 注册网关内置协议驱动的元数据、能力与创建入口。
/// </summary>

internal static class BuiltInDriverDefinitions
{
    public static void Register(DriverRegistry drivers)
    {
        drivers
            .RegisterSdk<ModbusTcpDriverFactory>(
                new DriverDefinition(
                    "modbus.tcp",
                    "Modbus TCP",
                    "modbus",
                    DriverCapabilities.Polling | DriverCapabilities.Read | DriverCapabilities.Write |
                    DriverCapabilities.TcpTransport | DriverCapabilities.SharedConnections,
                    1,
                    """
                    {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","required":["address"],"properties":{"address":{"type":"string","title":"设备地址","description":"IP 地址或主机名","maxLength":200},"port":{"type":"integer","title":"TCP 端口","minimum":1,"maximum":65535,"default":502}}}
                    """),
                CollectionProtocol.Modbus,
                ValidateModbusDevice)
            .RegisterSdk<ModbusRtuDriverFactory>(
                new DriverDefinition(
                    "modbus.rtu",
                    "Modbus RTU",
                    "modbus",
                    DriverCapabilities.Polling | DriverCapabilities.Read | DriverCapabilities.Write |
                    DriverCapabilities.SerialTransport | DriverCapabilities.SharedConnections,
                    1,
                    """
                    {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","required":["address","baudRate","dataBits","parity","stopBits"],"properties":{"address":{"type":"string","title":"串口号","description":"COM3 或 /dev/ttyUSB0","maxLength":200},"baudRate":{"type":"integer","title":"波特率","minimum":50,"maximum":1000000,"default":9600},"dataBits":{"type":"integer","title":"数据位","const":8},"parity":{"type":"integer","title":"校验位","enum":[0,1,2],"enumNames":["无校验 (N)","偶校验 (E)","奇校验 (O)"]},"stopBits":{"type":"integer","title":"停止位","enum":[1,2],"enumNames":["1 位","2 位"]}}}
                    """),
                CollectionProtocol.Modbus,
                ValidateModbusDevice)
            .RegisterSdk<SimulatorDriverFactory>(
                new DriverDefinition(
                    "simulator",
                    "Simulator",
                    "simulator",
                    DriverCapabilities.Polling | DriverCapabilities.Read | DriverCapabilities.Write | DriverCapabilities.Simulation,
                    1,
                    """
                    {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","properties":{}}
                    """),
                CollectionProtocol.Simulator)
            .RegisterSdk<MqttSdkDriverFactory>(
                new DriverDefinition(
                    "mqtt.client",
                    "MQTT Subscription",
                    "mqtt",
                    DriverCapabilities.Read | DriverCapabilities.Subscription | DriverCapabilities.TcpTransport,
                    1,
                    """
                    {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","required":["address","topic"],"properties":{"address":{"type":"string","title":"Broker 地址","description":"IP 地址或主机名","maxLength":200},"port":{"type":"integer","title":"端口","minimum":1,"maximum":65535,"default":1883},"topic":{"type":"string","title":"订阅主题","default":"edge/telemetry","maxLength":200},"clientId":{"type":"string","title":"客户端 ID","description":"留空时自动生成","maxLength":128},"username":{"type":"string","title":"用户名","maxLength":256},"password":{"type":"string","title":"密码","format":"password","writeOnly":true,"maxLength":512},"qos":{"type":"integer","title":"订阅 QoS","enum":[0,1,2],"default":1,"enumNames":["0 - 至多一次","1 - 至少一次","2 - 仅一次"]},"useTls":{"type":"boolean","title":"启用 TLS","default":false}}}
                    """),
                CollectionProtocol.Mqtt,
                ValidateMqttDevice);
        drivers.RegisterSdk<OpcUaSdkDriverFactory>(
            new DriverDefinition(
                "opcua.client",
                "OPC UA Client",
                "opcua",
                DriverCapabilities.Read | DriverCapabilities.Subscription | DriverCapabilities.TcpTransport,
                1,
                """
                {"$schema":"https://json-schema.org/draft/2020-12/schema","type":"object","required":["address"],"properties":{"address":{"type":"string","title":"OPC UA 端点","description":"例如 opc.tcp://192.168.1.10:4840/UA/Server","maxLength":500},"useSecurity":{"type":"boolean","title":"启用安全连接","description":"使用服务端证书加密；未信任的服务端证书将被拒绝","default":true},"username":{"type":"string","title":"用户名","maxLength":256},"password":{"type":"string","title":"密码","format":"password","writeOnly":true,"maxLength":512}}}
                """),
            CollectionProtocol.OpcUa,
            ValidateOpcUaDevice);
    }

    private static string? ValidateModbusDevice(Device device)
    {
        if (string.IsNullOrWhiteSpace(device.Address))
            return "设备地址不能为空。";
        if (device.ModbusMode == ModbusConnectionMode.Tcp)
            return device.Port is < 1 or > 65535 ? "TCP 端口必须为 1 到 65535。" : null;
        if (device.ModbusMode != ModbusConnectionMode.Rtu)
            return "Modbus 通信方式无效。";
        if (device.ModbusBaudRate is < 50 or > 1_000_000)
            return "RTU 波特率必须为 50 到 1000000。";
        if (device.ModbusDataBits != 8)
            return "RTU 数据位固定为 8。";
        if (!Enum.IsDefined(device.ModbusParity) || !Enum.IsDefined(device.ModbusStopBits))
            return "RTU 校验位或停止位无效。";
        return null;
    }

    private static string? ValidateMqttDevice(Device device)
    {
        if (string.IsNullOrWhiteSpace(device.Address)) return "MQTT Broker 地址不能为空。";
        if (device.Port is < 1 or > 65535) return "MQTT Broker 端口必须为 1 到 65535。";
        var endpoint = device.Address.Contains("://", StringComparison.Ordinal) ? device.Address : $"mqtt://{device.Address}";
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            (uri.Scheme != "mqtt" && uri.Scheme != "mqtts") ||
            string.IsNullOrWhiteSpace(uri.Host) || uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.UserInfo))
            return "MQTT Broker 地址应为主机名、IP 地址或 mqtt(s)://host 格式。";
        try
        {
            var configuration = MqttSubscriptionConfiguration.Parse(device.Connection?.ConfigurationJson);
            if (!IsValidMqttTopicFilter(configuration.Topic))
                return "MQTT 订阅主题不能为空，且 +/# 通配符必须占用完整主题层级，# 只能出现在末尾。";
            if (configuration.Qos is < 0 or > 2) return "MQTT QoS 必须为 0、1 或 2。";
            if (!string.IsNullOrWhiteSpace(configuration.Password) && string.IsNullOrWhiteSpace(configuration.Username))
                return "填写 MQTT 密码时必须同时填写用户名。";
        }
        catch (System.Text.Json.JsonException)
        {
            return "MQTT 驱动配置 JSON 无效。";
        }
        return null;
    }

    private static string? ValidateOpcUaDevice(Device device)
    {
        if (!Uri.TryCreate(device.Address, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "opc.tcp", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return "OPC UA 端点应为完整的 opc.tcp://主机:端口/路径 地址。";

        try
        {
            var configuration = OpcUaSubscriptionConfiguration.Parse(device.Connection?.ConfigurationJson);
            if (!string.IsNullOrWhiteSpace(configuration.Password) && string.IsNullOrWhiteSpace(configuration.Username))
                return "填写 OPC UA 密码时必须同时填写用户名。";
        }
        catch (System.Text.Json.JsonException)
        {
            return "OPC UA 驱动配置 JSON 无效。";
        }

        return null;
    }

    private static bool IsValidMqttTopicFilter(string topic)
    {
        if (string.IsNullOrWhiteSpace(topic) || topic.Contains('\0')) return false;
        var levels = topic.Split('/');
        for (var i = 0; i < levels.Length; i++)
        {
            if (levels[i].Contains('#') && (levels[i] != "#" || i != levels.Length - 1)) return false;
            if (levels[i].Contains('+') && levels[i] != "+") return false;
        }
        return true;
    }
}
