// 业务说明：本通信适配模块负责驱动插件的发现、隔离加载与运行的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;
/// <summary>
/// 承载驱动插件的发现、隔离加载与运行操作的结果及状态，使调用方能够区分成功、拒绝和可恢复失败。
/// </summary>

public sealed record DriverPluginInstallResult(string PluginDirectory, string ArchiveSha256, string DirectorySha256);

/// <summary>负责驱动插件发现、隔离加载和运行相关能力，并保持网关内部接口和领域语义一致。 原有设计说明：Verifies a trusted archive hash and safely extracts a plugin package into its own directory.</summary>
public static partial class DriverPluginInstaller
{
    private const int MaximumEntryCount = 2048;
    private const long MaximumSingleFileBytes = 128L * 1024 * 1024;
    private const long MaximumPackageBytes = 512L * 1024 * 1024;
    private const long MaximumArchiveBytes = 256L * 1024 * 1024;
    private const int MaximumCompressionRatio = 200;

    public static DriverPluginInstallResult Install(string archivePath, string pluginRoot, string expectedArchiveSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginRoot);
        var expectedHash = NormalizeHash(expectedArchiveSha256);
        var sourcePath = Path.GetFullPath(archivePath);
        var rootPath = Path.GetFullPath(pluginRoot);
        var archiveInfo = new FileInfo(sourcePath);
        if (!archiveInfo.Exists)
            throw new FileNotFoundException("Plugin archive was not found.", sourcePath);
        if (archiveInfo.Length is <= 0 or > MaximumArchiveBytes)
            throw new InvalidDataException($"Plugin archive must be between 1 and {MaximumArchiveBytes} bytes.");

        Directory.CreateDirectory(rootPath);
        if ((File.GetAttributes(rootPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The plugin root cannot be a symbolic link or reparse point.");

        using var archiveStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var archiveHashBytes = SHA256.HashData(archiveStream);
        var archiveHash = Convert.ToHexString(archiveHashBytes);
        if (!CryptographicOperations.FixedTimeEquals(archiveHashBytes, Convert.FromHexString(expectedHash)))
            throw new InvalidDataException($"Plugin archive hash mismatch. Actual SHA-256: {archiveHash}");
        archiveStream.Position = 0;

        var stagingPath = Path.Combine(rootPath, $".install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingPath);
        var extractedRoot = Path.GetFullPath(stagingPath) + Path.DirectorySeparatorChar;
        try
        {
            using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: true))
                ExtractSafely(archive, stagingPath, extractedRoot);

            var pluginId = ReadPluginId(Path.Combine(stagingPath, "plugin.json"));
            var destinationPath = Path.GetFullPath(Path.Combine(rootPath, pluginId));
            var rootPrefix = Path.TrimEndingDirectorySeparator(rootPath) + Path.DirectorySeparatorChar;
            if (!destinationPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Plugin ID resolved outside the configured plugin root.");
            if (Directory.Exists(destinationPath) || File.Exists(destinationPath))
                throw new IOException($"Plugin '{pluginId}' is already installed. Stop the gateway and move the existing directory before upgrading.");

            var directoryHash = DriverPluginPackageHasher.ComputeSha256(stagingPath);
            Directory.Move(stagingPath, destinationPath);
            return new DriverPluginInstallResult(destinationPath, archiveHash, directoryHash);
        }
        catch
        {
            DeleteStagingDirectory(rootPath, stagingPath);
            throw;
        }
    }

    private static void ExtractSafely(ZipArchive archive, string stagingPath, string extractedRoot)
    {
        if (archive.Entries.Count is < 1 or > MaximumEntryCount)
            throw new InvalidDataException($"Plugin archive must contain 1 to {MaximumEntryCount} entries.");

        var declaredPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalDeclaredBytes = 0;
        long totalExtractedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            if (IsLinkOrSpecialFile(entry))
                throw new InvalidDataException($"Plugin archive contains a link or special file: {entry.FullName}");

            var isDirectory = entry.FullName.EndsWith('/') || GetUnixFileType(entry) == 0x4000;
            var relativePath = NormalizeEntryPath(entry.FullName, isDirectory);
            if (!declaredPaths.Add(relativePath))
                throw new InvalidDataException($"Plugin archive contains duplicate paths: {relativePath}");

            var targetPath = Path.GetFullPath(Path.Combine(stagingPath, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(extractedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Plugin archive path escapes the staging directory: {entry.FullName}");

            if (isDirectory)
            {
                if (entry.Length != 0)
                    throw new InvalidDataException($"Directory entry has unexpected data: {entry.FullName}");
                Directory.CreateDirectory(targetPath);
                continue;
            }

            if (entry.Length < 0 || entry.Length > MaximumSingleFileBytes)
                throw new InvalidDataException($"Plugin file exceeds the {MaximumSingleFileBytes}-byte limit: {entry.FullName}");
            totalDeclaredBytes = checked(totalDeclaredBytes + entry.Length);
            if (totalDeclaredBytes > MaximumPackageBytes)
                throw new InvalidDataException($"Expanded plugin package exceeds the {MaximumPackageBytes}-byte limit.");
            if (entry.Length > 0 && (entry.CompressedLength <= 0 || entry.Length / (double)entry.CompressedLength > MaximumCompressionRatio))
                throw new InvalidDataException($"Plugin archive compression ratio is too high: {entry.FullName}");

            var parent = Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(parent);
            using var input = entry.Open();
            using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[64 * 1024];
            int bytesRead;
            long fileBytes = 0;
            while ((bytesRead = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                fileBytes = checked(fileBytes + bytesRead);
                totalExtractedBytes = checked(totalExtractedBytes + bytesRead);
                if (fileBytes > MaximumSingleFileBytes || totalExtractedBytes > MaximumPackageBytes || fileBytes > entry.Length)
                    throw new InvalidDataException($"Plugin archive expanded beyond its declared limits: {entry.FullName}");
                output.Write(buffer, 0, bytesRead);
            }

            if (fileBytes != entry.Length)
                throw new InvalidDataException($"Plugin file length did not match the archive entry: {entry.FullName}");
        }
    }

    private static string NormalizeEntryPath(string path, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
            throw new InvalidDataException("Plugin archive contains an empty or invalid path.");
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':'))
            throw new InvalidDataException($"Plugin archive contains a rooted path: {path}");
        if (isDirectory && normalized.EndsWith('/'))
            normalized = normalized[..^1];
        var segments = normalized.Split('/');
        if (normalized.Length > 1024 || segments.Any(segment =>
                segment.Length is 0 or > 240 || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.') ||
                ReservedWindowsNameRegex().IsMatch(segment.Split('.')[0])))
            throw new InvalidDataException($"Plugin archive contains an unsafe path: {path}");
        if (!string.Equals(normalized, normalized.Normalize(NormalizationForm.FormC), StringComparison.Ordinal))
            throw new InvalidDataException($"Plugin archive path must use Unicode normalization Form C: {path}");
        return normalized;
    }

    private static bool IsLinkOrSpecialFile(ZipArchiveEntry entry)
    {
        if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
            return true;
        var type = GetUnixFileType(entry);
        return type != 0 && type is not 0x8000 and not 0x4000;
    }

    private static int GetUnixFileType(ZipArchiveEntry entry) => (entry.ExternalAttributes >> 16) & 0xF000;

    private static string ReadPluginId(string manifestPath)
    {
        if (!File.Exists(manifestPath))
            throw new InvalidDataException("Plugin archive must contain plugin.json at its root.");
        var info = new FileInfo(manifestPath);
        if (info.Length is <= 0 or > 256 * 1024)
            throw new InvalidDataException("Plugin manifest has an invalid size.");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(manifestPath), new JsonDocumentOptions { MaxDepth = 32 });
        if (!manifest.RootElement.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Plugin manifest must declare a string id.");
        var id = idElement.GetString();
        if (string.IsNullOrWhiteSpace(id) || !PluginIdRegex().IsMatch(id))
            throw new InvalidDataException("Plugin manifest id contains unsupported characters.");
        return id;
    }

    private static string NormalizeHash(string? hash)
    {
        if (hash is null || hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected archive SHA-256 must contain exactly 64 hexadecimal characters.", nameof(hash));
        return hash.ToUpperInvariant();
    }

    private static void DeleteStagingDirectory(string pluginRoot, string stagingPath)
    {
        try
        {
            var expectedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(pluginRoot));
            var actualParent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(stagingPath))!);
            if (!string.Equals(expectedParent, actualParent, StringComparison.OrdinalIgnoreCase) ||
                !Directory.Exists(stagingPath) ||
                (File.GetAttributes(stagingPath) & FileAttributes.ReparsePoint) != 0)
                return;
            Directory.Delete(stagingPath, recursive: true);
        }
        catch
        {
            // Keep the original installation error; a stale .install-* folder is ignored only after manual cleanup.
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex PluginIdRegex();

    [GeneratedRegex("^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedWindowsNameRegex();
}
