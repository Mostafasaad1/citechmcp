using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using CitechMcp.Core.Build;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for the V2 Cicode File tools (<c>list_cicode_files</c>,
    /// <c>read_cicode_file</c>, <c>write_cicode_file</c>,
    /// <c>delete_cicode_file</c>; ticket #23) through the dispatch boundary
    /// against temp main+include Projects, plus the Errlog <c>.ci</c>
    /// diagnostic mapping (both plausible row shapes) and an offline
    /// compile-path test. No real Citect process is launched and the real
    /// install is never touched: the Builder bridge is the fake.
    /// The live Errlog shape for Cicode errors is deliberately NOT claimed
    /// here — confirmation is deferred to the hardening ticket; these tests
    /// prove the synthesized fixtures parse as specified.
    /// </summary>
    public sealed class CicodeFileToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";
        private const string SystemProject = "System";

        private static readonly string[] ErrlogFieldNames =
            { "E_TYPE", "E_REC", "E_PAGE", "E_FIELD", "E_TABLE", "E_ERROR", "E_CONTEXT", "E_TAG" };

        private static readonly int[] ErrlogFieldWidths = { 8, 6, 64, 16, 240, 96, 240, 64 };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _graphics;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public CicodeFileToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpCicodeTests-" + Guid.NewGuid().ToString("N"));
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
                RuntimeRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);
            _host.Projects[IncludeProject] = ProjectDir(IncludeProject);
            _host.Projects[SystemProject] = ProjectDir(SystemProject);

            _graphics = new FakeGraphicsBuilderBridge();

            _registry = new ToolRegistry();
            _registry.Register(ListCicodeFilesTool.CreateDefinition());
            _registry.Register(ReadCicodeFileTool.CreateDefinition());
            _registry.Register(WriteCicodeFileTool.CreateDefinition());
            _registry.Register(DeleteCicodeFileTool.CreateDefinition());
            _registry.Register(CompileProjectTool.CreateDefinition());

            _context = new ToolContext(_host, _graphics, null)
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
            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            WriteCiText(mainDir, "Shared.ci", "own shared code\r\n");
            WriteCiText(mainDir, "OwnOnly.CI", "own only code");
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "not cicode");
            string subDir = Path.Combine(mainDir, "sub");
            Directory.CreateDirectory(subDir);
            WriteCiText(subDir, "Nested.ci", "nested code");
            WriteIncludeDbf(mainDir, IncludeProject);

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            WriteCiText(includeDir, "Shared.ci", "include shared code\r\n");
            WriteCiText(includeDir, "IncludeOnly.ci", "include only code");
            WriteIncludeDbf(includeDir);

            string systemDir = ProjectDir(SystemProject);
            Directory.CreateDirectory(systemDir);
            WriteCiText(systemDir, "Sys.ci", "system code");
            WriteIncludeDbf(systemDir);
        }

        private static void WriteCiText(string directory, string fileName, string content)
        {
            File.WriteAllBytes(Path.Combine(directory, fileName), Encoding.UTF8.GetBytes(content));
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

        /// <summary>Writes a minimal valid dBASE III file: rows are [deleted(bool), value...] in field order.</summary>
        private static void WriteDbf(string path, string[] names, int[] widths, params object[][] rows)
        {
            int headerLength = 32 + (32 * names.Length) + 1;
            int recordLength = 1 + widths.Sum();
            using (var stream = new MemoryStream())
            {
                var header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(rows.Length), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((short)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((short)recordLength), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);

                for (int f = 0; f < names.Length; f++)
                {
                    var descriptor = new byte[32];
                    byte[] nameBytes = Encoding.ASCII.GetBytes(names[f]);
                    Array.Copy(nameBytes, 0, descriptor, 0, Math.Min(nameBytes.Length, 11));
                    descriptor[11] = (byte)'C';
                    descriptor[16] = (byte)widths[f];
                    stream.Write(descriptor, 0, descriptor.Length);
                }

                stream.WriteByte(0x0D);
                foreach (object[] row in rows)
                {
                    stream.WriteByte((bool)row[0] ? (byte)'*' : (byte)' ');
                    for (int f = 0; f < names.Length; f++)
                    {
                        string value = (string)row[f + 1];
                        byte[] valueBytes = Encoding.ASCII.GetBytes(value);
                        Assert.True(valueBytes.Length <= widths[f], "fixture value wider than field " + names[f]);
                        stream.Write(valueBytes, 0, valueBytes.Length);
                        for (int p = valueBytes.Length; p < widths[f]; p++)
                        {
                            stream.WriteByte((byte)' ');
                        }
                    }
                }

                stream.WriteByte(0x1A);
                File.WriteAllBytes(path, stream.ToArray());
            }
        }

        private string WriteErrlog(string directory, params object[][] rows)
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "errlog.DBF");
            WriteDbf(path, ErrlogFieldNames, ErrlogFieldWidths, rows);
            return path;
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

        private static List<Dictionary<string, object>> RowsOf(Dictionary<string, object> data, string key)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data[key]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private ToolResult ListResult(string projectName = MainProject)
        {
            return Call("list_cicode_files", Args("project_name", projectName));
        }

        private Dictionary<string, object> ReadData(string filename, string projectName = MainProject)
        {
            return DataOf(Call("read_cicode_file", Args("project_name", projectName, "filename", filename)));
        }

        private ToolResult WriteResult(string filename, string content, string projectName = MainProject)
        {
            return Call("write_cicode_file", Args("project_name", projectName, "filename", filename, "content", content));
        }

        private ToolResult WriteResult(string filename, string content, bool overwrite, string projectName = MainProject)
        {
            return Call("write_cicode_file", Args(
                "project_name", projectName, "filename", filename, "content", content, "overwrite", overwrite));
        }

        private ToolResult DeleteResult(string filename, string projectName = MainProject)
        {
            return Call("delete_cicode_file", Args("project_name", projectName, "filename", filename));
        }

        private List<string> BackupFilesFor(string projectName)
        {
            string directory = Path.Combine(_backupsDirectory, projectName);
            if (!Directory.Exists(directory))
            {
                return new List<string>();
            }

            return Directory.GetFiles(directory).ToList();
        }

        private void AssertNoBackups(string projectName)
        {
            Assert.Empty(BackupFilesFor(projectName));
        }

        // --------------------------------------------------------------
        // Registration
        // --------------------------------------------------------------

        [Fact]
        public void Tools_AreRegisteredWithExpectedNames()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("list_cicode_files", names);
            Assert.Contains("read_cicode_file", names);
            Assert.Contains("write_cicode_file", names);
            Assert.Contains("delete_cicode_file", names);
        }

        // --------------------------------------------------------------
        // list_cicode_files
        // --------------------------------------------------------------

        [Fact]
        public void List_ChainOrderSourceAnnotationDuplicateFlagsAndFlatScan()
        {
            Dictionary<string, object> data = DataOf(ListResult());
            Assert.Equal(MainProject, data["project_name"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject },
                Assert.IsType<List<object>>(data["chain_projects"]));

            List<Dictionary<string, object>> rows = RowsOf(data, "cicode_files");
            Assert.Equal(4, data["total_count"]);
            Assert.Equal(
                new[] { "OwnOnly.CI", "Shared.ci", "IncludeOnly.ci", "Shared.ci" },
                rows.Select(r => Convert.ToString(r["filename"])).ToArray());
            Assert.Equal(
                new[] { MainProject, MainProject, IncludeProject, IncludeProject },
                rows.Select(r => Convert.ToString(r["source_project"])).ToArray());

            // duplicate_in_chain: Shared.ci is live in both chain Projects.
            Assert.False((bool)rows[0]["duplicate_in_chain"]);
            Assert.True((bool)rows[1]["duplicate_in_chain"]);
            Assert.False((bool)rows[2]["duplicate_in_chain"]);
            Assert.True((bool)rows[3]["duplicate_in_chain"]);

            // Canonical on-disk casing (OwnOnly.CI keeps its uppercase extension), sizes, mtimes.
            Assert.Equal(
                new FileInfo(ProjectFile(MainProject, "OwnOnly.CI")).Length,
                Convert.ToInt64(rows[0]["size_bytes"]));
            Assert.Equal(
                new FileInfo(ProjectFile(IncludeProject, "Shared.ci")).Length,
                Convert.ToInt64(rows[3]["size_bytes"]));
            Assert.Equal(
                File.GetLastWriteTimeUtc(ProjectFile(MainProject, "OwnOnly.CI")).ToString("o", CultureInfo.InvariantCulture),
                Convert.ToString(rows[0]["modified_utc"]));

            // Flat scan: notes.txt and sub/Nested.ci never appear.
            Assert.DoesNotContain(rows, r => Convert.ToString(r["filename"]) == "Nested.ci");
            Assert.DoesNotContain(rows, r => Convert.ToString(r["filename"]) == "notes.txt");
        }

        [Fact]
        public void List_BrokenInclude_WarnsOnlyAndStillListsResolvableChain()
        {
            WriteIncludeDbf(ProjectDir(MainProject), "GhostProj", IncludeProject);

            ToolResult result = ListResult();
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(4, data["total_count"]);
            Assert.Contains(result.Warnings,
                w => w.StartsWith("include_chain_broken", StringComparison.Ordinal) && w.Contains("GhostProj"));
        }

        [Fact]
        public void List_CircularInclude_WarnsOnlyAndDedupesChain()
        {
            WriteIncludeDbf(ProjectDir(IncludeProject), MainProject);

            ToolResult result = ListResult();
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(4, data["total_count"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject },
                Assert.IsType<List<object>>(data["chain_projects"]));
            Assert.Contains(result.Warnings,
                w => w.StartsWith("include_chain_circular", StringComparison.Ordinal));
        }

        [Fact]
        public void ListAndRead_SystemProject_Allowed()
        {
            Dictionary<string, object> data = DataOf(ListResult(SystemProject));
            List<Dictionary<string, object>> rows = RowsOf(data, "cicode_files");
            Dictionary<string, object> row = Assert.Single(rows);
            Assert.Equal("Sys.ci", row["filename"]);
            Assert.Equal(SystemProject, row["source_project"]);

            Dictionary<string, object> read = ReadData("sys.CI", SystemProject);
            Assert.Equal("Sys.ci", read["filename"]);
            Assert.Equal(SystemProject, read["source_project"]);
            Assert.Equal("system code", read["content"]);
        }

        // --------------------------------------------------------------
        // read_cicode_file
        // --------------------------------------------------------------

        [Fact]
        public void Read_OwnFirst_CanonicalCasingAndDuplicateFlag()
        {
            Dictionary<string, object> data = ReadData("shared.CI");
            Assert.Equal("Shared.ci", data["filename"]);
            Assert.Equal(MainProject, data["source_project"]);
            Assert.Equal("own shared code\r\n", data["content"]);
            Assert.True((bool)data["duplicate_in_chain"]);
            Assert.Equal(
                new FileInfo(ProjectFile(MainProject, "Shared.ci")).Length,
                Convert.ToInt64(data["size_bytes"]));
            Assert.Equal("utf-8", data["encoding"]);
        }

        [Fact]
        public void Read_ChainFallback_ResolvesIncludeCopy()
        {
            Dictionary<string, object> data = ReadData("IncludeOnly.ci");
            Assert.Equal(IncludeProject, data["source_project"]);
            Assert.Equal("include only code", data["content"]);
            Assert.False((bool)data["duplicate_in_chain"]);
        }

        [Fact]
        public void Read_Cp1252Fallback_ByteE9DecodesAsEacute()
        {
            // 0xE9 alone is invalid UTF-8; cp1252 maps it to U+00E9 (é).
            byte[] bytes = Encoding.ASCII.GetBytes("caf")
                .Concat(new byte[] { 0xE9 })
                .Concat(Encoding.ASCII.GetBytes("\r\n"))
                .ToArray();
            File.WriteAllBytes(ProjectFile(MainProject, "Legacy.ci"), bytes);

            Dictionary<string, object> data = ReadData("Legacy.ci");
            Assert.Equal("caf\u00E9\r\n", data["content"]);
            Assert.Equal("cp1252", data["encoding"]);
            Assert.Equal((long)bytes.Length, Convert.ToInt64(data["size_bytes"]));
        }

        [Fact]
        public void Read_Utf8Bom_Stripped()
        {
            byte[] bytes = new byte[] { 0xEF, 0xBB, 0xBF }
                .Concat(Encoding.UTF8.GetBytes("hello bom"))
                .ToArray();
            File.WriteAllBytes(ProjectFile(MainProject, "Bom.ci"), bytes);

            Dictionary<string, object> data = ReadData("Bom.ci");
            Assert.Equal("hello bom", data["content"]);
            Assert.Equal("utf-8", data["encoding"]);
        }

        [Fact]
        public void Read_MissingEverywhere_NotFoundWithSearchedProjects()
        {
            ToolResult result = Call("read_cicode_file", Args("project_name", MainProject, "filename", "Nope.ci"));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Assert.Equal("not_found", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("Nope.ci", details["filename"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject },
                Assert.IsType<List<object>>(details["searched_projects"]));
        }

        // --------------------------------------------------------------
        // write_cicode_file
        // --------------------------------------------------------------

        [Fact]
        public void Write_NewFile_ByteExactUtf8NoBomCrlfNormalizationAndFinalCrlf()
        {
            // Leading BOM stripped; LF / lone CR / CRLF all normalized to CRLF;
            // final CRLF ensured. New-file extension canonicalized to .ci.
            string content = "\uFEFFline1\nline2\rline3\r\nline4";
            ToolResult result = WriteResult("NewFile.CI", content);
            Dictionary<string, object> data = DataOf(result);

            Assert.Equal("NewFile.ci", data["filename"]);
            Assert.Equal(MainProject, data["source_project"]);
            Assert.False((bool)data["overwritten"]);
            Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(data["operation_id"])));
            Assert.Empty(Assert.IsType<List<object>>(data["backups"]));

            byte[] expected = Encoding.UTF8.GetBytes("line1\r\nline2\r\nline3\r\nline4\r\n");
            byte[] onDisk = File.ReadAllBytes(ProjectFile(MainProject, "NewFile.ci"));
            Assert.Equal(expected, onDisk);
            Assert.Equal(expected.Length, Convert.ToInt32(data["bytes_written"]));
            // No BOM on disk.
            Assert.False(onDisk.Length >= 3 && onDisk[0] == 0xEF && onDisk[1] == 0xBB && onDisk[2] == 0xBF);
        }

        [Fact]
        public void Write_EmptyContent_WritesZeroByteFile()
        {
            Dictionary<string, object> data = DataOf(WriteResult("Empty.ci", string.Empty));

            Assert.Equal("Empty.ci", data["filename"]);
            Assert.Equal(0, Convert.ToInt32(data["bytes_written"]));
            Assert.True(File.Exists(ProjectFile(MainProject, "Empty.ci")));
            Assert.Equal(0, new FileInfo(ProjectFile(MainProject, "Empty.ci")).Length);
        }

        [Fact]
        public void Write_ExistingWithoutOverwrite_RefusedCicodeExistsAndBytesUnchanged()
        {
            byte[] before = File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci"));

            // Different casing on purpose: the exists-check is case-insensitive.
            ToolResult result = WriteResult("shared.CI", "replacement attempt");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("cicode_exists", details["reason"]);
            Assert.Equal("Shared.ci", details["filename"]);
            Assert.Equal(before, File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci")));
            AssertNoBackups(MainProject);
        }

        [Fact]
        public void Write_Overwrite_BacksUpPriorBytesAndKeepsExistingCasing()
        {
            byte[] prior = Encoding.UTF8.GetBytes("prior mixed code\r\n");
            File.WriteAllBytes(ProjectFile(MainProject, "MiXeD.Ci"), prior);

            Dictionary<string, object> data = DataOf(WriteResult("mixed.ci", "new code\n", overwrite: true));

            Assert.Equal("MiXeD.Ci", data["filename"]);
            Assert.True((bool)data["overwritten"]);
            string operationId = Convert.ToString(data["operation_id"]);
            Assert.False(string.IsNullOrWhiteSpace(operationId));

            List<object> backups = Assert.IsType<List<object>>(data["backups"]);
            string backupPath = Assert.Single(backups.Select(b => Convert.ToString(b)).ToList());
            Assert.True(File.Exists(backupPath), "backup missing: " + backupPath);
            Assert.Equal(prior, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            Assert.StartsWith("MiXeD.Ci.", Path.GetFileName(backupPath), StringComparison.Ordinal);

            Assert.Equal(
                Encoding.UTF8.GetBytes("new code\r\n"),
                File.ReadAllBytes(ProjectFile(MainProject, "MiXeD.Ci")));
        }

        [Theory]
        [InlineData("../evil.ci")]
        [InlineData("..\\evil.ci")]
        [InlineData("sub/evil.ci")]
        [InlineData("sub\\evil.ci")]
        [InlineData(".hidden.ci")]
        [InlineData(".ci")]
        [InlineData("evil.txt")]
        [InlineData("evil")]
        [InlineData("evil.ci.txt")]
        [InlineData("a:b.ci")]
        [InlineData("bad\u0001name.ci")]
        [InlineData("")]
        [InlineData("   ")]
        public void Write_InvalidFilename_RefusedValidationAndNothingCreated(string filename)
        {
            int ciFilesBefore = Directory.GetFiles(ProjectDir(MainProject))
                .Count(f => string.Equals(Path.GetExtension(f), ".ci", StringComparison.OrdinalIgnoreCase));

            ToolResult result = WriteResult(filename, "evil code");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            int ciFilesAfter = Directory.GetFiles(ProjectDir(MainProject))
                .Count(f => string.Equals(Path.GetExtension(f), ".ci", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(ciFilesBefore, ciFilesAfter);
            Assert.False(File.Exists(Path.Combine(_root, "evil.ci")));
            Assert.False(File.Exists(Path.Combine(_userRoot, "evil.ci")));
            AssertNoBackups(MainProject);
        }

        [Fact]
        public void Write_SystemProject_RefusedBeforeAnyChangeOrBackup()
        {
            ToolResult result = WriteResult("NewSys.ci", "system code attempt", projectName: SystemProject);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, result.Error.Code);
            Assert.Equal("system_project_readonly", result.Error.WireCode);
            Assert.False(File.Exists(ProjectFile(SystemProject, "NewSys.ci")));
            AssertNoBackups(SystemProject);
        }

        [Fact]
        public void Write_StudioRunning_RefusedBeforeAnyChangeOrBackup()
        {
            byte[] before = File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci"));
            _host.StudioRunning = true;

            ToolResult result = WriteResult("NewStudio.ci", "studio attempt", overwrite: true);
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal("studio_lockout", result.Error.WireCode);

            // Even an overwrite attempt is refused before backup/swap.
            ToolResult overwriteResult = WriteResult("Shared.ci", "studio overwrite", overwrite: true);
            Assert.False(overwriteResult.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, overwriteResult.Error.Code);

            Assert.False(File.Exists(ProjectFile(MainProject, "NewStudio.ci")));
            Assert.Equal(before, File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci")));
            AssertNoBackups(MainProject);
        }

        [Fact]
        public void Write_RuntimeRunning_RefusedBeforeAnyChangeOrBackup()
        {
            byte[] before = File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci"));
            _host.RuntimeRunning = true;

            ToolResult result = WriteResult("Shared.ci", "runtime overwrite", overwrite: true);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("runtime_running", details["reason"]);
            Assert.Equal(before, File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci")));
            Assert.False(File.Exists(ProjectFile(MainProject, "NewStudio.ci")));
            AssertNoBackups(MainProject);
        }

        [Fact]
        public void Write_LockHeld_FailsValidationWithNoChange()
        {
            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, MainProject, out owner))
            {
                Assert.NotNull(held);
                ToolResult result = WriteResult("Locked.ci", "locked attempt");

                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Assert.Equal("project_write_lock_held", ErrorDetailsOf(result)["reason"]);
                Assert.False(File.Exists(ProjectFile(MainProject, "Locked.ci")));
                AssertNoBackups(MainProject);
            }
        }

        // --------------------------------------------------------------
        // delete_cicode_file
        // --------------------------------------------------------------

        [Fact]
        public void Delete_BackupThenGone_ChainCopyUntouched()
        {
            byte[] ownBefore = File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci"));
            byte[] includeBefore = File.ReadAllBytes(ProjectFile(IncludeProject, "Shared.ci"));

            Dictionary<string, object> data = DataOf(DeleteResult("shared.CI"));

            Assert.Equal("Shared.ci", data["filename"]);
            string operationId = Convert.ToString(data["operation_id"]);
            Assert.False(string.IsNullOrWhiteSpace(operationId));
            string backupPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => Convert.ToString(b)).ToList());
            Assert.True(File.Exists(backupPath), "backup missing: " + backupPath);
            Assert.Equal(ownBefore, File.ReadAllBytes(backupPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));

            Assert.False(File.Exists(ProjectFile(MainProject, "Shared.ci")));
            Assert.Equal(includeBefore, File.ReadAllBytes(ProjectFile(IncludeProject, "Shared.ci")));
        }

        [Fact]
        public void Delete_Missing_NotFoundAndNoBackup()
        {
            ToolResult result = DeleteResult("Nope.ci");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("Nope.ci", details["filename"]);
            Assert.Equal(
                new object[] { MainProject },
                Assert.IsType<List<object>>(details["searched_projects"]));
            AssertNoBackups(MainProject);
        }

        [Fact]
        public void Delete_SystemProject_RefusedAndFileKept()
        {
            ToolResult result = DeleteResult("Sys.ci", SystemProject);

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, result.Error.Code);
            Assert.True(File.Exists(ProjectFile(SystemProject, "Sys.ci")));
            AssertNoBackups(SystemProject);
        }

        [Fact]
        public void Delete_StudioRunning_RefusedAndFileKeptNoBackup()
        {
            byte[] before = File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci"));
            _host.StudioRunning = true;

            ToolResult result = DeleteResult("Shared.ci");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal(before, File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci")));
            AssertNoBackups(MainProject);
        }

        [Fact]
        public void Delete_RuntimeRunning_RefusedAndFileKeptNoBackup()
        {
            byte[] before = File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci"));
            _host.RuntimeRunning = true;

            ToolResult result = DeleteResult("Shared.ci");

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal(before, File.ReadAllBytes(ProjectFile(MainProject, "Shared.ci")));
            AssertNoBackups(MainProject);
        }

        // --------------------------------------------------------------
        // Errlog .ci diagnostics (synthesized fixtures; the live shape is
        // deferred to the hardening ticket — see class summary)
        // --------------------------------------------------------------

        private List<CompileDiagnostic> ReadErrlogDiagnostics(string directory)
        {
            string raw;
            return ErrlogDbfReader.ReadDiagnostics(directory, null, out raw);
        }

        [Fact]
        public void Errlog_CicodeInETable_SurfacesCiFileAsTableAndERecAsRecord()
        {
            // Shape (a): E_TABLE=<file>.ci, E_PAGE=<page>. E_REC is the line
            // and must win over the E_TAG preference.
            string directory = Path.Combine(_root, "ErrlogA");
            WriteErrlog(directory,
                new object[] { false, "ERROR", "42", "LivePage17", "", "BadCode.ci", "E3001 Bad Cicode syntax", "", "SomeFunction" });

            List<CompileDiagnostic> diagnostics = ReadErrlogDiagnostics(directory);
            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("ERROR", diagnostic.Severity);
            Assert.Equal("BadCode.ci", diagnostic.Table);
            Assert.Equal("42", diagnostic.Record);
            Assert.Equal("E3001", diagnostic.Code);
            Assert.Contains("Bad Cicode syntax", diagnostic.Message);
            // E_CONTEXT absent: the page fallback context is kept (page not consumed).
            Assert.Equal("LivePage17", diagnostic.Context);
        }

        [Fact]
        public void Errlog_CicodeInEPage_SurfacesCiFileAsTableAndERecAsRecord()
        {
            // Shape (b): E_PAGE=<file>.ci, E_TABLE=<other>. The .ci value in
            // E_PAGE becomes the table; E_REC (line) wins over E_TAG.
            string directory = Path.Combine(_root, "ErrlogB");
            WriteErrlog(directory,
                new object[] { false, "ERROR", "7", "Other.CI", "", "VARIABLE", "E3002 Bad Cicode syntax", "", "SomeTag" });

            List<CompileDiagnostic> diagnostics = ReadErrlogDiagnostics(directory);
            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("ERROR", diagnostic.Severity);
            Assert.Equal("Other.CI", diagnostic.Table);
            Assert.Equal("7", diagnostic.Record);
            Assert.Equal("E3002", diagnostic.Code);
            // E_PAGE was consumed as the table, so it is not repeated as context.
            Assert.Null(diagnostic.Context);
        }

        [Fact]
        public void Errlog_CicodeLiveShape_LineParsedFromContextNotERec()
        {
            // ADR 0015 Lane E verbatim shape: E_TABLE = full .ci path,
            // E_PAGE = file stem, E_REC = '0' always, line inside
            // E_CONTEXT as Line[<n>]: ..., E_TAG = project name.
            string directory = Path.Combine(_root, "ErrlogLiveCi");
            string ciPath = "D:\\ProgramData\\AVEVA\\Citect SCADA 2018 R2\\User\\Live17Proj\\spike24bad.ci";
            WriteErrlog(directory,
                new object[] { false, "ERROR", "0", "spike24bad", "", ciPath, "Operand expected (E2041)", "Line[4]: x = ((1 + {;} RETURN", "Live17Proj" },
                new object[] { false, "FATAL", "0", "spike24bad", "", "", "Cannot compile all functions (F4028)", "", "Live17Proj" });

            List<CompileDiagnostic> diagnostics = ReadErrlogDiagnostics(directory);
            Assert.Equal(2, diagnostics.Count);
            Assert.Equal(ciPath, diagnostics[0].Table);
            Assert.Equal("4", diagnostics[0].Record);
            Assert.Equal("E2041", diagnostics[0].Code);
            Assert.Equal("Line[4]: x = ((1 + {;} RETURN", diagnostics[0].Context);
            Assert.Equal("FATAL", diagnostics[1].Severity);
            Assert.Equal("spike24bad.ci", diagnostics[1].Table);
            Assert.Equal("F4028", diagnostics[1].Code);
        }

        [Fact]
        public void Errlog_NonCicodeRow_KeepsExistingETagPreference()
        {
            // Regression: without a .ci value in E_TABLE/E_PAGE the current
            // E_TAG-before-E_REC record preference is unchanged.
            string directory = Path.Combine(_root, "ErrlogC");
            WriteErrlog(directory,
                new object[] { false, "ERROR", "1", "LivePage17", "UNIT", "VARIABLE", "E2010 Primary IO device not found", "{LivePage17}", "PumpRun" });

            List<CompileDiagnostic> diagnostics = ReadErrlogDiagnostics(directory);
            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("VARIABLE", diagnostic.Table);
            Assert.Equal("PumpRun", diagnostic.Record);
            Assert.Equal("UNIT", diagnostic.Field);
            Assert.Equal("E2010", diagnostic.Code);
            Assert.Equal("{LivePage17}", diagnostic.Context);
        }

        [Fact]
        public void Compile_CicodeErrlogRow_FlipsSuccessFalseWithCiTableAndLineRecord()
        {
            // Offline compile-path proof: the fake bridge reports Passed=true
            // and its OnProjectCompile hook bumps the Errlog mtime (simulating
            // CtCmp32 rewriting Errlog.dbf), so the merged Errlog diagnostic
            // must flip success to false with table=<ci file>, record=<line>.
            string errlogPath = Path.Combine(ProjectDir(MainProject), "errlog.DBF");
            WriteDbf(errlogPath, ErrlogFieldNames, ErrlogFieldWidths,
                new object[] { false, "ERROR", "13", "SomePage", "", "BadCode.ci", "E3001 Bad Cicode syntax", "", "SomeFunction" });
            File.SetLastWriteTimeUtc(errlogPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            _graphics.OnProjectCompile = delegate
            {
                Thread.Sleep(15);
                File.SetLastWriteTimeUtc(errlogPath, DateTime.UtcNow);
            };
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = true,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = string.Empty
            };

            ToolResult result = Call("compile_project", Args("project_name", MainProject));

            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Message);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["success"]);
            Assert.Equal(1, data["diagnostic_count"]);

            List<Dictionary<string, object>> diagnostics = RowsOf(data, "diagnostics");
            Dictionary<string, object> diagnostic = Assert.Single(diagnostics);
            Assert.Equal("BadCode.ci", diagnostic["table"]);
            Assert.Equal("13", diagnostic["record"]);
            Assert.Equal("ERROR", diagnostic["severity"]);
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
        }
    }
}
