using System.Globalization;
using System.Text.Json.Nodes;
using FabricTools.Parsing;

namespace FabricTools.Sync;

/// <summary>One <c>--parameter name[:type]=value</c>; <see cref="Type"/> is <c>null</c> when no suffix was given.</summary>
public sealed record JobParameter(string Name, string? Type, string Raw);

/// <summary>Parses and shows run parameters (<c>--parameter</c> / <c>-p</c>).</summary>
public static class ItemJobParameters
{
    /// <summary>Types a <c>:type</c> suffix may name.</summary>
    public static readonly IReadOnlyList<string> Types = ["string", "int", "float", "bool"];

    /// <summary>Parse every value; throws <see cref="ParseException"/> on the first bad one.</summary>
    public static List<JobParameter> Parse(IReadOnlyList<string>? values)
    {
        var result = new List<JobParameter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in values ?? [])
        {
            var parameter = ParseOne(value);
            if (!seen.Add(parameter.Name))
            {
                throw new ParseException($"--parameter {parameter.Name} is given more than once.");
            }

            result.Add(parameter);
        }

        return result;
    }

    private static JobParameter ParseOne(string value)
    {
        var equals = value.IndexOf('=', StringComparison.Ordinal);
        if (equals < 0)
        {
            throw new ParseException($"--parameter '{value}' must look like name=value or name:type=value.");
        }

        var head = value[..equals].Trim();
        var raw = value[(equals + 1)..];
        string? type = null;
        var colon = head.LastIndexOf(':');
        if (colon >= 0)
        {
            type = head[(colon + 1)..].Trim().ToLowerInvariant();
            head = head[..colon].Trim();
            if (!Types.Contains(type))
            {
                throw new ParseException(
                    $"--parameter {head}: unknown type '{type}'; use one of {string.Join(", ", Types)}.");
            }
        }

        if (head.Length == 0)
        {
            throw new ParseException($"--parameter '{value}' has no name.");
        }

        var parameter = new JobParameter(head, type, raw);
        _ = TypedValue(parameter, type ?? "string");
        return parameter;
    }

    /// <summary>
    /// <paramref name="parameter"/>'s value as JSON of <paramref name="type"/> (<c>string</c>, <c>int</c>, <c>float</c> or
    /// <c>bool</c>); throws <see cref="ParseException"/> when it does not fit.
    /// </summary>
    public static JsonNode TypedValue(JobParameter parameter, string type)
    {
        var raw = parameter.Raw.Trim();
        return type switch
        {
            "string" => JsonValue.Create(parameter.Raw),
            "int" when long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) => JsonValue.Create(number),
            "float" when double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                => JsonValue.Create(number),
            "bool" when bool.TryParse(raw, out var flag) => JsonValue.Create(flag),
            _ => throw new ParseException($"--parameter {parameter.Name}: '{parameter.Raw}' is not a valid {type}."),
        };
    }

    /// <summary><c>a=1, b=x</c> for confirm and dry-run lines.</summary>
    public static string Display(IReadOnlyList<JobParameter> parameters) =>
        string.Join(", ", parameters.Select(p => $"{p.Name}={p.Raw}"));
}
