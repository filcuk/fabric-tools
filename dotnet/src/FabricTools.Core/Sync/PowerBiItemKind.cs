using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Parsing;

namespace FabricTools.Sync;

/// <summary>What the shared prompts, dry-run and compare need to know about a kind that only uses the Power BI API.</summary>
public sealed record PowerBiItemKind
{
    /// <summary>CLI group name, also used in prompts and check lines (<c>dataflow-gen1</c>).</summary>
    public required string Label { get; init; }

    /// <summary>Download name when the remote has no usable one.</summary>
    public required string DefaultName { get; init; }

    /// <summary>Local file extension, with the dot.</summary>
    public required string Extension { get; init; }

    /// <summary>Local file description in dry-run lines.</summary>
    public required string LocalDescription { get; init; }

    /// <summary>Fetch item metadata (<c>name</c>).</summary>
    public required Func<PowerBiClient, Target, JsonObject> GetMeta { get; init; }

    /// <summary>Append the extension to a bare local path.</summary>
    public required Func<string, string> EnsurePath { get; init; }

    /// <summary>Name shown in the create prompt for a local file without a display name.</summary>
    public required Func<string, string> NameFromPath { get; init; }

    /// <summary>Validated diff text of a local file.</summary>
    public required Func<string, string> LocalText { get; init; }

    /// <summary>Validated diff text of a remote item.</summary>
    public required Func<PowerBiClient, Target, string> RemoteText { get; init; }

    /// <summary>Whether an exception is this kind's definition error.</summary>
    public required Func<Exception, bool> IsDefinitionError { get; init; }

    /// <summary>Extra dry-run check on the metadata, given a label; throws a definition error.</summary>
    public Action<JsonObject, string>? CheckMeta { get; init; }
}
