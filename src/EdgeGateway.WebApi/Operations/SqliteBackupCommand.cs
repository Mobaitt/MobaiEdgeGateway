// 业务说明：通过 SQLite 一致性备份机制复制配置或可靠消息数据库，避免运行期间只复制主文件而漏掉 WAL 数据。
using Microsoft.Data.Sqlite;

namespace EdgeGateway.WebApi.Operations;
/// <summary>
/// 在一致性保护下生成网关 SQLite 数据库备份文件。
/// </summary>

internal static class SqliteBackupCommand
{
    /// <summary>
    /// 通过一致性备份流程保存当前 SQLite 数据库。
    /// </summary>
    public static async Task<int> ExecuteAsync(string[] args)
    {
        if (args.Length is < 2 or > 3)
        {
            Console.Error.WriteLine("Usage: --backup-db <source.db> [backup.db]");
            return 2;
        }

        string? temporaryPath = null;
        try
        {
            var sourcePath = Path.GetFullPath(args[1]);
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException("The source database file was not found.", sourcePath);

            var backupPath = args.Length == 3
                ? Path.GetFullPath(args[2])
                : $"{sourcePath}.backup-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}.db";

            if (string.Equals(sourcePath, backupPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The backup path must differ from the source database path.");
            if (File.Exists(backupPath))
                throw new IOException("The backup destination already exists; choose a new path.");

            var destinationDirectory = Path.GetDirectoryName(backupPath);
            if (string.IsNullOrEmpty(destinationDirectory) || !Directory.Exists(destinationDirectory))
                throw new DirectoryNotFoundException("The backup destination directory does not exist.");

            temporaryPath = $"{backupPath}.partial-{Guid.NewGuid():N}";
            // Reserve a unique file before SQLite opens it so cleanup can never remove a pre-existing file.
            using (File.Create(temporaryPath)) { }

            var sourceConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = sourcePath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = 30,
                Pooling = false
            }.ToString();
            var destinationConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = temporaryPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                DefaultTimeout = 30,
                Pooling = false
            }.ToString();

            await using (var source = new SqliteConnection(sourceConnectionString))
            await using (var destination = new SqliteConnection(destinationConnectionString))
            {
                await source.OpenAsync();
                await destination.OpenAsync();
                source.BackupDatabase(destination);

                await using var verify = destination.CreateCommand();
                verify.CommandText = "PRAGMA quick_check;";
                await using var reader = await verify.ExecuteReaderAsync();
                var hasResult = false;
                while (await reader.ReadAsync())
                {
                    hasResult = true;
                    if (!string.Equals(reader.GetString(0), "ok", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("SQLite quick_check reported a problem in the backup.");
                }

                if (!hasResult)
                    throw new InvalidDataException("SQLite quick_check returned no result for the backup.");
            }

            // Publish the verified snapshot atomically and never overwrite an existing backup.
            File.Move(temporaryPath, backupPath);
            temporaryPath = null;
            Console.WriteLine($"SQLite backup created and verified: {backupPath}");
            return 0;
        }
        catch (Exception ex)
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception cleanupError)
                {
                    Console.Error.WriteLine($"Could not remove the incomplete backup file: {cleanupError.Message}");
                }
            }

            Console.Error.WriteLine($"SQLite backup failed: {ex.Message}");
            return 1;
        }
    }
}
