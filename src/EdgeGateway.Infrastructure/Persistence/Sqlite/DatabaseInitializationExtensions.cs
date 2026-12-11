using EdgeGateway.Domain.Rules;
using EdgeGateway.Application.Abstractions.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

public static class DatabaseInitializationExtensions
{
    /// <summary>
    /// 确保数据库已创建，并在启动时按实体定义补齐缺失字段。
    /// </summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<GatewayDbContext>();

        await db.Database.EnsureCreatedAsync();

        var reliableMessageStore = scope.ServiceProvider.GetRequiredService<IReliableMessageStore>();
        await reliableMessageStore.InitializeAsync();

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
            Console.WriteLine($"数据库迁移失败：{ex.Message}");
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

        await using var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync();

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
