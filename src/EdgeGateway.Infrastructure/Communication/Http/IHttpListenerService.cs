// 业务说明：定义 HTTP 主动上报入口的处理边界，使 WebApi 中间件不依赖监听服务的具体实现。
namespace EdgeGateway.Infrastructure.Communication.Http;
/// <summary>
/// 编排网关设备接入、运行管理与数据服务的业务操作，保证校验、状态变更及外部调用按既定顺序完成。
/// </summary>

public interface IHttpListenerService
{
    void RegisterEndpoint(string path, object owner, bool allowAnonymous);
    void UpdateData(string path, object owner, string jsonData);
    Task StopAsync(string path, object owner);
}
