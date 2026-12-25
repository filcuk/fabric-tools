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

    public bool Silent { get; init; }

    public bool DryRun { get; init; }

    public Func<string, string?>? GetEnv { get; init; }
}

/// <summary>
/// List / add / remove RLS role members (mirrors <c>sync/kinds/semantic_model_role.py</c>). A custom runner: the operation is
/// neither a definition sync nor an item job.
/// </summary>
public static class SemanticModelRoleSync
{
    private const string StatusLabel = "semantic-model";

    private sealed record ResolvedModel(string WorkspaceId, string WorkspaceName, string? WorkspaceType, string WorkspaceLabel, string ModelId, string ModelName, string ModelLabel);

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

    private static string PowerBiToken(Func<string, string?>? getEnv) =>
        TokenProviders.GetAccessToken(AuthChain.CreateCredential(getEnv: getEnv), AuthScopes.PowerBi).Token;

    private static int Run(
        SemanticModelRoleRequest req, IXmlaRoleClient roleClient, Func<FabricClient> makeClient, Func<string> getToken, CancellationToken cancel)
    {
        if (req.Action != XmlaRoleAction.List)
        {
            EnsureChangeAllowed(req);
        }

        var client = ResolveTargets(req, makeClient, out var targets);
        try
        {
            if (client is null)
            {
                client = Authenticated(makeClient);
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
                    Echo.Line(DryRunLine(req, model), Palette.Ok);
                }

                return ExitCodes.Ok;
            }

            Confirm(req, models);
            return Execute(req, models, roleClient, getToken, cancel);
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

    private static void EnsureChangeAllowed(SemanticModelRoleRequest req)
    {
        try
        {
            ReadOnlyGuard.EnsureMutationAllowed("semantic-model role member change", req.DryRun, req.GetEnv);
        }
        catch (ReadOnlyException exc)
        {
            throw SyncCommon.ExitError(exc.Message);
        }

        if (string.IsNullOrEmpty(req.RoleName) || string.IsNullOrEmpty(req.MemberName))
        {
            throw SyncCommon.ExitError("--role and --member are required for member add/remove.");
        }
    }

    private static FabricClient Authenticated(Func<FabricClient> makeClient)
    {
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail("auth", "authenticating")))
        {
            var client = makeClient();
            SyncCommon.AuthenticateClient(client);
            return client;
        }
    }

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

            if (SyncCommon.CliNeedsWildcardExpand(null, req.TargetValues, CommandMode.Delete, req.NameFilter))
            {
                client = Authenticated(makeClient);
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

    private static ResolvedModel ResolveModel(FabricClient client, Target target)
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

    private static string DryRunLine(SemanticModelRoleRequest req, ResolvedModel model)
    {
        var where = $"semantic model \"{model.ModelName}\" ({DisplayFormat.FormatGuid(model.ModelId)}) in {model.WorkspaceLabel}";
        return req.Action switch
        {
            XmlaRoleAction.List => $"[dry-run] would list roles on {where}",
            XmlaRoleAction.MemberAdd => $"[dry-run] would add member \"{req.MemberName}\" to role \"{req.RoleName}\" on {where}",
            _ => $"[dry-run] would remove member \"{req.MemberName}\" from role \"{req.RoleName}\" on {where}",
        };
    }

    private static void Confirm(SemanticModelRoleRequest req, List<ResolvedModel> models)
    {
        if (req.Action == XmlaRoleAction.List || req.Silent)
        {
            return;
        }

        var (action, verb, preposition) = req.Action == XmlaRoleAction.MemberAdd ? ("add", "Add", "to") : ("remove", "Remove", "from");
        var lines = new List<string> { $"About to {action} semantic-model role member(s) via XMLA:" };
        lines.AddRange(models.Select(model =>
            $"{verb}: member \"{req.MemberName}\" {preposition} role \"{req.RoleName}\" on semantic model "
            + $"\"{model.ModelLabel}\" ({DisplayFormat.FormatGuid(model.ModelId)}) in {model.WorkspaceLabel}"));
        lines.Add("Are you sure?");
        Prompts.ConfirmOrAbort(string.Join('\n', lines), silent: false, getEnv: req.GetEnv);
    }

    private static int Execute(
        SemanticModelRoleRequest req, List<ResolvedModel> models, IXmlaRoleClient roleClient, Func<string> getToken, CancellationToken cancel)
    {
        var outcomes = new List<(ResolvedModel Model, XmlaRolesResult? Result, XmlaRolesException? Error)>();
        using (ActivityStatus.Busy(ActivityStatus.StatusDetail(StatusLabel, "acquiring token")))
        {
            var token = getToken();
            using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            void OnCancel(object? sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                interrupt.Cancel();
            }

            Console.CancelKeyPress += OnCancel;
            try
            {
                foreach (var model in models)
                {
                    void ShowStage(string stage) => ActivityStatus.Update(
                        ActivityStatus.StatusDetail(StatusLabel, XmlaStages.ActionText(stage), model.ModelName));

                    ShowStage(XmlaStages.Connecting);
                    try
                    {
                        var result = XmlaRoles.Invoke(
                            roleClient,
                            req.Action,
                            model.WorkspaceId,
                            model.WorkspaceName,
                            model.WorkspaceType,
                            model.ModelName,
                            token,
                            req.RoleName,
                            req.MemberName,
                            ShowStage,
                            req.GetEnv,
                            interrupt.Token);
                        outcomes.Add((model, result, null));
                    }
                    catch (XmlaRolesException exc)
                    {
                        outcomes.Add((model, null, exc));
                        if (exc.Code == "cancelled")
                        {
                            // Ctrl+C ends the whole run; the remaining models are not touched.
                            break;
                        }
                    }
                }
            }
            finally
            {
                Console.CancelKeyPress -= OnCancel;
            }
        }

        var failed = false;
        foreach (var (model, result, error) in outcomes)
        {
            var where = $"{DisplayFormat.FormatItemRef(model.ModelName, model.ModelId)} in {model.WorkspaceLabel}";
            if (result is not null)
            {
                Echo.Line($"{where}: {result.Message}", Palette.Ok);
                if (result.Roles.Count > 0)
                {
                    Echo.Line(PyJson.Dumps(new JsonObject { ["roles"] = new JsonArray([.. result.Roles]) }));
                }

                continue;
            }

            if (error!.Code == "cancelled")
            {
                throw SyncCommon.ExitWarn(error.Message);
            }

            var stage = error.Stage is { Length: > 0 } ? $" (stage={error.Stage})" : string.Empty;
            var code = error.Code is { Length: > 0 } ? $" [{error.Code}]" : string.Empty;
            var detail = error.Detail is { Length: > 0 } ? $"\n{error.Detail}" : string.Empty;
            Panels.Error($"{where}: {error.Message}{stage}{code}{detail}");
            failed = true;
        }

        return failed ? ExitCodes.Api : ExitCodes.Ok;
    }
}
