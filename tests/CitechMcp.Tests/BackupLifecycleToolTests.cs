using System;
using System.Collections.Generic;
using System.Globalization;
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
    /// End-to-end tests for <c>list_backups</c>/<c>restore_backup</c>
    /// (ticket #13) through the dispatch boundary against temp fixture
    /// Projects, temp backup/lock roots (ToolContext overrides), the fake
    /// host environment, and the fake Builder bridge. Retention is proven
    /// through real write tools; the only fabricated backup files are the
    /// page-kind/schema-mismatch/guard fixtures whose shapes cannot be
    /// produced through a tool yet.
    /// </summary>
    public sealed class BackupLifecycleToolTests : IDisposable
    {
        private const string Project = "TestProj";
        private const string SystemProject = "System";
        private const string RegistryScope = "__citechmcp_registry__";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _projectDirectory;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _graphics;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public BackupLifecycleToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpBackupLifecycleTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _projectDirectory = Path.Combine(_userRoot, Project);
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            string fixtureDirectory = LocateFixtureDirectory("minimal-project");
            foreach (string file in Directory.GetFiles(fixtureDirectory))
            {
                File.Copy(file, Path.Combine(_projectDirectory, Path.GetFileName(file)));
            }

            // Seeded registry (captured MASTER.DBF copy, PATHs remapped into
            // the temp User root) for the registry-scope tests.
            File.Copy(Path.Combine(LocateFixtureDirectory("user-root"), "MASTER.DBF"), MasterPath());
            RemapMasterPathsToTemp();
            File.WriteAllBytes(Path.Combine(_userRoot, "MASTER.NDX"), new byte[] { 1, 2, 3 });

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[Project] = _projectDirectory;
            _host.Projects[SystemProject] = _projectDirectory;

            _graphics = new FakeGraphicsBuilderBridge();

            _registry = new ToolRegistry();
            _registry.Register(UpsertRecordTool.CreateDefinition());
            _registry.Register(DeleteRecordTool.CreateDefinition());
            _registry.Register(ProvisionStandaloneTopologyTool.CreateDefinition());
            _registry.Register(CreateProjectTool.CreateDefinition());
            _registry.Register(ListBackupsTool.CreateDefinition());
            _registry.Register(RestoreBackupTool.CreateDefinition());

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
        // list_backups
        // --------------------------------------------------------------

        [Fact]
        public void List_GroupsMultiTableOperationUnderOneToken_AndDistinguishesKinds()
        {
            // Recreate two missing topology rows through the composite tool:
            // one operation backing up three tables (computer, almsrv, and
            // scanner for the Phase P IO Server ensure) under one operation_id.
            DeleteViaEngine("computer", "LocalComputer");
            DeleteViaEngine("alarm_server", "AlarmServer1");
            Dictionary<string, object> provisioned = DataOf(Call("provision_standalone_topology", Args(
                "project_name", Project,
                "cluster_name", "Cluster1",
                "computer_name", "LocalComputer")));
            string provisionToken = ((string)provisioned["operation_id"]).Substring(0, 8);
            Assert.Equal(3, Assert.IsType<List<object>>(provisioned["backups"]).Count);

            // One fabricated page backup (the graphics lane that produces
            // these does not exist yet) plus one collision-suffixed table
            // backup and unparseable clutter that must be ignored.
            FabricateBackup(Project, "pages", "Home.ctg.20260102-030405006.abcdef01.bak", new byte[] { 7, 7, 7 });
            FabricateBackup(Project, null, "units.DBF.20260102-030405006.0123abcd-2.bak", new byte[] { 1 });
            FabricateBackup(Project, null, "random.bak", new byte[] { 9 });
            FabricateBackup(Project, "pages", "notes.txt", new byte[] { 9 });

            Dictionary<string, object> data = ListBackups(Project);
            List<Dictionary<string, object>> entries = EntriesOf(data);

            // The provision operation groups under one operation_id token.
            List<Dictionary<string, object>> provisionEntries = entries
                .Where(e => string.Equals(Convert.ToString(e["operation_id"]), provisionToken, StringComparison.Ordinal))
                .ToList();
            Assert.Equal(3, provisionEntries.Count);
            Assert.Equal(
                new[] { "almsrv.DBF", "computer.DBF", "scanner.DBF" },
                provisionEntries.Select(e => (string)e["source_name"]).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray());
            Assert.All(provisionEntries, e =>
            {
                Assert.Equal("table", e["kind"]);
                Assert.False(Convert.ToString(e["backup_id"]).EndsWith(".bak", StringComparison.OrdinalIgnoreCase));
                Assert.True(Convert.ToInt64(e["size_bytes"]) > 0);
                Assert.Contains("T", Convert.ToString(e["timestamp"]));
            });

            // The grouped operations view carries the same grouping.
            Dictionary<string, object> provisionOperation = Assert.Single(
                OperationsOf(data), op => string.Equals(Convert.ToString(op["operation_id"]), provisionToken, StringComparison.Ordinal));
            Assert.Equal(3, provisionOperation["count"]);
            Assert.Equal(3, Assert.IsType<List<object>>(provisionOperation["entries"]).Count);

            // Page kind comes from the pages folder / .ctg source.
            Dictionary<string, object> pageEntry = Assert.Single(
                entries, e => string.Equals(Convert.ToString(e["source_name"]), "Home.ctg", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("page", pageEntry["kind"]);
            Assert.Equal("Home.ctg.20260102-030405006.abcdef01", pageEntry["backup_id"]);
            Assert.Equal("2026-01-02T03:04:05.006", pageEntry["timestamp"]);
            Assert.Equal(3L, Convert.ToInt64(pageEntry["size_bytes"]));

            // Collision suffix -N parses back to the bare operation token.
            Dictionary<string, object> collisionEntry = Assert.Single(
                entries, e => string.Equals(Convert.ToString(e["source_name"]), "units.DBF", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("0123abcd", collisionEntry["operation_id"]);
            Assert.EndsWith("-2", Convert.ToString(collisionEntry["backup_id"]));

            // Unparseable files are ignored; the list is newest first.
            Assert.DoesNotContain(entries, e => Convert.ToString(e["backup_id"]) == "random");
            Assert.Equal(entries.Count, data["total_count"]);
            Assert.Equal(entries.Count, Assert.IsType<List<object>>(data["backups"]).Count);
            DateTime previous = DateTime.MaxValue;
            foreach (Dictionary<string, object> entry in entries)
            {
                DateTime parsed = DateTime.ParseExact(
                    Convert.ToString(entry["timestamp"]), "yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
                Assert.True(parsed <= previous, "entries must be sorted newest first");
                previous = parsed;
            }
            Assert.True(data["operation_count"] is int operationCount && operationCount >= 2);
        }

        [Fact]
        public void List_ProjectWithoutBackups_ReturnsEmpty_AndRejectsSeparatorNames()
        {
            Dictionary<string, object> data = ListBackups("GhostProj");
            Assert.Equal("GhostProj", data["project_name"]);
            Assert.Empty(EntriesOf(data));
            Assert.Equal(0, data["total_count"]);

            ToolResult badList = Call("list_backups", Args("project_name", "../evil"));
            Assert.False(badList.Ok);
            Assert.Equal("validation_failed", badList.Error.WireCode);

            ToolResult badRestore = Call("restore_backup", Args("project_name", "../evil", "backup_id", "whatever"));
            Assert.False(badRestore.Ok);
            Assert.Equal("validation_failed", badRestore.Error.WireCode);
        }

        // --------------------------------------------------------------
        // restore_backup: tables
        // --------------------------------------------------------------

        [Fact]
        public void Restore_Table_ReturnsByteIdentical_CreatesExactlyOnePreRestoreSnapshot_AndRemovesStaleNdx()
        {
            byte[] originalCluster = File.ReadAllBytes(ProjectFile("cluster.DBF"));
            Dictionary<string, object> upserted = UpsertCluster("modified by tool");
            string toolBackupPath = Assert.Single(
                Assert.IsType<List<object>>(upserted["backups"]).Select(b => (string)b).ToList());
            Assert.Equal(originalCluster, File.ReadAllBytes(toolBackupPath));

            string backupId = StemOf(toolBackupPath);
            byte[] modifiedBytes = File.ReadAllBytes(ProjectFile("cluster.DBF"));
            File.WriteAllBytes(ProjectFile("cluster.NDX"), new byte[] { 9, 9 });
            int backupsBefore = BackupFileCount(BackupScope(Project));

            Dictionary<string, object> data = DataOf(Restore(Project, backupId));

            Assert.Equal(backupId, data["backup_id"]);
            Assert.Equal("table", data["kind"]);
            Assert.Equal("cluster.DBF", data["source_name"]);
            string operationId = Assert.IsType<string>(data["operation_id"]);
            Assert.Equal(32, operationId.Length);

            // Byte-identical to the backup that was restored.
            Assert.Equal(File.ReadAllBytes(toolBackupPath), File.ReadAllBytes(ProjectFile("cluster.DBF")));

            // Exactly one pre-restore snapshot, holding the pre-restore bytes.
            string snapshotPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.Equal(BackupScope(Project), Path.GetDirectoryName(snapshotPath));
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(snapshotPath));
            Assert.Equal(modifiedBytes, File.ReadAllBytes(snapshotPath));
            Assert.Equal(backupsBefore + 1, BackupFileCount(BackupScope(Project)));

            // The used backup survives; the stale index is gone.
            Assert.True(File.Exists(toolBackupPath));
            Assert.False(File.Exists(ProjectFile("cluster.NDX")));
        }

        [Fact]
        public void Restore_SchemaMismatchBackup_IsRejectedWithTargetUntouched()
        {
            // Valid DBF, but COMMENT is 20 wide instead of the target's 48.
            string backupPath = FabricateBackup(
                Project, null, "cluster.DBF.20260103-040506007.0badf00d.bak", CraftClusterDbfBytes(20));
            byte[] targetBefore = File.ReadAllBytes(ProjectFile("cluster.DBF"));
            int backupsBefore = BackupFileCount(BackupScope(Project));

            ToolResult result = Restore(Project, StemOf(backupPath));

            Assert.False(result.Ok);
            Assert.Equal("validation_failed", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            List<Dictionary<string, object>> issues = Assert.IsType<List<object>>(details["issues"])
                .Select(i => Assert.IsType<Dictionary<string, object>>(i)).ToList();
            Assert.Contains(issues, i => string.Equals(Convert.ToString(i["field"]), "COMMENT", StringComparison.Ordinal));
            Dictionary<string, object> mismatch = Assert.Single(Assert.IsType<List<object>>(details["mismatches"])
                .Select(m => Assert.IsType<Dictionary<string, object>>(m)).ToList());
            Assert.Equal("COMMENT", mismatch["field"]);
            Assert.Equal(20, mismatch["backup_width"]);
            Assert.Equal(48, mismatch["target_width"]);

            Assert.Equal(targetBefore, File.ReadAllBytes(ProjectFile("cluster.DBF")));
            Assert.True(File.Exists(backupPath));
            Assert.Equal(backupsBefore, BackupFileCount(BackupScope(Project)));
        }

        [Fact]
        public void Restore_MissingAndTraversalIds_AreBackupNotFound()
        {
            byte[] targetBefore = File.ReadAllBytes(ProjectFile("cluster.DBF"));
            string[] ids =
            {
                "no.such.backup",
                "../cluster.DBF.20260101-000000000.abcdef01",
                "..\\cluster.DBF.20260101-000000000.abcdef01",
                "a/b",
                "..",
                "cluster.DBF.20260101-000000000.abcdef01.bak"
            };
            foreach (string id in ids)
            {
                ToolResult result = Restore(Project, id);
                Assert.False(result.Ok, "id should not resolve: " + id);
                Assert.Equal("backup_not_found", result.Error.WireCode);
                Assert.Equal(id.Trim(), ErrorDetailsOf(result)["backup_id"]);
            }

            Assert.Equal(targetBefore, File.ReadAllBytes(ProjectFile("cluster.DBF")));
        }

        [Fact]
        public void Restore_MissingTargetFile_RecreatesItWithoutPreRestoreSnapshot()
        {
            Dictionary<string, object> upserted = UpsertCluster("about to vanish");
            string toolBackupPath = Assert.Single(
                Assert.IsType<List<object>>(upserted["backups"]).Select(b => (string)b).ToList());
            byte[] backupBytes = File.ReadAllBytes(toolBackupPath);

            File.Delete(ProjectFile("cluster.DBF"));
            File.WriteAllBytes(ProjectFile("cluster.NDX"), new byte[] { 5 });

            Dictionary<string, object> data = DataOf(Restore(Project, StemOf(toolBackupPath)));

            Assert.True(File.Exists(ProjectFile("cluster.DBF")));
            Assert.Equal(backupBytes, File.ReadAllBytes(ProjectFile("cluster.DBF")));
            Assert.Empty(Assert.IsType<List<object>>(data["backups"]));
            Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<string>(data["operation_id"])));
            Assert.False(File.Exists(ProjectFile("cluster.NDX")));
        }

        [Fact]
        public void Restore_Table_SystemProjectIsBlocked()
        {
            string backupPath = FabricateBackup(
                SystemProject, null, "cluster.DBF.20260101-010203004.abcdef02.bak",
                File.ReadAllBytes(ProjectFile("cluster.DBF")));
            byte[] targetBefore = File.ReadAllBytes(ProjectFile("cluster.DBF"));

            ToolResult result = Restore(SystemProject, StemOf(backupPath));

            Assert.False(result.Ok);
            Assert.Equal("system_project_readonly", result.Error.WireCode);
            Assert.Equal(targetBefore, File.ReadAllBytes(ProjectFile("cluster.DBF")));
            Assert.Equal(1, BackupFileCount(BackupScope(SystemProject)));
        }

        [Fact]
        public void Restore_Table_StudioLockoutBlocks_AndLeavesTargetUntouched()
        {
            Dictionary<string, object> upserted = UpsertCluster("studio test");
            string toolBackupPath = Assert.Single(
                Assert.IsType<List<object>>(upserted["backups"]).Select(b => (string)b).ToList());
            byte[] targetBefore = File.ReadAllBytes(ProjectFile("cluster.DBF"));
            int backupsBefore = BackupFileCount(BackupScope(Project));

            _host.StudioRunning = true;
            ToolResult result = Restore(Project, StemOf(toolBackupPath));

            Assert.False(result.Ok);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Equal(targetBefore, File.ReadAllBytes(ProjectFile("cluster.DBF")));
            Assert.Equal(backupsBefore, BackupFileCount(BackupScope(Project)));
        }

        [Fact]
        public void Restore_Table_RuntimeLockoutBlocks_AndLeavesTargetUntouched()
        {
            Dictionary<string, object> upserted = UpsertCluster("runtime test");
            string toolBackupPath = Assert.Single(
                Assert.IsType<List<object>>(upserted["backups"]).Select(b => (string)b).ToList());
            byte[] targetBefore = File.ReadAllBytes(ProjectFile("cluster.DBF"));
            int backupsBefore = BackupFileCount(BackupScope(Project));

            _host.RuntimeRunning = true;
            ToolResult result = Restore(Project, StemOf(toolBackupPath));

            Assert.False(result.Ok);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(Project, details["project_name"]);
            Assert.Equal("runtime_running", details["reason"]);
            Assert.Equal(targetBefore, File.ReadAllBytes(ProjectFile("cluster.DBF")));
            Assert.Equal(backupsBefore, BackupFileCount(BackupScope(Project)));
            Assert.Empty(_graphics.CallLog);
        }

        [Fact]
        public void Restore_Registry_RuntimeLockoutBlocks_AndLeavesMasterUntouched()
        {
            byte[] masterBefore = File.ReadAllBytes(MasterPath());
            string backupPath = FabricateBackup(
                RegistryScope, null, "MASTER.DBF.20260101-010203004.abcdef03.bak", masterBefore);
            int backupsBefore = BackupFileCount(BackupScope(RegistryScope));

            _host.RuntimeRunning = true;
            ToolResult result = Restore(RegistryScope, StemOf(backupPath));

            Assert.False(result.Ok);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal(masterBefore, File.ReadAllBytes(MasterPath()));
            Assert.Equal(backupsBefore, BackupFileCount(BackupScope(RegistryScope)));
            Assert.Empty(_graphics.CallLog);
        }

        [Fact]
        public void Restore_Table_WriteLockHeldFailsFast()
        {
            Dictionary<string, object> upserted = UpsertCluster("lock test");
            string toolBackupPath = Assert.Single(
                Assert.IsType<List<object>>(upserted["backups"]).Select(b => (string)b).ToList());
            byte[] targetBefore = File.ReadAllBytes(ProjectFile("cluster.DBF"));

            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, Project, out owner))
            {
                Assert.NotNull(held);
                ToolResult result = Restore(Project, StemOf(toolBackupPath));

                Assert.False(result.Ok);
                Assert.Equal("validation_failed", result.Error.WireCode);
                Assert.Equal("project_write_lock_held", ErrorDetailsOf(result)["reason"]);
                Assert.Equal(targetBefore, File.ReadAllBytes(ProjectFile("cluster.DBF")));
            }
        }

        // --------------------------------------------------------------
        // restore_backup: pages
        // --------------------------------------------------------------

        [Fact]
        public void Restore_Page_SwapsFileReloadsThroughBridgeAndSnapshotsCurrentPage()
        {
            byte[] currentPage = Encoding.ASCII.GetBytes("current page v2");
            byte[] restoredPage = Encoding.ASCII.GetBytes("restored page v1 -- longer");
            File.WriteAllBytes(ProjectFile("Home.ctg"), currentPage);
            string backupPath = FabricateBackup(
                Project, "pages", "Home.ctg.20260102-030405006.abcdef01.bak", restoredPage);

            _graphics.ActiveProject = Project;
            _graphics.ActivePage = "Home";
            // Studio presence must NOT block a page restore (documented
            // decision: Studio Lockout guards the DBF table cache).
            _host.StudioRunning = true;

            Dictionary<string, object> data = DataOf(Restore(Project, StemOf(backupPath)));

            Assert.Equal(restoredPage, File.ReadAllBytes(ProjectFile("Home.ctg")));
            Assert.Equal("page", data["kind"]);
            Assert.Equal("Home", data["page_name"]);
            Assert.Equal("Home.ctg", data["source_name"]);

            string operationId = Assert.IsType<string>(data["operation_id"]);
            string snapshotPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.Equal(Path.Combine(BackupScope(Project), "pages"), Path.GetDirectoryName(snapshotPath));
            Assert.StartsWith("Home.ctg.", Path.GetFileName(snapshotPath), StringComparison.OrdinalIgnoreCase);
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(snapshotPath));
            Assert.Equal(currentPage, File.ReadAllBytes(snapshotPath));

            Assert.Contains("ReloadGraphicsPage", _graphics.CallLog);
            Assert.Equal(1, _graphics.ReloadCallCount);
            Assert.Equal(new[] { "Home" }, _graphics.ReloadedPages.ToArray());
            Assert.Equal("Home", _graphics.ActivePage);
        }

        [Fact]
        public void Restore_Page_RuntimeRunningDoesNotBlock()
        {
            // Documented graphics exemption (ticket #19): page restores are
            // Builder-mediated and are NOT runtime-guarded, unlike table
            // restores above.
            byte[] currentPage = Encoding.ASCII.GetBytes("current page v2");
            byte[] restoredPage = Encoding.ASCII.GetBytes("restored page v1 -- longer");
            File.WriteAllBytes(ProjectFile("Home.ctg"), currentPage);
            string backupPath = FabricateBackup(
                Project, "pages", "Home.ctg.20260102-030405006.abcdef01.bak", restoredPage);

            _graphics.ActiveProject = Project;
            _graphics.ActivePage = "Home";
            _host.RuntimeRunning = true;

            Dictionary<string, object> data = DataOf(Restore(Project, StemOf(backupPath)));

            Assert.Equal(restoredPage, File.ReadAllBytes(ProjectFile("Home.ctg")));
            Assert.Equal("page", data["kind"]);
            Assert.Contains("ReloadGraphicsPage", _graphics.CallLog);
            Assert.Equal(1, _graphics.ReloadCallCount);
        }

        [Fact]
        public void Restore_Page_ReloadFailureRollsFileBack()
        {
            byte[] currentPage = Encoding.ASCII.GetBytes("current page v2");
            File.WriteAllBytes(ProjectFile("Home.ctg"), currentPage);
            string backupPath = FabricateBackup(
                Project, "pages", "Home.ctg.20260102-030405006.abcdef01.bak",
                Encoding.ASCII.GetBytes("restored page v1"));

            _graphics.ReloadFailure = new ToolException(
                ToolErrorCode.BuilderModalDialog,
                "Graphics Builder is blocked by a modal dialog (Save?): unsaved changes",
                new Dictionary<string, object> { { "title", "Save?" }, { "text", "unsaved changes" } });

            ToolResult result = Restore(Project, StemOf(backupPath));

            Assert.False(result.Ok);
            Assert.Equal("builder_modal_dialog", result.Error.WireCode);
            Assert.Equal(true, ErrorDetailsOf(result)["rolled_back"]);
            Assert.Equal(currentPage, File.ReadAllBytes(ProjectFile("Home.ctg")));
            Assert.Empty(_graphics.ReloadedPages);
        }

        [Fact]
        public void Restore_Page_SystemProjectIsBlockedBeforeBridge()
        {
            string backupPath = FabricateBackup(
                SystemProject, "pages", "Home.ctg.20260101-010203004.abcdef02.bak", new byte[] { 1, 2 });

            ToolResult result = Restore(SystemProject, StemOf(backupPath));

            Assert.False(result.Ok);
            Assert.Equal("system_project_readonly", result.Error.WireCode);
            Assert.Empty(_graphics.CallLog);
        }

        // --------------------------------------------------------------
        // Retention through real writes
        // --------------------------------------------------------------

        [Fact]
        public void Retention_ThroughRealUpserts_KeepsNewest20AndPrunesOldest()
        {
            var backupPaths = new List<string>();
            for (int i = 1; i <= 25; i++)
            {
                Dictionary<string, object> data = UpsertCluster("retention " + i.ToString("00", CultureInfo.InvariantCulture));
                string path = Assert.Single(
                    Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
                backupPaths.Add(path);
            }

            string[] remaining = Directory.GetFiles(BackupScope(Project), "cluster.DBF.*.bak");
            Assert.Equal(20, remaining.Length);
            Assert.True(File.Exists(backupPaths[24]), "newest snapshot must be kept");
            Assert.False(File.Exists(backupPaths[0]), "oldest snapshot must be pruned");

            List<Dictionary<string, object>> entries = EntriesOf(ListBackups(Project))
                .Where(e => string.Equals(Convert.ToString(e["source_name"]), "cluster.DBF", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Equal(20, entries.Count);
            Assert.Equal(StemOf(backupPaths[24]), entries[0]["backup_id"]);
        }

        // --------------------------------------------------------------
        // Registry scope
        // --------------------------------------------------------------

        [Fact]
        public void RegistryScope_ListAndRestore_RestoresOlderMasterAfterCreateProjectChangedIt()
        {
            string starterFolder = BuildSyntheticStarterFolder("RegStarter");
            byte[] masterBefore = File.ReadAllBytes(MasterPath());

            Dictionary<string, object> created1 = DataOf(Call("create_project", Args(
                "project_name", "RegProj1", "starter_name", starterFolder)));
            byte[] masterAfter1 = File.ReadAllBytes(MasterPath());
            Assert.NotEqual(masterBefore, masterAfter1);
            string registryBackup1 = Assert.Single(
                Assert.IsType<List<object>>(created1["backups"]).Select(b => (string)b).ToList());
            Assert.Equal(masterBefore, File.ReadAllBytes(registryBackup1));
            string registryToken1 = ((string)created1["operation_id"]).Substring(0, 8);

            Dictionary<string, object> listing = ListBackups(RegistryScope);
            Dictionary<string, object> registryEntry = Assert.Single(
                EntriesOf(listing), e => string.Equals(Convert.ToString(e["source_name"]), "MASTER.DBF", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("table", registryEntry["kind"]);
            Assert.Equal(StemOf(registryBackup1), registryEntry["backup_id"]);
            Assert.Equal(registryToken1, registryEntry["operation_id"]);

            Dictionary<string, object> created2 = DataOf(Call("create_project", Args(
                "project_name", "RegProj2", "starter_name", starterFolder)));
            byte[] masterAfter2 = File.ReadAllBytes(MasterPath());
            Assert.NotEqual(masterAfter1, masterAfter2);
            Assert.Single(Assert.IsType<List<object>>(created2["backups"]));

            File.WriteAllBytes(Path.Combine(_userRoot, "MASTER.NDX"), new byte[] { 8, 8 });
            int registryBackupsBefore = BackupFileCount(BackupScope(RegistryScope));

            // Studio Lockout guards the registry (table) restore too.
            _host.StudioRunning = true;
            ToolResult blocked = Restore(RegistryScope, StemOf(registryBackup1));
            Assert.False(blocked.Ok);
            Assert.Equal("studio_lockout", blocked.Error.WireCode);
            Assert.Equal(masterAfter2, File.ReadAllBytes(MasterPath()));
            Assert.Equal(registryBackupsBefore, BackupFileCount(BackupScope(RegistryScope)));
            _host.StudioRunning = false;

            Dictionary<string, object> data = DataOf(Restore(RegistryScope, StemOf(registryBackup1)));

            Assert.Equal(RegistryScope, data["project_name"]);
            Assert.Equal("MASTER.DBF", data["source_name"]);
            Assert.Equal("table", data["kind"]);
            Assert.Equal(masterBefore, File.ReadAllBytes(MasterPath()));
            Assert.False(File.Exists(Path.Combine(_userRoot, "MASTER.NDX")));

            string snapshotPath = Assert.Single(
                Assert.IsType<List<object>>(data["backups"]).Select(b => (string)b).ToList());
            Assert.Equal(BackupScope(RegistryScope), Path.GetDirectoryName(snapshotPath));
            Assert.Equal(masterAfter2, File.ReadAllBytes(snapshotPath));
            Assert.Equal(registryBackupsBefore + 1, BackupFileCount(BackupScope(RegistryScope)));
        }

        [Fact]
        public void RegistryScope_LockHeldFailsFast_AndNonMasterEntriesAreRejected()
        {
            byte[] masterBefore = File.ReadAllBytes(MasterPath());
            string backupPath = FabricateBackup(
                RegistryScope, null, "MASTER.DBF.20260101-010203004.abcdef03.bak", masterBefore);

            ProjectLockOwnerInfo owner;
            using (ProjectWriteLock held = ProjectWriteLock.TryAcquire(_locksDirectory, RegistryScope, out owner))
            {
                Assert.NotNull(held);
                ToolResult result = Restore(RegistryScope, StemOf(backupPath));

                Assert.False(result.Ok);
                Assert.Equal("validation_failed", result.Error.WireCode);
                Assert.Equal("registry_write_lock_held", ErrorDetailsOf(result)["reason"]);
                Assert.Equal(masterBefore, File.ReadAllBytes(MasterPath()));
            }

            string pageBackup = FabricateBackup(
                RegistryScope, "pages", "Home.ctg.20260101-010203004.abcdef04.bak", new byte[] { 4 });
            ToolResult rejected = Restore(RegistryScope, StemOf(pageBackup));
            Assert.False(rejected.Ok);
            Assert.Equal("validation_failed", rejected.Error.WireCode);
            Assert.Equal(masterBefore, File.ReadAllBytes(MasterPath()));
            Assert.False(File.Exists(Path.Combine(_userRoot, "Home.ctg")));
        }

        [Fact]
        public void Registry_ContainsListAndRestoreTools()
        {
            List<string> names = _registry.Definitions.Select(d => d.Name).ToList();
            Assert.Contains("list_backups", names);
            Assert.Contains("restore_backup", names);
        }

        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
        }

        private ToolResult Restore(string projectName, string backupId)
        {
            return Call("restore_backup", Args("project_name", projectName, "backup_id", backupId));
        }

        private Dictionary<string, object> ListBackups(string projectName)
        {
            return DataOf(Call("list_backups", Args("project_name", projectName)));
        }

        private Dictionary<string, object> UpsertCluster(string comment)
        {
            return DataOf(Call("upsert_record", Args(
                "table", "cluster",
                "project_name", Project,
                "record", new Dictionary<string, object>
                {
                    { "NAME", "Cluster1" },
                    { "COMMENT", comment }
                })));
        }

        private void DeleteViaEngine(string table, string name)
        {
            Dictionary<string, object> data = DataOf(Call("delete_record", Args(
                "table", table, "project_name", Project,
                "key", new Dictionary<string, object> { { "NAME", name } })));
            Assert.Equal(1, data["deleted_count"]);
        }

        private static Dictionary<string, object> Args(params object[] nameValues)
        {
            var args = new Dictionary<string, object>();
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
            Assert.False(result.Ok, "Expected failure but the call succeeded.");
            Assert.NotNull(result.Error);
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static List<Dictionary<string, object>> EntriesOf(Dictionary<string, object> data)
        {
            return Assert.IsType<List<object>>(data["entries"])
                .Select(row => Assert.IsType<Dictionary<string, object>>(row)).ToList();
        }

        private static List<Dictionary<string, object>> OperationsOf(Dictionary<string, object> data)
        {
            return Assert.IsType<List<object>>(data["operations"])
                .Select(row => Assert.IsType<Dictionary<string, object>>(row)).ToList();
        }

        private string MasterPath()
        {
            return Path.Combine(_userRoot, "MASTER.DBF");
        }

        private string ProjectFile(params string[] parts)
        {
            string path = _projectDirectory;
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private string BackupScope(string projectName)
        {
            return Path.Combine(_backupsDirectory, projectName);
        }

        private static int BackupFileCount(string scopeDirectory)
        {
            return Directory.Exists(scopeDirectory)
                ? Directory.GetFiles(scopeDirectory, "*.bak", SearchOption.AllDirectories).Length
                : 0;
        }

        private string FabricateBackup(string projectKey, string subfolder, string fileName, byte[] bytes)
        {
            string directory = subfolder == null
                ? BackupScope(projectKey)
                : Path.Combine(BackupScope(projectKey), subfolder);
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, fileName);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private static string StemOf(string backupPath)
        {
            return Path.GetFileNameWithoutExtension(backupPath);
        }

        private void RemapMasterPathsToTemp()
        {
            DbfTableFile table = DbfTableFile.ReadFromFile(MasterPath());
            DbfFieldDefinition pathField = table.FindField("PATH");
            foreach (DbfRecord record in table.Records)
            {
                string name = Convert.ToString(record.Values["NAME"]).Trim();
                string tempPath = Path.Combine(_userRoot, name) + "\\";
                table.ApplyFieldValue(record.RawBytes, pathField, tempPath);
                record.Values = table.DecodeRecord(record.RawBytes);
            }

            File.WriteAllBytes(MasterPath(), table.ToBytes());
        }

        private static byte[] CraftClusterDbfBytes(int commentWidth)
        {
            const int headerLength = 97;
            int recordLength = 1 + 16 + commentWidth;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(1), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)recordLength), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);
                WriteFieldDescriptor(stream, "NAME", 16);
                WriteFieldDescriptor(stream, "COMMENT", commentWidth);
                stream.WriteByte(0x0D);
                stream.WriteByte(0x20);
                WritePadded(stream, "Cluster1", 16);
                WritePadded(stream, "crafted", commentWidth);
                stream.WriteByte(0x1A);
                return stream.ToArray();
            }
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

            throw new Xunit.Sdk.XunitException("Could not locate the '" + fixtureName + "' fixture directory.");
        }
    }
}
