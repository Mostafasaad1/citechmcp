using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for <c>mutate_graphics_page</c> (ticket #15)
    /// through the dispatch boundary against temp Main -&gt; Include
    /// fixture Projects (crafted variable/equip tables, a real
    /// <c>Home.ctg</c> byte payload, and the fake Builder bridge).
    /// The running user Builder session and the real install are
    /// never touched; rollback assertions compare temp-file bytes.
    /// </summary>
    public sealed class GraphicsMutationToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";

        private static readonly byte[] OriginalPageBytes = { 1, 2, 3, 4, 5 };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public GraphicsMutationToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpGraphicsMutationTests-" + Guid.NewGuid().ToString("N"));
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
            SeedMotorGenie();

            _registry = new ToolRegistry();
            _registry.Register(MutateGraphicsPageTool.CreateDefinition());
            _registry.Register(InspectGenieTool.CreateDefinition());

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
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        // --------------------------------------------------------------
        // Fixture projects
        // --------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();

            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            File.Copy(Path.Combine(fixture, "pages.DBF"), ProjectFile(mainDir, "PAGES.DBF"));
            RewriteTable(mainDir, "PAGES.DBF",
                Row(
                    Tuple.Create("NAME", "Home"),
                    Tuple.Create("TITLE", "Home Page")));
            File.Copy(Path.Combine(fixture, "variable.DBF"), ProjectFile(mainDir, "variable.DBF"));
            RewriteTable(mainDir, "variable.DBF",
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On", "Pump run"),
                VarRow("Tank_Level", "REAL", "DISK_PLC", "I10", "Cluster1", "", "Level", "Tank level"));
            File.Copy(Path.Combine(fixture, "equip.DBF"), ProjectFile(mainDir, "equip.DBF"));
            RewriteTable(mainDir, "equip.DBF",
                Row(Tuple.Create("NAME", "Plant")),
                Row(Tuple.Create("NAME", "Plant.Bottler.Filler")));
            File.WriteAllBytes(ProjectFile(mainDir, "Home.ctg"), (byte[])OriginalPageBytes.Clone());
            File.WriteAllBytes(ProjectFile(mainDir, "mylib.ctl"), new byte[] { 9, 9 });
            WriteIncludeDbf(mainDir, IncludeProject);

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            File.Copy(Path.Combine(fixture, "variable.DBF"), ProjectFile(includeDir, "variable.DBF"));
            RewriteTable(includeDir, "variable.DBF",
                VarRow("IncludeOnlyTag", "DIGITAL", "IncDevice", "D10", "Cluster1", "", "", "include only"));
            File.Copy(Path.Combine(fixture, "equip.DBF"), ProjectFile(includeDir, "equip.DBF"));
            RewriteTable(includeDir, "equip.DBF",
                Row(Tuple.Create("NAME", "IncEquip.Area")));
            WriteIncludeDbf(includeDir);
        }

        private static Dictionary<string, string> Row(params Tuple<string, string>[] fields)
        {
            Dictionary<string, string> row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string> field in fields)
            {
                row[field.Item1] = field.Item2;
            }

            return row;
        }

        private static Dictionary<string, string> VarRow(
            string name, string type, string unit, string address, string cluster,
            string equip, string item, string comment)
        {
            return Row(
                Tuple.Create("NAME", name),
                Tuple.Create("TYPE", type),
                Tuple.Create("UNIT", unit),
                Tuple.Create("ADDR", address),
                Tuple.Create("CLUSTER", cluster),
                Tuple.Create("EQUIP", equip),
                Tuple.Create("ITEM", item),
                Tuple.Create("COMMENT", comment));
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
            File.WriteAllBytes(
                Path.Combine(projectDirectory, "INCLUDE.DBF"),
                CraftIncludeBytes(includeNames.ToList()));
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
            for (int i = Math.Min(bytes.Length, width); i < width; i++)
            {
                stream.WriteByte((byte)' ');
            }
        }

        private static string LocateFixtureDirectory()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                string candidate = Path.Combine(directory, "tests", "CitechMcp.Tests", "Fixtures", "minimal-project");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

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
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private string HomeCtgPath
        {
            get { return ProjectFile(ProjectDir(MainProject), "Home.ctg"); }
        }

        private ToolResult Call(Dictionary<string, object> arguments)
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

        private void SeedMotorGenie()
        {
            _bridge.GenieSchemas["Motor1"] = new GenieSchema
            {
                GenieName = "Motor1",
                LibraryName = "mylib",
                SourceProject = MainProject,
                SubstitutionParameters = new List<string> { "Tag", "MotorTag" },
                Parameters = new List<GenieParameter>
                {
                    new GenieParameter { Name = "Tag", DefaultValue = string.Empty },
                    new GenieParameter { Name = "MotorTag", DefaultValue = "Pump01" }
                }
            };
        }

        private static Dictionary<string, object> Op(params object[] keysAndValues)
        {
            var op = new Dictionary<string, object>();
            for (int i = 0; i < keysAndValues.Length; i += 2)
            {
                op[(string)keysAndValues[i]] = keysAndValues[i + 1];
            }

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

        private Dictionary<string, object> PlaceGenieOp(string motorTagValue)
        {
            return Op(
                "kind", "place_genie",
                "library_name", "mylib",
                "genie_name", "Motor1",
                "x", 120,
                "y", 80,
                "substitutions", new Dictionary<string, object> { { "MotorTag", motorTagValue } });
        }

        // --------------------------------------------------------------
        // Runtime Lockout exemption (ticket #19)
        // --------------------------------------------------------------

        [Fact]
        public void Mutate_RuntimeRunningDoesNotBlock()
        {
            // Graphics writes operate through the Builder session itself
            // and must NOT check runtime_lockout.
            _host.RuntimeRunning = true;

            ToolResult result = Call(MutateArgs(PlaceGenieOp("Pump01")));
            Data(result);

            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("Motor1", applied.ItemName);
            Assert.True(_bridge.BatchCallCount >= 1);
        }

        // --------------------------------------------------------------
        // Pre-validation (zero Builder calls)
        // --------------------------------------------------------------

        [Fact]
        public void UnknownOperationKindFailsPreValidationWithZeroBridgeCalls()
        {
            ToolResult result = Call(MutateArgs(Op("kind", "explode")));

            Assert.Equal("validation_failed", ErrorCode(result));
            Dictionary<string, object> details = ErrorDetails(result);
            List<Dictionary<string, object>> issues = Rows(details["issues"]);
            Assert.Single(issues);
            Assert.Equal(0, issues[0]["operation_index"]);
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Equal(0, _bridge.ProbeCallCount);
            Assert.Empty(_bridge.CallLog);
            Assert.Equal(OriginalPageBytes, File.ReadAllBytes(HomeCtgPath));
        }

        [Fact]
        public void UnknownPrimitiveFailsPreValidationWithZeroBridgeCalls()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_primitive", "primitive_type", "star", "x", 10, "y", 10)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void UnknownPropertyFailsPreValidationWithZeroBridgeCalls()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "rotation", 90 } })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void BadSubstitutionParamFailsValidationWithZeroMutationCalls()
        {
            // Pre-seed the Genie schema cache via inspect_graphics path
            // (inspect_genie shares the ToolContext cache), then assert
            // the mutation makes no further probe/mutation bridge calls.
            ToolResult inspected = _registry.Dispatch("inspect_genie", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "genie_name", "Motor1" },
                { "library_name", "mylib" }
            }, _context);
            Assert.True(inspected.Ok, inspected.Error != null ? inspected.Error.Message : "inspect failed");
            _bridge.CallLog.Clear();

            Dictionary<string, object> badOp = Op(
                "kind", "place_genie",
                "library_name", "mylib",
                "genie_name", "Motor1",
                "x", 120,
                "y", 80,
                "substitutions", new Dictionary<string, object> { { "Nope", "Pump01_Run" } });
            ToolResult result = Call(MutateArgs(badOp));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Equal(0, _bridge.ProbeCallCount);
            Assert.Equal(0, _bridge.PageSaveCallCount);
        }

        // --------------------------------------------------------------
        // Explicit library_project_name (Phase I)
        // --------------------------------------------------------------

        [Fact]
        public void PlaceGenieWithExplicitLibraryProjectRecordsSourceCoordinates()
        {
            string exampleDir = ProjectDir("ExampleSrc");
            Directory.CreateDirectory(exampleDir);
            File.WriteAllBytes(Path.Combine(exampleDir, "BOILER.ctl"), new byte[] { 7, 7 });
            _host.Projects["ExampleSrc"] = exampleDir;
            _bridge.GenieSchemas["Smoke"] = new GenieSchema
            {
                GenieName = "Smoke",
                LibraryName = "BOILER",
                SourceProject = "ExampleSrc",
                SubstitutionParameters = new List<string> { "Tag" },
                Parameters = new List<GenieParameter>
                {
                    new GenieParameter { Name = "Tag", DefaultValue = "Pump01_Run" }
                }
            };

            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_genie",
                "library_name", "BOILER",
                "library_project_name", "ExampleSrc",
                "genie_name", "Smoke",
                "x", 120,
                "y", 80,
                "substitutions", new Dictionary<string, object> { { "Tag", "Pump01_Run" } })));

            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Message);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("ExampleSrc", applied.LibraryProjectName);
            Assert.Equal("BOILER", applied.LibraryName);
            Assert.Equal("Smoke", applied.ItemName);
        }

        [Fact]
        public void PlaceGenieWithUnknownLibraryProjectRejectedBeforeAnyBridgeCall()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_genie",
                "library_name", "BOILER",
                "library_project_name", "NoSuchProj",
                "genie_name", "Smoke",
                "x", 120,
                "y", 80,
                "substitutions", new Dictionary<string, object> { { "Tag", "Pump01_Run" } })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Dictionary<string, object> details = ErrorDetails(result);
            List<Dictionary<string, object>> issues = Rows(details["issues"]);
            Assert.Contains(issues, issue =>
                Convert.ToString(issue["field"]) == "library_project_name");
            Assert.Equal(0, _bridge.ProbeCallCount);
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
            Assert.Empty(_bridge.AppliedMutations);
            Assert.Equal(OriginalPageBytes, File.ReadAllBytes(HomeCtgPath));
        }

        [Fact]
        public void PlaceSymbolWithExplicitLibraryProjectRecordsSourceCoordinates()
        {
            string exampleDir = ProjectDir("ExampleSrc");
            Directory.CreateDirectory(exampleDir);
            _host.Projects["ExampleSrc"] = exampleDir;

            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_symbol",
                "library_name", "BOILER",
                "library_project_name", "ExampleSrc",
                "symbol_name", "SmokeSym",
                "x", 10,
                "y", 20)));

            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Message);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("ExampleSrc", applied.LibraryProjectName);
            Assert.Equal("BOILER", applied.LibraryName);
            Assert.Equal("SmokeSym", applied.ItemName);
        }

        [Fact]
        public void PlaceGenieExplicitSourceProbesWithoutAttachMismatch()
        {
            // Phase I: the cross-project source probe is read-only and
            // must not attach-verify the source project (Builder has
            // the TARGET project open; probing Example must not fail
            // builder_project_mismatch).
            string exampleDir = ProjectDir("ExampleSrc");
            Directory.CreateDirectory(exampleDir);
            File.WriteAllBytes(Path.Combine(exampleDir, "BOILER.ctl"), new byte[] { 7, 7 });
            _host.Projects["ExampleSrc"] = exampleDir;
            _bridge.OpenProjectOverride = MainProject;
            _bridge.GenieSchemas["Smoke"] = new GenieSchema
            {
                GenieName = "Smoke",
                LibraryName = "BOILER",
                SourceProject = "ExampleSrc",
                SubstitutionParameters = new List<string> { "Tag" },
                Parameters = new List<GenieParameter>
                {
                    new GenieParameter { Name = "Tag", DefaultValue = "Pump01_Run" }
                }
            };

            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_genie",
                "library_name", "BOILER",
                "library_project_name", "ExampleSrc",
                "genie_name", "Smoke",
                "x", 120,
                "y", 80,
                "substitutions", new Dictionary<string, object> { { "Tag", "Pump01_Run" } })));

            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Message);
            Assert.Contains("ProbeGenieSchemaInSourceProject", _bridge.CallLog);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("ExampleSrc", applied.LibraryProjectName);
        }

        [Fact]
        public void SuperGenieKindIsRejectedAtValidation()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_super_genie",
                "library_name", "faceplat",
                "genie_name", "sg1_itune",
                "x", 10,
                "y", 10)));

            Assert.Equal("validation_failed", ErrorCode(result));
            List<Dictionary<string, object>> issues = Rows(ErrorDetails(result)["issues"]);
            Assert.Contains(issues, issue => Convert.ToString(issue["message"]).Contains("Super Genie"));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void WidthOnPlaceGenieIsRejectedPreValidation()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "place_genie",
                "library_name", "mylib",
                "genie_name", "Motor1",
                "x", 120,
                "y", 80,
                "width", 200)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
        }

        // --------------------------------------------------------------
        // Successful batches
        // --------------------------------------------------------------

        [Fact]
        public void PlaceGenieSucceedsReturnsAnAndSavesWithBackup()
        {
            ToolResult result = Call(MutateArgs(PlaceGenieOp("Pump01_Run")));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> applied = Rows(data["applied"]);
            Assert.Single(applied);
            Assert.Equal(100, applied[0]["an"]);
            Assert.Equal(1, _bridge.PageSaveCallCount);
            Assert.Equal(1, _bridge.BatchCallCount);
            Assert.False(string.IsNullOrEmpty(Convert.ToString(data["operation_id"])));
            Assert.False(string.IsNullOrEmpty(Convert.ToString(data["backup_id"])));
            List<object> backups = (List<object>)data["backups"];
            Assert.Single(backups);
            string backupPath = Convert.ToString(backups[0]);
            Assert.True(File.Exists(backupPath), "page snapshot backup should exist: " + backupPath);
            Assert.Contains("pages", backupPath);
            Assert.Equal(OriginalPageBytes, File.ReadAllBytes(backupPath));
            Assert.Empty((List<object>)data["warnings"]);
        }

        [Fact]
        public void PlaceSymbolAndPrimitivesSucceedInOneBatch()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "place_symbol", "library_name", "mylib", "symbol_name", "PumpSymbol", "x", 10, "y", 20),
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 50, "y", 60, "width", 200, "height", 80),
                Op("kind", "place_primitive", "primitive_type", "text", "x", 70, "y", 90, "text", "Hello"),
                Op("kind", "place_primitive", "primitive_type", "button", "x", 30, "y", 40, "text", "Start"),
                Op("kind", "place_primitive", "primitive_type", "number_display", "x", 15, "y", 25)));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> applied = Rows(data["applied"]);
            Assert.Equal(5, applied.Count);
            Assert.Equal(100, applied[0]["an"]);
            Assert.Equal(101, applied[1]["an"]);
            Assert.Equal(102, applied[2]["an"]);
            Assert.Equal(103, applied[3]["an"]);
            Assert.Equal(104, applied[4]["an"]);
            Assert.Equal(5, _bridge.AppliedMutations.Count);
            Assert.Equal(1, _bridge.PageSaveCallCount);
        }

        /// <summary>
        /// Ticket #17 Phase M (live-exposed): a horizontal line_pipe has
        /// height 0 (the production default); an explicit height=0 must
        /// pass pre-validation exactly like the omitted form.
        /// </summary>
        [Fact]
        public void LinePipeExplicitZeroHeightAccepted()
        {
            ToolResult result = Call(MutateArgs(
                Op("kind", "place_primitive", "primitive_type", "line_pipe", "x", 420, "y", 120, "width", 100, "height", 0),
                Op("kind", "place_primitive", "primitive_type", "ellipse", "x", 420, "y", 260, "width", 120, "height", 60)));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> applied = Rows(data["applied"]);
            Assert.Equal(2, applied.Count);
            Assert.Equal(0, _bridge.AppliedMutations[0].Height);
        }

        [Fact]
        public void SetPropertiesAndDeleteSucceed()
        {
            ToolResult result = Call(MutateArgs(
                Op(
                    "kind", "set_properties",
                    "an", 11,
                    "properties", new Dictionary<string, object>
                    {
                        { "fill_color", 5 },
                        { "display_value", "Pump01_Run" }
                    }),
                Op("kind", "delete_objects", "ans", new List<object> { 12, 13 })));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> applied = Rows(data["applied"]);
            Assert.Equal(2, applied.Count);
            Assert.Equal(11, applied[0]["an"]);
            List<object> deletedAns = (List<object>)applied[1]["ans"];
            Assert.Equal(new object[] { 12, 13 }, deletedAns.ToArray());
        }

        // --------------------------------------------------------------
        // Rollback
        // --------------------------------------------------------------

        [Fact]
        public void MidBatchFailureRollsBackByteIdenticalAndReloads()
        {
            _bridge.BatchOperationHook = delegate(int index)
            {
                if (index == 0)
                {
                    File.WriteAllBytes(HomeCtgPath, new byte[] { 99, 99, 99 });
                }
            };
            _bridge.BatchFailureAtIndex = 1;
            _bridge.BatchFailure = new ToolException(
                ToolErrorCode.InternalError, "fake op 2 boom", null);

            ToolResult result = Call(MutateArgs(
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 10),
                Op("kind", "place_primitive", "primitive_type", "ellipse", "x", 20, "y", 20),
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 30, "y", 30)));

            Assert.Equal("internal_error", ErrorCode(result));
            Dictionary<string, object> details = ErrorDetails(result);
            Assert.Equal(new object[] { 0 }, ((List<object>)details["applied_then_rolled_back"]).ToArray());
            Assert.Equal(1, details["failed_operation_index"]);
            Assert.False(string.IsNullOrEmpty(Convert.ToString(details["backup_id"])));
            Assert.True((bool)details["rolled_back"]);
            Assert.Equal(OriginalPageBytes, File.ReadAllBytes(HomeCtgPath));
            Assert.Contains("Home", _bridge.ReloadedPages);
            Assert.True(_bridge.ReloadCallCount >= 1);
        }

        [Fact]
        public void RollbackFailureIsInternalErrorWithBackupIdForManualRestore()
        {
            _bridge.BatchOperationHook = delegate(int index)
            {
                if (index == 0)
                {
                    File.WriteAllBytes(HomeCtgPath, new byte[] { 77 });
                }
            };
            _bridge.BatchFailureAtIndex = 1;
            _bridge.BatchFailure = new ToolException(
                ToolErrorCode.InternalError, "fake op 2 boom", null);
            _bridge.ReloadFailure = new ToolException(
                ToolErrorCode.InternalError, "reload boom", null);

            ToolResult result = Call(MutateArgs(
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 10),
                Op("kind", "place_primitive", "primitive_type", "ellipse", "x", 20, "y", 20)));

            Assert.Equal("internal_error", ErrorCode(result));
            Dictionary<string, object> details = ErrorDetails(result);
            Assert.True((bool)details["rollback_failed"]);
            Assert.False((bool)details["rolled_back"]);
            Assert.True((bool)details["bytes_restored"]);
            Assert.False(string.IsNullOrEmpty(Convert.ToString(details["backup_id"])));
            Assert.Equal(new object[] { 0 }, ((List<object>)details["applied_then_rolled_back"]).ToArray());
            // Bytes were restored before the failed reload.
            Assert.Equal(OriginalPageBytes, File.ReadAllBytes(HomeCtgPath));
        }

        // --------------------------------------------------------------
        // Wiring warnings (ADR 0004)
        // --------------------------------------------------------------

        [Fact]
        public void UnresolvedTagInDisplayValueWarnsWithoutFailing()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "display_value", "GhostTag + 1" } })));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Single(warnings);
            Assert.Equal("unresolved_reference", warnings[0]["kind"]);
            Assert.Equal("GhostTag", warnings[0]["reference"]);
            Assert.Equal("display_value", warnings[0]["field"]);
            Assert.Equal(0, warnings[0]["operation_index"]);
        }

        [Fact]
        public void FunctionCallAndQuotedLiteralDoNotWarn()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object>
                {
                    { "display_value", "BitAnd(Pump01_Run, 4)" },
                    { "touch_cicode", "\"GhostTag\"" }
                })));

            Dictionary<string, object> data = Data(result);
            Assert.Empty((List<object>)data["warnings"]);
        }

        [Fact]
        public void ResolvedTagEquipmentAndIncludeChainNamesDoNotWarn()
        {
            ToolResult result = Call(MutateArgs(
                Op(
                    "kind", "set_properties",
                    "an", 11,
                    "properties", new Dictionary<string, object>
                    {
                        { "display_value", "Pump01_Run + Plant.Bottler.Filler + IncludeOnlyTag + IncEquip.Area" }
                    }),
                PlaceGenieOp("Tank_Level")));

            Dictionary<string, object> data = Data(result);
            Assert.Empty((List<object>)data["warnings"]);
        }

        [Fact]
        public void UnresolvedSubstitutionValueWarns()
        {
            ToolResult result = Call(MutateArgs(PlaceGenieOp("GhostTag")));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Single(warnings);
            Assert.Equal("GhostTag", warnings[0]["reference"]);
            Assert.Equal("substitutions.MotorTag", warnings[0]["field"]);
        }

        [Fact]
        public void UnresolvedAlarmIndicatorEquipmentWarns()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "alarm_indicator", "Plant.Ghost" } })));

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Single(warnings);
            Assert.Equal("Plant.Ghost", warnings[0]["reference"]);
            Assert.Equal("alarm_indicator", warnings[0]["field"]);
        }

        // --------------------------------------------------------------
        // Guards and propagation
        // --------------------------------------------------------------

        [Fact]
        public void SystemProjectIsBlocked()
        {
            Dictionary<string, object> arguments = MutateArgs(
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 10));
            arguments["project_name"] = "System";

            ToolResult result = Call(arguments);

            Assert.Equal("system_project_readonly", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void WriteLockHeldFailsFast()
        {
            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, MainProject, out owner))
            {
                Assert.NotNull(held);
                ToolResult result = Call(MutateArgs(
                    Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 10)));

                Assert.Equal("validation_failed", ErrorCode(result));
                Assert.Equal("project_write_lock_held", ErrorDetails(result)["reason"]);
                Assert.Equal(0, _bridge.BatchCallCount);
            }
        }

        [Fact]
        public void MissingPageFailsNotFoundBeforeBackupOrBatch()
        {
            Dictionary<string, object> arguments = MutateArgs(
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 10));
            arguments["page_name"] = "MissingPage";

            ToolResult result = Call(arguments);

            Assert.Equal("not_found", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void BuilderMismatchPropagates()
        {
            _bridge.OpenProjectOverride = "OtherProj";

            ToolResult result = Call(MutateArgs(
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 10)));

            Assert.Equal("builder_project_mismatch", ErrorCode(result));
            Assert.Equal(OriginalPageBytes, File.ReadAllBytes(HomeCtgPath));
        }

        [Fact]
        public void BuilderModalPropagates()
        {
            _bridge.ModalDialog = new ModalDialogInfo { Title = "Citect Graphics Builder", Text = "Save changes?" };

            ToolResult result = Call(MutateArgs(
                Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 10, "y", 10)));

            Assert.Equal("builder_modal_dialog", ErrorCode(result));
            Assert.Equal(OriginalPageBytes, File.ReadAllBytes(HomeCtgPath));
        }

        // --------------------------------------------------------------
        // TrueColor static colours + explicit-null tracking (ticket #44)
        // --------------------------------------------------------------

        [Fact]
        public void TrueColorHexFillColorAcceptedAndTypedOnMutationDto()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "fill_color", "#a0b1c2" } })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.FillColorValue);
            Assert.False(applied.FillColorValue.IsPalette);
            Assert.Equal("#A0B1C2", applied.FillColorValue.Hex);
            Assert.Equal(0x00A0B1C2, applied.FillColorValue.OnRgb);
            Assert.Equal("#A0B1C2", applied.Properties["fill_color"]);
        }

        [Fact]
        public void FlashingColourObjectAcceptedForLineAndText()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object>
                {
                    {
                        "line_color", new Dictionary<string, object>
                        {
                            { "color", "#FF0000" },
                            { "flash_color", "#00FF00" }
                        }
                    },
                    {
                        "text_color", new Dictionary<string, object>
                        {
                            { "color", "#112233" },
                            { "off_color", "#445566" }
                        }
                    }
                })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.LineColorValue.IsFlashing);
            Assert.Equal("#00FF00", applied.LineColorValue.FlashHex);
            Assert.True(applied.TextColorValue.IsFlashing);
            Assert.Equal(0x00445566, applied.TextColorValue.OffRgb);
        }

        [Fact]
        public void LegacyPaletteIntegerPreservedExactly()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "fill_color", 5 } })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.FillColorValue.IsPalette);
            Assert.Equal(5, applied.FillColorValue.PaletteIndex);
            Assert.Equal(5, applied.Properties["fill_color"]);
        }

        [Theory]
        [InlineData("#GGGGGG")]
        [InlineData("")]
        [InlineData(256)]
        [InlineData(-1)]
        [InlineData(true)]
        public void InvalidStaticColourValuesFailValidationWithZeroBridgeCalls(object badValue)
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "fill_color", badValue } })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
            Assert.Empty(_bridge.AppliedMutations);
        }

        [Fact]
        public void ColourObjectUnknownPropertyAndConflictingFlashFail()
        {
            ToolResult unknown = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object>
                {
                    {
                        "fill_color", new Dictionary<string, object>
                        {
                            { "color", "#112233" },
                            { "sparkle", "#445566" }
                        }
                    }
                })));
            Assert.Equal("validation_failed", ErrorCode(unknown));
            Assert.Equal(0, _bridge.BatchCallCount);

            ToolResult conflict = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object>
                {
                    {
                        "text_color", new Dictionary<string, object>
                        {
                            { "color", "#112233" },
                            { "flash_color", "#445566" },
                            { "off_color", "#778899" }
                        }
                    }
                })));
            Assert.Equal("validation_failed", ErrorCode(conflict));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.AppliedMutations);
        }

        [Theory]
        [InlineData("symbol_set")]
        [InlineData("fill_color_animation")]
        [InlineData("fill_level")]
        [InlineData("display_states")]
        [InlineData("movement")]
        [InlineData("scaling")]
        [InlineData("rotation")]
        [InlineData("slider")]
        [InlineData("touch")]
        [InlineData("access")]
        public void ExplicitNullAnimationKeyIsTrackedAsCleared(string animationKey)
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object>
                {
                    { animationKey, null },
                    { "fill_color", 5 }
                })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Contains(applied.ClearedProperties, key => string.Equals(key, animationKey, StringComparison.OrdinalIgnoreCase));
            Assert.False(applied.Properties.ContainsKey(animationKey));
            Assert.Equal(5, applied.Properties["fill_color"]);
        }

        [Fact]
        public void OmittedAnimationKeysArePreservedNotCleared()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "fill_color", 5 } })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.ClearedProperties);
            Assert.Empty(applied.ClearedProperties);
        }

        [Fact]
        public void ExplicitNullOnlyAnimationClearIsAccepted()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "movement", null } })));

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Contains("movement", applied.ClearedProperties);
            Assert.Empty(applied.Properties);
        }

        [Fact]
        public void ExplicitNullLegacyPropertyStillFailsValidation()
        {
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object> { { "fill_color", null } })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.AppliedMutations);
        }

        [Fact]
        public void InvalidAnimationPayloadRejectedBeforeTouchingBuilder()
        {
            // All 10 V3.1 animation slices (#45/#46/#47) have landed;
            // malformed animation payloads still fail fast at validation
            // with zero Builder calls.
            ToolResult result = Call(MutateArgs(Op(
                "kind", "set_properties",
                "an", 11,
                "properties", new Dictionary<string, object>
                {
                    {
                        "fill_level", new Dictionary<string, object>
                        {
                            { "expression", "Tank_Level" },
                            { "direction", "diagonal" }
                        }
                    }
                })));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.AppliedMutations);
        }
    }
}
