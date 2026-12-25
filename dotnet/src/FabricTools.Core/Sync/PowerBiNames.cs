using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;

namespace FabricTools.Sync;

/// <summary>Workspace lookups for the kinds that only use the Power BI API (mirrors <c>confirm.py</c> / <c>validate.py</c>).</summary>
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
}
