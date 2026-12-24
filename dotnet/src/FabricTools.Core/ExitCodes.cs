namespace FabricTools;

/// <summary>Shared CLI exit codes (mirrors <c>fabric_tools.exit_codes</c>).</summary>
public static class ExitCodes
{
    public const int Ok = 0;

    /// <summary>Validation error, user abort, or compare diffs.</summary>
    public const int User = 1;

    /// <summary>Fabric / Power BI operation failure.</summary>
    public const int Api = 2;
}
