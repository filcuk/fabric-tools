namespace FabricTools.Sync;

/// <summary>One compare outcome (mirrors the per-kind <c>CompareResult</c> dataclasses, which share these fields).</summary>
public sealed record CompareResult(
    bool Ok,
    bool Identical,
    string Header,
    string DiffText = "",
    string? Error = null,
    IReadOnlyList<string>? Messages = null,
    string RemoteName = "-",
    string LocalName = "-",
    string TargetRef = "-");
