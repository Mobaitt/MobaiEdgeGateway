// 业务说明：本持久化模块将设备配置、运行状态与生命周期映射到 SQLite 数据，负责查询、事务、迁移或恢复，不改变领域业务语义。
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Repositories;

/// <summary>
/// 设备仓储实现（EF Core + SQLite）
/// </summary>
public class DeviceRepository : IDeviceRepository
{
    private readonly GatewayDbContext _db;

    public DeviceRepository(GatewayDbContext db) => _db = db;

    /// <inheritdoc/>
    public async Task<Device?> GetByIdAsync(int id) =>
        await _db.Devices
            .Include(d => d.DataPoints)
            .Include(d => d.Connection)
            .FirstOrDefaultAsync(d => d.Id == id);

    /// <summary>以无跟踪查询读取设备和物理连接最新配置，供控制快照及二次版本校验使用。</summary>
    public Task<Device?> GetFreshByIdAsync(int id, CancellationToken cancellationToken = default) =>
        _db.Devices.AsNoTracking()
            .Include(device => device.Connection)
            .SingleOrDefaultAsync(device => device.Id == id, cancellationToken);

    /// <inheritdoc/>
    public async Task<IEnumerable<Device>> GetAllAsync() =>
        await _db.Devices
            .Include(d => d.DataPoints)
            .Include(d => d.Connection)
            .ToListAsync();

    /// <inheritdoc/>
    public async Task<IEnumerable<Device>> GetEnabledAsync() =>
        await _db.Devices
            .Include(d => d.DataPoints.Where(dp => dp.IsEnabled))
            .Include(d => d.Connection)
            .Where(d => d.IsEnabled)
            .ToListAsync();

    /// <inheritdoc/>
    public async Task<Device?> GetByIdWithDetailsAsync(int id) =>
        await _db.Devices
            .Include(d => d.DataPoints)
            .Include(d => d.Connection)
            .FirstOrDefaultAsync(d => d.Id == id);

    /// <inheritdoc/>
    public async Task<Device> AddAsync(Device device)
    {
        device.CreatedAt = DateTime.UtcNow;
        device.UpdatedAt = DateTime.UtcNow;
        _db.Devices.Add(device);
        await _db.SaveChangesAsync();
        return device;
    }

    /// <inheritdoc/>
    public async Task UpdateAsync(Device device)
    {
        var oldConnectionId = await _db.Devices.AsNoTracking()
            .Where(d => d.Id == device.Id)
            .Select(d => d.ConnectionId)
            .FirstOrDefaultAsync();
        device.UpdatedAt = DateTime.UtcNow;
        _db.Devices.Update(device);
        await _db.SaveChangesAsync();
        if (oldConnectionId.HasValue && oldConnectionId != device.ConnectionId)
            await RemoveUnusedConnectionAsync(oldConnectionId.Value);
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(int id)
    {
        var device = await _db.Devices.FindAsync(id);
        if (device != null)
        {
            var connectionId = device.ConnectionId;
            _db.Devices.Remove(device);
            await _db.SaveChangesAsync();
            if (connectionId.HasValue)
                await RemoveUnusedConnectionAsync(connectionId.Value);
        }
    }

    private async Task RemoveUnusedConnectionAsync(int connectionId)
    {
        if (await _db.Devices.AnyAsync(d => d.ConnectionId == connectionId))
            return;

        var connection = await _db.Connections.FindAsync(connectionId);
        if (connection is null)
            return;

        _db.Connections.Remove(connection);
        await _db.SaveChangesAsync();
    }
}
