using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #45: Symbol Sets — <c>place_symbol_set</c>,
    /// <c>set_properties.symbol_set</c> (incl. explicit-null clear) and
    /// gated <c>inspect_graphics_page</c> round-trip (ADR-0020 Phase-0
    /// Addendum §1/§3/§4/§5). Offline only: pure parser/catalog tests,
    /// dispatch tests against temp fixture Projects with the fake
    /// bridge, and bridge tests against <see cref="FakeComInvoker"/>.
    /// </summary>
    public sealed class SymbolSetAnimationTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";
        private const int DispEException = unchecked((int)0x80020009);

        private static readonly byte[] OriginalPageBytes = { 1, 2, 3, 4, 5 };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public SymbolSetAnimationTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpSymbolSetTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildProjects();

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);
            _host.Projects[IncludeProject] = ProjectDir(IncludeProject);

            _bridge = new FakeGraphicsBuilderBridge();
            _registry = new ToolRegistry();
            _registry.Register(MutateGraphicsPageTool.CreateDefinition());
            _registry.Register(InspectGraphicsPageTool.CreateDefinition());

            _context = new ToolContext(_host, _bridge, null)
            {
                LocksDirectoryOverride = _locksDirectory,
                BackupsDirectoryOverride = _backupsDirectory
            };
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, true);
            }
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        // --------------------------------------------------------------
        // Fixture projects: MainProj (valves.ctl + SYMBOL.DBF) -> IncludeProj (tanks.ctl)
        // --------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();

            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            File.Copy(Path.Combine(fixture, "pages.DBF"), ProjectFile(mainDir, "PAGES.DBF"));
            RewriteTable(mainDir, "PAGES.DBF",
                Row(Tuple.Create("NAME", "Home"), Tuple.Create("TITLE", "Home Page")));
            File.Copy(Path.Combine(fixture, "variable.DBF"), ProjectFile(mainDir, "variable.DBF"));
            RewriteTable(mainDir, "variable.DBF",
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On", "Pump run"),
                VarRow("Tank_Level", "REAL", "DISK_PLC", "I10", "Cluster1", "", "Level", "Tank level"));
            File.Copy(Path.Combine(fixture, "equip.DBF"), ProjectFile(mainDir, "equip.DBF"));
            RewriteTable(mainDir, "equip.DBF",
                Row(Tuple.Create("NAME", "Plant")),
                Row(Tuple.Create("NAME", "Plant.Bottler.Filler")));
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(mainDir, "SYMBOL.DBF"));
            RewriteTable(mainDir, "SYMBOL.DBF",
                Row(
                    Tuple.Create("TYPE", "Symbol"),
                    Tuple.Create("PROJECT", MainProject),
                    Tuple.Create("LIBRARY", "valves"),
                    Tuple.Create("SYMBOLNAME", "valve_dbf_only")));
            File.WriteAllBytes(ProjectFile(mainDir, "Home.ctg"), (byte[])OriginalPageBytes.Clone());
            File.WriteAllBytes(ProjectFile(mainDir, "valves.ctl"),
                SyntheticCitectLibrary.BuildLibraryBytes("Valve_Off", "Valve_On"));
            WriteIncludeDbf(mainDir, IncludeProject);

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            File.WriteAllBytes(ProjectFile(includeDir, "tanks.ctl"),
                SyntheticCitectLibrary.BuildLibraryBytes("Tank_1", "Tank_2"));
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(includeDir, "SYMBOL.DBF"));
            RewriteTable(includeDir, "SYMBOL.DBF");
            WriteIncludeDbf(includeDir);
        }

        private static Dictionary<string, string> Row(params Tuple<string, string>[] fields)
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string> field in fields) row[field.Item1] = field.Item2;
            return row;
        }

        private static Dictionary<string, string> VarRow(
            string name, string type, string unit, string address, string cluster,
            string equip, string item, string comment)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("TYPE", type),
                Tuple.Create("UNIT", unit), Tuple.Create("ADDR", address),
                Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip),
                Tuple.Create("ITEM", item), Tuple.Create("COMMENT", comment));
        }

        private static void RewriteTable(string projectDirectory, string fileName, params Dictionary<string, string>[] rows)
        {
            string path = Path.Combine(projectDirectory, fileName);
            DbfTableFile table = DbfTableFile.ReadFromFile(path);
            table.Records.Clear();
            int index = 0;
            foreach (Dictionary<string, string> row in rows)
            {
                byte[] raw = table.CreateBlankRecordBytes();
                foreach (KeyValuePair<string, string> entry in row)
                {
                    DbfFieldDefinition field = table.FindField(entry.Key);
                    Assert.NotNull(field);
                    table.ApplyFieldValue(raw, field, entry.Value);
                }

                table.Records.Add(new DbfRecord(index, false, raw, table.DecodeRecord(raw)));
                index++;
            }

            File.WriteAllBytes(path, table.ToBytes());
        }

        private static void WriteIncludeDbf(string projectDirectory, params string[] includeNames)
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(Path.Combine(projectDirectory, "INCLUDE.DBF"), CraftIncludeBytes(includeNames.ToList()));
        }

        private static byte[] CraftIncludeBytes(IList<string> includeNames)
        {
            const int headerLength = 97;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(includeNames.Count), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)113), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);
                WriteFieldDescriptor(stream, "NAME", 64);
                WriteFieldDescriptor(stream, "COMMENT", 48);
                stream.WriteByte(0x0D);
                foreach (string name in includeNames)
                {
                    stream.WriteByte(0x20);
                    WritePadded(stream, name, 64);
                    WritePadded(stream, string.Empty, 48);
                }

                stream.WriteByte(0x1A);
                return stream.ToArray();
            }
        }

        private static void WriteFieldDescriptor(Stream stream, string name, int width)
        {
            byte[] descriptor = new byte[32];
            byte[] nameBytes = Encoding.ASCII.GetBytes(name);
            Array.Copy(nameBytes, 0, descriptor, 0, nameBytes.Length);
            descriptor[11] = (byte)'C';
            descriptor[16] = (byte)width;
            stream.Write(descriptor, 0, descriptor.Length);
        }

        private static void WritePadded(Stream stream, string value, int width)
        {
            byte[] bytes = Encoding.GetEncoding(1252).GetBytes(value);
            stream.Write(bytes, 0, Math.Min(bytes.Length, width));
            for (int i = Math.Min(bytes.Length, width); i < width; i++) stream.WriteByte((byte)' ');
        }

        private static string LocateFixtureDirectory()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                string candidate = Path.Combine(directory, "tests", "CitechMcp.Tests", "Fixtures", "minimal-project");
                if (Directory.Exists(candidate)) return candidate;
                if (File.Exists(Path.Combine(directory, "CitechMcp.sln")))
                {
                    throw new Xunit.Sdk.XunitException("Fixture directory not found under solution root: " + candidate);
                }

                DirectoryInfo parent = Directory.GetParent(directory);
                directory = parent != null ? parent.FullName : null;
            }

            throw new Xunit.Sdk.XunitException("Could not locate the minimal-project fixture directory.");
        }

        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private string ProjectDir(string projectName)
        {
            return Path.Combine(_userRoot, projectName);
        }

        private string ProjectFile(string projectDirectory, params string[] parts)
        {
            string path = projectDirectory;
            foreach (string part in parts) path = Path.Combine(path, part);
            return path;
        }

        private string HomeCtgPath
        {
            get { return ProjectFile(ProjectDir(MainProject), "Home.ctg"); }
        }

        private ToolResult CallMutate(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("mutate_graphics_page", arguments, _context);
        }

        private static Dictionary<string, object> Data(ToolResult result)
        {
            Assert.True(result.Ok, result.Error != null ? result.Error.Message : "expected success");
            return (Dictionary<string, object>)result.Data;
        }

        private static Dictionary<string, object> ErrorDetails(ToolResult result)
        {
            Assert.False(result.Ok);
            return (Dictionary<string, object>)result.Error.Details;
        }

        private static string ErrorCode(ToolResult result)
        {
            Assert.False(result.Ok);
            return result.Error.Code.ToWireString();
        }

        private static List<Dictionary<string, object>> Rows(object value)
        {
            return ((List<object>)value).Cast<Dictionary<string, object>>().ToList();
        }

        private static Dictionary<string, object> Op(params object[] keysAndValues)
        {
            var op = new Dictionary<string, object>();
            for (int i = 0; i < keysAndValues.Length; i += 2) op[(string)keysAndValues[i]] = keysAndValues[i + 1];
            return op;
        }

        private Dictionary<string, object> MutateArgs(params Dictionary<string, object>[] operations)
        {
            return new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" },
                { "operations", operations.Cast<object>().ToList() }
            };
        }

        private static Dictionary<string, object> SymbolFrame(object stateIndex, string library, string symbol)
        {
            return new Dictionary<string, object>
            {
                { "state_index", stateIndex },
                { "library_name", library },
                { "symbol_name", symbol }
            };
        }

        private static Dictionary<string, object> SymbolSetBlock(string mode, object expressions, params Dictionary<string, object>[] symbols)
        {
            return new Dictionary<string, object>
            {
                { "mode", mode },
                { "expressions", expressions },
                { "symbols", symbols.Cast<object>().ToList() }
            };
        }

        private static Dictionary<string, object> PlaceSymbolSetOp(
            string mode, object expressions, params Dictionary<string, object>[] symbols)
        {
            var op = Op("kind", "place_symbol_set", "x", 100, "y", 120);
            op["mode"] = mode;
            op["expressions"] = expressions;
            op["symbols"] = symbols.Cast<object>().ToList();
            return op;
        }

        // --------------------------------------------------------------
        // Pure parser / mode tables (ADR-0020 §1, §3)
        // --------------------------------------------------------------

        [Fact]
        public void ModeTablesMatchSpikeEnumCodesAndBounds()
        {
            Assert.Equal(0, SymbolSetAnimation.TypeCodeForMode("on_off"));
            Assert.Equal(1, SymbolSetAnimation.TypeCodeForMode("multistate"));
            Assert.Equal(2, SymbolSetAnimation.TypeCodeForMode("array"));
            Assert.Equal(3, SymbolSetAnimation.TypeCodeForMode("animated"));
            Assert.Equal("on_off", SymbolSetAnimation.ModeForTypeCode(0));
            Assert.Equal("multistate", SymbolSetAnimation.ModeForTypeCode(1));
            Assert.Equal("array", SymbolSetAnimation.ModeForTypeCode(2));
            Assert.Equal("animated", SymbolSetAnimation.ModeForTypeCode(3));
            Assert.Null(SymbolSetAnimation.ModeForTypeCode(4));
            Assert.Null(SymbolSetAnimation.ModeForTypeCode(-1));

            Assert.Equal(1, SymbolSetAnimation.MaxStateIndexForMode("on_off"));
            Assert.Equal(31, SymbolSetAnimation.MaxStateIndexForMode("multistate"));
            Assert.Equal(255, SymbolSetAnimation.MaxStateIndexForMode("array"));
            Assert.Equal(255, SymbolSetAnimation.MaxStateIndexForMode("animated"));
            Assert.Equal(-1, SymbolSetAnimation.MaxStateIndexForMode("bogus"));

            Assert.Equal("on_off", SymbolSetAnimation.NormalizeMode(" ON-OFF "));
            Assert.Equal("multistate", SymbolSetAnimation.NormalizeMode("MultiState"));
            Assert.Null(SymbolSetAnimation.NormalizeMode("bogus"));
            Assert.Null(SymbolSetAnimation.NormalizeMode(null));
        }

        [Fact]
        public void LibraryStemNormalizationStripsCtlSuffixAndTrims()
        {
            Assert.Equal("valves", SymbolSetAnimation.NormalizeLibraryStem("valves.ctl"));
            Assert.Equal("VALVES", SymbolSetAnimation.NormalizeLibraryStem(" VALVES.CTL "));
            Assert.Equal("valves", SymbolSetAnimation.NormalizeLibraryStem("valves"));
            Assert.Equal(string.Empty, SymbolSetAnimation.NormalizeLibraryStem(".ctl"));
            Assert.Equal(string.Empty, SymbolSetAnimation.NormalizeLibraryStem(null));
            Assert.Equal(string.Empty, SymbolSetAnimation.NormalizeLibraryStem("  "));
        }

        private static SymbolSetBinding ParseOk(object block)
        {
            var issues = new List<SymbolSetValidationIssue>();
            SymbolSetBinding binding;
            Assert.True(
                SymbolSetAnimation.TryParseBlock(block, "symbol_set", out binding, issues),
                string.Join("; ", issues.Select(i => i.Field + ": " + i.Message)));
            Assert.NotNull(binding);
            return binding;
        }

        private static List<SymbolSetValidationIssue> ParseFail(object block)
        {
            var issues = new List<SymbolSetValidationIssue>();
            SymbolSetBinding binding;
            Assert.False(SymbolSetAnimation.TryParseBlock(block, "symbol_set", out binding, issues));
            Assert.NotEmpty(issues);
            return issues;
        }

        [Fact]
        public void ParserAcceptsOnOffAndPadsExpressionsToFive()
        {
            SymbolSetBinding binding = ParseOk(SymbolSetBlock("on_off",
                new List<object> { "Pump01_Run" },
                SymbolFrame(0, "valves.ctl", "Valve_Off"),
                SymbolFrame(1, "VALVES", "Valve_On")));

            Assert.Equal("on_off", binding.Mode);
            Assert.Equal(0, binding.TypeCode);
            Assert.Equal(new[] { "Pump01_Run", "", "", "", "" }, binding.PaddedExpressions());
            Assert.Equal(2, binding.Symbols.Count);
            // Library stem normalized (.ctl stripped) at parse time.
            Assert.Equal("valves", binding.Symbols[0].LibraryName);
            Assert.Equal("VALVES", binding.Symbols[1].LibraryName);
        }

        [Fact]
        public void ParserRejectsInvalidModeAndExpressionCounts()
        {
            List<SymbolSetValidationIssue> badMode = ParseFail(SymbolSetBlock("bogus",
                new List<object> { "Pump01_Run" }, SymbolFrame(0, "valves", "Valve_Off")));
            Assert.Contains(badMode, i => i.Field.Contains("mode"));

            // on_off takes exactly 1 expression.
            Assert.Contains(ParseFail(SymbolSetBlock("on_off",
                new List<object> { "A", "B" }, SymbolFrame(0, "valves", "Valve_Off"))),
                i => i.Field.Contains("expressions"));

            // array / animated take exactly 1.
            Assert.Contains(ParseFail(SymbolSetBlock("array",
                new List<object>(), SymbolFrame(0, "valves", "Valve_Off"))),
                i => i.Field.Contains("expressions"));
            Assert.Contains(ParseFail(SymbolSetBlock("animated",
                new List<object> { "A", "B" }, SymbolFrame(0, "valves", "Valve_Off"))),
                i => i.Field.Contains("expressions"));

            // multistate takes 1..5 (6 rejected, 5 accepted, empty entries tolerated).
            Assert.Contains(ParseFail(SymbolSetBlock("multistate",
                new List<object> { "A", "B", "C", "D", "E", "F" }, SymbolFrame(0, "valves", "Valve_Off"))),
                i => i.Field.Contains("expressions"));
            ParseOk(SymbolSetBlock("multistate",
                new List<object> { "A", "", "C", "", "E" }, SymbolFrame(0, "valves", "Valve_Off")));

            // All-empty expressions rejected (array must carry a real expression).
            Assert.Contains(ParseFail(SymbolSetBlock("on_off",
                new List<object> { "" }, SymbolFrame(0, "valves", "Valve_Off"))),
                i => i.Field.Contains("expressions"));
        }

        [Theory]
        [InlineData("on_off", 2)]
        [InlineData("on_off", -1)]
        [InlineData("multistate", 32)]
        [InlineData("multistate", -5)]
        [InlineData("array", 256)]
        [InlineData("animated", 256)]
        public void ParserRejectsOutOfRangeStateIndexes(string mode, int index)
        {
            List<SymbolSetValidationIssue> issues = ParseFail(SymbolSetBlock(mode,
                new List<object> { "Pump01_Run" }, SymbolFrame(index, "valves", "Valve_Off")));
            Assert.Contains(issues, i => i.Field.Contains("state_index"));
        }

        [Theory]
        [InlineData("on_off", 1)]
        [InlineData("multistate", 31)]
        [InlineData("array", 255)]
        [InlineData("animated", 255)]
        public void ParserAcceptsBoundaryStateIndexes(string mode, int index)
        {
            ParseOk(SymbolSetBlock(mode,
                new List<object> { "Pump01_Run" }, SymbolFrame(index, "valves", "Valve_Off")));
        }

        [Fact]
        public void ParserRejectsDuplicateIndexesEmptyNamesAndEmptySymbols()
        {
            Assert.Contains(ParseFail(SymbolSetBlock("on_off",
                new List<object> { "Pump01_Run" },
                SymbolFrame(0, "valves", "Valve_Off"),
                SymbolFrame(0, "valves", "Valve_On"))),
                i => i.Field.Contains("state_index") && i.Message.Contains("more than once"));

            Assert.Contains(ParseFail(SymbolSetBlock("on_off",
                new List<object> { "Pump01_Run" }, SymbolFrame(0, "", "Valve_Off"))),
                i => i.Field.Contains("library_name"));
            Assert.Contains(ParseFail(SymbolSetBlock("on_off",
                new List<object> { "Pump01_Run" }, SymbolFrame(0, "valves", "  "))),
                i => i.Field.Contains("symbol_name"));

            Assert.Contains(ParseFail(SymbolSetBlock("on_off",
                new List<object> { "Pump01_Run" })),
                i => i.Field.Contains("symbols"));
        }

        // --------------------------------------------------------------
        // Offline catalog validation + suggestions
        // --------------------------------------------------------------

        private static List<GraphicsCatalogEntry> Catalog()
        {
            return new List<GraphicsCatalogEntry>
            {
                new GraphicsCatalogEntry { Kind = "symbol", Name = "Valve_Off", Library = "valves", LibraryFile = "valves.ctl", SourceProject = "MainProj" },
                new GraphicsCatalogEntry { Kind = "symbol", Name = "Valve_On", Library = "valves", LibraryFile = "valves.ctl", SourceProject = "MainProj" },
                new GraphicsCatalogEntry { Kind = "symbol", Name = "valve_dbf_only", Library = "valves", LibraryFile = "valves.ctl", SourceProject = "MainProj", FromSymbolDbf = true, SymbolName = "valve_dbf_only" },
                new GraphicsCatalogEntry { Kind = "symbol", Name = "Tank_1", Library = "tanks", LibraryFile = "tanks.ctl", SourceProject = "IncludeProj" },
                new GraphicsCatalogEntry { Kind = "super_genie", Name = "Pump_1", Library = "pumps", LibraryFile = "pumps.ctm", SourceProject = "IncludeProj" },
                new GraphicsCatalogEntry { Kind = "template", Name = "blank@HD1080", Library = "mainstyle", LibraryFile = "mainstyle.ctt", SourceProject = "MainProj" }
            };
        }

        [Fact]
        public void CatalogMatchIsCaseInsensitiveAndStripsCtlSuffix()
        {
            List<GraphicsCatalogEntry> catalog = Catalog();
            Assert.NotNull(SymbolSetAnimation.FindCatalogMatch(catalog, "VALVES.CTL", "valve_on"));
            Assert.NotNull(SymbolSetAnimation.FindCatalogMatch(catalog, "valves", "VALVE_DBF_ONLY"));
            Assert.NotNull(SymbolSetAnimation.FindCatalogMatch(catalog, "tanks", "Tank_1"));
            // Super Genies / templates are not Symbols for a Symbol Set.
            Assert.Null(SymbolSetAnimation.FindCatalogMatch(catalog, "pumps", "Pump_1"));
            Assert.Null(SymbolSetAnimation.FindCatalogMatch(catalog, "mainstyle", "blank@HD1080"));
            Assert.Null(SymbolSetAnimation.FindCatalogMatch(catalog, "valves", "Valve_Offf"));
            Assert.Null(SymbolSetAnimation.FindCatalogMatch(catalog, "nope", "Valve_On"));
        }

        [Fact]
        public void CatalogValidationReportsMissingSymbolWithRankedSuggestions()
        {
            SymbolSetBinding binding = ParseOk(SymbolSetBlock("on_off",
                new List<object> { "Pump01_Run" },
                SymbolFrame(0, "valves", "Valve_Offf"),
                SymbolFrame(1, "ghostlib", "Valve_On")));

            var issues = new List<SymbolSetValidationIssue>();
            Assert.False(SymbolSetAnimation.ValidateAgainstCatalog(binding, Catalog(), "symbol_set", issues));
            Assert.Equal(2, issues.Count);

            SymbolSetValidationIssue typo = issues[0];
            Assert.Equal(0, typo.StateIndex);
            Assert.Equal("valves", typo.LibraryName);
            Assert.NotEmpty(typo.Suggestions);
            Assert.Equal("Valve_Off", typo.Suggestions[0].Name);

            SymbolSetValidationIssue missingLib = issues[1];
            Assert.Equal(1, missingLib.StateIndex);
            Assert.NotEmpty(missingLib.Suggestions);
            Assert.Contains(missingLib.Suggestions, s => s.Name == "Valve_On");
        }

        [Fact]
        public void CatalogValidationPassesForKnownSymbolsAcrossIncludeChain()
        {
            SymbolSetBinding binding = ParseOk(SymbolSetBlock("multistate",
                new List<object> { "Pump01_Run" },
                SymbolFrame(0, "valves", "Valve_Off"),
                SymbolFrame(3, "tanks.ctl", "tank_1")));

            var issues = new List<SymbolSetValidationIssue>();
            Assert.True(SymbolSetAnimation.ValidateAgainstCatalog(binding, Catalog(), "symbol_set", issues));
            Assert.Empty(issues);
        }

        // --------------------------------------------------------------
        // Dispatch: place_symbol_set / set_properties.symbol_set
        // --------------------------------------------------------------

        [Fact]
        public void PlaceSymbolSetAppliesTypedDtoWithNormalizedFrames()
        {
            ToolResult result = CallMutate(MutateArgs(PlaceSymbolSetOp("on_off",
                new List<object> { "Pump01_Run" },
                SymbolFrame(0, "valves.ctl", "Valve_Off"),
                SymbolFrame(1, "valves", "Valve_On"))));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("place_symbol_set", applied.Operation);
            Assert.Equal(100, applied.X);
            Assert.Equal(120, applied.Y);
            Assert.NotNull(applied.SymbolSet);
            Assert.Equal("on_off", applied.SymbolSet.Mode);
            Assert.Equal(0, applied.SymbolSet.TypeCode);
            Assert.Equal(new[] { "Pump01_Run" }, applied.SymbolSet.Expressions);
            Assert.Equal(2, applied.SymbolSet.Symbols.Count);
            Assert.Equal("valves", applied.SymbolSet.Symbols[0].LibraryName);
            Assert.Equal("Valve_Off", applied.SymbolSet.Symbols[0].SymbolName);
        }

        [Fact]
        public void PlaceSymbolSetAcceptsIncludeChainSymbol()
        {
            ToolResult result = CallMutate(MutateArgs(PlaceSymbolSetOp("array",
                new List<object> { "Tank_Level" },
                SymbolFrame(7, "tanks", "Tank_1"))));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal(2, applied.SymbolSet.TypeCode);
        }

        [Fact]
        public void PlaceSymbolSetAcceptsSymbolDbfOnlySymbol()
        {
            ToolResult result = CallMutate(MutateArgs(PlaceSymbolSetOp("on_off",
                new List<object> { "Pump01_Run" },
                SymbolFrame(0, "valves", "valve_dbf_only"))));

            Data(result);
            Assert.Single(_bridge.AppliedMutations);
        }

        [Fact]
        public void PlaceSymbolSetMissingSymbolFailsFastWithSuggestionsAndZeroBridgeCalls()
        {
            ToolResult result = CallMutate(MutateArgs(PlaceSymbolSetOp("on_off",
                new List<object> { "Pump01_Run" },
                SymbolFrame(0, "valves", "Valve_Offf"))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Dictionary<string, object> details = ErrorDetails(result);
            List<Dictionary<string, object>> issues = Rows(details["issues"]);
            Dictionary<string, object> issue = Assert.Single(issues);
            Assert.Contains("Valve_Off", Convert.ToString(issue["message"]) + Convert.ToString(issue["suggestions"]));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
            Assert.Empty(_bridge.AppliedMutations);
            Assert.Equal(OriginalPageBytes, File.ReadAllBytes(HomeCtgPath));
        }

        [Fact]
        public void PlaceSymbolSetOutOfRangeIndexFailsWithZeroBridgeCalls()
        {
            ToolResult result = CallMutate(MutateArgs(PlaceSymbolSetOp("on_off",
                new List<object> { "Pump01_Run" },
                SymbolFrame(2, "valves", "Valve_Off"))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void PlaceSymbolSetUnresolvedExpressionWarnsButStillApplies()
        {
            ToolResult result = CallMutate(MutateArgs(PlaceSymbolSetOp("on_off",
                new List<object> { "NoSuchTagXYZ" },
                SymbolFrame(0, "valves", "Valve_Off"))));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Contains(warnings, w => Convert.ToString(w["reference"]) == "NoSuchTagXYZ");
            Assert.Single(_bridge.AppliedMutations);
        }

        [Fact]
        public void PlaceSymbolSetKnownTagAndCicodeCallDoNotWarn()
        {
            ToolResult result = CallMutate(MutateArgs(PlaceSymbolSetOp("on_off",
                new List<object> { "Pump01_Run AND DevGetBit(1)" },
                SymbolFrame(0, "valves", "Valve_Off"))));

            Dictionary<string, object> data = Data(result);
            Assert.Empty(Rows(data["warnings"]));
        }

        [Fact]
        public void SetPropertiesSymbolSetAppliesBlockAndWarnsOnExpressions()
        {
            var block = SymbolSetBlock("multistate",
                new List<object> { "Pump01_Run", "NoSuchTagXYZ" },
                SymbolFrame(0, "valves", "Valve_Off"),
                SymbolFrame(1, "valves", "Valve_On"));

            ToolResult result = CallMutate(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "symbol_set", block } })));

            Dictionary<string, object> data = Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.SymbolSet);
            Assert.Equal("multistate", applied.SymbolSet.Mode);
            Assert.Equal(1, applied.SymbolSet.TypeCode);
            Assert.Contains(applied.SymbolSet.Expressions, e => e == "NoSuchTagXYZ");
            Assert.DoesNotContain(applied.ClearedProperties, k => string.Equals(k, "symbol_set", StringComparison.OrdinalIgnoreCase));

            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Contains(warnings, w =>
                Convert.ToString(w["reference"]) == "NoSuchTagXYZ"
                && Convert.ToString(w["field"]).IndexOf("symbol_set", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public void SetPropertiesSymbolSetNullClearsAndOmitsBinding()
        {
            ToolResult result = CallMutate(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "symbol_set", null } })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Null(applied.SymbolSet);
            Assert.Contains(applied.ClearedProperties, k => string.Equals(k, "symbol_set", StringComparison.OrdinalIgnoreCase));
            Assert.False(applied.Properties.ContainsKey("symbol_set"));
        }

        [Fact]
        public void SetPropertiesSymbolSetMissingSymbolFailsOfflineWithSuggestions()
        {
            var block = SymbolSetBlock("on_off",
                new List<object> { "Pump01_Run" },
                SymbolFrame(0, "valves", "Valve_Offf"));

            ToolResult result = CallMutate(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "symbol_set", block } })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Dictionary<string, object> details = ErrorDetails(result);
            List<Dictionary<string, object>> issues = Rows(details["issues"]);
            Assert.Contains(issues, issue =>
                (Convert.ToString(issue["message"]) + Convert.ToString(issue["suggestions"])).Contains("Valve_Off"));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.AppliedMutations);
        }

        // --------------------------------------------------------------
        // Dispatch: inspect round-trip serialization (fake bridge DTO)
        // --------------------------------------------------------------

        [Fact]
        public void InspectEmitsSymbolSetOnlyWhenNonEmpty()
        {
            _bridge.PageObjects.Add(new GraphicsPageObject
            {
                AnimationNumber = 21,
                ObjectType = "Set",
                SymbolSet = new SymbolSetProperties
                {
                    Type = 0,
                    Mode = "on_off",
                    Expressions = new List<string> { "Pump01_Run", "", "", "", "" },
                    Symbols = new List<SymbolSetFrame>
                    {
                        new SymbolSetFrame { StateIndex = 0, LibraryName = "valves", SymbolName = "Valve_Off", ProjectName = "MainProj" },
                        new SymbolSetFrame { StateIndex = 1, LibraryName = "valves", SymbolName = "Valve_On", ProjectName = "MainProj" }
                    }
                }
            });
            _bridge.PageObjects.Add(new GraphicsPageObject
            {
                AnimationNumber = 22,
                ObjectType = "SquareV3"
            });
            _bridge.PageObjects.Add(new GraphicsPageObject
            {
                AnimationNumber = 23,
                ObjectType = "Set",
                SymbolSet = new SymbolSetProperties
                {
                    Type = 0,
                    Mode = "on_off",
                    Expressions = new List<string> { "", "", "", "", "" },
                    Symbols = new List<SymbolSetFrame>()
                }
            });

            ToolResult result = _registry.Dispatch("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            }, _context);

            Dictionary<string, object> data = Data(result);
            var objects = ((List<object>)data["objects"]).Cast<Dictionary<string, object>>().ToList();
            Assert.Equal(3, objects.Count);

            var symbolSet = (Dictionary<string, object>)objects[0]["symbol_set"];
            Assert.Equal("on_off", symbolSet["mode"]);
            Assert.Equal(0, symbolSet["type"]);
            var expressions = ((List<object>)symbolSet["expressions"]).Cast<object>().ToList();
            Assert.Equal("Pump01_Run", expressions[0]);
            var symbols = ((List<object>)symbolSet["symbols"]).Cast<Dictionary<string, object>>().ToList();
            Assert.Equal(2, symbols.Count);
            Assert.Equal(0, symbols[0]["state_index"]);
            Assert.Equal("valves", symbols[0]["library_name"]);
            Assert.Equal("Valve_Off", symbols[0]["symbol_name"]);

            Assert.False(objects[1].ContainsKey("symbol_set"));
            Assert.False(objects[2].ContainsKey("symbol_set"));
        }

        // --------------------------------------------------------------
        // Bridge COM translation (FakeComInvoker)
        // --------------------------------------------------------------

        private GraphicsBuilderBridge CreateBridge(FakeComInvoker invoker, FakeCitectHostEnvironment host)
        {
            return new GraphicsBuilderBridge(
                host, null, invoker, new StaComQueue(), null,
                delegate { return null; }, null, null, null, null, null, null,
                TimeSpan.Zero);
        }

        private static void ScriptAttachAndVerifyBase(FakeComInvoker invoker)
        {
            invoker.OnReturns("ProjectSelected", "qq");
            invoker.OnReturns("PageName", "Home");
            invoker.OnReturns("PageSave", null);
            invoker.OnReturns("PageSelectFirstObjectEx", null);
            invoker.OnReturns("AttributeAN", (short)11);
            invoker.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        [Fact]
        public void BridgePlaceSymbolSetDrawsPutsAndVerifiesEachFrame()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            ScriptAttachAndVerifyBase(invoker);
            invoker.OnReturns("AttributeAN", (short)55);
            invoker.OnReturns("AttributeClass", "Set");

            object[] drawArgs = null;
            object[] putArgs = null;
            var symbolPutArgs = new List<object[]>();
            invoker.On("DrawSymbolSet", delegate(object[] args)
            {
                drawArgs = args;
                return new ComInvocationResult(null, null);
            });
            invoker.On("PropertiesSymbolSetPut", delegate(object[] args)
            {
                putArgs = args;
                return new ComInvocationResult(null, null);
            });
            invoker.On("PropertiesSymbolSetSymbolPut", delegate(object[] args)
            {
                symbolPutArgs.Add(args);
                return new ComInvocationResult(null, null);
            });
            invoker.On("PropertiesSymbolSetSymbolGetEx", delegate(object[] args)
            {
                int idx = Convert.ToInt32(args[0]);
                string element = idx == 0 ? "Valve_Off" : "Valve_On";
                return new ComInvocationResult(null, new object[] { null, "MainProj", "valves", element });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(invoker, host))
            {
                SymbolSetBinding binding = ParseOk(SymbolSetBlock("on_off",
                    new List<object> { "Pump01_Run" },
                    SymbolFrame(0, "valves", "Valve_Off"),
                    SymbolFrame(1, "valves", "Valve_On")));

                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "place_symbol_set",
                        X = 100,
                        Y = 120,
                        SymbolSet = binding
                    }
                });

                Assert.True(result.Saved);
                Assert.Equal(55, result.Results[0].AnimationNumber.Value);
                Assert.Equal("Set", result.Results[0].ObjectType);
                Assert.Equal((short)100, drawArgs[0]);
                Assert.Equal((short)120, drawArgs[1]);
                Assert.Equal((short)0, putArgs[0]);
                Assert.Equal("Pump01_Run", putArgs[1]);
                Assert.Equal("", putArgs[2]);
                Assert.Equal(6, putArgs.Length);
                Assert.Equal(2, symbolPutArgs.Count);
                Assert.Equal((short)0, symbolPutArgs[0][0]);
                Assert.Equal("valves", symbolPutArgs[0][1]);
                Assert.Equal("Valve_Off", symbolPutArgs[0][2]);
                Assert.Equal((short)1, symbolPutArgs[1][0]);
                Assert.Equal(2, invoker.CallCount("PropertiesSymbolSetSymbolGetEx"));
            }
        }

        [Fact]
        public void BridgePlaceSymbolSetGetExFailureFailsBatch()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            ScriptAttachAndVerifyBase(invoker);
            invoker.OnReturns("AttributeAN", (short)55);
            invoker.OnReturns("AttributeClass", "Set");
            invoker.OnReturns("DrawSymbolSet", null);
            invoker.OnReturns("PropertiesSymbolSetPut", null);
            invoker.OnReturns("PropertiesSymbolSetSymbolPut", null);
            // ADR-0020 §3: Put silently succeeds on invalid element; GetEx fails.
            invoker.OnThrows("PropertiesSymbolSetSymbolGetEx", DispEException);

            using (GraphicsBuilderBridge bridge = CreateBridge(invoker, host))
            {
                SymbolSetBinding binding = ParseOk(SymbolSetBlock("on_off",
                    new List<object> { "Pump01_Run" },
                    SymbolFrame(0, "valves", "Valve_Off")));

                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate
                    {
                        bridge.ApplyMutationBatch("qq", "Home", new[]
                        {
                            new GraphicsPageMutation { Operation = "place_symbol_set", X = 1, Y = 2, SymbolSet = binding }
                        });
                    });

                Assert.Equal("validation_failed", ex.FailureCode.ToWireString());
                Assert.Equal(0, ex.FailedOperationIndex);
            }
        }

        [Fact]
        public void BridgePlaceSymbolSetEmptyGetExElementFailsBatch()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            ScriptAttachAndVerifyBase(invoker);
            invoker.OnReturns("AttributeAN", (short)55);
            invoker.OnReturns("AttributeClass", "Set");
            invoker.OnReturns("DrawSymbolSet", null);
            invoker.OnReturns("PropertiesSymbolSetPut", null);
            invoker.OnReturns("PropertiesSymbolSetSymbolPut", null);
            invoker.OnReturns("PropertiesSymbolSetSymbolGetEx", null, null, "MainProj", "valves", "");

            using (GraphicsBuilderBridge bridge = CreateBridge(invoker, host))
            {
                SymbolSetBinding binding = ParseOk(SymbolSetBlock("on_off",
                    new List<object> { "Pump01_Run" },
                    SymbolFrame(0, "valves", "Valve_Off")));

                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate
                    {
                        bridge.ApplyMutationBatch("qq", "Home", new[]
                        {
                            new GraphicsPageMutation { Operation = "place_symbol_set", X = 1, Y = 2, SymbolSet = binding }
                        });
                    });

                Assert.Equal("validation_failed", ex.FailureCode.ToWireString());
            }
        }

        [Fact]
        public void BridgeSetPropertiesSymbolSetOnNonSetFailsValidation()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            ScriptAttachAndVerifyBase(invoker);
            invoker.OnReturns("PageSelectObject", null);
            invoker.OnReturns("AttributeClass", "Button");
            invoker.OnReturns("PropertiesSymbolSetPut", null);

            using (GraphicsBuilderBridge bridge = CreateBridge(invoker, host))
            {
                SymbolSetBinding binding = ParseOk(SymbolSetBlock("on_off",
                    new List<object> { "Pump01_Run" },
                    SymbolFrame(0, "valves", "Valve_Off")));

                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate
                    {
                        bridge.ApplyMutationBatch("qq", "Home", new[]
                        {
                            new GraphicsPageMutation
                            {
                                Operation = "set_properties",
                                AnimationNumber = 11,
                                SymbolSet = binding,
                                Properties = new Dictionary<string, object> { { "an", 11 } }
                            }
                        });
                    });

                Assert.Equal("validation_failed", ex.FailureCode.ToWireString());
                Assert.Equal(0, invoker.CallCount("PropertiesSymbolSetPut"));
            }
        }

        [Fact]
        public void BridgeSetPropertiesSymbolSetOnSetPutsAndVerifies()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            ScriptAttachAndVerifyBase(invoker);
            invoker.OnReturns("PageSelectObject", null);
            invoker.OnReturns("AttributeClass", "Set");
            invoker.OnReturns("PropertiesSymbolSetPut", null);
            invoker.OnReturns("PropertiesSymbolSetSymbolPut", null);
            invoker.On("PropertiesSymbolSetSymbolGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { null, "MainProj", "tanks", "Tank_1" });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(invoker, host))
            {
                SymbolSetBinding binding = ParseOk(SymbolSetBlock("array",
                    new List<object> { "Tank_Level" },
                    SymbolFrame(7, "tanks", "Tank_1")));

                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        SymbolSet = binding
                    }
                });

                Assert.True(result.Saved);
                Assert.Equal(1, invoker.CallCount("PropertiesSymbolSetPut"));
                Assert.Equal(1, invoker.CallCount("PropertiesSymbolSetSymbolPut"));
                Assert.Equal(1, invoker.CallCount("PropertiesSymbolSetSymbolGetEx"));
            }
        }

        [Fact]
        public void BridgeClearSymbolSetProbesPopulatedSlotsOnlyThenResets()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            ScriptAttachAndVerifyBase(invoker);
            invoker.OnReturns("PageSelectObject", null);
            invoker.OnReturns("AttributeClass", "Set");
            // Current binding: on_off (range 0..1) with both frames assigned.
            invoker.OnReturns("PropertiesSymbolSetGet", null, (short)0, "Pump01_Run", "", "", "", "");
            invoker.On("PropertiesSymbolSetSymbolGetEx", delegate(object[] args)
            {
                int idx = Convert.ToInt32(args[0]);
                string element = idx == 0 ? "Valve_Off" : "Valve_On";
                return new ComInvocationResult(null, new object[] { null, "MainProj", "valves", element });
            });
            var symbolPutArgs = new List<object[]>();
            object[] putArgs = null;
            invoker.On("PropertiesSymbolSetSymbolPut", delegate(object[] args)
            {
                symbolPutArgs.Add(args);
                return new ComInvocationResult(null, null);
            });
            invoker.On("PropertiesSymbolSetPut", delegate(object[] args)
            {
                putArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(invoker, host))
            {
                GraphicsMutationBatchResult result = bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "symbol_set" }
                    }
                });

                Assert.True(result.Saved);
                // Probe range follows current on_off mode: exactly 2 probes, not 256.
                Assert.Equal(2, invoker.CallCount("PropertiesSymbolSetSymbolGetEx"));
                Assert.Equal(2, symbolPutArgs.Count);
                Assert.All(symbolPutArgs, args =>
                {
                    Assert.Equal("", args[1]);
                    Assert.Equal("", args[2]);
                });
                Assert.Equal((short)0, putArgs[0]);
                Assert.Equal("", putArgs[1]);
                Assert.Equal("", putArgs[5]);
            }
        }

        [Fact]
        public void BridgeClearSymbolSetOnNonSetFailsValidation()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            ScriptAttachAndVerifyBase(invoker);
            invoker.OnReturns("PageSelectObject", null);
            invoker.OnReturns("AttributeClass", "SquareV3");

            using (GraphicsBuilderBridge bridge = CreateBridge(invoker, host))
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate
                    {
                        bridge.ApplyMutationBatch("qq", "Home", new[]
                        {
                            new GraphicsPageMutation
                            {
                                Operation = "set_properties",
                                AnimationNumber = 11,
                                ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "symbol_set" }
                            }
                        });
                    });

                Assert.Equal("validation_failed", ex.FailureCode.ToWireString());
                Assert.Equal(0, invoker.CallCount("PropertiesSymbolSetGet"));
                Assert.Equal(0, invoker.CallCount("PropertiesSymbolSetSymbolPut"));
            }
        }

        [Fact]
        public void BridgeInspectReadsSymbolSetOnlyOnSetClass()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            invoker.OnReturns("ProjectSelected", "qq");
            invoker.OnReturns("PageName", "Home");
            invoker.OnSequence("PageSelectFirstObjectEx", FakeComInvoker.Returns(null));
            invoker.OnSequence("AttributeAN", FakeComInvoker.Returns((short)21), FakeComInvoker.Returns((short)22));
            invoker.OnSequence("AttributeClass", FakeComInvoker.Returns("Set"), FakeComInvoker.Returns("SquareV3"));
            invoker.OnSequence("PageSelectNextObjectEx",
                FakeComInvoker.Returns(null),
                FakeComInvoker.Throws(DispEException));
            invoker.OnReturns("PropertiesSymbolSetGet", null, (short)0, "Pump01_Run", "", "", "", "");
            invoker.On("PropertiesSymbolSetSymbolGetEx", delegate(object[] args)
            {
                int idx = Convert.ToInt32(args[0]);
                string element = idx == 0 ? "Valve_Off" : "Valve_On";
                return new ComInvocationResult(null, new object[] { null, "MainProj", "valves", element });
            });

            using (GraphicsBuilderBridge bridgeName = CreateBridge(invoker, host))
            {
                IReadOnlyList<GraphicsPageObject> objects = bridgeName.EnumeratePageObjects("qq", "Home");

                Assert.Equal(2, objects.Count);
                Assert.NotNull(objects[0].SymbolSet);
                Assert.Equal(0, objects[0].SymbolSet.Type);
                Assert.Equal("on_off", objects[0].SymbolSet.Mode);
                Assert.Equal("Pump01_Run", objects[0].SymbolSet.Expressions[0]);
                Assert.Equal(2, objects[0].SymbolSet.Symbols.Count);
                Assert.Equal(1, objects[0].SymbolSet.Symbols[1].StateIndex);
                Assert.Equal("Valve_On", objects[0].SymbolSet.Symbols[1].SymbolName);
                Assert.Null(objects[1].SymbolSet);
                // on_off range 0..1: exactly 2 probes, none for the SquareV3 object.
                Assert.Equal(2, invoker.CallCount("PropertiesSymbolSetSymbolGetEx"));
                Assert.Equal(1, invoker.CallCount("PropertiesSymbolSetGet"));
            }
        }

        [Fact]
        public void BridgeInspectUnassignedArraySlotIsNoFrameNotError()
        {
            var invoker = new FakeComInvoker();
            var host = new FakeCitectHostEnvironment();
            invoker.OnReturns("ProjectSelected", "qq");
            invoker.OnReturns("PageName", "Home");
            invoker.OnReturns("PageSelectFirstObjectEx", null);
            invoker.OnReturns("AttributeAN", (short)31);
            invoker.OnReturns("AttributeClass", "Set");
            invoker.OnThrows("PageSelectNextObjectEx", DispEException);
            invoker.OnReturns("PropertiesSymbolSetGet", null, (short)2, "Tank_Level", "", "", "", "");
            invoker.On("PropertiesSymbolSetSymbolGetEx", delegate(object[] args)
            {
                int idx = Convert.ToInt32(args[0]);
                if (idx == 3)
                {
                    return new ComInvocationResult(null, new object[] { null, "IncludeProj", "tanks", "Tank_1" });
                }

                throw new ComInvocationException("PropertiesSymbolSetSymbolGetEx", DispEException);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge(invoker, host))
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.NotNull(obj.SymbolSet);
                Assert.Equal("array", obj.SymbolSet.Mode);
                SymbolSetFrame frame = Assert.Single(obj.SymbolSet.Symbols);
                Assert.Equal(3, frame.StateIndex);
                Assert.Equal("tanks", frame.LibraryName);
                Assert.Equal("Tank_1", frame.SymbolName);
                Assert.Equal("IncludeProj", frame.ProjectName);
            }
        }
    }
}
