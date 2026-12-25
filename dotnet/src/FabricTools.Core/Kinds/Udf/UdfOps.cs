using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.Udf;

/// <summary>Service principal auth is configured but UDF APIs need a user identity.</summary>
public sealed class UdfAuthException(string message) : Exception(message);

/// <summary>User Data Function download / create / overwrite / delete / compare (mirrors <c>udf/ops.py</c> and <c>compare.py</c>).</summary>
public static class UdfOps
{
    public static readonly FabricItemKind Kind = new(
        "UserDataFunction", "userDataFunctions", "udf", "User Data Function", "User Data Function", "User Data Function(s)", "UserDataFunction");

    /// <summary>Fail fast: Fabric User Data Function APIs do not support service principals.</summary>
    public static void CheckUserAuth(Func<string, string?>? getEnv = null)
    {
        if (TokenProviders.ServicePrincipalConfigured(getEnv))
        {
            throw new UdfAuthException(
                "User Data Function APIs require interactive user authentication; service principal (AZURE_TENANT_ID / "
                + "AZURE_CLIENT_ID / AZURE_CLIENT_SECRET) is not supported. Unset those variables and retry.");
        }
    }

    public static JsonObject GetDefinition(FabricClient client, string workspaceId, string udfId) =>
        FabricItemApi.GetDefinition(client, Kind, workspaceId, udfId);

    /// <summary>GET <c>/workspaces/{ws}/userDataFunctions/{id}</c>.</summary>
    public static JsonObject GetItem(FabricClient client, string workspaceId, string udfId) =>
        client.Request(HttpMethod.Get, $"/workspaces/{workspaceId}/userDataFunctions/{udfId}") as JsonObject
        ?? throw new FabricApiException("Get User Data Function returned an empty response");

    /// <summary>POST <c>/workspaces/{ws}/userDataFunctions</c> (typed create, no <c>type</c> field).</summary>
    public static JsonObject Create(FabricClient client, string workspaceId, string displayName, JsonObject definition) =>
        client.Request(
            HttpMethod.Post,
            $"/workspaces/{workspaceId}/userDataFunctions",
            json: new JsonObject { ["displayName"] = displayName, ["definition"] = definition.DeepClone() }) as JsonObject
        ?? throw new FabricApiException("Create User Data Function returned an empty response");

    public static OpResult Download(FabricClient client, WorkItem item, string? name = null)
    {
        if (item.Target?.ItemId is null)
        {
            return new OpResult(false, "download requires workspace:artifact target");
        }

        if (item.File is null)
        {
            return new OpResult(false, "download requires a local --target path");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(name, target.ItemId);
        var dest = UdfDefinition.DetectPath(item.File);
        string written;
        try
        {
            written = UdfDefinition.UnpackDefinition(GetDefinition(client, target.WorkspaceId, target.ItemId), dest);
        }
        catch (Exception exc) when (exc is FabricApiException or UdfDefinitionException or IOException or UnauthorizedAccessException)
        {
            return new OpResult(
                false, $"download failed {reference} -> {DisplayFormat.FormatLocalPath(dest)}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        return new OpResult(true, $"downloaded {reference} -> {DisplayFormat.FormatLocalPath(written)}", target.WorkspaceId, target.ItemId);
    }

    /// <summary>
    /// Create or overwrite one UDF from a local folder or a Fabric origin. Overwrite keeps the target's
    /// <c>connectedDataSources</c> (an origin's own connections are stripped first); this runs after any GUID remap.
    /// </summary>
    public static OpResult Deploy(
        FabricClient client,
        WorkItem item,
        string? displayName = null,
        string? targetName = null,
        Dictionary<string, JsonObject>? originCache = null,
        IReadOnlyDictionary<string, string>? guidMap = null)
    {
        if (item.Target is null)
        {
            return new OpResult(false, "deploy requires a --target");
        }

        if (item.File is null && item.Origin is null)
        {
            return new OpResult(false, "deploy requires a local path or remote --origin");
        }

        if (item.File is not null && item.Origin is not null)
        {
            return new OpResult(false, "deploy cannot mix a local path and a remote --origin");
        }

        var target = item.Target;
        var reference = DisplayFormat.FormatItemRef(targetName, target.ItemId);
        JsonObject definition;
        string sourceLabel;
        var remapSuffix = string.Empty;
        try
        {
            (definition, sourceLabel) = ResolveSource(client, item, originCache);
            if (guidMap is { Count: > 0 })
            {
                (definition, var replaced) = GuidMap.ApplyToDefinition(definition, guidMap);
                remapSuffix = $" (remapped {replaced} GUID(s))";
            }
        }
        catch (Exception exc) when (exc is FabricApiException or UdfDefinitionException or GuidMapException)
        {
            return new OpResult(false, $"deploy source failed: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        if (target.IsCreate)
        {
            var name = !string.IsNullOrEmpty(displayName) ? displayName
                : item.File is not null ? UdfDefinition.DisplayNameFromPath(item.File)
                : OriginDisplayName(client, item.Origin!);
            JsonObject created;
            try
            {
                created = Create(client, target.WorkspaceId, name, definition);
            }
            catch (FabricApiException exc)
            {
                return new OpResult(
                    false,
                    $"create failed in workspace {DisplayFormat.FormatGuid(target.WorkspaceId)} from {sourceLabel}: {exc.Message}",
                    target.WorkspaceId);
            }

            var itemId = ItemNames.Truthy(created["id"]) ?? string.Empty;
            return new OpResult(
                true,
                $"created {DisplayFormat.FormatItemRef(name, itemId)} from {sourceLabel}{remapSuffix}",
                target.WorkspaceId,
                itemId.Length > 0 ? itemId : null);
        }

        bool preserved;
        try
        {
            var sourceJson = UdfDefinition.DefinitionJson(definition);
            if (item.Origin is not null)
            {
                sourceJson = UdfDefinition.StripConnectedDataSources(sourceJson);
            }

            var remoteJson = UdfDefinition.DefinitionJson(GetDefinition(client, target.WorkspaceId, target.ItemId!));
            (var merged, preserved) = UdfDefinition.MergeRemoteConnections(sourceJson, remoteJson);
            if (item.Origin is not null || preserved)
            {
                definition = UdfDefinition.ReplaceDefinitionJson(definition, merged);
            }

            FabricItemApi.UpdateDefinition(
                client, Kind, target.WorkspaceId, target.ItemId!, definition, UdfDefinition.DefinitionHasPlatform(definition));
        }
        catch (Exception exc) when (exc is FabricApiException or UdfDefinitionException)
        {
            return new OpResult(false, $"overwrite failed {reference} from {sourceLabel}: {exc.Message}", target.WorkspaceId, target.ItemId);
        }

        var suffix = preserved ? " (preserved remote connectedDataSources)" : string.Empty;
        return new OpResult(true, $"updated {reference} from {sourceLabel}{suffix}{remapSuffix}", target.WorkspaceId, target.ItemId);
    }

    public static List<OpResult> RunDownloadBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricItemApi.RunBatch(client, Kind, items, "downloading", (item, label) => Download(client, item, label));

    public static List<OpResult> RunDeployBatch(
        FabricClient client,
        IReadOnlyList<WorkItem> items,
        IReadOnlyList<string>? displayNames = null,
        IReadOnlyList<IReadOnlyDictionary<string, string>?>? guidMaps = null)
    {
        var originCache = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        return FabricItemApi.RunDeployBatch(
            client, Kind, items, displayNames, guidMaps, (item, name, label, map) => Deploy(client, item, name, label, originCache, map));
    }

    public static List<OpResult> RunDeleteBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        FabricItemApi.RunBatch(client, Kind, items, "deleting", (item, label) => FabricItemApi.Delete(client, Kind, item, label));

    /// <summary>Multi-part unified diff (JSON pretty-printed; wheels as <c>&lt;binary N bytes&gt;</c>).</summary>
    public static List<CompareResult> RunCompareBatch(FabricClient client, IReadOnlyList<WorkItem> items) =>
        TextCompare.RunBatch(client, Kind, items, CompareHooks(client));

    public static CompareResult Compare(FabricClient client, WorkItem item) => TextCompare.Compare(client, item, CompareHooks(client));

    private static TextCompare.Hooks CompareHooks(FabricClient client) => new(
        path =>
        {
            UdfDefinition.ValidateLocal(path);
            return UdfDefinition.FolderToDiffText(path);
        },
        (workspaceId, itemId) => UdfDefinition.DefinitionToDiffText(GetDefinition(client, workspaceId, itemId)),
        exc => exc is UdfDefinitionException);

    private static string OriginDisplayName(FabricClient client, Target origin)
    {
        try
        {
            var meta = GetItem(client, origin.WorkspaceId, origin.ItemId!);
            return ItemNames.Truthy(meta["displayName"]) ?? ItemNames.Truthy(meta["name"]) ?? Kind.DefaultName;
        }
        catch (FabricApiException)
        {
            return Kind.DefaultName;
        }
    }

    /// <summary><c>Name (shortid)</c> for an origin via the typed UDF GET (bare id when the lookup fails).</summary>
    private static string OriginRef(FabricClient client, Target origin)
    {
        string? name = null;
        try
        {
            var meta = GetItem(client, origin.WorkspaceId, origin.ItemId!);
            name = meta["displayName"] is JsonValue d && d.TryGetValue<string>(out var dn) ? dn
                : meta["name"] is JsonValue n && n.TryGetValue<string>(out var nn) ? nn : null;
            name = string.IsNullOrEmpty(name) ? null : name;
        }
        catch (FabricApiException)
        {
        }

        return DisplayFormat.FormatItemRef(name, origin.ItemId);
    }

    private static (JsonObject Definition, string Label) ResolveSource(
        FabricClient client, WorkItem item, Dictionary<string, JsonObject>? originCache)
    {
        if (item.File is not null)
        {
            return (UdfDefinition.PackDefinition(item.File), DisplayFormat.FormatLocalPath(item.File));
        }

        var origin = item.Origin!;
        var label = $"origin {OriginRef(client, origin)}";
        var key = origin.Label();
        if (originCache is null || !originCache.TryGetValue(key, out var definition))
        {
            definition = GetDefinition(client, origin.WorkspaceId, origin.ItemId!);
            originCache?.Add(key, definition);
        }

        return (definition, label);
    }
}
