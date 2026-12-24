namespace FabricTools.Sync;

/// <summary>Sync command mode (mirrors <c>parsing.CommandMode</c>).</summary>
public enum CommandMode
{
    Download,
    Deploy,
    Compare,
    Delete,
}

public static class CommandModeExtensions
{
    /// <summary>Lowercase CLI word (<c>download</c>, <c>deploy</c>, …).</summary>
    public static string ToWord(this CommandMode mode) => mode switch
    {
        CommandMode.Download => "download",
        CommandMode.Deploy => "deploy",
        CommandMode.Compare => "compare",
        CommandMode.Delete => "delete",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    /// <summary>Modes that change remote Fabric / Power BI state when not <c>--dry-run</c>.</summary>
    public static bool IsMutating(this CommandMode mode) => mode is CommandMode.Deploy or CommandMode.Delete;
}
