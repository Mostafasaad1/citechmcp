using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.Build;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Server.Runtime;

namespace CitechMcp.Server
{
    /// <summary>
    /// Shared production composition (ticket #17): the single place that
    /// registers the 28 V1 tools plus the V2 alarm tools (tickets #20/#21), the V2 trend tools (ticket #22), and the V2 Cicode File tools (ticket #23) and creates the production Graphics
    /// Builder bridge / tool context. <see cref="Program"/> hosts the
    /// stdio transport over this composition; the opt-in
    /// <c>LiveCitect</c> test suite composes the identical production
    /// services and bridge through the same factory, so live E2E runs
    /// exercise exactly what ships (no test-only wiring drift).
    /// Ticket #29 adds the three read-only Runtime tools (42 → 45)
    /// behind the CtAPI runtime bridge seam wired in
    /// <see cref="CreateToolContext"/>. Ticket #30 adds the two gated
    /// Runtime write tools (45 → 47); the parsed
    /// <c>--allow-runtime-writes</c> value is handed to both the tool
    /// context (<see cref="ToolContext.RuntimeWritesAllowed"/>) and the
    /// production adapter (defense in depth) by the gate-aware
    /// <see cref="CreateToolContext(ICitectHostEnvironment, IGraphicsBuilderBridge, ICitechMcpLogger, bool)"/>
    /// overload — the pre-existing overloads without the gate parameter
    /// keep the fail-closed default for every existing caller.
    /// Ticket #31 adds the two Runtime lifecycle tools (47 → 49):
    /// <c>runtime_start</c>/<c>runtime_stop</c> ride the same CtAPI
    /// bridge seam (the production adapter owns ini preflight/switch,
    /// the documented launch form, polling, and session ownership) and
    /// are deliberately NOT behind the Runtime Write Gate.
    /// Ticket #36 (V3) adds the three Project Parameter tools
    /// (49 → 52): <c>list_parameters</c>/<c>bulk_upsert_parameters</c>/
    /// <c>delete_parameters</c> over param.dbf on the standard guarded
    /// DBF pipeline.
    /// Ticket #37 lifts the <c>citect.ini</c> store to the shared Core
    /// <c>ICitectIniStore</c> seam: <see cref="CreateToolContext"/> creates
    /// one <c>FileCitectIniStore</c> instance, exposes it on
    /// <see cref="ToolContext.CitectIniStore"/>, and hands the same instance
    /// to the Runtime adapter.
    /// Ticket #39 adds <c>search_graphics_library</c> (52 → 53).
    /// Ticket #38 (V3, ADR-0019) adds <c>list_starter_styles</c>
    /// (53 → 54) plus the additive <c>starter_style</c>/<c>includes</c>
    /// parameters on <c>create_project</c> and the additive
    /// <c>mode</c> parameter on <c>set_project_includes</c>.
    /// Ticket #40 (V3, ADR-0018 Spike A) adds
    /// <c>configure_computer_setup</c> (54 → 55), the automated
    /// standalone Computer Setup tool over the shared Core
    /// <c>ICitectIniStore</c> seam.
    /// Issue #72 (V4.0, ADR-0024) adds the two portable <c>.ctz</c>
    /// Project Archive tools (55 → 57):
    /// <c>export_project_archive</c>/<c>import_project_archive</c>.
    /// Issue #70 (V4.0, ADR-0024) adds the two read-only offline static
    /// audit tools (57 → 59): <c>find_tag_references</c>/<c>audit_project</c>
    /// over DBF tables and token-scanned Cicode files, with optional
    /// read-only Graphics Page scanning.
    /// Issue #71 (V4.0, ADR-0024) adds <c>import_io_list</c> (59 → 60),
    /// the Canonical PLC I/O Map bulk import over the standard guarded
    /// DBF pipeline with a single multi-table Snapshot Backup.
    /// Issue #73 (V4.0, ADR-0024 Phase-0 Spike) adds the three live
    /// Runtime commissioning tools (60 → 63): <c>runtime_list_alarms</c>/
    /// <c>runtime_query_trends</c> (read-only) and
    /// <c>runtime_alarm_action</c> (behind the Runtime Write Gate), over
    /// the extended CtAPI find/get-property native seam.
    /// Issue #74 (V4.0, ADR-0024) adds <c>runtime_run_fat</c> (63 → 64),
    /// the stateless declarative FAT Suite runner over the Runtime
    /// service seam with pre-flight Write Gate, finally auto-restore,
    /// and out-of-Project reports.
    /// Issue #80 (V4.1, ADR-0025) adds <c>provision_redundant_topology</c>
    /// (64 → 65), the multi-Cluster/Primary-Standby Topology provisioning
    /// batch, and extends <c>configure_computer_setup</c> with opt-in
    /// <c>topology_mode: "networked"</c> (no new tool).
    /// Issue #82 (V4.1, ADR-0025) adds <c>select_builder_project</c>
    /// (65 → 66), extends <c>compile_project</c> with
    /// <c>force_full</c> and <c>runtime_start</c> with
    /// <c>accept_demo_mode</c> (no other new tools).
    /// </summary>
    internal static class ProductionComposition
    {
        public static ToolRegistry CreateRegistry()
        {
            ToolRegistry registry = new ToolRegistry();
            registry.Register(DiagnoseEnvironmentTool.CreateDefinition());
            registry.Register(ListProjectsTool.CreateDefinition());
            registry.Register(InspectProjectTool.CreateDefinition());
            registry.Register(CreateProjectTool.CreateDefinition());
            registry.Register(SetProjectIncludesTool.CreateDefinition());
            registry.Register(ListStarterStylesTool.CreateDefinition());
            registry.Register(DescribeTableTool.CreateDefinition());
            registry.Register(ListRecordsTool.CreateDefinition());
            registry.Register(UpsertRecordTool.CreateDefinition());
            registry.Register(DeleteRecordTool.CreateDefinition());
            registry.Register(ProvisionStandaloneTopologyTool.CreateDefinition());
            registry.Register(ProvisionRedundantTopologyTool.CreateDefinition());
            registry.Register(ProvisionIoDeviceTool.CreateDefinition());
            registry.Register(QueryVariableTagsTool.CreateDefinition());
            registry.Register(BulkUpsertVariableTagsTool.CreateDefinition());
            registry.Register(DeleteVariableTagsTool.CreateDefinition());
            registry.Register(QueryEquipmentTool.CreateDefinition());
            registry.Register(BulkUpsertEquipmentTool.CreateDefinition());
            registry.Register(DeleteEquipmentTool.CreateDefinition());
            registry.Register(ListAlarmCategoriesTool.CreateDefinition());
            registry.Register(UpsertAlarmCategoriesTool.CreateDefinition());
            registry.Register(ListAlarmsTool.CreateDefinition());
            registry.Register(BulkUpsertAlarmsTool.CreateDefinition());
            registry.Register(DeleteAlarmsTool.CreateDefinition());
            registry.Register(ListTrendsTool.CreateDefinition());
            registry.Register(BulkUpsertTrendsTool.CreateDefinition());
            registry.Register(DeleteTrendsTool.CreateDefinition());
            registry.Register(ListParametersTool.CreateDefinition());
            registry.Register(BulkUpsertParametersTool.CreateDefinition());
            registry.Register(DeleteParametersTool.CreateDefinition());
            registry.Register(ListCicodeFilesTool.CreateDefinition());
            registry.Register(ReadCicodeFileTool.CreateDefinition());
            registry.Register(WriteCicodeFileTool.CreateDefinition());
            registry.Register(DeleteCicodeFileTool.CreateDefinition());
            registry.Register(PackProjectTool.CreateDefinition());
            registry.Register(CompileProjectTool.CreateDefinition());
            registry.Register(ListBackupsTool.CreateDefinition());
            registry.Register(RestoreBackupTool.CreateDefinition());
            registry.Register(ListGraphicsPagesTool.CreateDefinition());
            registry.Register(ListGraphicsLibraryTool.CreateDefinition());
            registry.Register(SearchGraphicsLibraryTool.CreateDefinition());
            registry.Register(InspectGenieTool.CreateDefinition());
            registry.Register(InspectGraphicsPageTool.CreateDefinition());
            registry.Register(CreateGraphicsPageTool.CreateDefinition());
            registry.Register(CopyGraphicsPageTool.CreateDefinition());
            registry.Register(DeleteGraphicsPageTool.CreateDefinition());
            registry.Register(MutateGraphicsPageTool.CreateDefinition());
            registry.Register(PreviewGraphicsPageTool.CreateDefinition());
            registry.Register(SelectBuilderProjectTool.CreateDefinition());
            registry.Register(RuntimeStatusTool.CreateDefinition());
            registry.Register(RuntimeReadTagsTool.CreateDefinition());
            registry.Register(RuntimeCaptureScreenshotTool.CreateDefinition());
            registry.Register(RuntimeWriteTagTool.CreateDefinition());
            registry.Register(RuntimeCallCicodeTool.CreateDefinition());
            registry.Register(RuntimeStartTool.CreateDefinition());
            registry.Register(RuntimeStopTool.CreateDefinition());
            registry.Register(ConfigureComputerSetupTool.CreateDefinition());
            registry.Register(ExportProjectArchiveTool.CreateDefinition());
            registry.Register(ImportProjectArchiveTool.CreateDefinition());
            registry.Register(FindTagReferencesTool.CreateDefinition());
            registry.Register(AuditProjectTool.CreateDefinition());
            registry.Register(ImportIoListTool.CreateDefinition());
            registry.Register(RuntimeListAlarmsTool.CreateDefinition());
            registry.Register(RuntimeAlarmActionTool.CreateDefinition());
            registry.Register(RuntimeQueryTrendsTool.CreateDefinition());
            registry.Register(RuntimeRunFatTool.CreateDefinition());
            return registry;
        }

        public static IGraphicsBuilderBridge CreateGraphicsBuilderBridge(
            ICitectHostEnvironment hostEnvironment, ICitechMcpLogger logger)
        {
            return new GraphicsBuilderBridge(hostEnvironment, logger);
        }

        public static ICtApiRuntimeBridge CreateCtApiRuntimeBridge(
            ICitectHostEnvironment hostEnvironment, ICitechMcpLogger logger)
        {
            return CreateCtApiRuntimeBridge(hostEnvironment, logger, false);
        }

        public static ICtApiRuntimeBridge CreateCtApiRuntimeBridge(
            ICitectHostEnvironment hostEnvironment, ICitechMcpLogger logger, bool runtimeWritesAllowed)
        {
            return new CtApiRuntimeAdapter(hostEnvironment, logger, runtimeWritesAllowed);
        }

        public static ICtApiRuntimeBridge CreateCtApiRuntimeBridge(
            ICitectHostEnvironment hostEnvironment, ICitechMcpLogger logger, bool runtimeWritesAllowed,
            System.Func<string> backupsRootProvider)
        {
            return CreateCtApiRuntimeBridge(
                hostEnvironment, logger, runtimeWritesAllowed, backupsRootProvider, null);
        }

        public static ICtApiRuntimeBridge CreateCtApiRuntimeBridge(
            ICitectHostEnvironment hostEnvironment, ICitechMcpLogger logger, bool runtimeWritesAllowed,
            System.Func<string> backupsRootProvider, ICitectIniStore iniStore)
        {
            if (backupsRootProvider == null && iniStore == null)
            {
                return CreateCtApiRuntimeBridge(hostEnvironment, logger, runtimeWritesAllowed);
            }

            // Ticket #31: the ini Snapshot Backup root follows the same
            // ToolContext.BackupsDirectoryOverride seam as every Core
            // writer (read at call time by the provider closure).
            // Ticket #37: the shared Core ICitectIniStore (the very instance
            // exposed on ToolContext) is handed to the adapter so
            // runtime_start and Core ini tools use one seam instance.
            return new CtApiRuntimeAdapter(
                hostEnvironment, logger, runtimeWritesAllowed,
                new RuntimeLifecycleOptions
                {
                    BackupsRootProvider = backupsRootProvider,
                    IniStore = iniStore
                });
        }

        public static ToolContext CreateToolContext(
            ICitectHostEnvironment hostEnvironment,
            IGraphicsBuilderBridge graphicsBuilder,
            ICitechMcpLogger logger)
        {
            return CreateToolContext(hostEnvironment, graphicsBuilder, logger, false);
        }

        public static ToolContext CreateToolContext(
            ICitectHostEnvironment hostEnvironment,
            IGraphicsBuilderBridge graphicsBuilder,
            ICitechMcpLogger logger,
            bool runtimeWritesAllowed)
        {
            var context = new ToolContext(hostEnvironment, graphicsBuilder, logger);
            // Ticket #37: one shared Core citect.ini store instance for
            // both ToolContext (Core ini tools, e.g. ticket #40) and the
            // Runtime adapter below (runtime_start preflight/switch).
            ICitectIniStore iniStore = new FileCitectIniStore(hostEnvironment);
            context.CitectIniStore = iniStore;
            // Ticket #29: CtAPI Runtime bridge (MTA worker + per-call
            // connect). Ticket #30: the same parsed gate value feeds the
            // context (service gate) and the adapter (second layer).
            context.RuntimeBridge = CreateCtApiRuntimeBridge(
                hostEnvironment, logger, runtimeWritesAllowed,
                delegate { return context.BackupsDirectoryOverride; }, iniStore);
            context.RuntimeWritesAllowed = runtimeWritesAllowed;
            // ADR 0011: native pack recreates deleted/missing .ndx indexes
            // through the vendor ReIndex.exe runner (Server-side process
            // seam; Core stays process-free).
            context.IndexRebuilder = new VendorReIndexRunner(hostEnvironment, logger);
            return context;
        }
    }
}
