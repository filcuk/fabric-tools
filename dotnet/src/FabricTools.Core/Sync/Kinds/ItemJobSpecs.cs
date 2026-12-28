using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Kinds.Pipeline;
using FabricTools.Manifests;
using FabricTools.Parsing;

namespace FabricTools.Sync.Kinds;

/// <summary>Run / refresh commands per kind (mirrors <c>sync/kinds/item_jobs.py</c>).</summary>
public static class ItemJobSpecs
{
    public static readonly ItemJobSpec NotebookRun = new()
    {
        Kind = ManifestKinds.Notebook,
        Noun = "notebook",
        Label = "notebook",
        Verb = "run",
        Progressive = "running",
        JobType = "RunNotebook",
        Parameters = NotebookParameters,
    };

    public static readonly ItemJobSpec PipelineRun = new()
    {
        Kind = ManifestKinds.Pipeline,
        Noun = "pipeline",
        Label = "pipeline",
        Verb = "run",
        Progressive = "running",
        JobType = "Pipeline",
        Progress = PipelineProgress.For,
        Parameters = PipelineParameters.Build,
    };

    /// <summary>
    /// <c>ApplyChangesIfNeeded</c> refreshes the latest saved definition, not the last published one (deploy leaves Gen2
    /// definitions unpublished unless <c>--publish</c>).
    /// </summary>
    public static readonly ItemJobSpec DataflowRefresh = new()
    {
        Kind = ManifestKinds.Dataflow,
        Noun = "dataflow",
        Label = "dataflow",
        Verb = "refresh",
        Progressive = "refreshing",
        JobType = "Refresh",
        ExecutionData = new JsonObject { ["executeOption"] = "ApplyChangesIfNeeded" },
    };

    /// <summary><c>{name: {value, type}}</c>; overrides the notebook's parameters cell. No suffix means <c>string</c>.</summary>
    private static JsonObject NotebookParameters(FabricClient client, Target target, IReadOnlyList<JobParameter> parameters)
    {
        var result = new JsonObject();
        foreach (var parameter in parameters)
        {
            var type = parameter.Type ?? "string";
            result[parameter.Name] = new JsonObject
            {
                ["value"] = ItemJobParameters.TypedValue(parameter, type),
                ["type"] = type,
            };
        }

        return result;
    }

    public static readonly ItemJobSpec SemanticModelRefresh = new()
    {
        Kind = ManifestKinds.SemanticModel,
        Noun = "semantic-model",
        Label = "semantic model",
        Verb = "refresh",
        Progressive = "refreshing",
    };
}
