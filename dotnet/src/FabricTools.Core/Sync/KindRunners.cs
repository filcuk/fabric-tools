using FabricTools.Clients;
using FabricTools.Manifests;
using FabricTools.Sync.Kinds;

namespace FabricTools.Sync;

/// <summary>Options that only some kinds have.</summary>
public sealed record KindOptions(bool Publish = false, bool IncludeSchedules = false, bool ExcludeModel = false, bool IgnoreOutputs = false);

/// <summary>Kind name → sync runner, for frontends that choose the kind at run time (pack, interactive).</summary>
public static class KindRunners
{
    public static int Run(
        string kind, SyncRequest request, KindOptions options, Func<FabricClient>? fabric = null, Func<PowerBiClient>? powerBi = null) => kind switch
        {
            ManifestKinds.Notebook => NotebookSync.RunNotebookCommand(request, ignoreOutputs: options.IgnoreOutputs, makeClient: fabric),
            ManifestKinds.Dataflow => DataflowSync.RunDataflowCommand(request, options.Publish, fabric),
            ManifestKinds.DataflowGen1 => DataflowGen1Sync.RunDataflowGen1Command(request, powerBi),
            ManifestKinds.Environment => EnvironmentSync.RunEnvironmentCommand(request, fabric),
            ManifestKinds.OrgApp => OrgAppSync.RunOrgAppCommand(request, fabric),
            ManifestKinds.VariableLibrary => VariableLibrarySync.RunVariableLibraryCommand(request, fabric),
            ManifestKinds.Pipeline => PipelineSync.RunPipelineCommand(request, options.IncludeSchedules, fabric),
            ManifestKinds.Udf => UdfSync.RunUdfCommand(request, fabric),
            ManifestKinds.SemanticModel => SemanticModelSync.RunSemanticModelCommand(request, makeClient: fabric, makePowerBi: powerBi),
            ManifestKinds.Report => ReportSync.RunReportCommand(request, options.ExcludeModel, fabric, powerBi),
            ManifestKinds.PaginatedReport => PaginatedReportSync.RunPaginatedReportCommand(request, powerBi),
            _ => throw new ManifestException($"unsupported entry kind '{kind}'"),
        };
}
