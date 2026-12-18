// 业务说明：创建或升级网关 SQLite 配置库，按版本迁移旧表并保留已有设备、点位、通道和规则数据。
using EdgeGateway.Domain.Rules;
using EdgeGateway.Application.Configuration;
using EdgeGateway.Application.Abstractions.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;
/// <summary>
/// 在应用启动时检查并补齐 SQLite 数据库结构和历史迁移。
/// </summary>

public static class DatabaseInitializationExtensions
{
    /// <summary>
    /// 确保数据库已创建，并在启动时按实体定义补齐缺失字段。
    /// </summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();
        var migrationBackup = await CreateMigrationBackupIfRequiredAsync(db);

        try
        {
        await db.Database.EnsureCreatedAsync();

        var reliableMessageStore = scope.ServiceProvider.GetRequiredService<IReliableMessageStore>();
        await reliableMessageStore.InitializeAsync();

        // 以幂等表升级既有配置库；重启时未完成写入的命令改记为 Unknown，绝不自动重放设备控制。
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "ControlCommandAudits" (
                "CommandId" TEXT NOT NULL CONSTRAINT "PK_ControlCommandAudits" PRIMARY KEY,
                "GatewayId" TEXT NULL,
                "DeviceId" INTEGER NOT NULL,
                "DataPointId" INTEGER NOT NULL,
                "Tag" TEXT NOT NULL,
                "Actor" TEXT NOT NULL,
                "RequestFingerprint" TEXT NOT NULL,
                "TargetFingerprint" TEXT NULL,
                "TargetValueJson" TEXT NULL,
                "Status" TEXT NOT NULL,
                "ResultValueJson" TEXT NULL,
                "FailureCode" TEXT NULL,
                "FailureMessage" TEXT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ControlCommandAudits_CreatedAt"
                ON "ControlCommandAudits" ("CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_ControlCommandAudits_DeviceId_DataPointId_CreatedAt"
                ON "ControlCommandAudits" ("DeviceId", "DataPointId", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_ControlCommandAudits_GatewayId_CreatedAt"
                ON "ControlCommandAudits" ("GatewayId", "CreatedAt");
            UPDATE "ControlCommandAudits"
            SET "Status" = 'Unknown', "FailureCode" = 'PROCESS_RESTARTED_DURING_WRITE',
                "FailureMessage" = '进程在命令完成前退出，设备是否执行未知；请先读取现场值。',
                "UpdatedAt" = CURRENT_TIMESTAMP
            WHERE "Status" = 'Writing';
            """);

        // 旧版配置库不会由 EnsureCreated 自动新增表，运行时恢复记录必须显式幂等创建。
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "ChannelConfigurationOperations" (
                "OperationId" TEXT NOT NULL CONSTRAINT "PK_ChannelConfigurationOperations" PRIMARY KEY,
                "ChannelId" INTEGER NOT NULL,
                "OperationType" TEXT NOT NULL,
                "OldFingerprint" TEXT NULL,
                "NewFingerprint" TEXT NULL,
                "Status" TEXT NOT NULL,
                "Attempts" INTEGER NOT NULL DEFAULT 0,
                "LastFailure" TEXT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ChannelConfigurationOperations_Status_CreatedAt"
                ON "ChannelConfigurationOperations" ("Status", "CreatedAt");
            CREATE INDEX IF NOT EXISTS "IX_ChannelConfigurationOperations_ChannelId"
                ON "ChannelConfigurationOperations" ("ChannelId");
            """);

        // EnsureCreated 不会为已存在的旧数据库补建新表。
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "DataPointTemplates" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_DataPointTemplates" PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL,
                "Description" TEXT NULL,
                "Protocol" INTEGER NOT NULL,
                "PointsJson" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_DataPointTemplates_Name"
                ON "DataPointTemplates" ("Name");
            """);

        // EnsureCreated does not add new tables to an existing database.
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "Connections" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK_Connections" PRIMARY KEY AUTOINCREMENT,
                "Name" TEXT NOT NULL,
                "Protocol" INTEGER NOT NULL,
                "IsEnabled" INTEGER NOT NULL DEFAULT 1,
                "TimeoutMs" INTEGER NOT NULL DEFAULT 5000,
                "ConfigurationVersion" INTEGER NOT NULL DEFAULT 1,
                "ModbusMode" INTEGER NOT NULL DEFAULT 0,
                "Address" TEXT NOT NULL,
                "Port" INTEGER NULL,
                "ModbusBaudRate" INTEGER NOT NULL DEFAULT 9600,
                "ModbusDataBits" INTEGER NOT NULL DEFAULT 8,
                "ModbusParity" INTEGER NOT NULL DEFAULT 0,
                "ModbusStopBits" INTEGER NOT NULL DEFAULT 1,
                "CreatedAt" TEXT NOT NULL,
                "UpdatedAt" TEXT NOT NULL
            );
            """);

        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "ManagedGateways" (
                "GatewayId" TEXT NOT NULL CONSTRAINT "PK_ManagedGateways" PRIMARY KEY,
                "Name" TEXT NOT NULL,
                "Version" TEXT NOT NULL,
                "LastHeartbeatAt" TEXT NOT NULL,
                "TotalDevices" INTEGER NOT NULL,
                "EnabledDevices" INTEGER NOT NULL,
                "TotalChannels" INTEGER NOT NULL,
                "EnabledChannels" INTEGER NOT NULL,
                "TotalDataPoints" INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS "IX_ManagedGateways_LastHeartbeatAt"
                ON "ManagedGateways" ("LastHeartbeatAt");
            """);

        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "GatewayUpdateReleases" (
                "ReleaseId" TEXT NOT NULL CONSTRAINT "PK_GatewayUpdateReleases" PRIMARY KEY,
                "Version" TEXT NOT NULL,
                "ImageReference" TEXT NOT NULL,
                "Digest" TEXT NOT NULL,
                "ReleaseNotes" TEXT NOT NULL,
                "CreatedAt" TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS "GatewayUpdateAssignments" (
                "GatewayId" TEXT NOT NULL CONSTRAINT "PK_GatewayUpdateAssignments" PRIMARY KEY,
                "ReleaseId" TEXT NOT NULL,
                "SignedPayloadBase64" TEXT NOT NULL,
                "SignatureBase64" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "StatusMessage" TEXT NULL,
                "UpdatedAt" TEXT NOT NULL,
                CONSTRAINT "FK_GatewayUpdateAssignments_GatewayUpdateReleases_ReleaseId"
                    FOREIGN KEY ("ReleaseId") REFERENCES "GatewayUpdateReleases" ("ReleaseId") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS "IX_GatewayUpdateAssignments_ReleaseId"
                ON "GatewayUpdateAssignments" ("ReleaseId");
            """);

        // Remove the retired data-pipeline feature and its persisted drafts/releases/audit data.
        await db.Database.ExecuteSqlRawAsync(
            """
            DROP TABLE IF EXISTS "DataPipelineAudits";
            DROP TABLE IF EXISTS "DataPipelineReleases";
            DROP TABLE IF EXISTS "DataPipelines";
            """);

        // 保留历史特殊迁移，处理旧字段升级为新结构。
        await MigrateDataPointIdColumnAsync(db);

        await LegacyVirtualNodeMigration.ApplyAsync(db);

        // 根据实体定义自动补齐缺失列。
        await SyncEntityColumnsAsync(db);
        // 旧库的 IsControllable 不能证明物理目标已复核；一次性撤销旧授权并留下幂等迁移标记。
        await db.Database.ExecuteSqlRawAsync(
            """
            CREATE TABLE IF NOT EXISTS "GatewayDataMigrations" (
                "MigrationId" TEXT NOT NULL CONSTRAINT "PK_GatewayDataMigrations" PRIMARY KEY,
                "AppliedAt" TEXT NOT NULL
            );
            """);
        await using (var migration = await db.Database.BeginTransactionAsync())
        {
            var inserted = await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"GatewayDataMigrations\" (\"MigrationId\", \"AppliedAt\") " +
                "SELECT '20261218_ResetLegacyControlPermissions', CURRENT_TIMESTAMP " +
                "WHERE NOT EXISTS (SELECT 1 FROM \"GatewayDataMigrations\" WHERE \"MigrationId\" = '20261218_ResetLegacyControlPermissions')");
            if (inserted == 1)
                await db.Database.ExecuteSqlRawAsync("UPDATE \"DataPoints\" SET \"IsControllable\" = 0 WHERE \"IsControllable\" <> 0");
            await migration.CommitAsync();
        }
        // 本地旧审计库升级时绑定当前网关身份；新查询始终按网关 ID 做精确过滤。
        var gatewayId = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<GatewayOptions>>()
            .Value.Identity.Id;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"ControlCommandAudits\" SET \"GatewayId\" = {gatewayId} WHERE \"GatewayId\" IS NULL");
        await MigrateStableDriverIdsAsync(db);
        await db.Database.ExecuteSqlRawAsync(
            "CREATE INDEX IF NOT EXISTS \"IX_Devices_ConnectionId\" ON \"Devices\" (\"ConnectionId\")");
        await ConnectionMigration.ApplyAsync(db);
        await ModbusAddressMigration.ApplyAsync(db);
        await ModbusBitAddressMigration.ApplyAsync(db);
        await MigratePointTransformsAsync(db);

        var seeder = scope.ServiceProvider.GetRequiredService<DatabaseSeeder>();
        await seeder.InitializeTestDataAsync();
        }
        catch (Exception migrationError)
        {
            if (migrationBackup is null)
                throw;

            try
            {
                await RestoreMigrationBackupAsync(db, migrationBackup);
            }
            catch (Exception restoreError)
            {
                throw new AggregateException(
                    $"数据库升级失败，且无法从迁移前备份恢复。备份位置：{migrationBackup}",
                    migrationError,
                    restoreError);
            }

            throw new InvalidOperationException(
                $"数据库升级失败，已从迁移前一致性备份恢复。备份位置：{migrationBackup}",
                migrationError);
        }

        await TryEnableConfigurationWalAsync(db, scope.ServiceProvider.GetRequiredService<ILogger<GatewayDbContext>>());
    }

    private static async Task TryEnableConfigurationWalAsync(GatewayDbContext db, ILogger logger)
    {
        if (db.Database.GetDbConnection() is not SqliteConnection connection)
            return;

        var settings = new SqliteConnectionStringBuilder(connection.ConnectionString);
        if (settings.Mode is SqliteOpenMode.Memory or SqliteOpenMode.ReadOnly ||
            string.IsNullOrWhiteSpace(settings.DataSource) ||
            settings.DataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            await db.Database.OpenConnectionAsync();
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandTimeout = 5;
                command.CommandText = "PRAGMA journal_mode=WAL;";
                var mode = await command.ExecuteScalarAsync() as string;
                if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
                    logger.LogWarning("配置数据库无法启用 WAL，当前日志模式为 {JournalMode}", mode);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
        catch (SqliteException exception)
        {
            logger.LogWarning(exception, "配置数据库无法启用 WAL，本次沿用当前日志模式");
        }
    }

    private static async Task<string?> CreateMigrationBackupIfRequiredAsync(GatewayDbContext db)
    {
        if (db.Database.GetDbConnection() is not SqliteConnection connection ||
            string.IsNullOrWhiteSpace(connection.DataSource) ||
            connection.DataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase) ||
            connection.DataSource.Contains("mode=memory", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(connection.DataSource))
            return null;

        if (!await HasExistingTablesAsync(connection))
            return null;

        if (!await HasPendingSchemaChangesAsync(db))
            return null;

        var sourcePath = Path.GetFullPath(connection.DataSource);
        var backupPath = $"{sourcePath}.before-migration-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}.bak";
        var temporaryPath = $"{backupPath}.partial-{Guid.NewGuid():N}";
        try
        {
            using (File.Create(temporaryPath)) { }
            var sourceConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = sourcePath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = 30
            }.ToString();
            var backupConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = temporaryPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                DefaultTimeout = 30,
                Pooling = false
            }.ToString();

            await using (var source = new SqliteConnection(sourceConnectionString))
            await using (var destination = new SqliteConnection(backupConnectionString))
            {
                await source.OpenAsync();
                await destination.OpenAsync();
                source.BackupDatabase(destination);
                await VerifyDatabaseAsync(destination);
            }

            File.Move(temporaryPath, backupPath);
            Console.WriteLine($"数据库结构需要升级，迁移前一致性备份已创建：{backupPath}");
            return backupPath;
        }
        catch
        {
            try { File.Delete(temporaryPath); }
            catch (Exception cleanupError) { Console.Error.WriteLine($"清理未完成迁移备份失败：{cleanupError.Message}"); }
            throw;
        }
    }

    private static async Task<bool> HasExistingTablesAsync(SqliteConnection connection)
    {
        await using var probe = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = connection.DataSource,
            Mode = SqliteOpenMode.ReadOnly,
            DefaultTimeout = 5
        }.ToString());
        await probe.OpenAsync();
        await using var command = probe.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%')";
        return Convert.ToInt32(await command.ExecuteScalarAsync()) != 0;
    }

    private static async Task<bool> HasPendingSchemaChangesAsync(GatewayDbContext db)
    {
        foreach (var entityType in db.Model.GetEntityTypes())
        {
            if (entityType.IsOwned() || entityType.FindPrimaryKey() is null)
                continue;
            var tableName = entityType.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName))
                continue;
            var existing = await GetTableInfoAsync(db, tableName);
            if (existing.Count == 0)
                return true;

            var existingNames = existing.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var store = StoreObjectIdentifier.Table(tableName, entityType.GetSchema());
            if (entityType.GetProperties().Any(property => !property.IsPrimaryKey() &&
                    property.GetColumnName(store) is { Length: > 0 } columnName && !existingNames.Contains(columnName)))
                return true;
        }

        var dataPointColumns = await GetTableInfoAsync(db, "DataPoints");
        if (dataPointColumns.Any(column => column.Name is "ModbusFunctionCode" or "ModbusBitIndex"))
            return true;
        var mappingColumns = await GetTableInfoAsync(db, "ChannelDataPointMappings");
        if (mappingColumns.Any(column => column.Name.Equals("VirtualDataPointId", StringComparison.OrdinalIgnoreCase)))
            return true;

        var connection = db.Database.GetDbConnection();
        var openedConnection = connection.State != System.Data.ConnectionState.Open;
        if (openedConnection)
            await connection.OpenAsync();
        try
        {
            await using var legacyObjects = connection.CreateCommand();
            legacyObjects.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name IN ('VirtualDataPoints','DataPipelines','DataPipelineReleases','DataPipelineAudits'))";
            if (Convert.ToInt32(await legacyObjects.ExecuteScalarAsync()) != 0)
                return true;
        }
        finally
        {
            if (openedConnection)
                await connection.CloseAsync();
        }

        return false;
    }

    private static async Task RestoreMigrationBackupAsync(GatewayDbContext db, string backupPath)
    {
        var sourcePath = Path.GetFullPath(db.Database.GetDbConnection().DataSource);
        await db.Database.CloseConnectionAsync();
        SqliteConnection.ClearAllPools();
        File.Copy(backupPath, sourcePath, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" })
        {
            var sidecar = sourcePath + suffix;
            if (File.Exists(sidecar))
                File.Delete(sidecar);
        }
    }

    private static async Task VerifyDatabaseAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        await using var reader = await command.ExecuteReaderAsync();
        var resultFound = false;
        while (await reader.ReadAsync())
        {
            resultFound = true;
            if (!string.Equals(reader.GetString(0), "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("迁移前 SQLite 备份快速完整性检查失败。");
        }
        if (!resultFound)
            throw new InvalidDataException("迁移前 SQLite 备份未返回完整性检查结果。");
    }

    private static async Task MigrateStableDriverIdsAsync(GatewayDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync(
            """
            UPDATE "Devices"
            SET "DriverId" = CASE
                WHEN "Protocol" = 0 THEN 'simulator'
                WHEN "Protocol" = 1 AND "ModbusMode" = 1 THEN 'modbus.rtu'
                WHEN "Protocol" = 1 THEN 'modbus.tcp'
                WHEN "Protocol" = 2 THEN 'opcua.client'
                WHEN "Protocol" = 4 THEN 's7.client'
                WHEN "Protocol" = 5 THEN 'mqtt.client'
                ELSE ''
            END
            WHERE COALESCE("DriverId", '') = '';

            UPDATE "Connections"
            SET "DriverId" = CASE
                WHEN "Protocol" = 1 AND "ModbusMode" = 1 THEN 'modbus.rtu'
                WHEN "Protocol" = 1 THEN 'modbus.tcp'
                WHEN "Protocol" = 5 THEN 'mqtt.client'
                ELSE ''
            END
            WHERE COALESCE("DriverId", '') = '';
            """);
    }

    /// <summary>
    /// 迁移旧版 DataPointRules.DataPointId 到 DataPointIdsJson。
    /// </summary>
    private static async Task MigratePointTransformsAsync(GatewayDbContext db)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var rules = await db.DataPointRules.Where(r => r.Name == "点位解析：倍率与偏移" && r.RuleType == RuleType.Transform && r.DeviceId == null && r.IsEnabled).ToListAsync();
        foreach (var rule in rules)
        {
            if (rule.DataPointIds.Count != 1) continue;
            var config = Newtonsoft.Json.JsonConvert.DeserializeObject<EdgeGateway.Domain.Rules.TransformRuleConfig>(rule.RuleConfig);
            if (config == null || config.TransformType != TransformType.Linear || !double.IsFinite(config.Scale) || !double.IsFinite(config.Offset)) continue;
            var point = await db.DataPoints.FindAsync(rule.DataPointIds[0]);
            if (point == null || point.Scale != 1 || point.Offset != 0) continue;
            point.Scale = config.Scale;
            point.Offset = config.Offset;
            rule.IsEnabled = false;
            rule.UpdatedAt = DateTime.UtcNow;
        }
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static async Task MigrateDataPointIdColumnAsync(GatewayDbContext db)
    {
        try
        {
            var tableInfo = await GetTableInfoAsync(db, "DataPointRules");
            var hasDataPointIdColumn = tableInfo.Any(c => c.Name == "DataPointId");
            var hasDataPointIdsJsonColumn = tableInfo.Any(c => c.Name == "DataPointIdsJson");

            if (!hasDataPointIdColumn || hasDataPointIdsJsonColumn)
                return;

            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"DataPointRules\" ADD COLUMN \"DataPointIdsJson\" TEXT");

            await db.Database.ExecuteSqlRawAsync(
                """
                UPDATE "DataPointRules"
                SET "DataPointIdsJson" = '[' || "DataPointId" || ']'
                WHERE "DataPointId" IS NOT NULL
                """);

            Console.WriteLine("数据库迁移完成：DataPointId -> DataPointIdsJson");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("迁移旧版 DataPointRules 点位关联字段失败，启动已中止。", ex);
        }
    }

    /// <summary>
    /// 根据实体定义补齐缺失列。
    /// 仅处理新增列，不处理删列、改名和类型变更。
    /// </summary>
    private static async Task SyncEntityColumnsAsync(GatewayDbContext db)
    {
        foreach (var entityType in db.Model.GetEntityTypes())
        {
            if (entityType.IsOwned() || entityType.FindPrimaryKey() == null)
                continue;

            var tableName = entityType.GetTableName();
            if (string.IsNullOrWhiteSpace(tableName))
                continue;

            var schema = entityType.GetSchema();
            var storeObject = StoreObjectIdentifier.Table(tableName, schema);
            var existingColumns = await GetTableInfoAsync(db, tableName);
            var existingColumnNames = existingColumns
                .Select(column => column.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var property in entityType.GetProperties())
            {
                if (property.IsPrimaryKey())
                    continue;

                var columnName = property.GetColumnName(storeObject);
                if (string.IsNullOrWhiteSpace(columnName) || existingColumnNames.Contains(columnName))
                    continue;

                var sql = BuildAddColumnSql(tableName, columnName, property);
                // ExecuteSqlRaw treats braces as composite-format placeholders even when
                // no parameters are supplied. Escape literal braces in defaults such as "{}".
                await db.Database.ExecuteSqlRawAsync(sql.Replace("{", "{{").Replace("}", "}}"));

                Console.WriteLine($"数据库字段已补齐：{tableName}.{columnName}");
            }
        }
    }

    private static async Task<List<ColumnInfo>> GetTableInfoAsync(GatewayDbContext db, string tableName)
    {
        var result = new List<ColumnInfo>();
        var escapedTableName = EscapeSqliteIdentifier(tableName);
        var connection = db.Database.GetDbConnection();
        var openedConnection = connection.State != System.Data.ConnectionState.Open;
        if (openedConnection)
            await connection.OpenAsync();
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info(\"{escapedTableName}\")";

            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                result.Add(new ColumnInfo
                {
                    Cid = reader.GetInt32(0),
                    Name = reader.GetString(1),
                    Type = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    Notnull = !reader.IsDBNull(3) && reader.GetInt32(3) == 1,
                    DfltValue = reader.IsDBNull(4) ? null : reader.GetString(4),
                    Pk = !reader.IsDBNull(5) ? reader.GetInt32(5) : 0
                });
            }
        }
        finally
        {
            if (openedConnection)
                await connection.CloseAsync();
        }

        return result;
    }

    private static string BuildAddColumnSql(string tableName, string columnName, IProperty property)
    {
        var escapedTableName = EscapeSqliteIdentifier(tableName);
        var escapedColumnName = EscapeSqliteIdentifier(columnName);
        var storeType = property.GetColumnType() ?? property.GetRelationalTypeMapping().StoreType;
        var nullability = property.IsNullable ? "NULL" : "NOT NULL";
        var defaultClause = BuildDefaultClause(property);

        return $"ALTER TABLE \"{escapedTableName}\" ADD COLUMN \"{escapedColumnName}\" {storeType} {nullability}{defaultClause}";
    }

    private static string BuildDefaultClause(IProperty property)
    {
        if (property.IsNullable)
            return string.Empty;

        var defaultValueSql = property.GetDefaultValueSql();
        if (!string.IsNullOrWhiteSpace(defaultValueSql))
            return $" DEFAULT ({defaultValueSql})";

        var defaultValue = property.GetDefaultValue();
        if (defaultValue is null)
            defaultValue = GetClrDefaultValue(property.ClrType);

        return defaultValue is null ? string.Empty : $" DEFAULT {FormatSqlLiteral(defaultValue, property.ClrType)}";
    }

    private static object? GetClrDefaultValue(Type clrType)
    {
        var actualType = Nullable.GetUnderlyingType(clrType) ?? clrType;

        if (actualType == typeof(string))
            return string.Empty;

        if (actualType == typeof(Guid))
            return Guid.Empty;

        if (actualType == typeof(DateTime))
            return DateTime.MinValue;

        if (actualType == typeof(DateTimeOffset))
            return DateTimeOffset.MinValue;

        if (actualType == typeof(byte[]))
            return Array.Empty<byte>();

        return actualType.IsValueType ? Activator.CreateInstance(actualType) : null;
    }

    private static string FormatSqlLiteral(object value, Type clrType)
    {
        var actualType = Nullable.GetUnderlyingType(clrType) ?? clrType;

        if (actualType.IsEnum)
        {
            var numericValue = Convert.ChangeType(value, Enum.GetUnderlyingType(actualType));
            return Convert.ToString(numericValue, System.Globalization.CultureInfo.InvariantCulture) ?? "0";
        }

        if (actualType == typeof(bool))
            return (bool)value ? "1" : "0";

        if (actualType == typeof(string))
            return $"'{EscapeSqlLiteral((string)value)}'";

        if (actualType == typeof(Guid))
            return $"'{value}'";

        if (actualType == typeof(DateTime))
            return $"'{((DateTime)value).ToString("O", System.Globalization.CultureInfo.InvariantCulture)}'";

        if (actualType == typeof(DateTimeOffset))
            return $"'{((DateTimeOffset)value).ToString("O", System.Globalization.CultureInfo.InvariantCulture)}'";

        if (actualType == typeof(byte[]))
            return "X''";

        if (actualType == typeof(float) ||
            actualType == typeof(double) ||
            actualType == typeof(decimal))
        {
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "0";
        }

        if (actualType == typeof(byte) ||
            actualType == typeof(sbyte) ||
            actualType == typeof(short) ||
            actualType == typeof(ushort) ||
            actualType == typeof(int) ||
            actualType == typeof(uint) ||
            actualType == typeof(long) ||
            actualType == typeof(ulong))
        {
            return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "0";
        }

        return $"'{EscapeSqlLiteral(value.ToString() ?? string.Empty)}'";
    }

    private static string EscapeSqlLiteral(string value)
    {
        return value.Replace("'", "''");
    }

    private static string EscapeSqliteIdentifier(string identifier)
    {
        return identifier.Replace("\"", "\"\"");
    }
/// <summary>
/// 记录 SQLite 表列的名称、类型及约束，用于判断数据库是否需要迁移。
/// </summary>

    private sealed class ColumnInfo
    {
        public int Cid { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public bool Notnull { get; set; }
        public string? DfltValue { get; set; }
        public int Pk { get; set; }
    }
}
