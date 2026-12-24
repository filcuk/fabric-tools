using FabricTools.Manifests;

namespace FabricTools.Sync;

/// <summary>Outcome of one download / create / overwrite / delete (Python <c>OpResult</c>).</summary>
public record OpResult(bool Ok, string Message, string? WorkspaceId = null, string? ItemId = null) : IItemResult;
