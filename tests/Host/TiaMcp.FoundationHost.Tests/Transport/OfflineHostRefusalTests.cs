using System.Text.Json;
using System.Text.Json.Nodes;
using TiaMcp.Adapters.Contracts;
using TiaMcp.FoundationHost;
using TiaMcp.McpSdk;
using Xunit;

// GitHub issue 56: a host started with --offline refuses native calls and must say so, in the reply and in the host log.
public sealed class OfflineHostRefusalTests
{
    private const string Message = "Native calls are disabled: this service was started with --offline and does not call TIA Portal. "
        + "Nothing was changed. Remove --offline from the start command, restart the service, then reconnect the client. "
        + "InitializeEnvironment cannot change this.";

    private static readonly (string Tool, string Arguments)[] Calls =
    [
        ("ListPortalProcessProjects", "{}"),
        ("GetSessionState", "{}"),
        ("ConnectPortal", "{\"processId\":4242}"),
        ("CreatePlcTagTable",
            "{\"plc\":\"PLC_1\",\"group\":\"\",\"name\":\"Tags\",\"dryRun\":false,\"confirm\":true,\"expectedProjectFile\":\"C:/Projects/Line.ap21\"}"),
    ];

    private static JsonObject Envelope(string message)
    {
        string json = message.StartsWith('{') ? message
            : message.Split('\n').Single(line => line.StartsWith("data: {", StringComparison.Ordinal))["data: ".Length..];
        return JsonNode.Parse(json)!["result"]!["structuredContent"]!.AsObject();
    }

    [Theory, InlineData("stdio"), InlineData("http")]
    public async Task Offline_host_names_the_switch_in_replies_and_log(string transport)
    {
        using var host = await WireHost.Start("21", transport, offline: true);
        var http = transport == "http" ? new WireHttp(host) : null;
        async Task<JsonObject> Call(int id, string tool, string arguments)
        {
            string line = WireRequests.Call(id, tool, arguments);
            return Envelope(http != null ? (await http.Post(line)).Body : (await host.Request(line, id))[^1]);
        }
        if (http != null) { await http.Post(WireRequests.Initialize(1, "2025-06-18"), false); await http.Post(WireRequests.Initialized); }
        else { await host.Request(WireRequests.Initialize(1, "2025-06-18"), 1); await host.Send(WireRequests.Initialized); }

        var requests = new Dictionary<string, string>();
        for (int i = 0; i < Calls.Length; i++)
        {
            var (tool, arguments) = Calls[i];
            var body = await Call(10 + i, tool, arguments);
            string reply = tool + ": " + body.ToJsonString();
            Assert.True("PRECONDITION_FAILED" == (string?)body["error"]?["code"], reply);
            Assert.True("host-offline" == (string?)body["error"]?["details"]?["condition"], reply);
            Assert.Null(body["error"]!["details"]!["reasonCategory"]);
            Assert.Equal(Message, (string?)body["error"]!["message"]);
            Assert.Equal("rejected-before-operation", (string?)body["meta"]?["outcome"]);
            Assert.Equal("not-started", (string?)body["meta"]?["execution"]);
            Assert.DoesNotContain(host.Directory.Replace("\\", "\\\\"), reply);
            requests.Add(tool, (string)body["meta"]!["requestId"]!);
        }
        // The diagnosis that stays available offline already reports the switch.
        var environment = await Call(30, "InitializeEnvironment", "{\"limit\":1}");
        Assert.True((bool?)environment["data"]?["host"]?["nativeCallsDisabledByConfiguration"], environment.ToJsonString());

        var log = Directory.GetFiles(host.Directory, "TiaMcpServer*.log", SearchOption.AllDirectories).SelectMany(path =>
        {
            using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd().Split('\n');
        }).ToArray();
        foreach (var (tool, request) in requests)
        {
            string line = Assert.Single(log, row => row.Contains("call-refused tool=\"" + tool + "\" requestId=\"" + request + "\"", StringComparison.Ordinal));
            Assert.Contains("condition=\"host-offline\"", line);
        }
    }

    // A read batch reaches its item, whose refusal becomes the batch's own error. A canonical batch needs a bound project before it
    // looks at any item, which an offline host never has, so it answers connect-portal.
    [Fact]
    public async Task Batches_on_an_offline_host_are_refused_before_operation()
    {
        using var host = await WireHost.Start("21", "stdio", offline: true);
        await host.Request(WireRequests.Initialize(1, "2025-06-18"), 1);
        await host.Send(WireRequests.Initialized);
        async Task<JsonObject> Call(int id, string tool, string arguments) => Envelope((await host.Request(WireRequests.Call(id, tool, arguments), id))[^1]);

        var batch = await Call(10, "RunReadOnlyToolBatch",
            "{\"operations\":[{\"name\":\"ListPlcBlocks\",\"arguments\":{\"softwarePath\":\"PLC_1\"}}]}");
        var item = Assert.Single(batch["data"]!["items"]!.AsArray())!["result"]!;
        foreach (var body in new[] { batch, item })
        {
            Assert.True("host-offline" == (string?)body["error"]?["details"]?["condition"], batch.ToJsonString());
            Assert.Equal(Message, (string?)body["error"]!["message"]);
            Assert.Equal("rejected-before-operation", (string?)body["meta"]?["outcome"]);
            Assert.Equal("not-started", (string?)body["meta"]?["execution"]);
        }
        var canonical = await Call(11, "ImportPlcTagTablesFromDirectory",
            new JsonObject { ["softwarePath"] = "PLC_1", ["folderPath"] = "", ["sourceDirectory"] = host.Directory }.ToJsonString());
        Assert.True("connect-portal" == (string?)canonical["error"]?["details"]?["condition"], canonical.ToJsonString());
        Assert.Equal("not-started", (string?)canonical["meta"]?["execution"]);
    }

    // The canonical batch itself, given a binding: its item is refused as offline, the batch cannot be applied, no worker starts.
    [Fact]
    public async Task A_bound_canonical_batch_reports_the_offline_item_and_starts_no_worker()
    {
        string directory = Directory.CreateTempSubdirectory("offline-batch-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "Tags.xml"), "<Document><Engineering version=\"V21\" /><SW.Tags.PlcTagTable ID=\"0\">"
                + "<AttributeList><Name>Tags</Name></AttributeList></SW.Tags.PlcTagTable></Document>");
            using var client = new WorkerClient("21", Path.Combine(directory, "absent-worker.exe"), "", false) { Bundled = false };
            var roster = LegacyHostToolRegistry.Create(client, "21", false).ToDictionary(tool => tool.ProtocolTool.Name, StringComparer.Ordinal);
            const string name = "ImportPlcTagTablesFromDirectory";
            var binding = new JsonObject { ["projectPath"] = "C:/Projects/Line.ap21", ["processId"] = 1 };
            var batch = new CanonicalBatchTools.BatchTool(roster[name].ProtocolTool, roster, "21", () => (JsonObject)binding.DeepClone());
            var arguments = new JsonObject { ["softwarePath"] = "PLC_1", ["folderPath"] = "", ["dir"] = directory };
            var reply = await batch.InvokeAsync(new(SdkRequests.NewDetached(), SdkRequests.JsonRpc("tools/call"), new() { Name = name,
                Arguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(arguments.ToJsonString()) }));
            var body = reply.Structured()!;
            var item = Assert.Single(body["data"]!["items"]!.AsArray())!;
            Assert.True("host-offline" == (string?)item["preview"]?["error"]?["details"]?["condition"], body.ToJsonString());
            Assert.Equal("preview-failed", (string?)item["status"]);
            Assert.False((bool?)body["data"]!["canApply"]);
            Assert.Equal("batch-preview", (string?)body["error"]?["details"]?["condition"]);
            Assert.Equal("not-started", (string?)body["meta"]?["execution"]);
            Assert.Null(client.OperatorSnapshot()["pid"]);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Theory, InlineData("ReadPortalProcessProjects"), InlineData("ReadState"), InlineData("Attach")]
    public async Task Offline_client_refuses_before_any_worker_start(string operation)
    {
        using var client = new WorkerClient("21", Path.Combine(Path.GetTempPath(), "absent-worker.exe"), "", false);
        var arguments = operation == "Attach" ? new JsonObject { ["processId"] = Environment.ProcessId } : new JsonObject();
        var error = await Assert.ThrowsAsync<AdapterPreconditionException>(() => client.Call(operation, arguments, CancellationToken.None));
        Assert.Equal("host-offline", error.Condition);
        Assert.Equal(Message, error.Message);
        Assert.False(error.IsArgument);
        Assert.Equal(false, error.Data["foundationRequestSent"]);
        Assert.Null(client.OperatorSnapshot()["pid"]);
    }

    // A normal host with a broken environment keeps the environment category and its text.
    [Fact]
    public async Task A_normal_host_keeps_the_environment_refusal()
    {
        using var client = new WorkerClient("21", Environment.ProcessPath!, Path.Combine(Path.GetTempPath(), "absent-api"), true) { Bundled = false };
        var error = await Assert.ThrowsAsync<AdapterPreconditionException>(() => client.Call("ReadState", new JsonObject(), CancellationToken.None));
        var body = FoundationV4Result.Failure("21", "GetSessionState", "fixture", false, false, null, error).Structured()!;
        Assert.Equal("before-operation", (string?)body["error"]?["details"]?["condition"]);
        Assert.Equal("environment", (string?)body["error"]?["details"]?["reasonCategory"]);
        Assert.DoesNotContain("--offline", (string?)body["error"]?["message"]);
    }
}
