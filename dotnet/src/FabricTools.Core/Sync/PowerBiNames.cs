using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;

namespace FabricTools.Sync;

/// <summary>Workspace and item lookups for the kinds that only use the Power BI API (mirrors <c>confirm.py</c> / <c>validate.py</c>).</summary>
public static class PowerBiNames
{
    /// <summary><c>Name (shortid)</c> for a workspace, or <c>shortid (unavailable: …)</c>.</summary>
    public static string ResolveGroupName(PowerBiClient client, string groupId)
    {
        JsonObject data;
        try
        {
            data = client.GetGroup(groupId);
        }
        catch (PowerBiApiException exc)
        {
            return $"{DisplayFormat.FormatGuid(groupId)} (unavailable: {exc.Message})";
        }

        return DisplayFormat.FormatItemRef(ItemNames.Truthy(data["name"]) ?? ItemNames.Truthy(data["displayName"]), groupId);
    }

    /// <summary>Dry-run line for a workspace.</summary>
    public static CheckResult CheckGroup(PowerBiClient client, string groupId)
    {
        JsonObject data;
        try
        {
            data = client.GetGroup(groupId);
        }
        catch (PowerBiApiException exc)
        {
            return new CheckResult(false, $"remote fail: workspace {DisplayFormat.FormatGuid(groupId)} — {exc.Message}");
        }

        var name = ItemNames.Truthy(data["name"]) ?? ItemNames.Truthy(data["displayName"]) ?? groupId;
        return new CheckResult(true, $"remote ok: workspace '{name}' ({DisplayFormat.FormatGuid(groupId)})");
    }

    /// <summary><c>Name (shortid)</c> for an item, or <c>shortid (unavailable: …)</c>.</summary>
    public static string ResolveItemName(PowerBiClient client, PowerBiItemKind kind, Target target)
    {
        if (target.ItemId is null)
        {
            return $"(new {kind.Label})";
        }

        JsonObject data;
        try
        {
            data = kind.GetMeta(client, target);
        }
        catch (PowerBiApiException exc)
        {
            return $"{DisplayFormat.FormatGuid(target.ItemId)} (unavailable: {exc.Message})";
        }

        return DisplayFormat.FormatItemRef(ItemNames.Truthy(data["name"]), target.ItemId);
    }

    /// <summary>Remote name only (the kind's default without an id, the id when the lookup fails).</summary>
    public static string DisplayName(PowerBiClient client, PowerBiItemKind kind, Target target)
    {
        if (target.ItemId is null)
        {
            return kind.DefaultName;
        }

        try
        {
            var data = kind.GetMeta(client, target);
            var name = ItemNames.Truthy(data["name"]) is not null ? data["name"] : data["displayName"];
            return ItemNames.StringOf(name)?.Trim() is { Length: > 0 } text ? text : target.ItemId;
        }
        catch (PowerBiApiException)
        {
            return target.ItemId;
        }
    }

    /// <summary>Name for spinner brackets: <paramref name="fallback"/> for create targets, else the remote name.</summary>
    public static string? StatusName(PowerBiClient client, PowerBiItemKind kind, Target? target, string? fallback = null) =>
        target?.ItemId is null ? fallback : DisplayName(client, kind, target);
}
