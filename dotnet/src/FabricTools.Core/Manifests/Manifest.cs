using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Compat;
using FabricTools.Definitions;
using FabricTools.Display;
using FabricTools.Parsing;

namespace FabricTools.Manifests;

/// <summary>Deployment manifest (<c>.ftdep</c>) load/save helpers, schema v3 packs (mirrors <c>manifest.py</c>).</summary>
public static class Manifest
{
    public const int SchemaVersionV3 = 3;
    public const string Suffix = ".ftdep";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Resolve a <c>-m</c> value to a <c>.ftdep</c> path (the file need not exist).</summary>
    public static string ResolvePath(string value)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            throw new ManifestException("manifest path/stem is empty");
        }

        var path = PyPath.Normalize(text);
        if (!string.Equals(PyPath.Suffix(path), Suffix, StringComparison.OrdinalIgnoreCase))
        {
            path = PyPath.WithName(path, PyPath.Name(path) + Suffix);
        }

        return path;
    }

    /// <summary><c>manifest inspect -m</c>: an existing directory, else a <c>.ftdep</c> path.</summary>
    public static string ResolveInspectTarget(string value)
    {
        var text = value.Trim();
        if (text.Length == 0)
        {
            throw new ManifestException("manifest path/stem is empty");
        }

        var path = PyPath.Normalize(text);
        return Directory.Exists(path) ? path : ResolvePath(path);
    }

    /// <summary>Load and validate a schema v3 pack <c>.ftdep</c> JSON file.</summary>
    public static DeploymentManifest Load(string path)
    {
        var shown = PyPath.Normalize(path);
        if (!System.IO.File.Exists(path))
        {
            throw new ManifestException($"manifest not found: {shown}");
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(System.IO.File.ReadAllText(path, Encoding.UTF8));
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException or JsonException or DecoderFallbackException)
        {
            throw new ManifestException($"failed to read manifest {shown}: {exc.Message}", exc);
        }

        if (root is not JsonObject raw)
        {
            throw new ManifestException($"manifest root must be a JSON object: {shown}");
        }

        var schemaNode = raw["schemaVersion"];
        if (schemaNode is null)
        {
            throw new ManifestException($"manifest missing schemaVersion (required: v{SchemaVersionV3})");
        }

        // Python isinstance(x, int) also accepts booleans (True == 1).
        int schemaVersion;
        string schemaText;
        switch (schemaNode.GetValueKind())
        {
            case JsonValueKind.True or JsonValueKind.False:
                schemaVersion = schemaNode.GetValueKind() == JsonValueKind.True ? 1 : 0;
                schemaText = schemaVersion == 1 ? "True" : "False";
                break;
            case JsonValueKind.Number when IsIntegerLiteral(schemaNode, out var number):
                schemaVersion = number;
                schemaText = schemaNode.ToJsonString();
                break;
            default:
                throw new ManifestException($"invalid schemaVersion in {shown}");
        }

        if (schemaVersion != SchemaVersionV3 || schemaNode.GetValueKind() != JsonValueKind.Number)
        {
            throw new ManifestException(
                $"This schema version is no longer supported (provided: v{schemaText}, minimum: v{SchemaVersionV3})");
        }

        if (DefinitionParts.StringOf(raw["kind"]) is not { } kindRaw || kindRaw.Trim().Length == 0)
        {
            throw new ManifestException($"manifest missing kind: {shown}");
        }

        var kind = kindRaw.Trim();
        if (kind != ManifestKinds.Pack)
        {
            throw new ManifestException(
                $"manifest kind must be '{ManifestKinds.Pack}' in {shown} (got '{kind}'); rewrite as a v3 pack");
        }

        if (raw["entries"] is not JsonArray { Count: > 0 } entriesRaw)
        {
            throw new ManifestException($"manifest must contain a non-empty entries array: {shown}");
        }

        var baseDir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var packRemap = ParseOptionalPath(raw["remap"], baseDir, "remap", shown, index: null);
        var entries = entriesRaw.Select((item, index) => ParseEntry(item, baseDir, index, shown)).ToList();
        return new DeploymentManifest(ManifestKinds.Pack, entries, schemaVersion, packRemap);
    }

    /// <summary>
    /// Write <paramref name="manifest"/> as JSON when it differs from the existing file. Returns
    /// the path and whether it was written (false when the file already matches).
    /// </summary>
    public static (string Path, bool Written) Save(string path, DeploymentManifest manifest)
    {
        var resolved = ResolvePath(path);
        if (manifest.Entries.Count == 0)
        {
            throw new ManifestException("cannot save manifest with no entries");
        }

        if (manifest.Kind != ManifestKinds.Pack)
        {
            throw new ManifestException($"cannot save manifest kind '{manifest.Kind}'; must be pack");
        }

        if (manifest.SchemaVersion != SchemaVersionV3)
        {
            throw new ManifestException($"cannot save schemaVersion {manifest.SchemaVersion}; must be {SchemaVersionV3}");
        }

        var baseDir = Path.GetDirectoryName(Path.GetFullPath(resolved))!;
        var payload = new JsonObject
        {
            ["schemaVersion"] = SchemaVersionV3,
            ["kind"] = ManifestKinds.Pack,
            ["entries"] = new JsonArray([.. manifest.Entries.Select(e => (JsonNode)EntryToJson(e, baseDir))]),
        };
        if (manifest.Remap is not null)
        {
            payload["remap"] = PathToStored(manifest.Remap, baseDir);
        }

        var text = PyJson.Dumps(payload) + "\n";
        if (System.IO.File.Exists(resolved))
        {
            try
            {
                // Python text mode: universal newlines on read, so CRLF and LF files compare equal.
                if (NormalizeNewlines(System.IO.File.ReadAllText(resolved, Utf8NoBom)) == text)
                {
                    return (resolved, false);
                }
            }
            catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
            {
                throw new ManifestException($"failed to read manifest {resolved}: {exc.Message}", exc);
            }
        }

        try
        {
            Directory.CreateDirectory(baseDir);
            // Python text mode writes os.linesep (CRLF on Windows).
            System.IO.File.WriteAllText(resolved, text.Replace("\n", System.Environment.NewLine, StringComparison.Ordinal), Utf8NoBom);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            throw new ManifestException($"failed to write manifest {resolved}: {exc.Message}", exc);
        }

        return (resolved, true);
    }

    /// <summary>
    /// Homogeneous pack entries as work items plus optional display names. Every entry
    /// <c>kind</c> must match <paramref name="expectedKind"/> (mixed packs use <c>fabric-tools pack</c>).
    /// </summary>
    public static (List<WorkItem> Items, List<string?> Names) WorkItemsFrom(
        DeploymentManifest manifest, string expectedKind = ManifestKinds.Notebook)
    {
        RequirePack(manifest);
        RequireHomogeneousKind(manifest, expectedKind);

        var items = new List<WorkItem>();
        var names = new List<string?>();
        foreach (var entry in manifest.Entries)
        {
            var origin = entry.HasOrigin ? new Target(entry.OriginWorkspaceId!, entry.OriginItemId) : null;

            // Manifest files always name the artifact; a trailing separator would mean a folder to put it in.
            var file = entry.File is null ? null : PyPath.Normalize(entry.File);
            items.Add(new WorkItem(new Target(entry.WorkspaceId, entry.ItemId), file, origin));
            names.Add(entry.DisplayName);
        }

        return (items, names);
    }

    /// <summary>Delete work items from a homogeneous pack; every entry needs <c>itemId</c>. Never rewrites the file.</summary>
    public static List<WorkItem> DeleteTargetsFrom(DeploymentManifest manifest, string expectedKind)
    {
        RequirePack(manifest);
        RequireHomogeneousKind(manifest, expectedKind);
        RequireItemIds(manifest);
        return [.. manifest.Entries.Select(entry => new WorkItem(new Target(entry.WorkspaceId, entry.ItemId), null))];
    }

    /// <summary>Delete needs <c>itemId</c> on every entry (checked across a whole pack before anything is deleted).</summary>
    public static void RequireItemIds(DeploymentManifest manifest)
    {
        var missing = manifest.Entries
            .Select((entry, index) => entry.ItemId is null ? $"entries[{index}] workspaceId={entry.WorkspaceId}" : null)
            .OfType<string>()
            .ToList();
        if (missing.Count > 0)
        {
            throw new ManifestException(
                "delete via --manifest requires itemId on every entry; missing on: " + string.Join(", ", missing));
        }
    }

    /// <summary>
    /// Build a v3 pack from effective work items (one entry kind). <paramref name="itemIdOverrides"/>
    /// (e.g. create results) replaces item ids where set; <paramref name="semanticModelIdOverrides"/>
    /// sets report <c>semanticModelId</c>; <paramref name="remap"/> is the pack default and
    /// <paramref name="entryRemaps"/> per entry; <paramref name="entryParameters"/> keeps run parameters per entry;
    /// <paramref name="prune"/> / <paramref name="includeMembers"/> are stored on <c>semantic-model-role</c> entries.
    /// </summary>
    public static DeploymentManifest FromWorkItems(
        IReadOnlyList<WorkItem> items,
        string kind = ManifestKinds.Notebook,
        IReadOnlyList<string?>? displayNames = null,
        IReadOnlyList<string?>? itemIdOverrides = null,
        IReadOnlyList<string?>? semanticModelIdOverrides = null,
        string? remap = null,
        IReadOnlyList<string?>? entryRemaps = null,
        IReadOnlyList<JsonObject?>? entryParameters = null,
        bool prune = false,
        bool includeMembers = false)
    {
        if (items.Count == 0)
        {
            throw new ManifestException("cannot build manifest from empty work item list");
        }

        if (!ManifestKinds.ItemKinds.Contains(kind))
        {
            throw new ManifestException($"unknown entry kind '{kind}'");
        }

        var names = displayNames?.ToList() ?? [.. Enumerable.Repeat<string?>(null, items.Count)];
        if (names.Count == 1 && items.Count > 1)
        {
            names = [.. Enumerable.Repeat(names[0], items.Count)];
        }

        if (names.Count != items.Count)
        {
            throw new ManifestException(
                $"display name count ({names.Count}) must be 1 or match work items ({items.Count})");
        }

        var overrides = itemIdOverrides?.ToList() ?? [.. Enumerable.Repeat<string?>(null, items.Count)];
        if (overrides.Count != items.Count)
        {
            throw new ManifestException(
                $"item_id override count ({overrides.Count}) must match work items ({items.Count})");
        }

        var smOverrides = semanticModelIdOverrides?.ToList() ?? [.. Enumerable.Repeat<string?>(null, items.Count)];
        if (smOverrides.Count != items.Count)
        {
            throw new ManifestException(
                $"semantic_model_id override count ({smOverrides.Count}) must match work items ({items.Count})");
        }

        var remaps = entryRemaps?.ToList() ?? [.. Enumerable.Repeat<string?>(null, items.Count)];
        if (remaps.Count != items.Count)
        {
            throw new ManifestException(
                $"entry remap count ({remaps.Count}) must match work items ({items.Count})");
        }

        var parameters = entryParameters?.ToList() ?? [.. Enumerable.Repeat<JsonObject?>(null, items.Count)];
        if (parameters.Count != items.Count)
        {
            throw new ManifestException(
                $"entry parameters count ({parameters.Count}) must match work items ({items.Count})");
        }

        var packRemap = string.IsNullOrEmpty(remap) ? null : PyPath.Resolve(remap);

        var entries = new List<ManifestEntry>();
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Target is null)
            {
                throw new ManifestException("manifest entry requires a target");
            }

            if (item.File is null && item.Origin is null)
            {
                throw new ManifestException("manifest entry requires a local file or origin");
            }

            if (item.File is not null && item.Origin is not null)
            {
                throw new ManifestException("manifest entry cannot have both file and origin");
            }

            if (item.Origin is not null && item.Origin.ItemId is null)
            {
                throw new ManifestException("manifest origin requires workspace:artifact");
            }

            entries.Add(new ManifestEntry(
                Kind: kind,
                WorkspaceId: item.Target.WorkspaceId,
                File: item.File,
                ItemId: string.IsNullOrEmpty(overrides[i]) ? item.Target.ItemId : overrides[i],
                DisplayName: names[i],
                OriginWorkspaceId: item.Origin?.WorkspaceId,
                OriginItemId: item.Origin?.ItemId,
                SemanticModelId: smOverrides[i],
                Remap: string.IsNullOrEmpty(remaps[i]) ? null : PyPath.Resolve(remaps[i]!),
                Parameters: ManifestKinds.ParameterKinds.Contains(kind) ? parameters[i] : null,
                Prune: kind == ManifestKinds.SemanticModelRole && prune,
                IncludeMembers: kind == ManifestKinds.SemanticModelRole && includeMembers));
        }

        return new DeploymentManifest(ManifestKinds.Pack, entries, SchemaVersionV3, packRemap);
    }

    /// <summary>GUID remap path for <paramref name="entry"/> (entry wins over the pack default).</summary>
    public static string? EffectiveRemapPath(DeploymentManifest manifest, ManifestEntry entry) =>
        entry.Remap ?? manifest.Remap;

    /// <summary>
    /// Per-entry GUID maps from pack/entry remap refs (null for kinds without remap). With
    /// <paramref name="expectedKind"/> the pack must be homogeneous.
    /// </summary>
    public static List<GuidMapSpec?> EntryGuidMaps(DeploymentManifest manifest, string? expectedKind = null)
    {
        RequirePack(manifest);
        if (expectedKind is not null)
        {
            RequireHomogeneousKind(manifest, expectedKind);
        }

        var specs = new List<GuidMapSpec?>();
        for (var index = 0; index < manifest.Entries.Count; index++)
        {
            var entry = manifest.Entries[index];
            var path = EffectiveRemapPath(manifest, entry);
            if (path is null || !ManifestKinds.RemapKinds.Contains(entry.Kind))
            {
                specs.Add(null);
                continue;
            }

            try
            {
                specs.Add(new GuidMapSpec(path, GuidMap.Load(path)));
            }
            catch (GuidMapException exc)
            {
                throw new ManifestException($"entries[{index}] remap failed ({path}): {exc.Message}", exc);
            }
        }

        return specs;
    }

    /// <summary>Deploy order (or delete order when <paramref name="reverse"/>); declaration order kept within a kind.</summary>
    public static List<ManifestEntry> OrderPackEntries(IEnumerable<ManifestEntry> entries, bool reverse = false)
    {
        var ordered = entries
            .Select((entry, index) => (entry, index))
            .OrderBy(pair => KindRank(pair.entry.Kind))
            .ThenBy(pair => pair.index)
            .Select(pair => pair.entry)
            .ToList();
        if (!reverse)
        {
            return ordered;
        }

        // Reverse kind groups while keeping declaration order within each kind.
        var groups = Group(ordered);
        groups.Reverse();
        return [.. groups.SelectMany(g => g.Entries)];
    }

    /// <summary>Order, then group contiguous same-kind entries for pack orchestration.</summary>
    public static List<(string Kind, List<ManifestEntry> Entries)> GroupPackEntriesByKind(
        IEnumerable<ManifestEntry> entries, bool reverse = false) =>
        Group(OrderPackEntries(entries, reverse));

    /// <summary>Per-index item ids from operation results (only successful results with an id).</summary>
    public static List<string?> ItemIdOverridesFromResults(IEnumerable<IItemResult> results) =>
        [.. results.Select(r => r.Ok && !string.IsNullOrEmpty(r.ItemId) ? r.ItemId : null)];

    /// <summary>Per-index <c>semanticModelId</c> from report-like operation results.</summary>
    public static List<string?> SemanticModelIdOverridesFromResults(IEnumerable<IItemResult> results) =>
        [.. results.Select(r => r.Ok && !string.IsNullOrEmpty(r.SemanticModelId) ? r.SemanticModelId : null)];

    public static List<string?> SemanticModelIds(DeploymentManifest manifest) =>
        [.. manifest.Entries.Select(e => e.SemanticModelId)];

    /// <summary><c>*.ftdep</c> files in <paramref name="directory"/> (default: cwd), sorted by name.</summary>
    public static List<string> ListPaths(string? directory = null)
    {
        var root = directory ?? Directory.GetCurrentDirectory();
        if (!Directory.Exists(root))
        {
            throw new ManifestException($"directory not found: {PyPath.Normalize(root)}");
        }

        return [.. Directory.EnumerateFiles(root)
            .Where(p => string.Equals(PyPath.Suffix(p), Suffix, StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.Combine(root, Path.GetFileName(p)))
            .OrderBy(p => Path.GetFileName(p).ToLowerInvariant(), StringComparer.Ordinal)];
    }

    /// <summary>Delete an existing <c>.ftdep</c> (caller confirms).</summary>
    public static string DeleteFile(string path)
    {
        var resolved = ResolvePath(path);
        if (!System.IO.File.Exists(resolved))
        {
            throw new ManifestException($"manifest not found: {resolved}");
        }

        try
        {
            System.IO.File.Delete(resolved);
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            throw new ManifestException($"failed to delete manifest {resolved}: {exc.Message}", exc);
        }

        return resolved;
    }

    /// <summary>
    /// Move an existing <c>.ftdep</c> to a file path, creating parents (caller confirms). In another folder the manifest is
    /// rewritten so its relative <c>file</c> / <c>remap</c> paths still point at the same files.
    /// </summary>
    public static (string Source, string Destination) MoveFile(string source, string destination)
    {
        var src = ResolvePath(source);
        var dst = ResolvePath(destination);
        if (!System.IO.File.Exists(src))
        {
            throw new ManifestException($"manifest not found: {src}");
        }

        if (PyPath.SamePath(src, dst))
        {
            throw new ManifestException("source and destination are the same path");
        }

        if (Directory.Exists(dst))
        {
            throw new ManifestException($"destination is a directory: {dst}");
        }

        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(dst))!;
            Directory.CreateDirectory(folder);
            if (!PyPath.SamePath(folder, Path.GetDirectoryName(Path.GetFullPath(src))!) && TryLoad(src) is { } loaded)
            {
                Save(dst, loaded);
                System.IO.File.Delete(src);
            }
            else
            {
                System.IO.File.Move(src, dst, overwrite: true);
            }
        }
        catch (Exception exc) when (exc is IOException or UnauthorizedAccessException)
        {
            throw new ManifestException($"failed to move manifest {src} to {dst}: {exc.Message}", exc);
        }

        return (src, dst);
    }

    /// <summary><c>null</c> for a manifest this version cannot read (it is then moved as it is).</summary>
    private static DeploymentManifest? TryLoad(string path)
    {
        try
        {
            return Load(path);
        }
        catch (ManifestException)
        {
            return null;
        }
    }

    /// <summary>One-line summary for listing manifests in a directory.</summary>
    public static string FormatInspectLine(DeploymentManifest manifest, string path)
    {
        var kinds = manifest.Entries.Select(e => e.Kind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var kindPart = kinds.Count > 0 ? string.Join(',', kinds) : "?";
        var remapPart = !string.IsNullOrEmpty(manifest.Remap) || manifest.Entries.Any(e => !string.IsNullOrEmpty(e.Remap))
            ? " remap"
            : string.Empty;
        return $"{PyPath.Name(path)}  kind={manifest.Kind}[{kindPart}]  " +
               $"schemaVersion={manifest.SchemaVersion}  entries={manifest.Entries.Count}{remapPart}";
    }

    /// <summary>Human-readable summary for <c>fabric-tools manifest inspect</c>.</summary>
    public static string FormatInspect(DeploymentManifest manifest, string? path = null)
    {
        var lines = new List<string>();
        if (path is not null)
        {
            lines.Add($"manifest: {DisplayFormat.FormatLocalPath(path)}");
        }

        lines.Add($"schemaVersion: {manifest.SchemaVersion}");
        lines.Add($"kind: {manifest.Kind}");
        if (manifest.Remap is not null)
        {
            lines.Add($"remap: {DisplayFormat.FormatLocalPath(manifest.Remap)}");
        }

        lines.Add($"entries: {manifest.Entries.Count}");
        for (var i = 0; i < manifest.Entries.Count; i++)
        {
            var entry = manifest.Entries[i];
            var target = !string.IsNullOrEmpty(entry.ItemId)
                ? $"{entry.WorkspaceId}:{entry.ItemId}"
                : $"{entry.WorkspaceId} (create)";
            var namePart = !string.IsNullOrEmpty(entry.DisplayName) ? $", name={PyRepr.Str(entry.DisplayName)}" : string.Empty;
            var smPart = !string.IsNullOrEmpty(entry.SemanticModelId) ? $", semanticModelId={entry.SemanticModelId}" : string.Empty;
            var remapPart = entry.Remap is not null ? $", remap={DisplayFormat.FormatLocalPath(entry.Remap)}" : string.Empty;
            var parametersPart = entry.Parameters is { Count: > 0 } ? $", parameters={string.Join(',', entry.Parameters.Select(p => p.Key))}" : string.Empty;
            parametersPart += (entry.Prune ? ", prune" : string.Empty) + (entry.IncludeMembers ? ", includeMembers" : string.Empty);
            var source = entry.HasOrigin
                ? $"{entry.OriginWorkspaceId}:{entry.OriginItemId}"
                : DisplayFormat.FormatLocalPath(entry.File!);
            lines.Add($"  {i + 1}. [{entry.Kind}] {target} <- {source}{namePart}{smPart}{remapPart}{parametersPart}");
        }

        return string.Join('\n', lines);
    }

    private static int KindRank(string kind)
    {
        for (var i = 0; i < ManifestKinds.DeployOrder.Count; i++)
        {
            if (ManifestKinds.DeployOrder[i] == kind)
            {
                return i;
            }
        }

        return ManifestKinds.DeployOrder.Count;
    }

    private static List<(string Kind, List<ManifestEntry> Entries)> Group(IEnumerable<ManifestEntry> ordered)
    {
        var groups = new List<(string Kind, List<ManifestEntry> Entries)>();
        foreach (var entry in ordered)
        {
            if (groups.Count > 0 && groups[^1].Kind == entry.Kind)
            {
                groups[^1].Entries.Add(entry);
            }
            else
            {
                groups.Add((entry.Kind, [entry]));
            }
        }

        return groups;
    }

    private static void RequirePack(DeploymentManifest manifest)
    {
        if (manifest.Kind != ManifestKinds.Pack || manifest.SchemaVersion != SchemaVersionV3)
        {
            throw new ManifestException(
                $"manifest kind is '{manifest.Kind}' (schemaVersion={manifest.SchemaVersion}); " +
                $"expected pack schema {SchemaVersionV3}");
        }
    }

    private static void RequireHomogeneousKind(DeploymentManifest manifest, string expectedKind)
    {
        var kinds = manifest.Entries.Select(e => e.Kind).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (kinds.Count != 1 || kinds[0] != expectedKind)
        {
            throw new ManifestException(
                $"manifest pack entry kinds are [{string.Join(", ", kinds)}], expected all '{expectedKind}' " +
                "for this command (use fabric-tools pack for mixed packs)");
        }
    }

    private static bool IsIntegerLiteral(JsonNode node, out int value)
    {
        var text = node.ToJsonString();
        value = 0;
        return text.All(c => char.IsAsciiDigit(c) || c == '-')
               && int.TryParse(text, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static string? ParseOptionalPath(JsonNode? raw, string baseDir, string field, string shown, int? index)
    {
        if (raw is null)
        {
            return null;
        }

        if (DefinitionParts.StringOf(raw) is not { } text)
        {
            var where = index is not null ? $"entries[{index}].{field}" : field;
            throw new ManifestException($"{where} must be a string or omitted in {shown}");
        }

        text = text.Trim();
        return text.Length == 0 ? null : ResolveAgainst(baseDir, text);
    }

    private static string ResolveAgainst(string baseDir, string path) =>
        Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(baseDir, path));

    private static ManifestEntry ParseEntry(JsonNode? rawNode, string baseDir, int index, string shown)
    {
        if (rawNode is not JsonObject raw)
        {
            throw new ManifestException($"entries[{index}] must be an object in {shown}");
        }

        if (DefinitionParts.StringOf(raw["kind"]) is not { } kindRaw || kindRaw.Trim().Length == 0)
        {
            throw new ManifestException($"entries[{index}].kind is required in {shown}");
        }

        var kind = kindRaw.Trim();
        if (!ManifestKinds.ItemKinds.Contains(kind))
        {
            throw new ManifestException($"entries[{index}].kind '{kind}' is not a supported item kind in {shown}");
        }

        if (DefinitionParts.StringOf(raw["workspaceId"]) is not { } workspaceId || workspaceId.Trim().Length == 0)
        {
            throw new ManifestException($"entries[{index}].workspaceId is required in {shown}");
        }

        string? itemId;
        var itemNode = raw["itemId"];
        if (itemNode is null || DefinitionParts.StringOf(itemNode) == string.Empty)
        {
            itemId = null;
        }
        else if (DefinitionParts.StringOf(itemNode) is { } itemText)
        {
            itemId = itemText.Trim() is { Length: > 0 } trimmed ? trimmed : null;
            if (itemId == "*")
            {
                throw new ManifestException(
                    $"entries[{index}].itemId must be a concrete GUID (workspace:* is not allowed in manifests) in {shown}");
            }
        }
        else
        {
            throw new ManifestException($"entries[{index}].itemId must be a string or null in {shown}");
        }

        var fileRaw = DefinitionParts.StringOf(raw["file"]);
        var originWsRaw = DefinitionParts.StringOf(raw["originWorkspaceId"]);
        var originItemRaw = DefinitionParts.StringOf(raw["originItemId"]);

        var hasFile = !string.IsNullOrWhiteSpace(fileRaw);
        var hasOriginWs = !string.IsNullOrWhiteSpace(originWsRaw);
        var hasOriginItem = !string.IsNullOrWhiteSpace(originItemRaw);

        if (hasFile && (hasOriginWs || hasOriginItem))
        {
            throw new ManifestException($"entries[{index}] must use either file or origin, not both in {shown}");
        }

        if (!hasFile && !(hasOriginWs && hasOriginItem))
        {
            throw new ManifestException($"entries[{index}] requires file or originWorkspaceId+originItemId in {shown}");
        }

        if (hasOriginWs != hasOriginItem)
        {
            throw new ManifestException(
                $"entries[{index}] originWorkspaceId and originItemId must both be set in {shown}");
        }

        string? filePath = hasFile ? ResolveAgainst(baseDir, fileRaw!) : null;

        string? originWorkspaceId = null;
        string? originItemId = null;
        if (hasOriginWs && hasOriginItem)
        {
            originWorkspaceId = originWsRaw!.Trim();
            originItemId = originItemRaw!.Trim();
            if (originItemId == "*")
            {
                throw new ManifestException(
                    $"entries[{index}].originItemId must be a concrete GUID (workspace:* is not allowed in manifests) in {shown}");
            }
        }

        var displayNode = raw["displayName"];
        string? displayName = null;
        if (displayNode is not null)
        {
            if (DefinitionParts.StringOf(displayNode) is not { } displayText)
            {
                throw new ManifestException($"entries[{index}].displayName must be a string or omitted in {shown}");
            }

            displayName = displayText.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        }

        string? semanticModelId;
        var smNode = raw["semanticModelId"];
        if (smNode is null || DefinitionParts.StringOf(smNode) == string.Empty)
        {
            semanticModelId = null;
        }
        else if (DefinitionParts.StringOf(smNode) is { } smText)
        {
            semanticModelId = smText.Trim() is { Length: > 0 } trimmed ? trimmed : null;
        }
        else
        {
            throw new ManifestException($"entries[{index}].semanticModelId must be a string or null in {shown}");
        }

        var remap = ParseOptionalPath(raw["remap"], baseDir, "remap", shown, index);
        var parameters = ParseParameters(raw["parameters"], kind, shown, index);
        var prune = ParseRoleFlag(raw["prune"], "prune", kind, shown, index);
        var includeMembers = ParseRoleFlag(raw["includeMembers"], "includeMembers", kind, shown, index);

        return new ManifestEntry(
            Kind: kind,
            WorkspaceId: workspaceId.Trim(),
            File: filePath,
            ItemId: itemId,
            DisplayName: displayName,
            OriginWorkspaceId: originWorkspaceId,
            OriginItemId: originItemId,
            SemanticModelId: semanticModelId,
            Remap: remap,
            Parameters: parameters,
            Prune: prune,
            IncludeMembers: includeMembers);
    }

    /// <summary>Optional boolean that only <c>semantic-model-role</c> entries take.</summary>
    private static bool ParseRoleFlag(JsonNode? node, string field, string kind, string shown, int index)
    {
        if (node is null)
        {
            return false;
        }

        if (node.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ManifestException($"entries[{index}].{field} must be true or false in {shown}");
        }

        if (kind != ManifestKinds.SemanticModelRole)
        {
            throw new ManifestException(
                $"entries[{index}].{field} is only allowed on {ManifestKinds.SemanticModelRole} entries (not {kind}) in {shown}");
        }

        return node.GetValue<bool>();
    }

    /// <summary>
    /// Optional <c>parameters</c> object: strings, numbers and booleans; pipeline entries also take arrays and objects.
    /// Only on <see cref="ManifestKinds.ParameterKinds"/>.
    /// </summary>
    private static JsonObject? ParseParameters(JsonNode? node, string kind, string shown, int index)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonObject parameters)
        {
            throw new ManifestException($"entries[{index}].parameters must be an object in {shown}");
        }

        if (!ManifestKinds.ParameterKinds.Contains(kind))
        {
            throw new ManifestException(
                $"entries[{index}].parameters is only allowed on notebook and pipeline entries (not {kind}) in {shown}");
        }

        foreach (var (name, value) in parameters)
        {
            var kindOfValue = value?.GetValueKind();
            var allowed = kindOfValue is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                || (kind == ManifestKinds.Pipeline && kindOfValue is JsonValueKind.Array or JsonValueKind.Object);
            if (name.Trim().Length == 0 || !allowed)
            {
                throw new ManifestException(
                    $"entries[{index}].parameters.{name} must be a string, number or boolean"
                    + (kind == ManifestKinds.Pipeline ? " (or an array / object)" : string.Empty) + $" in {shown}");
            }
        }

        return parameters.Count == 0 ? null : parameters.DeepClone().AsObject();
    }

    /// <summary>
    /// <paramref name="path"/> relative to the <c>.ftdep</c> folder (<c>../</c> allowed, forward
    /// slashes); absolute only when no relative path exists (another Windows drive).
    /// </summary>
    private static string PathToStored(string path, string baseDir)
    {
        var resolved = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(Path.GetFullPath(baseDir), resolved);
        return Path.IsPathRooted(relative) ? resolved : relative.Replace('\\', '/');
    }

    private static JsonObject EntryToJson(ManifestEntry entry, string baseDir)
    {
        var payload = new JsonObject
        {
            ["kind"] = entry.Kind,
            ["workspaceId"] = entry.WorkspaceId,
            ["itemId"] = entry.ItemId,
        };
        if (entry.HasFile)
        {
            payload["file"] = PathToStored(entry.File!, baseDir);
        }

        if (entry.HasOrigin)
        {
            payload["originWorkspaceId"] = entry.OriginWorkspaceId;
            payload["originItemId"] = entry.OriginItemId;
        }

        if (!string.IsNullOrEmpty(entry.DisplayName))
        {
            payload["displayName"] = entry.DisplayName;
        }

        if (!string.IsNullOrEmpty(entry.SemanticModelId))
        {
            payload["semanticModelId"] = entry.SemanticModelId;
        }

        if (entry.Remap is not null)
        {
            payload["remap"] = PathToStored(entry.Remap, baseDir);
        }

        if (entry.Parameters is { Count: > 0 })
        {
            payload["parameters"] = entry.Parameters.DeepClone();
        }

        if (entry.Prune)
        {
            payload["prune"] = true;
        }

        if (entry.IncludeMembers)
        {
            payload["includeMembers"] = true;
        }

        return payload;
    }

    private static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}
