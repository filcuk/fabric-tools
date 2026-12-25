using System.Text.Json.Nodes;

namespace FabricTools.Tests;

/// <summary>Disposable temporary directory (pytest <c>tmp_path</c>).</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = Directory.CreateTempSubdirectory("ft-test-").FullName;
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    /// <summary>Write UTF-8 text, creating parent folders.</summary>
    public string Write(string relative, string text)
    {
        var full = System.IO.Path.GetFullPath(Combine(relative));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a locked file must not fail the test.
        }
    }
}

/// <summary>Golden fixtures shared with the Python tests (<c>fixtures/</c> at the repo root).</summary>
public static class Golden
{
    private static readonly Lazy<string> RootDir = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(System.IO.Path.Combine(dir.FullName, "fixtures")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("fixtures/ not found above the test output folder");
    });

    public static string Root => System.IO.Path.Combine(RootDir.Value, "fixtures");

    public static string PathOf(string relative) => System.IO.Path.Combine(Root, relative);

    public static JsonObject Load(string relative) =>
        JsonNode.Parse(File.ReadAllText(PathOf(relative)))!.AsObject();

    public static JsonArray LoadArray(string relative) =>
        JsonNode.Parse(File.ReadAllText(PathOf(relative)))!.AsArray();

    public static List<string>? Strings(JsonNode? node) =>
        node is JsonArray arr ? [.. arr.Select(n => n!.GetValue<string>())] : null;
}
