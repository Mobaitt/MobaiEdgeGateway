// 业务说明：本领域模块定义设备通信连接的配置、共享与生命周期所需的实体、值对象和状态约束，为上层业务判断提供统一语义。
using System.Text.RegularExpressions;

namespace EdgeGateway.Domain.Connections;
/// <summary>
/// 描述设备通信连接的配置、共享与生命周期中的业务实体或状态，并集中表达其领域约束。
/// </summary>

public static partial class ConnectionAddressNormalizer
{
    /// <summary>Normalizes Windows serial aliases while preserving case-sensitive Unix device paths.</summary>
    public static string NormalizeSerialAddress(string address)
    {
        var normalized = address.Trim();
        if (normalized.StartsWith(@"\\.\", StringComparison.Ordinal))
            normalized = normalized[4..];

        var match = ComPortPattern().Match(normalized);
        if (match.Success && int.TryParse(match.Groups[1].Value, out var number))
            return $"COM{number}";

        return normalized.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
            ? normalized.ToUpperInvariant()
            : normalized;
    }

    [GeneratedRegex("^COM0*(\\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ComPortPattern();
}
