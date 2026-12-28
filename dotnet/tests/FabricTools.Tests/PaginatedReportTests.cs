using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using FabricTools.Display;
using FabricTools.Kinds.PaginatedReport;
using FabricTools.Manifests;
using FabricTools.Parsing;
using FabricTools.Sync;
using FabricTools.Sync.Kinds;
using FabricTools.Ui;

namespace FabricTools.Tests;

/// <summary>Paginated report definition, ops, compare, dry-run and confirm (ports tests/test_paginated_report_*.py).</summary>
[Collection(SerialConsoleTests.Name)]
public class PaginatedReportTests
{
    private const string WS = "11111111-1111-1111-1111-111111111111";
    private const string Report = "22222222-2222-2222-2222-222222222222";
    private const string Origin = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    private const string Created = "99999999-9999-9999-9999-999999999999";

    private const string Sample =
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n"
        + "<Report xmlns=\"http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition\">\n"
        + "  <Width>6.5in</Width>\n</Report>\n";

    private static readonly string Other = Sample.Replace("6.5in", "8.5in", StringComparison.Ordinal);

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static JsonObject Meta(string id, string name, string type = "PaginatedReport") =>
        new() { ["id"] = id, ["name"] = name, ["reportType"] = type };

    private static string Clean(string output) => Echo.StripAnsi(output).Replace("\r", string.Empty, StringComparison.Ordinal);

    /// <summary>Error panel text without borders and wrapping.</summary>
    private static string Unwrapped(ConsoleScope scope) =>
        string.Join(' ', Clean(scope.Err.Output).Split([' ', '\n', '│'], StringSplitOptions.RemoveEmptyEntries));

    private sealed class Fake
    {
        public Fake()
        {
            Http = new MockHttp(Handle);
            Client = Http.PowerBi();
        }

        public Dictionary<string, JsonObject> Reports { get; } = new()
        {
            [Report] = Meta(Report, "Sales"),
            [Origin] = Meta(Origin, "OriginRdl"),
        };

        public Dictionary<string, string> Rdls { get; } = new() { [Report] = Sample, [Origin] = Other };

        /// <summary>Report id in the finished import; null for an import without reports.</summary>
        public string? ImportedId { get; set; } = Created;

        public List<JsonObject> Listed { get; } = [];

        public MockHttp Http { get; }

        public PowerBiClient Client { get; }

        public List<SeenRequest> Imports => [.. Http.Requests.Where(r => r.Method == HttpMethod.Post)];

        public List<string> Deleted => [.. Http.Requests.Where(r => r.Method == HttpMethod.Delete).Select(r => r.Path.Split('/')[^1])];

        public int Exports => Http.Requests.Count(r => r.Path.EndsWith("/Export", StringComparison.Ordinal));

        public int Run(SyncRequest request) => PaginatedReportSync.RunPaginatedReportCommand(request, Http.PowerBi);

        private HttpResponseMessage Handle(SeenRequest request)
        {
            var path = request.Path;
            var last = path.Split('/')[^1];
            if (request.Method == HttpMethod.Post)
            {
                return MockHttp.Respond(202, new JsonObject { ["id"] = "imp-1" });
            }

            if (last == "imp-1")
            {
                var reports = ImportedId is null ? new JsonArray() : new JsonArray(new JsonObject { ["id"] = ImportedId });
                return MockHttp.Respond(200, new JsonObject { ["id"] = "imp-1", ["importState"] = "Succeeded", ["reports"] = reports });
            }

            if (last == "reports")
            {
                return MockHttp.Respond(200, new JsonObject { ["value"] = new JsonArray([.. Listed.Select(r => r.DeepClone())]) });
            }

            if (last == "Export")
            {
                return Rdls.TryGetValue(path.Split('/')[^2], out var rdl)
                    ? MockHttp.Bytes(200, Utf8(rdl))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (last == WS)
            {
                return MockHttp.Respond(200, new JsonObject { ["id"] = WS, ["name"] = "Dev" });
            }

            if (!Reports.TryGetValue(last, out var meta))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return request.Method == HttpMethod.Delete ? MockHttp.Respond(200) : MockHttp.Respond(200, meta.DeepClone());
        }
    }

    private static SyncRequest Deploy(string target, string origin, string? manifest = null, IReadOnlyList<string?>? names = null) => new()
    {
        Mode = CommandMode.Deploy,
        TargetValues = [target],
        OriginValues = [origin],
        Names = names,
        Manifest = manifest,
        Silent = true,
        GetEnv = _ => null,
    };

    // --- definition ---

    [Fact]
    public void WriteLoadAndNames()
    {
        using var tmp = new TempDir();
        var path = tmp.Combine("sub", "Sales.rdl");
        Assert.Equal(path, PaginatedReportDefinition.WriteRdl(Utf8(Sample), tmp.Combine("sub", "Sales")));
        Assert.Equal(Utf8(Sample), PaginatedReportDefinition.LoadRdl(path));
        Assert.Equal(path, PaginatedReportDefinition.ValidateLocal(path));
        Assert.Equal("Sales", PaginatedReportDefinition.DisplayNameFromPath(path));
        Assert.Equal("Sales.RDL", PaginatedReportDefinition.EnsureRdlPath("Sales.RDL"));
        Assert.StartsWith(
            "rdl file not found: ",
            Assert.Throws<PaginatedReportDefinitionException>(() => PaginatedReportDefinition.LoadRdl(tmp.Combine("gone"))).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DiffTextAndErrors_MatchPython()
    {
        foreach (var node in Golden.Load("paginated_report/diff_cases.json")["cases"]!.AsArray())
        {
            var name = node!["name"]!.GetValue<string>();
            var rdl = Convert.FromBase64String(node["rdl"]!.GetValue<string>());
            string? text = null;
            string? error = null;
            try
            {
                text = PaginatedReportDefinition.ToDiffText(rdl);
            }
            catch (PaginatedReportDefinitionException exc)
            {
                error = exc.Message;
            }

            Assert.True(node["text"]?.GetValue<string>() == text, $"{name}: {text ?? error}");
            var expected = node["error"]?.GetValue<string>();
            Assert.True(
                expected is null ? error is null : expected.EndsWith(": ", StringComparison.Ordinal) ? error!.StartsWith(expected, StringComparison.Ordinal) : error == expected,
                $"{name}: expected {expected}, got {error}");
        }
    }

    [Fact]
    public void EntityExpansionIsCapped()
    {
        var entities = new StringBuilder("<!ENTITY e0 \"0123456789\">");
        for (var i = 1; i <= 9; i++)
        {
            entities.Append(System.Globalization.CultureInfo.InvariantCulture, $"<!ENTITY e{i} \"{string.Concat(Enumerable.Repeat($"&e{i - 1};", 10))}\">");
        }

        var bomb = Utf8($"<!DOCTYPE Report [{entities}]><Report>&e9;</Report>");
        Assert.Contains(
            "invalid XML",
            Assert.Throws<PaginatedReportDefinitionException>(() => PaginatedReportDefinition.ValidateBytes(bomb)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void EnsurePaginatedReportChecksType()
    {
        Assert.Equal("Sales", PaginatedReportDefinition.DisplayNameFromReport(PaginatedReportDefinition.EnsurePaginatedReport(Meta(Report, " Sales "))));
        Assert.Equal(
            "x: expected reportType 'PaginatedReport', got 'PowerBIReport'",
            Assert.Throws<PaginatedReportDefinitionException>(
                () => PaginatedReportDefinition.EnsurePaginatedReport(Meta(Report, "Sales", "PowerBIReport"), "x")).Message);
        Assert.EndsWith(
            "got None",
            Assert.Throws<PaginatedReportDefinitionException>(() => PaginatedReportDefinition.EnsurePaginatedReport([])).Message,
            StringComparison.Ordinal);
    }

    // --- ops ---

    [Fact]
    public void DownloadWritesBytesUnchanged()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var dest = tmp.Combine("out.rdl");
        fake.Rdls[Report] = "\ufeff" + Sample.Replace("\n", "\r\n", StringComparison.Ordinal);
        var result = PaginatedReportOps.Download(fake.Client, new WorkItem(new Target(WS, Report), dest));
        Assert.True(result.Ok, result.Message);
        Assert.Equal(Utf8(fake.Rdls[Report]), File.ReadAllBytes(dest));
        Assert.Equal($"downloaded Sales (2222222) -> {DisplayFormat.FormatLocalPath(dest)}", result.Message);
    }

    [Fact]
    public void PowerBiReportIsRejectedForDownloadAndDelete()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Reports[Report] = Meta(Report, "Sales", "PowerBIReport");
        var dest = tmp.Combine("out.rdl");
        var download = PaginatedReportOps.Download(fake.Client, new WorkItem(new Target(WS, Report), dest));
        Assert.False(download.Ok);
        Assert.Contains("2222222: expected reportType 'PaginatedReport', got 'PowerBIReport'", download.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(dest));
        Assert.False(PaginatedReportOps.Delete(fake.Client, new WorkItem(new Target(WS, Report), null)).Ok);
        Assert.Empty(fake.Deleted);
    }

    [Fact]
    public void CreateFromFileUsesStemOrGivenName()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var item = new WorkItem(new Target(WS), tmp.Write("Sales.rdl", Sample));
        var result = PaginatedReportOps.Deploy(fake.Client, item);
        Assert.True(result.Ok, result.Message);
        Assert.Equal(Created, result.ItemId);
        Assert.StartsWith("created Sales (9999999) from ", result.Message, StringComparison.Ordinal);
        Assert.Equal("Abort", fake.Imports[0].Query("nameConflict"));
        Assert.Equal("Sales.rdl", fake.Imports[0].Query("datasetDisplayName"));
        Assert.Contains(Sample, fake.Imports[0].Body, StringComparison.Ordinal);

        Assert.True(PaginatedReportOps.Deploy(fake.Client, item, "Renamed").Ok);
        Assert.Equal("Renamed.rdl", fake.Imports[1].Query("datasetDisplayName"));
        Assert.Equal("display name must be non-empty", PaginatedReportOps.Deploy(fake.Client, item, "  ").Message);
    }

    [Fact]
    public void CreateFromOriginUsesOriginName()
    {
        var fake = new Fake();
        var result = PaginatedReportOps.Deploy(fake.Client, new WorkItem(new Target(WS), null, new Target(WS, Origin)), string.Empty);
        Assert.True(result.Ok, result.Message);
        Assert.Equal("created OriginRdl (9999999) from origin OriginRdl (aaaaaaa)", result.Message);
        Assert.Equal("OriginRdl.rdl", fake.Imports[0].Query("datasetDisplayName"));
        Assert.Contains("8.5in", fake.Imports[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateWithoutImportedReportFindsIdByUniqueName()
    {
        using var tmp = new TempDir();
        var fake = new Fake { ImportedId = null };
        var item = new WorkItem(new Target(WS), tmp.Write("Sales.rdl", Sample));
        fake.Listed.Add(Meta(Report, "Sales", "PowerBIReport"));
        fake.Listed.Add(Meta(Created, "Sales"));
        Assert.Equal(Created, PaginatedReportOps.Deploy(fake.Client, item).ItemId);

        fake.Listed.Add(Meta(Origin, "Sales"));
        var ambiguous = PaginatedReportOps.Deploy(fake.Client, item);
        Assert.True(ambiguous.Ok);
        Assert.Null(ambiguous.ItemId);
        Assert.EndsWith("(id unknown — check workspace)", ambiguous.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OverwriteUsesRemoteNameAndRejectsGivenName()
    {
        using var tmp = new TempDir();
        var fake = new Fake { ImportedId = null };
        var item = new WorkItem(new Target(WS, Report), tmp.Write("local.rdl", Other));
        var result = PaginatedReportOps.Deploy(fake.Client, item);
        Assert.StartsWith("overwrote Sales (2222222) from ", result.Message, StringComparison.Ordinal);
        Assert.Equal(Report, result.ItemId);
        Assert.Equal("Overwrite", fake.Imports[0].Query("nameConflict"));
        Assert.Equal("Sales.rdl", fake.Imports[0].Query("datasetDisplayName"));

        var rejected = PaginatedReportOps.Deploy(fake.Client, item, "Nope");
        Assert.False(rejected.Ok);
        Assert.Contains("do not pass --name", rejected.Message, StringComparison.Ordinal);
        Assert.Single(fake.Imports);
    }

    [Fact]
    public void DeleteNeedsItemId()
    {
        var fake = new Fake();
        Assert.False(PaginatedReportOps.Delete(fake.Client, new WorkItem(new Target(WS), null)).Ok);
        Assert.Equal("deleted Sales (2222222)", PaginatedReportOps.Delete(fake.Client, new WorkItem(new Target(WS, Report), null)).Message);
        Assert.Equal([Report], fake.Deleted);
    }

    [Fact]
    public void DeployBatchExportsOriginOnceAndNamesStatus()
    {
        var fake = new Fake();
        using var scope = new ConsoleScope();
        using (ActivityStatus.Busy("paginated-report: deploying…"))
        {
            var results = PaginatedReportOps.RunDeployBatch(
                fake.Client,
                [new WorkItem(new Target(WS), null, new Target(WS, Origin)), new WorkItem(new Target(WS, Report), null, new Target(WS, Origin))],
                ["New", null]);
            Assert.All(results, r => Assert.True(r.Ok, r.Message));
        }

        Assert.Equal(1, fake.Exports);
        Assert.Equal(
            ["1 of 2 · paginated-report: creating (New)…", "2 of 2 · paginated-report: overwriting (Sales)…"],
            Clean(scope.Err.Output).Split('\n').Where(l => l.Contains(" of 2 · ", StringComparison.Ordinal)));
    }

    // --- compare ---

    [Fact]
    public void CompareIgnoresNewlinesAndReportsDiff()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var path = tmp.Write("Sales.rdl", Sample.Replace("\n", "\r\n", StringComparison.Ordinal));
        var item = new WorkItem(new Target(WS, Report), path);
        var same = PowerBiCompare.Compare(fake.Client, PaginatedReportOps.Kind, item);
        Assert.True(same.Ok && same.Identical, same.Error);
        Assert.Equal($"remote Sales in Dev  vs  local `{path}`", same.Header);

        tmp.Write("Sales.rdl", Other);
        var changed = PowerBiCompare.Compare(fake.Client, PaginatedReportOps.Kind, item);
        Assert.True(changed.Ok);
        Assert.False(changed.Identical);
        Assert.StartsWith($"--- remote:{WS}:{Report}\n+++ local:{path}\n", changed.DiffText, StringComparison.Ordinal);
        Assert.Contains("-  <Width>6.5in</Width>\n+  <Width>8.5in</Width>\n", changed.DiffText, StringComparison.Ordinal);
    }

    [Fact]
    public void CompareOriginToTargetAndFailures()
    {
        var fake = new Fake();
        var item = new WorkItem(new Target(WS, Report), null, new Target(WS, Origin));
        var result = PowerBiCompare.Compare(fake.Client, PaginatedReportOps.Kind, item);
        Assert.False(result.Identical);
        Assert.Equal("origin OriginRdl in Dev  vs  target Sales in Dev", result.Header);
        Assert.Contains("+  <Width>8.5in</Width>", result.DiffText, StringComparison.Ordinal);

        fake.Rdls.Remove(Origin);
        var failed = PowerBiCompare.Compare(fake.Client, PaginatedReportOps.Kind, item);
        Assert.False(failed.Ok);
        Assert.StartsWith("failed to fetch remote definition: ", failed.Error, StringComparison.Ordinal);
    }

    // --- sync ---

    [Fact]
    public void DownloadPathsDefaultToRemoteNameOrAppendSuffix()
    {
        var fake = new Fake();
        var target = new Target(WS, Report);
        Assert.Equal("Sales.rdl", PowerBiConfirm.ResolveDownloadFiles(fake.Client, PaginatedReportOps.Kind, [new WorkItem(target, null)])[0].File);
        Assert.Equal(
            "out\\Sales.rdl",
            PowerBiConfirm.ResolveDownloadFiles(fake.Client, PaginatedReportOps.Kind, [new WorkItem(target, "out\\")])[0].File);
        Assert.Equal("Orders.rdl", PowerBiConfirm.ResolveDownloadFiles(fake.Client, PaginatedReportOps.Kind, [new WorkItem(target, "Orders")])[0].File);
    }

    [Fact]
    public void OverwriteFromFileWorksWithoutName()
    {
        using var tmp = new TempDir();
        var fake = new Fake { ImportedId = Report };
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, fake.Run(Deploy($"{WS}:{Report}", tmp.Write("local.rdl", Other))));
        Assert.Equal("Sales.rdl", Assert.Single(fake.Imports).Query("datasetDisplayName"));
        var output = Clean(scope.Out.Output);
        Assert.Contains("overwrote Sales (2222222) from ", output, StringComparison.Ordinal);
        Assert.DoesNotContain("GUID:", output, StringComparison.Ordinal);
    }

    [Fact]
    public void OverwriteRejectsExplicitName()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Api, fake.Run(Deploy($"{WS}:{Report}", tmp.Write("local.rdl", Other), names: ["Nope"])));
        Assert.Contains("do not pass --name", Unwrapped(scope), StringComparison.Ordinal);
        Assert.Empty(fake.Imports);
    }

    [Fact]
    public void ManifestCreateThenOverwriteKeepsDisplayName()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        fake.Reports[Created] = Meta(Created, "Remote Name");
        var manifest = tmp.Combine("rep");
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, fake.Run(Deploy(WS, tmp.Write("local.rdl", Sample), manifest, ["Chosen"])));
        Assert.Contains($"GUID: {WS}:{Created}", Clean(scope.Out.Output), StringComparison.Ordinal);

        var code = fake.Run(new SyncRequest { Mode = CommandMode.Deploy, Manifest = manifest, Silent = true, GetEnv = _ => null });
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal("Remote Name.rdl", fake.Imports[1].Query("datasetDisplayName"));
        var entry = Manifest.Load(tmp.Combine("rep.ftdep")).Entries[0];
        Assert.Equal((Created, "Chosen"), (entry.ItemId, entry.DisplayName));
    }

    [Fact]
    public void WildcardSkipsPowerBiReports()
    {
        var fake = new Fake();
        fake.Listed.AddRange([Meta(Report, "Sales"), Meta(Origin, "Dashboard", "PowerBIReport")]);
        using var scope = new ConsoleScope();
        var code = fake.Run(new SyncRequest { Mode = CommandMode.Delete, TargetValues = [$"{WS}:*"], Silent = true, GetEnv = _ => null });
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Equal([Report], fake.Deleted);
    }

    [Fact]
    public void DryRunDownloadShowsDefaultPath()
    {
        var fake = new Fake();
        using var scope = new ConsoleScope();
        var code = fake.Run(new SyncRequest { Mode = CommandMode.Download, OriginValues = [$"{WS}:{Report}"], DryRun = true });
        Assert.Equal(ExitCodes.Ok, code);
        Assert.Contains("local ok: Sales.rdl (will be created)", Clean(scope.Out.Output), StringComparison.Ordinal);
        Assert.Equal(0, fake.Exports);
    }

    [Fact]
    public void DryRunChecksFileAndReportType()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        SyncRequest Request(string file) => new()
        {
            Mode = CommandMode.Deploy,
            TargetValues = [$"{WS}:{Report}"],
            OriginValues = [file],
            DryRun = true,
            GetEnv = _ => null,
        };
        using var scope = new ConsoleScope();
        Assert.Equal(ExitCodes.Ok, fake.Run(Request(tmp.Write("Sales.rdl", Sample))));
        var output = Clean(scope.Out.Output);
        Assert.Contains("Sales.rdl (.rdl)\nremote ok: workspace 'Dev' (1111111)\n", output, StringComparison.Ordinal);
        Assert.Contains("remote ok: target paginated-report 'Sales' (2222222) [deploy]", output, StringComparison.Ordinal);

        fake.Reports[Report] = Meta(Report, "Sales", "PowerBIReport");
        Assert.Equal(ExitCodes.User, fake.Run(Request(tmp.Write("bad.rdl", "<Nope/>"))));
        var errors = Unwrapped(scope);
        Assert.Contains("local fail: ", errors, StringComparison.Ordinal);
        Assert.Contains("remote fail: target 2222222 — 2222222: expected reportType 'PaginatedReport'", errors, StringComparison.Ordinal);
        Assert.Empty(fake.Imports);
    }

    [Fact]
    public void ConfirmPromptsNameEveryReport()
    {
        using var tmp = new TempDir();
        var fake = new Fake();
        var file = tmp.Write("Local.rdl", Sample);
        var shown = DisplayFormat.FormatLocalPath(file);
        void Expect(string prompt, Action confirm)
        {
            using var scope = new ConsoleScope("n\n");
            Assert.Throws<ConfirmationAbortedException>(confirm);
            Assert.Contains(prompt + "\nAre you sure? [y/N]: ", Clean(scope.Out.Output), StringComparison.Ordinal);
        }

        var remote = new Target(WS, Report);
        Expect(
            $"About to create paginated-report item(s):\n  - 'Local' in Dev (1111111) from `{shown}`",
            () => PowerBiConfirm.ConfirmDeploy(fake.Client, PaginatedReportOps.Kind, [new WorkItem(new Target(WS), file)], false, getEnv: _ => null));
        Expect(
            "About to overwrite remote paginated-report item(s):\n"
            + "  - Sales (2222222) in Dev (1111111) with origin OriginRdl (aaaaaaa) in Dev (1111111)",
            () => PowerBiConfirm.ConfirmDeploy(fake.Client, PaginatedReportOps.Kind, [new WorkItem(remote, null, new Target(WS, Origin))], false, getEnv: _ => null));
        Expect(
            $"About to overwrite local path(s):\n  - local `{shown}` <- remote Sales (2222222) in Dev (1111111)",
            () => PowerBiConfirm.ConfirmDownloadOverwrites(fake.Client, PaginatedReportOps.Kind, [new WorkItem(remote, file)], false, _ => null));
        Expect(
            "About to delete remote paginated-report item(s):\n  - Sales (2222222) in Dev (1111111)",
            () => PowerBiConfirm.ConfirmDelete(fake.Client, PaginatedReportOps.Kind, [new WorkItem(remote, null)], false, _ => null));
    }
}
