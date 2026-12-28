using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;

namespace FabricTools.Sync;

/// <summary>Remote name lookups for messages and spinner labels (mirrors the helpers in <c>confirm.py</c>).</summary>
public static class ItemNames
{
    /// <summary><c>Name (shortid)</c> for a workspace, or <c>shortid (unavailable: …)</c>.</summary>
    public static string ResolveWorkspaceName(FabricClient client, string workspaceId)
    {
        JsonObject data;
        try
        {
            data = client.GetWorkspace(workspaceId);
        }
        catch (FabricApiException exc)
        {
            return $"{DisplayFormat.FormatGuid(workspaceId)} (unavailable: {exc.Message})";
        }

        return DisplayFormat.FormatItemRef(Truthy(data["displayName"]) ?? Truthy(data["name"]), workspaceId);
    }

    /// <summary><c>Name (shortid, type=Notebook)</c>; <c>(new notebook)</c> for create targets.</summary>
    public static string ResolveItemName(FabricClient client, Target target)
    {
        if (target.ItemId is null)
        {
            return "(new notebook)";
        }

        JsonObject data;
        try
        {
            data = client.GetItem(target.WorkspaceId, target.ItemId);
        }
        catch (FabricApiException exc)
        {
            return $"{DisplayFormat.FormatGuid(target.ItemId)} (unavailable: {exc.Message})";
        }

        var name = Truthy(data["displayName"]) ?? Truthy(data["name"]) ?? target.ItemId;
        var type = Truthy(data["type"]);
        var suffix = type is not null ? $", type={type}" : string.Empty;
        return $"{name} ({DisplayFormat.FormatGuid(target.ItemId)}{suffix})";
    }

    /// <summary>Fabric item display name only (falls back to the item id; <c>-</c> without one).</summary>
    public static string ItemDisplayName(FabricClient client, Target target)
    {
        if (target.ItemId is null)
        {
            return "-";
        }

        JsonObject data;
        try
        {
            data = client.GetItem(target.WorkspaceId, target.ItemId);
        }
        catch (FabricApiException)
        {
            return target.ItemId;
        }

        var name = StringOf(data["displayName"]) is { } dn && dn.Length > 0 ? dn : StringOf(data["name"]);
        return name is not null && name.Trim().Length > 0 ? name.Trim() : target.ItemId;
    }

    /// <summary><c>Name (shortid)</c> for a remote-to-remote source item.</summary>
    public static string OriginRef(FabricClient client, Target origin) =>
        DisplayFormat.FormatItemRef(ItemDisplayName(client, origin), origin.ItemId);

    /// <summary>
    /// Display name for spinner brackets: <paramref name="fallback"/> without an item id (create),
    /// otherwise the remote name (the id when the lookup fails).
    /// </summary>
    public static string? StatusItemLabel(FabricClient client, Target? target, string? fallback = null) =>
        target?.ItemId is null ? fallback : ItemDisplayName(client, target);

    /// <summary>Display name for a workspace item id (joined model downloads, etc.).</summary>
    public static string StatusItemLabelForId(FabricClient client, string workspaceId, string itemId) =>
        ItemDisplayName(client, new Target(workspaceId, itemId));

    /// <summary>Notebook display name (<c>Notebook</c> for create targets).</summary>
    public static string NotebookDisplayName(FabricClient client, Target target) =>
        target.ItemId is null ? "Notebook" : ItemDisplayName(client, target);

    /// <summary>Python <c>str(x)</c> when <c>x</c> is truthy (non-empty string or other non-empty JSON), else null.</summary>
    internal static string? Truthy(JsonNode? node) => node switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>() is { Length: > 0 } s ? s : null,
        JsonValue v when v.GetValueKind() is JsonValueKind.False or JsonValueKind.Null => null,
        _ => node.ToJsonString(),
    };

    internal static string? StringOf(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
