using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using CitechMcp.Core.Build;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for <c>pack_project</c>/<c>compile_project</c>
    /// (ticket #12) through the dispatch boundary against temp fixture
    /// Projects with a few <c>.dbf</c> files, using the fake Builder bridge
    /// (call log, modal popup, project-mismatch, injected failures). No
    /// real Builder is touched.
    /// </summary>
    public sealed class PackCompileToolTests : IDisposable
    {
        private const string Project = "PackProj";

        private readonly string _root;
        private readonly string _projectDirectory;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _graphics;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public PackCompileToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpPackCompileTests-" + Guid.NewGuid().ToString("N"));
            _projectDirectory = Path.Combine(_root, "User", Project);
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            // Valid minimal dBASE III files (native pack parses + rewrites them).
            WriteDbf(Path.Combine(_projectDirectory, "VARIABLE.DBF"),
                new[] { "NAME", "TYPE" }, new[] { 'C', 'C' }, new[] { 20, 8 },
                new object[] { false, "PumpRun", "REAL" },
                new object[] { true, "OldTag", "REAL" });
            WriteDbf(Path.Combine(_projectDirectory, "UNITS.DBF"),
                new[] { "NAME" }, new[] { 'C' }, new[] { 20 },
                new object[] { false, "Dev1" });
            WriteDbf(Path.Combine(_projectDirectory, "equip.dbf"),
                new[] { "NAME" }, new[] { 'C' }, new[] { 20 },
                new object[] { false, "Eq1" });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "PAGE.NDX"), new byte[] { 9 });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "VARIABLE.NDX"), new byte[] { 9 });
            File.WriteAllText(Path.Combine(_projectDirectory, "notes.txt"), "not a table");

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = Path.Combine(_root, "User"),
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[Project] = _projectDirectory;

            _graphics = new FakeGraphicsBuilderBridge();

            _registry = new ToolRegistry();
            _registry.Register(PackProjectTool.CreateDefinition());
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
        // pack_project
        // --------------------------------------------------------------

        [Fact]
        public void Pack_NativePack_SnapshotsAllDbfFiles_RemovesDeletedRowsAndIndexes_ReturnsManifest()
        {
            string variablePath = Path.Combine(_projectDirectory, "VARIABLE.DBF");
            byte[] variableBefore = File.ReadAllBytes(variablePath);

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(Project, data["project_name"]);

            string operationId = Assert.IsType<string>(data["operation_id"]);
            Assert.False(string.IsNullOrWhiteSpace(operationId));

            List<object> packedFiles = Assert.IsType<List<object>>(data["packed_files"]);
            Assert.Equal(new object[] { "equip.dbf", "UNITS.DBF", "VARIABLE.DBF" }, packedFiles.ToArray());
            Assert.Equal(3, data["packed_count"]);
            Assert.Equal(1, data["removed_records"]);
            Assert.Equal(1, data["removed_indexes"]);

            List<object> backups = Assert.IsType<List<object>>(data["backups"]);
            Assert.Equal(3, backups.Count);
            string operationToken = operationId.Substring(0, 8);
            foreach (object backup in backups)
            {
                string path = Assert.IsType<string>(backup);
                Assert.True(File.Exists(path), "backup missing: " + path);
                Assert.Equal(Path.Combine(_backupsDirectory, Project), Path.GetDirectoryName(path));
                Assert.Contains(operationToken, Path.GetFileName(path));
                Assert.EndsWith(".bak", path);
                if (Path.GetFileName(path).StartsWith("VARIABLE.DBF", StringComparison.OrdinalIgnoreCase))
                {
                    Assert.Equal(variableBefore, File.ReadAllBytes(path));
                }
            }

            // Native pack: the deleted row is physically gone, live row intact.
            DbfTableFile packed = DbfTableFile.ReadFromFile(variablePath);
            Assert.Equal("PumpRun", Assert.Single(packed.Records).Values["NAME"]);
            // Phase M live fix: only the rewritten table's stale index is
            // removed; unrelated indexes (PAGE.NDX has no table here, pg*
            // form indexes in real projects) must survive pack.
            Assert.False(File.Exists(Path.Combine(_projectDirectory, "VARIABLE.NDX")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "PAGE.NDX")));

            // Pack no longer touches the COM bridge at all (ADR 0010).
            Assert.Empty(_graphics.CallLog);
            Assert.Equal(0, _graphics.PackCallCount);
            Assert.Equal(0, _graphics.CompileCallCount);
        }

        /// <summary>
        /// ADR 0011 fake-runner integration: pack recreates the rewritten
        /// table's deleted index AND indexes missing for known-key tables
        /// (UNITS/EQUIP ship here without any .ndx), reporting them in
        /// `indexes_rebuilt`; unrelated PAGE.NDX is left alone.
        /// </summary>
        [Fact]
        public void Pack_WithIndexRebuilder_RebuildsRewrittenAndMissingIndexes()
        {
            var rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            List<object> rebuilt = Assert.IsType<List<object>>(data["indexes_rebuilt"]);
            Assert.Contains("VARIABLE.NDX", rebuilt.Select(Convert.ToString).ToList());
            Assert.Contains("UNITS.NDX", rebuilt.Select(Convert.ToString).ToList());
            Assert.Equal(rebuilt.Count, Convert.ToInt32(data["indexes_rebuilt_count"]));
            Assert.Empty(result.Warnings);

            // Requests cover rewritten VARIABLE plus missing-index UNITS
            // and equip, each on its NAME key column.
            Assert.Equal(3, rebuilder.Requests.Count);
            Assert.Contains(rebuilder.Requests, r => r.DbfFileName == "VARIABLE.DBF" && r.KeyColumn == "NAME");
            Assert.Contains(rebuilder.Requests, r => r.DbfFileName == "UNITS.DBF" && r.KeyColumn == "NAME");
            // EQUIP vendor key is CLUSTER (Phase N probe: NAME exits 9).
            Assert.Contains(rebuilder.Requests, r => r.DbfFileName == "equip.dbf" && r.KeyColumn == "CLUSTER");

            Assert.True(File.Exists(Path.Combine(_projectDirectory, "VARIABLE.NDX")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "UNITS.NDX")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "PAGE.NDX")));
        }

        /// <summary>
        /// ReactorAnimV31 live evidence (2026-12-13): PGTOUCH is a
        /// known-key table on its PAGE-first header (vendor probe:
        /// ReIndex.exe PAGE exits 0 recreating a 43520-byte index).
        /// A missing PGTOUCH.NDX must be rebuilt by pack (on PAGE) so
        /// compile does not stop with F4019 "File not indexed".
        /// </summary>
        [Fact]
        public void Pack_WithIndexRebuilder_RebuildsMissingPgTouchIndexOnPageKey()
        {
            WriteDbf(Path.Combine(_projectDirectory, "PGTOUCH.DBF"),
                new[] { "PAGE", "AN" }, new[] { 'C', 'C' }, new[] { 20, 8 },
                new object[] { false, "ReactorOverview", "1" });

            var rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            List<object> rebuilt = Assert.IsType<List<object>>(data["indexes_rebuilt"]);
            Assert.Contains("PGTOUCH.NDX", rebuilt.Select(Convert.ToString).ToList());
            Assert.Contains(rebuilder.Requests,
                r => r.DbfFileName == "PGTOUCH.DBF" && r.KeyColumn == "PAGE");
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "PGTOUCH.NDX")));
        }

        /// <summary>
        /// WaterPlantV32 live evidence (2026-12-13): PGTREND is a
        /// known-key table on its PAGE-first header (vendor probe on a
        /// temp copy: ReIndex.exe PAGE exits 0 recreating pgtrend.NDX).
        /// A missing PGTREND.NDX must be rebuilt by pack (on PAGE) so
        /// compile does not stop with F4019 "File not indexed".
        /// </summary>
        [Fact]
        public void Pack_WithIndexRebuilder_RebuildsMissingPgTrendIndexOnPageKey()
        {
            WriteDbf(Path.Combine(_projectDirectory, "PGTREND.DBF"),
                new[] { "PAGE", "AN", "TRENDNO" }, new[] { 'C', 'C', 'C' }, new[] { 20, 8, 8 },
                new object[] { false, "WaterOverview", "1", "1" });

            var rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            List<object> rebuilt = Assert.IsType<List<object>>(data["indexes_rebuilt"]);
            Assert.Contains("PGTREND.NDX", rebuilt.Select(Convert.ToString).ToList());
            Assert.Contains(rebuilder.Requests,
                r => r.DbfFileName == "PGTREND.DBF" && r.KeyColumn == "PAGE");
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "PGTREND.NDX")));
        }

        // Ticket #60 (ADR-0022 Probe 2): complete 19-stem pg*.dbf audit.
        // 18 stems key on PAGE (first header field); pglang's only field
        // is NATIVE. Every shipped index was recreated byte-size-identical
        // by vendor ReIndex.exe on that key (exit 0 alone never proves a
        // key, since ReIndex accepts any existing column).
        [Theory]
        [InlineData("pgadv", "PAGE")]
        [InlineData("pgalmind", "PAGE")]
        [InlineData("pgansym", "PAGE")]
        [InlineData("pgbar", "PAGE")]
        [InlineData("pgbutton", "PAGE")]
        [InlineData("pgcol", "PAGE")]
        [InlineData("pgdynobj", "PAGE")]
        [InlineData("pgkey", "PAGE")]
        [InlineData("pglang", "NATIVE")]
        [InlineData("pglibobj", "LIBPAGE")]
        [InlineData("pgnum", "PAGE")]
        [InlineData("pgsizmve", "PAGE")]
        [InlineData("pgslider", "PAGE")]
        [InlineData("pgstr", "PAGE")]
        [InlineData("pgsym", "PAGE")]
        [InlineData("pgtext", "PAGE")]
        [InlineData("pgtouch", "PAGE")]
        [InlineData("pgtrend", "PAGE")]
        [InlineData("pgvertex", "PAGE")]
        public void ProjectIndexHelper_AllNineteenPgStemsMapToSpikeVerifiedKey(string stem, string expectedKey)
        {
            string keyColumn;
            Assert.True(ProjectIndexHelper.TryGetKeyColumn(stem, out keyColumn), "missing index mapping for " + stem);
            Assert.Equal(expectedKey, keyColumn);
        }

        [Fact]
        public void Pack_WithIndexRebuilder_RebuildsAllNineteenPgIndexes()
        {
            string[] pageStems =
            {
                "pgadv", "pgalmind", "pgansym", "pgbar", "pgbutton", "pgcol",
                "pgdynobj", "pgkey", "pgnum", "pgsizmve", "pgslider",
                "pgstr", "pgsym", "pgtext", "pgtouch", "pgtrend", "pgvertex"
            };
            foreach (string stem in pageStems)
            {
                WriteDbf(Path.Combine(_projectDirectory, stem + ".DBF"),
                    new[] { "PAGE", "AN" }, new[] { 'C', 'C' }, new[] { 20, 8 },
                    new object[] { false, "Home", "1" });
            }

            WriteDbf(Path.Combine(_projectDirectory, "pglibobj.DBF"),
                new[] { "PAGE", "LIBPAGE" }, new[] { 'C', 'C' }, new[] { 20, 20 },
                new object[] { false, "Home", "Sym1" });

            WriteDbf(Path.Combine(_projectDirectory, "pglang.DBF"),
                new[] { "NATIVE" }, new[] { 'C' }, new[] { 20 },
                new object[] { false, "en" });

            var rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            foreach (string stem in pageStems)
            {
                string dbfFileName = stem + ".DBF";
                Assert.Contains(rebuilder.Requests,
                    r => string.Equals(r.DbfFileName, dbfFileName, StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "PAGE");
                Assert.True(File.Exists(Path.Combine(_projectDirectory, stem + ".NDX")), stem + ".NDX missing");
            }

            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "pglibobj.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "LIBPAGE");
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "pglibobj.NDX")));

            Assert.Contains(rebuilder.Requests,
                r => string.Equals(r.DbfFileName, "pglang.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NATIVE");
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "pglang.NDX")));
        }

        [Fact]
        public void Pack_WithIndexRebuilder_RebuildsActiveXStarterAndLanguageIndexes()
        {
            WriteDbf(Path.Combine(_projectDirectory, "activex.DBF"),
                new[] { "PAGE", "AN", "OBJ_NAME" }, new[] { 'C', 'C', 'C' }, new[] { 20, 8, 32 },
                new object[] { false, "Overview", "1", "Trend1" });
            WriteDbf(Path.Combine(_projectDirectory, "almmodes.DBF"),
                new[] { "DISPNAME", "SHORTNAME" }, new[] { 'C', 'C' }, new[] { 20, 8 },
                new object[] { false, "Mode1", "M1" });
            WriteDbf(Path.Combine(_projectDirectory, "almprior.DBF"),
                new[] { "PRIORITY", "DISPNAME" }, new[] { 'C', 'C' }, new[] { 8, 20 },
                new object[] { false, "1", "High" });
            WriteDbf(Path.Combine(_projectDirectory, "contype.DBF"),
                new[] { "NAME", "COMMENT" }, new[] { 'C', 'C' }, new[] { 20, 20 },
                new object[] { false, "C1", "Desc" });
            WriteDbf(Path.Combine(_projectDirectory, "locvar.DBF"),
                new[] { "NAME", "TYPE" }, new[] { 'C', 'C' }, new[] { 20, 8 },
                new object[] { false, "L1", "INT" });
            WriteDbf(Path.Combine(_projectDirectory, "modems.DBF"),
                new[] { "SERVER", "NAME" }, new[] { 'C', 'C' }, new[] { 20, 20 },
                new object[] { false, "IO1", "M1" });
            WriteDbf(Path.Combine(_projectDirectory, "English.DBF"),
                new[] { "NATIVE", "LOCAL" }, new[] { 'C', 'C' }, new[] { 32, 32 },
                new object[] { false, "Run", "Run" });
            WriteDbf(Path.Combine(_projectDirectory, "French(France).DBF"),
                new[] { "NATIVE", "LOCAL" }, new[] { 'C', 'C' }, new[] { 32, 32 },
                new object[] { false, "Run", "Marche" });

            var rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "activex.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "PAGE");
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "almmodes.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "DISPNAME");
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "almprior.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "PRIORITY");
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "contype.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NAME");
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "locvar.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NAME");
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "modems.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "SERVER");
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "English.DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NATIVE");
            Assert.Contains(rebuilder.Requests, r => string.Equals(r.DbfFileName, "French(France).DBF", StringComparison.OrdinalIgnoreCase) && r.KeyColumn == "NATIVE");
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "activex.NDX")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "English.NDX")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "French(France).NDX")));
        }

        /// <summary>
        /// ADR 0011 failure path: a per-table rebuild failure keeps pack
        /// successful (ok:true), reports indexes_rebuilt without the
        /// failed table, and carries a warning (compile will surface any
        /// still-missing index structurally as F4019).
        /// </summary>
        [Fact]
        public void Pack_RebuilderTableFailure_StillSucceedsWithWarning()
        {
            var rebuilder = new FakeProjectIndexRebuilder();
            rebuilder.FailForDbfFiles.Add("VARIABLE.DBF");
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            List<object> rebuilt = Assert.IsType<List<object>>(data["indexes_rebuilt"]);
            Assert.DoesNotContain("VARIABLE.NDX", rebuilt.Select(Convert.ToString).ToList());
            Assert.Contains(result.Warnings, w => w.Contains("Index rebuild failed for 'VARIABLE.DBF'"));
            Assert.False(File.Exists(Path.Combine(_projectDirectory, "VARIABLE.NDX")));
        }

        /// <summary>
        /// ADR 0011 missing-exe path: every rebuild fails, pack still
        /// returns ok:true with indexes_rebuilt empty and warnings.
        /// </summary>
        [Fact]
        public void Pack_RebuilderMissingExe_StillSucceedsWithWarnings()
        {
            var rebuilder = new FakeProjectIndexRebuilder { SimulateMissingExe = true };
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(0, Convert.ToInt32(data["indexes_rebuilt_count"]));
            Assert.NotEmpty(result.Warnings);
            Assert.Contains(result.Warnings, w => w.Contains("ReIndex.exe not found"));
            Assert.False(File.Exists(Path.Combine(_projectDirectory, "UNITS.NDX")));
        }

        [Fact]
        public void Compile_PackFirstTrue_ManifestIncludesIndexesRebuilt()
        {
            var rebuilder = new FakeProjectIndexRebuilder();
            _context.IndexRebuilder = rebuilder;

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.True(Convert.ToInt32(data["indexes_rebuilt_count"]) >= 1);
            Assert.Contains("VARIABLE.NDX",
                Assert.IsType<List<object>>(data["indexes_rebuilt"]).Select(Convert.ToString).ToList());
        }

        [Fact]
        public void Pack_SystemProject_BlockedBeforeAnyBridgeCall()
        {
            ToolResult result = Dispatch("pack_project", Args("System"));

            Assert.False(result.Ok);
            Assert.Equal("system_project_readonly", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, "System")));
        }

        [Fact]
        public void Pack_StudioRunning_BlockedBeforeAnyBridgeCall()
        {
            _host.StudioRunning = true;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, Project)));
        }

        [Fact]
        public void Pack_RuntimeRunning_BlockedBeforeAnyBridgeCall()
        {
            byte[] variableBefore = File.ReadAllBytes(Path.Combine(_projectDirectory, "VARIABLE.DBF"));
            _host.RuntimeRunning = true;

            ToolResult result = Dispatch("pack_project", Args(Project));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(Project, details["project_name"]);
            Assert.Equal("runtime_running", details["reason"]);
            Assert.Empty(_graphics.CallLog);
            Assert.Equal(variableBefore, File.ReadAllBytes(Path.Combine(_projectDirectory, "VARIABLE.DBF")));
            Assert.True(File.Exists(Path.Combine(_projectDirectory, "VARIABLE.NDX")));
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, Project)));
        }

        [Fact]
        public void Pack_WriteLockHeld_FailsFastBeforeAnyBridgeCall()
        {
            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, Project, out owner))
            {
                Assert.NotNull(held);
                ToolResult result = Dispatch("pack_project", Args(Project));

                Assert.False(result.Ok);
                Assert.Equal("validation_failed", result.Error.WireCode);
                Dictionary<string, object> details = ErrorDetailsOf(result);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Empty(_graphics.CallLog);
            }
        }

        [Fact]
        public void Pack_UnknownProject_NotFoundBeforeAnyBridgeCall()
        {
            ToolResult result = Dispatch("pack_project", Args("NoSuchProject"));

            Assert.False(result.Ok);
            Assert.Equal("not_found", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
        }

        // --------------------------------------------------------------
        // compile_project
        // --------------------------------------------------------------

        [Fact]
        public void Compile_PackFirstOmitted_NeverPacks()
        {
            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["success"]);
            Assert.Equal(false, data["pack_first"]);
            Assert.Equal(false, data["packed"]);
            Assert.False(data.ContainsKey("operation_id"));
            Assert.False(data.ContainsKey("backups"));

            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
            Assert.Equal(0, _graphics.PackCallCount);
            Assert.Empty(_graphics.PackedProjects);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, Project)));
        }

        [Fact]
        public void Compile_PackFirstTrue_PacksThenCompilesInOrder()
        {
            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(true, data["success"]);
            Assert.Equal(true, data["pack_first"]);
            Assert.Equal(true, data["packed"]);
            Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(data["operation_id"])));
            Assert.Equal(3, Assert.IsType<List<object>>(data["backups"]).Count);
            Assert.Equal(3, Assert.IsType<List<object>>(data["packed_files"]).Count);
            Assert.Equal(1, data["removed_records"]);

            // Native pack runs without the bridge; only Compile goes through COM.
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
            Assert.Equal(0, _graphics.PackCallCount);
        }

        [Fact]
        public void Compile_StudioRunning_DoesNotBlockCompileWithoutPack()
        {
            _host.StudioRunning = true;

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: false));

            Assert.True(result.Ok);
            Assert.Equal(true, DataOf(result)["success"]);
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
        }

        [Fact]
        public void Compile_PackFirstTrue_StudioRunning_BlocksPackPhaseBeforeAnyBridgeCall()
        {
            _host.StudioRunning = true;

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, Project)));
        }

        [Fact]
        public void Compile_RuntimeRunning_DoesNotBlockCompileWithoutPack()
        {
            _host.RuntimeRunning = true;

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: false));

            Assert.True(result.Ok);
            Assert.Equal(true, DataOf(result)["success"]);
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
        }

        [Fact]
        public void Compile_PackFirstTrue_RuntimeRunning_BlocksPackPhaseBeforeAnyBridgeCall()
        {
            byte[] variableBefore = File.ReadAllBytes(Path.Combine(_projectDirectory, "VARIABLE.DBF"));
            _host.RuntimeRunning = true;

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
            Assert.Equal(0, _graphics.CompileCallCount);
            Assert.Equal(variableBefore, File.ReadAllBytes(Path.Combine(_projectDirectory, "VARIABLE.DBF")));
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, Project)));
        }

        [Fact]
        public void Compile_PackFirstTrue_CorruptDbfAbortsWithoutCompile()
        {
            File.WriteAllBytes(Path.Combine(_projectDirectory, "VARIABLE.DBF"), new byte[] { 1, 1, 1 });

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("validation_failed", result.Error.WireCode);

            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal("VARIABLE.DBF", details["table"]);
            Assert.Equal("dbf_parse_failed", details["reason"]);
            Assert.Equal(true, details["pack_first"]);
            Dictionary<string, object> packError = Assert.IsType<Dictionary<string, object>>(details["pack_error"]);
            Assert.Equal("validation_failed", packError["code"]);

            // Native pack failed during pre-parse; Compile was never called.
            Assert.Empty(_graphics.CallLog);
            Assert.Equal(0, _graphics.CompileCallCount);
        }

        [Fact]
        public void Compile_Success_ReturnsSuccessDataShape()
        {
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = true,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = string.Empty
            };

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(Project, data["project_name"]);
            Assert.Equal(true, data["success"]);
            Assert.Equal(string.Empty, data["raw_text"]);
            Assert.Equal(0, data["diagnostic_count"]);
            Assert.Empty(Assert.IsType<List<object>>(data["diagnostics"]));
        }

        [Fact]
        public void Compile_Failure_ReturnsDataNotError_WithParsedDiagnosticsAndRawText()
        {
            string raw = "ERROR|Pump01|ADDR|VARIABLE|E2010 Primary IO device not found|{Pump01}\r\nsome random compiler noise !!!";
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = false,
                Diagnostics = new List<CompileDiagnostic>(),
                RawOutput = raw
            };

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Assert.Null(result.Error);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["success"]);
            Assert.Equal(raw, data["raw_text"]);
            Assert.Equal(2, data["diagnostic_count"]);

            List<Dictionary<string, object>> diagnostics = DiagnosticsOf(data);
            Assert.Equal("VARIABLE", diagnostics[0]["table"]);
            Assert.Equal("Pump01", diagnostics[0]["record"]);
            Assert.Equal("ADDR", diagnostics[0]["field"]);
            Assert.Equal("E2010", diagnostics[0]["code"]);
            Assert.Equal("Primary IO device not found", diagnostics[0]["message"]);
            Assert.Equal("ERROR", diagnostics[0]["severity"]);
            Assert.Equal("Pump01", diagnostics[0]["context"]);

            // Garbage lines are preserved as message-only diagnostics.
            Assert.Equal("some random compiler noise !!!", diagnostics[1]["message"]);
            Assert.Null(diagnostics[1]["table"]);
            Assert.Null(diagnostics[1]["code"]);
        }

        [Fact]
        public void Compile_BridgeProvidedDiagnostics_AreUsedVerbatim()
        {
            _graphics.CompileReportToReturn = new CompileReport
            {
                Passed = false,
                RawOutput = "bridge raw text",
                Diagnostics = new List<CompileDiagnostic>
                {
                    new CompileDiagnostic
                    {
                        Table = "VARIABLE",
                        Record = "Tag1",
                        Field = "UNIT",
                        Code = "E2001",
                        Message = "Tag not found",
                        Severity = "ERROR",
                        Context = "Tag1"
                    }
                }
            };

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal("bridge raw text", data["raw_text"]);
            List<Dictionary<string, object>> diagnostics = DiagnosticsOf(data);
            Assert.Single(diagnostics);
            Assert.Equal("E2001", diagnostics[0]["code"]);
            Assert.Equal("Tag not found", diagnostics[0]["message"]);
            Assert.Equal("UNIT", diagnostics[0]["field"]);
        }

        [Fact]
        public void Compile_ErrlogErrorRow_FlipsSuccessFalseDespiteBridgePassed()
        {
            // Errlog.dbf shape verified live on Citect 2018 R2 (2026-12-11):
            // E_TYPE, E_REC, E_PAGE, E_FIELD, E_TABLE, E_ERROR, E_CONTEXT, E_TAG.
            string errlogPath = Path.Combine(_projectDirectory, "errlog.DBF");
            WriteDbf(errlogPath,
                new[] { "E_TYPE", "E_REC", "E_PAGE", "E_FIELD", "E_TABLE", "E_ERROR", "E_CONTEXT", "E_TAG" },
                new[] { 'C', 'C', 'C', 'C', 'C', 'C', 'C', 'C' },
                new[] { 8, 6, 64, 16, 240, 96, 240, 64 },
                new object[] { false, "ERROR", "1", "LivePage17", "UNIT", "VARIABLE", "E2010 Primary IO device not found", "{LivePage17}", "PumpRun" },
                new object[] { false, "WARNING", "2", "LivePage17", "ADDR", "VARIABLE", "W1000 Low limit", "{LivePage17}", "PumpRun" });
            File.SetLastWriteTimeUtc(errlogPath, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            // Simulate CtCmp32 rewriting Errlog.dbf during the compile.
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

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.True(result.Ok);
            Dictionary<string, object> data = DataOf(result);
            Assert.Equal(false, data["success"]);
            Assert.Equal(2, data["diagnostic_count"]);
            Assert.Contains("E2010", Assert.IsType<string>(data["raw_text"]));

            List<Dictionary<string, object>> diagnostics = DiagnosticsOf(data);
            Assert.Equal("ERROR", diagnostics[0]["severity"]);
            Assert.Equal("VARIABLE", diagnostics[0]["table"]);
            Assert.Equal("PumpRun", diagnostics[0]["record"]);
            Assert.Equal("UNIT", diagnostics[0]["field"]);
            Assert.Equal("E2010", diagnostics[0]["code"]);
            Assert.Contains("Primary IO device not found", Assert.IsType<string>(diagnostics[0]["message"]));
            Assert.Equal("{LivePage17}", diagnostics[0]["context"]);
            Assert.Equal("WARNING", diagnostics[1]["severity"]);
        }

        [Fact]
        public void Compile_ProjectMismatch_PropagatesAsToolError()
        {
            _graphics.OpenProjectOverride = "OtherProj";

            ToolResult result = Dispatch("compile_project", Args(Project));

            Assert.False(result.Ok);
            Assert.Equal("builder_project_mismatch", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(Project, details["expected_project"]);
            Assert.Equal("OtherProj", details["actual_project"]);
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
        }

        [Fact]
        public void Compile_PackFirstTrue_NativePackRunsThenMismatchAtCompile()
        {
            _graphics.OpenProjectOverride = "OtherProj";

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("builder_project_mismatch", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(true, details["packed"]);
            Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(details["operation_id"])));

            // Native pack already ran (deleted row physically gone); only the
            // Compile step touched the bridge, where the mismatch surfaced.
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
            Assert.Equal(0, _graphics.PackCallCount);
            Assert.Equal(1, _graphics.CompileCallCount);
            DbfTableFile packed = DbfTableFile.ReadFromFile(Path.Combine(_projectDirectory, "VARIABLE.DBF"));
            Assert.Single(packed.Records);
        }

        [Fact]
        public void Compile_BridgeFailure_PropagatesAsToolError()
        {
            _graphics.CompileFailure = new ToolException(
                ToolErrorCode.InternalError,
                "Graphics Builder operation 'ProjectCompile' timed out after 300s.",
                new Dictionary<string, object> { { "operation", "ProjectCompile" } });

            ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("internal_error", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(true, details["packed"]);
            Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(details["operation_id"])));
            Assert.Equal(new[] { "ProjectCompile" }, _graphics.CallLog.ToArray());
            Assert.Equal(0, _graphics.PackCallCount);
        }

        [Fact]
        public void Compile_SystemProject_BlockedBeforeAnyBridgeCall()
        {
            ToolResult result = Dispatch("compile_project", Args("Tab_Style_Include", packFirst: true));

            Assert.False(result.Ok);
            Assert.Equal("system_project_readonly", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
        }

        [Fact]
        public void Compile_WriteLockHeld_FailsFastBeforeAnyBridgeCall()
        {
            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, Project, out owner))
            {
                Assert.NotNull(held);
                ToolResult result = Dispatch("compile_project", Args(Project, packFirst: true));

                Assert.False(result.Ok);
                Assert.Equal("validation_failed", result.Error.WireCode);
                Assert.Equal("project_write_lock_held", ErrorDetailsOf(result)["reason"]);
                Assert.Empty(_graphics.CallLog);
            }
        }

        [Fact]
        public void Registry_ContainsPackAndCompileTools()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("pack_project", names);
            Assert.Contains("compile_project", names);
        }

        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private ToolResult Dispatch(string toolName, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(toolName, arguments, _context);
        }

        /// <summary>Writes a minimal valid dBASE III file: rows are [deleted(bool), value...] in field order.</summary>
        private static void WriteDbf(string path, string[] names, char[] types, int[] widths, params object[][] rows)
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
                    descriptor[11] = (byte)types[f];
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

        private static Dictionary<string, object> Args(string projectName, bool? packFirst = null)
        {
            var args = new Dictionary<string, object> { { "project_name", projectName } };
            if (packFirst.HasValue)
            {
                args["pack_first"] = packFirst.Value;
            }

            return args;
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> ErrorDetailsOf(ToolResult result)
        {
            Assert.NotNull(result.Error);
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static List<Dictionary<string, object>> DiagnosticsOf(Dictionary<string, object> data)
        {
            var rows = Assert.IsType<List<object>>(data["diagnostics"]);
            return rows.Select(row => Assert.IsType<Dictionary<string, object>>(row)).ToList();
        }
    }

    /// <summary>
    /// Direct parser tests against the documented Compile Messages formats
    /// (Type/Name/Field/Table/Error/Context-the Error text carries the
    /// code, Context is braced) plus EXCEPINFO-style free text.
    /// </summary>
    public sealed class CompileDiagnosticParserTests
    {
        [Fact]
        public void FullFieldPipeLine_ParsesTypeNameFieldTableErrorContext()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "ERROR|Pump01|ADDR|VARIABLE|E2010 Primary IO device not found|{Pump01}");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("ERROR", diagnostic.Severity);
            Assert.Equal("Pump01", diagnostic.Record);
            Assert.Equal("ADDR", diagnostic.Field);
            Assert.Equal("VARIABLE", diagnostic.Table);
            Assert.Equal("E2010", diagnostic.Code);
            Assert.Equal("Primary IO device not found", diagnostic.Message);
            Assert.Equal("Pump01", diagnostic.Context);
        }

        [Fact]
        public void FullFieldTabularLine_ParsesDocumentedOrder()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "WARNING Tag1 NAME VARIABLE W1005 Tag may be unused {Tag1}");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("WARNING", diagnostic.Severity);
            Assert.Equal("Tag1", diagnostic.Record);
            Assert.Equal("NAME", diagnostic.Field);
            Assert.Equal("VARIABLE", diagnostic.Table);
            Assert.Equal("W1005", diagnostic.Code);
            Assert.Equal("Tag may be unused", diagnostic.Message);
            Assert.Equal("Tag1", diagnostic.Context);
        }

        [Fact]
        public void FatalTabularLine_ParsesFatalSeverity()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "FATAL ProjA NAME VARIABLE F4005 Unknown field {ProjA}");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("FATAL", diagnostic.Severity);
            Assert.Equal("F4005", diagnostic.Code);
            Assert.Equal("Unknown field", diagnostic.Message);
            Assert.Equal("ProjA", diagnostic.Record);
            Assert.Equal("VARIABLE", diagnostic.Table);
        }

        [Fact]
        public void PartialLine_KeepsWholeMessageButExtractsCodeAndDerivedSeverity()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "E2012 Symbol search failed");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("E2012", diagnostic.Code);
            Assert.Equal("ERROR", diagnostic.Severity);
            Assert.Equal("E2012 Symbol search failed", diagnostic.Message);
            Assert.Null(diagnostic.Table);
        }

        [Fact]
        public void ExcepInfoMultiLine_EachLineBecomesDiagnosticWithoutLoss()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "ProjectCompile failed (0x80020009)\nERROR VARIABLE|Tag1\nWARNING PAGES");

            Assert.Equal(3, diagnostics.Count);
            Assert.Equal("ProjectCompile failed (0x80020009)", diagnostics[0].Message);
            Assert.Equal("ERROR VARIABLE|Tag1", diagnostics[1].Message);
            Assert.Equal("ERROR", diagnostics[1].Severity);
            Assert.Equal("WARNING PAGES", diagnostics[2].Message);
            Assert.Equal("WARNING", diagnostics[2].Severity);
        }

        [Fact]
        public void GarbageLine_PreservedAsMessageOnly()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "some random compiler noise !!!");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("some random compiler noise !!!", diagnostic.Message);
            Assert.Null(diagnostic.Table);
            Assert.Null(diagnostic.Record);
            Assert.Null(diagnostic.Field);
            Assert.Null(diagnostic.Code);
            Assert.Null(diagnostic.Severity);
            Assert.Null(diagnostic.Context);
        }

        [Fact]
        public void LegacyPipeLine_ParsesCodeTableFieldRecordError()
        {
            List<CompileDiagnostic> diagnostics = CompileDiagnosticParser.Parse(
                "E2001|VARIABLE|UNIT|Tag1|Tag not found");

            CompileDiagnostic diagnostic = Assert.Single(diagnostics);
            Assert.Equal("E2001", diagnostic.Code);
            Assert.Equal("ERROR", diagnostic.Severity);
            Assert.Equal("VARIABLE", diagnostic.Table);
            Assert.Equal("UNIT", diagnostic.Field);
            Assert.Equal("Tag1", diagnostic.Record);
            Assert.Equal("Tag not found", diagnostic.Message);
        }

        [Fact]
        public void EmptyAndNullRaw_YieldNoDiagnostics()
        {
            Assert.Empty(CompileDiagnosticParser.Parse(null));
            Assert.Empty(CompileDiagnosticParser.Parse(string.Empty));
            Assert.Empty(CompileDiagnosticParser.Parse("  \r\n \n "));
        }
    }
}
