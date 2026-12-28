using FabricTools.Clients;
using FabricTools.Compat;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Ui;

namespace FabricTools.Kinds.Notebook;

/// <summary>Compare remote Fabric notebooks to local files or other remotes (mirrors <c>notebook/compare.py</c>).</summary>
public static class NotebookCompare
{
    /// <summary>Diff the target notebook against a local file or a Fabric origin.</summary>
    public static CompareResult CompareNotebook(FabricClient client, WorkItem item, bool ignoreOutputs = false)
    {
        if (item.Target?.ItemId is null)
        {
            return new CompareResult(false, false, "compare", Error: "compare requires workspace:artifact target");
        }

        if (item.File is null && item.Origin is null)
        {
            return new CompareResult(false, false, "compare", Error: "compare requires a local path or remote --origin", TargetRef: item.Target.Label());
        }

        if (item.File is not null && item.Origin is not null)
        {
            return new CompareResult(false, false, "compare", Error: "compare cannot mix a local path and a remote --origin", TargetRef: item.Target.Label());
        }

        return item.Origin is not null
            ? CompareOriginToTarget(client, item.Target, item.Origin, ignoreOutputs)
            : CompareFileToTarget(client, item.Target, item.File!, ignoreOutputs);
    }

    public static List<CompareResult> RunCompareBatch(FabricClient client, IReadOnlyList<WorkItem> items, bool ignoreOutputs = false)
    {
        var progress = new BatchProgress(items.Count);
        var results = new List<CompareResult>();
        foreach (var item in items)
        {
            var label = item.Target?.ItemId is not null ? ItemNames.ItemDisplayName(client, item.Target) : null;
            progress.Advance(ActivityStatus.StatusDetail("notebook", "comparing", label));
            results.Add(CompareNotebook(client, item, ignoreOutputs));
        }

        return results;
    }

    private static CompareResult CompareFileToTarget(FabricClient client, Target target, string file, bool ignoreOutputs)
    {
        var localPath = PyPath.Normalize(file);
        var localName = PyPath.Name(localPath);
        var targetRef = target.Label();
        NotebookFormat format;
        try
        {
            format = NotebookDefinition.ValidateLocalNotebook(localPath);
        }
        catch (NotebookDefinitionException exc)
        {
            return new CompareResult(false, false, localPath, Error: exc.Message, LocalName: localName, TargetRef: targetRef);
        }

        var remoteName = ItemNames.ItemDisplayName(client, target);
        var workspaceLabel = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
        var header = $"remote {remoteName} in {workspaceLabel}  vs  local `{localPath}`";
        CompareResult Fail(string error) => new(false, false, header, Error: error, RemoteName: remoteName, LocalName: localName, TargetRef: targetRef);

        System.Text.Json.Nodes.JsonObject definition;
        try
        {
            definition = NotebookOps.GetNotebookDefinition(client, target.WorkspaceId, target.ItemId!, format);
        }
        catch (FabricApiException exc)
        {
            return Fail($"failed to fetch remote definition: {exc.Message}");
        }

        var tmp = Directory.CreateTempSubdirectory("fabric-tools-compare-").FullName;
        try
        {
            var remotePath = Path.Combine(tmp, format == NotebookFormat.Ipynb ? "remote.ipynb" : "remote.Notebook");
            try
            {
                NotebookDefinition.UnpackDefinition(definition, remotePath, format);
            }
            catch (NotebookDefinitionException exc)
            {
                return Fail($"failed to unpack remote definition: {exc.Message}");
            }

            return format == NotebookFormat.Ipynb
                ? DiffIpynb(header, remotePath, localPath, $"remote:{PyPath.Name(remotePath)}", $"local:{localPath}", ignoreOutputs, remoteName, localName, targetRef)
                : DiffFabricGit(header, remotePath, localPath, remoteName, localName, targetRef);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static CompareResult CompareOriginToTarget(FabricClient client, Target target, Target origin, bool ignoreOutputs)
    {
        var remoteName = ItemNames.ItemDisplayName(client, target);
        var localName = ItemNames.ItemDisplayName(client, origin);
        var targetRef = target.Label();
        var originWs = ItemNames.ResolveWorkspaceName(client, origin.WorkspaceId);
        var targetWs = ItemNames.ResolveWorkspaceName(client, target.WorkspaceId);
        var header = $"origin {localName} in {originWs}  vs  target {remoteName} in {targetWs}";
        CompareResult Fail(string error) => new(false, false, header, Error: error, RemoteName: remoteName, LocalName: localName, TargetRef: targetRef);

        System.Text.Json.Nodes.JsonObject originDefinition;
        System.Text.Json.Nodes.JsonObject targetDefinition;
        try
        {
            originDefinition = NotebookOps.GetNotebookDefinition(client, origin.WorkspaceId, origin.ItemId!, NotebookFormat.Ipynb);
            targetDefinition = NotebookOps.GetNotebookDefinition(client, target.WorkspaceId, target.ItemId!, NotebookFormat.Ipynb);
        }
        catch (FabricApiException exc)
        {
            return Fail($"failed to fetch remote definition: {exc.Message}");
        }

        var tmp = Directory.CreateTempSubdirectory("fabric-tools-compare-").FullName;
        try
        {
            var originPath = Path.Combine(tmp, "origin.ipynb");
            var targetPath = Path.Combine(tmp, "target.ipynb");
            try
            {
                NotebookDefinition.UnpackDefinition(originDefinition, originPath, NotebookFormat.Ipynb);
                NotebookDefinition.UnpackDefinition(targetDefinition, targetPath, NotebookFormat.Ipynb);
            }
            catch (NotebookDefinitionException exc)
            {
                return Fail($"failed to unpack remote definition: {exc.Message}");
            }

            return DiffIpynb(header, targetPath, originPath, $"target:{target.Label()}", $"origin:{origin.Label()}", ignoreOutputs, remoteName, localName, targetRef);
        }
        finally
        {
            TryDelete(tmp);
        }
    }

    private static CompareResult DiffIpynb(
        string header,
        string leftPath,
        string rightPath,
        string leftLabel,
        string rightLabel,
        bool ignoreOutputs,
        string remoteName,
        string localName,
        string targetRef)
    {
        var left = NotebookDiff.LoadForDiff(leftPath);
        var right = NotebookDiff.LoadForDiff(rightPath);
        var diff = NotebookDiff.DiffNotebooks(left, right, ignoreOutputs);
        return new CompareResult(
            true,
            diff.Count == 0,
            header,
            NotebookDiff.PrettyPrint(leftLabel, rightLabel, left, diff),
            RemoteName: remoteName,
            LocalName: localName,
            TargetRef: targetRef);
    }

    internal static CompareResult DiffFabricGit(string header, string remoteDir, string localDir, string remoteName, string localName, string targetRef)
    {
        var names = new List<string>();
        foreach (var name in NotebookDefinition.FabricGitContentNames.Append(NotebookDefinition.PlatformPartPath))
        {
            if (!names.Contains(name) && (File.Exists(Path.Combine(remoteDir, name)) || File.Exists(Path.Combine(localDir, name))))
            {
                names.Add(name);
            }
        }

        var chunks = new List<string>();
        foreach (var name in names)
        {
            var remoteFile = Path.Combine(remoteDir, name);
            var localFile = Path.Combine(localDir, name);
            if (!File.Exists(remoteFile))
            {
                chunks.Add($"--- remote/{name} (missing)\n+++ local/{name}\n");
                continue;
            }

            if (!File.Exists(localFile))
            {
                chunks.Add($"--- remote/{name}\n+++ local/{name} (missing)\n");
                continue;
            }

            var diff = string.Concat(PyDifflib.UnifiedDiff(ReadLines(remoteFile), ReadLines(localFile), $"remote/{name}", $"local/{name}"));
            if (diff.Length > 0)
            {
                chunks.Add(diff);
            }
        }

        return new CompareResult(
            true,
            chunks.Count == 0,
            header,
            string.Join('\n', chunks),
            RemoteName: remoteName,
            LocalName: localName,
            TargetRef: targetRef);
    }

    /// <summary>Python <c>read_text(encoding="utf-8-sig").splitlines(keepends=True)</c>.</summary>
    internal static List<string> ReadLines(string path) =>
        PyText.SplitLines(PyText.UniversalNewlines(PyText.DecodeUtf8Sig(File.ReadAllBytes(path))), keepEnds: true);

    private static void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
