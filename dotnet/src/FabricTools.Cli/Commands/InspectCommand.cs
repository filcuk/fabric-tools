using System.CommandLine;
using FabricTools.Cli.Help;
using FabricTools.Clients;
using FabricTools.Inspect;
using static FabricTools.Cli.Commands.SyncOptions;

namespace FabricTools.Cli.Commands;

/// <summary><c>inspect</c> group (mirrors <c>cli/commands/inspect.py</c>).</summary>
internal static class InspectCommand
{
    /// <summary>Test hook: client factory.</summary>
    internal static Func<FabricClient>? MakeClient { get; set; }

    public static Command Build()
    {
        var workspace = new Command("workspace", "List or get Fabric workspaces.") { WorkspaceList(), WorkspaceGet() }
            .WithShortHelp("list | get -t <workspaceId>");
        var item = new Command("item", "List or get Fabric items in a workspace.") { ItemList(), ItemGet() }
            .WithShortHelp("list -t <workspaceId> | get -t <workspaceId:itemId>");
        var inspect = new Command("inspect", "List and inspect Fabric workspaces and items.") { workspace, item }
            .InPanel(HelpRenderer.FabricPanel);
        CliApp.ShowHelpWhenBare(workspace);
        CliApp.ShowHelpWhenBare(item);
        CliApp.ShowHelpWhenBare(inspect);
        return inspect;
    }

    private static Command WorkspaceList()
    {
        var filter = Filter("Case-insensitive substring filter on workspace display name.");
        var type = Single("--artifact", "-a", "Workspace type filter (Personal, Workspace, AdminWorkspace).");
        var command = new Command("list", "List accessible Fabric workspaces (aligned table).") { filter, type }
            .WithShortHelp("[-f <FILTER>] [-a <TYPE>]  List accessible Fabric workspaces.");
        command.SetAction(parse => InspectRunner.ListWorkspaces(parse.GetValue(filter), parse.GetValue(type), MakeClient));
        return command;
    }

    private static Command WorkspaceGet()
    {
        var target = RequiredText("--target", "-t", "Workspace GUID.");
        var command = new Command("get", "Show detailed information for one Fabric workspace.") { target }
            .WithShortHelp("-t <workspaceId>  Show detailed information for one workspace.");
        command.SetAction(parse => InspectRunner.GetWorkspace(parse.GetValue(target)!, MakeClient));
        return command;
    }

    private static Command ItemList()
    {
        var target = RequiredText("--target", "-t", "Workspace GUID whose items to list.");
        var filter = Filter("Case-insensitive substring filter on item display name.");
        var type = Single("--artifact", "-a", "Fabric item type filter (Notebook, Dataflow, Report, …).");
        var command = new Command("list", "List Fabric items in a workspace (aligned table).") { target, filter, type }
            .WithShortHelp("-t <workspaceId> [-f <FILTER>] [-a <TYPE>]  List items in a workspace.");
        command.SetAction(parse =>
            InspectRunner.ListItems(parse.GetValue(target)!, parse.GetValue(filter), parse.GetValue(type), MakeClient));
        return command;
    }

    private static Command ItemGet()
    {
        var target = RequiredText("--target", "-t", $"Workspace and item as {HelpProse.Metavar("workspaceId:itemId")}, or a Fabric / Power BI item URL.");
        var command = new Command("get", "Show detailed information for one Fabric item.") { target }
            .WithShortHelp("-t <workspaceId:itemId>  Show detailed information for one item.");
        command.SetAction(parse => InspectRunner.GetItem(parse.GetValue(target)!, MakeClient));
        return command;
    }
}
