using Microsoft.Data.Sqlite;

namespace EdgeGateway.WebApi.Operations;

/// <summary>Restores a verified SQLite snapshot to a new destination without overwriting existing files.</summary>
internal static class SqliteRestoreCommand
{
    public static async Task<int> ExecuteAsync(string[] args)
    {
        if (args.Length != 3)
        {
            Console.Error.WriteLine("Usage: --restore-db <backup.db> <new-database.db>");
            return 2;
        }

        string? temporaryPath = null;
        try
        {
            var backupPath = Path.GetFullPath(args[1]);
            var restoredPath = Path.GetFullPath(args[2]);
            if (!File.Exists(backupPath))
                throw new FileNotFoundException("The backup database file was not found.", backupPath);
            if (string.Equals(backupPath, restoredPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The restore destination must differ from the backup path.");
            if (File.Exists(restoredPath))
                throw new IOException("The restore destination already exists; move it aside or choose a new path.");

            var destinationDirectory = Path.GetDirectoryName(restoredPath);
            if (string.IsNullOrEmpty(destinationDirectory) || !Directory.Exists(destinationDirectory))
                throw new DirectoryNotFoundException("The restore destination directory does not exist.");

            temporaryPath = $"{restoredPath}.partial-{Guid.NewGuid():N}";
            // Reserve a unique file so cleanup can never remove a pre-existing destination.
            using (File.Create(temporaryPath)) { }

            var sourceConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = SqliteOpenMode.ReadOnly,
                DefaultTimeout = 30
            }.ToString();
            var destinationConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = temporaryPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                DefaultTimeout = 30
            }.ToString();

            await using (var source = new SqliteConnection(sourceConnectionString))
            await using (var destination = new SqliteConnection(destinationConnectionString))
            {
                await source.OpenAsync();
                await destination.OpenAsync();
                await EnsureHealthyAsync(source, "backup");
                source.BackupDatabase(destination);
                await EnsureHealthyAsync(destination, "restored database");
            }

            // File.Move without overwrite preserves a destination created concurrently by another process.
            File.Move(temporaryPath, restoredPath);
            temporaryPath = null;
            Console.WriteLine($"SQLite database restored and verified: {restoredPath}");
            return 0;
        }
        catch (Exception exception)
        {
            if (temporaryPath is not null)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception cleanupError)
                {
                    Console.Error.WriteLine($"Could not remove the incomplete restore file: {cleanupError.Message}");
                }
            }

            Console.Error.WriteLine($"SQLite restore failed: {exception.Message}");
            return 1;
        }
    }

    private static async Task EnsureHealthyAsync(SqliteConnection connection, string databaseName)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA quick_check;";
        await using var reader = await command.ExecuteReaderAsync();
        var hasResult = false;
        while (await reader.ReadAsync())
        {
            hasResult = true;
            if (!string.Equals(reader.GetString(0), "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SQLite quick_check reported a problem in the {databaseName}.");
        }

        if (!hasResult)
            throw new InvalidDataException($"SQLite quick_check returned no result for the {databaseName}.");
    }
}
