using System.Text;
using System.Text.Json.Nodes;
using FabricTools.Clients;
using static FabricTools.Tests.MockHttp;

namespace FabricTools.Tests;

public class PowerBiClientTests
{
    private static JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void GetGroup_Ok()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"id":"g","name":"Sales"}""")));
        using var client = http.PowerBi();
        Assert.Equal("Sales", client.GetGroup("g").Str("name"));
        Assert.Equal("https://api.powerbi.com/v1.0/myorg/groups/g", http.Requests[0].Uri.ToString());
    }

    [Fact]
    public void GetReport_PersonalWorkspaceFallsBackToMyWorkspace()
    {
        var http = new MockHttp(r => r.Path.Contains("/groups/", StringComparison.Ordinal)
            ? Respond(401, O("""{"error":{"code":"GroupNotAccessible"}}"""))
            : Respond(200, O("""{"id":"r","name":"Mine"}""")));
        using var client = http.PowerBi();
        Assert.Equal("Mine", client.GetReport("me", "r").Str("name"));
        Assert.EndsWith("/myorg/reports/r", http.Requests[1].Path, StringComparison.Ordinal);
    }

    [Fact]
    public void ListAndGetDataflow()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"value":[{"objectId":"df1","name":"A"},{"id":"df2","name":"B"},"junk"]}""")));
        using var client = http.PowerBi();
        Assert.Equal(2, client.ListDataflows("g").Count);
        Assert.Equal("B", client.GetDataflow("g", "df2").Str("name"));
    }

    [Fact]
    public void GetDataflow_NotFound()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"value":[]}""")));
        using var client = http.PowerBi();
        var exc = Assert.Throws<PowerBiApiException>(() => client.GetDataflow("g", "x"));
        Assert.Equal(404, exc.StatusCode);
        Assert.Equal("DataflowNotFound", exc.ErrorCode);
    }

    [Fact]
    public void ListDataflows_MissingValueRaises()
    {
        var http = new MockHttp(_ => Respond(200, O("""{"other":1}""")));
        using var client = http.PowerBi();
        Assert.Equal("Dataflows list response missing 'value'", Assert.Throws<PowerBiApiException>(() => client.ListDataflows("g")).Message);
    }

    [Fact]
    public void GetDataflowDefinition_AndDelete()
    {
        var http = new MockHttp(r => r.Method == HttpMethod.Delete ? Respond(204) : Respond(200, O("""{"name":"model"}""")));
        using var client = http.PowerBi();
        Assert.Equal("model", client.GetDataflowDefinition("g", "df").Str("name"));
        client.DeleteDataflow("g", "df");
        Assert.Equal(HttpMethod.Delete, http.Requests[1].Method);
        Assert.EndsWith("/groups/g/dataflows/df", http.Requests[1].Path, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateDataflowFromModel_PollsUntilSucceeded()
    {
        var n = 0;
        var http = new MockHttp(r =>
        {
            n++;
            if (r.Method == HttpMethod.Post)
            {
                return Respond(202, O("""{"id":"imp-1"}"""));
            }

            return Respond(200, n < 3 ? O("""{"importState":"Publishing"}""") : O("""{"importState":"Succeeded","dataflows":[{"objectId":"df-new"}]}"""));
        });
        using var client = http.PowerBi();
        var result = client.CreateDataflowFromModel("g", Encoding.UTF8.GetBytes("""{"name":"x"}"""));
        Assert.Equal("df-new", PowerBiClient.DataflowIdFromImport(result));
        var post = http.Requests[0];
        Assert.Equal("model.json", post.Query("datasetDisplayName"));
        Assert.Equal("Abort", post.Query("nameConflict"));
        Assert.StartsWith("multipart/form-data", post.ContentType, StringComparison.Ordinal);
        Assert.Contains("name=\"model.json\"; filename=\"model.json\"", post.Body, StringComparison.Ordinal);
        Assert.Contains("Content-Type: application/json", post.Body, StringComparison.Ordinal);
        Assert.Equal([2, 2], http.Sleeps);
    }

    [Fact]
    public void CreateDataflowImportFailed_UsesFirstDetailMessage()
    {
        var http = new MockHttp(r => r.Method == HttpMethod.Post
            ? Respond(202, O("""{"id":"imp-1"}"""))
            : Respond(200, O("""{"importState":"Failed","error":{"code":"Bad","details":[{"message":"name taken"}]}}""")));
        using var client = http.PowerBi();
        var exc = Assert.Throws<PowerBiApiException>(() => client.CreateDataflowFromModel("g", [1]));
        Assert.Equal("name taken", exc.BaseMessage);
        Assert.Equal("Bad", exc.ErrorCode);
    }

    [Fact]
    public void ImportFailed_CodeOnly()
    {
        var http = new MockHttp(r => r.Method == HttpMethod.Post
            ? Respond(202, O("""{"id":"imp-1"}"""))
            : Respond(200, O("""{"importState":"Failed","error":{"code":"Bad"}}""")));
        using var client = http.PowerBi();
        Assert.Equal("Power BI import failed (Bad)", Assert.Throws<PowerBiApiException>(() => client.CreateDataflowFromModel("g", [1])).BaseMessage);
    }

    [Fact]
    public void HttpError_UsesNestedErrorObject()
    {
        var http = new MockHttp(_ => Respond(403, O("""{"error":{"code":"Unauthorized","message":"no access"},"requestId":"rq"}""")));
        using var client = http.PowerBi();
        var exc = Assert.Throws<PowerBiApiException>(() => client.GetGroup("g"));
        Assert.Equal("no access | errorCode=Unauthorized | status=403 | requestId=rq", exc.Message);
    }

    [Fact]
    public void DataflowIdFromImport_Fallbacks()
    {
        Assert.Equal("t", PowerBiClient.DataflowIdFromImport(O("""{"dataflows":["junk",{"targetDataflowId":"t"}]}""")));
        Assert.Null(PowerBiClient.DataflowIdFromImport(O("{}")));
    }

    [Fact]
    public void ExportReportDefinition_ReturnsRdlBytes_WithoutDownloadType()
    {
        var rdl = Encoding.UTF8.GetBytes("<Report />");
        var http = new MockHttp(_ => Bytes(200, rdl));
        using var client = http.PowerBi();
        Assert.Equal(rdl, client.ExportReportDefinition("g", "r"));
        Assert.EndsWith("/groups/g/reports/r/Export", http.Requests[0].Path, StringComparison.Ordinal);
        Assert.Equal(string.Empty, http.Requests[0].Uri.Query);
    }

    [Fact]
    public void ExportReport_PassesDownloadType_AndValidatesIt()
    {
        var http = new MockHttp(_ => Bytes(200, [1, 2]));
        using var client = http.PowerBi();
        client.ExportReport("g", "r", "LiveConnect");
        Assert.Equal("LiveConnect", http.Requests[0].Query("downloadType"));
        Assert.Throws<ArgumentException>(() => client.ExportReport("g", "r", "Nope"));
    }

    [Fact]
    public void DeleteReport()
    {
        var http = new MockHttp(_ => Respond(200));
        using var client = http.PowerBi();
        client.DeleteReport("g", "r");
        Assert.Equal(HttpMethod.Delete, http.Requests[0].Method);
    }

    [Fact]
    public void ImportPaginatedReport_PollsUntilSucceeded()
    {
        var n = 0;
        var http = new MockHttp(r =>
        {
            n++;
            if (r.Method == HttpMethod.Post)
            {
                return Respond(202, O("""{"id":"imp-rdl","importState":"Publishing"}"""));
            }

            return Respond(200, n < 3
                ? O("""{"id":"imp-rdl","importState":"Publishing"}""")
                : O("""{"id":"imp-rdl","importState":"Succeeded","reports":[{"id":"r-new","reportType":"PaginatedReport"}]}"""));
        });
        using var client = http.PowerBi();
        var result = client.ImportPaginatedReport("ws-1", Encoding.UTF8.GetBytes("<Report />"), "Sales");
        Assert.Equal("Succeeded", result.Str("importState"));
        Assert.Equal("r-new", PowerBiClient.ReportIdFromImport(result));
        Assert.Equal("Sales.rdl", http.Requests[0].Query("datasetDisplayName"));
        Assert.Contains("name=\"file\"; filename=\"Sales.rdl\"", http.Requests[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public void ImportPaginatedReport_OverwriteKeepsRdlSuffix()
    {
        var http = new MockHttp(_ => Respond(202, O("""{"id":"imp"}""")));
        using var client = http.PowerBi();
        client.ImportPaginatedReport("g", [1], "Sales.RDL", "Overwrite", wait: false);
        Assert.Equal("Sales.RDL", http.Requests[0].Query("datasetDisplayName"));
        Assert.Equal("Overwrite", http.Requests[0].Query("nameConflict"));
    }

    [Fact]
    public void ImportPaginatedReport_RejectsBadNameConflictAndEmptyName()
    {
        using var client = new MockHttp(_ => Respond(500)).PowerBi();
        Assert.Throws<ArgumentException>(() => client.ImportPaginatedReport("g", [1], "Sales", "GenerateUniqueName"));
        Assert.Throws<ArgumentException>(() => client.ImportPaginatedReport("g", [1], "  "));
    }

    [Fact]
    public void ImportPbix_SkipReportAndFileName()
    {
        var http = new MockHttp(_ => Respond(202, O("""{"id":"imp"}""")));
        using var client = http.PowerBi();
        client.ImportPbix("g", [1], "Sales", "CreateOrOverwrite", skipReport: true, wait: false);
        Assert.Equal("true", http.Requests[0].Query("skipReport"));
        Assert.Contains("filename=\"Sales.pbix\"", http.Requests[0].Body, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => client.ImportPbix("g", [1], "Sales", "Nope"));
    }

    [Fact]
    public void Import_MissingIdRaises()
    {
        var http = new MockHttp(_ => Respond(202, O("{}")));
        using var client = http.PowerBi();
        Assert.Equal("Import response missing import id", Assert.Throws<PowerBiApiException>(() => client.ImportPbix("g", [1], "x")).BaseMessage);
    }

    [Fact]
    public void ReportAndDatasetIdsFromImport()
    {
        var ids = PowerBiClient.ReportAndDatasetIdsFromImport(O("""{"reports":[{"id":"r"}],"datasets":[{},{"id":"d"}]}"""));
        Assert.Equal(("r", "d"), ids);
    }

    [Fact]
    public void RefreshDataset_ParsesHeaders()
    {
        var http = new MockHttp(_ => Respond(
            202,
            null,
            ("Location", "https://api.powerbi.com/v1.0/myorg/groups/g/datasets/d/refreshes/ref-1"),
            ("x-ms-request-id", "req-1")));
        using var client = http.PowerBi();
        var start = client.RefreshDataset("g", "d");
        Assert.Equal("ref-1", start.RefreshId);
        Assert.Equal("req-1", start.RequestId);
        Assert.Equal("""{"notifyOption":"NoNotification"}""", http.Requests[0].Body);
    }

    [Fact]
    public void RefreshDataset_ErrorRaises()
    {
        var http = new MockHttp(_ => Respond(400, O("""{"error":{"code":"RefreshInProgress","message":"busy"}}""")));
        using var client = http.PowerBi();
        Assert.Equal("RefreshInProgress", Assert.Throws<PowerBiApiException>(() => client.RefreshDataset("g", "d")).ErrorCode);
    }

    [Fact]
    public void WaitForDatasetRefresh_MatchesRequestId()
    {
        var polls = new Queue<string>(
        [
            """{"value":[{"requestId":"other","status":"Completed"}]}""",
            """{"value":[{"requestId":"ref-1","status":"Unknown"}]}""",
            """{"value":[{"requestId":"ref-1","status":"Completed"}]}""",
        ]);
        var http = new MockHttp(_ => Respond(200, O(polls.Dequeue())));
        using var client = http.PowerBi();
        var seen = new List<string?>();
        var entry = client.WaitForDatasetRefresh(new DatasetRefreshStart("g", "d", null, "ref-1", null), onPoll: e => seen.Add(e?.Str("status")));
        Assert.Equal("Completed", entry.Str("status"));
        Assert.Equal([null, "Unknown"], seen);
        Assert.Equal("10", http.Requests[0].Query("$top"));
        Assert.Equal([5, 5, 5], http.Sleeps);
    }

    [Fact]
    public void WaitForDatasetRefresh_FailedUsesServiceException()
    {
        var http = new MockHttp(_ => Respond(200, new JsonObject
        {
            ["value"] = new JsonArray(new JsonObject
            {
                ["requestId"] = "req-1",
                ["status"] = "Failed",
                ["serviceExceptionJson"] = """{"errorCode":"ModelRefresh_ShortMessage","errorDescription":"Credentials missing"}""",
            }),
        }));
        using var client = http.PowerBi();
        var exc = Assert.Throws<PowerBiApiException>(() => client.WaitForDatasetRefresh(new DatasetRefreshStart("g", "d", "req-1", null, null)));
        Assert.Equal("Credentials missing | errorCode=ModelRefresh_ShortMessage | requestId=req-1", exc.Message);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("not json", null, null)]
    [InlineData("[]", null, null)]
    [InlineData("""{"errorCode":"X","errorDescription":" "}""", "X", null)]
    [InlineData("""{"errorCode":"X","errorDescription":" Broken "}""", "X", "Broken")]
    public void RefreshError_ReadsServiceException(string? raw, string? code, string? description) =>
        Assert.Equal((code, description), PowerBiClient.RefreshError(new JsonObject { ["serviceExceptionJson"] = raw }));

    [Fact]
    public void WaitForDatasetRefresh_WithoutIdsRaises()
    {
        using var client = new MockHttp(_ => Respond(500)).PowerBi();
        Assert.Throws<PowerBiApiException>(() => client.WaitForDatasetRefresh(new DatasetRefreshStart("g", "d", null, null, null)));
    }
}
