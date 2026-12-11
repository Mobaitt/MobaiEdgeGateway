// 业务说明：验证驱动安装包信任校验和解压路径限制，防止未授权或路径穿越文件进入网关插件目录。
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using EdgeGateway.Infrastructure.Communication.Drivers.Plugins;
using Xunit;

namespace EdgeGateway.Tests.Unit;

/// <summary>覆盖插件归档的完整性和文件系统边界校验。</summary>
public sealed class DriverPluginInstallerSecurityTests
{
    [Fact]
    public void InstallerRejectsArchivePathTraversalWithoutWritingOutsideRoot()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(directory, "malicious.zip");
            var pluginRoot = Path.Combine(directory, "plugins");
            Directory.CreateDirectory(pluginRoot);
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("../escaped.txt").Open(), Encoding.UTF8))
                writer.Write("outside plugin root");

            var expectedHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath)));
            Assert.Throws<InvalidDataException>(() => DriverPluginInstaller.Install(archivePath, pluginRoot, expectedHash));

            Assert.False(File.Exists(Path.Combine(directory, "escaped.txt")));
            Assert.Empty(Directory.GetFiles(pluginRoot, "*", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetDirectories(pluginRoot));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void InstallerRejectsArchiveWhoseHashDoesNotMatchTrustedDigest()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var archivePath = Path.Combine(directory, "plugin.zip");
            var pluginRoot = Path.Combine(directory, "plugins");
            Directory.CreateDirectory(pluginRoot);
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("plugin.json").Open(), Encoding.UTF8))
                writer.Write("{\"id\":\"trusted-test\"}");

            Assert.Throws<InvalidDataException>(() => DriverPluginInstaller.Install(archivePath, pluginRoot, new string('0', 64)));
            Assert.Empty(Directory.GetFiles(pluginRoot, "*", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gateway-plugin-security-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }
}
