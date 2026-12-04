using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;

namespace EdgeGateway.Application.Abstractions.Persistence;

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
