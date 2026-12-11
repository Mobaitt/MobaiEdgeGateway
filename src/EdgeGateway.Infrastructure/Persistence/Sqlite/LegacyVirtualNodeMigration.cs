// 业务说明：迁移旧数据库中的虚拟节点残留，保留有效点位配置并清理由旧版功能留下的数据结构。
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>一次性清理旧版计算点结构。只在检测到旧表或旧映射列时执行。</summary>
public static class LegacyVirtualNodeMigration
{
    public static async Task ApplyAsync(GatewayDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA table_info('ChannelDataPointMappings')";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) columns.Add(reader.GetString(1));
            }
            bool hasTable;
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='VirtualDataPoints'";
                hasTable = Convert.ToInt32(await command.ExecuteScalarAsync()) > 0;
            }
            if (!hasTable && !columns.Contains("VirtualDataPointId")) return;

            // 在文件数据库上使用 SQLite 在线备份，包含 WAL 中尚未 checkpoint 的数据。
            if (connection.DataSource != ":memory:" && File.Exists(connection.DataSource))
            {
                var backupPath = Path.GetFullPath(connection.DataSource) + ".before-node-removal-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
                using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath }.ToString());
                backup.Open();
                connection.BackupDatabase(backup);
            }

            await using var transaction = await db.Database.BeginTransactionAsync();
            if (columns.Contains("VirtualDataPointId"))
            {
                var tag = columns.Contains("DataPointTag") ? "m.DataPointTag" : "NULL";
                var name = columns.Contains("DataPointName") ? "m.DataPointName" : "NULL";
                // tag/name 仅取上面固定的列名或 NULL，不包含外部输入。
                var rebuildSql = $"""
                    CREATE TABLE "ChannelDataPointMappings_New" (
                        "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
                        "ChannelId" INTEGER NOT NULL REFERENCES "Channels" ("Id") ON DELETE CASCADE,
                        "DataPointId" INTEGER NOT NULL REFERENCES "DataPoints" ("Id") ON DELETE CASCADE,
                        "DataPointTag" TEXT NULL,
                        "DataPointName" TEXT NULL,
                        "IsEnabled" INTEGER NOT NULL,
                        "CreatedAt" TEXT NOT NULL
                    );
                    INSERT INTO "ChannelDataPointMappings_New"
                        (Id, ChannelId, DataPointId, DataPointTag, DataPointName, IsEnabled, CreatedAt)
                    SELECT m.Id, m.ChannelId, m.DataPointId, {tag}, {name}, m.IsEnabled, m.CreatedAt
                    FROM "ChannelDataPointMappings" m
                    JOIN "DataPoints" p ON p.Id = m.DataPointId
                    JOIN "Channels" c ON c.Id = m.ChannelId
                    WHERE m.VirtualDataPointId IS NULL;
                    DROP TABLE "ChannelDataPointMappings";
                    ALTER TABLE "ChannelDataPointMappings_New" RENAME TO "ChannelDataPointMappings";
                    CREATE UNIQUE INDEX "IX_ChannelDataPointMappings_ChannelId_DataPointId"
                        ON "ChannelDataPointMappings" ("ChannelId", "DataPointId");
                    CREATE INDEX "IX_ChannelDataPointMappings_DataPointId"
                        ON "ChannelDataPointMappings" ("DataPointId");
                    """;
                await db.Database.ExecuteSqlRawAsync(rebuildSql);
            }
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS \"VirtualDataPoints\";");
            // 旧枚举值 3 已停用；保留 S7 等其他协议的原编号。
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"Devices\" WHERE \"Protocol\" = 3;");
            await transaction.CommitAsync();
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
