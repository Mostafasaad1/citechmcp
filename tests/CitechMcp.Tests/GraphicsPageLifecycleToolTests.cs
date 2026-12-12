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
    /// Ticket #26 lifecycle tests: <c>copy_graphics_page</c>,
    /// <c>delete_graphics_page</c> (coordinated fallback), and
    /// <c>overwrite:true</c> on create, through the dispatch boundary
    /// against temp fixture Projects (captured PAGES header + crafted
    /// live rows, captured pgdynobj.DBF header/rows, fake page
    /// `.ctg`/`.ctF` files) with the fake Builder bridge and fake
    /// index rebuilder. The real install is never touched and no
    /// Citect processes are launched.
    /// </summary>
    public sealed class GraphicsPageLifecycleToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly FakeProjectIndexRebuilder _rebuilder;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public GraphicsPageLifecycleToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpGraphicsLifecycleTests-" + Guid.NewGuid().ToString("N"));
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
            _rebuilder = new FakeProjectIndexRebuilder();
            _registry = new ToolRegistry();
            _registry.Register(CreateGraphicsPageTool.CreateDefinition());
            _registry.Register(CopyGraphicsPageTool.CreateDefinition());
            _registry.Register(DeleteGraphicsPageTool.CreateDefinition());
            _registry.Register(ListGraphicsPagesTool.CreateDefinition());

            _context = new ToolContext(_host, _bridge, null)
            {
                LocksDirectoryOverride = _locksDirectory,
                BackupsDirectoryOverride = _backupsDirectory,
                IndexRebuilder = _rebuilder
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
                    Tuple.Create("TITLE", "Home Page"),
                    Tuple.Create("PAGE_INCL", "Standard")),
                Row(
                    Tuple.Create("NAME", "RowOnlyPage"),
                    Tuple.Create("TITLE", "Row Only")),
                Row(
                    Tuple.Create("NAME", "OtherPage"),
                    Tuple.Create("TITLE", "Other Page")));
            File.WriteAllBytes(ProjectFile(mainDir, "Home.ctg"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(ProjectFile(mainDir, "Home.ctF"), new byte[] { 10, 11, 12 });
            File.WriteAllBytes(ProjectFile(mainDir, "Home.rdb"), new byte[] { 77 });
            File.WriteAllBytes(ProjectFile(mainDir, "OrphanFile.ctg"), new byte[] { 4 });
            File.WriteAllBytes(ProjectFile(mainDir, "OrphanFile.ctF"), new byte[] { 40 });
            File.WriteAllBytes(ProjectFile(mainDir, "CtFOnly.ctF"), new byte[] { 41 });
            File.WriteAllBytes(ProjectFile(mainDir, "OtherPage.ctg"), new byte[] { 5 });
            File.WriteAllBytes(ProjectFile(mainDir, "OtherPage.ctF"), new byte[] { 50, 51 });
            File.Copy(Path.Combine(fixture, "Standard.ctt"), ProjectFile(mainDir, "Standard.ctt"));
            File.WriteAllBytes(ProjectFile(mainDir, "PAGES.NDX"), new byte[] { 60, 60, 60 });
            File.Copy(Path.Combine(fixture, "pgdynobj.DBF"), ProjectFile(mainDir, "pgdynobj.DBF"));
            File.WriteAllBytes(ProjectFile(mainDir, "pgdynobj.NDX"), new byte[] { 70, 70 });
            WriteIncludeDbf(mainDir, IncludeProject);

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            File.Copy(Path.Combine(fixture, "pages.DBF"), ProjectFile(includeDir, "PAGES.DBF"));
            RewriteTable(includeDir, "PAGES.DBF",
                Row(
                    Tuple.Create("NAME", "IncOnlyPage"),
                    Tuple.Create("TITLE", "Include Only")));
            File.WriteAllBytes(ProjectFile(includeDir, "IncOnlyPage.ctg"), new byte[] { 6 });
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

        private void AppendPagesRow(string projectDirectory, string pageName)
        {
            string path = ProjectFile(projectDirectory, "PAGES.DBF");
            DbfTableFile table = DbfTableFile.ReadFromFile(path);
            byte[] raw = table.CreateBlankRecordBytes();
            table.ApplyFieldValue(raw, table.FindField("NAME"), pageName);
            table.Records.Add(new DbfRecord(table.Records.Count, false, raw, table.DecodeRecord(raw)));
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

        private string MainFile(params string[] parts)
        {
            string path = ProjectDir(MainProject);
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
        }

        private static Dictionary<string, object> Data(ToolResult result)
        {
            Assert.True(result.Ok, result.Error != null ? result.Error.Message : "expected success");
            return (Dictionary<string, object>)result.Data;
        }

        private static string ErrorCode(ToolResult result)
        {
            Assert.False(result.Ok);
            return result.Error.Code.ToWireString();
        }

        private static Dictionary<string, object> ErrorDetails(ToolResult result)
        {
            return (Dictionary<string, object>)result.Error.Details;
        }

        private static List<object> ObjectList(Dictionary<string, object> data, string key)
        {
            return (List<object>)data[key];
        }

        private static string FindBackup(List<object> backups, string sourceFileName)
        {
            foreach (object item in backups)
            {
                string path = Convert.ToString(item);
                string fileName = Path.GetFileName(path);
                if (fileName.StartsWith(sourceFileName + ".", StringComparison.OrdinalIgnoreCase))
                {
                    return path;
                }
            }

            return null;
        }

        private static void AssertBackupBytesEqual(List<object> backups, string sourceFileName, byte[] expected)
        {
            string backup = FindBackup(backups, sourceFileName);
            Assert.NotNull(backup);
            Assert.True(File.Exists(backup), "backup should exist: " + backup);
            Assert.Equal(expected, File.ReadAllBytes(backup));
        }

        private static void AssertSharedOperation(Dictionary<string, object> data, List<object> backups)
        {
            string operationId = Convert.ToString(data["operation_id"]);
            Assert.False(string.IsNullOrEmpty(operationId));
            string token = operationId.Substring(0, 8);
            foreach (object item in backups)
            {
                Assert.Contains("." + token, Path.GetFileName(Convert.ToString(item)));
            }
        }

        private bool HasLivePagesRow(string pageName)
        {
            DbfTableFile table = DbfTableFile.ReadFromFile(MainFile("PAGES.DBF"));
            foreach (DbfRecord record in table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                object value;
                if (record.Values.TryGetValue("NAME", out value)
                    && string.Equals(Convert.ToString(value).Trim(), pageName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private int CountBackupFiles()
        {
            if (!Directory.Exists(_backupsDirectory))
            {
                return 0;
            }

            return Directory.GetFiles(_backupsDirectory, "*", SearchOption.AllDirectories).Length;
        }

        // --------------------------------------------------------------
        // copy_graphics_page
        // --------------------------------------------------------------

        [Fact]
        public void Copy_Success_BridgeLaneAndFilesystemVerification()
        {
            byte[] pagesBefore = File.ReadAllBytes(MainFile("PAGES.DBF"));
            byte[] homeCtgBefore = File.ReadAllBytes(MainFile("Home.ctg"));
            _bridge.CopyGraphicsPageHook = delegate (string project, string source, string target)
            {
                // Simulate the proven PageSaveAs side effects: target
                // .ctg/.ctF pair plus one live PAGES row.
                Assert.Equal(MainProject, project);
                Assert.Equal("Home", source);
                File.WriteAllBytes(MainFile(target + ".ctg"), homeCtgBefore);
                File.WriteAllBytes(MainFile(target + ".ctF"), new byte[] { 10, 11, 12 });
                AppendPagesRow(ProjectDir(MainProject), target);
            };

            ToolResult result = Call("copy_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "source_page_name", "home" },
                { "target_page_name", "HomeCopy" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.Equal("Home", data["source_page_name"]); // canonical stored casing
            Assert.Equal("HomeCopy", data["target_page_name"]);
            Assert.Equal(MainProject, data["source_project"]);
            Assert.Equal("filesystem", data["verified_via"]);
            Assert.True((bool)data["has_file"]);
            Assert.True((bool)data["has_pages_row"]);

            List<object> backups = ObjectList(data, "backups");
            Assert.Single(backups);
            AssertBackupBytesEqual(backups, "PAGES.DBF", pagesBefore);
            AssertSharedOperation(data, backups);

            // Bridge lane recorded (production PageOpen+PageSaveAs order
            // is proven in GraphicsBuilderBridgeTests).
            Assert.Equal(1, _bridge.CopyPageCallCount);
            FakeGraphicsBuilderBridge.CopiedGraphicsPageRequest copied = Assert.Single(_bridge.CopiedPages);
            Assert.Equal(MainProject, copied.ProjectName);
            Assert.Equal("Home", copied.SourcePageName);
            Assert.Equal("HomeCopy", copied.TargetPageName);
            Assert.Equal("HomeCopy", _bridge.ActivePage);

            // Source untouched; target independent.
            Assert.Equal(homeCtgBefore, File.ReadAllBytes(MainFile("Home.ctg")));
            Assert.True(HasLivePagesRow("Home"));
            Assert.True(HasLivePagesRow("HomeCopy"));
            Assert.True(File.Exists(MainFile("HomeCopy.ctF")));
        }

        [Fact]
        public void Copy_IgnoresStudioAndRuntimeLockout()
        {
            // Builder-mediated lane: no studio/runtime lockout (like create).
            _host.StudioRunning = true;
            _host.RuntimeRunning = true;
            _bridge.CopyGraphicsPageHook = delegate (string project, string source, string target)
            {
                File.WriteAllBytes(MainFile(target + ".ctg"), new byte[] { 1 });
                AppendPagesRow(ProjectDir(MainProject), target);
            };

            ToolResult result = Call("copy_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "source_page_name", "Home" },
                { "target_page_name", "StudioCopy" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.Equal("StudioCopy", data["target_page_name"]);
            Assert.Single(_bridge.CopiedPages);
        }

        [Fact]
        public void Copy_TargetExistsRefusedWithZeroBridgeWrites()
        {
            ToolResult byRow = Call("copy_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "source_page_name", "Home" },
                { "target_page_name", "rowonlypage" }
            });
            Assert.Equal("validation_failed", ErrorCode(byRow));
            Dictionary<string, object> rowDetails = ErrorDetails(byRow);
            Assert.Equal("page_exists", rowDetails["reason"]);
            Assert.True((bool)rowDetails["has_pages_row"]);

            ToolResult byFile = Call("copy_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "source_page_name", "Home" },
                { "target_page_name", "ORPHANFILE" }
            });
            Assert.Equal("validation_failed", ErrorCode(byFile));
            Dictionary<string, object> fileDetails = ErrorDetails(byFile);
            Assert.Equal("page_exists", fileDetails["reason"]);
            Assert.True((bool)fileDetails["has_file"]);

            ToolResult selfCopy = Call("copy_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "source_page_name", "Home" },
                { "target_page_name", "home" }
            });
            Assert.Equal("validation_failed", ErrorCode(selfCopy));
            Assert.Equal("page_exists", ErrorDetails(selfCopy)["reason"]);

            Assert.Equal(0, _bridge.CopyPageCallCount);
            Assert.Empty(_bridge.CopiedPages);
            Assert.Equal(0, CountBackupFiles());
        }

        [Fact]
        public void Copy_SourceIncludeOnlyAndMissingAreNotFound()
        {
            ToolResult includeOnly = Call("copy_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "source_page_name", "IncOnlyPage" },
                { "target_page_name", "BrandNewCopy" }
            });
            Assert.Equal("not_found", ErrorCode(includeOnly));
            Dictionary<string, object> details = ErrorDetails(includeOnly);
            Assert.Equal("source_not_in_own_project", details["reason"]);
            Assert.Equal(IncludeProject, details["source_project"]);
            List<object> chainProjects = (List<object>)details["chain_projects"];
            Assert.Contains(MainProject, chainProjects.Cast<string>());
            Assert.Contains(IncludeProject, chainProjects.Cast<string>());

            ToolResult missing = Call("copy_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "source_page_name", "NoSuchPage" },
                { "target_page_name", "BrandNewCopy" }
            });
            Assert.Equal("not_found", ErrorCode(missing));
            Assert.Equal("page_not_found", ErrorDetails(missing)["reason"]);

            Assert.Equal(0, _bridge.CopyPageCallCount);
            Assert.Equal(0, CountBackupFiles());
        }

        [Fact]
        public void Copy_SystemProjectBlockedAndWriteLockRefused()
        {
            ToolResult system = Call("copy_graphics_page", new Dictionary<string, object>
            {
                { "project_name", "System" },
                { "source_page_name", "Home" },
                { "target_page_name", "HomeCopy" }
            });
            Assert.Equal("system_project_readonly", ErrorCode(system));
            Assert.Equal(0, _bridge.CopyPageCallCount);

            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, MainProject, out owner))
            {
                Assert.NotNull(held);
                ToolResult locked = Call("copy_graphics_page", new Dictionary<string, object>
                {
                    { "project_name", MainProject },
                    { "source_page_name", "Home" },
                    { "target_page_name", "LockedCopy" }
                });
                Assert.Equal("validation_failed", ErrorCode(locked));
                Assert.Equal("project_write_lock_held", ErrorDetails(locked)["reason"]);
            }

            Assert.Equal(0, _bridge.CopyPageCallCount);
            Assert.Equal(0, CountBackupFiles());
        }

        // --------------------------------------------------------------
        // delete_graphics_page
        // --------------------------------------------------------------

        [Fact]
        public void Delete_Success_FallbackRemovesPairAndRowWithBackupsAndIndexRebuild()
        {
            byte[] ctgBefore = File.ReadAllBytes(MainFile("Home.ctg"));
            byte[] ctfBefore = File.ReadAllBytes(MainFile("Home.ctF"));
            byte[] pagesBefore = File.ReadAllBytes(MainFile("PAGES.DBF"));
            byte[] otherCtgBefore = File.ReadAllBytes(MainFile("OtherPage.ctg"));
            byte[] otherCtfBefore = File.ReadAllBytes(MainFile("OtherPage.ctF"));

            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "home" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.Equal("Home", data["page_name"]);
            Assert.True((bool)data["deleted_pages_row"]);
            Assert.False((bool)data["closed_active_page"]);

            List<object> deletedFiles = ObjectList(data, "deleted_files");
            Assert.Equal(2, deletedFiles.Count);
            Assert.Contains("Home.ctg", deletedFiles.Cast<string>());
            Assert.Contains("Home.ctF", deletedFiles.Cast<string>());

            List<object> backups = ObjectList(data, "backups");
            Assert.Equal(3, backups.Count);
            AssertBackupBytesEqual(backups, "Home.ctg", ctgBefore);
            AssertBackupBytesEqual(backups, "Home.ctF", ctfBefore);
            AssertBackupBytesEqual(backups, "PAGES.DBF", pagesBefore);
            AssertSharedOperation(data, backups);
            // Page-pair backups follow the pages\ contract; the table
            // backup stays in the table scope.
            Assert.Contains("pages", FindBackup(backups, "Home.ctg"));
            Assert.Contains("pages", FindBackup(backups, "Home.ctF"));

            // Files gone; decoys survive byte-identical.
            Assert.False(File.Exists(MainFile("Home.ctg")));
            Assert.False(File.Exists(MainFile("Home.ctF")));
            Assert.True(File.Exists(MainFile("Home.rdb")));
            Assert.Equal(otherCtgBefore, File.ReadAllBytes(MainFile("OtherPage.ctg")));
            Assert.Equal(otherCtfBefore, File.ReadAllBytes(MainFile("OtherPage.ctF")));

            // Row logically deleted (re-read via the engine); others live.
            Assert.False(HasLivePagesRow("Home"));
            Assert.True(HasLivePagesRow("OtherPage"));
            Assert.True(HasLivePagesRow("RowOnlyPage"));

            // Index handling: stale indexes deleted then rebuilt on the
            // proven keys (fake rebuilder records + writes stubs).
            Assert.Contains(_rebuilder.Requests, r => string.Equals(r.DbfFileName, "PAGES.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NAME");
            Assert.Contains(_rebuilder.Requests, r => string.Equals(r.DbfFileName, "pgdynobj.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "PAGE");
            Assert.True(File.Exists(MainFile("PAGES.NDX")));
            Assert.True(File.Exists(MainFile("pgdynobj.NDX")));
            Assert.Equal(1024, new FileInfo(MainFile("pgdynobj.NDX")).Length);
            Assert.Contains(result.Warnings, w => w.Contains("index_rebuilt") && w.Contains("PAGES.NDX"));
            Assert.Contains(result.Warnings, w => w.Contains("index_rebuilt") && w.Contains("pgdynobj.NDX"));

            // No Builder close was needed (Builder not running/active).
            Assert.Equal(0, _bridge.ClosePageCallCount);
        }

        [Fact]
        public void Delete_OrphanFileOnlyDeletesPairWithoutRow()
        {
            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "OrphanFile" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.False((bool)data["deleted_pages_row"]);
            List<object> deletedFiles = ObjectList(data, "deleted_files");
            Assert.Equal(2, deletedFiles.Count);
            Assert.False(File.Exists(MainFile("OrphanFile.ctg")));
            Assert.False(File.Exists(MainFile("OrphanFile.ctF")));
            Assert.Contains(result.Warnings, w => w.Contains("orphan_file"));
            Assert.True(HasLivePagesRow("Home"));
        }

        [Fact]
        public void Delete_RowOnlyDeletesRowWithoutFiles()
        {
            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "RowOnlyPage" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.True((bool)data["deleted_pages_row"]);
            Assert.Empty(ObjectList(data, "deleted_files"));
            Assert.False(HasLivePagesRow("RowOnlyPage"));
            Assert.Contains(result.Warnings, w => w.Contains("missing_file"));
        }

        [Fact]
        public void Delete_CtFOnlyDeletesOrphanPairRemnant()
        {
            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "CtFOnly" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.False((bool)data["deleted_pages_row"]);
            List<string> deletedFiles = ObjectList(data, "deleted_files").Cast<string>().ToList();
            Assert.Single(deletedFiles);
            Assert.False(File.Exists(MainFile("CtFOnly.ctF")));
            Assert.Contains(result.Warnings, w => w.Contains("orphan_ctf_file"));
        }

        [Fact]
        public void Delete_MissingPageNotFoundBeforeAnyBackup()
        {
            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "NoSuchPage" }
            });

            Assert.Equal("not_found", ErrorCode(result));
            Assert.Equal(0, CountBackupFiles());
            Assert.Equal(0, _bridge.ClosePageCallCount);
            Assert.True(File.Exists(MainFile("Home.ctg")));
            Assert.True(HasLivePagesRow("Home"));
        }

        [Fact]
        public void Delete_StudioAndRuntimeLockoutsRefuseWithFilesIntact()
        {
            byte[] ctgBefore = File.ReadAllBytes(MainFile("Home.ctg"));
            byte[] ctfBefore = File.ReadAllBytes(MainFile("Home.ctF"));
            byte[] pagesBefore = File.ReadAllBytes(MainFile("PAGES.DBF"));

            _host.StudioRunning = true;
            ToolResult studio = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });
            Assert.Equal("studio_lockout", ErrorCode(studio));

            _host.StudioRunning = false;
            _host.RuntimeRunning = true;
            ToolResult runtime = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });
            Assert.Equal("runtime_lockout", ErrorCode(runtime));
            _host.RuntimeRunning = false;

            Assert.Equal(ctgBefore, File.ReadAllBytes(MainFile("Home.ctg")));
            Assert.Equal(ctfBefore, File.ReadAllBytes(MainFile("Home.ctF")));
            Assert.Equal(pagesBefore, File.ReadAllBytes(MainFile("PAGES.DBF")));
            Assert.True(HasLivePagesRow("Home"));
            Assert.Equal(0, CountBackupFiles());
            Assert.Equal(0, _bridge.ClosePageCallCount);
        }

        [Fact]
        public void Delete_SystemProjectBlocked()
        {
            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", "System" },
                { "page_name", "Home" }
            });

            Assert.Equal("system_project_readonly", ErrorCode(result));
            Assert.Equal(0, CountBackupFiles());
        }

        [Fact]
        public void Delete_ActivePageIsClosedFirst()
        {
            _host.GraphicsBuilderRunning = true;
            _bridge.ActiveProject = MainProject;
            _bridge.ActivePage = "Home";

            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });

            Dictionary<string, object> data = Data(result);
            Assert.True((bool)data["closed_active_page"]);
            Assert.Equal(1, _bridge.ClosePageCallCount);
            Assert.Contains("Home", _bridge.ClosedPages);
            Assert.Null(_bridge.ActivePage);
            Assert.Contains(result.Warnings, w => w.Contains("page_closed"));
            Assert.False(File.Exists(MainFile("Home.ctg")));
            Assert.False(HasLivePagesRow("Home"));
        }

        [Fact]
        public void Delete_ActivePageCloseFailureRefusesWithFilesIntact()
        {
            _host.GraphicsBuilderRunning = true;
            _bridge.ActiveProject = MainProject;
            _bridge.ActivePage = "Home";
            _bridge.ClosePageFailure = new ToolException(
                ToolErrorCode.InternalError, "fake PageClose failure (after PageClose probe).");

            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });

            Assert.Equal("internal_error", ErrorCode(result));
            Assert.Contains("could not be closed", result.Error.Message);
            Assert.Equal("page_active_close_failed", ErrorDetails(result)["reason"]);
            Assert.True(File.Exists(MainFile("Home.ctg")));
            Assert.True(File.Exists(MainFile("Home.ctF")));
            Assert.True(HasLivePagesRow("Home"));
            Assert.Equal(0, CountBackupFiles());
        }

        [Fact]
        public void Delete_WithoutRebuilderRemovesStaleIndexesAndWarns()
        {
            _context.IndexRebuilder = null;
            Assert.True(File.Exists(MainFile("PAGES.NDX")));
            Assert.True(File.Exists(MainFile("pgdynobj.NDX")));

            ToolResult result = Call("delete_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });

            Data(result);
            Assert.False(File.Exists(MainFile("PAGES.NDX")));
            Assert.False(File.Exists(MainFile("pgdynobj.NDX")));
            Assert.Contains(result.Warnings, w => w.Contains("pages_index_removed"));
            Assert.Contains(result.Warnings, w => w.Contains("pgdynobj_index_removed"));
            Assert.Contains(result.Warnings, w => w.Contains("Graphics Builder rebuilds it on open"));
        }

        // --------------------------------------------------------------
        // create_graphics_page overwrite:true (additive)
        // --------------------------------------------------------------

        [Fact]
        public void CreateOverwrite_ExistingPageBackedUpThenRebuilt()
        {
            byte[] ctgBefore = File.ReadAllBytes(MainFile("Home.ctg"));
            byte[] ctfBefore = File.ReadAllBytes(MainFile("Home.ctF"));
            byte[] pagesBefore = File.ReadAllBytes(MainFile("PAGES.DBF"));
            byte[] replacement = new byte[] { 9, 9, 9 };
            _bridge.CreateGraphicsPageHook = delegate (FakeGraphicsBuilderBridge.CreatedGraphicsPageRequest request)
            {
                // Simulate the proven silent replacement side effect.
                File.WriteAllBytes(MainFile("Home.ctg"), replacement);
            };

            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "home" },
                { "template_name", "Standard" },
                { "overwrite", true }
            });

            Dictionary<string, object> data = Data(result);
            Assert.True((bool)data["overwritten"]);
            FakeGraphicsBuilderBridge.CreatedGraphicsPageRequest created = Assert.Single(_bridge.CreatedPages);
            Assert.Equal("home", created.PageName);
            Assert.Equal("Standard", created.TemplateStyle);

            List<object> backups = ObjectList(data, "backups");
            Assert.Equal(3, backups.Count);
            AssertBackupBytesEqual(backups, "Home.ctg", ctgBefore);
            AssertBackupBytesEqual(backups, "Home.ctF", ctfBefore);
            AssertBackupBytesEqual(backups, "PAGES.DBF", pagesBefore);
            AssertSharedOperation(data, backups);

            Assert.Equal(replacement, File.ReadAllBytes(MainFile("Home.ctg")));
        }

        [Fact]
        public void CreateOverwriteFalse_KeepsV1Refusal()
        {
            ToolResult omitted = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" },
                { "template_name", "Standard" }
            });
            Assert.Equal("validation_failed", ErrorCode(omitted));
            Assert.Equal("page_exists", ErrorDetails(omitted)["reason"]);

            ToolResult explicitFalse = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" },
                { "template_name", "Standard" },
                { "overwrite", false }
            });
            Assert.Equal("validation_failed", ErrorCode(explicitFalse));
            Assert.Equal("page_exists", ErrorDetails(explicitFalse)["reason"]);

            Assert.Empty(_bridge.CreatedPages);
            Assert.Equal(0, CountBackupFiles());
        }

        [Fact]
        public void CreateOverwriteTrue_NonExistentBehavesAsNormalCreate()
        {
            ToolResult result = Call("create_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "BrandNewPage" },
                { "template_name", "Standard" },
                { "overwrite", true }
            });

            Dictionary<string, object> data = Data(result);
            Assert.False((bool)data["overwritten"]);
            Assert.Equal("builder_active_page", data["verified_via"]);
            List<object> backups = ObjectList(data, "backups");
            Assert.Single(backups);
            AssertBackupBytesEqual(backups, "PAGES.DBF", File.ReadAllBytes(MainFile("PAGES.DBF")));
            FakeGraphicsBuilderBridge.CreatedGraphicsPageRequest created = Assert.Single(_bridge.CreatedPages);
            Assert.Equal("BrandNewPage", created.PageName);
        }
    }
}
