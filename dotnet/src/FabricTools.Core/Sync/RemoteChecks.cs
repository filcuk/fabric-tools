using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;

namespace FabricTools.Sync;

/// <summary>One dry-run check line (green <c>… ok</c> or an Error panel <c>… fail</c>).</summary>
public sealed record CheckResult(bool Ok, string Message);

/// <summary>Fabric workspace / item dry-run checks shared by the Fabric kinds (mirrors <c>validate.py</c> helpers).</summary>
public static class RemoteChecks
{
    public static CheckResult CheckWorkspace(FabricClient client, string workspaceId)
    {
        System.Text.Json.Nodes.JsonObject data;
        try
        {
            data = client.GetWorkspace(workspaceId);
        }
        catch (FabricApiException exc)
        {
            return new CheckResult(false, $"remote fail: workspace {DisplayFormat.FormatGuid(workspaceId)} — {exc.Message}");
        }

        var name = ItemNames.Truthy(data["displayName"]) ?? ItemNames.Truthy(data["name"]) ?? workspaceId;
        return new CheckResult(true, $"remote ok: workspace '{name}' ({DisplayFormat.FormatGuid(workspaceId)})");
    }

    public static CheckResult CheckItem(
        FabricClient client,
        Target target,
        CommandMode mode,
        string role = "target",
        string expectedType = "Notebook",
        string kindLabel = "notebook")
    {
        var itemId = target.ItemId ?? throw new ArgumentException("item check needs an item id", nameof(target));
        System.Text.Json.Nodes.JsonObject data;
        try
        {
            data = client.GetItem(target.WorkspaceId, itemId);
        }
        catch (FabricApiException exc)
        {
            return new CheckResult(false, $"remote fail: {role} {DisplayFormat.FormatGuid(itemId)} — {exc.Message}");
        }

        var name = ItemNames.Truthy(data["displayName"]) ?? ItemNames.Truthy(data["name"]) ?? itemId;
        var type = ItemNames.Truthy(data["type"]);
        if (type is not null && type != expectedType)
        {
            return new CheckResult(
                false,
                $"remote fail: {role} '{name}' ({DisplayFormat.FormatGuid(itemId)}) is type {type}, expected {expectedType}");
        }

        return new CheckResult(
            true,
            $"remote ok: {role} {kindLabel} '{name}' ({DisplayFormat.FormatGuid(itemId)}) [{mode.ToWord()}]");
    }
}
