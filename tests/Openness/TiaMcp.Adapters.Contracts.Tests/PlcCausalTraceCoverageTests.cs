using System.Xml.Linq;
using TiaMcp.Adapters.Contracts;
using Xunit;

public sealed class PlcCausalTraceCoverageTests
{
    private const string Sources = "be set by HMI, an instruction's output, a write to the whole structure that contains the tag, "
        + "an access by absolute address, the instance data of a call, an indirect/optimized access this parser does not resolve, "
        + "or the name differs from the project symbol.";
    private const string Scanned = " Scanned: the PLC's own program blocks, not blocks in software units or system blocks.";
    private const string Recognised = "the trace recognises only coils (=, S, R) and simple ':=' assignments.";
    private const string Written = "'Motor' is written at 2 site(s). 3 distinct gating condition operand(s) found. "
        + "Live-read those with GetPlcLiveValuesS7 to see which is currently driving the value. There may be other write sites: ";
    private const string WrittenScope = " were scanned, not blocks in software units or system blocks.";

    private readonly List<object?> warnings = new();
    private PlcCausalTraceCoverage Scan(int blocks, string scope = "") => new(scope, blocks, warnings);

    private static PlcCausalTraceCoverage Read(PlcCausalTraceCoverage coverage, int blocks)
    {
        for (int i = 0; i < blocks; i++) coverage.Analyzed("FC_" + i, 1, Array.Empty<string>());
        return coverage;
    }

    [Fact]
    public void A_complete_scan_without_any_use_keeps_its_conclusion_and_names_the_scope()
    {
        var coverage = Read(Scan(2), 2);
        Assert.True(coverage.Complete);
        Assert.Equal(2, coverage.AnalyzedBlocks);
        Assert.Empty(warnings);
        Assert.Equal("No block writes 'Motor'. It may " + Sources + Scanned, coverage.Summary("Motor", 0, 0, 0));
        Assert.Equal("No block writes 'Motor' within blockScope 'FC|Main'. It may " + Sources + Scanned,
            Read(Scan(2, "FC|Main"), 2).Summary("Motor", 0, 0, 0));
    }

    [Fact]
    public void Networks_that_use_the_tag_leave_a_missing_write_open()
    {
        var coverage = Read(Scan(2), 2);
        Assert.Equal("No write to 'Motor' was recognised, but 2 network(s) use the tag (see readSites) and may still write it: " + Recognised + Scanned,
            coverage.Summary("Motor", 0, 2, 0));
        Assert.True(coverage.Complete);
        Assert.Equal("No write to 'Motor' was recognised within blockScope '^F', but 1 network(s) use the tag (see readSites) and may still write it: "
            + Recognised + Scanned, Read(Scan(2, "^F"), 2).Summary("Motor", 0, 1, 0));
        Assert.Equal("INCONCLUSIVE: no write to 'Motor' was recognised, but 1 of 3 code block(s) were not (fully) analysed (see warnings). "
            + "2 network(s) use the tag (see readSites) and may still write it: " + Recognised + Scanned, Read(Scan(3), 2).Summary("Motor", 0, 2, 0));
    }

    [Fact]
    public void Found_writes_name_what_may_hide_other_write_sites()
    {
        Assert.Equal(Written + "only the PLC's own program blocks" + WrittenScope, Read(Scan(2), 2).Summary("Motor", 2, 0, 3));
        Assert.Equal(Written + "4 more network(s) use the tag (see readSites); 1 of 3 code block(s) matching blockScope '^F' were not (fully) analysed "
            + "(see warnings); only the PLC's own program blocks matching blockScope '^F'" + WrittenScope,
            Read(Scan(3, "^F"), 2).Summary("Motor", 2, 4, 3));
    }

    [Fact]
    public void A_skipped_or_failed_block_makes_a_missing_write_inconclusive()
    {
        var coverage = Read(Scan(3), 2);
        Assert.False(coverage.Complete);
        Assert.Equal("INCONCLUSIVE: no write to 'Motor' was found, but 1 of 3 code block(s) were not (fully) analysed, "
            + "so a write there cannot be excluded (see warnings). It may also " + Sources + Scanned, coverage.Summary("Motor", 0, 0, 0));
    }

    [Theory]
    [InlineData(true, "Not analysed 'FB_Safe': the block is know-how protected and its export holds only the interface.")]
    [InlineData(false, "Not analysed 'FB_Safe': V14 SP1 exports only the interface of an SCL block.")]
    public void An_interface_only_block_is_not_counted_as_analysed(bool knowHowProtected, string warning)
    {
        var coverage = Read(Scan(2), 1);
        coverage.InterfaceOnly("FB_Safe", knowHowProtected);
        Assert.Equal(1, coverage.AnalyzedBlocks);
        Assert.False(coverage.Complete);
        Assert.Equal(warning, Assert.Single(warnings));
        Assert.StartsWith("INCONCLUSIVE: no write to 'Motor' was found, but 1 of 2 code block(s) ", coverage.Summary("Motor", 0, 0, 0));
    }

    [Fact]
    public void A_block_whose_export_holds_no_network_is_not_counted_as_analysed()
    {
        var coverage = Read(Scan(2), 1);
        coverage.Analyzed("FB_ProDiag", 0, Array.Empty<string>());
        Assert.Equal(1, coverage.AnalyzedBlocks);
        Assert.False(coverage.Complete);
        Assert.Equal("Not analysed 'FB_ProDiag': the export holds no network.", Assert.Single(warnings));
    }

    [Fact]
    public void Unread_networks_are_counted_by_reason_for_each_block()
    {
        var coverage = Read(Scan(2), 1);
        coverage.Analyzed("FB_Mixed", 5, new[] { "STL", "GRAPH", "STL", "SCL without source" });
        Assert.Equal(2, coverage.AnalyzedBlocks);
        Assert.False(coverage.Complete);
        Assert.Equal("Partly analysed 'FB_Mixed': 4 network(s) not read (STL: 2, GRAPH: 1, SCL without source: 1). "
            + "The trace reads only SCL, LAD and FBD networks whose source is exported.", Assert.Single(warnings));
    }

    [Fact]
    public void Each_incomplete_block_is_counted_once_when_reasons_combine()
    {
        var coverage = Read(Scan(6, "^F"), 3);
        coverage.InterfaceOnly("FB_Safe", true);
        coverage.Analyzed("FB_Stl", 3, new[] { "STL", "STL" });
        Assert.Equal(4, coverage.AnalyzedBlocks);
        Assert.Equal(2, warnings.Count);
        Assert.Equal("INCONCLUSIVE: no write to 'Motor' was found, but 3 of 6 code block(s) matching blockScope '^F' were not (fully) analysed, "
            + "so a write there cannot be excluded (see warnings). It may also " + Sources + Scanned, coverage.Summary("Motor", 0, 0, 0));
    }

    [Theory]
    [InlineData("Typo", "INCONCLUSIVE: none of the PLC's own program blocks matches blockScope 'Typo'; no trace was performed. "
        + "Check blockScope, a regular expression for block names. Blocks in software units and system blocks are not scanned.")]
    [InlineData("", "INCONCLUSIVE: no code block was found among the PLC's own program blocks; no trace was performed. "
        + "Blocks in software units and system blocks are not scanned.")]
    [InlineData(null, "INCONCLUSIVE: no code block was found among the PLC's own program blocks; no trace was performed. "
        + "Blocks in software units and system blocks are not scanned.")]
    public void A_scan_without_code_blocks_is_inconclusive(string? scope, string expected)
    {
        var coverage = new PlcCausalTraceCoverage(scope, 0, warnings);
        Assert.False(coverage.Complete);
        Assert.Equal(expected, coverage.Summary("Motor", 0, 0, 0));
    }

    [Fact]
    public void A_scan_that_read_no_block_is_inconclusive()
    {
        Assert.Equal("INCONCLUSIVE: none of 2 code block(s) could be exported/parsed (see warnings); no trace was performed.",
            Scan(2).Summary("Motor", 0, 0, 0));
        Assert.Equal("INCONCLUSIVE: none of 2 code block(s) matching blockScope 'FB' could be exported/parsed (see warnings); no trace was performed.",
            Scan(2, "FB").Summary("Motor", 0, 0, 0));
        var coverage = Scan(1);
        coverage.NotAnalysed("FB_Bad", "its protection or language could not be read: refused");
        Assert.Equal("Not analysed 'FB_Bad': its protection or language could not be read: refused", Assert.Single(warnings));
        Assert.Equal("INCONCLUSIVE: none of 1 code block(s) could be analysed (see warnings); no trace was performed.",
            coverage.Summary("Motor", 0, 0, 0));
    }

    [Theory]
    [InlineData("故障代码")]
    [InlineData("\"DB {0}\".O'Brien[1]")]
    public void The_tag_is_quoted_as_given(string tag)
    {
        Assert.StartsWith("No block writes '" + tag + "'. ", Read(Scan(1), 1).Summary(tag, 0, 0, 0));
        Assert.StartsWith("No write to '" + tag + "' was recognised, but ", Read(Scan(1), 1).Summary(tag, 0, 1, 0));
        Assert.StartsWith("INCONCLUSIVE: no write to '" + tag + "' was found, but 1 of 2 ", Read(Scan(2), 1).Summary(tag, 0, 0, 0));
        Assert.StartsWith("'" + tag + "' is written at 1 site(s). ", Read(Scan(1), 1).Summary(tag, 1, 0, 0));
    }

    private const string Net = "http://www.siemens.com/automation/Openness/SW/NetworkSource/";
    private static string Access(int id, string name) =>
        $"<Access Scope=\"GlobalVariable\" UId=\"{id}\"><Symbol><Component Name=\"{name}\"/></Symbol></Access>";
    private static readonly string Lad = $"<FlgNet xmlns=\"{Net}FlgNet/v5\"><Parts>" + Access(21, "Start") + Access(22, "Motor")
        + "<Part Name=\"Contact\" UId=\"23\"/><Part Name=\"Coil\" UId=\"24\"/></Parts><Wires>"
        + "<Wire UId=\"25\"><Powerrail/><NameCon UId=\"23\" Name=\"in\"/></Wire>"
        + "<Wire UId=\"26\"><IdentCon UId=\"21\"/><NameCon UId=\"23\" Name=\"operand\"/></Wire>"
        + "<Wire UId=\"27\"><NameCon UId=\"23\" Name=\"out\"/><NameCon UId=\"24\" Name=\"in\"/></Wire>"
        + "<Wire UId=\"28\"><IdentCon UId=\"22\"/><NameCon UId=\"24\" Name=\"operand\"/></Wire></Wires></FlgNet>";
    private static readonly string Scl = $"<StructuredText xmlns=\"{Net}StructuredText/v4\">" + Access(21, "Motor")
        + "<Blank UId=\"22\"/><Token Text=\":=\" UId=\"23\"/><Blank UId=\"24\"/>" + Access(25, "Start") + "<Token Text=\";\" UId=\"26\"/></StructuredText>";
    private static readonly string Stl = $"<StatementList xmlns=\"{Net}STL/v5\"><StlStatement UId=\"21\"><StlToken Text=\"A\"/>" + Access(22, "Start")
        + "</StlStatement><StlStatement UId=\"23\"><StlToken Text=\"Assign\"/>" + Access(24, "Motor") + "</StlStatement></StatementList>";
    private static readonly string BlankStl = $"<StatementList xmlns=\"{Net}STL/v5\"><StlStatement UId=\"21\"><StlToken Text=\"EMPTY_LINE\"/>"
        + "</StlStatement><StlStatement UId=\"22\"><StlToken Text=\"COMMENT\"/></StlStatement></StatementList>";
    // A step action of GRAPH holds its own network; it is not a network of the block.
    private static readonly string Graph = $"<Graph xmlns=\"{Net}Graph/v6\"><PreOperations><PermanentOperation ProgrammingLanguage=\"LAD\">" + Lad
        + "</PermanentOperation></PreOperations><Sequence><Steps><Step Number=\"1\" Init=\"true\" Name=\"Step1\"/></Steps></Sequence><PostOperations/></Graph>";

    private const string NoSource = "none";

    private static (int Writes, int Reads, int Networks, IReadOnlyList<string> Unread) Analyze(bool sclSourceOmitted,
        params (string Language, string Source)[] networks)
    {
        int id = 0;
        var units = networks.Select(n => $"<SW.Blocks.CompileUnit ID=\"{++id}\" CompositionName=\"CompileUnits\"><AttributeList>"
            + (n.Source == NoSource ? "" : $"<NetworkSource>{n.Source}</NetworkSource>")
            + $"<ProgrammingLanguage>{n.Language}</ProgrammingLanguage></AttributeList></SW.Blocks.CompileUnit>");
        var document = XDocument.Parse("<Document><Engineering version=\"V21\"/><SW.Blocks.FB ID=\"0\"><AttributeList><Name>FB_Mixed</Name>"
            + "<ProgrammingLanguage>LAD</ProgrammingLanguage></AttributeList><ObjectList>" + string.Concat(units) + "</ObjectList></SW.Blocks.FB></Document>");
        var writes = new List<object?>();
        var reads = new List<object?>();
        var read = PlcCausalTraceParser.AnalyzeBlock(document, "FB_Mixed", "FB_Mixed", "motor", "Motor", writes, reads, new HashSet<string>(),
            sclSourceOmitted);
        return (writes.Count, reads.Count, read.Networks, read.Unread);
    }

    [Fact]
    public void The_parser_reports_the_networks_it_does_not_read()
    {
        var read = Analyze(false, ("LAD", Lad), ("STL", Stl), ("SCL", Scl), ("GRAPH", Graph), ("STL", Stl), ("FBD", NoSource), ("CEM", "<Matrix/>"));
        Assert.Equal((2, 6), (read.Writes, read.Networks));
        Assert.Equal(new[] { "STL", "GRAPH", "STL", "FBD without source", "CEM" }, read.Unread);
    }

    [Fact]
    public void Empty_networks_and_read_languages_are_not_reported()
    {
        var read = Analyze(false, ("LAD", ""), ("STL", ""), ("SCL", ""), ("STL", $"<StatementList xmlns=\"{Net}STL/v5\"/>"), ("STL", BlankStl),
            ("FBD", Lad), ("SCL", Scl));
        Assert.Equal((2, 7), (read.Writes, read.Networks));
        Assert.Empty(read.Unread);
    }

    [Fact]
    public void V14_SP1_exports_an_SCL_network_of_a_LAD_block_without_its_program()
    {
        var read = Analyze(true, ("LAD", Lad), ("SCL", ""), ("SCL", $"<StructuredText xmlns=\"{Net}StructuredText/v1\"/>"), ("LAD", ""));
        Assert.Equal((1, 4), (read.Writes, read.Networks));
        Assert.Equal(new[] { "SCL without source", "SCL without source" }, read.Unread);
    }

    [Fact]
    public void A_block_without_a_network_source_holds_no_network()
    {
        Assert.Equal(0, Analyze(false).Networks);
        Assert.Equal(0, Analyze(false, ("LAD", NoSource)).Networks);
    }

    [Theory]
    [InlineData("<CallInfo BlockType=\"FB\" Name=\"FB_Drive\">", "</CallInfo>", "=>")]
    [InlineData("<CallInfo BlockType=\"FC\" Name=\"FC_Drive\">", "</CallInfo>", ":=")]
    [InlineData("<Instruction Name=\"MOVE_BLK\">", "</Instruction>", "=>")]
    public void A_parameter_of_an_SCL_call_or_instruction_is_listed_as_a_use(string open, string close, string direction)
    {
        string call = $"<StructuredText xmlns=\"{Net}StructuredText/v4\"><Access Scope=\"Call\" UId=\"21\">" + open + "<Token Text=\"(\"/>"
            + $"<Parameter Name=\"Out\"><Token Text=\"{direction.Replace(">", "&gt;")}\"/>" + Access(22, "Motor") + "</Parameter><Token Text=\")\"/>"
            + close + "</Access><Token Text=\";\"/></StructuredText>";
        var read = Analyze(false, ("SCL", call));
        Assert.Equal((0, 1), (read.Writes, read.Reads));
    }

    [Fact]
    public void A_tag_in_an_array_index_is_listed_as_a_use()
    {
        string indexed = "<Access Scope=\"GlobalVariable\" UId=\"21\"><Symbol><Component Name=\"Table\" AccessModifier=\"Array\">" + Access(22, "Motor")
            + "</Component></Symbol></Access>";
        string scl = $"<StructuredText xmlns=\"{Net}StructuredText/v4\">" + Access(20, "Start") + "<Token Text=\":=\"/>"
            + indexed + "<Token Text=\";\"/></StructuredText>";
        string lad = $"<FlgNet xmlns=\"{Net}FlgNet/v5\"><Parts>" + indexed + "<Part Name=\"Contact\" UId=\"23\"/></Parts><Wires>"
            + "<Wire UId=\"24\"><IdentCon UId=\"21\"/><NameCon UId=\"23\" Name=\"operand\"/></Wire></Wires></FlgNet>";
        var read = Analyze(false, ("SCL", scl), ("LAD", lad));
        Assert.Equal((0, 2), (read.Writes, read.Reads));
    }

    [Fact]
    public void Writes_the_parser_does_not_recognise_are_listed_as_uses()
    {
        string token(string text) => $"<Token Text=\"{text}\"/>";
        string compound = $"<StructuredText xmlns=\"{Net}StructuredText/v4\">" + Access(21, "Motor") + token("+=") + Access(22, "Start") + token(";")
            + "</StructuredText>";
        string loop = $"<StructuredText xmlns=\"{Net}StructuredText/v4\">" + token("FOR") + Access(21, "i") + token(":=") + Access(22, "Start") + token("TO")
            + Access(23, "End") + token("DO") + Access(24, "Motor") + token(":=") + Access(25, "i") + token(";")
            + token("END_FOR") + token(";") + "</StructuredText>";
        string move = $"<FlgNet xmlns=\"{Net}FlgNet/v5\"><Parts>" + Access(21, "Start") + Access(22, "Motor")
            + "<Part Name=\"Move\" UId=\"23\"/></Parts><Wires>"
            + "<Wire UId=\"24\"><Powerrail/><NameCon UId=\"23\" Name=\"en\"/></Wire>"
            + "<Wire UId=\"25\"><IdentCon UId=\"21\"/><NameCon UId=\"23\" Name=\"in\"/></Wire>"
            + "<Wire UId=\"26\"><NameCon UId=\"23\" Name=\"out1\"/><IdentCon UId=\"22\"/></Wire></Wires></FlgNet>";
        var read = Analyze(false, ("SCL", compound), ("SCL", loop), ("LAD", move));
        Assert.Equal((0, 3), (read.Writes, read.Reads));
        Assert.Empty(read.Unread);
    }
}
