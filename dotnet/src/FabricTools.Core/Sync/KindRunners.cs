using FabricTools.Clients;
using FabricTools.Manifests;
using FabricTools.Sync.Kinds;
using FabricTools.Xmla;

namespace FabricTools.Sync;

/// <summary>Options that only some kinds have.</summary>
public sealed record KindOptions(bool Publish = false, bool IncludeSchedules = false, bool ExcludeModel = false, bool IgnoreOutputs = false);

/// <summary>Kind name → sync runner, for frontends that choose the kind at run time (pack, interactive).</summary>
public static class KindRunners
{
    /// <summary>
    /// Run one kind. <paramref name="roles"/> makes the XMLA client for <c>semantic-model-role</c> entries (TOM lives outside Core,
    /// so the frontend passes it in). <paramref name="roleToken"/> replaces the Power BI sign-in for those entries (tests).
    /// </summary>
    public static int Run(
        string kind,
        SyncRequest request,
        KindOptions options,
        Func<FabricClient>? fabric = null,
        Func<PowerBiClient>? powerBi = null,
        Func<IXmlaRoleClient>? roles = null,
        Func<string>? roleToken = null) => kind switch
        {
            ManifestKinds.SemanticModelRole => SemanticModelRoleFileSync.RunRoleFileCommand(
                new SemanticModelRoleFileRequest
                {
                    Action = SemanticModelRoleFileSync.ActionFor(request.Mode),
                    PackEntries = request.PackEntries,
                    Silent = request.Silent,
                    DryRun = request.DryRun,
                    GetEnv = request.GetEnv,
                },
                roles?.Invoke() ?? throw new InvalidOperationException($"{kind} entries need an XMLA role client"),
                fabric,
                roleToken),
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
