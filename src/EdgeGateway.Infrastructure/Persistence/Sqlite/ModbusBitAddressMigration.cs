// 业务说明：本持久化模块将Modbus 点位地址、寄存器读写与设备连接映射到 SQLite 数据，负责查询、事务、迁移或恢复，不改变领域业务语义。
using EdgeGateway.Domain.Modbus;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EdgeGateway.Infrastructure.Persistence.Sqlite;

/// <summary>将寄存器位索引并入 Address。仅对旧列存在的数据库执行一次。</summary>
public static class ModbusBitAddressMigration
{
    public static async Task ApplyAsync(GatewayDbContext db)
    {
        await db.Database.OpenConnectionAsync();
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            var hasLegacyColumn = false;
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA table_info('DataPoints')";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) hasLegacyColumn |= reader.GetString(1) == "ModbusBitIndex";
            }
            if (!hasLegacyColumn) return;
            if (connection.DataSource != ":memory:" && File.Exists(connection.DataSource))
            {
                var backupPath = Path.GetFullPath(connection.DataSource) + ".before-bit-address-migration-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
                using var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath }.ToString());
                backup.Open();
                connection.BackupDatabase(backup);
            }

            await using var transaction = connection.BeginTransaction();
            var points = new List<(int Id, string Address)>();
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "SELECT p.Id, p.Address, p.ModbusBitIndex FROM DataPoints p JOIN Devices d ON d.Id = p.DeviceId WHERE d.Protocol = 1";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    points.Add((reader.GetInt32(0), Merge(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2))));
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
                        var bitKey = item.Select(p => p.Key).FirstOrDefault(k => k.Equals("modbusBitIndex", StringComparison.OrdinalIgnoreCase));
                        if (reader.GetInt32(1) == 1)
                            item[addressKey] = Merge(item[addressKey]?.GetValue<string>() ?? "", bitKey == null ? null : item[bitKey]?.GetValue<int>());
                        if (bitKey != null) item.Remove(bitKey);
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
                command.CommandText = "ALTER TABLE DataPoints DROP COLUMN ModbusBitIndex";
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private static string Merge(string text, int? bit)
    {
        var address = ModbusAddress.Parse(text);
        if (!bit.HasValue) return address.ToString();
        // 旧读取策略在线圈、离散输入分支直接返回 bit 数组，未使用该遗留字段。
        // 保持原本采集含义，不为线圈地址附加寄存器位后缀。
        if (address.FunctionCode is 1 or 2) return address.ToString();
        if (bit is < 0 or > 15)
            throw new FormatException("Invalid legacy register bit index");
        if (address.BitIndex.HasValue && address.BitIndex != bit)
            throw new FormatException("Address bit index conflicts with legacy bit index");
        return (address with { BitIndex = (byte)bit.Value }).ToString();
    }
}
