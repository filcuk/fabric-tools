using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Display;

namespace FabricTools.Parsing;

/// <summary>Wildcard expansion failed (API error or zero matches).</summary>
public sealed class ExpandException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Expand <c>workspaceId:*</c> selectors into concrete item targets (mirrors <c>remote_expand.py</c>).</summary>
public static class RemoteExpand
{
    public static bool AnyWildcard(IEnumerable<Target> targets) => targets.Any(t => t.Wildcard);

    /// <summary>True when origin or target remotes include <c>workspaceId:*</c>.</summary>
    public static bool ClassifiedHasWildcard(ClassifiedEndpoints classified) =>
        AnyWildcard(classified.OriginRemotes) || AnyWildcard(classified.TargetRemotes);

    /// <summary><c>--filter</c> is only valid when at least one remote uses <c>workspaceId:*</c>.</summary>
    public static void ValidateFilterUsage(string? nameFilter, bool hasWildcard)
    {
        if (string.IsNullOrEmpty(nameFilter))
        {
            return;
        }

        if (!hasWildcard)
        {
            throw new ParseException(
                "--filter / -f is only valid with workspaceId:* (at least one --origin or --target remote must use *)");
        }
    }

    /// <summary>
    /// Replace each <c>workspaceId:*</c> with concrete targets. Concrete selectors are kept as-is
    /// (not filtered). Zero matches for a wildcard throw <see cref="ExpandException"/>.
    /// </summary>
    public static List<Target> ExpandTargets(
        IEnumerable<Target> targets,
        Func<string, IEnumerable<JsonObject>> listItems,
        string? nameFilter,
        string kindLabel)
    {
        var expanded = new List<Target>();
        foreach (var target in targets)
        {
            if (!target.Wildcard)
            {
                expanded.Add(target);
                continue;
            }

            var workspace = DisplayFormat.FormatGuid(target.WorkspaceId);
            List<JsonObject> rows;
            try
            {
                rows = [.. listItems(target.WorkspaceId)];
            }
#pragma warning disable CA1031 // Any list failure surfaces as an expand error (Python catches Exception).
            catch (Exception exc)
#pragma warning restore CA1031
            {
                throw new ExpandException($"failed to list {kindLabel} items in workspace {workspace}: {exc.Message}", exc);
            }

            rows = FilterRowsByName(rows, nameFilter);
            if (rows.Count == 0)
            {
                var needle = string.IsNullOrEmpty(nameFilter) ? null : nameFilter.Trim();
                var detail = string.IsNullOrEmpty(needle) ? string.Empty : $" matching filter {PyRepr.Str(needle)}";
                throw new ExpandException($"no {kindLabel} items{detail} in workspace {workspace}");
            }

            foreach (var row in rows)
            {
                var itemId = RowItemId(row)
                    ?? throw new ExpandException($"list {kindLabel} in workspace {workspace} returned an item without id");
                expanded.Add(new Target(target.WorkspaceId, itemId));
            }
        }

        return expanded;
    }

    /// <summary>Expand wildcards on both origin and target remote sides (same filter).</summary>
    public static ClassifiedEndpoints ExpandClassified(
        ClassifiedEndpoints classified,
        Func<string, IEnumerable<JsonObject>> listItems,
        string? nameFilter,
        string kindLabel) =>
        new(
            ExpandTargets(classified.OriginRemotes, listItems, nameFilter, kindLabel),
            [.. classified.OriginPaths],
            ExpandTargets(classified.TargetRemotes, listItems, nameFilter, kindLabel),
            [.. classified.TargetPaths]);

    /// <summary>
    /// Rows whose display name contains <paramref name="nameFilter"/> (case-insensitive);
    /// Fabric <c>displayName</c> first, then Power BI <c>name</c>.
    /// </summary>
    public static List<JsonObject> FilterRowsByName(IEnumerable<JsonObject> rows, string? nameFilter)
    {
        if (string.IsNullOrEmpty(nameFilter))
        {
            return [.. rows];
        }

        return [.. rows.Where(row => RowDisplayName(row).Contains(nameFilter, StringComparison.OrdinalIgnoreCase))];
    }

    /// <summary>Best-effort display name from a Fabric or Power BI list row.</summary>
    public static string RowDisplayName(JsonObject row) =>
        TruthyText(row["displayName"]) ?? TruthyText(row["name"]) ?? string.Empty;

    /// <summary>Best-effort item id from a Fabric or Power BI list row (<c>id</c>, then <c>objectId</c>).</summary>
    public static string? RowItemId(JsonObject row)
    {
        var id = row["id"];
        var raw = id is null || IsEmptyString(id) ? row["objectId"] : id;
        if (raw is null || IsEmptyString(raw))
        {
            return null;
        }

        return raw is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : raw.ToJsonString();
    }

    private static bool IsEmptyString(JsonNode node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Length == 0;

    /// <summary>Text of a truthy JSON value (Python <c>str(x)</c> after an <c>or</c> chain), else null.</summary>
    private static string? TruthyText(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>() is { Length: > 0 } s ? s : null,
        JsonValue v when v.GetValueKind() is JsonValueKind.False or JsonValueKind.Null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.Number && v.ToJsonString() is "0" or "0.0" => null,
        JsonObject { Count: 0 } or JsonArray { Count: 0 } => null,
        _ => node.ToJsonString(),
    };
}
