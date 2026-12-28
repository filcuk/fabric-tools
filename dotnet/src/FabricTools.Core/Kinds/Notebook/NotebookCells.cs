using System.Globalization;
using System.Text.Json.Nodes;
using FabricTools.Parsing;
using FabricTools.Sync;

namespace FabricTools.Kinds.Notebook;

/// <summary>Invalid <c>--cells</c> selection or merge failure.</summary>
public sealed class CellSelectionException(string message) : Exception(message);

/// <summary>Selective cell replacement for notebook overwrite deploys (mirrors <c>notebook/cells.py</c>).</summary>
public static class NotebookCells
{
    /// <summary>
    /// <c>--cells</c> / <c>-c</c> values (repeatable and/or comma-separated) as ordered unique
    /// 1-based indices; null when the flag is omitted.
    /// </summary>
    public static List<int>? ParseCellIndices(IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return null;
        }

        var indices = new List<int>();
        var seen = new HashSet<int>();
        foreach (var raw in values)
        {
            foreach (var piece in raw.Split(','))
            {
                var text = piece.Trim();
                if (text.Length == 0)
                {
                    continue;
                }

                if (!int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index))
                {
                    throw new CellSelectionException($"invalid --cells value '{text}': expected a positive integer");
                }

                if (index < 1)
                {
                    throw new CellSelectionException($"invalid --cells value '{text}': cell indices are 1-based");
                }

                if (seen.Add(index))
                {
                    indices.Add(index);
                }
            }
        }

        if (indices.Count == 0)
        {
            throw new CellSelectionException("--cells requires at least one cell index");
        }

        return indices;
    }

    /// <summary>Enforce <c>--cells</c> constraints (single overwrite <c>.ipynb</c> deploy).</summary>
    public static void ValidateCellsUsage(CommandMode mode, IReadOnlyList<WorkItem> items, IReadOnlyList<int>? cellIndices, bool dryRun)
    {
        if (cellIndices is null)
        {
            return;
        }

        if (mode != CommandMode.Deploy)
        {
            throw new ParseException("--cells is only valid with notebook deploy");
        }

        if (items.Count != 1)
        {
            throw new ParseException(
                "--cells requires exactly one notebook pair " +
                "(one remote --target and one local --origin .ipynb; multi-target is not supported)");
        }

        var item = items[0];
        if (item.Origin is not null)
        {
            throw new ParseException("--cells requires a local --origin .ipynb; not valid with a remote --origin");
        }

        if (item.File is null)
        {
            throw new ParseException("--cells requires a local --origin .ipynb");
        }

        NotebookFormat format;
        try
        {
            format = NotebookDefinition.DetectFormat(item.File);
        }
        catch (NotebookDefinitionException exc)
        {
            throw new ParseException(exc.Message);
        }

        if (format != NotebookFormat.Ipynb)
        {
            throw new ParseException("--cells only supports .ipynb files (not Fabric Git folders)");
        }

        if (item.Target is null)
        {
            if (dryRun)
            {
                return;
            }

            throw new ParseException("--cells requires an overwrite --target (workspace:artifact)");
        }

        if (item.Target.IsCreate)
        {
            throw new ParseException("--cells requires an overwrite target (workspace:artifact), not create");
        }
    }

    /// <summary>Fail when any 1-based index is missing from <c>notebook.cells</c>.</summary>
    public static void ValidateCellIndices(JsonObject notebook, IReadOnlyList<int> indices, string side)
    {
        if (notebook["cells"] is not JsonArray cells)
        {
            throw new CellSelectionException($"{side} notebook is missing a cells list");
        }

        var missing = indices.Where(i => i > cells.Count).ToList();
        if (missing.Count > 0)
        {
            throw new CellSelectionException(
                $"{side} notebook has {cells.Count} cell(s); missing index(es): {string.Join(", ", missing)}");
        }
    }

    /// <summary>Copy of <paramref name="remote"/> with the selected cells replaced wholesale from <paramref name="local"/>.</summary>
    public static JsonObject MergeNotebookCells(JsonObject remote, JsonObject local, IReadOnlyList<int> indices)
    {
        ValidateCellIndices(local, indices, "local");
        ValidateCellIndices(remote, indices, "remote");
        var merged = (JsonObject)remote.DeepClone();
        var remoteCells = merged["cells"]!.AsArray();
        var localCells = local["cells"]!.AsArray();
        foreach (var index in indices)
        {
            remoteCells[index - 1] = localCells[index - 1]?.DeepClone();
        }

        return merged;
    }

    /// <summary>Human-readable comma-separated cell list.</summary>
    public static string FormatCellIndices(IEnumerable<int> indices) => string.Join(", ", indices);
}
