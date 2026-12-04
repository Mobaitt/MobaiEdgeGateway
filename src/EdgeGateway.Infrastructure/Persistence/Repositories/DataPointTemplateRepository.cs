using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

public sealed class DataPointTemplateRepository(GatewayDbContext db) : IDataPointTemplateRepository
{
    public Task<List<DataPointTemplate>> GetAllAsync(CollectionProtocol? protocol = null) =>
        Query(protocol).OrderBy(template => template.Name).ToListAsync();

    public async Task<DataPointTemplate?> GetByIdAsync(int id, CancellationToken cancellationToken = default) =>
        await db.DataPointTemplates.FindAsync([id], cancellationToken);

    public async Task<(List<DataPointTemplate> Items, int Total)> GetPagedAsync(int page, int pageSize, string? search, CollectionProtocol? protocol)
    {
        var query = Query(protocol);
        if (!string.IsNullOrWhiteSpace(search))
            query = query.Where(template => template.Name.Contains(search) || (template.Description != null && template.Description.Contains(search)));
        var total = await query.CountAsync();
        return (await query.OrderByDescending(template => template.UpdatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(), total);
    }

    public Task<bool> NameExistsAsync(string name, int? excludingId = null, CancellationToken cancellationToken = default) =>
        db.DataPointTemplates.AnyAsync(template => template.Name == name && (!excludingId.HasValue || template.Id != excludingId), cancellationToken);

    public async Task AddAsync(DataPointTemplate template, CancellationToken cancellationToken = default)
    {
        db.DataPointTemplates.Add(template);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateAsync(DataPointTemplate template, CancellationToken cancellationToken = default)
    {
        db.Entry(template).State = EntityState.Modified;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(DataPointTemplate template, CancellationToken cancellationToken = default)
    {
        db.DataPointTemplates.Remove(template);
        await db.SaveChangesAsync(cancellationToken);
    }

    private IQueryable<DataPointTemplate> Query(CollectionProtocol? protocol) =>
        db.DataPointTemplates.AsNoTracking().Where(template => !protocol.HasValue || template.Protocol == protocol);
}
