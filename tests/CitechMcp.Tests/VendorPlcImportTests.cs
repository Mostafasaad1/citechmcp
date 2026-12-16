using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using CitechMcp.Server;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Vendor PLC export ingestion tests for <c>import_io_list</c>
    /// (Issue #79, V4.1 Track 2): Rockwell .L5X and Siemens TIA Portal
    /// CSV/XML through the dispatch boundary against temp fixture copies.
    /// Strictly offline: fake host environment, temp dirs only.
    /// </summary>
    public sealed class VendorPlcImportTests : IDisposable
    {
        private const string MainProject = "MainProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public VendorPlcImportTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpVendorPlcTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildProject();

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                RuntimeRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);

            _registry = new ToolRegistry();
            _registry.Register(ImportIoListTool.CreateDefinition());
            _registry.Register(QueryVariableTagsTool.CreateDefinition());

            _context = new ToolContext(_host, new FakeGraphicsBuilderBridge(), null)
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
        // Fixture project (mirrors IoListImportTests minimal fixture)
        // --------------------------------------------------------------

        private void BuildProject()
        {
            string fixture = LocateFixtureDirectory();
            string dir = ProjectDir(MainProject);
            Directory.CreateDirectory(dir);
            foreach (string fileName in new[]
            {
                "cluster.DBF", "units.DBF", "equip.DBF", "variable.DBF",
                "digalm.DBF", "anaalm.DBF", "advalm.DBF", "category.DBF", "Trend.dbf"
            })
            {
                File.Copy(Path.Combine(fixture, fileName), Path.Combine(dir, fileName));
            }

            RewriteTable(dir, "cluster.DBF",
                Row(Tuple.Create("NAME", "Cluster1"), Tuple.Create("COMMENT", "only cluster")));

            RewriteTable(dir, "category.DBF",
                Row(Tuple.Create("CATEGORY", "1"), Tuple.Create("COMMENT", "cat one")));

            RewriteTable(dir, "variable.DBF",
                VarRow("ExistingTag", "INT", "DISK_PLC", "I1", "Cluster1", "", "", "existing comment"));

            RewriteTable(dir, "digalm.DBF");
            RewriteTable(dir, "anaalm.DBF");
            RewriteTable(dir, "advalm.DBF");
            RewriteTable(dir, "Trend.dbf");

            WriteIncludeDbf(dir);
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
            string name, string type, string unit, string addr, string cluster,
            string equip, string item, string comment,
            params Tuple<string, string>[] extra)
        {
            List<Tuple<string, string>> fields = new List<Tuple<string, string>>
            {
                Tuple.Create("NAME", name),
                Tuple.Create("TYPE", type),
                Tuple.Create("UNIT", unit),
                Tuple.Create("ADDR", addr),
                Tuple.Create("CLUSTER", cluster),
                Tuple.Create("EQUIP", equip),
                Tuple.Create("ITEM", item),
                Tuple.Create("COMMENT", comment)
            };
            fields.AddRange(extra);
            return Row(fields.ToArray());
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

        private static byte[] CraftIncludeBytes(IList<string> includeNames)
        {
            const int headerLength = 97;
            const int recordLength = 113;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(includeNames.Count), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)recordLength), 0, header, 10, 2);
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

        private void WriteIncludeDbf(string projectDirectory)
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(
                Path.Combine(projectDirectory, "INCLUDE.DBF"),
                CraftIncludeBytes(new List<string>()));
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

        private string ProjectFile(string projectName, params string[] parts)
        {
            string path = ProjectDir(projectName);
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private byte[] BytesOf(string fileName)
        {
            return File.ReadAllBytes(ProjectFile(MainProject, fileName));
        }

        private Dictionary<string, byte[]> SnapshotAll()
        {
            Dictionary<string, byte[]> map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (string f in new[] { "variable.DBF", "digalm.DBF", "anaalm.DBF", "Trend.dbf" })
            {
                map[f] = BytesOf(f);
            }

            return map;
        }

        private void AssertAllUnchanged(Dictionary<string, byte[]> before)
        {
            foreach (KeyValuePair<string, byte[]> pair in before)
            {
                Assert.Equal(pair.Value, BytesOf(pair.Key));
            }
        }

        private ToolResult Call(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("import_io_list", arguments, _context);
        }

        private static Dictionary<string, object> Args(params object[] nameValues)
        {
            Dictionary<string, object> args = new Dictionary<string, object>();
            for (int i = 0; i + 1 < nameValues.Length; i += 2)
            {
                args[(string)nameValues[i]] = nameValues[i + 1];
            }

            return args;
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Code + ": " + result.Error.Message + " " + DescribeDetails(result));
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static string DescribeDetails(ToolResult result)
        {
            if (result == null || result.Error == null || result.Error.Details == null)
            {
                return string.Empty;
            }

            return Newtonsoft.Json.JsonConvert.SerializeObject(result.Error.Details);
        }

        private static Dictionary<string, object> ErrorDetailsOf(ToolResult result)
        {
            Assert.False(result.Ok, "Expected failure but call succeeded.");
            Assert.NotNull(result.Error);
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private List<Dictionary<string, object>> QueryTags(string pattern)
        {
            ToolResult result = _registry.Dispatch(
                "query_variable_tags",
                Args("project_name", MainProject, "name_pattern", pattern),
                _context);
            Dictionary<string, object> data = DataOf(result);
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["tags"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private Dictionary<string, object> FindTag(string name)
        {
            return Assert.Single(QueryTags(name),
                r => string.Equals(Convert.ToString(r["name"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private static int IntOf(Dictionary<string, object> data, string key)
        {
            return Convert.ToInt32(data[key]);
        }

        private static List<Dictionary<string, object>> SkippedOf(Dictionary<string, object> data)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["skipped_rows"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static List<string> WarningsOf(Dictionary<string, object> data)
        {
            List<string> warnings = new List<string>();
            foreach (object item in Assert.IsType<List<object>>(data["warnings"]))
            {
                warnings.Add(Convert.ToString(item));
            }

            return warnings;
        }

        private static List<Dictionary<string, object>> PlannedOf(Dictionary<string, object> data)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["planned_changes"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        // --------------------------------------------------------------
        // L5X fixtures
        // --------------------------------------------------------------

        private static string L5xWithUdtAndProgram()
        {
            return
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                + "<RSLogix5000Content>"
                + "<Controller Name=\"PLC1\">"
                + "<DataTypes>"
                + "<DataType Name=\"ValveType\"><Members>"
                + "<Member Name=\"Cmd\" Datatype=\"BOOL\"><Description>Valve command</Description></Member>"
                + "<Member Name=\"Fb\" Datatype=\"BOOL\"><Description>Valve feedback</Description></Member>"
                + "<Member Name=\"Status\" Datatype=\"SINT\"><Description>Valve status word</Description></Member>"
                + "<Member Name=\"Running\" Datatype=\"BIT\" Reference=\"Status\" BitNumber=\"0\"><Description>Valve running bit</Description></Member>"
                + "<Member Name=\"Level\" Datatype=\"REAL\"><Description>Valve level</Description></Member>"
                + "<Member Name=\"ZZZZZZZZZZZZZZZZ\" Datatype=\"SINT\" Hidden=\"true\"><Description>bit backing store</Description></Member>"
                + "</Members></DataType>"
                + "<DataType Name=\"InnerType\"><Members>"
                + "<Member Name=\"Value\" Datatype=\"REAL\"><Description>inner value</Description></Member>"
                + "</Members></DataType>"
                + "<DataType Name=\"OuterType\"><Members>"
                + "<Member Name=\"Id\" Datatype=\"DINT\"><Description>outer id</Description></Member>"
                + "<Member Name=\"InnerVal\" Datatype=\"InnerType\" />"
                + "</Members></DataType>"
                + "</DataTypes>"
                + "<Tags>"
                + "<Tag Name=\"Valve01\" Datatype=\"ValveType\"><Description>Valve one</Description></Tag>"
                + "<Tag Name=\"Outer01\" Datatype=\"OuterType\" />"
                + "<Tag Name=\"MotorSpeed\" Datatype=\"DINT\"><Description>Motor speed</Description></Tag>"
                + "<Tag Name=\"TankLevel\" Datatype=\"REAL\" Dimensions=\"3\"><Description>Tank level array</Description></Tag>"
                + "<Tag Name=\"PumpCmd\" Datatype=\"BOOL\"><Description>Pump command</Description></Tag>"
                + "<Tag Name=\"RecipeText\" Datatype=\"STRING\"><Description>Recipe text</Description></Tag>"
                + "</Tags>"
                + "<Programs>"
                + "<Program Name=\"MainProgram\"><Tags>"
                + "<Tag Name=\"LocalValve\" Datatype=\"BOOL\"><Description>Local valve</Description></Tag>"
                + "<Tag Name=\"Local01\" Datatype=\"ValveType\" />"
                + "</Tags></Program>"
                + "</Programs>"
                + "</Controller>"
                + "</RSLogix5000Content>";
        }

        private static string L5xWithSkips()
        {
            return
                "<RSLogix5000Content><Controller Name=\"PLC1\">"
                + "<DataTypes>"
                + "<DataType Name=\"CycleA\"><Members>"
                + "<Member Name=\"B\" Datatype=\"CycleB\" />"
                + "</Members></DataType>"
                + "<DataType Name=\"CycleB\"><Members>"
                + "<Member Name=\"A\" Datatype=\"CycleA\" />"
                + "</Members></DataType>"
                + "</DataTypes>"
                + "<Tags>"
                + "<Tag Name=\"GoodTag\" Datatype=\"INT\"><Description>good</Description></Tag>"
                + "<Tag Name=\"TimerTag\" Datatype=\"TIMER\"><Description>a timer</Description></Tag>"
                + "<Tag Name=\"CounterTag\" Datatype=\"COUNTER\" />"
                + "<Tag Name=\"MysteryTag\" Datatype=\"NoSuchType\" />"
                + "<Tag Name=\"MatrixTag\" Datatype=\"REAL\" Dimensions=\"4,4\" />"
                + "<Tag Name=\"HugeArray\" Datatype=\"REAL\" Dimensions=\"100\" />"
                + "<Tag Name=\"CycleTag\" Datatype=\"CycleA\" />"
                + "</Tags>"
                + "</Controller></RSLogix5000Content>";
        }

        // --------------------------------------------------------------
        // L5X: dry-run preview (controller, program, UDT, BIT, arrays)
        // --------------------------------------------------------------

        [Fact]
        public void L5xAutoDryRun_UdtProgramBitAndArray_PreviewedWithZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            _host.StudioRunning = true;
            _host.RuntimeRunning = true;
            try
            {
                Dictionary<string, object> data = DataOf(Call(Args(
                    "project_name", MainProject,
                    "xml_content", L5xWithUdtAndProgram(),
                    "format", "auto",
                    "default_unit", "DISK_PLC",
                    "dry_run", true)));

                Assert.Equal("l5x", Convert.ToString(data["detected_format"]));
                // Valve01: Cmd/Fb/Status/Running/Level (5; hidden backing ignored)
                // Outer01: Id + InnerVal.Value (2)
                // MotorSpeed, PumpCmd, RecipeText (3)
                // TankLevel[0..2] (3)
                // Program: LocalValve + Local01.Cmdfb... (1 + 5 = 6)
                Assert.Equal(19, IntOf(data, "rows_parsed"));
                Assert.Equal(19, IntOf(data, "tags_to_create"));

                List<Dictionary<string, object>> skipped = SkippedOf(data);
                Assert.Empty(skipped);

                List<Dictionary<string, object>> planned = PlannedOf(data);
                Assert.Contains(planned, p => Convert.ToString(p["name"]) == "Valve01_Cmd"
                    && Convert.ToString(p["addr"]) == "Valve01.Cmd"
                    && Convert.ToString(p["type"]) == "DIGITAL");
                Assert.Contains(planned, p => Convert.ToString(p["name"]) == "Valve01_Running"
                    && Convert.ToString(p["addr"]) == "Valve01.Status.0"
                    && Convert.ToString(p["type"]) == "DIGITAL");
                Assert.Contains(planned, p => Convert.ToString(p["name"]) == "Outer01_InnerVal_Value"
                    && Convert.ToString(p["addr"]) == "Outer01.InnerVal.Value"
                    && Convert.ToString(p["type"]) == "REAL");
                Assert.Contains(planned, p => Convert.ToString(p["name"]) == "TankLevel_0"
                    && Convert.ToString(p["addr"]) == "TankLevel[0]"
                    && Convert.ToString(p["type"]) == "REAL");
                Assert.Contains(planned, p => Convert.ToString(p["name"]) == "MainProgram_LocalValve"
                    && Convert.ToString(p["addr"]) == "Program:MainProgram.LocalValve");
                Assert.Contains(planned, p => Convert.ToString(p["name"]) == "MotorSpeed"
                    && Convert.ToString(p["type"]) == "LONG");

                AssertAllUnchanged(before);
                Assert.Empty(QueryTags("Valve01_Cmd"));
            }
            finally
            {
                _host.StudioRunning = false;
                _host.RuntimeRunning = false;
            }
        }

        [Fact]
        public void L5xLiveImport_CreatesTagsWithPrefixTypesAddressesAndComments()
        {
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "format", "l5x",
                "default_unit", "DISK_PLC",
                "tag_prefix", "PLC1")));

            Assert.Equal("l5x", Convert.ToString(data["detected_format"]));
            Assert.Equal(19, IntOf(data, "tags_created_count"));
            Assert.Equal(0, IntOf(data, "tags_updated_count"));

            Dictionary<string, object> cmd = FindTag("PLC1_Valve01_Cmd");
            Assert.Equal("DIGITAL", cmd["type"]);
            Assert.Equal("Valve01.Cmd", cmd["address"]);
            Assert.Equal("DISK_PLC", cmd["io_device"]);
            Assert.Equal("Valve command", cmd["comment"]);

            Dictionary<string, object> speed = FindTag("PLC1_MotorSpeed");
            Assert.Equal("LONG", speed["type"]);
            Assert.Equal("MotorSpeed", speed["address"]);
            Assert.Equal("Motor speed", speed["comment"]);

            Dictionary<string, object> local = FindTag("PLC1_MainProgram_LocalValve");
            Assert.Equal("Program:MainProgram.LocalValve", local["address"]);

            Dictionary<string, object> arr2 = FindTag("PLC1_TankLevel_2");
            Assert.Equal("TankLevel[2]", arr2["address"]);
            Assert.Equal("REAL", arr2["type"]);

            Dictionary<string, object> text = FindTag("PLC1_RecipeText");
            Assert.Equal("STRING", text["type"]);

            // Hidden bit-backing member must not become a tag.
            Assert.Empty(QueryTags("ZZZZZZZZZZZZZZZZ"));
        }

        [Fact]
        public void L5xSkips_UnsupportedMultiDimOversizedArrayAndCycle_SkippedWithWarnings()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithSkips(),
                "default_unit", "DISK_PLC",
                "max_array_elements", 3,
                "dry_run", true)));

            Assert.Equal("l5x", Convert.ToString(data["detected_format"]));
            Assert.Equal(1, IntOf(data, "rows_parsed")); // only GoodTag survives

            List<Dictionary<string, object>> skipped = SkippedOf(data);
            Assert.Equal(6, skipped.Count);
            string[] sources = skipped.Select(s => Convert.ToString(s["source_name"])).ToArray();
            Assert.Contains("TimerTag", sources);
            Assert.Contains("CounterTag", sources);
            Assert.Contains("MysteryTag", sources);
            Assert.Contains("MatrixTag", sources);
            Assert.Contains("HugeArray", sources);
            Assert.Contains("CycleTag.B.A", sources);
            foreach (Dictionary<string, object> entry in skipped)
            {
                Assert.False(string.IsNullOrEmpty(Convert.ToString(entry["reason"])));
            }

            List<string> warnings = WarningsOf(data);
            Assert.Contains(warnings, w => w.Contains("TimerTag"));
            Assert.Contains(warnings, w => w.Contains("HugeArray"));
            Assert.Contains(warnings, w => w.Contains("CycleTag"));

            AssertAllUnchanged(before);
            Assert.Empty(QueryTags("GoodTag"));
        }

        [Fact]
        public void L5xMissingDefaultUnit_ValidationFailedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "format", "l5x"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void L5xFilePathAuto_L5XExtensionDetected()
        {
            string path = Path.Combine(_root, "plc-export.L5X");
            File.WriteAllText(path, L5xWithUdtAndProgram());
            Dictionary<string, byte[]> before = SnapshotAll();

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "file_path", path,
                "io_device_name", "DISK_PLC",
                "dry_run", true)));

            Assert.Equal("l5x", Convert.ToString(data["detected_format"]));
            Assert.Equal(19, IntOf(data, "rows_parsed"));
            AssertAllUnchanged(before);
        }

        [Fact]
        public void L5xExplicitFormatWithTiaXmlContent_ValidationFailed()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "xml_content", TiaXmlFixture(),
                "format", "l5x",
                "default_unit", "DISK_PLC"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void XmlWithDoctype_DtdProhibited_ValidationFailedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            string evil =
                "<?xml version=\"1.0\"?><!DOCTYPE RSLogix5000Content [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]>"
                + "<RSLogix5000Content><Controller><Tags>"
                + "<Tag Name=\"EvilTag\" Datatype=\"BOOL\" />"
                + "</Tags></Controller></RSLogix5000Content>";
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "xml_content", evil,
                "default_unit", "DISK_PLC"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        // --------------------------------------------------------------
        // Siemens TIA CSV
        // --------------------------------------------------------------

        private static string TiaCsvSemicolonWithBom()
        {
            return "\uFEFF"
                + "Name;Data Type;Logical Address;Comment;Path\r\n"
                + "PumpRun;Bool;%I0.0;Pump run;PLC_1\r\n"
                + "ValveQ;Bool;%Q0.1;Valve output;PLC_1\r\n"
                + "MemBit;Bool;%M10.0;Memory bit;PLC_1\r\n"
                + "ByteIn;Byte;%IB1;Byte input;PLC_1\r\n"
                + "WordIn;Word;%IW2;Word input;PLC_1\r\n"
                + "MemWord;Int;%MW20;Memory word;PLC_1\r\n"
                + "MemDWord;DInt;%MD24;Memory dword;PLC_1\r\n"
                + "RealIn;Real;%ID4;Real input;PLC_1\r\n"
                + "DbBool;Bool;%DB10.DBX0.0;DB bool;PLC_1\r\n"
                + "DbByte;Byte;%DB10.DBB1;DB byte;PLC_1\r\n"
                + "DbWord;Int;%DB10.DBW2;DB word;PLC_1\r\n"
                + "DbReal;Real;%DB10.DBD4;DB real;PLC_1\r\n"
                + "DbDInt;DInt;%DB10.DBD8;DB dint;PLC_1\r\n"
                + "DbAlready;Bool;DB10,X1.0;Already citect;PLC_1\r\n"
                + "BadTimeTag;Time;%MD100;unsupported type;PLC_1\r\n"
                + "BadAddrTag;Bool;SomeSymbol;unsupported address;PLC_1\r\n";
        }

        [Fact]
        public void TiaCsvAuto_SemicolonBom_AddressAndTypeMappingsLive()
        {
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "csv_content", TiaCsvSemicolonWithBom(),
                "default_unit", "DISK_PLC")));

            Assert.Equal("tia_csv", Convert.ToString(data["detected_format"]));
            Assert.Equal(14, IntOf(data, "tags_created_count"));

            List<Dictionary<string, object>> skipped = SkippedOf(data);
            Assert.Equal(2, skipped.Count);
            string[] sources = skipped.Select(s => Convert.ToString(s["source_name"])).ToArray();
            Assert.Contains("BadTimeTag", sources);
            Assert.Contains("BadAddrTag", sources);
            Assert.Contains(WarningsOf(data), w => w.Contains("BadTimeTag"));

            Assert.Equal("I0.0", FindTag("PumpRun")["address"]);
            Assert.Equal("DIGITAL", FindTag("PumpRun")["type"]);
            Assert.Equal("Pump run", FindTag("PumpRun")["comment"]);
            Assert.Equal("Q0.1", FindTag("ValveQ")["address"]);
            Assert.Equal("M10.0", FindTag("MemBit")["address"]);
            Assert.Equal("BYTE", FindTag("ByteIn")["type"]);
            Assert.Equal("IB1", FindTag("ByteIn")["address"]);
            Assert.Equal("UINT", FindTag("WordIn")["type"]);
            Assert.Equal("IW2", FindTag("WordIn")["address"]);
            Assert.Equal("INT", FindTag("MemWord")["type"]);
            Assert.Equal("MW20", FindTag("MemWord")["address"]);
            Assert.Equal("LONG", FindTag("MemDWord")["type"]);
            Assert.Equal("MD24", FindTag("MemDWord")["address"]);
            Assert.Equal("REAL", FindTag("RealIn")["type"]);
            Assert.Equal("ID4", FindTag("RealIn")["address"]);
            Assert.Equal("DB10,X0.0", FindTag("DbBool")["address"]);
            Assert.Equal("DB10,B1", FindTag("DbByte")["address"]);
            Assert.Equal("DB10,INT2", FindTag("DbWord")["address"]);
            Assert.Equal("DB10,REAL4", FindTag("DbReal")["address"]);
            Assert.Equal("DB10,D8", FindTag("DbDInt")["address"]);
            Assert.Equal("DB10,X1.0", FindTag("DbAlready")["address"]);
        }

        [Fact]
        public void TiaCsvExplicit_CommaDelimiterWithQuotedComment()
        {
            string csv =
                "Name,Data Type,Logical Address,Comment\n"
                + "CommaTag,Bool,%Q2.3,\"Output, main\"\n"
                + "CommaReal,Real,%DB20.DBD4,DB real comma\n";

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "csv_content", csv,
                "format", "tia_csv",
                "io_device_name", "DISK_PLC")));

            Assert.Equal("tia_csv", Convert.ToString(data["detected_format"]));
            Assert.Equal(2, IntOf(data, "tags_created_count"));
            Assert.Equal("Output, main", FindTag("CommaTag")["comment"]);
            Assert.Equal("DB20,REAL4", FindTag("CommaReal")["address"]);
        }

        [Fact]
        public void TiaCsvExplicitWithCanonicalCsv_ValidationFailedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "csv_content", "name,type,unit,addr\nCanonTag,INT,DISK_PLC,I900\n",
                "format", "tia_csv",
                "default_unit", "DISK_PLC"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void TiaCsvMissingDefaultUnit_ValidationFailedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "csv_content", TiaCsvSemicolonWithBom(),
                "format", "auto"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        // --------------------------------------------------------------
        // Siemens TIA XML (SimaticML)
        // --------------------------------------------------------------

        private static string TiaXmlFixture()
        {
            return
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?>"
                + "<Document>"
                + "<SW.Tags.PlcTag Name=\"XmlPump\" DataTypeName=\"Bool\" LogicalAddress=\"%I1.0\">"
                + "<Comment><MultiLingualText ID=\"1\"><Text lang=\"en-US\">XML pump</Text></MultiLingualText></Comment>"
                + "</SW.Tags.PlcTag>"
                + "<SW.Tags.PlcTag Name=\"XmlLevel\" DataTypeName=\"Real\" LogicalAddress=\"%MD12\" />"
                + "<SW.Tags.PlcTag Name=\"XmlBad\" DataTypeName=\"Time\" LogicalAddress=\"%MD20\" />"
                + "<SW.Blocks.GlobalDB Number=\"10\">"
                + "<Interface><Sections><Section Name=\"Static\">"
                + "<Member Name=\"DbBool\" Datatype=\"Bool\"><AttributeList><Offset>0.0</Offset></AttributeList><Comment>DB bool xml</Comment></Member>"
                + "<Member Name=\"DbWord\" Datatype=\"Int\" Offset=\"2\" />"
                + "<Member Name=\"DbReal\" Datatype=\"Real\"><AttributeList><Offset>4</Offset></AttributeList></Member>"
                + "<Member Name=\"DbDInt\" Datatype=\"DInt\" Offset=\"8\" />"
                + "<Member Name=\"DbNoOffset\" Datatype=\"Bool\" />"
                + "<Member Name=\"DbStruct\" Datatype=\"Struct\" Offset=\"12\" />"
                + "</Section></Sections></Interface>"
                + "</SW.Blocks.GlobalDB>"
                + "</Document>";
        }

        [Fact]
        public void TiaXmlAuto_PlcTagsAndGlobalDb_DryRunPreview()
        {
            Dictionary<string, byte[]> before = SnapshotAll();

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", TiaXmlFixture(),
                "default_unit", "DISK_PLC",
                "dry_run", true)));

            Assert.Equal("tia_xml", Convert.ToString(data["detected_format"]));
            // XmlPump, XmlLevel, DbBool, DbWord, DbReal, DbDInt = 6 valid.
            Assert.Equal(6, IntOf(data, "rows_parsed"));
            Assert.Equal(6, IntOf(data, "tags_to_create"));

            List<Dictionary<string, object>> skipped = SkippedOf(data);
            Assert.Equal(3, skipped.Count);
            string[] sources = skipped.Select(s => Convert.ToString(s["source_name"])).ToArray();
            Assert.Contains("XmlBad", sources);
            Assert.Contains("DbNoOffset", sources);
            Assert.Contains("DbStruct", sources);

            List<Dictionary<string, object>> planned = PlannedOf(data);
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "XmlPump"
                && Convert.ToString(p["addr"]) == "I1.0"
                && Convert.ToString(p["type"]) == "DIGITAL");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "XmlLevel"
                && Convert.ToString(p["addr"]) == "MD12"
                && Convert.ToString(p["type"]) == "REAL");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "DbBool"
                && Convert.ToString(p["addr"]) == "DB10,X0.0");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "DbWord"
                && Convert.ToString(p["addr"]) == "DB10,INT2");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "DbReal"
                && Convert.ToString(p["addr"]) == "DB10,REAL4");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "DbDInt"
                && Convert.ToString(p["addr"]) == "DB10,D8");

            AssertAllUnchanged(before);
        }

        [Fact]
        public void TiaXmlLiveImport_CreatesTagsWithComments()
        {
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", TiaXmlFixture(),
                "format", "tia_xml",
                "default_unit", "DISK_PLC")));
            Assert.Equal("tia_xml", Convert.ToString(data["detected_format"]));
            Assert.Equal(6, IntOf(data, "tags_created_count"));

            Assert.Equal("XML pump", FindTag("XmlPump")["comment"]);
            Assert.Equal("I1.0", FindTag("XmlPump")["address"]);
            Assert.Equal("DB bool xml", FindTag("DbBool")["comment"]);
            Assert.Equal("DB10,REAL4", FindTag("DbReal")["address"]);
        }

        [Fact]
        public void TiaXmlAttributeListStyle_PlcTagElementsAndDbBitOffset()
        {
            string xml =
                "<Document>"
                + "<SW.Tags.PlcTag><AttributeList>"
                + "<Name>AttrPump</Name><DataTypeName>Bool</DataTypeName><LogicalAddress>%I3.2</LogicalAddress>"
                + "</AttributeList>"
                + "<ObjectList><SW.Tags.CompileUnit><Comment><MultiLingualText><Text lang=\"en-US\">attr pump</Text></MultiLingualText></Comment></SW.Tags.CompileUnit></ObjectList>"
                + "</SW.Tags.PlcTag>"
                + "<SW.Blocks.GlobalDB><AttributeList><Number>7</Number></AttributeList>"
                + "<Interface><Sections><Section Name=\"Static\">"
                + "<Member Name=\"SplitBit\" Datatype=\"Bool\"><AttributeList><Offset>1</Offset><BitOffset>3</BitOffset></AttributeList></Member>"
                + "</Section></Sections></Interface>"
                + "</SW.Blocks.GlobalDB>"
                + "</Document>";

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", xml,
                "default_unit", "DISK_PLC",
                "dry_run", true)));

            Assert.Equal("tia_xml", Convert.ToString(data["detected_format"]));
            Assert.Equal(2, IntOf(data, "rows_parsed"));
            List<Dictionary<string, object>> planned = PlannedOf(data);
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "AttrPump"
                && Convert.ToString(p["addr"]) == "I3.2"
                && Convert.ToString(p["type"]) == "DIGITAL");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "SplitBit"
                && Convert.ToString(p["addr"]) == "DB7,X1.3");
        }

        [Fact]
        public void TiaXmlFilePathAuto_DetectedFromXmlFile()
        {
            string path = Path.Combine(_root, "tia-tags.xml");
            File.WriteAllText(path, TiaXmlFixture());
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "file_path", path,
                "default_unit", "DISK_PLC",
                "dry_run", true)));
            Assert.Equal("tia_xml", Convert.ToString(data["detected_format"]));
            Assert.Equal(6, IntOf(data, "rows_parsed"));
        }

        // --------------------------------------------------------------
        // Auto-detection, argument validation, backward compatibility
        // --------------------------------------------------------------

        [Fact]
        public void CanonicalRowsAuto_BackwardCompatibleResponseShape()
        {
            Dictionary<string, object> row = new Dictionary<string, object>
            {
                { "name", "CanonAutoTag" },
                { "type", "INT" },
                { "unit", "DISK_PLC" },
                { "addr", "I910" },
                { "cluster", "Cluster1" },
                { "comment", "canonical still works" }
            };
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { row })));

            Assert.Equal("canonical", Convert.ToString(data["detected_format"]));
            Assert.Empty(SkippedOf(data));
            Assert.Equal(1, IntOf(data, "tags_created_count"));
            Assert.Equal("canonical still works", FindTag("CanonAutoTag")["comment"]);
        }

        [Fact]
        public void CanonicalCsvAuto_DetectedAsCanonical()
        {
            string csv = "name,type,unit,addr,cluster\nCanonCsvTag,INT,DISK_PLC,I911,Cluster1\n";
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "csv_content", csv,
                "dry_run", true)));
            Assert.Equal("canonical", Convert.ToString(data["detected_format"]));
            Assert.Equal(1, IntOf(data, "rows_parsed"));
        }

        [Fact]
        public void CanonicalJsonFileAuto_DetectedAsCanonical()
        {
            string path = Path.Combine(_root, "canon.json");
            File.WriteAllText(path,
                "[{\"name\":\"JsonFileTag\",\"type\":\"INT\",\"unit\":\"DISK_PLC\",\"addr\":\"I912\",\"cluster\":\"Cluster1\"}]");
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "file_path", path,
                "dry_run", true)));
            Assert.Equal("canonical", Convert.ToString(data["detected_format"]));
            Assert.Equal(1, IntOf(data, "rows_parsed"));
        }

        [Fact]
        public void UnknownXmlRoot_ValidationFailedZeroWrites()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "xml_content", "<SomethingElse><Tag Name=\"X\" /></SomethingElse>",
                "default_unit", "DISK_PLC"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void InvalidFormatValue_ValidationFailed()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> row = new Dictionary<string, object>
            {
                { "name", "BadFormatTag" }, { "type", "INT" }, { "unit", "DISK_PLC" }, { "addr", "I913" }
            };
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "rows", new List<object> { row },
                "format", "excel"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void InvalidMaxArrayElements_ValidationFailed()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            ToolResult tooBig = Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "default_unit", "DISK_PLC",
                "max_array_elements", 513));
            Assert.False(tooBig.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, tooBig.Error.Code);

            ToolResult zero = Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "default_unit", "DISK_PLC",
                "max_array_elements", 0));
            Assert.False(zero.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, zero.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void XmlContentPlusRows_ValidationFailedExactlyOneSource()
        {
            Dictionary<string, byte[]> before = SnapshotAll();
            Dictionary<string, object> row = new Dictionary<string, object>
            {
                { "name", "ModeTag" }, { "type", "INT" }, { "unit", "DISK_PLC" }, { "addr", "I914" }
            };
            ToolResult result = Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "rows", new List<object> { row },
                "default_unit", "DISK_PLC"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);
        }

        [Fact]
        public void TagPrefixSanitized_AppliedToVendorTagNames()
        {
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "default_unit", "DISK_PLC",
                "tag_prefix", "Plant-1 ",
                "dry_run", true)));
            List<Dictionary<string, object>> planned = PlannedOf(data);
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "Plant_1_Valve01_Cmd");
            Assert.Contains(planned, p => Convert.ToString(p["name"]) == "Plant_1_MainProgram_LocalValve");
            foreach (Dictionary<string, object> p in planned)
            {
                string name = Convert.ToString(p["name"]);
                Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", name);
            }
        }

        [Fact]
        public void VendorConflictSkip_ExistingTagSkippedNewTagCreated()
        {
            // First import creates the vendor tags.
            DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "default_unit", "DISK_PLC")));

            // Re-import with skip: everything already exists.
            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "default_unit", "DISK_PLC",
                "conflict_policy", "skip")));
            Assert.Equal(0, IntOf(data, "tags_created_count"));
            Assert.Equal(19, IntOf(data, "tags_skipped_count"));
        }

        [Fact]
        public void VendorConflictFail_ValidationFailedZeroWrites()
        {
            DataOf(Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "default_unit", "DISK_PLC")));
            Dictionary<string, byte[]> before = SnapshotAll();

            ToolResult result = Call(Args(
                "project_name", MainProject,
                "xml_content", L5xWithUdtAndProgram(),
                "default_unit", "DISK_PLC",
                "conflict_policy", "fail"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            AssertAllUnchanged(before);

            Dictionary<string, object> details = ErrorDetailsOf(result);
            string detailsText = Newtonsoft.Json.JsonConvert.SerializeObject(details);
            Assert.Contains("Valve01_Cmd", detailsText);
            Assert.Contains("l5x", detailsText);
        }

        [Fact]
        public void ToolSchema_ListsVendorPropertiesAndIncludesImportIoList()
        {
            ToolDefinition definition = ImportIoListTool.CreateDefinition();
            Dictionary<string, object> schema = Assert.IsType<Dictionary<string, object>>(definition.InputSchema);
            Dictionary<string, object> properties =
                Assert.IsType<Dictionary<string, object>>(schema["properties"]);
            Assert.Contains("format", properties.Keys);
            Assert.Contains("xml_content", properties.Keys);
            Assert.Contains("default_unit", properties.Keys);
            Assert.Contains("io_device_name", properties.Keys);
            Assert.Contains("tag_prefix", properties.Keys);
            Assert.Contains("max_array_elements", properties.Keys);
            // Backward-compatible originals remain.
            Assert.Contains("rows", properties.Keys);
            Assert.Contains("csv_content", properties.Keys);
            Assert.Contains("file_path", properties.Keys);

            ToolRegistry registry = ProductionComposition.CreateRegistry();
            Assert.Equal(66, registry.Definitions.Count);
            Assert.Contains(registry.Definitions, d => d.Name == "import_io_list");
        }

        [Fact]
        public void ImportIoList_TiaXmlGlobalDb_NestedStructSkippedWithoutEmittingMisAddressedInnerFields()
        {
            const string xml =
                "<?xml version=\"1.0\" encoding=\"utf-8\"?>"
                + "<Document>"
                + "  <SW.Blocks.GlobalDB ID=\"0\">"
                + "    <AttributeList>"
                + "      <Name>DB_Plant</Name>"
                + "      <Number>10</Number>"
                + "      <Interface><Sections><Section Name=\"Static\">"
                + "        <Member Name=\"TopTemp\" Datatype=\"Real\"><AttributeList><Offset>4</Offset></AttributeList></Member>"
                + "        <Member Name=\"NestedMotor\" Datatype=\"Struct\">"
                + "          <AttributeList><Offset>20</Offset></AttributeList>"
                + "          <Member Name=\"InnerRun\" Datatype=\"Bool\"><AttributeList><Offset>0</Offset></AttributeList></Member>"
                + "        </Member>"
                + "      </Section></Sections></Interface>"
                + "    </AttributeList>"
                + "  </SW.Blocks.GlobalDB>"
                + "</Document>";

            Dictionary<string, object> data = DataOf(Call(Args(
                "project_name", MainProject,
                "format", "tia_xml",
                "xml_content", xml,
                "default_unit", "DISK_PLC",
                "dry_run", true)));

            Assert.Equal(1, IntOf(data, "rows_parsed"));
            Assert.Equal(1, IntOf(data, "tags_to_create"));
            List<Dictionary<string, object>> planned = PlannedOf(data);
            Assert.Single(planned);
            Assert.Equal("TopTemp", Convert.ToString(planned[0]["name"]));
            Assert.Equal("DB10,REAL4", Convert.ToString(planned[0]["addr"]));
            List<Dictionary<string, object>> skipped = SkippedOf(data);
            Assert.Single(skipped);
            Assert.Equal("NestedMotor", Convert.ToString(skipped[0]["source_name"]));
            Assert.Equal("unsupported_datatype", Convert.ToString(skipped[0]["reason"]));
        }
    }
}
