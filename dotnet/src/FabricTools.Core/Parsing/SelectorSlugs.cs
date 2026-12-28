using FabricTools.Manifests;

namespace FabricTools.Parsing;

/// <summary>Kind expected from link selectors, and where to report unrecognised type segments.</summary>
public sealed record SelectorKindCheck(string Kind, Action<string>? Warn = null);

/// <summary>
/// Type segments of portal / REST links (<c>groups/ws/&lt;slug&gt;/item</c>) mapped to command kinds.
/// Matching is case-insensitive; <c>items</c> fits every kind.
/// </summary>
public static class SelectorSlugs
{
    private const string Any = "items";

    private static readonly Dictionary<string, string[]> KindsBySlug = new(StringComparer.OrdinalIgnoreCase)
    {
        ["synapsenotebooks"] = [ManifestKinds.Notebook],
        ["notebooks"] = [ManifestKinds.Notebook],
        ["dataflows-gen2"] = [ManifestKinds.Dataflow],
        ["dataflows"] = [ManifestKinds.Dataflow, ManifestKinds.DataflowGen1],
        ["pipelines"] = [ManifestKinds.Pipeline],
        ["datapipelines"] = [ManifestKinds.Pipeline],
        ["userdatafunctions"] = [ManifestKinds.Udf],
        ["sparkenvironments"] = [ManifestKinds.Environment],
        ["environments"] = [ManifestKinds.Environment],
        ["variablelibraries"] = [ManifestKinds.VariableLibrary],
        ["variable-libraries"] = [ManifestKinds.VariableLibrary],
        ["orgapps"] = [ManifestKinds.OrgApp],
        ["datasets"] = [ManifestKinds.SemanticModel],
        ["semanticmodels"] = [ManifestKinds.SemanticModel],
        ["reports"] = [ManifestKinds.Report, ManifestKinds.PaginatedReport],
        ["rdlreports"] = [ManifestKinds.PaginatedReport],
    };

    /// <summary>
    /// Validate <paramref name="slug"/> of <paramref name="piece"/> against <paramref name="check"/>:
    /// a known slug of another kind throws; an unknown slug is reported through <see cref="SelectorKindCheck.Warn"/>.
    /// </summary>
    public static void Check(string slug, string piece, string option, SelectorKindCheck check)
    {
        if (string.Equals(slug, Any, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!KindsBySlug.TryGetValue(slug, out var kinds))
        {
            check.Warn?.Invoke($"Unrecognised item type '{slug}' in {option} '{piece}'; using its workspace and item ids.");
            return;
        }

        if (!kinds.Contains(check.Kind, StringComparer.Ordinal))
        {
            throw new ParseException(
                $"{option} '{piece}' is a '{slug}' link ({string.Join(" / ", kinds)}), not {check.Kind}; " +
                $"expected {string.Join(", ", SlugsFor(check.Kind))} or {Any}");
        }
    }

    /// <summary>Known slugs for <paramref name="kind"/>, in table order.</summary>
    public static IEnumerable<string> SlugsFor(string kind) =>
        KindsBySlug.Where(p => p.Value.Contains(kind, StringComparer.Ordinal)).Select(p => p.Key);
}
