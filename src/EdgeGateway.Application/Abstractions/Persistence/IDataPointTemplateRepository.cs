// 业务说明：本契约模块声明点位模板的定义、应用与维护所依赖的接口边界，使应用业务不直接依赖具体协议或存储实现。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;

namespace EdgeGateway.Application.Abstractions.Persistence;
/// <summary>
/// 实现点位模板的定义、应用与维护的持久化查询与更新，供应用层按业务边界访问数据。
/// </summary>

public interface IDataPointTemplateRepository
{
    Task<List<DataPointTemplate>> GetAllAsync(CollectionProtocol? protocol = null);
    Task<DataPointTemplate?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<(List<DataPointTemplate> Items, int Total)> GetPagedAsync(int page, int pageSize, string? search, CollectionProtocol? protocol);
    Task<bool> NameExistsAsync(string name, int? excludingId = null, CancellationToken cancellationToken = default);
    Task AddAsync(DataPointTemplate template, CancellationToken cancellationToken = default);
    Task UpdateAsync(DataPointTemplate template, CancellationToken cancellationToken = default);
    Task DeleteAsync(DataPointTemplate template, CancellationToken cancellationToken = default);
}
