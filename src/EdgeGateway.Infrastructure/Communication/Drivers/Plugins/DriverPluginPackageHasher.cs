// 业务说明：本通信适配模块负责驱动插件的发现、隔离加载与运行的协议交互，把设备或目标端的数据格式转换为网关统一契约。
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace EdgeGateway.Infrastructure.Communication.Drivers.Plugins;

/// <summary>
/// 负责驱动插件发现、隔离加载和运行相关能力，并保持网关内部接口和领域语义一致。
/// Hashes every regular file in a plugin directory, including relative paths and file lengths.
/// Plugin directories must be writable only by the administrator responsible for the trusted hash list.
/// </summary>
public static class DriverPluginPackageHasher
{
    public static string ComputeSha256(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.GetFullPath(directory);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"Plugin directory not found: {root}");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Plugin directories cannot be symbolic links or reparse points.");

        var files = EnumerateFilesWithoutReparsePoints(root)
            .Select(path => new
            {
                FullPath = path,
                RelativePath = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')
                    .Replace(Path.AltDirectorySeparatorChar, '/')
            })
            .OrderBy(file => file.RelativePath, StringComparer.Ordinal)
            .ToArray();

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> numericBuffer = stackalloc byte[sizeof(long)];
        foreach (var file in files)
        {
            var pathBytes = Encoding.UTF8.GetBytes(file.RelativePath);
            BinaryPrimitives.WriteInt32BigEndian(numericBuffer[..sizeof(int)], pathBytes.Length);
            hash.AppendData(numericBuffer[..sizeof(int)]);
            hash.AppendData(pathBytes);

            var fileLength = new FileInfo(file.FullPath).Length;
            BinaryPrimitives.WriteInt64BigEndian(numericBuffer, fileLength);
            hash.AppendData(numericBuffer);

            using var stream = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[64 * 1024];
            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) != 0)
                hash.AppendData(buffer, 0, bytesRead);
            if (stream.Length != fileLength)
                throw new IOException($"Plugin file changed while hashing: {file.RelativePath}");
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IEnumerable<string> EnumerateFilesWithoutReparsePoints(string root)
    {
        var pendingDirectories = new Stack<string>();
        pendingDirectories.Push(root);
        while (pendingDirectories.TryPop(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"Plugin package contains a symbolic link or reparse point: {entry}");

                if ((attributes & FileAttributes.Directory) != 0)
                    pendingDirectories.Push(entry);
                else
                    yield return entry;
            }
        }
    }
}
