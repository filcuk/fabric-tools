using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Manifests;

/// <summary>Local <c>.ftdep</c> file commands (mirrors <c>cli/commands/manifest.py</c>); nothing here calls Fabric.</summary>
public static class ManifestCommands
{
    private const string NoneHere = "No .ftdep manifests in the current folder.";

    /// <summary>Full dump of one manifest, or one line per manifest when <paramref name="manifest"/> is a folder or absent.</summary>
    public static int Inspect(string? manifest) => Run(() =>
    {
        var target = string.IsNullOrEmpty(manifest) ? null : Manifest.ResolveInspectTarget(manifest);
        if (target is null || Directory.Exists(target))
        {
            InspectFolder(target);
            return;
        }

        Echo.Line(Manifest.FormatInspect(Manifest.Load(target), target));
    });

    public static int List() => Run(() =>
    {
        var paths = Manifest.ListPaths();
        if (paths.Count == 0)
        {
            Echo.Line(NoneHere);
        }

        foreach (var path in paths)
        {
            Echo.Line(Path.GetFileName(path));
        }
    });

    public static int Delete(string manifest, string? nameFilter, bool silent) => Run(() =>
    {
        // Accepted by the contract but meaningless here: refuse it rather than delete a file the user meant to filter.
        RemoteExpand.ValidateFilterUsage(nameFilter, false);
        var path = Existing(manifest);
        Prompts.ConfirmOrAbort($"Delete local manifest file {path}?", silent, remote: false);
        Manifest.DeleteFile(path);
        Echo.Line($"Deleted local manifest file {path}", Palette.Ok);
    });

    public static int Move(string manifest, string destination, bool silent) => Run(() =>
    {
        var source = Manifest.ResolvePath(manifest);
        var target = Manifest.ResolvePath(destination);
        Existing(manifest);
        var overwrite = File.Exists(target) ? $" (overwrite existing {target})" : string.Empty;
        Prompts.ConfirmOrAbort($"Move local manifest file {source} to {target}{overwrite}?", silent, remote: false);
        Manifest.MoveFile(source, target);
        Echo.Line($"Moved local manifest file {source} to {target}", Palette.Ok);
    });

    private static void InspectFolder(string? directory)
    {
        var paths = Manifest.ListPaths(directory);
        if (paths.Count == 0)
        {
            Echo.Line(directory is null ? NoneHere : $"No .ftdep manifests in {directory}.");
        }

        foreach (var path in paths)
        {
            try
            {
                Echo.Line(Manifest.FormatInspectLine(Manifest.Load(path), path));
            }
            catch (ManifestException exc)
            {
                Panels.Warn($"{Path.GetFileName(path)}  error: {exc.Message}");
            }
        }
    }

    private static string Existing(string manifest)
    {
        var path = Manifest.ResolvePath(manifest);
        return File.Exists(path) ? path : throw new ManifestException($"manifest not found: {path}");
    }

    private static int Run(Action action)
    {
        try
        {
            action();
            return ExitCodes.Ok;
        }
        catch (ConfirmationAbortedException exc)
        {
            Panels.Warn(exc.Message);
        }
        catch (Exception exc) when (exc is ManifestException or ParseException)
        {
            Panels.Error(exc.Message);
        }

        return ExitCodes.User;
    }
}
