using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds;

/// <summary>
/// Names one Fabric item kind for the shared helpers: item <c>type</c>, typed URL segment
/// (<c>/workspaces/{ws}/{UrlSegment}/{id}</c>), spinner label, and the wording its Python module uses.
/// </summary>
/// <param name="ItemType">Fabric item type (<c>Dataflow</c>).</param>
/// <param name="UrlSegment">Typed REST collection (<c>dataflows</c>).</param>
/// <param name="StatusLabel">Spinner / status module label (<c>dataflow</c>).</param>
/// <param name="DefinitionTitle">Subject of "… definition response was empty" (<c>Dataflow</c>).</param>
/// <param name="CreateNoun">Subject of "Create … returned an empty response" (<c>dataflow</c>).</param>
/// <param name="Plural">Confirm-prompt noun (<c>dataflow(s)</c>).</param>
/// <param name="DefaultName">Fallback display name (<c>Dataflow</c>).</param>
public sealed record FabricItemKind(
    string ItemType,
    string UrlSegment,
    string StatusLabel,
    string DefinitionTitle,
    string CreateNoun,
    string Plural,
    string DefaultName);

/// <summary>Typed-URL definition calls and batch loops shared by the Fabric folder kinds.</summary>
public static class FabricItemApi
{
    /// <summary>POST getDefinition and return the definition object (parts).</summary>
    public static JsonObject GetDefinition(
        FabricClient client, FabricItemKind kind, string workspaceId, string itemId, IReadOnlyDictionary<string, string>? query = null) =>
        ExtractDefinition(
            client.Request(HttpMethod.Post, $"/workspaces/{workspaceId}/{kind.UrlSegment}/{itemId}/getDefinition", query),
            kind);

    /// <summary>POST /items to create an item with a definition.</summary>
    public static JsonObject Create(FabricClient client, FabricItemKind kind, string workspaceId, string displayName, JsonObject definition)
    {
        var payload = new JsonObject
        {
            ["displayName"] = displayName,
            ["type"] = kind.ItemType,
            ["definition"] = definition.DeepClone(),
        };
        return client.Request(HttpMethod.Post, $"/workspaces/{workspaceId}/items", json: payload) as JsonObject
            ?? throw new FabricApiException($"Create {kind.CreateNoun} returned an empty response");
    }

    /// <summary>POST updateDefinition (<c>updateMetadata=true</c> when the definition carries <c>.platform</c>).</summary>
    public static JsonNode? UpdateDefinition(
        FabricClient client, FabricItemKind kind, string workspaceId, string itemId, JsonObject definition, bool updateMetadata = false) =>
        client.Request(
            HttpMethod.Post,
            $"/workspaces/{workspaceId}/{kind.UrlSegment}/{itemId}/updateDefinition",
            updateMetadata ? new Dictionary<string, string> { ["updateMetadata"] = "true" } : null,
            new JsonObject { ["definition"] = definition.DeepClone() });

    /// <summary>Soft-delete one remote item.</summary>
    public static OpResult Delete(FabricClient client, FabricItemKind kind, WorkItem item, string? name = null)
    {
        if (item.Target?.ItemId is null)
        {
            return new OpResult(false, "delete requires workspace:artifact target");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(name, target.ItemId);
        try
        {
            client.Request(HttpMethod.Delete, $"/workspaces/{target.WorkspaceId}/{kind.UrlSegment}/{target.ItemId}");
        }
        catch (FabricApiException exc)
        {
            return new OpResult(false, $"delete failed {reference}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"deleted {reference}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>Download or delete loop: <c>n of m · {label}: {verb} (Name)…</c>, then <paramref name="run"/> per item.</summary>
    public static List<OpResult> RunBatch(
        FabricClient client,
        FabricItemKind kind,
        IReadOnlyList<WorkItem> items,
        string verb,
        Func<WorkItem, string?, OpResult> run)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<OpResult>();
        foreach (var item in items)
        {
            var label = ItemNames.StatusItemLabel(client, item.Target);
            progress.Advance(ActivityStatus.StatusDetail(kind.StatusLabel, verb, label));
            results.Add(run(item, label));
        }

        return results;
    }

    /// <summary>Deploy loop: <c>creating</c> for workspace targets, <c>deploying</c> otherwise.</summary>
    public static List<OpResult> RunDeployBatch(
        FabricClient client,
        FabricItemKind kind,
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string>? displayNames,
        IReadOnlyList<IReadOnlyDictionary<string, string>?>? guidMaps,
        Func<WorkItem, string?, string?, IReadOnlyDictionary<string, string>?, OpResult> run)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<OpResult>();
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var name = displayNames is not null && index < displayNames.Count ? displayNames[index] : null;
            var map = guidMaps is not null && index < guidMaps.Count ? guidMaps[index] : null;
            var label = ItemNames.StatusItemLabel(client, item.Target, fallback: name);
            var verb = item.Target is { IsCreate: true } ? "creating" : "deploying";
            progress.Advance(ActivityStatus.StatusDetail(kind.StatusLabel, verb, label));
            results.Add(run(item, name, label, map));
        }

        return results;
    }

    /// <summary>Create-time display name from a remote origin item (<see cref="FabricItemKind.DefaultName"/> on failure).</summary>
    public static string OriginDisplayName(FabricClient client, FabricItemKind kind, Target origin)
    {
        try
        {
            var meta = client.GetItem(origin.WorkspaceId, origin.ItemId!);
            return ItemNames.Truthy(meta["displayName"]) ?? ItemNames.Truthy(meta["name"]) ?? kind.DefaultName;
        }
        catch (FabricApiException)
        {
            return kind.DefaultName;
        }
    }

    private static JsonObject ExtractDefinition(JsonNode? result, FabricItemKind kind)
    {
        if (result is not JsonObject obj)
        {
            throw new FabricApiException($"{kind.DefinitionTitle} definition response was empty");
        }

        if (obj["definition"] is JsonObject definition)
        {
            return definition;
        }

        if (obj.ContainsKey("parts"))
        {
            return obj;
        }

        throw new FabricApiException($"{kind.DefinitionTitle} definition response missing 'definition'", details: obj);
    }
}
