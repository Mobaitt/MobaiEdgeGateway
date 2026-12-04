namespace EdgeGateway.Infrastructure.Communication.Http;

public interface IHttpListenerService
{
    void RegisterEndpoint(string path);
    void UpdateData(string path, string jsonData);
    Task StopAsync(string path);
}
