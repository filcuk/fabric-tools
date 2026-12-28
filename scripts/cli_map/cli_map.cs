// Dumps the live fabric-tools command tree (CliApp.Build()) into cli_map.html → dist/cli-map.html,
// plus the same data as cli-map.json next to it (the flag inventory agents read instead of the HTML).
// Run from the repo root: dotnet run scripts/cli_map/cli_map.cs
#:property TargetFramework=net10.0-windows
#:property PublishAot=false
#:project ../../dotnet/src/FabricTools.Cli/FabricTools.Cli.csproj

using System.CommandLine;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using FabricTools.Cli;

var scriptDir = Path.GetDirectoryName(ScriptPath())!;
var repo = Path.GetFullPath(Path.Combine(scriptDir, "..", ".."));
var output = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.Combine(repo, "dist", "cli-map.html");

var helpRenderer = typeof(CliApp).Assembly.GetType("FabricTools.Cli.Help.HelpRenderer")!;
string? Lookup<T>(string field, T key)
    where T : class
{
    var table = helpRenderer.GetField(field, BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) as ConditionalWeakTable<T, string>;
    return table is not null && table.TryGetValue(key, out var value) ? value : null;
}

static string Plain(string? text) => (text ?? string.Empty).Replace("[metavar]", "‹").Replace("[/metavar]", "›").Trim();

string ValueKind(Option option)
{
    if (option.Arity.MaximumNumberOfValues == 0 || option.ValueType == typeof(bool))
    {
        return "flag";
    }

    return option.ValueType.IsArray ? "multi" : "single";
}

JsonObject Describe(Command command)
{
    var node = new JsonObject
    {
        ["name"] = command.Name,
        ["description"] = Plain(command.Description),
        ["hidden"] = command.Hidden,
        ["panel"] = Lookup("Panels", command),
        ["options"] = new JsonArray(command.Options
            .Where(o => o.Name is not "--help")
            .Select(o => (JsonNode)new JsonObject
            {
                ["long"] = o.Name,
                ["short"] = o.Aliases.FirstOrDefault(a => a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal)),
                ["description"] = Plain(o.Description),
                ["kind"] = ValueKind(o),
                ["required"] = o.Required,
                ["hidden"] = o.Hidden,
                ["shownDefault"] = Lookup("Defaults", o),
            }).ToArray()),
        ["arguments"] = new JsonArray(command.Arguments
            .Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["description"] = Plain(a.Description) }).ToArray()),
        ["subcommands"] = new JsonArray(command.Subcommands.Select(c => (JsonNode)Describe(c)).ToArray()),
    };
    return node;
}

var root = Describe(CliApp.Build());
root["name"] = CliApp.ProgramName;
root["version"] = GitDescribe(repo) ?? "v" + CliApp.Version;
root["appVersion"] = CliApp.Version;
root["generated"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm 'UTC'");

var template = File.ReadAllText(Path.Combine(scriptDir, "cli_map.html"));
var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = false }).Replace("</", "<\\/");
const string Marker = "/*__CLI_DATA__*/null";
if (!template.Contains(Marker, StringComparison.Ordinal))
{
    Console.Error.WriteLine($"Template marker {Marker} not found.");
    return 1;
}

// App icon (res/app.svg) as a data URI for the favicon and the header; left empty when the file is missing.
var iconPath = Path.Combine(repo, "res", "app.svg");
var icon = File.Exists(iconPath) ? "data:image/svg+xml;base64," + Convert.ToBase64String(File.ReadAllBytes(iconPath)) : string.Empty;

Directory.CreateDirectory(Path.GetDirectoryName(output)!);
File.WriteAllText(output, template.Replace(Marker, json).Replace("/*__ICON_URI__*/", icon));
var jsonPath = Path.Combine(Path.GetDirectoryName(output)!, "cli-map.json");
File.WriteAllText(jsonPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
Console.WriteLine($"Wrote {Path.GetRelativePath(Environment.CurrentDirectory, output)} and {Path.GetRelativePath(Environment.CurrentDirectory, jsonPath)}");
return 0;

static string ScriptPath([CallerFilePath] string path = "") => path;

// Tag-relative version of the checkout (v0.8.0-14-g0a91217); null when git or the history is missing.
static string? GitDescribe(string repo)
{
    try
    {
        var info = new ProcessStartInfo("git", "describe --tags --always --dirty")
        {
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var git = Process.Start(info)!;
        var text = git.StandardOutput.ReadToEnd().Trim();
        git.WaitForExit();
        return git.ExitCode == 0 && text.Length > 0 ? text : null;
    }
    catch (System.ComponentModel.Win32Exception)
    {
        return null;
    }
}
