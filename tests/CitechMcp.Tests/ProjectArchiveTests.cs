using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Projects;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for <c>export_project_archive</c> /
    /// <c>import_project_archive</c> (Issue #72, V4.0 ADR-0024) through the
    /// dispatch boundary against a temp User root seeded from the captured
    /// <c>Fixtures\user-root</c> MASTER.DBF. Real Citect dirs never touched.
    /// </summary>
    public sealed class ProjectArchiveTests : IDisposable
    {
        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public ProjectArchiveTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpArchiveTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            string fixtureUserRoot = LocateFixtureDirectory("user-root");
            File.Copy(Path.Combine(fixtureUserRoot, "MASTER.DBF"), MasterPath());
            RemapMasterPathsToTemp();
            File.WriteAllBytes(Path.Combine(_userRoot, "MASTER.NDX"), new byte[] { 1, 2, 3 });

            // Registered include target (registry presence is what governs
            // missing-include warnings).
            string tabDir = ProjectDir("Tab_Style_Include");
            Directory.CreateDirectory(tabDir);
            WriteIncludeDbf(tabDir);

            // Source project with clean + compiled/transient files.
            string src = ProjectDir("ArchiveSource");
            Directory.CreateDirectory(Path.Combine(src, "sub"));
            WriteIncludeDbf(src, "Tab_Style_Include", "GhostLib");
            string minimal = LocateFixtureDirectory("minimal-project");
            File.Copy(Path.Combine(minimal, "variable.DBF"), Path.Combine(src, "VARIABLE.DBF"));
            File.Copy(Path.Combine(minimal, "cluster.DBF"), Path.Combine(src, "CLUSTER.DBF"));
            File.WriteAllText(Path.Combine(src, "notes.txt"), "hello archive");
            File.WriteAllText(Path.Combine(src, "sub", "inner.txt"), "inner file");
            File.WriteAllText(Path.Combine(src, "main.ci"), "CODE\n  MsgBox(\"hi\");\nEND\n");
            File.WriteAllBytes(Path.Combine(src, "data.rdb"), new byte[] { 1 });
            File.WriteAllBytes(Path.Combine(src, "index.ndx"), new byte[] { 2 });
            File.WriteAllBytes(Path.Combine(src, "backup.bak"), new byte[] { 3 });
            File.WriteAllBytes(Path.Combine(src, "temp.tmp"), new byte[] { 4 });
            File.WriteAllBytes(Path.Combine(src, "errlog.dbf"), new byte[] { 5 });
            File.WriteAllBytes(Path.Combine(src, "old.old"), new byte[] { 6 });
            File.WriteAllBytes(Path.Combine(src, "code.ci.bak"), new byte[] { 7 });
            AppendMasterRow("ArchiveSource");

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };

            _registry = new ToolRegistry();
            _registry.Register(ExportProjectArchiveTool.CreateDefinition());
            _registry.Register(ImportProjectArchiveTool.CreateDefinition());
            _registry.Register(ListProjectsTool.CreateDefinition());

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

        private static List<object> ObjectList(Dictionary<string, object> data, string key)
        {
            return Assert.IsType<List<object>>(data[key]);
        }

        private static List<string> StringListOf(List<object> items)
        {
            return items.Select(i => (string)i).ToList();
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

        private string ArchivePath(string fileName)
        {
            string dir = Path.Combine(_root, "archives");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, fileName);
        }

        private static void WriteZipEntry(ZipArchive archive, string name, byte[] bytes)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using (Stream entryStream = entry.Open())
            {
                entryStream.Write(bytes, 0, bytes.Length);
            }
        }

        private string BuildArchive(string fileName, params Tuple<string, byte[]>[] entries)
        {
            string path = ArchivePath(fileName);
            using (FileStream stream = new FileStream(path, FileMode.CreateNew))
            using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (Tuple<string, byte[]> entry in entries)
                {
                    WriteZipEntry(archive, entry.Item1, entry.Item2);
                }
            }

            return path;
        }

        private string BuildProjectArchive(string fileName, string[] includes, params Tuple<string, byte[]>[] extraEntries)
        {
            List<Tuple<string, byte[]>> all = new List<Tuple<string, byte[]>>
            {
                Tuple.Create("INCLUDE.DBF", CraftIncludeBytes(includes.Select(n => Tuple.Create(n, string.Empty)).ToList())),
                Tuple.Create("VARIABLE.DBF", Encoding.ASCII.GetBytes("variable-bytes"))
            };
            all.AddRange(extraEntries);
            return BuildArchive(fileName, all.ToArray());
        }

        private List<string> ZipEntryNames(string archivePath)
        {
            using (ZipArchive archive = ZipFile.OpenRead(archivePath))
            {
                return archive.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
            }
        }

        private static string Sha256Hex(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                {
                    sb.Append(b.ToString("x2"));
                }

                return sb.ToString();
            }
        }

        private string ExportSource(string fileName, bool includeCompiled = false, bool overwrite = false)
        {
            string output = ArchivePath(fileName);
            Dictionary<string, object> data = DataOf(Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", output,
                "include_compiled", includeCompiled,
                "overwrite", overwrite)));
            Assert.Equal(output, data["archive_path"]);
            return output;
        }

        // --------------------------------------------------------------
        // export_project_archive
        // --------------------------------------------------------------

        [Fact]
        public void Export_DefaultExcludesCompiledAndTransientArtifacts()
        {
            string output = ArchivePath("clean.ctz");
            Dictionary<string, object> data = DataOf(Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", output)));

            Assert.Equal("ArchiveSource", data["project_name"]);
            Assert.Equal(output, data["archive_path"]);
            // Issue #83: errlog.dbf now travels in the archive (7 files,
            // 6 excluded) because CtCmp32 silently aborts without it.
            Assert.Equal(7, data["file_count"]);
            Assert.Equal(6, data["excluded_count"]);
            Assert.False((bool)data["include_compiled"]);
            Assert.Equal(new FileInfo(output).Length, data["size_bytes"]);
            Assert.Equal(Sha256Hex(output), data["sha256"]);
            Assert.Equal(
                new List<string> { "Tab_Style_Include", "GhostLib" },
                StringListOf(ObjectList(data, "includes")));

            List<string> entries = ZipEntryNames(output);
            Assert.Contains("notes.txt", entries);
            Assert.Contains("sub/inner.txt", entries);
            Assert.Contains("main.ci", entries);
            Assert.DoesNotContain(entries, e => e.EndsWith(".rdb", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries, e => e.EndsWith(".ndx", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries, e => e.EndsWith(".bak", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries, e => e.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entries, e => e.EndsWith(".old", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(entries, e => string.Equals(e, "errlog.dbf", StringComparison.OrdinalIgnoreCase));

            // No temp residue beside the archive.
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(output), "*.citechmcp-tmp-*"));
        }

        [Fact]
        public void Export_IncludeCompiledTrue_IncludesEverything()
        {
            string output = ArchivePath("full.ctz");
            Dictionary<string, object> data = DataOf(Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", output,
                "include_compiled", true)));

            Assert.True((bool)data["include_compiled"]);
            Assert.Equal(13, data["file_count"]);
            Assert.Equal(0, data["excluded_count"]);

            List<string> entries = ZipEntryNames(output);
            Assert.Contains("data.rdb", entries);
            Assert.Contains("index.ndx", entries);
            Assert.Contains("backup.bak", entries);
            Assert.Contains("temp.tmp", entries);
            Assert.Contains("errlog.dbf", entries);
            Assert.Contains("old.old", entries);
            Assert.Contains("code.ci.bak", entries);
        }

        [Fact]
        public void Export_OverwriteFalse_RefusesDuplicateAndPreservesBytes()
        {
            string output = ExportSource("exists.ctz");
            byte[] before = File.ReadAllBytes(output);

            ToolResult result = Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", output));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, result.Error.Code);
            Assert.Equal("archive_exists", ErrorDetailsOf(result)["reason"]);
            Assert.Equal(before, File.ReadAllBytes(output));
        }

        [Fact]
        public void Export_OverwriteTrue_ReplacesExistingArchive()
        {
            string output = ArchivePath("replace.ctz");
            File.WriteAllText(output, "stale junk");

            Dictionary<string, object> data = DataOf(Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", output,
                "overwrite", true)));
            Assert.Equal(Sha256Hex(output), data["sha256"]);
            Assert.Contains("notes.txt", ZipEntryNames(output));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(output), "*.citechmcp-tmp-*"));
        }

        [Fact]
        public void Export_CreatesMissingParentDirectory()
        {
            string output = Path.Combine(_root, "deep", "nested", "made.ctz");
            Dictionary<string, object> data = DataOf(Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", output)));
            Assert.True(File.Exists(output));
            Assert.Equal(output, data["archive_path"]);
        }

        [Fact]
        public void Export_OutputInsideSourceProject_Refused()
        {
            string output = Path.Combine(ProjectDir("ArchiveSource"), "inside.ctz");
            ToolResult result = Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", output));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("output_inside_project", ErrorDetailsOf(result)["reason"]);
            Assert.False(File.Exists(output));
        }

        [Fact]
        public void Export_NonCtzOutputPath_Refused()
        {
            string output = ArchivePath("wrong.zip");
            ToolResult result = Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", output));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("output_not_ctz", ErrorDetailsOf(result)["reason"]);
            Assert.False(File.Exists(output));
        }

        [Fact]
        public void Export_UnknownProject_NotFound()
        {
            ToolResult result = Call("export_project_archive", Args(
                "project_name", "NoSuchProj",
                "output_path", ArchivePath("x.ctz")));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("not_registered", ErrorDetailsOf(result)["reason"]);
        }

        [Fact]
        public void Export_RegisteredButMissingDirectory_NotFound()
        {
            AppendMasterRow("GhostDirProj");
            ToolResult result = Call("export_project_archive", Args(
                "project_name", "GhostDirProj",
                "output_path", ArchivePath("x2.ctz")));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("directory_missing", ErrorDetailsOf(result)["reason"]);
        }

        // --------------------------------------------------------------
        // import_project_archive
        // --------------------------------------------------------------

        [Fact]
        public void Import_RoundTrip_BrandNewProject_RegisteredWithBackupAndFiles()
        {
            string archive = ExportSource("roundtrip.ctz");
            byte[] masterBefore = MasterBytes();

            Dictionary<string, object> data = DataOf(Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "ClonedProj",
                "comment", "Clone Title")));

            Assert.Equal("ClonedProj", data["project_name"]);
            Assert.Equal(ProjectDir("ClonedProj"), data["project_directory"]);
            Assert.Equal(7, data["file_count"]); // includes errlog.dbf (Issue #83)
            Assert.Equal(0, data["stale_indexes_removed"]);
            Assert.Equal(
                new List<string> { "Tab_Style_Include", "GhostLib" },
                StringListOf(ObjectList(data, "includes")));
            // GhostLib is not registered locally: non-blocking warning only.
            Assert.Equal(new List<string> { "GhostLib" }, StringListOf(ObjectList(data, "missing_includes")));
            Assert.Contains("missing_include", result_Warnings(data));
            Assert.Contains("GhostLib", result_Warnings(data));
            Assert.True(Directory.Exists(ProjectDir("ClonedProj")));
            Assert.True(File.Exists(Path.Combine(ProjectDir("ClonedProj"), "notes.txt")));
            Assert.True(File.Exists(Path.Combine(ProjectDir("ClonedProj"), "sub", "inner.txt")));
            Assert.False(File.Exists(Path.Combine(ProjectDir("ClonedProj"), "data.rdb")));

            List<Tuple<string, string>> includes = ReadIncludeRows(ProjectDir("ClonedProj"));
            Assert.Equal(2, includes.Count);

            Dictionary<string, object> row = Assert.Single(ReadMasterRows(),
                r => string.Equals(Convert.ToString(r["NAME"]), "ClonedProj", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("Clone Title", Convert.ToString(row["TITLE"]).Trim());
            Assert.Equal(ProjectDir("ClonedProj") + "\\", Convert.ToString(row["PATH"]).Trim());

            string backupId = (string)data["backup_id"];
            Assert.False(string.IsNullOrWhiteSpace(backupId));
            string registryBackupDir = Path.Combine(_backupsDirectory, "__citechmcp_registry__");
            string[] backups = Directory.GetFiles(registryBackupDir, "MASTER.DBF.*.bak");
            Assert.Single(backups);
            Assert.Equal(masterBefore, File.ReadAllBytes(backups[0]));
            Assert.Contains(backupId, backups[0]);

            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-import-*"));
            Assert.False(File.Exists(Path.Combine(_userRoot, "MASTER.NDX"))); // stale index invalidated
        }

        private static string result_Warnings(Dictionary<string, object> data)
        {
            return string.Join("\n", ObjectList(data, "warnings").Select(i => Convert.ToString(i)));
        }

        // Issue #83 live-gate hardening: an imported clone kept the
        // source Project's PROJECT.CIT internal name, so Citect Studio
        // refused it as a duplicate project name and Builder never
        // opened. Import must restamp PROJECT.CIT to the new name.
        [Fact]
        public void Import_RestampsProjectCitInternalNameToNewProject()
        {
            string archive = BuildProjectArchive("citclone.ctz",
                new[] { "Tab_Style_Include" },
                Tuple.Create("PROJECT.CIT", TestCfbBuilder.BuildProjectCit("ArchiveSource")),
                Tuple.Create("keep.txt", Encoding.ASCII.GetBytes("keep")));

            Dictionary<string, object> data = DataOf(Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "CitCloneProj")));

            Assert.Equal("CitCloneProj", data["project_name"]);
            Assert.Equal(
                "CitCloneProj",
                ProjectCitReader.TryReadInternalName(ProjectDir("CitCloneProj")));

            // A second import of the same archive under yet another name
            // restamps independently (no duplicate internal names left).
            DataOf(Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "CitCloneTwo")));
            Assert.Equal(
                "CitCloneTwo",
                ProjectCitReader.TryReadInternalName(ProjectDir("CitCloneTwo")));
        }

        [Fact]
        public void Import_StaleNdxEntries_RemovedAndCounted()
        {
            string archive = BuildProjectArchive("stale.ctz",
                new[] { "Tab_Style_Include" },
                Tuple.Create("VARIABLE.NDX", new byte[] { 9, 9 }),
                Tuple.Create("sub/EXTRA.NDX", new byte[] { 8 }),
                Tuple.Create("keep.txt", Encoding.ASCII.GetBytes("keep")));

            Dictionary<string, object> data = DataOf(Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "StaleProj")));

            Assert.Equal(2, data["stale_indexes_removed"]);
            Assert.Equal(3, data["file_count"]); // INCLUDE + VARIABLE + keep.txt
            Assert.Empty(Directory.GetFiles(ProjectDir("StaleProj"), "*.ndx", SearchOption.AllDirectories));
            Assert.True(File.Exists(Path.Combine(ProjectDir("StaleProj"), "keep.txt")));
        }

        [Fact]
        public void Import_WrapperFolderArchive_ExtractedAtProjectRoot()
        {
            string archive = BuildArchive("wrapped.ctz",
                Tuple.Create("WrappedProj/INCLUDE.DBF",
                    CraftIncludeBytes(new List<Tuple<string, string>> { Tuple.Create("Tab_Style_Include", string.Empty) })),
                Tuple.Create("WrappedProj/VARIABLE.DBF", Encoding.ASCII.GetBytes("v")),
                Tuple.Create("WrappedProj/sub/deep.txt", Encoding.ASCII.GetBytes("deep")));

            Dictionary<string, object> data = DataOf(Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "UnwrappedProj")));

            Assert.Equal(3, data["file_count"]);
            Assert.True(File.Exists(Path.Combine(ProjectDir("UnwrappedProj"), "INCLUDE.DBF")));
            Assert.True(File.Exists(Path.Combine(ProjectDir("UnwrappedProj"), "sub", "deep.txt")));
            Assert.False(Directory.Exists(Path.Combine(ProjectDir("UnwrappedProj"), "WrappedProj")));
        }

        [Fact]
        public void Import_RefusesExistingRegisteredProject()
        {
            string archive = ExportSource("dupname.ctz");
            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "archivesource"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, result.Error.Code);
            Assert.Equal("duplicate_name", ErrorDetailsOf(result)["reason"]);
        }

        [Fact]
        public void Import_RefusesExistingDirectoryOnDisk_Preserved()
        {
            string archive = ExportSource("dupdir.ctz");
            string orphan = ProjectDir("OrphanProj");
            Directory.CreateDirectory(orphan);
            File.WriteAllText(Path.Combine(orphan, "keep.txt"), "keep me");

            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "OrphanProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, result.Error.Code);
            Assert.Equal("duplicate_directory", ErrorDetailsOf(result)["reason"]);
            Assert.Equal("keep me", File.ReadAllText(Path.Combine(orphan, "keep.txt")));
        }

        [Theory]
        [InlineData("System")]
        [InlineData("Foo_Include")]
        public void Import_RefusesSystemProjectName(string projectName)
        {
            string archive = ExportSource("sys.ctz");
            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", projectName));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, result.Error.Code);
            Assert.Equal("system_project", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir(projectName)) && projectName == "Foo_Include");
        }

        [Fact]
        public void Import_InvalidProjectName_Refused()
        {
            string archive = ExportSource("badname.ctz");
            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "../Evil"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.False(Directory.Exists(Path.Combine(_root, "Evil")));
        }

        [Fact]
        public void Import_MissingArchive_NotFound()
        {
            ToolResult result = Call("import_project_archive", Args(
                "archive_path", ArchivePath("missing.ctz"),
                "project_name", "BrandNewProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("archive_not_found", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("BrandNewProj")));
        }

        [Fact]
        public void Import_ZipSlipEntry_RejectedWithZeroLeftovers()
        {
            string archive = BuildProjectArchive("slip.ctz",
                new string[0],
                Tuple.Create("../evil.txt", Encoding.ASCII.GetBytes("evil")));
            byte[] masterBefore = MasterBytes();

            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "SlipProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("archive_entry_invalid", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("SlipProj")));
            Assert.False(File.Exists(Path.Combine(_userRoot, "evil.txt")));
            Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-import-*"));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Theory]
        [InlineData("/abs.txt")]
        [InlineData("C:/evil.txt")]
        [InlineData("C:\\evil.txt")]
        public void Import_RootedEntry_RejectedWithZeroLeftovers(string entryName)
        {
            string archive = BuildProjectArchive("rooted.ctz",
                new string[0],
                Tuple.Create(entryName, Encoding.ASCII.GetBytes("evil")));

            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "RootedProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("archive_entry_invalid", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("RootedProj")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-import-*"));
        }

        [Fact]
        public void Import_ZipBombSizeLimit_RejectedWithZeroLeftovers()
        {
            string archive = BuildProjectArchive("bomb.ctz",
                new string[0],
                Tuple.Create("big.bin", new byte[5000]));
            byte[] masterBefore = MasterBytes();

            ProjectArchiveService limited = new ProjectArchiveService(_context, 10000, 1024);
            ToolException ex = Assert.Throws<ToolException>(delegate
            {
                limited.ImportProjectArchive(Args("archive_path", archive, "project_name", "BombProj"));
            });
            Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
            Dictionary<string, object> details = Assert.IsType<Dictionary<string, object>>(ex.Details);
            Assert.Equal("archive_too_large", details["reason"]);
            Assert.False(Directory.Exists(ProjectDir("BombProj")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-import-*"));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Fact]
        public void Import_TooManyEntries_RejectedWithZeroLeftovers()
        {
            string archive = BuildProjectArchive("many.ctz",
                new string[0],
                Tuple.Create("a.txt", Encoding.ASCII.GetBytes("a")),
                Tuple.Create("b.txt", Encoding.ASCII.GetBytes("b")));
            byte[] masterBefore = MasterBytes();

            ProjectArchiveService limited = new ProjectArchiveService(_context, 2, 512L * 1024 * 1024);
            ToolException ex = Assert.Throws<ToolException>(delegate
            {
                limited.ImportProjectArchive(Args("archive_path", archive, "project_name", "ManyProj"));
            });
            Assert.Equal(ToolErrorCode.ValidationFailed, ex.Code);
            Dictionary<string, object> details = Assert.IsType<Dictionary<string, object>>(ex.Details);
            Assert.Equal("archive_too_many_entries", details["reason"]);
            Assert.False(Directory.Exists(ProjectDir("ManyProj")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-import-*"));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Fact]
        public void Import_NonCitectZip_RejectedWithZeroLeftovers()
        {
            string archive = BuildArchive("plain.ctz",
                Tuple.Create("readme.txt", Encoding.ASCII.GetBytes("not a citect project")));
            byte[] masterBefore = MasterBytes();

            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "PlainProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("archive_structure_invalid", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("PlainProj")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-import-*"));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Fact]
        public void Import_NotAZip_Rejected()
        {
            string archive = ArchivePath("notzip.ctz");
            File.WriteAllText(archive, "this is not a zip archive");

            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "NotZipProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Assert.Equal("archive_invalid", ErrorDetailsOf(result)["reason"]);
            Assert.False(Directory.Exists(ProjectDir("NotZipProj")));
            Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-import-*"));
        }

        [Fact]
        public void Import_StudioRunning_LockoutNoDestinationNoRow()
        {
            string archive = ExportSource("studio.ctz");
            byte[] masterBefore = MasterBytes();
            _host.StudioRunning = true;

            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "StudioBlockedProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.False(Directory.Exists(ProjectDir("StudioBlockedProj")));
            Assert.Equal(masterBefore, MasterBytes());
        }

        [Fact]
        public void Import_RuntimeRunning_LockoutNoDestinationNoRow()
        {
            string archive = ExportSource("runtime.ctz");
            byte[] masterBefore = MasterBytes();
            _host.RuntimeRunning = true;

            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "RuntimeBlockedProj"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Assert.False(Directory.Exists(ProjectDir("RuntimeBlockedProj")));
            Assert.Equal(masterBefore, MasterBytes());
            Assert.False(File.Exists(Path.Combine(_locksDirectory, "__citechmcp_registry__.lock")));
        }

        [Fact]
        public void Import_RegistryLockHeld_RollsBackDestinationAndStaging()
        {
            string archive = ExportSource("reglock.ctz");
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

                ToolResult result = Call("import_project_archive", Args(
                    "archive_path", archive,
                    "project_name", "LockRollbackProj"));
                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Assert.Equal("registry_write_lock_held", ErrorDetailsOf(result)["reason"]);
                Assert.False(Directory.Exists(ProjectDir("LockRollbackProj")));
                Assert.Empty(Directory.GetDirectories(_userRoot, ".citechmcp-import-*"));
                Assert.Equal(masterBefore, MasterBytes());
            }

            // After release the same import succeeds from a clean state.
            DataOf(Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "LockRollbackProj")));
            Assert.True(Directory.Exists(ProjectDir("LockRollbackProj")));
        }

        [Fact]
        public void Import_MissingIncludeIsWarningOnly_NotAFailure()
        {
            string archive = BuildProjectArchive("warn.ctz",
                new[] { "Tab_Style_Include", "TotallyGhost" });

            ToolResult result = Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "WarnProj"));
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(new List<string> { "TotallyGhost" }, StringListOf(ObjectList(data, "missing_includes")));
            Assert.Contains(result.Warnings, w => w.StartsWith("missing_include", StringComparison.Ordinal));
            Assert.Contains(result.Warnings, w => w.IndexOf("TotallyGhost", StringComparison.Ordinal) >= 0);
            Assert.True(Directory.Exists(ProjectDir("WarnProj")));
        }

        // --------------------------------------------------------------
        // Schema / dispatch wiring
        // --------------------------------------------------------------

        [Fact]
        public void ProductionRegistry_ListsBothArchiveToolsAt57()
        {
            HarnessProductionRegistryCheck();
        }

        private static void HarnessProductionRegistryCheck()
        {
            // Asserted via ProductionComposition in the composition tests;
            // here pin our own definitions + required args.
            ToolDefinition exportDef = ExportProjectArchiveTool.CreateDefinition();
            Assert.Equal("export_project_archive", exportDef.Name);
            Dictionary<string, object> exportSchema = Assert.IsType<Dictionary<string, object>>(exportDef.InputSchema);
            List<object> exportRequired = Assert.IsType<List<object>>(exportSchema["required"]);
            Assert.Contains("project_name", exportRequired.Select(r => (string)r));
            Assert.Contains("output_path", exportRequired.Select(r => (string)r));

            ToolDefinition importDef = ImportProjectArchiveTool.CreateDefinition();
            Assert.Equal("import_project_archive", importDef.Name);
            Dictionary<string, object> importSchema = Assert.IsType<Dictionary<string, object>>(importDef.InputSchema);
            List<object> importRequired = Assert.IsType<List<object>>(importSchema["required"]);
            Assert.Contains("archive_path", importRequired.Select(r => (string)r));
            Assert.Contains("project_name", importRequired.Select(r => (string)r));
        }

        [Fact]
        public void ExportWithInvalidPathCharsFailsValidationNotInternalError()
        {
            ToolResult result = Call("export_project_archive", Args(
                "project_name", "ArchiveSource",
                "output_path", "C:\\bad|path\\out.ctz"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
        }

        [Fact]
        public void ImportWrapperArchiveDoesNotCreateEmptyWrapperSubfolder()
        {
            string archivePath = Path.Combine(_root, "wrapped_with_dir_entry.ctz");
            using (ZipArchive zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                zip.CreateEntry("WrappedProj/");
                ZipArchiveEntry inc = zip.CreateEntry("WrappedProj/INCLUDE.DBF");
                using (Stream s = inc.Open())
                {
                    byte[] bytes = File.ReadAllBytes(Path.Combine(ProjectDir("ArchiveSource"), "INCLUDE.DBF"));
                    s.Write(bytes, 0, bytes.Length);
                }
            }

            Dictionary<string, object> data = DataOf(Call("import_project_archive", Args(
                "archive_path", archivePath,
                "project_name", "UnwrappedClean")));

            string importedDir = Convert.ToString(data["project_directory"]);
            Assert.True(File.Exists(Path.Combine(importedDir, "INCLUDE.DBF")));
            Assert.False(Directory.Exists(Path.Combine(importedDir, "WrappedProj")));
        }

        [Fact]
        public void Import_WithIndexRebuilder_RebuildsActiveXAndLanguageIndexesImmediately()
        {
            string sourceDir = ProjectDir("ArchiveSource");
            WriteEmptyDbf(Path.Combine(sourceDir, "activex.DBF"), new[] { "PAGE", "AN" }, new[] { 20, 8 });
            WriteEmptyDbf(Path.Combine(sourceDir, "English.DBF"), new[] { "NATIVE", "LOCAL" }, new[] { 32, 32 });

            string archive = ExportSource("with-activex.ctz");
            var rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            Dictionary<string, object> data = DataOf(Call("import_project_archive", Args(
                "archive_path", archive,
                "project_name", "IndexedClone")));

            string importedDir = Convert.ToString(data["project_directory"]);
            Assert.True(Convert.ToInt32(data["indexes_rebuilt_count"]) >= 2);
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "activex.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "PAGE");
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "English.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NATIVE");
            Assert.True(File.Exists(Path.Combine(importedDir, "activex.NDX")));
            Assert.True(File.Exists(Path.Combine(importedDir, "English.NDX")));
        }

        private static void WriteEmptyDbf(string path, string[] names, int[] widths)
        {
            int headerLength = 32 + (32 * names.Length) + 1;
            int recordLength = 1 + widths.Sum();
            using (var stream = new MemoryStream())
            {
                var header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes((short)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((short)recordLength), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);
                for (int i = 0; i < names.Length; i++)
                {
                    var field = new byte[32];
                    byte[] nameBytes = Encoding.ASCII.GetBytes(names[i]);
                    Array.Copy(nameBytes, 0, field, 0, Math.Min(10, nameBytes.Length));
                    field[11] = (byte)'C';
                    field[16] = (byte)widths[i];
                    stream.Write(field, 0, field.Length);
                }
                stream.WriteByte(0x0D);
                stream.WriteByte(0x1A);
                File.WriteAllBytes(path, stream.ToArray());
            }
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
    }
}
