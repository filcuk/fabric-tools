using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Display;
using FabricTools.Kinds.SemanticModel;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Ui;
using FabricTools.Xmla;

namespace FabricTools.Sync.Kinds;

/// <summary>One <c>semantic-model role</c> invocation.</summary>
public sealed class SemanticModelRoleRequest
{
    public required XmlaRoleAction Action { get; init; }

    public IReadOnlyList<string>? TargetValues { get; init; }

    public string? NameFilter { get; init; }

    public string? RoleName { get; init; }

    public string? MemberName { get; init; }

    /// <summary>New role name for <see cref="XmlaRoleAction.RoleRename"/>.</summary>
    public string? NewName { get; init; }

    /// <summary>Role description for create / set; <c>""</c> clears it on set.</summary>
    public string? Description { get; init; }

    /// <summary>Model permission name (<c>Read</c>, <c>ReadRefresh</c>, …) for create / set.</summary>
    public string? Permission { get; init; }

    public string? Table { get; init; }

    public string? Column { get; init; }

    /// <summary>DAX row filter for <see cref="XmlaRoleAction.FilterSet"/>.</summary>
    public string? Expression { get; init; }

    /// <summary>Object-level access (<c>none</c> or <c>read</c>) for <see cref="XmlaRoleAction.OlsSet"/>.</summary>
    public string? Access { get; init; }

    public bool Silent { get; init; }

    public bool DryRun { get; init; }

    public Func<string, string?>? GetEnv { get; init; }
}

/// <summary>
/// Semantic-model roles over XMLA: list, members, role create / delete / rename / set, DAX row filters and object-level security
/// (started from <c>sync/kinds/semantic_model_role.py</c>). A custom runner: the operation is neither a definition sync nor an item job.
/// </summary>
public static class SemanticModelRoleSync
{
    internal const string StatusLabel = "semantic-model";

    /// <summary>A target model with the names XMLA needs and the labels messages use.</summary>
    internal sealed record ResolvedModel(string WorkspaceId, string WorkspaceName, string? WorkspaceType, string WorkspaceLabel, string ModelId, string ModelName, string ModelLabel);

    public static int RunSemanticModelRoleCommand(
        SemanticModelRoleRequest request,
        IXmlaRoleClient roleClient,
        Func<FabricClient>? makeClient = null,
        Func<string>? getToken = null,
        CancellationToken cancel = default)
    {
        try
        {
            return Run(request, roleClient, makeClient ?? (() => new FabricClient()), getToken ?? (() => PowerBiToken(request.GetEnv)), cancel);
        }
        catch (SyncExitException exit)
        {
            return exit.Code;
        }
        finally
        {
            ActivityStatus.Clear();
        }
    }

    internal static string PowerBiToken(Func<string, string?>? getEnv) =>
        TokenProviders.GetAccessToken(AuthChain.CreateCredential(getEnv: getEnv), AuthScopes.PowerBi).Token;

    private static int Run(
        SemanticModelRoleRequest req, IXmlaRoleClient roleClient, Func<FabricClient> makeClient, Func<string> getToken, CancellationToken cancel)
    {
        var changes = Changes(req);
        if (changes.Count > 0)
        {
            var what = req.Action is XmlaRoleAction.MemberAdd or XmlaRoleAction.MemberRemove ? "semantic-model role member change" : "semantic-model role change";
            SyncCommon.EnforceReadonlyMutation(what, req.DryRun, req.GetEnv);
        }

        var client = ResolveTargets(req, makeClient, out var targets);
        try
        {
            if (client is null)
            {
                client = SyncCommon.OpenClient(makeClient);
            }

            List<ResolvedModel> models;
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail(StatusLabel, "resolving models")))
            {
                models = [.. targets.Select(target => ResolveModel(client, target))];
            }

            if (req.DryRun)
            {
                foreach (var model in models)
                {
                    Echo.Line(DryRunLine(changes, model), Palette.Ok);
                }

                return ExitCodes.Ok;
            }

            Confirm(req, changes, models);
            return Execute(req, changes, models, roleClient, getToken, cancel);
        }
        catch (SyncExitException)
        {
            throw;
        }
        catch (ConfirmationAbortedException exc)
        {
            throw SyncCommon.ExitUserAbort(exc);
        }
        catch (AuthException exc)
        {
            throw SyncCommon.FailAuth(exc);
        }
        catch (Exception exc)
        {
            throw SyncCommon.ExitError(exc.Message, ExitCodes.Api);
        }
        finally
        {
            client?.Dispose();
        }
    }

    /// <summary>
    /// The XMLA changes for one command (none for listing), checked before sign-in. Every check names the flag, as the CLI
    /// marks these options required but the wizard builds the request itself.
    /// </summary>
    private static List<RoleChange> Changes(SemanticModelRoleRequest req)
    {
        if (req.Action == XmlaRoleAction.List)
        {
            return [];
        }

        var role = Need(req.RoleName, "--role / -r");
        return req.Action switch
        {
            XmlaRoleAction.MemberAdd => [new AddMember(role, Need(req.MemberName, "--member"))],
            XmlaRoleAction.MemberRemove => [new RemoveMember(role, Need(req.MemberName, "--member"))],
            XmlaRoleAction.RoleCreate => [new CreateRole(role, Blank(req.Description), req.Permission is null ? ModelAccess.Read : ParseModelAccess(req.Permission))],
            XmlaRoleAction.RoleDelete => [new DeleteRole(role)],
            XmlaRoleAction.RoleRename => [new RenameRole(role, Need(req.NewName, "--name / -n"))],
            XmlaRoleAction.RoleSet => [RoleSet(req, role)],
            XmlaRoleAction.FilterSet => [new SetTableFilter(role, Need(req.Table, "--table"), Need(req.Expression, "--expression"))],
            XmlaRoleAction.FilterClear => [new ClearTableFilter(role, Need(req.Table, "--table"))],
            XmlaRoleAction.OlsSet => [Ols(req, role, ParseAccess(Need(req.Access, "--access")))],
            XmlaRoleAction.OlsClear => [Ols(req, role, MetadataAccess.Default)],
            _ => throw new InvalidOperationException($"Unknown role action: {req.Action}"),
        };
    }

    private static SetRoleProperties RoleSet(SemanticModelRoleRequest req, string role) =>
        req.Description is null && req.Permission is null
            ? throw SyncCommon.ExitError("role set needs --description and/or --permission.")
            : new SetRoleProperties(role, req.Description, req.Permission is null ? null : ParseModelAccess(req.Permission));

    private static RoleChange Ols(SemanticModelRoleRequest req, string role, MetadataAccess access)
    {
        var table = Need(req.Table, "--table");
        return string.IsNullOrWhiteSpace(req.Column)
            ? new SetTableMetadata(role, table, access)
            : new SetColumnMetadata(role, table, req.Column.Trim(), access);
    }

    private static string Need(string? value, string flag) =>
        string.IsNullOrWhiteSpace(value) ? throw SyncCommon.ExitError($"Missing option {flag}.") : value.Trim();

    private static string? Blank(string? text) => string.IsNullOrEmpty(text) ? null : text;

    /// <summary>Model permission by name, any case; <c>None</c> is accepted, as TOM has it.</summary>
    private static ModelAccess ParseModelAccess(string text) =>
        Enum.GetNames<ModelAccess>().FirstOrDefault(n => string.Equals(n, text.Trim(), StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<ModelAccess>(name)
            : throw SyncCommon.ExitError($"--permission must be one of {string.Join(", ", Enum.GetNames<ModelAccess>())} (got {PyRepr.Str(text)}).");

    /// <summary><c>none</c> hides the object from the role; <c>read</c> shows it. Clearing is <c>role ols clear</c>.</summary>
    private static MetadataAccess ParseAccess(string text) => text.Trim().ToLowerInvariant() switch
    {
        "none" => MetadataAccess.None,
        "read" => MetadataAccess.Read,
        _ => throw SyncCommon.ExitError($"--access must be none or read (got {PyRepr.Str(text)})."),
    };

    /// <summary>Concrete model targets; returns the client opened for <c>workspaceId:*</c> expansion, if any.</summary>
    private static FabricClient? ResolveTargets(SemanticModelRoleRequest req, Func<FabricClient> makeClient, out List<Target> targets)
    {
        FabricClient? client = null;
        ResolvedBundle bundle;
        try
        {
            ResolvedBundle Resolve(Func<string, IEnumerable<JsonObject>>? listItems = null) => SyncCommon.ResolveSyncInputs(
                CommandMode.Delete,
                ManifestKinds.SemanticModel,
                req.TargetValues,
                null,
                req.DryRun,
                null,
                null,
                nameFilter: req.NameFilter,
                listItems: listItems,
                kindLabel: SyncCommon.KindExpandLabels[ManifestKinds.SemanticModel]);

            if (SyncCommon.CliNeedsWildcardExpand(null, req.TargetValues, CommandMode.Delete, req.NameFilter, ManifestKinds.SemanticModel))
            {
                client = SyncCommon.OpenClient(makeClient);
                using (ActivityStatus.Busy(ActivityStatus.StatusDetail(StatusLabel, "expanding selectors")))
                {
                    bundle = Resolve(SyncCommon.ListItemsFnForKind(ManifestKinds.SemanticModel, client));
                }
            }
            else
            {
                bundle = Resolve();
            }
        }
        catch (Exception exc) when (exc is ParseException or ManifestException)
        {
            client?.Dispose();
            throw SyncCommon.ExitError(exc.Message);
        }

        if (!bundle.HasTargets || bundle.Items.Count == 0)
        {
            throw SyncCommon.ExitError("Provide --target / -t with workspace:artifact or workspaceId:*.");
        }

        targets = [];
        foreach (var item in bundle.Items)
        {
            if (item.Target is not { ItemId: not null } target)
            {
                throw SyncCommon.ExitError(
                    "semantic-model role requires concrete model targets (workspaceId:itemId or workspaceId:*).");
            }

            targets.Add(target);
        }

        return client;
    }

    internal static ResolvedModel ResolveModel(FabricClient client, Target target)
    {
        JsonObject workspace, item;
        try
        {
            workspace = client.GetWorkspace(target.WorkspaceId);
            item = client.GetItem(target.WorkspaceId, target.ItemId!);
        }
        catch (FabricApiException exc)
        {
            throw SyncCommon.ExitError(exc.Message, ExitCodes.Api);
        }

        if (NameOf(workspace) is not { } workspaceName)
        {
            throw SyncCommon.ExitError($"Workspace {DisplayFormat.FormatGuid(target.WorkspaceId)} has no displayName for XMLA.");
        }

        if (NameOf(item) is not { } modelName)
        {
            throw SyncCommon.ExitError($"Semantic model {DisplayFormat.FormatGuid(target.ItemId!)} has no displayName for XMLA.");
        }

        if (ItemNames.Truthy(item["type"]) is { } type && type != "SemanticModel")
        {
            throw SyncCommon.ExitError(
                $"Target {DisplayFormat.FormatGuid(target.ItemId!)} type is {PyRepr.Str(type)}; expected SemanticModel.");
        }

        try
        {
            XmlaRoles.EnsureWorkspaceSupportsXmla(workspace);
        }
        catch (XmlaRolesException exc)
        {
            throw SyncCommon.ExitError(exc.Message, ExitCodes.Api);
        }

        return new ResolvedModel(
            target.WorkspaceId,
            workspaceName,
            ItemNames.StringOf(workspace["type"]),
            ItemNames.ResolveWorkspaceName(client, target.WorkspaceId),
            target.ItemId!,
            modelName,
            SemanticModelConfirm.DisplayName(client, target));
    }

    private static string? NameOf(JsonObject data) =>
        (ItemNames.Truthy(data["displayName"]) ?? ItemNames.Truthy(data["name"]))?.Trim() is { Length: > 0 } name ? name : null;

    private static string DryRunLine(List<RoleChange> changes, ResolvedModel model)
    {
        var where = $"semantic model \"{model.ModelName}\" ({DisplayFormat.FormatGuid(model.ModelId)}) in {model.WorkspaceLabel}";
        return changes.Count == 0
            ? $"[dry-run] would list roles on {where}"
            : $"[dry-run] would {string.Join(", then ", changes.Select(c => c.Planned))} on {where}";
    }

    /// <summary>Names every model and change. Member add / remove keep their original wording.</summary>
    private static void Confirm(SemanticModelRoleRequest req, List<RoleChange> changes, List<ResolvedModel> models)
    {
        if (changes.Count == 0 || req.Silent)
        {
            return;
        }

        string On(ResolvedModel model) =>
            $"on semantic model \"{model.ModelLabel}\" ({DisplayFormat.FormatGuid(model.ModelId)}) in {model.WorkspaceLabel}";

        var lines = new List<string>();
        if (changes is [AddMember or RemoveMember])
        {
            var (action, verb, preposition) = req.Action == XmlaRoleAction.MemberAdd ? ("add", "Add", "to") : ("remove", "Remove", "from");
            lines.Add($"About to {action} semantic-model role member(s) via XMLA:");
            lines.AddRange(models.Select(model =>
                $"{verb}: member \"{req.MemberName}\" {preposition} role \"{req.RoleName}\" {On(model)}"));
        }
        else
        {
            lines.Add("About to change semantic-model roles via XMLA:");
            lines.AddRange(
                from model in models
                from change in changes
                select $"{Capitalize(change.Planned)} {On(model)}");
        }

        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: req.GetEnv);
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static int Execute(
        SemanticModelRoleRequest req,
        List<RoleChange> changes,
        List<ResolvedModel> models,
        IXmlaRoleClient roleClient,
        Func<string> getToken,
        CancellationToken cancel) =>
        PrintOutcomes(InvokeEach(models, _ => changes, roleClient, getToken, req.GetEnv, cancel), printRoles: true) ? ExitCodes.Api : ExitCodes.Ok;

    /// <summary>One model's XMLA outcome: a result, or the error that stopped it.</summary>
    internal sealed record Outcome(ResolvedModel Model, XmlaRolesResult? Result, XmlaRolesException? Error);

    /// <summary>
    /// Read (no changes) or change each model in turn under one token and one spinner. A failure is kept and the next model still
    /// runs; Ctrl+C stops the remaining models.
    /// </summary>
    internal static List<Outcome> InvokeEach(
        IReadOnlyList<ResolvedModel> models,
        Func<ResolvedModel, IReadOnlyList<RoleChange>> changesFor,
        IXmlaRoleClient roleClient,
        Func<string> getToken,
        Func<string, string?>? getEnv,
        CancellationToken cancel)
    {
        var outcomes = new List<Outcome>();
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(StatusLabel, "acquiring token")))
        {
            var token = getToken();
            using var interrupt = new InterruptScope(cancel);
            foreach (var model in models)
            {
                void ShowStage(string stage) => ActivityStatus.Update(
                    ActivityStatus.StatusDetail(StatusLabel, XmlaStages.ActionText(stage), model.ModelName));

                ShowStage(XmlaStages.Connecting);
                try
                {
                    var result = XmlaRoles.Invoke(
                        roleClient,
                        changesFor(model),
                        model.WorkspaceId,
                        model.WorkspaceName,
                        model.WorkspaceType,
                        model.ModelName,
                        token,
                        ShowStage,
                        getEnv,
                        interrupt.Token);
                    outcomes.Add(new Outcome(model, result, null));
                }
                catch (XmlaRolesException exc)
                {
                    outcomes.Add(new Outcome(model, null, exc));
                    if (exc.Code == "cancelled")
                    {
                        // Ctrl+C ends the whole run; the remaining models are not touched.
                        break;
                    }
                }
            }
        }

        return outcomes;
    }

    /// <summary><c>Sales (2222222) in Dev (1111111)</c>.</summary>
    internal static string Where(ResolvedModel model) => $"{DisplayFormat.FormatItemRef(model.ModelName, model.ModelId)} in {model.WorkspaceLabel}";

    /// <summary>Print each result line (and its roles JSON when <paramref name="printRoles"/>) or error panel; true when any failed.</summary>
    internal static bool PrintOutcomes(IEnumerable<Outcome> outcomes, bool printRoles)
    {
        var failed = false;
        foreach (var (model, result, error) in outcomes)
        {
            if (result is not null)
            {
                Echo.Line($"{Where(model)}: {result.Message}", Palette.Ok);
                if (printRoles && result.Roles.Count > 0)
                {
                    Echo.Line(PyJson.Dumps(RoleJson.Document(result.Roles)));
                }

                continue;
            }

            PrintError(model, error!);
            failed = true;
        }

        return failed;
    }

    /// <summary>Error panel with stage, code and detail; Ctrl+C ends the command instead.</summary>
    internal static void PrintError(ResolvedModel model, XmlaRolesException error)
    {
        if (error.Code == "cancelled")
        {
            throw SyncCommon.ExitWarn(error.Message);
        }

        var stage = error.Stage is { Length: > 0 } ? $" (stage={error.Stage})" : string.Empty;
        var code = error.Code is { Length: > 0 } ? $" [{error.Code}]" : string.Empty;
        var detail = error.Detail is { Length: > 0 } ? $"\n{error.Detail}" : string.Empty;
        Panels.Error($"{Where(model)}: {error.Message}{stage}{code}{detail}");
    }
}
