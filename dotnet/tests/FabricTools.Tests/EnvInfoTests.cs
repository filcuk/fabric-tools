using FabricTools.Platform;
using Spectre.Console.Testing;

namespace FabricTools.Tests;

// Serialized: one test mutates process environment variables.
[Collection(SerialConsoleTests.Name)]
public class EnvInfoTests
{
    private sealed class FakeStore : IUserEnvironmentStore
    {
        public Dictionary<string, string> Values { get; } = [];

        public void Write(string name, string value) => Values[name] = value;

        public void Delete(string name) => Values.Remove(name);
    }

    private sealed class UnsupportedStore : IUserEnvironmentStore
    {
        public void Write(string name, string value) => throw new PlatformNotSupportedForEnvException("only Windows");

        public void Delete(string name) => throw new PlatformNotSupportedForEnvException("only Windows");
    }

    private static Func<string, string?> Env(Dictionary<string, string> values) =>
        name => values.TryGetValue(name, out var v) ? v : null;

    [Fact]
    public void Specs_CoverKnownNames()
    {
        var names = EnvInfo.Specs.Select(s => s.Name).ToList();
        Assert.Contains("FABRIC_TOOLS_READONLY", names);
        Assert.Contains("FABRIC_TOOLS_DISABLE_UPDATE_CHECK", names);
        Assert.Contains("FABRIC_TOOLS_GUID_LENGTH", names);
        Assert.Contains("AZURE_CLIENT_SECRET", names);
        Assert.Equal(names.Count, names.Distinct().Count());
    }

    [Fact]
    public void CollectStatuses_RedactsSecretAndResolvesFlags()
    {
        var rows = EnvInfo.CollectStatuses(Env(new()
        {
            ["AZURE_CLIENT_SECRET"] = "hunter2",
            ["FABRIC_TOOLS_READONLY"] = "1",
            ["FABRIC_TOOLS_DISABLE_UPDATE_CHECK"] = "nah",
            ["FABRIC_TOOLS_GUID_LENGTH"] = "full",
        })).ToDictionary(r => r.Name);

        Assert.Equal(("***", "set"), (rows["AZURE_CLIENT_SECRET"].Value, rows["AZURE_CLIENT_SECRET"].Status));
        Assert.Equal("enabled", rows["FABRIC_TOOLS_READONLY"].Status);
        Assert.Equal("set (not enabled)", rows["FABRIC_TOOLS_DISABLE_UPDATE_CHECK"].Status);
        Assert.Equal(("full", "set"), (rows["FABRIC_TOOLS_GUID_LENGTH"].Value, rows["FABRIC_TOOLS_GUID_LENGTH"].Status));
    }

    [Fact]
    public void CollectStatuses_Unset()
    {
        var rows = EnvInfo.CollectStatuses(_ => null);
        Assert.All(rows, r => Assert.Equal(("(unset)", "unset"), (r.Value, r.Status)));
    }

    [Fact]
    public void GetSpec_RejectsUnknown()
    {
        var exc = Assert.Throws<EnvException>(() => EnvInfo.GetSpec("NOPE"));
        Assert.StartsWith("Unknown environment variable 'NOPE'. Supported: FABRIC_TOOLS_READONLY", exc.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SetAndUnsetUserEnv_UpdateStoreAndProcess()
    {
        var store = new FakeStore();
        const string name = "FABRIC_TOOLS_GUID_LENGTH";
        var before = Environment.GetEnvironmentVariable(name);
        try
        {
            EnvInfo.SetUserEnv(name, "12", store);
            Assert.Equal("12", store.Values[name]);
            Assert.Equal("12", Environment.GetEnvironmentVariable(name));

            EnvInfo.UnsetUserEnv(name, store);
            Assert.False(store.Values.ContainsKey(name));
            Assert.Null(Environment.GetEnvironmentVariable(name));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, before);
        }
    }

    [Fact]
    public void SetUserEnv_RejectsEmpty()
    {
        var exc = Assert.Throws<EnvException>(() => EnvInfo.SetUserEnv("FABRIC_TOOLS_READONLY", string.Empty, new FakeStore()));
        Assert.Equal(
            "Empty value for FABRIC_TOOLS_READONLY; use fabric-tools env unset FABRIC_TOOLS_READONLY to remove it.",
            exc.Message);
    }

    [Fact]
    public void SetUserEnv_UnsupportedPlatformBecomesEnvError()
    {
        Assert.Throws<EnvException>(() => EnvInfo.SetUserEnv("FABRIC_TOOLS_READONLY", "1", new UnsupportedStore()));
    }

    [Fact]
    public void FormatSetConfirmation_HidesSecret()
    {
        var secret = EnvInfo.GetSpec("AZURE_CLIENT_SECRET");
        var text = EnvInfo.FormatSetConfirmation(secret, "hunter2");
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.StartsWith("Set AZURE_CLIENT_SECRET in your user environment (value hidden).", text, StringComparison.Ordinal);

        var plain = EnvInfo.FormatSetConfirmation(EnvInfo.GetSpec("FABRIC_TOOLS_GUID_LENGTH"), "12");
        Assert.StartsWith("Set FABRIC_TOOLS_GUID_LENGTH=12 in your user environment.", plain, StringComparison.Ordinal);
    }

    [Fact]
    public void FormatTable_AlignsColumns()
    {
        var rows = EnvInfo.CollectStatuses(_ => null).Take(2).ToList();
        var lines = EnvInfo.FormatTable(rows).Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("NAME", lines[0], StringComparison.Ordinal);
        var valueColumn = lines[0].IndexOf("VALUE", StringComparison.Ordinal);
        Assert.All(lines.Skip(1), line => Assert.Equal("(unset)", line.Substring(valueColumn, 7)));
    }

    [Fact]
    public void PrintReport_ShowsTableAndEffectiveSummary()
    {
        var console = new TestConsole();
        console.Profile.Width = 250;
        EnvInfo.PrintReport(servicePrincipalConfigured: false, console, Env(new() { ["FABRIC_TOOLS_READONLY"] = "yes" }));
        Assert.StartsWith("NAME", console.Lines[0], StringComparison.Ordinal);
        Assert.Equal("Effective: read-only=on; service principal=not configured; endpoint=default", console.Lines[^1].TrimEnd());
    }
}
