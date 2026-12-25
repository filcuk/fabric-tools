using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FabricTools.Compat;

/// <summary>Python type of a value loaded with <c>json.loads</c>.</summary>
#pragma warning disable CA1720 // Members mirror Python's type names on purpose.
public enum PyType
{
    None,
    Bool,
    Int,
    Float,
    Str,
    List,
    Dict,
}
#pragma warning restore CA1720

/// <summary>Python semantics for JSON values (<c>type()</c>, <c>==</c>, truthiness, <c>pprint</c> repr).</summary>
public static class PyValue
{
    public static PyType TypeOf(JsonNode? node) => node switch
    {
        null => PyType.None,
        JsonObject => PyType.Dict,
        JsonArray => PyType.List,
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => PyType.Str,
            JsonValueKind.True or JsonValueKind.False => PyType.Bool,
            JsonValueKind.Number => v.ToJsonString().AsSpan().IndexOfAny(".eE") < 0 ? PyType.Int : PyType.Float,
            _ => PyType.None,
        },
        _ => PyType.None,
    };

    /// <summary>Python class name (<c>__class__.__name__</c>); <paramref name="dictName"/> for mappings (e.g. <c>NotebookNode</c>).</summary>
    public static string TypeName(JsonNode? node, string dictName = "dict") => TypeOf(node) switch
    {
        PyType.None => "NoneType",
        PyType.Bool => "bool",
        PyType.Int => "int",
        PyType.Float => "float",
        PyType.Str => "str",
        PyType.List => "list",
        _ => dictName,
    };

    public static bool IsStr(JsonNode? node) => TypeOf(node) == PyType.Str;

    public static string Str(JsonNode? node) => node!.GetValue<string>();

    /// <summary>Python truthiness.</summary>
    public static bool Truthy(JsonNode? node) => TypeOf(node) switch
    {
        PyType.None => false,
        PyType.Bool => node!.GetValue<bool>(),
        PyType.Int => !Integer(node!).IsZero,
        PyType.Float => Double(node!) != 0,
        PyType.Str => Str(node).Length > 0,
        PyType.List => node!.AsArray().Count > 0,
        _ => node!.AsObject().Count > 0,
    };

    /// <summary>Python <c>==</c> (deep; <c>1 == 1.0 == True</c>).</summary>
    public static bool Equal(JsonNode? a, JsonNode? b)
    {
        var (ta, tb) = (TypeOf(a), TypeOf(b));
        if (IsNumeric(ta) && IsNumeric(tb))
        {
            if (ta == PyType.Float || tb == PyType.Float)
            {
                return AsDouble(a!, ta) == AsDouble(b!, tb);
            }

            return AsInteger(a!, ta) == AsInteger(b!, tb);
        }

        if (ta != tb)
        {
            return false;
        }

        switch (ta)
        {
            case PyType.None:
                return true;
            case PyType.Str:
                return string.Equals(Str(a), Str(b), StringComparison.Ordinal);
            case PyType.List:
                var (la, lb) = (a!.AsArray(), b!.AsArray());
                if (la.Count != lb.Count)
                {
                    return false;
                }

                for (var i = 0; i < la.Count; i++)
                {
                    if (!Equal(la[i], lb[i]))
                    {
                        return false;
                    }
                }

                return true;
            default:
                var (da, db) = (a!.AsObject(), b!.AsObject());
                if (da.Count != db.Count)
                {
                    return false;
                }

                foreach (var (key, value) in da)
                {
                    if (!db.TryGetPropertyValue(key, out var other) || !Equal(value, other))
                    {
                        return false;
                    }
                }

                return true;
        }
    }

    /// <summary>Single-line <c>pprint.pformat</c> / <c>repr</c> (dict keys sorted, as <c>pprint</c> does).</summary>
    public static string Repr(JsonNode? node)
    {
        var sb = new StringBuilder();
        WriteRepr(sb, node);
        return sb.ToString();
    }

    private static void WriteRepr(StringBuilder sb, JsonNode? node)
    {
        switch (TypeOf(node))
        {
            case PyType.None:
                sb.Append("None");
                break;
            case PyType.Bool:
                sb.Append(node!.GetValue<bool>() ? "True" : "False");
                break;
            case PyType.Int:
                sb.Append(Integer(node!).ToString(CultureInfo.InvariantCulture));
                break;
            case PyType.Float:
                sb.Append(FloatRepr(Double(node!)));
                break;
            case PyType.Str:
                sb.Append(PyRepr.Str(Str(node)));
                break;
            case PyType.List:
                sb.Append('[');
                var first = true;
                foreach (var item in node!.AsArray())
                {
                    sb.Append(first ? string.Empty : ", ");
                    first = false;
                    WriteRepr(sb, item);
                }

                sb.Append(']');
                break;
            default:
                sb.Append('{');
                var firstKey = true;
                foreach (var (key, value) in node!.AsObject().OrderBy(p => p.Key, PyText.Comparer))
                {
                    sb.Append(firstKey ? string.Empty : ", ");
                    firstKey = false;
                    sb.Append(PyRepr.Str(key)).Append(": ");
                    WriteRepr(sb, value);
                }

                sb.Append('}');
                break;
        }
    }

    private static string FloatRepr(double value) =>
        double.IsNaN(value) ? "nan" : double.IsPositiveInfinity(value) ? "inf" : double.IsNegativeInfinity(value) ? "-inf" : PyJson.FloatRepr(value);

    private static bool IsNumeric(PyType type) => type is PyType.Bool or PyType.Int or PyType.Float;

    private static BigInteger Integer(JsonNode node) => BigInteger.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);

    private static double Double(JsonNode node) => double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);

    private static BigInteger AsInteger(JsonNode node, PyType type) =>
        type == PyType.Bool ? (node.GetValue<bool>() ? BigInteger.One : BigInteger.Zero) : Integer(node);

    private static double AsDouble(JsonNode node, PyType type) =>
        type == PyType.Bool ? (node.GetValue<bool>() ? 1 : 0) : Double(node);
}
