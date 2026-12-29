using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using TiaMcp.Logic.ModelContextProtocol;
using TiaMcp.PlcWorker.ModelContextProtocol;
using Xunit;

namespace TiaMcp.Offline.Tests
{
    // The network preservation proof on indented exports as TIA Portal writes them (issue #48): the backup is exported WithDefaults |
    // WithReadOnly, the candidate comes from an ExportOptions.None export. The proof must accept that pair and never hide a real change.
    public sealed class PlcNetworkPreservationTests
    {
        private static readonly string Fixtures = Path.Combine(TiaMcp.Tests.Shared.TestPaths.RepositoryRoot(AppContext.BaseDirectory),
            "tests", "Openness", "TiaMcp.Offline.Tests", "Fixtures", "NetworkInsert");
        // Three LAD networks: contact and comparison, an FC call without parameters, an FB call with its instance DB.
        private static readonly string None = File.ReadAllText(Path.Combine(Fixtures, "MainThreeNetworks.xml")).Replace("\r\n", "\n");

        private static string Insert(string xml)
        {
            var change = new JsonObject {
                ["action"] = "insertBlockCallNetwork", ["position"] = 3, ["calleeName"] = "FB5", ["calleeType"] = "FB", ["instanceDb"] = "DB5",
                ["inputs"] = new JsonObject {
                    ["Start"] = new JsonObject { ["global"] = new JsonArray("DB_Line", "Start") },
                    ["Speed"] = new JsonObject { ["literal"] = new JsonObject { ["type"] = "Int", ["value"] = "7" } } },
                ["title"] = "Call FB5", ["culture"] = "en-US", ["calleeFilePath"] = Path.Combine(Fixtures, "FB5.xml")
            };
            string fingerprint = PlcDocumentEditing.HashText(PlcDocumentEditing.Canonical(PlcDocumentEditing.Parse(xml)));
            return PlcNetworkInsertion.Patch(xml, new JsonArray(change).ToJsonString(), fingerprint).Xml;
        }

        private static XElement Informative(XElement near, string kind, string name, string value) => new XElement(near.Name.Namespace + kind,
            new XAttribute("Name", name), new XAttribute("Informative", "true"), value);

        // The same block as TIA Portal exports it WithDefaults | WithReadOnly, one element per line.
        private static string WithReadOnly(string none, string newline = "\n", string modified = "2026-12-01T10:00:00")
        {
            var document = XDocument.Parse(none);
            var attributes = PlcDocumentEditing.Child(PlcDocumentEditing.Block(document), "AttributeList");
            attributes.AddFirst(new XElement("AutoNumber", "true"),
                new XElement("CodeModifiedDate", new XAttribute("ReadOnly", "true"), modified),
                new XElement("CompileDate", new XAttribute("ReadOnly", "true"), modified),
                new XElement("HeaderAuthor"), new XElement("HeaderVersion", "0.1"),
                new XElement("IsConsistent", new XAttribute("ReadOnly", "true"), "true"));
            foreach (var member in document.Descendants().Where(e => e.Name.LocalName == "Member")) member.SetAttributeValue("Accessibility", "Public");
            foreach (var constant in document.Descendants().Where(e => e.Name.LocalName == "Constant"
                && PlcDocumentEditing.Value(e, "ConstantType") == "Int"))
                constant.Add(Informative(constant, "StringAttribute", "Format", "Dec_signed"));
            foreach (var symbol in document.Descendants().Where(e => e.Name.LocalName is "Symbol" or "Instance").ToArray())
                symbol.Add(new XElement(symbol.Name.Namespace + "Address", new XAttribute("Area", "DB"), new XAttribute("Type", "Bool"),
                    new XAttribute("BlockNumber", "3"), new XAttribute("BitOffset", "0"), new XAttribute("Informative", "true")));
            foreach (var call in document.Descendants().Where(e => e.Name.LocalName == "CallInfo"))
                call.AddFirst(Informative(call, "IntegerAttribute", "BlockNumber", "3"),
                    Informative(call, "DateAttribute", "ParameterModifiedTS", modified));
            foreach (var parameter in document.Descendants().Where(e => e.Name.LocalName == "Parameter"))
                parameter.Add(Informative(parameter, "StringAttribute", "InterfaceFlags", "S7_Visible"));
            return document.ToString().Replace("\r\n", "\n").Replace("\n", newline);
        }

        private static (JsonObject Preview, JsonObject? Applied) Import(string backup, string candidate, Func<string, string>? readback = null,
            Func<string, string>? readbackNone = null)
        {
            var folder = Path.Combine(Path.GetTempPath(), "tia-network-proof-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string current = backup, none = "";
                void Export(string path) => File.WriteAllText(path, current);
                void ExportNone(string path) => File.WriteAllText(path, none);
                void Write(string path)
                {
                    none = readbackNone?.Invoke(candidate) ?? candidate;
                    current = readback!(candidate);
                }
                var preview = new JsonObject();
                PlcVerifiedImport.Execute(candidate, "binding-A", folder, true, "", Export, Write, () => { }, preview, exportNone: ExportNone);
                if (readback == null) return (preview, null);
                var applied = new JsonObject();
                PlcVerifiedImport.Execute(candidate, "binding-A", folder, false, (string)preview["token"]!, Export, Write, () => { }, applied,
                    exportNone: ExportNone);
                return (preview, applied);
            }
            finally { Directory.Delete(folder, true); }
        }

        private static int[]? Plan(string before, string planned, out string? reason) =>
            PlcDocumentEditing.InsertedNetworkPlan(PlcDocumentEditing.Parse(before), PlcDocumentEditing.Parse(planned), out reason);

        [Theory]
        [InlineData("\n")]
        [InlineData("\r\n")]
        public void An_indented_read_only_backup_proves_an_appended_network(string newline)
        {
            string backup = WithReadOnly(None, newline);
            Assert.Contains(newline + "                    <DateAttribute Name=\"ParameterModifiedTS\"", backup, StringComparison.Ordinal);
            string candidate = Insert(None.Replace("\n", newline));
            var (preview, applied) = Import(backup, candidate, none => WithReadOnly(none, newline, "2026-12-02T11:30:00"));
            var plan = preview["networkPreservation"]!;
            Assert.True((bool)plan["available"]!, (string?)plan["reason"]);
            Assert.Equal(3, (int)plan["unchangedNetworks"]!);
            Assert.Equal(new[] { 3 }, plan["insertedNetworks"]!.AsArray().Select(n => (int)n!));
            Assert.True((bool)applied!["verificationSuccess"]!, applied.ToJsonString());
            Assert.Empty(applied["networkPreservation"]!["changedNetworks"]!.AsArray());
        }

        // Each row edits one original network. The proof must name it, in the candidate before the import and in the readback after it.
        [Theory]
        [InlineData(0, "<ConstantValue>5</ConstantValue>", "<ConstantValue>6</ConstantValue>")]
        [InlineData(0, "<ConstantType>Int</ConstantType>", "<ConstantType>DInt</ConstantType>")]
        [InlineData(0, "<Negated Name=\"operand\" />", "")]
        [InlineData(0, "<NameCon UId=\"31\" Name=\"in2\" />", "<NameCon UId=\"31\" Name=\"in3\" />")]
        [InlineData(0, "<Text>Lamp</Text>", "<Text>Lamp </Text>")]
        [InlineData(0, "<Text>Lamp</Text>", "<Text />")]
        [InlineData(1, "Name=\"FC_Cyclic\"", "Name=\"FC_Cyclic2\"")]
        [InlineData(1, "Name=\"FC_Cyclic\" BlockType=\"FC\"", "Name=\"FC_Cyclic\" BlockType=\"FB\"")]
        [InlineData(2, "<Component Name=\"DB3\" />", "<Component Name=\"DB4\" />")]
        [InlineData(2, "<ConstantValue>' '</ConstantValue>", "<ConstantValue>''</ConstantValue>")]
        [InlineData(2, "<Parameter Name=\"Enable\" Section=\"Input\" Type=\"Bool\" />", "")]
        [InlineData(2, "<Parameter Name=\"Enable\" Section=\"Input\" Type=\"Bool\" />", "<Parameter Name=\"Enable\" Section=\"Input\" Type=\"Int\" />")]
        [InlineData(2, "<NameCon UId=\"23\" Name=\"Enable\" />", "<NameCon UId=\"23\" Name=\"Text\" />")]
        public void A_real_change_of_an_original_network_is_never_called_unchanged(int network, string original, string edited)
        {
            foreach (string newline in new[] { "\n", "\r\n" })
            {
                string backup = WithReadOnly(None, newline), source = None.Replace("\n", newline), candidate = Insert(source);
                Assert.Equal(1, source.Split(new[] { original }, StringSplitOptions.None).Length - 1);
                string changed = candidate.Replace(original, edited);
                Assert.NotEqual(candidate, changed);
                var preview = Import(backup, changed).Preview["networkPreservation"]!;
                Assert.False((bool)preview["available"]!);
                Assert.StartsWith("Original network " + network + " ", (string?)preview["reason"], StringComparison.Ordinal);

                var applied = Import(backup, candidate, none => WithReadOnly(none.Replace(original, edited), newline)).Applied!;
                Assert.False((bool)applied["verificationSuccess"]!);
                Assert.Equal(new[] { "network " + network + " (original " + network + "): changed" },
                    applied["networkPreservation"]!["changedNetworks"]!.AsArray().Select(n => (string?)n));
            }
        }

        // Values that consist of white space are program data, whatever stands beside them in the read-only export.
        [Theory]
        [InlineData(" ", "")]
        [InlineData(" ", "  ")]
        [InlineData("\n                      ", "")]
        [InlineData("<![CDATA[ ]]>", "")]
        [InlineData("<![CDATA[\n]]>", "")]
        [InlineData("\u00A0", "")]
        [InlineData("\n\u00A0", "")]
        public void A_whitespace_value_is_compared_exactly(string stored, string planned)
        {
            foreach (string leaf in new[] { "<ConstantValue>5</ConstantValue>", "<Text>Lamp</Text>" })
            {
                string name = leaf.Substring(1, leaf.IndexOf('>') - 1);
                string With(string xml, string value) => xml.Replace(leaf, "<" + name + ">" + value + "</" + name + ">");
                string backup = WithReadOnly(None), candidate = Insert(None);
                foreach (var (left, right) in new[] { (stored, planned), (planned, stored) })
                {
                    Assert.Null(Plan(With(backup, left), With(candidate, right), out var reason));
                    Assert.StartsWith("Original network 0 ", reason, StringComparison.Ordinal);
                    // The same value on both sides is unchanged. The import plan restores the block attributes the candidate omits.
                    string same = PlcDocumentEditing.PrepareImport(With(backup, left), With(candidate, left), new JsonArray());
                    Assert.Equal(new[] { 0, 1, 2, -1 }, Plan(With(backup, left), same, out _));
                }
            }
        }

        // An informative child does not turn the text beside it into formatting: single spaces, CDATA and xml:space stay exact.
        [Theory]
        [InlineData("<ConstantValue> <X Informative=\"true\" /></ConstantValue>")]
        [InlineData("<ConstantValue><X Informative=\"true\" /> </ConstantValue>")]
        [InlineData("<ConstantValue>\n<![CDATA[ ]]><X Informative=\"true\" />\n</ConstantValue>")]
        [InlineData("<ConstantValue>\n\u00A0<X Informative=\"true\" />\n</ConstantValue>")]
        [InlineData("<ConstantValue xml:space=\"preserve\">\n<X Informative=\"true\" />\n</ConstantValue>")]
        [InlineData("<ConstantValue>\n<X Informative=\"false\" />\n</ConstantValue>")]
        [InlineData("<ConstantValue>\n<X />\n</ConstantValue>")]
        public void Text_beside_an_informative_element_is_not_dropped(string stored)
        {
            const string leaf = "<ConstantValue>5</ConstantValue>";
            string empty = stored.Contains("xml:space") ? "<ConstantValue xml:space=\"preserve\" />" : "<ConstantValue />";
            Assert.Null(Plan(WithReadOnly(None).Replace(leaf, stored), Insert(None).Replace(leaf, empty), out var reason));
            Assert.StartsWith("Original network 0 ", reason, StringComparison.Ordinal);
        }

        private static string Scl(string tokens, bool added) => "<Document>\n  <SW.Blocks.FC ID=\"0\">\n    <AttributeList>\n      <Interface />\n"
            + "      <Name>F</Name>\n    </AttributeList>\n    <ObjectList>\n" + Unit("1", tokens) + (added ? Unit("2", "<Token Text=\";\" UId=\"21\" />") : "")
            + "    </ObjectList>\n  </SW.Blocks.FC>\n</Document>";

        private static string Unit(string id, string tokens) => "      <SW.Blocks.CompileUnit ID=\"" + id + "\">\n        <AttributeList>\n"
            + "          <NetworkSource>\n            <StructuredText>\n              " + tokens + "\n            </StructuredText>\n"
            + "          </NetworkSource>\n        </AttributeList>\n      </SW.Blocks.CompileUnit>\n";

        // Also covers a block whose ObjectList holds nothing but networks: removing them leaves only formatting.
        [Theory]
        [InlineData("<Token Text=\"a b\" UId=\"21\" />", "<Token Text=\"ab\" UId=\"21\" />")]
        [InlineData("<Token Text=\" \" UId=\"21\" />", "<Token Text=\"\" UId=\"21\" />")]
        [InlineData("<Token UId=\"21\"> </Token>", "<Token UId=\"21\" />")]
        [InlineData("<Blank Num=\"2\" UId=\"21\" />", "<Blank UId=\"21\" />")]
        [InlineData("<Blank UId=\"21\"> </Blank>", "<Blank UId=\"21\" />")]
        [InlineData("<LineComment UId=\"21\"><Text UId=\"22\">  </Text></LineComment>", "<LineComment UId=\"21\"><Text UId=\"22\" /></LineComment>")]
        public void Spaces_in_tokens_and_texts_are_compared_exactly(string stored, string planned)
        {
            Assert.Null(Plan(Scl(stored, false), Scl(planned, true), out var reason));
            Assert.StartsWith("Original network 0 ", reason, StringComparison.Ordinal);
            Assert.Null(Plan(Scl(planned, false), Scl(stored, true), out reason));
            Assert.StartsWith("Original network 0 ", reason, StringComparison.Ordinal);
            Assert.Equal(new[] { 0, -1 }, Plan(Scl(stored, false), Scl(stored, true), out reason));
            Assert.Null(reason);
        }

        [Theory]
        [InlineData("<ObjectList />")]
        [InlineData("<ObjectList>\n    </ObjectList>")]
        public void The_first_network_of_an_empty_block_is_an_addition(string empty)
        {
            string planned = Scl("<Token Text=\";\" UId=\"21\" />", false);
            int start = planned.IndexOf("<ObjectList>", StringComparison.Ordinal), end = planned.IndexOf("</ObjectList>", StringComparison.Ordinal);
            string before = planned.Substring(0, start) + empty + planned.Substring(end + "</ObjectList>".Length);
            Assert.Equal(new[] { -1 }, Plan(before, planned, out var reason));
            Assert.Null(reason);
        }

        [Theory]
        [InlineData("<Member Name=\"Remanence\" Datatype=\"Bool\"", "<Member Name=\"Remanence\" Datatype=\"Byte\"")]
        [InlineData("<Member Name=\"Remanence\" Datatype=\"Bool\"", "<Member Name=\"Remanence\" Datatype=\"Bool\" Accessibility=\"Internal\"")]
        [InlineData("<Text>Main Program Sweep (Cycle)</Text>", "<Text> </Text>")]
        public void A_change_outside_the_networks_is_still_reported(string original, string edited)
        {
            string candidate = Insert(None);
            Assert.Contains(original, candidate, StringComparison.Ordinal);
            var preview = Import(WithReadOnly(None), candidate.Replace(original, edited)).Preview["networkPreservation"]!;
            Assert.False((bool)preview["available"]!);
            Assert.Contains("outside its networks", (string?)preview["reason"], StringComparison.Ordinal);
        }

        private static string EmptyText(string id, string field, string text = "") => "          <MultilingualText ID=\"" + id + "\" CompositionName=\"" + field
            + "\">\n            <ObjectList>\n              <MultilingualTextItem ID=\"" + id + "1\" CompositionName=\"Items\">\n"
            + "                <AttributeList>\n                  <Culture>en-US</Culture>\n                  <Text>" + text + "</Text>\n"
            + "                </AttributeList>\n              </MultilingualTextItem>\n            </ObjectList>\n          </MultilingualText>\n";

        // The ObjectList of a candidate network: never filled, and emptied by a DOM edit that removed the title, or title and comment.
        public static TheoryData<string, string> EmptiedLists()
        {
            var data = new TheoryData<string, string>();
            foreach (string newline in new[] { "\n", "\r\n" })
                foreach (string list in new[] { "<ObjectList />", "<ObjectList>\n        </ObjectList>", "<ObjectList>\n          \n        </ObjectList>",
                    "<ObjectList>\n          \n          \n        </ObjectList>" }) data.Add(list.Replace("\n", newline), newline);
            return data;
        }

        // TIA Portal adds empty titles and comments that the candidate does not state; without them the list holds only formatting.
        [Theory, MemberData(nameof(EmptiedLists))]
        public void Empty_network_texts_added_by_TIA_leave_no_formatting_behind(string list, string newline)
        {
            string filled = Scl("<Token Text=\";\" UId=\"21\" />", false)
                .Replace("\n      </SW.Blocks.CompileUnit>", "\n        [list]\n      </SW.Blocks.CompileUnit>").Replace("\n", newline);
            string candidate = filled.Replace("[list]", list);
            string Readback(params string[] texts) =>
                filled.Replace("[list]", ("<ObjectList>\n" + string.Concat(texts) + "        </ObjectList>").Replace("\n", newline));
            var plan = PlcDocumentEditing.Parse(candidate);
            string expected = PlcDocumentEditing.Canonical(plan, plan);
            string Actual(string xml) => PlcDocumentEditing.Canonical(PlcDocumentEditing.Parse(xml), plan);
            Assert.Equal(expected, Actual(Readback(EmptyText("8", "Title"))));
            Assert.Equal(expected, Actual(Readback(EmptyText("8", "Comment"), EmptyText("9", "Title"))));
            Assert.NotEqual(expected, Actual(Readback(EmptyText("8", "Title", " "))));
            Assert.NotEqual(expected, Actual(Readback(EmptyText("8", "Title", "New"))));
            Assert.NotEqual(expected, Actual(Readback(EmptyText("8", "Comment"), EmptyText("9", "Title", "New"))));
        }

        // The whole import: the plan comparison (backup and candidate in one style) and the comparison of the None exports.
        [Theory, MemberData(nameof(EmptiedLists))]
        public void An_import_whose_empty_texts_TIA_writes_back_is_verified(string list, string newline)
        {
            string none = None.Replace("\n", newline);
            int start = none.IndexOf("<ObjectList>", none.IndexOf("Name=\"FC_Cyclic\"", StringComparison.Ordinal), StringComparison.Ordinal);
            int end = none.IndexOf("</SW.Blocks.CompileUnit>", start, StringComparison.Ordinal);
            string With(string texts) => none.Substring(0, start) + texts + newline + "      " + none.Substring(end);
            string candidate = With(list);
            string Written(string title) => With(("<ObjectList>\n" + EmptyText("F8", "Comment") + EmptyText("F9", "Title", title)
                + "        </ObjectList>").Replace("\n", newline));
            foreach (bool readOnly in new[] { false, true })
                foreach (string title in new[] { "", "New" })
                {
                    string Full(string xml) => readOnly ? WithReadOnly(xml, newline) : xml;
                    var applied = Import(Full(none), candidate, _ => Full(Written(title)), _ => Written(title)).Applied!;
                    Assert.True(title.Length == 0 == (bool)applied["verificationSuccess"]!, readOnly + ": " + applied.ToJsonString());
                }
        }

        // Clearing the only comment of a member must read back as the member TIA Portal writes without a comment.
        [Fact]
        public void A_member_whose_only_comment_was_cleared_matches_the_member_without_a_comment()
        {
            const string member = "<Member Name=\"Speed\" Datatype=\"Int\">\n              <Comment>\n                <MultiLanguageText Lang=\"en-US\">Old"
                + "</MultiLanguageText>\n              </Comment>\n            </Member>";
            string plain = File.ReadAllText(Path.Combine(Fixtures, "FB5.xml")).Replace("\r\n", "\n");
            string commented = plain.Replace("<Member Name=\"Speed\" Datatype=\"Int\" />", member);
            Assert.NotEqual(plain, commented);
            string Canonical(string xml) => PlcDocumentEditing.Canonical(PlcDocumentEditing.Parse(xml));
            var change = new JsonObject { ["action"] = "setMemberComment", ["section"] = "Input", ["memberPath"] = "Speed", ["culture"] = "en-US",
                ["expectedValue"] = "Old", ["value"] = "" };
            string cleared = PlcDocumentEditing.Patch(commented, new JsonArray(change).ToJsonString(), PlcDocumentEditing.HashText(Canonical(commented)));
            Assert.Equal(Canonical(plain), Canonical(cleared));
        }
    }
}
