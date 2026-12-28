using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AnalysisServices.Tabular;

// Usage: xmla-spike <endpoint>   (e.g. http://127.0.0.1:5080, a running textile)
// Creates a workspace and a semantic model with one role over REST, then lists / adds / removes a role
// member through TOM over {endpoint}/xmla/{workspaceId}. Exit 0 only when every step round-trips.
var endpoint = (args.Length > 0 ? args[0] : "http://127.0.0.1:5080").TrimEnd('/');
const string ModelName = "SpikeModel";
const string Member = "spike@example.com";

using var http = new HttpClient { BaseAddress = new Uri(endpoint + "/") };
http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "xmla-spike");

var workspaceId = Post("v1/workspaces", new JsonObject
{
    ["displayName"] = $"xmla-spike-{Guid.NewGuid():N}"[..20],
    ["capacityId"] = Guid.NewGuid().ToString(),
});
Post($"v1/workspaces/{workspaceId}/items", new JsonObject
{
    ["displayName"] = ModelName,
    ["type"] = "SemanticModel",
    ["definition"] = new JsonObject
    {
        ["parts"] = new JsonArray(
            Part("definition.pbism", "{}"),
            Part("definition/model.tmdl", "model Model\n\nrole Readers\n\tmodelPermission: read\n")),
    },
});

var dataSource = $"{endpoint}/xmla/{workspaceId}";
Console.WriteLine($"data source: {dataSource}");

using (var server = Connect())
{
    var role = server.Databases.FindByName(ModelName).Model.Roles["Readers"];
    Console.WriteLine($"roles: {string.Join(", ", server.Databases.FindByName(ModelName).Model.Roles.Select(r => r.Name))}");
    role.Members.Add(new ExternalModelRoleMember
    {
        MemberName = Member,
        IdentityProvider = "AzureAD",
        MemberType = RoleMemberType.User,
    });
    server.Databases.FindByName(ModelName).Model.SaveChanges();
}

using (var server = Connect())
{
    var role = server.Databases.FindByName(ModelName).Model.Roles["Readers"];
    var members = role.Members.Select(m => m.MemberName).ToList();
    Console.WriteLine($"members after add: {string.Join(", ", members)}");
    if (!members.Contains(Member))
    {
        Console.Error.WriteLine("FAIL: added member not found");
        return 1;
    }

    role.Members.Remove(role.Members.Single(m => m.MemberName == Member));
    server.Databases.FindByName(ModelName).Model.SaveChanges();
}

using (var server = Connect())
{
    var count = server.Databases.FindByName(ModelName).Model.Roles["Readers"].Members.Count;
    Console.WriteLine($"members after remove: {count}");
    if (count != 0)
    {
        Console.Error.WriteLine("FAIL: member not removed");
        return 1;
    }
}

Console.WriteLine("OK");
return 0;

Server Connect()
{
    var server = new Server();
    server.Connect($"Data Source={dataSource};Initial Catalog={ModelName};Connect Timeout=15");
    return server;
}

string Post(string path, JsonObject body)
{
    using var response = http.PostAsync(path, new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
    var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    if (!response.IsSuccessStatusCode)
    {
        throw new InvalidOperationException($"POST {path}: {(int)response.StatusCode} {text}");
    }

    if ((int)response.StatusCode == 202)
    {
        // Long-running create: poll the operation (bounded), then read its result.
        var location = response.Headers.Location!;
        for (var i = 0; i < 30; i++)
        {
            Thread.Sleep(TimeSpan.FromSeconds(1));
            var state = JsonNode.Parse(http.GetStringAsync(location).GetAwaiter().GetResult())!;
            var status = state["status"]?.GetValue<string>();
            if (status == "Succeeded")
            {
                return JsonNode.Parse(http.GetStringAsync($"{location}/result").GetAwaiter().GetResult())!["id"]!.GetValue<string>();
            }

            if (status is "Failed" or "Canceled")
            {
                throw new InvalidOperationException($"POST {path}: operation {status}: {state.ToJsonString()}");
            }
        }

        throw new TimeoutException($"POST {path}: operation did not finish");
    }

    return JsonNode.Parse(text)!["id"]!.GetValue<string>();
}

static JsonObject Part(string path, string text) => new()
{
    ["path"] = path,
    ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)),
    ["payloadType"] = "InlineBase64",
};
