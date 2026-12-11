// 业务说明：封装升级清单、签名和密钥标识，使代理能够校验任务来源及内容完整性。
namespace EdgeGateway.WebApi.Contracts.Gateway;
/// <summary>
/// 定义网关设备接入、运行管理与数据服务的接口数据模型，隔离 HTTP 传输格式与领域实体。
/// </summary>

public sealed record GatewayUpdateEnvelope(string ReleaseId, string SignedPayloadBase64, string SignatureBase64, string Status);
