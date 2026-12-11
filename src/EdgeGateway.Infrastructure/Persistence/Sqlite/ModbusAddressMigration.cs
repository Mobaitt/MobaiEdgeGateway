// 业务说明：本持久化模块将Modbus 点位地址、寄存器读写与设备连接映射到 SQLite 数据，负责查询、事务、迁移或恢复，不改变领域业务语义。
using EdgeGateway.Domain.Modbus;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>将旧版功能码和地址合并为完整引用地址，事务提交时移除冗余列。</summary>
public static class ModbusAddressMigration
{
    public static async Task ApplyAsync(GatewayDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var info = connection.CreateCommand();
            info.CommandText = "PRAGMA table_info('DataPoints')";
            var hasLegacyColumn = false;
            await using (var reader = await info.ExecuteReaderAsync())
                while (await reader.ReadAsync())
                    hasLegacyColumn |= reader.GetString(1) == "ModbusFunctionCode";
            if (!hasLegacyColumn) return;

            if (connection.DataSource != ":memory:" && File.Exists(connection.DataSource))
            {
                var backupPath = Path.GetFullPath(connection.DataSource) + ".before-address-migration-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
                using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath }.ToString());
                backup.Open();
                connection.BackupDatabase(backup);
            }

            await using var transaction = connection.BeginTransaction();
            var points = new List<(int Id, string Address)>();
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT p.Id, p.Address, p.ModbusFunctionCode FROM DataPoints p JOIN Devices d ON d.Id = p.DeviceId WHERE d.Protocol = 1";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    points.Add((reader.GetInt32(0), ModbusAddress.FromLegacy(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2)).ToString()));
            }
            foreach (var point in points)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE DataPoints SET Address = $address WHERE Id = $id";
                command.Parameters.AddWithValue("$address", point.Address);
                command.Parameters.AddWithValue("$id", point.Id);
                await command.ExecuteNonQueryAsync();
            }

            var templates = new List<(int Id, string Json)>();
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT Id, Protocol, PointsJson FROM DataPointTemplates";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    var array = JsonNode.Parse(reader.GetString(2)) as JsonArray ?? throw new FormatException("Invalid template JSON");
                    foreach (var item in array.OfType<JsonObject>())
                    {
                        var addressKey = item.Select(p => p.Key).FirstOrDefault(k => k.Equals("address", StringComparison.OrdinalIgnoreCase)) ?? "address";
                        var functionKey = item.Select(p => p.Key).FirstOrDefault(k => k.Equals("modbusFunctionCode", StringComparison.OrdinalIgnoreCase));
                        if (reader.GetInt32(1) == 1)
                        {
                            var function = functionKey == null ? null : item[functionKey]?.GetValue<int>();
                            item[addressKey] = ModbusAddress.FromLegacy(item[addressKey]?.GetValue<string>() ?? "", function).ToString();
                        }
                        if (functionKey != null) item.Remove(functionKey);
                    }
                    templates.Add((reader.GetInt32(0), array.ToJsonString()));
                }
            }
            foreach (var template in templates)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE DataPointTemplates SET PointsJson = $json WHERE Id = $id";
                command.Parameters.AddWithValue("$json", template.Json);
                command.Parameters.AddWithValue("$id", template.Id);
                await command.ExecuteNonQueryAsync();
            }
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "ALTER TABLE DataPoints DROP COLUMN ModbusFunctionCode";
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }
}
