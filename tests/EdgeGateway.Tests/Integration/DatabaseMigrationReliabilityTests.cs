// 业务说明：验证 SQLite 旧配置升级前备份、Modbus 地址迁移以及失败后的原库恢复。
using EdgeGateway.Domain.DataPoints;
using EdgeGateway.Domain.Devices;
using EdgeGateway.Application.Exceptions;
using EdgeGateway.Application.Abstractions.Persistence;
using EdgeGateway.Application.Sending;
using EdgeGateway.Application.Sending.Models;
using EdgeGateway.Domain.Channels;
using EdgeGateway.Host;
using EdgeGateway.Infrastructure.Persistence.Sqlite;
using EdgeGateway.WebApi.Operations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace EdgeGateway.Tests.Integration;

/// <summary>覆盖旧数据库升级成功、备份保留和迁移失败回滚后的数据一致性。</summary>
public sealed class DatabaseMigrationReliabilityTests
{
    [Fact]
    public async Task LegacyControlPermissions_AreDisabledOnceAndLegacyColumnsRemainIgnored()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "gateway.db");
        try
        {
            await using var services = CreateServices(databasePath);
            int pointId;
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
                await db.Database.EnsureCreatedAsync();
                var device = new Device
                {
                    Code = "legacy-policy-device",
                    Name = "旧版控制策略设备",
                    Protocol = CollectionProtocol.Simulator,
                    IsEnabled = true
                };
                var point = new DataPoint
                {
                    Device = device,
                    Name = "旧版可控点位",
                    Tag = "legacy.controlled.point",
                    Address = "1",
                    DataType = DataValueType.Int16,
                    RegisterLength = 1,
                    IsEnabled = true,
                    IsControllable = true,
                    ControlPolicyVersion = 1
                };
                db.DataPoints.Add(point);
                await db.SaveChangesAsync();
                pointId = point.Id;

                // 模拟升级前数据库仍含有已废弃的人工控制确认字段。
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DataPoints\" ADD COLUMN \"ControlPolicyConfirmed\" INTEGER NOT NULL DEFAULT 1");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DataPoints\" ADD COLUMN \"ControlPolicyFingerprint\" TEXT NULL");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DataPoints\" ADD COLUMN \"ControlPolicyConfirmedBy\" TEXT NULL");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DataPoints\" ADD COLUMN \"ControlPolicyConfirmedAt\" TEXT NULL");

                // 用已有实体表删去尚需兼容的配置列，验证初始化仍可补齐业务字段。
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DataPoints\" DROP COLUMN \"ControlPolicyVersion\"");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DataPoints\" DROP COLUMN \"ControlMin\"");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DataPoints\" DROP COLUMN \"ControlMax\"");
                await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"DataPoints\" DROP COLUMN \"ControlTolerance\"");
            }

            SqliteConnection.ClearAllPools();
            await services.InitializeDatabaseAsync();
            await services.InitializeDatabaseAsync();

            await using var verifyScope = services.CreateAsyncScope();
            var migrated = await verifyScope.ServiceProvider.GetRequiredService<GatewayDbContext>()
                .DataPoints.AsNoTracking().SingleAsync(point => point.Id == pointId);
            Assert.False(migrated.IsControllable);
            Assert.Equal(0, migrated.ControlPolicyVersion);
            Assert.Null(migrated.ControlMin);
            Assert.Null(migrated.ControlMax);
            Assert.Null(migrated.ControlTolerance);
            Assert.Single(Directory.GetFiles(directory, "gateway.db.before-migration-*.bak"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyRtuConfiguration_PreservesDevicePointAndSlaveIdentity()
    {
        await using var context = await GatewayTestContext.CreateAsync();
        var firstDevice = CreateLegacyRtuDevice("COM3", "legacy-rtu-one", "旧版 RTU 一号");
        var secondDevice = CreateLegacyRtuDevice(@"\\.\com003", "legacy-rtu-two", "旧版 RTU 二号");
        var firstPoint = CreateModbusPoint(firstDevice, "legacy.rtu.one", slaveId: 1);
        var secondPoint = CreateModbusPoint(secondDevice, "legacy.rtu.two", slaveId: 2);
        context.Db.Devices.AddRange(firstDevice, secondDevice);
        context.Db.DataPoints.AddRange(firstPoint, secondPoint);
        await context.Db.SaveChangesAsync();
        var deviceIds = new[] { firstDevice.Id, secondDevice.Id };
        var pointIds = new[] { firstPoint.Id, secondPoint.Id };

        await ConnectionMigration.ApplyAsync(context.Db);

        context.Db.ChangeTracker.Clear();
        var migratedDevices = await context.Db.Devices
            .Include(device => device.Connection)
            .Include(device => device.DataPoints)
            .Where(device => deviceIds.Contains(device.Id))
            .OrderBy(device => device.Id)
            .ToListAsync();
        Assert.Equal(deviceIds.Order(), migratedDevices.Select(device => device.Id));
        Assert.All(migratedDevices, device => Assert.NotNull(device.Connection));
        Assert.Equal(migratedDevices[0].ConnectionId, migratedDevices[1].ConnectionId);
        Assert.Equal("COM3", migratedDevices[0].Connection!.Address);
        Assert.Equal(pointIds.Order(), migratedDevices.SelectMany(device => device.DataPoints).Select(point => point.Id).Order());
        Assert.Equal(new byte?[] { 1, 2 }, migratedDevices.SelectMany(device => device.DataPoints).Select(point => point.ModbusSlaveId).Order());
    }

    [Fact]
    public async Task FreshFileDatabase_AndRepeatedStartupAreIdempotent()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "gateway.db");
        try
        {
            await using var services = CreateServices(databasePath);
            await services.InitializeDatabaseAsync();
            var first = await CountConfiguredDevicesAsync(services);

            int authorizedPointId;
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
                var device = await db.Devices.OrderBy(item => item.Id).FirstAsync();
                var point = new DataPoint
                {
                    DeviceId = device.Id,
                    Name = "首次启动后显式授权",
                    Tag = "startup.explicit.authorization",
                    Address = "40001",
                    DataType = DataValueType.Int16,
                    RegisterLength = 1,
                    IsEnabled = true,
                    IsControllable = true
                };
                db.DataPoints.Add(point);
                await db.SaveChangesAsync();
                authorizedPointId = point.Id;
            }

            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
                db.ControlCommandAudits.Add(new ControlCommandAudit
                {
                    CommandId = "interrupted-command-1",
                    DeviceId = 101,
                    DataPointId = 202,
                    Tag = "sample.point",
                    Actor = "operator",
                    RequestFingerprint = new string('A', 64),
                    Status = "Writing"
                });
                await db.SaveChangesAsync();
            }

            await services.InitializeDatabaseAsync();
            var second = await CountConfiguredDevicesAsync(services);
            await using (var scope = services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
                var recovered = await db.ControlCommandAudits.AsNoTracking().SingleAsync();
                var authorized = await db.DataPoints.AsNoTracking().SingleAsync(point => point.Id == authorizedPointId);
                Assert.Equal("Unknown", recovered.Status);
                Assert.Equal("PROCESS_RESTARTED_DURING_WRITE", recovered.FailureCode);
                Assert.Contains("设备是否执行未知", recovered.FailureMessage);
                // 一次性兼容迁移完成后，后续重启不会撤销管理员新授予的开关状态。
                Assert.True(authorized.IsControllable);
            }

            Assert.Equal(first, second);
            Assert.Empty(Directory.GetFiles(directory, "gateway.db.before-migration-*.bak"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ConfigurationSave_CoexistsWithReaderAndReportsCompetingWriter()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "gateway.db");
        try
        {
            await using var services = CreateServices(databasePath);
            await services.InitializeDatabaseAsync();
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
            db.Database.SetCommandTimeout(1);
            var point = await db.DataPoints.OrderBy(point => point.Id).FirstAsync();

            await using var otherConnection = new SqliteConnection($"Data Source={databasePath};Pooling=False");
            await otherConnection.OpenAsync();
            await using (var readerTransaction = otherConnection.BeginTransaction(deferred: true))
            {
                await using var currentName = otherConnection.CreateCommand();
                currentName.Transaction = readerTransaction;
                currentName.CommandText = "SELECT Name FROM DataPoints WHERE Id = $id";
                currentName.Parameters.AddWithValue("$id", point.Id);
                var initialName = await currentName.ExecuteScalarAsync();

                point.Name = "Updated while reader is active";
                await db.SaveChangesAsync();
                Assert.Equal(initialName, await currentName.ExecuteScalarAsync());
            }

            await using (var writerTransaction = otherConnection.BeginTransaction())
            {
                point.Name = "Updated after competing writer";
                await Assert.ThrowsAsync<GatewayStorageBusyException>(() => db.SaveChangesAsync());
            }

            await db.SaveChangesAsync();
            var savedName = await db.DataPoints.AsNoTracking()
                .Where(candidate => candidate.Id == point.Id).Select(candidate => candidate.Name).SingleAsync();
            Assert.Equal(point.Name, savedName);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>验证配置库 BeginTransaction 遇到 BUSY 时不删除通道配置，也不终结独立可靠队列。</summary>
    [Fact]
    public async Task ChannelDeleteBeginTransactionBusy_PreservesConfigurationAndReliableQueue()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "gateway.db");
        try
        {
            await using var services = CreateServices(databasePath, busyTimeoutSeconds: 1);
            await services.InitializeDatabaseAsync();
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
            var channel = new Channel
            {
                Code = "busy-delete-channel",
                Name = "写锁保护通道",
                Protocol = SendProtocol.Mqtt,
                Endpoint = "mqtt://127.0.0.1:1",
                MqttTopic = "gateway/test",
                MqttQos = 1,
                IsEnabled = false,
                EnableOfflineStorage = true
            };
            db.Channels.Add(channel);
            await db.SaveChangesAsync();

            var store = services.GetRequiredService<IReliableMessageStore>();
            await store.InitializeAsync();
            var channelVersion = ChannelConfigurationVersion.Compute(channel);
            var generation = await store.ActivateChannelGenerationAsync(channel.Id, channelVersion);
            var now = DateTimeOffset.UtcNow;
            Assert.True(await store.EnqueueAsync(new ReliableQueueMessage
            {
                MessageId = $"busy-delete-{Guid.NewGuid():N}",
                ChannelId = channel.Id,
                ChannelVersion = channelVersion,
                ChannelGeneration = generation,
                Payload = "{}",
                CreatedAt = now,
                ExpiresAt = now.AddHours(1)
            }, 1024 * 1024, TimeSpan.FromDays(7)));

            await using var competingWriter = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Pooling = false,
                DefaultTimeout = 1
            }.ToString());
            await competingWriter.OpenAsync();
            await using var writerTransaction = competingWriter.BeginTransaction();

            var management = scope.ServiceProvider.GetRequiredService<EdgeGateway.Application.Devices.DeviceManagementService>();
            await Assert.ThrowsAsync<GatewayStorageBusyException>(() => management.DeleteChannelAsync(channel.Id));

            await writerTransaction.RollbackAsync();
            var persisted = await db.Channels.AsNoTracking().SingleAsync(item => item.Id == channel.Id);
            Assert.Equal(channel.Code, persisted.Code);
            Assert.Equal(0, await db.ChannelConfigurationOperations.CountAsync());
            var queue = await store.GetStatisticsAsync();
            Assert.Equal(1, queue.PendingCount);
            Assert.Equal(0, queue.ExpiredCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SqliteBackupAndRestorePreserveCommittedRows()
    {
        var directory = CreateTemporaryDirectory();
        var sourcePath = Path.Combine(directory, "source.db");
        var backupPath = Path.Combine(directory, "backup.db");
        var restoredPath = Path.Combine(directory, "restored.db");
        try
        {
            await using (var source = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = sourcePath, Pooling = false }.ToString()))
            {
                await source.OpenAsync();
                await using var command = source.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE Samples (Id INTEGER PRIMARY KEY, Value TEXT NOT NULL); INSERT INTO Samples VALUES (1, '已提交遥测');";
                await command.ExecuteNonQueryAsync();
            }

            Assert.Equal(0, await SqliteBackupCommand.ExecuteAsync(["--backup-db", sourcePath, backupPath]));
            Assert.Equal(0, await SqliteRestoreCommand.ExecuteAsync(["--restore-db", backupPath, restoredPath]));

            await using var restored = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = restoredPath, Pooling = false }.ToString());
            await restored.OpenAsync();
            await using var verify = restored.CreateCommand();
            verify.CommandText = "SELECT Value FROM Samples WHERE Id = 1";
            Assert.Equal("已提交遥测", await verify.ExecuteScalarAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyModbusDatabase_IsBackedUpAndUpgradedWithoutLosingPointAddress()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "gateway.db");
        try
        {
            await using var services = CreateServices(databasePath);
            await CreateLegacyModbusSchemaAsync(services, bitIndex: 4);

            await services.InitializeDatabaseAsync();
            // 再次启动代表升级后的程序重开数据库，必须保持结构和点位映射不变。
            await services.InitializeDatabaseAsync();

            var backups = Directory.GetFiles(directory, "gateway.db.before-migration-*.bak");
            Assert.Single(backups);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
            var point = await db.DataPoints.AsNoTracking().SingleAsync();
            Assert.Equal("40002.4", point.Address);
            Assert.Equal(0L, await CountLegacyModbusColumnsAsync(db));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidLegacyBit_RestoresPreMigrationDatabaseAndLegacyData()
    {
        var directory = CreateTemporaryDirectory();
        var databasePath = Path.Combine(directory, "gateway.db");
        try
        {
            await using var services = CreateServices(databasePath);
            await CreateLegacyModbusSchemaAsync(services, bitIndex: 99);

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => services.InitializeDatabaseAsync());
            Assert.Contains("已从迁移前一致性备份恢复", failure.Message);
            var backup = Assert.Single(Directory.GetFiles(directory, "gateway.db.before-migration-*.bak"));
            Assert.True(new FileInfo(backup).Length > 0);

            SqliteConnection.ClearAllPools();
            await using var restored = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
            await restored.OpenAsync();
            await using var command = restored.CreateCommand();
            command.CommandText = "SELECT Address, ModbusBitIndex FROM DataPoints";
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("1", reader.GetString(0));
            Assert.Equal(99, reader.GetInt32(1));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static ServiceProvider CreateServices(string databasePath, int busyTimeoutSeconds = 5)
    {
        var collection = new ServiceCollection();
        collection.AddLogging();
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            DefaultTimeout = busyTimeoutSeconds
        }.ToString();
        collection.AddEdgeGateway(databasePath, databaseConnectionString: connectionString);
        return collection.BuildServiceProvider();
    }

    private static Device CreateLegacyRtuDevice(string address, string code, string name) => new()
    {
        Code = code,
        Name = name,
        Protocol = CollectionProtocol.Modbus,
        ModbusMode = EdgeGateway.Domain.Modbus.ModbusConnectionMode.Rtu,
        Address = address,
        ModbusBaudRate = 9600,
        ModbusDataBits = 8,
        ModbusParity = EdgeGateway.Domain.Modbus.ModbusParity.None,
        ModbusStopBits = EdgeGateway.Domain.Modbus.ModbusStopBits.One,
        IsEnabled = true
    };

    private static DataPoint CreateModbusPoint(Device device, string tag, byte slaveId) => new()
    {
        Device = device,
        Name = tag,
        Tag = tag,
        Address = "40001",
        DataType = DataValueType.Int16,
        RegisterLength = 1,
        ModbusSlaveId = slaveId,
        IsEnabled = true
    };

    private static async Task CreateLegacyModbusSchemaAsync(IServiceProvider services, int bitIndex)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        await db.Database.EnsureCreatedAsync();
        var device = new Device
        {
            Code = "legacy-modbus-device",
            Name = "旧版 Modbus 设备",
            Protocol = CollectionProtocol.Modbus,
            Address = "127.0.0.1",
            Port = 502,
            IsEnabled = true
        };
        db.DataPoints.Add(new DataPoint
        {
            Device = device,
            Name = "旧版寄存器点位",
            Tag = "legacy.modbus.point",
            Address = "1",
            DataType = DataValueType.Int16,
            RegisterLength = 1,
            IsEnabled = true
        });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE DataPoints ADD COLUMN ModbusFunctionCode INTEGER NOT NULL DEFAULT 3; ALTER TABLE DataPoints ADD COLUMN ModbusBitIndex INTEGER NULL;");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE DataPoints SET ModbusBitIndex = {bitIndex}");
        await db.Database.CloseConnectionAsync();
    }

    private static async Task<int> CountConfiguredDevicesAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<GatewayDbContext>().Devices.CountAsync();
    }

    private static async Task<long> CountLegacyModbusColumnsAsync(GatewayDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('DataPoints') WHERE name IN ('ModbusFunctionCode','ModbusBitIndex')";
        var count = Convert.ToInt64(await command.ExecuteScalarAsync());
        await db.Database.CloseConnectionAsync();
        return count;
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gateway-migration-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
