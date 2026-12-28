using System.Globalization;
using System.Text;

namespace FabricTools.Compat;

/// <summary>Python <c>repr(str)</c>, used where the Python messages print <c>{value!r}</c>.</summary>
public static class PyRepr
{
    public static string Str(string value)
    {
        var quote = value.Contains('\'', StringComparison.Ordinal) && !value.Contains('"', StringComparison.Ordinal) ? '"' : '\'';
        var sb = new StringBuilder(value.Length + 2);
        sb.Append(quote);
        for (var i = 0; i < value.Length; i++)
        {
            if (!Rune.TryGetRuneAt(value, i, out var rune))
            {
                // Unpaired surrogate: never printable.
                sb.Append(CultureInfo.InvariantCulture, $"\\u{(int)value[i]:x4}");
                continue;
            }

            if (rune.Utf16SequenceLength == 2)
            {
                i++;
            }

            var cp = rune.Value;
            if (cp == quote || cp == '\\')
            {
                sb.Append('\\').Append((char)cp);
            }
            else if (cp == '\t')
            {
                sb.Append("\\t");
            }
            else if (cp == '\n')
            {
                sb.Append("\\n");
            }
            else if (cp == '\r')
            {
                sb.Append("\\r");
            }
            else if (!IsPrintable(rune))
            {
                sb.Append(cp switch
                {
                    <= 0xff => string.Create(CultureInfo.InvariantCulture, $"\\x{cp:x2}"),
                    <= 0xffff => string.Create(CultureInfo.InvariantCulture, $"\\u{cp:x4}"),
                    _ => string.Create(CultureInfo.InvariantCulture, $"\\U{cp:x8}"),
                });
            }
            else
            {
                sb.Append(rune.ToString());
            }
        }

        return sb.Append(quote).ToString();
    }

    /// <summary>Python <c>str.isprintable</c> for one code point (space counts as printable).</summary>
    private static bool IsPrintable(Rune rune)
    {
        if (rune.Value == ' ')
        {
            return true;
        }

        return Rune.GetUnicodeCategory(rune) switch
        {
            UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
                or UnicodeCategory.SpaceSeparator => false,
            _ => true,
        };
    }
}
