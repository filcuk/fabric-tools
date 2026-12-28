using System.Text.Json.Nodes;
using FabricTools.Auth;
using FabricTools.Clients;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;
using Spectre.Console;

namespace FabricTools.Inspect;

/// <summary>Invalid inspect arguments.</summary>
public sealed class InspectException(string message) : Exception(message);

/// <summary>Read-only workspace / item browse (mirrors <c>inspect_cmd.py</c> and the <c>inspect</c> commands).</summary>
public static class InspectRunner
{
    private const string Gap = "  ";
    private static readonly string[] WorkspaceHeaders = ["NAME", "ID", "TYPE", "CAPACITY", "DOMAIN"];
    private static readonly string[] ItemHeaders = ["NAME", "TARGET", "TYPE"];

    private static readonly string[] WorkspaceKeys =
        ["id", "displayName", "description", "type", "capacityId", "capacityRegion", "capacityAssignmentProgress", "domainId"];

    private static readonly string[] ItemKeys = ["id", "displayName", "description", "type", "workspaceId", "folderId"];

    public static int ListWorkspaces(string? nameFilter, string? type, Func<FabricClient>? makeClient = null) =>
        Run("listing workspaces", makeClient, client => Filter(client.ListWorkspaces(), nameFilter, type), rows =>
            PrintTable(WorkspaceHeaders, [.. rows.Select(WorkspaceCells)], "No workspaces matched."));

    public static int GetWorkspace(string target, Func<FabricClient>? makeClient = null)
    {
        Target? parsed = null;
        return Run(
            "getting workspace",
            makeClient,
            client => client.GetWorkspace(parsed!.WorkspaceId),
            row => PrintDetail(DetailPairs(row, WorkspaceKeys)),
            () => parsed = WorkspaceTarget(target, "workspace get"));
    }

    public static int ListItems(string target, string? nameFilter, string? type, Func<FabricClient>? makeClient = null)
    {
        Target? parsed = null;
        return Run(
            "listing items",
            makeClient,
            client => Filter(WithWorkspaceId(client.ListItems(parsed!.WorkspaceId, type), parsed.WorkspaceId), nameFilter, type),
            rows => PrintTable(ItemHeaders, [.. rows.Select(ItemCells)], "No items matched."),
            () => parsed = WorkspaceTarget(target, "item list"));
    }

    public static int GetItem(string target, Func<FabricClient>? makeClient = null)
    {
        Target? parsed = null;
        return Run(
            "getting item",
            makeClient,
            client => client.GetItem(parsed!.WorkspaceId, parsed.ItemId!),
            row => PrintDetail(DetailPairs(row, ItemKeys)),
            () => parsed = ItemTarget(target));
    }

    /// <summary>Validate, fetch under a spinner, then print once the spinner is gone.</summary>
    private static int Run<T>(string action, Func<FabricClient>? makeClient, Func<FabricClient, T> fetch, Action<T> print, Action? validate = null)
    {
        try
        {
            validate?.Invoke();
            T data;
            using (ActivityStatus.Busy(ActivityStatus.StatusDetail("inspect", action)))
            {
                using var client = (makeClient ?? (() => new FabricClient()))();
                SyncCommon.AuthenticateClient(client);
                data = fetch(client);
            }

            print(data);
            return ExitCodes.Ok;
        }
        catch (SyncExitException exit)
        {
            return exit.Code;
        }
        catch (AuthException exc)
        {
            (exc.Canceled ? (Action<string?>)Panels.Warn : Panels.Error)(exc.Message);
            return ExitCodes.User;
        }
        catch (InspectException exc)
        {
            Panels.Error(exc.Message);
            return ExitCodes.User;
        }
        catch (Exception exc) when (exc is ApiException or HttpRequestException or IOException or OperationCanceledException)
        {
            Panels.Error(exc is OperationCanceledException ? "The request timed out." : exc.Message);
            return ExitCodes.Api;
        }
    }

    /// <summary>Case-insensitive <c>displayName</c> substring, then exact Fabric type.</summary>
    internal static List<JsonObject> Filter(IEnumerable<JsonObject> rows, string? name, string? type) =>
        [.. rows.Where(row =>
            (string.IsNullOrEmpty(name) || (row.Text("displayName") ?? string.Empty).Contains(name, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(type) || row.Str("type") == type))];

    /// <summary>List payloads may omit <c>workspaceId</c>.</summary>
    private static IEnumerable<JsonObject> WithWorkspaceId(IEnumerable<JsonObject> rows, string workspaceId) => rows.Select(row =>
    {
        if (!row.ContainsKey("workspaceId"))
        {
            row["workspaceId"] = workspaceId;
        }

        return row;
    });

    internal static string[] WorkspaceCells(JsonObject row) =>
        [Field(row, "displayName"), Field(row, "id"), Field(row, "type"), Field(row, "capacityId"), Field(row, "domainId")];

    internal static string[] ItemCells(JsonObject row)
    {
        var (workspace, id) = (Field(row, "workspaceId"), Field(row, "id"));
        return [Field(row, "displayName"), workspace != "-" && id != "-" ? $"{workspace}:{id}" : "-", Field(row, "type")];
    }

    private static string Field(JsonObject row, string key) => row.Text(key) is { Length: > 0 } value ? value : "-";

    internal static List<(string Key, string Value)> DetailPairs(JsonObject row, IEnumerable<string> keys) =>
        [.. keys.Select(key => (key, row.Text(key) ?? string.Empty)).Where(pair => pair.Item2.Length > 0)];

    /// <summary>Aligned rows, never wrapped, so piped output keeps one item per line.</summary>
    private static void PrintTable(string[] headers, List<string[]> rows, string empty)
    {
        if (rows.Count == 0)
        {
            Echo.Line(empty);
            return;
        }

        var widths = headers.Select((header, i) => Math.Max(header.Length, rows.Max(row => row[i].Length))).ToArray();
        string Row(string[] cells, Func<int, Style?> style) => string.Join(Gap, cells.Select((cell, i) => Styled(cell.PadRight(widths[i]), style(i))));

        Echo.Markup(Row(headers, _ => Palette.Header));
        foreach (var row in rows)
        {
            Echo.Markup(Row(row, i => i == 0 ? (Style?)null : Palette.Dim));
        }
    }

    private static void PrintDetail(List<(string Key, string Value)> pairs)
    {
        if (pairs.Count == 0)
        {
            Echo.Line("(no fields)");
            return;
        }

        var width = pairs.Max(pair => pair.Key.Length);
        foreach (var (key, value) in pairs)
        {
            Echo.Markup(Styled(key.PadLeft(width), Palette.Dim) + Gap + Markup.Escape(value));
        }
    }

    private static string Styled(string text, Style? style) =>
        style is null ? Markup.Escape(text) : $"[{style.Value.ToMarkup()}]{Markup.Escape(text)}[/]";

    internal static Target WorkspaceTarget(string raw, string command)
    {
        var target = SingleTarget(raw);
        return target.ItemId is null
            ? target
            : throw new InspectException($"inspect {command} requires --target <workspaceId> (no artifact id)");
    }

    internal static Target ItemTarget(string raw)
    {
        var target = SingleTarget(raw);
        return target.ItemId is not null
            ? target
            : throw new InspectException("inspect item get requires --target <workspaceId>:<itemId>");
    }

    /// <summary>One remote selector; inspect never accepts local paths.</summary>
    private static Target SingleTarget(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0)
        {
            throw new InspectException("inspect --target expects a single workspace or workspace:item value");
        }

        List<Target> targets;
        try
        {
            targets = EndpointParser.ParseTargetValues([text]);
        }
        catch (ParseException exc)
        {
            throw new InspectException(
                exc.Message.Contains("local path", StringComparison.Ordinal) ? $"invalid workspace id: '{text}'" : exc.Message);
        }

        return targets.Count == 1
            ? targets[0]
            : throw new InspectException($"inspect --target expects a single workspace or workspace:item value; got {targets.Count}");
    }
}
