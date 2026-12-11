using System.Text.RegularExpressions;

namespace EdgeGateway.Domain.Connections;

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
