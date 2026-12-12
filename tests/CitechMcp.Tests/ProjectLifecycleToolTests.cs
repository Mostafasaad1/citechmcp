using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Projects;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for the Project lifecycle tools through the dispatch
    /// boundary against a temp User root seeded from the captured
    /// <c>Fixtures\user-root</c> copies (see its MANIFEST.txt). The real User
    /// root and real Projects are never written to; every mutation happens
    /// on temp copies. Create tests use synthetic starter archives/folders
    /// built in test setup.
    /// </summary>
    public sealed class ProjectLifecycleToolTests : IDisposable
    {
        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public ProjectLifecycleToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpLifecycleTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            // Captured MASTER.DBF copy; PATHs remapped into this temp User
            // root (all other captured values preserved verbatim).
            string fixtureUserRoot = LocateFixtureDirectory("user-root");
            File.Copy(Path.Combine(fixtureUserRoot, "MASTER.DBF"), MasterPath());
            RemapMasterPathsToTemp();
            File.WriteAllBytes(Path.Combine(_userRoot, "MASTER.NDX"), new byte[] { 1, 2, 3 });

            // Project folders for every captured system row plus Example.
            // ExampleSA and qq deliberately get no directory (missing-on-disk).
            string[] emptyIncludeProjects =
            {
                "Include", "CSV_Include", "Library_Controls", "Library_Equipment",
                "SxW_Style_Include", "SA_Library", "SA_Controls"
            };
            foreach (string name in emptyIncludeProjects)
            {
                string dir = ProjectDir(name);
                Directory.CreateDirectory(dir);
                WriteIncludeDbf(dir, new string[0]);
            }

            foreach (string name in new[] { "System", "Example", "Tab_Style_Include", "SA_Include" })
            {
                string dir = ProjectDir(name);
                Directory.CreateDirectory(dir);
                File.Copy(
                    Path.Combine(fixtureUserRoot, name, "INCLUDE.DBF"),
                    Path.Combine(dir, "INCLUDE.DBF"));
            }

            File.WriteAllBytes(Path.Combine(ProjectDir("Example"), "INCLUDE.NDX"), new byte[] { 9, 9, 9 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };

            _registry = new ToolRegistry();
            _registry.Register(ListProjectsTool.CreateDefinition());
            _registry.Register(InspectProjectTool.CreateDefinition());
            _registry.Register(CreateProjectTool.CreateDefinition());
            _registry.Register(SetProjectIncludesTool.CreateDefinition());
            _registry.Register(ListStarterStylesTool.CreateDefinition());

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
        // Helpers
        // --------------------------------------------------------------

        private string MasterPath()
        {
            return Path.Combine(_userRoot, "MASTER.DBF");
        }

        private string ProjectDir(string projectName)
        {
            return Path.Combine(_userRoot, projectName);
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

        private List<Dictionary<string, object>> ProjectsOf(Dictionary<string, object> data)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["projects"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private List<Dictionary<string, object>> ChainOf(Dictionary<string, object> data)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["include_chain"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static Dictionary<string, object> FindProject(List<Dictionary<string, object>> rows, string name)
        {
            return Assert.Single(rows, r => string.Equals(Convert.ToString(r["name"]), name, StringComparison.OrdinalIgnoreCase));
        }

        private void RemapMasterPathsToTemp()
        {
            DbfTableFile table = DbfTableFile.ReadFromFile(MasterPath());
            DbfFieldDefinition pathField = table.FindField("PATH");
            foreach (DbfRecord record in table.Records)
            {
                string name = Convert.ToString(record.Values["NAME"]).Trim();
                string tempPath = ProjectDir(name) + "\\";
                table.ApplyFieldValue(record.RawBytes, pathField, tempPath);
                record.Values = table.DecodeRecord(record.RawBytes);
            }

            File.WriteAllBytes(MasterPath(), table.ToBytes());
        }

        private void AppendMasterRow(string name, string directoryPath = null)
        {
            DbfTableFile table = DbfTableFile.ReadFromFile(MasterPath());
            byte[] raw = table.CreateBlankRecordBytes();
            string path = directoryPath ?? (ProjectDir(name) + "\\");
            table.ApplyFieldValue(raw, table.FindField("NAME"), name);
            table.ApplyFieldValue(raw, table.FindField("TITLE"), name);
            table.ApplyFieldValue(raw, table.FindField("PATH"), path);
            table.Records.Add(new DbfRecord(table.Records.Count, false, raw, table.DecodeRecord(raw)));
            File.WriteAllBytes(MasterPath(), table.ToBytes());
        }

        private List<Dictionary<string, object>> ReadMasterRows()
        {
            DbfTableFile table = DbfTableFile.ReadFromFile(MasterPath());
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (DbfRecord record in table.Records)
            {
                if (!record.IsDeleted)
                {
                    rows.Add(record.Values);
                }
            }

            return rows;
        }

        private byte[] MasterBytes()
        {
            return File.ReadAllBytes(MasterPath());
        }

        private static byte[] CraftIncludeBytes(IList<Tuple<string, string>> rows)
        {
            const int headerLength = 97;
            const int recordLength = 113;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(rows.Count), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)recordLength), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);
                WriteFieldDescriptor(stream, "NAME", 64);
                WriteFieldDescriptor(stream, "COMMENT", 48);
                stream.WriteByte(0x0D);
                foreach (Tuple<string, string> row in rows)
                {
                    stream.WriteByte(0x20);
                    WritePadded(stream, row.Item1, 64);
                    WritePadded(stream, row.Item2 ?? string.Empty, 48);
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
            List<Tuple<string, string>> rows = includeNames
                .Select(n => Tuple.Create(n, string.Empty))
                .ToList();
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(Path.Combine(projectDirectory, "INCLUDE.DBF"), CraftIncludeBytes(rows));
        }

        private void WriteIncludeDbfWithComments(string projectDirectory, params Tuple<string, string>[] rows)
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(Path.Combine(projectDirectory, "INCLUDE.DBF"), CraftIncludeBytes(rows));
        }

        private List<Tuple<string, string>> ReadIncludeRows(string projectDirectory)
        {
            string path = Directory.GetFiles(projectDirectory)
                .First(f => string.Equals(Path.GetFileName(f), "INCLUDE.DBF", StringComparison.OrdinalIgnoreCase));
            DbfTableFile table = DbfTableFile.ReadFromFile(path);
            List<Tuple<string, string>> rows = new List<Tuple<string, string>>();
            foreach (DbfRecord record in table.Records)
            {
                if (!record.IsDeleted)
                {
                    rows.Add(Tuple.Create(
                        Convert.ToString(record.Values["NAME"]).Trim(),
                        Convert.ToString(record.Values["COMMENT"]).Trim()));
                }
            }

            return rows;
        }

        private byte[] ReadIncludeBytes(string projectDirectory)
        {
            string path = Directory.GetFiles(projectDirectory)
                .First(f => string.Equals(Path.GetFileName(f), "INCLUDE.DBF", StringComparison.OrdinalIgnoreCase));
            return File.ReadAllBytes(path);
        }

        private string BuildSyntheticStarterCtz(string fileName, bool includeProjectCit = true)
        {
            string starterDirectory = Path.Combine(_root, "Starters");
            Directory.CreateDirectory(starterDirectory);
            string path = Path.Combine(starterDirectory, fileName);
            string minimalProject = LocateFixtureDirectory("minimal-project");
            using (FileStream stream = new FileStream(path, FileMode.CreateNew))
            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteZipEntry(archive, "include.DBF", CraftIncludeBytes(new List<Tuple<string, string>>
                {
                    Tuple.Create("Tab_Style_Include", string.Empty)
                }));
                WriteZipEntry(archive, "cluster.DBF", File.ReadAllBytes(Path.Combine(minimalProject, "cluster.DBF")));
                WriteZipEntry(archive, "computer.DBF", File.ReadAllBytes(Path.Combine(minimalProject, "computer.DBF")));
                if (includeProjectCit)
                {
                    // Real-shaped compound file whose Name stream carries
                    // the starter's built-in internal name (Phase H stamp).
                    WriteZipEntry(
                        archive, "PROJECT.CIT",
                        TestCfbBuilder.BuildProjectCit("Tab_Style_1_HD1080_titlebar"));
                }
            }

            return path;
        }

        private string BuildSyntheticStarterFolder(string folderName)
        {
            string folder = Path.Combine(_root, "StarterFolders", folderName);
            Directory.CreateDirectory(folder);
            string minimalProject = LocateFixtureDirectory("minimal-project");
            File.WriteAllBytes(Path.Combine(folder, "include.DBF"), CraftIncludeBytes(new List<Tuple<string, string>>
            {
                Tuple.Create("Tab_Style_Include", string.Empty)
            }));
            File.Copy(Path.Combine(minimalProject, "cluster.DBF"), Path.Combine(folder, "cluster.DBF"));
            File.Copy(Path.Combine(minimalProject, "computer.DBF"), Path.Combine(folder, "computer.DBF"));
            File.WriteAllBytes(
                Path.Combine(folder, "PROJECT.CIT"),
                TestCfbBuilder.BuildProjectCit("Tab_Style_1_HD1080_titlebar"));
            return folder;
        }

        private string BuildStarterCtzWithIncludes(string fileName, params string[] internalIncludes)
        {
            string starterDirectory = Path.Combine(_root, "Starters");
            Directory.CreateDirectory(starterDirectory);
            string path = Path.Combine(starterDirectory, fileName);
            string minimalProject = LocateFixtureDirectory("minimal-project");
            List<Tuple<string, string>> rows = internalIncludes
                .Select(n => Tuple.Create(n, string.Empty))
                .ToList();
            using (FileStream stream = new FileStream(path, FileMode.CreateNew))
            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteZipEntry(archive, "include.DBF", CraftIncludeBytes(rows));
                WriteZipEntry(archive, "cluster.DBF", File.ReadAllBytes(Path.Combine(minimalProject, "cluster.DBF")));
                WriteZipEntry(archive, "computer.DBF", File.ReadAllBytes(Path.Combine(minimalProject, "computer.DBF")));
                WriteZipEntry(
                    archive, "PROJECT.CIT",
                    TestCfbBuilder.BuildProjectCit(Path.GetFileNameWithoutExtension(fileName)));
            }

            return path;
        }

        private static byte[] CraftCttBytes(params string[] templateNames)
        {
            // Spike B directory format: 16-byte header (capacity u32 at
            // offset 12), then 42-byte records: live flag byte, 32-byte
            // CP1252 name at +2, body offset/size (unused by the parser).
            // One trailing empty slot proves empty slots are skipped.
            int capacity = templateNames.Length + 1;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[16];
                header[0] = 0x09;
                header[2] = 0x0C;
                Array.Copy(BitConverter.GetBytes((uint)capacity), 0, header, 12, 4);
                stream.Write(header, 0, header.Length);
                foreach (string name in templateNames)
                {
                    byte[] record = new byte[42];
                    record[0] = 1;
                    byte[] nameBytes = Encoding.GetEncoding(1252).GetBytes(name);
                    Array.Copy(nameBytes, 0, record, 2, Math.Min(nameBytes.Length, 32));
                    stream.Write(record, 0, record.Length);
                }

                stream.Write(new byte[42], 0, 42);
                return stream.ToArray();
            }
        }

        private void WriteCtt(string projectDirectory, string fileName, params string[] templateNames)
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(Path.Combine(projectDirectory, fileName), CraftCttBytes(templateNames));
        }

        private static Dictionary<string, object> FindStyle(List<Dictionary<string, object>> styles, string style)
        {
            return Assert.Single(styles, s => string.Equals(Convert.ToString(s["style"]), style, StringComparison.Ordinal));
        }

        private static List<object> StringListOf(Dictionary<string, object> data, string key)
        {
            return Assert.IsType<List<object>>(data[key]);
        }

        private static void WriteZipEntry(ZipArchive archive, string name, byte[] bytes)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using (Stream entryStream = entry.Open())
            {
                entryStream.Write(bytes, 0, bytes.Length);
            }
        }

        private void RegisterDefaultStarter()
        {
            string ctzPath = BuildSyntheticStarterCtz("Tab_Style_1_HD1080_titlebar.ctz");
            _host.Starters.Add(new StarterProject("Tab_Style_1_HD1080_titlebar", ctzPath));
        }

        private static string LocateFixtureDirectory(string fixtureName)
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                string candidate = Path.Combine(directory, "tests", "CitechMcp.Tests", "Fixtures", fixtureName);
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

            throw new Xunit.Sdk.XunitException("Could not locate fixture directory '" + fixtureName + "'.");
        }

        private static List<object> ObjectList(Dictionary<string, object> data, string key)
        {
            return Assert.IsType<List<object>>(data[key]);
        }

        // --------------------------------------------------------------
        // list_projects
        // --------------------------------------------------------------

        [Fact]
        public void List_CapturedRows_ClassifiesShippedAndUserAndFlagsMissingSorted()
        {
            ToolResult result = Call("list_projects", Args());
            Dictionary<string, object> data = DataOf(result);
            List<Dictionary<string, object>> projects = ProjectsOf(data);

            Assert.Equal(13, data["project_count"]);
            Assert.Equal(13, projects.Count);
            Assert.Equal(2, data["missing_on_disk_count"]);
            Assert.Contains(result.Warnings, w => w.StartsWith("missing_on_disk", StringComparison.Ordinal));

            List<string> names = projects.Select(p => (string)p["name"]).ToList();
            List<string> sorted = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Equal(sorted, names);

            Dictionary<string, object> system = FindProject(projects, "System");
            Assert.True((bool)system["is_system_project"]);
            Assert.True((bool)system["read_only"]);
            Assert.Equal("shipped_name", system["classifier_hit"]);
            Assert.Equal("0000", system["major_ver"]);
            Assert.Equal("0000", system["minor_ver"]);
            Assert.True((bool)system["exists_on_disk"]);
            Assert.EndsWith("\\", (string)system["path"]);

            Dictionary<string, object> shippedSuffix = FindProject(projects, "SxW_Style_Include");
            Assert.Equal("shipped_name", shippedSuffix["classifier_hit"]); // shipped set checked before suffix

            Dictionary<string, object> example = FindProject(projects, "Example");
            Assert.False((bool)example["is_system_project"]);
            Assert.False((bool)example["read_only"]);
            Assert.Null(example["classifier_hit"]);
            Assert.Equal(string.Empty, example["major_ver"]); // captured user row: blank versions
            Assert.True((bool)example["exists_on_disk"]);

            Dictionary<string, object> qq = FindProject(projects, "qq");
            Assert.False((bool)qq["exists_on_disk"]); // flagged, not dropped
            Assert.False((bool)qq["is_system_project"]);
            Assert.Equal("0001", qq["minor_ver"]); // captured verbatim
        }

        [Fact]
        public void List_CustomIncludeSuffixUserName_FailClosedClassificationVisible()
        {
            Directory.CreateDirectory(ProjectDir("MyLib_Include"));
            WriteIncludeDbf(ProjectDir("MyLib_Include"));
            AppendMasterRow("MyLib_Include");

            Dictionary<string, object> data = DataOf(Call("list_projects", Args()));
            Dictionary<string, object> row = FindProject(ProjectsOf(data), "MyLib_Include");
            Assert.True((bool)row["is_system_project"]);
            Assert.True((bool)row["read_only"]);
            Assert.Equal("include_suffix", row["classifier_hit"]);
            Assert.Contains("_Include", (string)row["classifier_reason"]);
            Assert.True((bool)row["exists_on_disk"]);
        }

        [Fact]
        public void List_MissingMaster_ReturnsNotFound()
        {
            File.Delete(MasterPath());
            ToolResult result = Call("list_projects", Args());
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("master_dbf_not_found", ErrorDetailsOf(result)["reason"]);
        }

        // --------------------------------------------------------------
        // inspect_project
        // --------------------------------------------------------------

        [Fact]
        public void Inspect_Example_RecursiveChainOkWithDepthAndOrder()
        {
            Dictionary<string, object> data = DataOf(Call("inspect_project", Args("project_name", "example")));
            Assert.Equal("Example", data["project_name"]); // canonical registered casing
            Assert.True((bool)data["directory_exists"]);
            Assert.Equal("ok", data["chain_health"]);
            Assert.False((bool)data["has_broken_links"]);
            Assert.False((bool)data["has_circular_links"]);

            List<Dictionary<string, object>> chain = ChainOf(data);
            Assert.Equal(3, chain.Count);
            Assert.Equal("Example", chain[0]["project"]);
            Assert.Null(chain[0]["parent"]);
            Assert.Equal(0, chain[0]["depth"]);
            Assert.Equal(0, chain[0]["order"]);
            Assert.Equal("ok", chain[0]["status"]);

            Assert.Equal("SxW_Style_Include", chain[1]["project"]);
            Assert.Equal("Example", chain[1]["parent"]);
            Assert.Equal(1, chain[1]["depth"]);
            Assert.Equal(1, chain[1]["order"]);
            Assert.Equal("ok", chain[1]["status"]);

            Assert.Equal("Library_Equipment", chain[2]["project"]);
            Assert.Equal("Example", chain[2]["parent"]);
            Assert.Equal(1, chain[2]["depth"]);
            Assert.Equal(2, chain[2]["order"]);
            Assert.Equal("ok", chain[2]["status"]);
        }

        [Fact]
        public void Inspect_TabStyleInclude_TransitiveChainThroughLibraryControls()
        {
            Dictionary<string, object> data = DataOf(Call("inspect_project", Args("project_name", "Tab_Style_Include")));
            Assert.Equal("ok", data["chain_health"]);
            List<Dictionary<string, object>> chain = ChainOf(data);
            Assert.Equal(2, chain.Count);
            Assert.Equal("Library_Controls", chain[1]["project"]);
            Assert.Equal("Tab_Style_Include", chain[1]["parent"]);
            Assert.Equal("ok", chain[1]["status"]);
            // Captured COMMENT survives the read path via the fixture file.
            List<Tuple<string, string>> rows = ReadIncludeRows(ProjectDir("Tab_Style_Include"));
            Assert.Equal("Included project for common GUI controls", Assert.Single(rows).Item2);
        }

        [Fact]
        public void Inspect_UnregisteredIncludeTarget_FlaggedMissingTarget()
        {
            WriteIncludeDbf(ProjectDir("Example"), "NoSuchLib");
            Dictionary<string, object> data = DataOf(Call("inspect_project", Args("project_name", "Example")));
            Assert.Equal("broken", data["chain_health"]);
            Assert.True((bool)data["has_broken_links"]);

            List<Dictionary<string, object>> chain = ChainOf(data);
            Dictionary<string, object> entry = Assert.Single(chain, c => Convert.ToString(c["project"]) == "NoSuchLib");
            Assert.Equal("missing_target", entry["status"]);
            Assert.Equal("not_registered", entry["reason"]);
            Assert.False((bool)entry["registered"]);
        }

        [Fact]
        public void Inspect_RegisteredTargetWithMissingDirectory_Flagged()
        {
            // qq is registered in the captured MASTER but has no temp directory.
            WriteIncludeDbf(ProjectDir("Example"), "qq");
            Dictionary<string, object> data = DataOf(Call("inspect_project", Args("project_name", "Example")));
            Assert.Equal("broken", data["chain_health"]);
            Dictionary<string, object> entry = Assert.Single(ChainOf(data), c => Convert.ToString(c["project"]) == "qq");
            Assert.Equal("missing_target", entry["status"]);
            Assert.Equal("directory_missing", entry["reason"]);
            Assert.True((bool)entry["registered"]);
            Assert.False((bool)entry["directory_exists"]);
        }

        [Fact]
        public void Inspect_MissingIncludeTable_ReportedBrokenNotCrash()
        {
            AppendMasterRow("NoTableProj");
            Directory.CreateDirectory(ProjectDir("NoTableProj")); // no INCLUDE.DBF
            WriteIncludeDbf(ProjectDir("Example"), "NoTableProj");

            Dictionary<string, object> data = DataOf(Call("inspect_project", Args("project_name", "Example")));
            Assert.Equal("broken", data["chain_health"]);
            Dictionary<string, object> entry = Assert.Single(ChainOf(data), c => Convert.ToString(c["project"]) == "NoTableProj");
            Assert.Equal("missing_include_table", entry["status"]);
            Assert.Equal("include_table_missing", entry["reason"]);

            Dictionary<string, object> rootData = DataOf(Call("inspect_project", Args("project_name", "NoTableProj")));
            Assert.Equal("missing_include_table", ChainOf(rootData)[0]["status"]);
            Assert.Equal("broken", rootData["chain_health"]);
        }

        [Fact]
        public void Inspect_CircularChain_FlaggedWithCyclePathAndTerminates()
        {
            AppendMasterRow("ProjA");
            AppendMasterRow("ProjB");
            WriteIncludeDbf(ProjectDir("ProjA"), "ProjB");
            WriteIncludeDbf(ProjectDir("ProjB"), "ProjA");

            Dictionary<string, object> data = DataOf(Call("inspect_project", Args("project_name", "ProjA")));
            Assert.Equal("circular", data["chain_health"]);
            Assert.True((bool)data["has_circular_links"]);

            List<Dictionary<string, object>> chain = ChainOf(data);
            Assert.Equal(3, chain.Count);
            Dictionary<string, object> circular = chain[2];
            Assert.Equal("ProjA", circular["project"]);
            Assert.Equal("ProjB", circular["parent"]);
            Assert.Equal(2, circular["depth"]);
            Assert.Equal("circular", circular["status"]);
            List<object> cyclePath = ObjectList(circular, "cycle_path");
            Assert.Equal(new object[] { "ProjA", "ProjB", "ProjA" }, cyclePath);
        }

        [Fact]
        public void Inspect_SelfInclude_FlaggedCircular()
        {
            AppendMasterRow("ProjSelf");
            WriteIncludeDbf(ProjectDir("ProjSelf"), "ProjSelf");

            Dictionary<string, object> data = DataOf(Call("inspect_project", Args("project_name", "ProjSelf")));
            List<Dictionary<string, object>> chain = ChainOf(data);
            Assert.Equal(2, chain.Count);
            Assert.Equal("circular", chain[1]["status"]);
            Assert.Equal(new object[] { "ProjSelf", "ProjSelf" }, ObjectList(chain[1], "cycle_path"));
        }

        [Fact]
        public void Inspect_UnknownProject_ReturnsNotFound()
        {
            ToolResult result = Call("inspect_project", Args("project_name", "NopeProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("not_registered", ErrorDetailsOf(result)["reason"]);
        }

        // --------------------------------------------------------------
        // create_project
        // --------------------------------------------------------------

        [Fact]
        public void Create_DefaultStarter_SuccessDestinationRowBackupAndIndexInvalidation()
        {
            RegisterDefaultStarter();
            byte[] masterBefore = MasterBytes();
            Assert.True(File.Exists(Path.Combine(_userRoot, "MASTER.NDX")));

            ToolResult result = Call("create_project", Args("project_name", "NewProj"));
            Dictionary<string, object> data = DataOf(result);
            string destination = ProjectDir("NewProj");

            Assert.Equal("NewProj", data["project_name"]);
            Assert.Equal(destination, data["directory"]);
            Assert.Equal(destination + "\\", data["path"]);
            Assert.Equal("Tab_Style_1_HD1080_titlebar", data["starter_name"]);
            Assert.Equal("ctz_archive", data["starter_kind"]);
            Assert.True(Directory.Exists(destination));

            // Destination contents from the synthetic starter archive.
            Assert.True(File.Exists(Path.Combine(destination, "include.DBF")));
            Assert.True(File.Exists(Path.Combine(destination, "cluster.DBF")));
            Assert.True(File.Exists(Path.Combine(destination, "computer.DBF")));
            Assert.True(File.Exists(Path.Combine(destination, "PROJECT.CIT")));
            // Phase H: clone stamps PROJECT.CIT internal name to the new project.
            Assert.Equal("NewProj", ProjectCitReader.TryReadInternalName(destination));
            List<Tuple<string, string>> includes = ReadIncludeRows(destination);
            Assert.Equal("Tab_Style_Include", Assert.Single(includes).Item1);

            // Registry row appended with real-format DATE/TIME, blank versions.
            Dictionary<string, object> row = Assert.Single(ReadMasterRows(),
                r => string.Equals(Convert.ToString(r["NAME"]), "NewProj", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("NewProj", Convert.ToString(row["TITLE"]).Trim());
            Assert.Equal(destination + "\\", Convert.ToString(row["PATH"]).Trim());
            Assert.Equal(string.Empty, Convert.ToString(row["MAJOR_VER"]).Trim());
            Assert.Equal(string.Empty, Convert.ToString(row["MINOR_VER"]).Trim());
            string date = Convert.ToString(row["DATE"]).Trim();
            string time = Convert.ToString(row["TIME"]).Trim();
            Assert.Matches(new Regex(@"^\d{2} [A-Z][a-z]{2} \d{4}$"), date);
            Assert.Matches(new Regex(@"^\d{2}:\d{2}$"), time);
            DateTime.ParseExact(date, "dd MMM yyyy", CultureInfo.InvariantCulture);
            DateTime.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture);

            // Returned registry row mirrors the persisted row.
            Dictionary<string, object> registryRow = Assert.IsType<Dictionary<string, object>>(data["registry_row"]);
            Assert.Equal("NewProj", registryRow["name"]);
            Assert.True((bool)registryRow["exists_on_disk"]);

            // Snapshot Backup of MASTER.DBF under the registry key (#5 scheme),
            // byte-identical to the pre-write registry; stale index removed.
            string backupPath = Assert.Single(ObjectList(data, "backups").Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(masterBefore, File.ReadAllBytes(backupPath));
            Assert.Contains("__citechmcp_registry__", backupPath);
            Assert.Contains(((string)data["operation_id"]).Substring(0, 8), Path.GetFileName(backupPath));
            string registryBackupDir = Path.Combine(_backupsDirectory, "__citechmcp_registry__");
            Assert.True(Directory.Exists(registryBackupDir));
            Assert.Single(Directory.GetFiles(registryBackupDir, "MASTER.DBF.*.bak"));
            Assert.False(File.Exists(Path.Combine(_userRoot, "MASTER.NDX")));

            // No staging leftovers; the new Project lists as a user Project.
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-create-*"));
            Dictionary<string, object> listed = FindProject(ProjectsOf(DataOf(Call("list_projects", Args()))), "NewProj");
            Assert.False((bool)listed["is_system_project"]);
            Assert.True((bool)listed["exists_on_disk"]);
        }

        [Fact]
        public void Create_ExplicitDiscoveredStarterByName_CaseInsensitiveSuccess()
        {
            string ctzPath = BuildSyntheticStarterCtz("MyStarter.ctz");
            _host.Starters.Add(new StarterProject("MyStarter", ctzPath));

            Dictionary<string, object> data = DataOf(Call("create_project",
                Args("project_name", "FromNamed", "starter_name", "mystarter.ctz")));
            Assert.Equal("MyStarter", data["starter_name"]);
            Assert.Equal("ctz_archive", data["starter_kind"]);
            Assert.True(Directory.Exists(ProjectDir("FromNamed")));
        }

        [Fact]
        public void Create_ExplicitAbsoluteCtzPath_Success()
        {
            string ctzPath = BuildSyntheticStarterCtz("CustomAbs.ctz");
            Dictionary<string, object> data = DataOf(Call("create_project",
                Args("project_name", "FromAbs", "starter_name", ctzPath)));
            Assert.Equal("CustomAbs", data["starter_name"]);
            Assert.True(Directory.Exists(ProjectDir("FromAbs")));
            Assert.True(File.Exists(Path.Combine(ProjectDir("FromAbs"), "cluster.DBF")));
        }

        [Fact]
        public void Create_ExplicitFolderStarter_Success()
        {
            string folder = BuildSyntheticStarterFolder("FolderStarter");
            Dictionary<string, object> data = DataOf(Call("create_project",
                Args("project_name", "FromFolder", "starter_name", folder)));
            Assert.Equal("FolderStarter", data["starter_name"]);
            Assert.Equal("folder", data["starter_kind"]);
            Assert.True(File.Exists(Path.Combine(ProjectDir("FromFolder"), "include.DBF")));
            Assert.True(File.Exists(Path.Combine(ProjectDir("FromFolder"), "computer.DBF")));
            Assert.Equal("FromFolder", ProjectCitReader.TryReadInternalName(ProjectDir("FromFolder")));
        }

        [Fact]
        public void Create_DefaultStarterMissing_FailsListingAvailableStarters()
        {
            string otherPath = BuildSyntheticStarterCtz("OtherStarter.ctz");
            _host.Starters.Add(new StarterProject("OtherStarter", otherPath));
            byte[] masterBefore = MasterBytes();

            ToolResult result = Call("create_project", Args("project_name", "NoDefaultProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("default_starter_missing", details["reason"]);
            Assert.Equal("Tab_Style_1_HD1080_titlebar", details["default_starter_name"] ?? "Tab_Style_1_HD1080_titlebar");
            List<object> available = Assert.IsType<List<object>>(details["available_starters"]);
            Assert.Contains(available, a => Convert.ToString(((Dictionary<string, object>)a)["name"]) == "OtherStarter");
            Assert.False(Directory.Exists(ProjectDir("NoDefaultProj")));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Fact]
        public void Create_UnknownStarterName_FailsListingAvailableStarters()
        {
            RegisterDefaultStarter();
            ToolResult result = Call("create_project",
                Args("project_name", "BadStarterProj", "starter_name", "NoSuchStarter"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("starter_not_found", details["reason"]);
            Assert.Contains(Assert.IsType<List<object>>(details["available_starters"]),
                a => Convert.ToString(((Dictionary<string, object>)a)["name"]) == "Tab_Style_1_HD1080_titlebar");
            Assert.False(Directory.Exists(ProjectDir("BadStarterProj")));
        }

        [Fact]
        public void Create_DuplicateRegistryNameCaseInsensitive_Rejected()
        {
            RegisterDefaultStarter();
            byte[] exampleIncludeBefore = ReadIncludeBytes(ProjectDir("Example"));
            ToolResult result = Call("create_project", Args("project_name", "example"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, result.Error.Code);
            Assert.Equal("duplicate_name", ErrorDetailsOf(result)["reason"]);
            Assert.Equal(exampleIncludeBefore, ReadIncludeBytes(ProjectDir("Example"))); // untouched
        }

        [Fact]
        public void Create_DuplicateOnDiskDirectory_RejectedAndNeverDeleted()
        {
            RegisterDefaultStarter();
            string orphan = ProjectDir("OrphanDir");
            Directory.CreateDirectory(orphan);
            File.WriteAllText(Path.Combine(orphan, "keep.txt"), "keep me");

            ToolResult result = Call("create_project", Args("project_name", "OrphanDir"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, result.Error.Code);
            Assert.Equal("duplicate_directory", ErrorDetailsOf(result)["reason"]);
            Assert.True(File.Exists(Path.Combine(orphan, "keep.txt"))); // pre-existing dir never deleted
        }

        [Fact]
        public void Create_InvalidNames_RejectedWithoutSideEffects()
        {
            RegisterDefaultStarter();
            byte[] masterBefore = MasterBytes();
            string[] invalidNames =
            {
                "../Evil", "Bad/Name", "Bad\\Name", "Bad:Name", "CON", "Bad.",
                new string('A', 65)
            };
            foreach (string invalid in invalidNames)
            {
                ToolResult result = Call("create_project", Args("project_name", invalid));
                Assert.False(result.Ok, "Name should have been rejected: " + invalid);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            }

            Assert.Equal(masterBefore, MasterBytes());
            Assert.False(Directory.Exists(Path.Combine(_root, "Evil")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-create-*"));
        }

        [Fact]
        public void Create_SystemClassifiedName_RejectedReadonly()
        {
            RegisterDefaultStarter();
            ToolResult result = Call("create_project", Args("project_name", "MyNew_Include"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, result.Error.Code);
            Assert.Equal("include_suffix", ErrorDetailsOf(result)["classifier_hit"]);
            Assert.False(Directory.Exists(ProjectDir("MyNew_Include")));
        }

        [Fact]
        public void Create_StudioRunning_LockoutNoDestinationNoRow()
        {
            RegisterDefaultStarter();
            byte[] masterBefore = MasterBytes();
            _host.StudioRunning = true;

            ToolResult result = Call("create_project", Args("project_name", "StudioBlockedProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.False(Directory.Exists(ProjectDir("StudioBlockedProj")));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Fact]
        public void Create_RuntimeRunning_LockoutNoDestinationNoRow()
        {
            RegisterDefaultStarter();
            byte[] masterBefore = MasterBytes();
            _host.RuntimeRunning = true;

            ToolResult result = Call("create_project", Args("project_name", "RuntimeBlockedProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("RuntimeBlockedProj", details["project_name"]);
            Assert.Equal("runtime_running", details["reason"]);
            Assert.False(Directory.Exists(ProjectDir("RuntimeBlockedProj")));
            Assert.Equal(masterBefore, MasterBytes());
            // Runtime check precedes both write locks: no lock files taken.
            Assert.False(File.Exists(Path.Combine(_locksDirectory, "__citechmcp_registry__.lock")));
            Assert.False(File.Exists(Path.Combine(_locksDirectory, "RuntimeBlockedProj.lock")));
        }

        [Fact]
        public void Create_RegistryLockHeld_FailsAfterCloneAndRollsBackDestination()
        {
            RegisterDefaultStarter();
            byte[] masterBefore = MasterBytes();
            string lockPath = Path.Combine(_locksDirectory, "__citechmcp_registry__.lock");

            using (FileStream hold = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                byte[] identity = Encoding.ASCII.GetBytes(
                    "pid=424242" + Environment.NewLine
                    + "timestamp=2026-12-11T10:00:00.0000000Z" + Environment.NewLine
                    + "project=__citechmcp_registry__" + Environment.NewLine);
                hold.Write(identity, 0, identity.Length);
                hold.Flush();

                ToolResult result = Call("create_project", Args("project_name", "RollbackProj"));
                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Dictionary<string, object> details = ErrorDetailsOf(result);
                Assert.Equal("registry_write_lock_held", details["reason"]);
                Assert.Equal(424242, details["owner_pid"]);
                Assert.False(Directory.Exists(ProjectDir("RollbackProj"))); // just-cloned dir rolled back
                Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-create-*"));
                Assert.Equal(masterBefore, MasterBytes());
            }

            // After release the same create succeeds from a clean state.
            DataOf(Call("create_project", Args("project_name", "RollbackProj")));
            Assert.True(Directory.Exists(ProjectDir("RollbackProj")));
        }

        [Fact]
        public void Create_CorruptStarterArchive_FailsAndLeavesNoDestinationOrStaging()
        {
            string badPath = Path.Combine(_root, "Starters", "Bad.ctz");
            Directory.CreateDirectory(Path.GetDirectoryName(badPath));
            File.WriteAllBytes(badPath, Encoding.ASCII.GetBytes("this is not a zip archive"));

            ToolResult result = Call("create_project",
                Args("project_name", "BadZipProj", "starter_name", badPath));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("starter_archive_invalid", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("BadZipProj")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-create-*"));
        }

        [Fact]
        public void Create_StarterWithoutIncludeTable_FailsSanityCheck()
        {
            string folder = Path.Combine(_root, "StarterFolders", "NoIncludeStarter");
            Directory.CreateDirectory(folder);
            string minimalProject = LocateFixtureDirectory("minimal-project");
            File.Copy(Path.Combine(minimalProject, "cluster.DBF"), Path.Combine(folder, "cluster.DBF"));

            ToolResult result = Call("create_project",
                Args("project_name", "NoIncludeProj", "starter_name", folder));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("starter_clone_invalid", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("NoIncludeProj")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-create-*"));
        }

        [Fact]
        public void Create_StarterWithoutProjectCit_FailsCloneInvalidNoDestination()
        {
            // Phase H: a clone without a stampable PROJECT.CIT (here:
            // absent entirely) fails the same starter_clone_invalid
            // sanity check before registration, leaving no destination.
            string ctzPath = BuildSyntheticStarterCtz("NoCitStarter.ctz", includeProjectCit: false);

            ToolResult result = Call("create_project",
                Args("project_name", "NoCitProj", "starter_name", ctzPath));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("starter_clone_invalid", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("NoCitProj")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-create-*"));
        }

        // --------------------------------------------------------------
        // set_project_includes
        // --------------------------------------------------------------

        [Fact]
        public void SetIncludes_SuccessCanonicalCasingCommentPreservedBackupAndHealth()
        {
            WriteIncludeDbfWithComments(ProjectDir("Example"),
                Tuple.Create("SA_Include", "keep me"),
                Tuple.Create("Library_Equipment", "old comment"));
            File.WriteAllBytes(Path.Combine(ProjectDir("Example"), "INCLUDE.NDX"), new byte[] { 7, 7 });
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));

            ToolResult result = Call("set_project_includes", Args(
                "project_name", "example",
                "includes", new List<object> { "tab_style_include", "sa_include" }));
            Dictionary<string, object> data = DataOf(result);

            Assert.Equal("Example", data["project_name"]);
            Assert.Equal(new object[] { "Tab_Style_Include", "SA_Include" }, ObjectList(data, "includes"));
            Assert.Equal("ok", data["chain_health"]);
            Assert.False((bool)data["has_broken_links"]);

            List<Tuple<string, string>> rows = ReadIncludeRows(ProjectDir("Example"));
            Assert.Equal(2, rows.Count);
            Assert.Equal("Tab_Style_Include", rows[0].Item1);
            Assert.Equal(string.Empty, rows[0].Item2);
            Assert.Equal("SA_Include", rows[1].Item1);
            Assert.Equal("keep me", rows[1].Item2); // retained target keeps its COMMENT

            string backupPath = Assert.Single(ObjectList(data, "backups").Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));
            Assert.Contains(Path.Combine(_backupsDirectory, "Example"), backupPath);
            Assert.False(File.Exists(Path.Combine(ProjectDir("Example"), "INCLUDE.NDX")));
        }

        [Fact]
        public void SetIncludes_ClearToEmpty_Success()
        {
            Dictionary<string, object> data = DataOf(Call("set_project_includes", Args(
                "project_name", "Example",
                "includes", new List<object>())));
            Assert.Empty(ObjectList(data, "includes"));
            Assert.Empty(ReadIncludeRows(ProjectDir("Example")));

            Dictionary<string, object> inspected = DataOf(Call("inspect_project", Args("project_name", "Example")));
            Assert.Equal("ok", inspected["chain_health"]);
            Assert.Single(ChainOf(inspected)); // root only
        }

        [Fact]
        public void SetIncludes_CycleRejectedWithCyclePathAndBytesUnchanged()
        {
            AppendMasterRow("ProjA");
            AppendMasterRow("ProjB");
            WriteIncludeDbf(ProjectDir("ProjA"), "ProjB");
            WriteIncludeDbf(ProjectDir("ProjB"));
            byte[] projBBefore = ReadIncludeBytes(ProjectDir("ProjB"));

            ToolResult result = Call("set_project_includes", Args(
                "project_name", "ProjB",
                "includes", new List<object> { "ProjA" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Assert.Equal("include_broken", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("circular_include", details["reason"]);
            Assert.Equal(new object[] { "ProjB", "ProjA", "ProjB" }, Assert.IsType<List<object>>(details["cycle_path"]));
            Assert.Equal(projBBefore, ReadIncludeBytes(ProjectDir("ProjB")));
        }

        [Fact]
        public void SetIncludes_SelfIncludeRejected()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            ToolResult result = Call("set_project_includes", Args(
                "project_name", "Example",
                "includes", new List<object> { "example" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("self_include", details["reason"]);
            Assert.Equal(new object[] { "Example", "Example" }, Assert.IsType<List<object>>(details["cycle_path"]));
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }

        [Fact]
        public void SetIncludes_DuplicateCaseInsensitiveRejected()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            ToolResult result = Call("set_project_includes", Args(
                "project_name", "Example",
                "includes", new List<object> { "SA_Include", "sa_include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("duplicate_include", details["reason"]);
            List<object> duplicates = Assert.IsType<List<object>>(details["duplicates"]);
            Assert.Contains(duplicates, d => Convert.ToString(((Dictionary<string, object>)d)["name"]) == "sa_include");
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }

        [Fact]
        public void SetIncludes_MissingTargetsRejectedBothKinds()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));

            ToolResult notRegistered = Call("set_project_includes", Args(
                "project_name", "Example",
                "includes", new List<object> { "SA_Include", "NoSuchProj" }));
            Assert.False(notRegistered.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, notRegistered.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(notRegistered);
            Assert.Equal("missing_target", details["reason"]);
            List<object> missing = Assert.IsType<List<object>>(details["missing_targets"]);
            Dictionary<string, object> missingEntry = Assert.Single(missing.Cast<Dictionary<string, object>>().ToList());
            Assert.Equal("NoSuchProj", missingEntry["name"]);
            Assert.Equal("not_registered", missingEntry["reason"]);

            // qq is registered (captured MASTER) but its temp directory is absent.
            ToolResult missingDirectory = Call("set_project_includes", Args(
                "project_name", "Example",
                "includes", new List<object> { "qq" }));
            Assert.False(missingDirectory.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, missingDirectory.Error.Code);
            Dictionary<string, object> dirEntry = Assert.Single(
                Assert.IsType<List<object>>(ErrorDetailsOf(missingDirectory)["missing_targets"])
                    .Cast<Dictionary<string, object>>().ToList());
            Assert.Equal("qq", dirEntry["name"]);
            Assert.Equal("directory_missing", dirEntry["reason"]);

            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }

        [Fact]
        public void SetIncludes_SystemProjectBlockedReadonly()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("System"));
            ToolResult result = Call("set_project_includes", Args(
                "project_name", "System",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, result.Error.Code);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("System")));
        }

        [Fact]
        public void SetIncludes_StudioLockoutBlocksWriteButReadsStillWork()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            _host.StudioRunning = true;

            ToolResult result = Call("set_project_includes", Args(
                "project_name", "Example",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
            Assert.True(Call("inspect_project", Args("project_name", "Example")).Ok);
        }

        [Fact]
        public void SetIncludes_RuntimeLockoutBlocksWriteButReadsStillWork()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            _host.RuntimeRunning = true;

            ToolResult result = Call("set_project_includes", Args(
                "project_name", "Example",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("Example", details["project_name"]);
            Assert.Equal("runtime_running", details["reason"]);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
            Assert.True(Call("inspect_project", Args("project_name", "Example")).Ok);
        }

        [Fact]
        public void SetIncludes_WriteLockHeldFailsFastWithOwnerInfoThenSucceeds()
        {
            string lockPath = Path.Combine(_locksDirectory, "Example.lock");
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            using (FileStream hold = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                byte[] identity = Encoding.ASCII.GetBytes(
                    "pid=777" + Environment.NewLine
                    + "timestamp=2026-12-11T11:00:00.0000000Z" + Environment.NewLine
                    + "project=Example" + Environment.NewLine);
                hold.Write(identity, 0, identity.Length);
                hold.Flush();

                ToolResult result = Call("set_project_includes", Args(
                    "project_name", "Example",
                    "includes", new List<object> { "SA_Include" }));
                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Dictionary<string, object> details = ErrorDetailsOf(result);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Equal(777, details["owner_pid"]);
                Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
            }

            DataOf(Call("set_project_includes", Args(
                "project_name", "Example",
                "includes", new List<object> { "SA_Include" })));
            Assert.Equal("SA_Include", Assert.Single(ReadIncludeRows(ProjectDir("Example"))).Item1);
        }

        [Fact]
        public void SetIncludes_MissingIncludeTableRefusedWithoutCreatingOne()
        {
            AppendMasterRow("NoTableProj");
            Directory.CreateDirectory(ProjectDir("NoTableProj"));

            ToolResult result = Call("set_project_includes", Args(
                "project_name", "NoTableProj",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Assert.Equal("include_table_missing", ErrorDetailsOf(result)["reason"]);
            Assert.False(File.Exists(Path.Combine(ProjectDir("NoTableProj"), "INCLUDE.DBF")));
        }

        [Fact]
        public void SetIncludes_UnknownProject_ReturnsNotFound()
        {
            ToolResult result = Call("set_project_includes", Args(
                "project_name", "NopeProj",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        // --------------------------------------------------------------
        // list_starter_styles (#38, ADR-0019 + Spike B addendum)
        // --------------------------------------------------------------

        [Fact]
        public void ListStarterStyles_DiscoversStylesFromCtzPeek_OmitsMissingClassic()
        {
            _host.Starters.Add(new StarterProject(
                "SA_Style_1_MultiRes",
                BuildStarterCtzWithIncludes("SA_Style_1_MultiRes.ctz", "SA_Include", "SA_Library", "SA_Controls")));
            _host.Starters.Add(new StarterProject(
                "Tab_Style_1_HD1080_titlebar",
                BuildStarterCtzWithIncludes("Tab_Style_1_HD1080_titlebar.ctz", "Tab_Style_Include")));
            _host.Starters.Add(new StarterProject(
                "Tab_Style_1_XGA_titlebar",
                BuildStarterCtzWithIncludes("Tab_Style_1_XGA_titlebar.ctz", "Tab_Style_Include")));
            _host.Starters.Add(new StarterProject(
                "SxW_Style_1_HD1080_titlebar",
                BuildStarterCtzWithIncludes("SxW_Style_1_HD1080_titlebar.ctz", "SxW_Style_Include", "Library_Equipment")));

            WriteIncludeDbf(ProjectDir("SxW_Style_Include"), "Tab_Style_Include", "Library_Controls");
            WriteIncludeDbf(ProjectDir("Library_Equipment"), "Library_Controls");
            WriteCtt(ProjectDir("Tab_Style_Include"), "tab_style_1.ctt",
                "blank@XGA", "blank@HD1080", "poppa@XGA", "poppa@WUXGA", "blank@SXGA", "extra@XGA");
            WriteCtt(ProjectDir("SA_Include"), "situational_awareness.ctt",
                "faceplate@-HD1080", "blank@-HD1080", "headerbar@-HD1080", "information@-HD1080", "faceplateheader@-HD1080", "extra@-HD1080");

            Dictionary<string, object> data = DataOf(Call("list_starter_styles", Args()));
            Assert.Equal(4, data["total_starters"]);
            List<Dictionary<string, object>> styles = Assert.IsType<List<object>>(data["styles"])
                .Cast<Dictionary<string, object>>().ToList();
            Assert.Equal(3, styles.Count);
            Assert.DoesNotContain(styles, s => Convert.ToString(s["style"]) == "classic");

            Dictionary<string, object> tab = FindStyle(styles, "tab_style");
            Assert.Equal("Tab_Style_1_HD1080_titlebar", tab["default_starter"]);
            Assert.Equal(new object[] { "Tab_Style_1_HD1080_titlebar", "Tab_Style_1_XGA_titlebar" }, StringListOf(tab, "starters"));
            Assert.Equal(new object[] { "Tab_Style_Include" }, StringListOf(tab, "default_includes"));
            Assert.Equal(new object[] { "Tab_Style_Include", "Library_Controls" }, StringListOf(tab, "transitive_includes"));
            Assert.Equal(new object[] { "blank@HD1080", "blank@XGA", "poppa@XGA", "poppa@WUXGA", "blank@SXGA" }, StringListOf(tab, "sample_templates"));
            Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(tab["description"])));

            Dictionary<string, object> sa = FindStyle(styles, "situational_awareness");
            Assert.Equal("SA_Style_1_MultiRes", sa["default_starter"]);
            Assert.Equal(new object[] { "SA_Include", "SA_Library", "SA_Controls" }, StringListOf(sa, "default_includes"));
            Assert.Equal(new object[] { "SA_Include", "Include", "SA_Controls", "SA_Library" }, StringListOf(sa, "transitive_includes"));
            Assert.Equal(new object[] { "blank@-HD1080", "faceplate@-HD1080", "headerbar@-HD1080", "information@-HD1080", "faceplateheader@-HD1080" }, StringListOf(sa, "sample_templates"));

            Dictionary<string, object> other = FindStyle(styles, "other");
            Assert.Equal("SxW_Style_1_HD1080_titlebar", other["default_starter"]);
            Assert.Equal(new object[] { "SxW_Style_Include", "Tab_Style_Include", "Library_Controls", "Library_Equipment" }, StringListOf(other, "transitive_includes"));
        }

        [Fact]
        public void ListStarterStyles_BogusNonMagicCtt_YieldsZeroSampleTemplates()
        {
            // Medium #2 regression: a bogus/non-magic .ctt with 0x01 at
            // offset 16 (and a capacity claim at offset 12) must yield
            // zero sample_templates — the shared directory reader's
            // 09 00 0C 00 magic check applies, no CP1252 garbage names.
            _host.Starters.Add(new StarterProject(
                "Tab_Style_1_HD1080_titlebar",
                BuildStarterCtzWithIncludes("Tab_Style_1_HD1080_titlebar.ctz", "Tab_Style_Include")));

            string tabDir = ProjectDir("Tab_Style_Include");
            Directory.CreateDirectory(tabDir);
            byte[] bogus = new byte[16 + 42];
            bogus[12] = 1; // claimed capacity = 1 (old duplicate parser trusted this)
            bogus[16] = 1; // old parser's "live" flag
            byte[] garbageName = Encoding.ASCII.GetBytes("Garbage@HD1080");
            Array.Copy(garbageName, 0, bogus, 18, garbageName.Length);
            File.WriteAllBytes(Path.Combine(tabDir, "tab_style_1.ctt"), bogus);

            Dictionary<string, object> data = DataOf(Call("list_starter_styles", Args()));
            List<Dictionary<string, object>> styles = Assert.IsType<List<object>>(data["styles"])
                .Cast<Dictionary<string, object>>().ToList();
            Dictionary<string, object> tab = FindStyle(styles, "tab_style");
            Assert.Empty(StringListOf(tab, "sample_templates"));
        }

        [Fact]
        public void ListStarterStyles_OversizedIncludeDbfInCtz_SkippedCleanlyByPeekCap()
        {
            // Low #5 regression: an INCLUDE.DBF .ctz entry over the
            // 16 MB peek cap is skipped cleanly (empty includes, no
            // throw/OOM) instead of being copied unbounded into memory.
            string starterDirectory = Path.Combine(_root, "Starters");
            Directory.CreateDirectory(starterDirectory);
            string path = Path.Combine(starterDirectory, "Tab_Style_1_HD1080_titlebar.ctz");
            byte[] oversized = new byte[(16 * 1024 * 1024) + 1];
            using (FileStream stream = new FileStream(path, FileMode.CreateNew))
            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                WriteZipEntry(archive, "include.DBF", oversized);
            }

            _host.Starters.Add(new StarterProject("Tab_Style_1_HD1080_titlebar", path));

            Dictionary<string, object> data = DataOf(Call("list_starter_styles", Args()));
            List<Dictionary<string, object>> styles = Assert.IsType<List<object>>(data["styles"])
                .Cast<Dictionary<string, object>>().ToList();
            Dictionary<string, object> tab = FindStyle(styles, "tab_style");
            Assert.Empty(StringListOf(tab, "default_includes"));
            Assert.Empty(StringListOf(tab, "transitive_includes"));
            Assert.Empty(StringListOf(tab, "sample_templates"));
        }

        [Fact]
        public void ListStarterStyles_NoStarters_ReturnsEmptyStylesAndZeroTotal()
        {
            Dictionary<string, object> data = DataOf(Call("list_starter_styles", Args()));
            Assert.Equal(0, data["total_starters"]);
            Assert.Empty(Assert.IsType<List<object>>(data["styles"]));
        }

        [Fact]
        public void ListStarterStyles_FolderStarter_DiscoveredViaHost()
        {
            string folder = BuildSyntheticStarterFolder("SA_Style_1_MultiRes");
            _host.Starters.Add(new StarterProject("SA_Style_1_MultiRes", folder));

            Dictionary<string, object> data = DataOf(Call("list_starter_styles", Args()));
            Assert.Equal(1, data["total_starters"]);
            List<Dictionary<string, object>> styles = Assert.IsType<List<object>>(data["styles"])
                .Cast<Dictionary<string, object>>().ToList();
            Dictionary<string, object> sa = FindStyle(styles, "situational_awareness");
            Assert.Equal("SA_Style_1_MultiRes", sa["default_starter"]);
            Assert.Equal(new object[] { "Tab_Style_Include" }, StringListOf(sa, "default_includes"));
        }

        // --------------------------------------------------------------
        // create_project starter_style / additive includes (#38)
        // --------------------------------------------------------------

        [Fact]
        public void Create_WithStarterStyleAndAdditiveIncludes_ResolvesDefaultAndAppendsDeduped()
        {
            _host.Starters.Add(new StarterProject(
                "SA_Style_1_MultiRes",
                BuildStarterCtzWithIncludes("SA_Style_1_MultiRes.ctz", "SA_Include", "SA_Library", "SA_Controls")));

            Dictionary<string, object> data = DataOf(Call("create_project", Args(
                "project_name", "StyleProj",
                "starter_style", "situational_awareness",
                "includes", new List<object> { "library_controls", "sa_include", "Library_Equipment", "LIBRARY_CONTROLS" })));

            Assert.Equal("SA_Style_1_MultiRes", data["starter_name"]);
            Assert.Equal("situational_awareness", data["starter_style"]);
            object[] expected = { "SA_Include", "SA_Library", "SA_Controls", "Library_Controls", "Library_Equipment" };
            Assert.Equal(expected, ObjectList(data, "includes"));
            Assert.Equal(expected, ReadIncludeRows(ProjectDir("StyleProj")).Select(r => (object)r.Item1).ToArray());
            Assert.Equal(2, ObjectList(data, "backups").Count); // MASTER.DBF + INCLUDE.DBF
            Assert.True(Directory.Exists(ProjectDir("StyleProj")));
            Assert.Single(ReadMasterRows(), r => string.Equals(Convert.ToString(r["NAME"]), "StyleProj", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void Create_BothStarterNameAndStyle_ValidationFailedNoSideEffects()
        {
            RegisterDefaultStarter();
            byte[] masterBefore = MasterBytes();

            ToolResult result = Call("create_project", Args(
                "project_name", "ConflictProj",
                "starter_name", "Tab_Style_1_HD1080_titlebar",
                "starter_style", "tab_style"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("validation_failed", result.Error.WireCode);
            Assert.Equal("starter_selection_conflict", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("ConflictProj")));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Fact]
        public void Create_UnknownOrUninstalledStarterStyle_ValidationFailedListsAvailable()
        {
            RegisterDefaultStarter();

            ToolResult missing = Call("create_project", Args(
                "project_name", "ClassicProj",
                "starter_style", "classic"));
            Assert.False(missing.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, missing.Error.Code);
            List<object> available = Assert.IsType<List<object>>(ErrorDetailsOf(missing)["available_styles"]);
            Assert.Contains("tab_style", available.Select(a => Convert.ToString(a)).ToList());
            Assert.DoesNotContain("classic", available.Select(a => Convert.ToString(a)).ToList());

            ToolResult bogus = Call("create_project", Args(
                "project_name", "BogusStyleProj",
                "starter_style", "bogus_style"));
            Assert.False(bogus.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, bogus.Error.Code);
            Assert.False(Directory.Exists(ProjectDir("ClassicProj")));
            Assert.False(Directory.Exists(ProjectDir("BogusStyleProj")));
        }

        [Fact]
        public void Create_AdditiveIncludesMissingTarget_RollsBackDestinationAndMasterUnchanged()
        {
            RegisterDefaultStarter();
            byte[] masterBefore = MasterBytes();

            ToolResult result = Call("create_project", Args(
                "project_name", "BadIncludeProj",
                "includes", new List<object> { "NoSuchProj" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Assert.Equal("missing_target", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("BadIncludeProj")));
            Assert.Equal(masterBefore, MasterBytes());
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-create-*"));
        }

        [Fact]
        public void Create_AdditiveIncludesSelfInclude_RollsBack()
        {
            RegisterDefaultStarter();
            byte[] masterBefore = MasterBytes();

            ToolResult result = Call("create_project", Args(
                "project_name", "SelfIncludeProj",
                "includes", new List<object> { "selfincludeproj" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Assert.Equal("self_include", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("SelfIncludeProj")));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Fact]
        public void Create_AdditiveIncludesCycle_RollsBack()
        {
            RegisterDefaultStarter();
            WriteIncludeDbf(ProjectDir("SA_Include"), "CycleProj");
            byte[] masterBefore = MasterBytes();

            ToolResult result = Call("create_project", Args(
                "project_name", "CycleProj",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Assert.Equal("circular_include", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("CycleProj")));
            Assert.Equal(masterBefore, MasterBytes());
        }

        // --------------------------------------------------------------
        // set_project_includes modes (#38)
        // --------------------------------------------------------------

        [Fact]
        public void SetIncludes_AddMode_AppendsNewSkipsAlreadyPresentPreservesOrderAndComments()
        {
            WriteIncludeDbfWithComments(ProjectDir("Example"),
                Tuple.Create("SA_Include", "keep me"),
                Tuple.Create("Library_Equipment", "old comment"));

            Dictionary<string, object> data = DataOf(Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "add",
                "includes", new List<object> { "tab_style_include", "sa_include", "Library_Controls" })));

            Assert.Equal("add", data["mode"]);
            Assert.Equal(new object[] { "SA_Include", "Library_Equipment", "Tab_Style_Include", "Library_Controls" }, ObjectList(data, "includes"));
            Assert.Equal("ok", data["chain_health"]);
            List<Tuple<string, string>> rows = ReadIncludeRows(ProjectDir("Example"));
            Assert.Equal(new[] { "SA_Include", "Library_Equipment", "Tab_Style_Include", "Library_Controls" }, rows.Select(r => r.Item1).ToArray());
            Assert.Equal("keep me", rows[0].Item2);
            Assert.Equal("old comment", rows[1].Item2);
            Assert.Equal(string.Empty, rows[2].Item2);
        }

        [Fact]
        public void SetIncludes_AddMode_DuplicateWithinInputRejectedBytesUnchanged()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            ToolResult result = Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "add",
                "includes", new List<object> { "SA_Include", "sa_include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Assert.Equal("duplicate_include", ErrorDetailsOf(result)["reason"]);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }

        [Fact]
        public void SetIncludes_AddMode_MissingTargetAndSelfIncludeRejected()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));

            ToolResult missing = Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "add",
                "includes", new List<object> { "NoSuchProj" }));
            Assert.False(missing.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, missing.Error.Code);
            Assert.Equal("missing_target", ErrorDetailsOf(missing)["reason"]);

            ToolResult self = Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "add",
                "includes", new List<object> { "example" }));
            Assert.False(self.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, self.Error.Code);
            Assert.Equal("self_include", ErrorDetailsOf(self)["reason"]);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }

        [Fact]
        public void SetIncludes_AddMode_CycleRejected()
        {
            AppendMasterRow("ProjA");
            AppendMasterRow("ProjB");
            WriteIncludeDbf(ProjectDir("ProjA"), "ProjB");
            WriteIncludeDbf(ProjectDir("ProjB"));
            byte[] before = ReadIncludeBytes(ProjectDir("ProjB"));

            ToolResult result = Call("set_project_includes", Args(
                "project_name", "ProjB",
                "mode", "add",
                "includes", new List<object> { "ProjA" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Assert.Equal("circular_include", ErrorDetailsOf(result)["reason"]);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("ProjB")));
        }

        [Fact]
        public void SetIncludes_RemoveMode_RemovesCaseInsensitivePreservesOrder()
        {
            WriteIncludeDbfWithComments(ProjectDir("Example"),
                Tuple.Create("SA_Include", "keep me"),
                Tuple.Create("Library_Equipment", "drop me"),
                Tuple.Create("Tab_Style_Include", "also keep"));

            Dictionary<string, object> data = DataOf(Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "remove",
                "includes", new List<object> { "library_equipment" })));

            Assert.Equal("remove", data["mode"]);
            Assert.Equal(new object[] { "SA_Include", "Tab_Style_Include" }, ObjectList(data, "includes"));
            Assert.Equal("ok", data["chain_health"]);
            List<Tuple<string, string>> rows = ReadIncludeRows(ProjectDir("Example"));
            Assert.Equal(new[] { "SA_Include", "Tab_Style_Include" }, rows.Select(r => r.Item1).ToArray());
            Assert.Equal("keep me", rows[0].Item2);
            Assert.Equal("also keep", rows[1].Item2);
        }

        [Fact]
        public void SetIncludes_RemoveMode_NotPresentTargetNotFoundBytesUnchanged()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            ToolResult result = Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "remove",
                "includes", new List<object> { "CSV_Include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("not_found", result.Error.WireCode);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }

        [Fact]
        public void SetIncludes_RemoveMode_DuplicateWithinInputRejected()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            ToolResult result = Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "remove",
                "includes", new List<object> { "SA_Include", "sa_include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.IncludeBroken, result.Error.Code);
            Assert.Equal("duplicate_include", ErrorDetailsOf(result)["reason"]);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }

        [Fact]
        public void SetIncludes_InvalidMode_ValidationFailedBytesUnchanged()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            ToolResult result = Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "append",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("validation_failed", result.Error.WireCode);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }

        [Fact]
        public void SetIncludes_ExplicitReplaceMode_BehavesLikeDefault()
        {
            Dictionary<string, object> data = DataOf(Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "replace",
                "includes", new List<object> { "SA_Include" })));
            Assert.Equal("replace", data["mode"]);
            Assert.Equal(new object[] { "SA_Include" }, ObjectList(data, "includes"));
            Assert.Equal("SA_Include", Assert.Single(ReadIncludeRows(ProjectDir("Example"))).Item1);
        }

        [Fact]
        public void SetIncludes_AddAndRemoveModes_StudioLockoutBlocks()
        {
            byte[] before = ReadIncludeBytes(ProjectDir("Example"));
            _host.StudioRunning = true;

            ToolResult add = Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "add",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(add.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, add.Error.Code);

            ToolResult remove = Call("set_project_includes", Args(
                "project_name", "Example",
                "mode", "remove",
                "includes", new List<object> { "SA_Include" }));
            Assert.False(remove.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, remove.Error.Code);
            Assert.Equal(before, ReadIncludeBytes(ProjectDir("Example")));
        }
    }
}
