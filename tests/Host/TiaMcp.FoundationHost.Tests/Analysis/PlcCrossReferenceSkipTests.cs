using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using TiaMcp.Adapters;
using TiaMcp.Adapters.Contracts;
using TiaMcp.Core.Protocol.V4;
using TiaMcp.FoundationHost;
using TiaMcp.Logic.ModelContextProtocol;
using Xunit;

// Issue #48: one block that cannot be exported must not hide the blocks after it from the read-only analysis.
public sealed class PlcCrossReferenceSkipTests
{
    private const string Software = "devices/Station/PLC";
    private const string ProjectFile = "C:/Fixture.ap21";
    private const string Secret = "native text with project data";

    // The names are what the shared classifiers read; the tests have no Siemens reference.
    private sealed class EngineeringTargetInvocationException() : Exception(Secret);
    private sealed class EngineeringObjectDisposedException() : Exception(Secret);
    private sealed class NonRecoverableException() : Exception(Secret);
    private sealed class RemotingException() : Exception(Secret);
    private sealed class CommunicationObjectFaultedException() : Exception(Secret);
    private sealed class CommunicationObjectAbortedException() : Exception(Secret);
    private sealed class EngineeringUserAbortException() : Exception(Secret);

    private static JsonObject Arguments() => new() {
        ["softwarePath"] = Software, ["groupPath"] = "", ["recursive"] = true, ["maxBlocks"] = 16 };

    private static PlcBatchExportSource Block(string path, string calls = "", Exception? failure = null, bool consistent = true, bool isProtected = false)
        => new() { Path = path, Consistent = consistent, KnowHowProtected = isProtected,
            Capability = isProtected ? new PlcBlockXmlCapability { Content = "interface-only", Warnings = ["protected"] } : new PlcBlockXmlCapability(),
            Export = file => {
                if (failure != null) throw failure;
                File.WriteAllText(file.FullName, "<Document><SW.Blocks.FC ID=\"0\"><AttributeList><Name>" + path + "</Name></AttributeList><ObjectList>"
                    + "<SW.Blocks.CompileUnit ID=\"1\">" + (calls == "" ? "" : "<CallInfo Name=\"" + calls + "\" BlockType=\"FC\"/>")
                    + "</SW.Blocks.CompileUnit></ObjectList></SW.Blocks.FC></Document>");
            } };

    private static string?[] Statuses(JsonObject report) => report["exports"]!.AsArray().Select(item => (string?)item!["Status"]).ToArray();
    private static string?[] Reasons(JsonObject report)
        => report["exports"]!.AsArray().Select(item => (string?)item!["Evidence"]?["reason"]).ToArray();

    [Fact]
    public async Task Blocks_after_a_refused_or_inconsistent_block_are_analysed_and_each_skip_has_a_reason()
    {
        using var worker = new PolicyWorker(Block("A_Refused", failure: new EngineeringTargetInvocationException()), Block("B_Caller", "Z_Callee"),
            Block("C_Protected", failure: new EngineeringTargetInvocationException(), isProtected: true), Block("D_Inconsistent", consistent: false),
            Block("E_ProtectedInterface", isProtected: true), Block("Z_Callee"));
        var report = await PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None);

        Assert.Equal(new[] { "failed", "exported", "failed", "inconsistent", "exported", "exported" }, Statuses(report));
        Assert.Equal(new[] { "export-refused", null, "know-how-protected", "inconsistent", null, null }, Reasons(report));
        Assert.Equal("EngineeringTargetInvocationException", (string?)report["exports"]![0]!["Evidence"]!["exceptionType"]);
        Assert.Equal("interface-only", (string?)report["exports"]![4]!["XmlContent"]);
        Assert.DoesNotContain(Secret, report.ToJsonString());
        Assert.Equal(3, (int)report["exportedBlocks"]!);
        var rows = report["analysis"]!["rows"]!.AsArray();
        Assert.Equal(new[] { "B_Caller", "E_ProtectedInterface", "Z_Callee" }, rows.Select(row => (string?)row!["name"]).Order(StringComparer.Ordinal));
        Assert.Single(rows.Single(row => (string?)row!["name"] == "Z_Callee")!["callers"]!.AsArray());

        // Nothing in the reply may read as a complete result.
        foreach (string flag in new[] { "exportComplete", "coverageComplete", "dataComplete", "safeToDelete" }) Assert.False((bool)report[flag]!);
        Assert.Contains("Covers 3 exported blocks", (string)report["scope"]!);
        Assert.Contains("Skipped 3 of 6 blocks (export-refused 1, know-how-protected 1, inconsistent 1)", (string)report["scope"]!);
        Assert.Contains("1 exported blocks are interface-only", (string)report["scope"]!);
        var envelope = PlcCrossReferenceAnalysis.Result("21", "skip", report);
        Assert.False(envelope.Ok);
        Assert.Equal(Outcome.Partial, envelope.Meta.Outcome);
        Assert.Equal(Completeness.Partial, envelope.Meta.Completeness);
        var details = Assert.IsType<PartialFailureDetails>(envelope.Error!.Details);
        Assert.Equal((3, 2, 1), (details.Succeeded, details.Failed, details.NotExecuted));
        Assert.Contains(envelope.Meta.Warnings, warning => warning.Message.Contains("Skipped 3 of 6 blocks"));
    }

    [Fact]
    public async Task No_exportable_block_is_a_read_failure()
    {
        using var worker = new PolicyWorker(Block("A", failure: new EngineeringTargetInvocationException()), Block("B", consistent: false),
            Block("C", failure: new IOException(Secret)));
        var report = await PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None);
        Assert.Equal(new[] { "export-refused", "inconsistent", "export-refused" }, Reasons(report));
        Assert.False((bool)report["analysisQueried"]!);
        Assert.Equal(Outcome.ReadFailed, PlcCrossReferenceAnalysis.Result("21", "none", report).Meta.Outcome);
    }

    public static TheoryData<Exception, string> Stops => new() {
        { new NonRecoverableException(), "connection-or-project-lost" },
        { new RemotingException(), "connection-or-project-lost" },
        { new CommunicationObjectFaultedException(), "connection-or-project-lost" },
        { new CommunicationObjectAbortedException(), "connection-or-project-lost" },
        { new ObjectDisposedException(Secret), "connection-or-project-lost" },
        { new COMException(Secret, new NonRecoverableException()), "connection-or-project-lost" },
        { new OperationCanceledException(Secret), "interrupted" },
        { new COMException(Secret, new OperationCanceledException(Secret)), "interrupted" },
        { new TimeoutException(Secret, new EngineeringObjectDisposedException()), "interrupted" },
        { new COMException(Secret, new EngineeringUserAbortException()), "interrupted" },
        { new System.Net.Sockets.SocketException(), "interrupted" },
        { new EndOfStreamException(Secret), "interrupted" },
        { new EngineeringUserAbortException(), "interrupted" },
        { new TimeoutException(Secret), "interrupted" },
        { new AdapterPreconditionException(Secret, "offline-state", false), "offline-not-confirmed" },
        { AdapterPreconditionException.ExportFolderNotWritable("C:/exports"), "output-not-writable" }
    };

    [Theory, MemberData(nameof(Stops))]
    public async Task A_failure_that_is_not_about_one_block_ends_the_export_and_is_not_reported_as_a_refused_block(Exception failure, string reason)
    {
        int later = 0;
        var last = Block("D");
        last.Export = _ => later++;
        // Also for a protected block: the reason names the session failure, not the protection.
        using var worker = new PolicyWorker(Block("A"), Block("B", failure: failure, isProtected: true), Block("C", consistent: false), last);
        var report = await PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None);
        Assert.Equal(0, later);
        // The two checks are the ones before each attempted block; no error in this list is worth a probe.
        Assert.Equal((2, 0), (worker.OfflineChecks, worker.PathReads));
        Assert.Equal(new[] { "exported", "failed", "inconsistent", "not-attempted" }, Statuses(report));
        Assert.Equal(new[] { null, reason, "inconsistent", "not-attempted" }, Reasons(report));
        Assert.False((bool)report["exportComplete"]!);
        Assert.DoesNotContain(Secret, report.ToJsonString());
    }

    public static TheoryData<string, string, bool, bool> Probes()
    {
        var data = new TheoryData<string, string, bool, bool>();
        foreach (string error in new[] { "com", "wrapped-com", "disposed", "wrapped-disposed" })
        foreach (string session in new[] { "same", "path-fails", "other-project", "online", "offline-check-lost" })
        foreach (bool isProtected in new[] { false, true })
        foreach (bool last in new[] { false, true })
            data.Add(error, session, isProtected, last);
        return data;
    }

    [Theory, MemberData(nameof(Probes))]
    public async Task A_COM_or_disposed_error_of_one_block_ends_the_export_only_when_the_session_probe_fails(string error, string session,
        bool isProtected, bool last)
    {
        Exception failure = error.EndsWith("com", StringComparison.Ordinal) ? new COMException(Secret) : new EngineeringObjectDisposedException();
        if (error.StartsWith("wrapped", StringComparison.Ordinal)) failure = new System.Reflection.TargetInvocationException(Secret, failure);
        bool failed = false;
        var bad = Block("B", isProtected: isProtected);
        bad.Export = _ => { failed = true; throw failure; };
        var blocks = last ? new[] { Block("A"), bad } : new[] { Block("A"), bad, Block("C") };
        using var worker = new PolicyWorker(blocks) {
            Offline = () => {
                if (failed && session == "online") PlcOfflinePolicy.RequireStates(new[] { "Online" }, true, "selected PLC");
                if (failed && session == "offline-check-lost") throw new EngineeringObjectDisposedException();
            },
            Project = () => session switch {
                "path-fails" => throw new EngineeringObjectDisposedException(), "other-project" => "C:/Other.ap21", _ => ProjectFile } };
        var report = await PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None);

        bool alive = session == "same";
        string reason = alive ? isProtected ? "know-how-protected" : "export-refused"
            : session == "online" ? "offline-not-confirmed" : "connection-or-project-lost";
        var expected = new List<string?> { null, reason };
        if (!last) expected.Add(alive ? null : "not-attempted");
        Assert.Equal(expected, Reasons(report));
        Assert.Equal("exported", Statuses(report)[0]);
        Assert.Equal(failure.GetBaseException().GetType().Name, (string?)report["exports"]![1]!["Evidence"]!["exceptionType"]);
        // One probe: one more offline check, and one path read unless that check already failed.
        Assert.Equal((alive && !last ? 4 : 3, session is "online" or "offline-check-lost" ? 0 : 1), (worker.OfflineChecks, worker.PathReads));
        Assert.DoesNotContain(Secret, report.ToJsonString());
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_failed_offline_check_is_never_a_refused_block(bool insideExport)
    {
        int checks = 0;
        var second = Block("B");
        if (insideExport) second.Export = _ => { second.OfflineCheckRunning = true; throw new COMException(Secret); };
        using var worker = new PolicyWorker(Block("A"), second, Block("C")) {
            Offline = () => { if (++checks == 2 && !insideExport) throw new COMException(Secret); } };
        var report = await PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None);
        Assert.Equal(new[] { null, "connection-or-project-lost", "not-attempted" }, Reasons(report));
        Assert.Equal((2, 0), (worker.OfflineChecks, worker.PathReads));
    }

    [Fact]
    public async Task A_block_that_turns_inconsistent_after_the_inventory_is_reported_as_inconsistent()
    {
        using var worker = new PolicyWorker(Block("A", failure: new PlcBlockInconsistentException()), Block("B"));
        var report = await PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None);
        Assert.Equal(new[] { "inconsistent", "exported" }, Statuses(report));
        Assert.Equal(new[] { "inconsistent", null }, Reasons(report));
    }

    [Fact]
    public async Task A_skipped_block_leaves_no_staged_file_for_a_later_analysis_of_the_directory()
    {
        var bad = Block("A");
        var write = bad.Export;
        bad.Export = file => { write(file); throw new EngineeringTargetInvocationException(); };
        using var worker = new PolicyWorker(bad, Block("B"));
        var report = await PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None);
        string directory = (string)report["exportDirectory"]!;
        Assert.Empty(Directory.GetDirectories(directory));
        Assert.Single(Directory.GetFiles(directory));
        var evidence = report["exports"]![0]!["Evidence"]!.AsObject();
        Assert.Equal(new[] { "exceptionType", "exportPhase", "outputFile", "reason" }, evidence.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        var later = PlcOfflineReferences.Analyze(directory, "blocks", "", 10, 0, 500);
        Assert.Equal("B", (string?)Assert.Single(later["rows"]!.AsArray())!["name"]);
    }

    [Fact]
    public void Staging_is_removed_only_inside_the_analysis_directory_and_kept_for_user_exports()
    {
        string root = Directory.CreateTempSubdirectory("xref-staging-").FullName;
        try
        {
            string output = Directory.CreateDirectory(Path.Combine(root, "out")).FullName;
            string foreign = Directory.CreateDirectory(Path.Combine(root, ".tia-export-foreign")).FullName;
            string named = Directory.CreateDirectory(Path.Combine(output, "user-folder")).FullName;
            foreach (string folder in new[] { foreign, named }) File.WriteAllText(Path.Combine(folder, "export.xml"), "keep");
            PlcBatchExportItem Export(bool skip, Func<FileInfo, Action<FileInfo>, string?>? publish)
            {
                PlcBatchExportResult Run(bool dry, string hash) => PlcBatchExportPolicy.Run("blocks", ProjectFile, Software, "", true, output, 16, dry,
                    hash, new[] { Block("A", failure: new IOException(Secret)) }, () => { }, publish, skipUnavailable: skip);
                return Assert.Single(Run(false, Run(true, "").InventoryHash).Items);
            }
            foreach (string folder in new[] { foreign, named })
            {
                var item = Export(true, (_, _) => throw new IOException(Secret) { Data = { ["recoveryDirectory"] = folder } });
                Assert.True(File.Exists(Path.Combine(folder, "export.xml")));
                Assert.Equal(folder, item.Evidence["recoveryDirectory"]);
            }
            var kept = Export(false, null);
            Assert.True(Directory.Exists(kept.Evidence["recoveryDirectory"]));
            Assert.Contains("stagedFile", kept.Evidence.Keys);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task An_offline_check_that_fails_between_two_blocks_ends_the_export()
    {
        int checks = 0;
        using var worker = new PolicyWorker(Block("A"), Block("B"), Block("C")) {
            Offline = () => { if (++checks == 2) throw new NotSupportedException(Secret); } };
        var report = await PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None);
        Assert.Equal(new[] { null, "offline-not-confirmed", "not-attempted" }, Reasons(report));
    }

    [Fact]
    public async Task An_online_PLC_is_refused_before_the_first_export_even_after_an_inconsistent_block()
    {
        using var worker = new PolicyWorker(Block("A", consistent: false), Block("B")) {
            Offline = () => PlcOfflinePolicy.RequireStates(new[] { "Online" }, true, "selected PLC") };
        await Assert.ThrowsAsync<AdapterPreconditionException>(() => PlcCrossReferenceAnalysis.Run(worker, Arguments(), CancellationToken.None));
    }

    [Fact]
    public async Task Cancellation_after_the_preview_starts_no_export()
    {
        using var cancel = new CancellationTokenSource();
        using var worker = new PolicyWorker(Block("A")) { AfterCall = cancel.Cancel };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PlcCrossReferenceAnalysis.Run(worker, Arguments(), cancel.Token));
        Assert.Equal(1, worker.Calls);
    }

    [Fact]
    public void Default_export_keeps_its_refusal_stop_and_hash()
    {
        string root = Directory.CreateTempSubdirectory("xref-skip-").FullName;
        try
        {
            PlcBatchExportResult Run(bool dry, string hash, bool skip, params PlcBatchExportSource[] sources)
                => PlcBatchExportPolicy.Run("blocks", ProjectFile, Software, "", true, root, 16, dry, hash, sources, () => { }, skipUnavailable: skip);
            var blocks = new[] { Block("A", failure: new IOException(Secret)), Block("B") };
            var preview = Run(true, "", false, blocks);
            string expected = PlcBatchExportPolicy.Hash("blocks\n" + ProjectFile + "\n" + Software + "\n\nTrue\n"
                + string.Join("\n", preview.Items.Select(item => item.ObjectPath + "\tplanned\tnative-xml\t" + item.OutputFile)) + "\nstripVolatile:False");
            Assert.Equal(expected, preview.InventoryHash);
            var skipping = Run(true, "", true, blocks);
            Assert.NotEqual(expected, skipping.InventoryHash);
            Assert.Throws<AdapterPreconditionException>(() => Run(false, skipping.InventoryHash, false, blocks));
            var stopped = Run(false, expected, false, blocks);
            Assert.Equal(new[] { "failed", "not-attempted" }, stopped.Items.Select(item => item.Status));
            Assert.All(stopped.Items, item => Assert.DoesNotContain(item.Evidence.Keys, key => key is "reason" or "exceptionType"));
            Assert.Throws<AdapterPreconditionException>(() => Run(true, "", false, Block("C", consistent: false)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("exported", "", "exported", "", true)]
    [InlineData("failed", "export-refused", "exported", "", true)]
    [InlineData("failed", "", "exported", "", false)]
    [InlineData("failed", "made-up", "exported", "", false)]
    [InlineData("failed", "connection-or-project-lost", "exported", "", false)]
    [InlineData("failed", "connection-or-project-lost", "failed", "export-refused", false)]
    [InlineData("failed", "connection-or-project-lost", "not-attempted", "not-attempted", true)]
    [InlineData("failed", "export-refused", "not-attempted", "not-attempted", false)]
    [InlineData("inconsistent", "", "exported", "", false)]
    public void Host_accepts_only_a_skip_with_a_known_reason_and_only_for_the_analysis(string first, string firstReason, string second,
        string secondReason, bool valid)
    {
        JsonObject Item(string path, string status, string reason) => new() { ["ObjectPath"] = path, ["OutputFile"] = "C:/x/" + path + ".xml",
            ["Status"] = status, ["XmlContent"] = "native-xml", ["Warnings"] = new JsonArray(),
            ["Evidence"] = reason == "" ? new JsonObject() : new JsonObject { ["reason"] = reason } };
        var reply = new JsonObject { ["Executed"] = true, ["ProjectFile"] = ProjectFile, ["SoftwarePath"] = Software, ["GroupPath"] = "",
            ["Recursive"] = true, ["InventoryHash"] = new string('a', 64), ["InventoryComplete"] = true, ["OutcomeUnknown"] = false,
            ["Items"] = new JsonArray(Item("A", first, firstReason), Item("B", second, secondReason)) };
        var refusal = Record.Exception(() => BatchExportContract.Validate(reply, false, true));
        if (valid) Assert.Null(refusal); else Assert.IsType<InvalidDataException>(refusal);
        // An export that a user starts never carries a reason, so the host still refuses it there.
        if (firstReason != "") Assert.Throws<InvalidDataException>(() => BatchExportContract.Validate(reply, false));
    }

    [Theory, MemberData(nameof(B3HostPortsTests.Releases), MemberType = typeof(B3HostPortsTests))]
    public async Task Only_the_analysis_can_ask_the_worker_to_skip(string release)
    {
        using var fixture = new BatchSoftwarePathTests.Fixture(release);
        var body = await fixture.Invoke("AnalyzePlcCrossReferences", new JsonObject { ["softwarePath"] = "Station" });
        Assert.True((bool?)body["ok"], body.ToJsonString());
        var exports = fixture.Calls.Where(call => (string?)call["method"] == "adapter.ExportBlocks").ToArray();
        Assert.Equal(2, exports.Length);
        Assert.All(exports, call => Assert.True((bool?)call["arguments"]?["skipUnavailable"]));
        int before = fixture.Calls.Length;

        foreach (string operation in new[] { "ExportBlocks", "ExportTypes", "ExportTagTables" })
        {
            var forged = fixture.Export(Software);
            forged["skipUnavailable"] = true;
            var refusal = await Assert.ThrowsAsync<ArgumentException>(() => fixture.Worker.Call(operation, forged, CancellationToken.None));
            Assert.Equal("arguments", refusal.ParamName);
            Assert.Contains("skipUnavailable is reserved", refusal.Message);
        }
        foreach (string name in new[] { "ExportPlcBlocks", "ExportPlcTypes", "ExportPlcTagTables", "AnalyzePlcCrossReferences" })
        {
            var tool = name == "AnalyzePlcCrossReferences" ? PlcCrossReferenceAnalysis.Create(fixture.Worker, release)
                : FoundationTools.Create(fixture.Worker, release).Single(candidate => candidate.ProtocolTool.Name == name);
            Assert.False(tool.ProtocolTool.InputSchema.GetProperty("properties").TryGetProperty("skipUnavailable", out _));
            var arguments = fixture.Export(Software);
            if (name == "AnalyzePlcCrossReferences") arguments.Remove("exportPath");
            arguments["skipUnavailable"] = true;
            var refused = await fixture.Invoke(name, arguments);
            Assert.Equal("INVALID_ARGUMENT", (string?)refused["error"]?["code"]);
            Assert.Equal("not-started", (string?)refused["meta"]?["execution"]);
            Assert.Contains("skipUnavailable", refused["error"]!.ToJsonString());
        }
        Assert.Equal(before, fixture.Calls.Length);
    }

    // The real batch policy and the real host contract; only the native callback of each block is a stand-in.
    private sealed class PolicyWorker(params PlcBatchExportSource[] blocks) : IFoundationWorker
    {
        internal int Calls;
        internal int OfflineChecks, PathReads;
        internal Action Offline = () => { };
        internal Func<string> Project = () => ProjectFile;
        internal Action? AfterCall;
        private string? directory;

        public Task<JsonNode?> Call(string operation, JsonObject arguments, CancellationToken token)
        {
            Calls++;
            Assert.Equal("ExportBlocks", operation);
            directory = (string)arguments["exportPath"]!;
            var result = PlcBatchExportPolicy.Run("blocks", ProjectFile, Software, "", true, directory, 16, (bool)arguments["dryRun"]!,
                (string)arguments["expectedInventoryHash"]!, blocks, () => { OfflineChecks++; Offline(); },
                skipUnavailable: (bool?)arguments["skipUnavailable"] == true,
                projectPath: () => { PathReads++; return Project(); });
            var payload = JsonSerializer.SerializeToNode(result);
            WorkerProtocol.ValidateExchangeResult(operation, arguments, payload);
            AfterCall?.Invoke();
            return Task.FromResult(payload);
        }
        public void Dispose() { if (directory != null) Directory.Delete(directory, true); }
    }
}
