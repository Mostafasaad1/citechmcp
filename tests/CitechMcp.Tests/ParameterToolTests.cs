using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for the V3 Project Parameter tools
    /// (<c>list_parameters</c>, <c>bulk_upsert_parameters</c>,
    /// <c>delete_parameters</c>; ticket #36) through the dispatch boundary
    /// against temp copies of the captured minimal-project fixture
    /// (full Example PARAM.DBF), with a Main -&gt; Include chain and small
    /// crafted pages.DBF tables for the <c>[Page]Startup</c> warning lane.
    /// The real install is never written to; every mutation happens on
    /// temp copies. Domain <c>value</c> maps to DBF <c>DATA</c>.
    /// </summary>
    public sealed class ParameterToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public ParameterToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpParameterTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildSmallProjects();

            // Stale index placeholder: successful writes must remove it
            // (param.dbf ships unindexed, so nothing recreates it).
            File.WriteAllBytes(ProjectFile(MainProject, "param.NDX"), new byte[] { 1, 2, 3 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                RuntimeRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);
            _host.Projects[IncludeProject] = ProjectDir(IncludeProject);

            _registry = new ToolRegistry();
            _registry.Register(ListParametersTool.CreateDefinition());
            _registry.Register(BulkUpsertParametersTool.CreateDefinition());
            _registry.Register(DeleteParametersTool.CreateDefinition());
            _registry.Register(DescribeTableTool.CreateDefinition());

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
        // Small fixture projects (captured headers, crafted live rows)
        // --------------------------------------------------------------

        private void BuildSmallProjects()
        {
            string fixture = LocateFixtureDirectory();

            // MainProj: crafted param rows + crafted pages, includes IncludeProj.
            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            File.Copy(Path.Combine(fixture, "param.DBF"), Path.Combine(mainDir, "param.DBF"));
            RewriteTable(mainDir, "param.DBF",
                ParamRec("Page", "Startup", "Menu", "startup page"),
                ParamRec("Page", "Splash", "!Splash", "splash page"),
                ParamRec("General", "TagDB", "1", ""),
                ParamRec("DeleteMeSec", "DeleteMe", "old", "delete me"),
                ParamRec("DupSec", "DupName", "main dup", "main dup row"));
            File.Copy(Path.Combine(fixture, "pages.DBF"), Path.Combine(mainDir, "pages.DBF"));
            RewriteTable(mainDir, "pages.DBF",
                PageRec("Menu"), PageRec("OtherMainPage"));
            WriteIncludeDbf(mainDir, IncludeProject);

            // IncludeProj: dup + include-only parameter rows, its own page.
            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            File.Copy(Path.Combine(fixture, "param.DBF"), Path.Combine(includeDir, "param.DBF"));
            RewriteTable(includeDir, "param.DBF",
                ParamRec("DupSec", "DupName", "include dup", "include dup row"),
                ParamRec("IncludeOnlySec", "IncludeOnly", "inherited", "include only"),
                ParamRec("Page", "Startup", "IncludeStartupPage", "include startup"));
            File.Copy(Path.Combine(fixture, "pages.DBF"), Path.Combine(includeDir, "pages.DBF"));
            RewriteTable(includeDir, "pages.DBF",
                PageRec("IncludePage"));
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

        private static Dictionary<string, string> ParamRec(string section, string name, string value, string comment)
        {
            return Row(
                Tuple.Create("SECTION", section), Tuple.Create("NAME", name),
                Tuple.Create("DATA", value), Tuple.Create("COMMENT", comment));
        }

        private static Dictionary<string, string> PageRec(string name)
        {
            return Row(Tuple.Create("NAME", name));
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

        private void WriteIncludeDbf(string projectDirectory, params string[] includeNames)
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(
                Path.Combine(projectDirectory, "INCLUDE.DBF"),
                CraftIncludeBytes(includeNames.ToList()));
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

        private byte[] MainParamBytes()
        {
            return File.ReadAllBytes(ProjectFile(MainProject, "param.DBF"));
        }

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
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
            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Code + ": " + result.Error.Message);
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> ErrorDetailsOf(ToolResult result)
        {
            Assert.False(result.Ok, "Expected failure but call succeeded.");
            Assert.NotNull(result.Error);
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static List<Dictionary<string, object>> IssuesOf(Dictionary<string, object> details)
        {
            List<Dictionary<string, object>> issues = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(details["issues"]))
            {
                issues.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return issues;
        }

        private static List<Dictionary<string, object>> RowsOf(Dictionary<string, object> data, string key)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data[key]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static List<string> KeysOf(List<Dictionary<string, object>> rows)
        {
            return rows.Select(r => Convert.ToString(r["section"]) + "/" + Convert.ToString(r["name"])).ToList();
        }

        private ToolResult ListResult(Dictionary<string, object> extra = null, string projectName = MainProject)
        {
            Dictionary<string, object> args = Args("project_name", projectName);
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("list_parameters", args);
        }

        private List<Dictionary<string, object>> ListParams(Dictionary<string, object> extra = null)
        {
            return RowsOf(DataOf(ListResult(extra)), "parameters");
        }

        private Dictionary<string, object> FindParam(string section, string name, string sourceProject = MainProject)
        {
            Dictionary<string, object> extra = Args("section", section, "name", name);
            return Assert.Single(ListParams(extra), r =>
                string.Equals(Convert.ToString(r["source_project"]), sourceProject, StringComparison.Ordinal)
                && string.Equals(Convert.ToString(r["section"]), section, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(r["name"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private static Dictionary<string, object> Param(string section, string name, object value, string comment = null)
        {
            Dictionary<string, object> param = Args("section", section, "name", name, "value", value);
            if (comment != null)
            {
                param["comment"] = comment;
            }

            return param;
        }

        private ToolResult Bulk(params Dictionary<string, object>[] parameters)
        {
            return BulkFor(MainProject, parameters);
        }

        private ToolResult BulkFor(string projectName, params Dictionary<string, object>[] parameters)
        {
            List<object> paramList = parameters.Select(p => (object)p).ToList();
            return Call("bulk_upsert_parameters", Args("project_name", projectName, "parameters", paramList));
        }

        private static Dictionary<string, object> KeyRef(string section, string name)
        {
            return Args("section", section, "name", name);
        }

        private ToolResult Delete(params Dictionary<string, object>[] keys)
        {
            List<object> keyList = keys.Select(k => (object)k).ToList();
            return Call("delete_parameters", Args("project_name", MainProject, "parameters", keyList));
        }

        private byte[] _expectedParam;

        private byte[] SnapshotParam()
        {
            _expectedParam = MainParamBytes();
            return _expectedParam;
        }

        private void AssertParamFails(ToolResult result, ToolErrorCode expectedCode, Action<Dictionary<string, object>> checkDetails)
        {
            Assert.False(result.Ok);
            Assert.Equal(expectedCode, result.Error.Code);
            Assert.Equal(_expectedParam, MainParamBytes());
            if (checkDetails != null)
            {
                checkDetails(ErrorDetailsOf(result));
            }
        }

        private static List<Dictionary<string, object>> DuplicatesOf(Dictionary<string, object> details)
        {
            return Assert.IsType<List<object>>(details["duplicates"])
                .Cast<Dictionary<string, object>>().ToList();
        }

        private static List<Dictionary<string, object>> KeyObjectsOf(Dictionary<string, object> container, string key)
        {
            return Assert.IsType<List<object>>(container[key])
                .Cast<Dictionary<string, object>>().ToList();
        }

        // --------------------------------------------------------------
        // Fixture capture evidence + registration
        // --------------------------------------------------------------

        [Fact]
        public void Fixture_ParamTable_CapturedCountsIdentityWidthsAndStartupRow()
        {
            string fixture = LocateFixtureDirectory();
            DbfTableFile param = DbfTableFile.ReadFromFile(Path.Combine(fixture, "param.DBF"));
            List<DbfRecord> live = param.Records.Where(r => !r.IsDeleted).ToList();
            Assert.Equal(68, live.Count);
            Assert.Equal(68, live.Select(r =>
                Convert.ToString(r.Values["SECTION"]).Trim().ToUpperInvariant() + "\u0001" +
                Convert.ToString(r.Values["NAME"]).Trim().ToUpperInvariant()).Distinct().Count());
            Assert.All(live, r =>
            {
                Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(r.Values["SECTION"])));
                Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(r.Values["NAME"])));
            });
            Assert.Equal(48, param.FindField("SECTION").Width);
            Assert.Equal(64, param.FindField("NAME").Width);
            Assert.Equal(254, param.FindField("DATA").Width);
            Assert.Equal(48, param.FindField("COMMENT").Width);
            Assert.Equal(8, param.FindField("EDITCODE").Width);
            Assert.Equal(1, param.FindField("LINKED").Width);
            Assert.Equal(32, param.FindField("TAGGENLINK").Width);

            DbfRecord startup = Assert.Single(live, r =>
                string.Equals(Convert.ToString(r.Values["SECTION"]).Trim(), "Page", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(r.Values["NAME"]).Trim(), "Startup", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Menu", Convert.ToString(startup.Values["DATA"]).Trim());
            Assert.Equal("First page to display on main window", Convert.ToString(startup.Values["COMMENT"]).Trim());

            DomainTableDefinition definition = DomainTableCatalog.Get(DomainTable.Parameter);
            Assert.Equal("parameter", definition.WireName);
            Assert.Equal("param", definition.DbfFileStem);
            Assert.Equal(new[] { "SECTION", "NAME" }, definition.IdentityKeyFields.ToArray());
            DomainTable parsed;
            Assert.True(DomainTableCatalog.TryParse("param", out parsed));
            Assert.Equal(DomainTable.Parameter, parsed);
            Assert.True(DomainTableCatalog.TryParse("parameters", out parsed));
            Assert.Equal(DomainTable.Parameter, parsed);
        }

        [Fact]
        public void Tools_AreRegisteredWithExpectedNames()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("list_parameters", names);
            Assert.Contains("bulk_upsert_parameters", names);
            Assert.Contains("delete_parameters", names);
        }

        [Fact]
        public void DescribeTable_Parameter_PicksUpCatalogEntry()
        {
            ToolResult result = Call("describe_table", Args("table", "parameter", "project_name", MainProject));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("parameter", data["table"]);
            Assert.Equal("param.DBF", data["dbf_file"]);
            Assert.Equal(5, data["record_count"]);
            List<Dictionary<string, object>> fields = RowsOf(data, "fields");
            Assert.Equal(48, Assert.Single(fields, f => Convert.ToString(f["name"]) == "SECTION")["width"]);
            Assert.Equal(254, Assert.Single(fields, f => Convert.ToString(f["name"]) == "DATA")["width"]);
        }

        // --------------------------------------------------------------
        // list_parameters
        // --------------------------------------------------------------

        [Fact]
        public void ListParameters_ChainOrderSourceAnnotationAndDefaults()
        {
            Dictionary<string, object> data = DataOf(ListResult());
            List<Dictionary<string, object>> rows = RowsOf(data, "parameters");
            Assert.Equal(8, data["total_count"]);
            Assert.False((bool)data["truncated"]);
            Assert.Equal(500, data["limit"]);
            Assert.Equal(0, data["offset"]);
            Assert.True((bool)data["include_inherited"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject },
                Assert.IsType<List<object>>(data["chain_projects"]));
            Assert.Equal(
                new[]
                {
                    "DeleteMeSec/DeleteMe", "DupSec/DupName", "General/TagDB", "Page/Splash", "Page/Startup",
                    "DupSec/DupName", "IncludeOnlySec/IncludeOnly", "Page/Startup"
                },
                KeysOf(rows));
            Assert.All(rows.Take(5), r => Assert.Equal(MainProject, r["source_project"]));
            Assert.All(rows.Skip(5), r => Assert.Equal(IncludeProject, r["source_project"]));
        }

        [Fact]
        public void ListParameters_CommonShapeWithDomainFieldsPerRow()
        {
            Dictionary<string, object> row = FindParam("Page", "Startup");
            Assert.Equal("Page", row["section"]);
            Assert.Equal("Startup", row["name"]);
            Assert.Equal("Menu", row["value"]); // DBF DATA
            Assert.Equal("startup page", row["comment"]);
            Assert.Equal(MainProject, row["source_project"]);
            Assert.False(row.ContainsKey("data"));
            Assert.False(row.ContainsKey("editcode"));
        }

        [Fact]
        public void ListParameters_Filters_SectionNameCaseInsensitiveExact()
        {
            Assert.Equal(3, ListParams(Args("section", "page")).Count);
            Assert.Equal(2, ListParams(Args("name", "startup")).Count);
            Assert.Equal(2, ListParams(Args("section", "PAGE", "name", "STARTUP")).Count);
            Assert.Equal(
                new object[] { MainProject },
                ListParams(Args("section", "General")).Select(r => r["source_project"]).Cast<object>().ToList());
            // Exact filter semantics: a partial name does not match.
            Assert.Empty(ListParams(Args("name", "tartup")));
        }

        [Fact]
        public void ListParameters_IncludeInheritedFalse_ListsOwnOnly()
        {
            Dictionary<string, object> data = DataOf(ListResult(Args("include_inherited", false)));
            Assert.Equal(5, data["total_count"]);
            Assert.False((bool)data["include_inherited"]);
            Assert.Equal(new object[] { MainProject }, Assert.IsType<List<object>>(data["chain_projects"]));
            Assert.All(RowsOf(data, "parameters"), r => Assert.Equal(MainProject, r["source_project"]));
        }

        [Fact]
        public void ListParameters_Pagination_TotalTruncatedAndLimitClamp()
        {
            Dictionary<string, object> first = DataOf(ListResult(Args("limit", 3, "offset", 0)));
            Assert.Equal(8, first["total_count"]);
            Assert.True((bool)first["truncated"]);
            Assert.Equal(
                new[] { "DeleteMeSec/DeleteMe", "DupSec/DupName", "General/TagDB" },
                KeysOf(RowsOf(first, "parameters")));

            Dictionary<string, object> last = DataOf(ListResult(Args("limit", 3, "offset", 6)));
            Assert.False((bool)last["truncated"]);
            Assert.Equal(2, RowsOf(last, "parameters").Count);

            Dictionary<string, object> clamped = DataOf(ListResult(Args("limit", 99999)));
            Assert.Equal(5000, clamped["limit"]);
            Assert.Equal(8, RowsOf(clamped, "parameters").Count);

            ToolResult negative = ListResult(Args("offset", -1));
            Assert.False(negative.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, negative.Error.Code);
        }

        [Fact]
        public void ListParameters_BrokenInclude_WarnsOnlyAndStillListsResolvableChain()
        {
            WriteIncludeDbf(ProjectDir(MainProject), "GhostProj", IncludeProject);

            ToolResult result = ListResult();
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(8, data["total_count"]);
            Assert.Contains(result.Warnings,
                w => w.StartsWith("include_chain_broken", StringComparison.Ordinal) && w.Contains("GhostProj"));
        }

        [Fact]
        public void ListParameters_VerbatimFixtureRows_ListDomainShape()
        {
            File.Copy(
                Path.Combine(LocateFixtureDirectory(), "param.DBF"),
                ProjectFile(MainProject, "param.DBF"),
                true);

            List<Dictionary<string, object>> rows = ListParams(Args("limit", 5000));
            // 68 captured fixture rows in Main + 3 crafted include rows.
            Assert.Equal(71, rows.Count);

            Dictionary<string, object> startup = FindParam("Page", "Startup");
            Assert.Equal("Menu", startup["value"]);
            Assert.Equal("First page to display on main window", startup["comment"]);

            Dictionary<string, object> tagdb = FindParam("General", "TagDB");
            Assert.Equal("1", tagdb["value"]);
        }

        [Fact]
        public void ListParameters_MissingOwnParamTable_IsNotFound()
        {
            File.Delete(ProjectFile(MainProject, "param.DBF"));
            ToolResult result = ListResult();
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        // --------------------------------------------------------------
        // bulk_upsert_parameters: success paths
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_CreatePatchClearAndShadowInclude_PersistedAndRelisted()
        {
            byte[] before = SnapshotParam();
            Assert.True(File.Exists(ProjectFile(MainProject, "param.NDX")));

            ToolResult result = Bulk(
                Param("NewSec", "NewName", "NewVal", "brand new"),
                Args("section", "General", "name", "TagDB", "comment", "patched comment only"),
                Args("section", "Page", "name", "Splash", "value", ""),
                Param("includeonlysec", "INCLUDEONLY", "own shadow", "shadows the Include row"));

            Dictionary<string, object> data = DataOf(result);
            List<Dictionary<string, object>> created = KeyObjectsOf(data, "created");
            List<Dictionary<string, object>> updated = KeyObjectsOf(data, "updated");
            Assert.Equal(2, created.Count);
            Assert.Equal("NewSec", created[0]["section"]);
            Assert.Equal("NewName", created[0]["name"]);
            Assert.Equal("includeonlysec", created[1]["section"]); // caller casing preserved
            Assert.Equal("INCLUDEONLY", created[1]["name"]);
            Assert.Equal(2, updated.Count);
            Assert.Equal("General", updated[0]["section"]);
            Assert.Equal("TagDB", updated[0]["name"]);
            Assert.Equal("Page", updated[1]["section"]);
            Assert.Equal("Splash", updated[1]["name"]);
            Assert.Equal(2, data["created_count"]);
            Assert.Equal(2, data["updated_count"]);
            Assert.Equal("parameter", data["table"]);
            Assert.Equal("param.DBF", data["dbf_file"]);
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.False(File.Exists(ProjectFile(MainProject, "param.NDX"))); // stale index removed

            Dictionary<string, object> createdRow = FindParam("newsec", "newname");
            Assert.Equal("NewSec", createdRow["section"]);
            Assert.Equal("NewName", createdRow["name"]);
            Assert.Equal("NewVal", createdRow["value"]);
            Assert.Equal("brand new", createdRow["comment"]);

            Dictionary<string, object> patched = FindParam("General", "TagDB");
            Assert.Equal("1", patched["value"]); // omitted value keeps existing on patch
            Assert.Equal("patched comment only", patched["comment"]);

            Dictionary<string, object> cleared = FindParam("Page", "Splash");
            Assert.Equal(string.Empty, cleared["value"]); // explicit "" clears
            Assert.Equal("splash page", cleared["comment"]); // omitted comment keeps existing

            // Include-only key created in own Project shadows (does not edit) the Include row.
            Dictionary<string, object> shadow = FindParam("includeonlysec", "INCLUDEONLY");
            Assert.Equal("own shadow", shadow["value"]);
            Dictionary<string, object> inherited = FindParam("IncludeOnlySec", "IncludeOnly", IncludeProject);
            Assert.Equal("inherited", inherited["value"]);
        }

        [Fact]
        public void Bulk_PatchStoresCallerCasingOfIdentityFields()
        {
            DataOf(Bulk(Param("MiXeD", "CaSe", "v1", "c1")));
            DataOf(Bulk(Param("mixed", "case", "v2")));

            Dictionary<string, object> row = FindParam("mixed", "case");
            Assert.Equal("mixed", row["section"]);
            Assert.Equal("case", row["name"]);
            Assert.Equal("v2", row["value"]);
            Assert.Equal("c1", row["comment"]); // omitted comment keeps existing
            Assert.Single(ListParams(Args("section", "MIXED", "name", "CASE")));
        }

        [Fact]
        public void Bulk_NumericValue_IsStoredAsInvariantText()
        {
            DataOf(Bulk(Param("NumSec", "NumName", 512, "numeric")));
            Assert.Equal("512", FindParam("NumSec", "NumName")["value"]);
        }

        [Fact]
        public void Bulk_ResurrectAfterLogicalDelete_TakesCreatePath()
        {
            DataOf(Delete(KeyRef("DeleteMeSec", "DeleteMe")));
            ToolResult result = Bulk(Param("DeleteMeSec", "DeleteMe", "resurrected", "back again"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Single(KeyObjectsOf(data, "created"));
            Assert.Empty(KeyObjectsOf(data, "updated"));

            Assert.Equal("resurrected", FindParam("DeleteMeSec", "DeleteMe")["value"]);

            DbfTableFile table = DbfTableFile.ReadFromFile(ProjectFile(MainProject, "param.DBF"));
            List<DbfRecord> matches = table.Records.Where(r =>
                string.Equals(Convert.ToString(r.Values["SECTION"]).Trim(), "DeleteMeSec", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(r.Values["NAME"]).Trim(), "DeleteMe", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(2, matches.Count); // logical-delete row kept, new live row appended
            Assert.Equal(1, matches.Count(r => r.IsDeleted));
            Assert.Equal(1, matches.Count(r => !r.IsDeleted));
        }

        [Fact]
        public void BulkWrite_DoesNotRequestVendorIndexRebuild_ParamIsUnindexed()
        {
            FakeProjectIndexRebuilder rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            DataOf(Bulk(Param("RebuildSec", "RebuildName", "v", "c")));
            DataOf(Delete(KeyRef("RebuildSec", "RebuildName")));

            // No PARAM.NDX ships in any installed compiled project: writes
            // remove a stale .ndx but request no vendor index rebuild.
            Assert.Empty(rebuilder.Requests);
            Assert.False(File.Exists(ProjectFile(MainProject, "param.NDX")));
        }

        // --------------------------------------------------------------
        // bulk_upsert_parameters: [Page]Startup warning lane
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_PageStartupMissingPage_WarnsNonBlockingAndPersists()
        {
            ToolResult result = Bulk(Param("Page", "Startup", "NoSuchPageXYZ", "nowhere"));
            DataOf(result);
            Assert.Contains(result.Warnings,
                w => w.StartsWith("startup_page_not_found", StringComparison.Ordinal) && w.Contains("NoSuchPageXYZ"));
            Assert.Equal("NoSuchPageXYZ", FindParam("Page", "Startup")["value"]);
        }

        [Fact]
        public void Bulk_PageStartupCaseInsensitiveKey_PresentPageInOwn_NoWarning()
        {
            ToolResult result = Bulk(Param("page", "STARTUP", "Menu", "ok"));
            DataOf(result);
            Assert.DoesNotContain(result.Warnings ?? new List<string>(),
                w => w.StartsWith("startup_page_not_found", StringComparison.Ordinal));
        }

        [Fact]
        public void Bulk_PageStartupValuePresentOnlyInIncludePages_NoWarning()
        {
            ToolResult result = Bulk(Param("Page", "Startup", "IncludePage", "via include"));
            DataOf(result);
            Assert.DoesNotContain(result.Warnings ?? new List<string>(),
                w => w.StartsWith("startup_page_not_found", StringComparison.Ordinal));
        }

        [Fact]
        public void Bulk_PageStartupEmptyValueAndOtherKeys_NoWarning()
        {
            ToolResult cleared = Bulk(Args("section", "Page", "name", "Startup", "value", ""));
            DataOf(cleared);
            Assert.DoesNotContain(cleared.Warnings ?? new List<string>(),
                w => w.StartsWith("startup_page_not_found", StringComparison.Ordinal));

            ToolResult splash = Bulk(Param("Page", "Splash", "NoSuchSplashPage", "not the startup key"));
            DataOf(splash);
            Assert.DoesNotContain(splash.Warnings ?? new List<string>(),
                w => w.StartsWith("startup_page_not_found", StringComparison.Ordinal));
        }

        [Fact]
        public void Bulk_PageStartupPatchOmittingValue_MergedMissingPageStillWarns()
        {
            // Remove Menu from Main pages, then patch only the comment:
            // the merged (Page, Startup) value is still Menu, now missing.
            RewriteTable(ProjectDir(MainProject), "pages.DBF", PageRec("OtherMainPage"));
            ToolResult result = Bulk(Args("section", "Page", "name", "Startup", "comment", "patched only"));
            DataOf(result);
            Assert.Contains(result.Warnings,
                w => w.StartsWith("startup_page_not_found", StringComparison.Ordinal) && w.Contains("Menu"));
        }

        // --------------------------------------------------------------
        // bulk_upsert_parameters: validation matrix
        // --------------------------------------------------------------

        [Fact]
        public void Bulk_EmptyOrMissingSectionName_FailsValidationAndBytesUnchanged()
        {
            SnapshotParam();
            ToolResult emptySection = Bulk(Param("  ", "Name", "v"));
            AssertParamFails(emptySection, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "section");
            });

            SnapshotParam();
            ToolResult emptyName = Bulk(Param("Sec", "", "v"));
            AssertParamFails(emptyName, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "name");
            });

            SnapshotParam();
            ToolResult missingName = Bulk(Args("section", "Sec", "value", "v"));
            AssertParamFails(missingName, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "name");
            });
        }

        [Fact]
        public void Bulk_BatchDuplicateKey_FailsValidationWholeBatchAndBytesUnchanged()
        {
            SnapshotParam();
            ToolResult result = Bulk(
                Param("GoodSec", "GoodName", "good"),
                Param("Page", "Startup", "Menu"),
                Param("page", "STARTUP", "Other"));
            AssertParamFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details));
                Assert.Equal("batch_duplicate", entry["kind"]);
                Assert.Equal(new object[] { 1, 2 }, Assert.IsType<List<object>>(entry["row_indexes"]));
            });
            Assert.Empty(ListParams(Args("section", "GoodSec")));
        }

        [Fact]
        public void Bulk_OwnAmbiguousDuplicate_FailsValidationAndBytesUnchanged()
        {
            RewriteTable(ProjectDir(MainProject), "param.DBF",
                ParamRec("Page", "Startup", "Menu", "first"),
                ParamRec("page", "startup", "Other", "second"));
            SnapshotParam();
            ToolResult result = Bulk(Param("Page", "Startup", "Menu", "patch attempt"));
            AssertParamFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details),
                    d => Convert.ToString(d["kind"]) == "own_duplicate");
                Assert.Equal(2, entry["count"]);
            });
        }

        [Fact]
        public void Bulk_UnknownField_FailsValidationAndBytesUnchanged()
        {
            SnapshotParam();
            Dictionary<string, object> bad = Param("Sec", "Name", "v");
            bad["bogus_field"] = "x";
            ToolResult result = Bulk(bad);
            AssertParamFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "bogus_field");
            });
        }

        [Fact]
        public void Bulk_OverflowFields_FailWithFieldOverflowAndBytesUnchanged()
        {
            SnapshotParam();
            ToolResult sectionOverflow = Bulk(Param(new string('S', 49), "Name", "v"));
            AssertParamFails(sectionOverflow, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "section");
                Assert.Equal("SECTION", issue["dbf_field"]);
                Assert.Equal(48, issue["width"]);
                Assert.Equal(49, issue["byte_length"]);
            });

            SnapshotParam();
            ToolResult nameOverflow = Bulk(Param("Sec", new string('N', 65), "v"));
            AssertParamFails(nameOverflow, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "name");
                Assert.Equal("NAME", issue["dbf_field"]);
                Assert.Equal(64, issue["width"]);
            });

            SnapshotParam();
            ToolResult valueOverflow = Bulk(Param("Sec", "Name", new string('V', 255)));
            AssertParamFails(valueOverflow, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "value");
                Assert.Equal("DATA", issue["dbf_field"]);
                Assert.Equal(254, issue["width"]);
                Assert.Equal(255, issue["byte_length"]);
            });

            SnapshotParam();
            ToolResult commentOverflow = Bulk(Param("Sec", "Name", "v", new string('C', 49)));
            AssertParamFails(commentOverflow, ToolErrorCode.FieldOverflow, details =>
            {
                Dictionary<string, object> issue = Assert.Single(IssuesOf(details),
                    i => Convert.ToString(i["field"]) == "comment");
                Assert.Equal("COMMENT", issue["dbf_field"]);
                Assert.Equal(48, issue["width"]);
            });
        }

        [Fact]
        public void Bulk_UnmappableCharacter_FailsValidationAndBytesUnchanged()
        {
            SnapshotParam();
            ToolResult result = Bulk(Param("Sec", "Name", "snowman \u2603"));
            AssertParamFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["kind"]) == "unmappable_character");
            });
        }

        // --------------------------------------------------------------
        // delete_parameters
        // --------------------------------------------------------------

        [Fact]
        public void Delete_Success_LogicalDeletePersistedBackedUpAndRelisted()
        {
            byte[] before = SnapshotParam();
            ToolResult result = Delete(
                KeyRef("deletemesec", "DELETEME"),
                KeyRef("General", "TagDB"));
            Dictionary<string, object> data = DataOf(result);
            List<Dictionary<string, object>> deleted = KeyObjectsOf(data, "deleted");
            Assert.Equal(2, deleted.Count);
            Assert.Equal("DeleteMeSec", deleted[0]["section"]); // stored casing
            Assert.Equal("DeleteMe", deleted[0]["name"]);
            Assert.Equal("General", deleted[1]["section"]);
            Assert.Equal(2, data["deleted_count"]);
            Assert.Equal("parameter", data["table"]);
            Assert.Equal("param.DBF", data["dbf_file"]);
            string operationId = (string)data["operation_id"];
            Assert.False(string.IsNullOrEmpty(operationId));
            string backupPath = Assert.Single(Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));

            Assert.Empty(ListParams(Args("section", "DeleteMeSec")));
            Assert.Empty(ListParams(Args("section", "General")));

            DbfTableFile table = DbfTableFile.ReadFromFile(ProjectFile(MainProject, "param.DBF"));
            Assert.Equal(2, table.Records.Count(r => r.IsDeleted)); // dBASE '*' logical deletes
        }

        [Fact]
        public void Delete_MissingKey_FailsNotFoundWholeBatchAndBytesUnchanged()
        {
            SnapshotParam();
            ToolResult result = Delete(
                KeyRef("General", "TagDB"),
                KeyRef("NoSec", "NoName"));
            AssertParamFails(result, ToolErrorCode.NotFound, details =>
            {
                List<Dictionary<string, object>> missing = KeyObjectsOf(details, "missing_parameters");
                Assert.Single(missing);
                Assert.Equal("NoSec", missing[0]["section"]);
                Assert.Equal("NoName", missing[0]["name"]);
            });
            Assert.Equal("1", FindParam("General", "TagDB")["value"]); // nothing deleted
        }

        [Fact]
        public void Delete_IncludeOnlyKey_IsMissingInOwnProject()
        {
            SnapshotParam();
            ToolResult result = Delete(KeyRef("IncludeOnlySec", "IncludeOnly"));
            AssertParamFails(result, ToolErrorCode.NotFound, details =>
            {
                Assert.Single(KeyObjectsOf(details, "missing_parameters"));
            });
        }

        [Fact]
        public void Delete_DuplicateInputKey_FailsValidationAndBytesUnchanged()
        {
            SnapshotParam();
            ToolResult result = Delete(
                KeyRef("General", "TagDB"),
                KeyRef("general", "tagdb"));
            AssertParamFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> dup = Assert.Single(DuplicatesOf(details));
                Assert.Equal(2, dup["count"]);
                Assert.Equal("General", dup["section"]);
                Assert.Equal("TagDB", dup["name"]);
            });
        }

        [Fact]
        public void Delete_OwnAmbiguousDuplicate_FailsValidationWholeBatchAndBytesUnchanged()
        {
            RewriteTable(ProjectDir(MainProject), "param.DBF",
                ParamRec("DupSec", "DupName", "first", ""),
                ParamRec("dupsec", "dupname", "second", ""),
                ParamRec("OtherSec", "OtherName", "other", ""));
            SnapshotParam();
            ToolResult result = Delete(
                KeyRef("OtherSec", "OtherName"),
                KeyRef("DupSec", "DupName"));
            AssertParamFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Dictionary<string, object> entry = Assert.Single(DuplicatesOf(details));
                Assert.Equal(2, entry["count"]);
                Assert.Equal(new object[] { 0, 1 }, Assert.IsType<List<object>>(entry["record_indexes"]));
            });
        }

        [Fact]
        public void Delete_EmptySectionOrName_FailsValidation()
        {
            SnapshotParam();
            ToolResult emptySection = Delete(KeyRef("", "TagDB"));
            AssertParamFails(emptySection, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "section");
            });

            SnapshotParam();
            ToolResult missingName = Delete(Args("section", "General"));
            AssertParamFails(missingName, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "name");
            });
        }

        [Fact]
        public void Delete_UnknownField_FailsValidationAndBytesUnchanged()
        {
            SnapshotParam();
            Dictionary<string, object> bad = KeyRef("General", "TagDB");
            bad["value"] = "not a delete key field";
            ToolResult result = Delete(bad);
            AssertParamFails(result, ToolErrorCode.ValidationFailed, details =>
            {
                Assert.Contains(IssuesOf(details), i => Convert.ToString(i["field"]) == "value");
            });
        }

        // --------------------------------------------------------------
        // Write guards: system -> studio -> runtime -> lock
        // --------------------------------------------------------------

        [Fact]
        public void BulkWriteGuards_StudioRuntimeSystemAndLock_BlockWithBytesUnchanged()
        {
            byte[] before = SnapshotParam();

            _host.StudioRunning = true;
            ToolResult studio = Bulk(Param("StudioSec", "StudioName", "v"));
            Assert.False(studio.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studio.Error.Code);
            Assert.Equal(before, MainParamBytes());
            Assert.True(ListResult().Ok); // reads still work
            _host.StudioRunning = false;

            _host.RuntimeRunning = true;
            ToolResult runtime = Bulk(Param("RuntimeSec", "RuntimeName", "v"));
            Assert.False(runtime.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, runtime.Error.Code);
            Assert.Equal("runtime_running", ErrorDetailsOf(runtime)["reason"]);
            Assert.Equal(before, MainParamBytes());
            Assert.True(ListResult().Ok);
            _host.RuntimeRunning = false;

            ToolResult system = BulkFor("System", Param("SystemSec", "SystemName", "v"));
            Assert.False(system.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, system.Error.Code);
            ToolResult suffixed = BulkFor("Custom_Include", Param("SystemSec", "SystemName", "v"));
            Assert.False(suffixed.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, suffixed.Error.Code);
            Assert.Equal(before, MainParamBytes());

            string lockPath = Path.Combine(_locksDirectory, MainProject + ".lock");
            using (FileStream hold = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                byte[] identity = Encoding.ASCII.GetBytes(
                    "pid=424242" + Environment.NewLine
                    + "timestamp=2026-12-12T10:00:00.0000000Z" + Environment.NewLine
                    + "project=" + MainProject + Environment.NewLine);
                hold.Write(identity, 0, identity.Length);
                hold.Flush();

                ToolResult locked = Bulk(Param("LockSec", "LockName", "v"));
                Assert.False(locked.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, locked.Error.Code);
                Dictionary<string, object> details = ErrorDetailsOf(locked);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Equal(424242, details["owner_pid"]);
                Assert.Equal(before, MainParamBytes());
            }

            // After release, the same write succeeds.
            Dictionary<string, object> data = DataOf(Bulk(Param("LockSec", "LockName", "v")));
            Assert.Single(KeyObjectsOf(data, "created"));
        }

        [Fact]
        public void DeleteWriteGuards_StudioRuntimeAndSystemBlockWithBytesUnchanged()
        {
            SnapshotParam();

            _host.StudioRunning = true;
            ToolResult studio = Delete(KeyRef("General", "TagDB"));
            Assert.False(studio.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, studio.Error.Code);
            Assert.Equal(_expectedParam, MainParamBytes());
            _host.StudioRunning = false;

            _host.RuntimeRunning = true;
            ToolResult runtime = Delete(KeyRef("General", "TagDB"));
            Assert.False(runtime.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, runtime.Error.Code);
            Assert.Equal("runtime_running", ErrorDetailsOf(runtime)["reason"]);
            Assert.Equal(_expectedParam, MainParamBytes());
            Assert.True(ListResult().Ok); // reads still work
            _host.RuntimeRunning = false;

            List<object> keyList = new List<object> { KeyRef("General", "TagDB") };
            ToolResult system = Call("delete_parameters", Args("project_name", "System", "parameters", keyList));
            Assert.False(system.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, system.Error.Code);
            Assert.Equal(_expectedParam, MainParamBytes());

            Dictionary<string, object> data = DataOf(Delete(KeyRef("General", "TagDB")));
            Assert.Single(KeyObjectsOf(data, "deleted"));
        }
    }
}
