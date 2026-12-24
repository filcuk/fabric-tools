using System.Diagnostics.CodeAnalysis;

namespace FabricTools.Compat;

/// <summary>
/// Python <c>uuid.UUID(text)</c> acceptance and <c>str(uuid.UUID(text))</c> normalization:
/// optional <c>urn:</c> / <c>uuid:</c> prefix, braces and hyphens anywhere, 32 hex digits;
/// output is lowercase hyphenated.
/// </summary>
public static class PyUuid
{
    public static bool IsUuid(string value) => TryNormalize(value, out _);

    public static bool TryNormalize(string value, [NotNullWhen(true)] out string? normalized)
    {
        normalized = null;
        var hex = value.Replace("urn:", string.Empty, StringComparison.Ordinal)
            .Replace("uuid:", string.Empty, StringComparison.Ordinal)
            .Trim('{', '}')
            .Replace("-", string.Empty, StringComparison.Ordinal);
        if (hex.Length != 32 || !hex.All(char.IsAsciiHexDigit))
        {
            return false;
        }

        hex = hex.ToLowerInvariant();
        normalized = $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
        return true;
    }
}
