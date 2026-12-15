using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CitechMcp.Core.Build;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Projects;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using CitechMcp.Server.GraphicsBuilder;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Dynamic-skip factory (ticket #17): pinned xUnit 2.9.2 ships
    /// <see cref="Xunit.Sdk.SkipException"/> with an internal string
    /// constructor; the public factory is
    /// <see cref="Xunit.Sdk.SkipException.ForSkip"/>, which the
    /// execution engine reports as a skipped test with this reason.
    /// </summary>
    internal static class LiveSkip
    {
        public static Exception Because(string reason)
        {
            return Xunit.Sdk.SkipException.ForSkip(reason);
        }
    }

    /// <summary>
    /// Temp-registry construction variants for the Phase E
    /// MASTER.DBF acceptance matrix (see <c>ApplyRegistryVariant</c>):
    /// V1 engine-rewritten pruned (Phase D failing form),
    /// V2 verbatim byte copy + placeholder folders (no prune; the
    /// DBF sequence's `create_project` append engine-rewrites it),
    /// V3 raw-byte-filtered pruned (only the record-count header
    /// field patched; all other bytes preserved exactly).
    /// </summary>
    internal enum RegistryVariant
    {
        EnginePrunedV1,
        VerbatimPlaceholderV2,
        RawBytePrunedV3,

        /// <summary>Phase F V-B: V2 verbatim with the Live17Proj record relocated to first position (raw relocation, count unchanged).</summary>
        VerbatimFirstV2B,

        /// <summary>Phase F V-C: V2 verbatim minus only the SA_Library row (raw single-record filter).</summary>
        VerbatimMinusSaLibraryV2C,

        /// <summary>Phase G G1: raw-filtered registry keeping ONLY System, Include, Live17Proj.</summary>
        MinimalSystemIncludeG1,

        /// <summary>Phase G G2: raw-filtered chain-complete subset (System, Include, Tab_Style_Include, Library_Controls, Live17Proj).</summary>
        ChainSubsetG2,

        /// <summary>
        /// Phase G G3 (evidence-driven): G1 keep-set PLUS aligning the
        /// temp project's PROJECT.CIT internal name to the registry
        /// name (Builder reports ProjectSelected by the internal
        /// PROJECT.CIT name — 'Tab_Style_1_HD1080_titlebar' for the
        /// verbatim starter clone — not by registry NAME).
        /// </summary>
        MinimalAlignedG3,

        /// <summary>Phase I G4: G3 keep-set PLUS registered Example + Tab_Style_Include + Library_Controls rows (verbatim rows, library-level folders).</summary>
        RegisteredExampleTabG4,

        /// <summary>Phase I G4b: like G4 but without the Tab_Style_Include row (folder still copied; own INCLUDE row removed).</summary>
        RegisteredExampleOnlyG4b,

        /// <summary>Ticket #41 V3 gate: ValveDemoV3 with a Starter-Style chain
        /// (SA chain by default, Tab+Include when the style selector says so);
        /// sibling Data\Config\citect.ini with a seeded stale [Page]Startup.</summary>
        ValveDemoV3,

        /// <summary>Ticket #48 V3.1 gate: AnimDemoV31 — identical isolated
        /// bootstrap to <see cref="RegistryVariant.ValveDemoV3"/> (SA chain
        /// by default; sibling Data\Config\citect.ini with a seeded stale
        /// [Page]Startup) under the AnimDemoV31 project name.</summary>
        AnimDemoV31,

        /// <summary>Ticket #55 V3.2 gate: DesignDemoV32 — identical isolated
        /// bootstrap to <see cref="RegistryVariant.AnimDemoV31"/> (SA chain;
        /// sibling Data\Config\citect.ini with a seeded stale [Page]Startup)
        /// PLUS the ADR-0021 Spike §10 hygiene redirect: temp-ini `[CTEDIT]
        /// Config=` → temp Data\Config and `RUN=` → temp Project directory,
        /// so Builder window-position transients can never touch the real
        /// citect.ini.</summary>
        DesignDemoV32
    }

    /// <summary>
    /// Opt-in live gate for the Builder / Studio guard (ticket #17):
    /// live tests self-skip unless <c>CITECHMCP_LIVECITECT=1</c> is set
    /// AND neither <c>CitectIDE.exe</c> (Studio) nor <c>CtDraw32.exe</c>
    /// (Graphics Builder) is running. The process condition is load
    /// bearing: COM activation is single-instance (ADR 0007), so a
    /// running Builder binds to the user's open <b>Project</b>, and a
    /// running Studio triggers <b>Studio Lockout</b> for every DBF
    /// write. The live suite must never mutate, save, compile, close,
    /// or kill a user session.
    /// </summary>
    internal static class LiveGuard
    {
        public const string OptInEnvironmentVariable = "CITECHMCP_LIVECITECT";

        /// <summary>Ticket #61: the V3.3 done gate is documented with
        /// <c>CITECHMCP_RUN_LIVE_TESTS=1</c>; accept it as an alias of the
        /// historical <see cref="OptInEnvironmentVariable"/> opt-in (either
        /// variable set to "1" opts the whole live suite in).</summary>
        public const string AlternateOptInEnvironmentVariable = "CITECHMCP_RUN_LIVE_TESTS";

        public static bool IsOptedIn()
        {
            return string.Equals(Environment.GetEnvironmentVariable(OptInEnvironmentVariable), "1", StringComparison.Ordinal)
                || string.Equals(Environment.GetEnvironmentVariable(AlternateOptInEnvironmentVariable), "1", StringComparison.Ordinal);
        }

        public static void EnsureLive()
        {
            string reason;
            if (TryGetSkipReason(out reason))
            {
                throw LiveSkip.Because(reason);
            }
        }

        /// <summary>
        /// True (with reason) when the live suite must not run: env
        /// opt-in missing, or Studio/Builder running. Used by the
        /// <see cref="LiveXunitTestCase"/> pre-run check (native
        /// <c>TestSkipped</c> reporting) and by <see cref="EnsureLive"/>
        /// as a belt-and-braces in-body guard.
        /// </summary>
        public static bool TryGetSkipReason(out string reason)
        {
            if (!IsOptedIn())
            {
                reason = "LiveCitect skipped: set " + OptInEnvironmentVariable + "=1 (or " + AlternateOptInEnvironmentVariable + "=1) to run the live Citect suite.";
                return true;
            }

            string running = RunningCitectProcesses();
            if (running != null)
            {
                reason = "LiveCitect skipped: " + running
                    + " is running. Close Citect Studio and Graphics Builder first; "
                    + "COM activation is single-instance and binds to the user session (ADR 0007), "
                    + "and Studio triggers Studio Lockout. The live suite never touches a running session.";
                return true;
            }

            reason = null;
            return false;
        }

        /// <summary>
        /// Ticket #32 Runtime-lane guard: lanes 4-6 target a Runtime
        /// that is ALREADY running (Studio-launched; ADR 0016 Lane C
        /// proves no documented CLI starts Runtime for a named
        /// Project), so the Studio/Builder-closed precondition of
        /// <see cref="TryGetSkipReason"/> is the wrong shape here.
        /// These lanes skip unless the env opt-in is set AND a
        /// Citect32/RuntimeManager process is present. They only ever
        /// read, refuse, or (gate-open lane) write-and-restore one
        /// demo tag; they never start/stop/kill a foreign Runtime.
        /// </summary>
        public static bool TryGetRuntimeLaneSkipReason(out string reason)
        {
            if (!IsOptedIn())
            {
                reason = "LiveCitect skipped: set " + OptInEnvironmentVariable + "=1 (or " + AlternateOptInEnvironmentVariable + "=1) to run the live Citect suite.";
                return true;
            }

            string running = RunningRuntimeProcesses();
            if (running == null)
            {
                reason = "LiveCitect Runtime lane skipped: no Citect32/RuntimeManager process is running. "
                    + "Launch Runtime the documented way (Citect Studio Run on the target Project; "
                    + "ADR 0016 Lane C) and re-run. The lane never starts a foreign Runtime itself.";
                return true;
            }

            reason = null;
            return false;
        }

        private static string RunningRuntimeProcesses()
        {
            var parts = new List<string>();
            parts.AddRange(DescribeProcesses("Citect32", "Citect Runtime Client"));
            parts.AddRange(DescribeProcesses("RuntimeManager", "RuntimeManager"));
            return parts.Count == 0 ? null : string.Join("; ", parts.ToArray());
        }

        /// <summary>
        /// Precise open-by-path blocker text (ticket #17 research): the
        /// Builder COM surface resolves <b>Projects</b> by NAME against
        /// the Builder-visible registry (<c>citect.ini</c> USER root via
        /// <c>ProjectSelect(name)</c> / <c>PageOpen(name, page)</c>); the
        /// <c>CtDraw32.TLB</c> name segment contains no
        /// <c>ProjectOpen</c> (or other path-based open) member, and the
        /// Extensibility help documents none. A project registered only
        /// in the temp <b>Project</b> registry
        /// (<c>CITECHMCP_USER_ROOT</c> override, MASTER.DBF copy) is
        /// therefore invisible to a bridge-launched Builder.
        /// </summary>
        public static string OpenByPathBlocker(string projectName, string step)
        {
            return "LIVE-BLOCKED open-by-path at step '" + step + "': Graphics Builder resolves Project '"
                + projectName + "' by name via ProjectSelect(name)/PageOpen(name, page) against the "
                + "Builder-visible registry (real citect.ini USER root); no ProjectOpen/path member exists "
                + "in CtDraw32.TLB. The temp-root Project is registered only in the temp MASTER.DBF copy "
                + "and cannot be selected without registering it in the real User root (forbidden). "
                + "See ADR 0009.";
        }

        private static string RunningCitectProcesses()
        {
            var parts = new List<string>();
            parts.AddRange(DescribeProcesses("CitectIDE", "Citect Studio"));
            parts.AddRange(DescribeProcesses("CtDraw32", "Graphics Builder"));
            return parts.Count == 0 ? null : string.Join("; ", parts.ToArray());
        }

        private static IEnumerable<string> DescribeProcesses(string processName, string label)
        {
            Process[] processes = Process.GetProcessesByName(processName);
            try
            {
                foreach (Process process in processes)
                {
                    yield return label + " (" + processName + ".exe PID " + process.Id + ")";
                }
            }
            finally
            {
                foreach (Process process in processes)
                {
                    process.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// <c>[LiveFact]</c> (ticket #17): a <see cref="FactAttribute"/>
    /// whose test case checks <see cref="LiveGuard"/> before the test
    /// body runs and reports a native <c>TestSkipped</c> (with the
    /// guard reason) when the live suite must not run. In-body
    /// <c>SkipException.ForSkip</c> throws are not reliably converted
    /// to skips by the pinned runner stack (the
    /// <c>$XunitDynamicSkip$</c> token surfaced as a failure), so the
    /// skip is decided at the test-case boundary instead. Mid-test
    /// live blockers (open-by-path) still use
    /// <see cref="LiveSkip.Because"/> via the in-body guard helpers.
    /// </summary>
    [XunitTestCaseDiscoverer("CitechMcp.Tests.LiveFactDiscoverer", "CitechMcp.Tests")]
    internal sealed class LiveFactAttribute : FactAttribute
    {
    }

    internal sealed class LiveFactDiscoverer : FactDiscoverer
    {
        public LiveFactDiscoverer(IMessageSink diagnosticMessageSink)
            : base(diagnosticMessageSink)
        {
        }

        protected override IXunitTestCase CreateTestCase(
            ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute)
        {
            return new LiveXunitTestCase(
                DiagnosticMessageSink,
                discoveryOptions.MethodDisplayOrDefault(),
                discoveryOptions.MethodDisplayOptionsOrDefault(),
                testMethod);
        }
    }

    internal sealed class LiveXunitTestCase : XunitTestCase
    {
#pragma warning disable CS0618 // parameterless ctor is the de-serializer entry point, per xUnit guidance
        public LiveXunitTestCase()
        {
        }
#pragma warning restore CS0618

        public LiveXunitTestCase(
            IMessageSink diagnosticMessageSink,
            TestMethodDisplay defaultMethodDisplay,
            TestMethodDisplayOptions defaultMethodDisplayOptions,
            ITestMethod testMethod,
            object[] testMethodArguments = null)
            : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod, testMethodArguments)
        {
        }

        public override Task<RunSummary> RunAsync(
            IMessageSink diagnosticMessageSink,
            IMessageBus messageBus,
            object[] constructorArguments,
            ExceptionAggregator aggregator,
            CancellationTokenSource cancellationTokenSource)
        {
            string reason;
            if (LiveGuard.TryGetSkipReason(out reason))
            {
                ITest test = new XunitTest(this, TestMethod.Method.Name);
                messageBus.QueueMessage(new TestStarting(test));
                messageBus.QueueMessage(new TestSkipped(test, reason));
                messageBus.QueueMessage(new TestFinished(test, 0m, string.Empty));
                return Task.FromResult(new RunSummary { Total = 1, Skipped = 1 });
            }

            return base.RunAsync(diagnosticMessageSink, messageBus, constructorArguments, aggregator, cancellationTokenSource);
        }
    }

    /// <summary>
    /// Ticket #32 counterpart of <see cref="LiveFactAttribute"/> for the
    /// Runtime-present lanes (4-6): skips unless
    /// <see cref="LiveGuard.TryGetRuntimeLaneSkipReason"/> passes.
    /// </summary>
    [XunitTestCaseDiscoverer("CitechMcp.Tests.RuntimeLiveFactDiscoverer", "CitechMcp.Tests")]
    internal sealed class RuntimeLiveFactAttribute : FactAttribute
    {
    }

    internal sealed class RuntimeLiveFactDiscoverer : FactDiscoverer
    {
        public RuntimeLiveFactDiscoverer(IMessageSink diagnosticMessageSink)
            : base(diagnosticMessageSink)
        {
        }

        protected override IXunitTestCase CreateTestCase(
            ITestFrameworkDiscoveryOptions discoveryOptions, ITestMethod testMethod, IAttributeInfo factAttribute)
        {
            return new RuntimeLiveXunitTestCase(
                DiagnosticMessageSink,
                discoveryOptions.MethodDisplayOrDefault(),
                discoveryOptions.MethodDisplayOptionsOrDefault(),
                testMethod);
        }
    }

    internal sealed class RuntimeLiveXunitTestCase : XunitTestCase
    {
#pragma warning disable CS0618 // parameterless ctor is the de-serializer entry point, per xUnit guidance
        public RuntimeLiveXunitTestCase()
        {
        }
#pragma warning restore CS0618

        public RuntimeLiveXunitTestCase(
            IMessageSink diagnosticMessageSink,
            TestMethodDisplay defaultMethodDisplay,
            TestMethodDisplayOptions defaultMethodDisplayOptions,
            ITestMethod testMethod,
            object[] testMethodArguments = null)
            : base(diagnosticMessageSink, defaultMethodDisplay, defaultMethodDisplayOptions, testMethod, testMethodArguments)
        {
        }

        public override Task<RunSummary> RunAsync(
            IMessageSink diagnosticMessageSink,
            IMessageBus messageBus,
            object[] constructorArguments,
            ExceptionAggregator aggregator,
            CancellationTokenSource cancellationTokenSource)
        {
            string reason;
            if (LiveGuard.TryGetRuntimeLaneSkipReason(out reason))
            {
                ITest test = new XunitTest(this, TestMethod.Method.Name);
                messageBus.QueueMessage(new TestStarting(test));
                messageBus.QueueMessage(new TestSkipped(test, reason));
                messageBus.QueueMessage(new TestFinished(test, 0m, string.Empty));
                return Task.FromResult(new RunSummary { Total = 1, Skipped = 1 });
            }

            return base.RunAsync(diagnosticMessageSink, messageBus, constructorArguments, aggregator, cancellationTokenSource);
        }
    }

    /// <summary>
    /// Offline proof that the shared production composition factory the
    /// stdio host and the live suite both use registers the full V1
    /// tool set (ticket #17). Runs in the default suite.
    /// </summary>
    public sealed class ProductionCompositionTests
    {
        [Fact]
        public void RegistryContainsAll28V1Tools()
        {
            ToolRegistry registry = ProductionComposition.CreateRegistry();

            // 28 V1 tools plus the 5 additive V2 alarm tools (tickets #20/#21)
            // plus the 3 additive V2 trend tools (ticket #22) plus the 4
            // additive V2 Cicode File tools (ticket #23) plus the 2 additive
            // V2 Graphics lifecycle tools (ticket #26) plus the 3 additive
            // V2 Runtime read-only tools (ticket #29) plus the 2 gated
            // V2 Runtime write tools (ticket #30) plus the 2 additive
            // V2 Runtime lifecycle tools (ticket #31) plus the 3 additive
            // V3 Project Parameter tools (ticket #36) plus the V3
            // cached search tool (ticket #39) plus the additive V3
            // list_starter_styles tool (ticket #38) plus the additive V3
            // configure_computer_setup tool (ticket #40).
            // Issue #72 + #70 (V4.0): + export/import archive + find_tag_references/audit_project (55 -> 59).
            Assert.Equal(65, registry.Definitions.Count);
            string[] names = registry.Definitions.Select(d => d.Name).ToArray();
            Assert.Contains("diagnose_environment", names);
            Assert.Contains("create_project", names);
            Assert.Contains("list_starter_styles", names);
            Assert.Contains("provision_standalone_topology", names);
            Assert.Contains("provision_io_device", names);
            Assert.Contains("bulk_upsert_equipment", names);
            Assert.Contains("bulk_upsert_variable_tags", names);
            Assert.Contains("delete_variable_tags", names);
            Assert.Contains("pack_project", names);
            Assert.Contains("compile_project", names);
            Assert.Contains("list_graphics_library", names);
            Assert.Contains("search_graphics_library", names);
            Assert.Contains("inspect_genie", names);
            Assert.Contains("create_graphics_page", names);
            Assert.Contains("copy_graphics_page", names);
            Assert.Contains("delete_graphics_page", names);
            Assert.Contains("mutate_graphics_page", names);
            Assert.Contains("inspect_graphics_page", names);
            Assert.Contains("preview_graphics_page", names);
            Assert.Contains("list_alarm_categories", names);
            Assert.Contains("upsert_alarm_categories", names);
            Assert.Contains("list_alarms", names);
            Assert.Contains("bulk_upsert_alarms", names);
            Assert.Contains("delete_alarms", names);
            Assert.Contains("list_trends", names);
            Assert.Contains("bulk_upsert_trends", names);
            Assert.Contains("delete_trends", names);
            Assert.Contains("list_parameters", names);
            Assert.Contains("bulk_upsert_parameters", names);
            Assert.Contains("delete_parameters", names);
            Assert.Contains("list_cicode_files", names);
            Assert.Contains("read_cicode_file", names);
            Assert.Contains("write_cicode_file", names);
            Assert.Contains("delete_cicode_file", names);
            Assert.Contains("runtime_status", names);
            Assert.Contains("runtime_read_tags", names);
            Assert.Contains("runtime_capture_screenshot", names);
            Assert.Contains("runtime_write_tag", names);
            Assert.Contains("runtime_call_cicode", names);
            Assert.Contains("runtime_start", names);
            Assert.Contains("runtime_stop", names);
            Assert.Contains("configure_computer_setup", names);
            Assert.Contains("export_project_archive", names);
            Assert.Contains("import_project_archive", names);
        }

        [Fact]
        public void LiveGuardWithoutOptInThrowsSkipWithReason()
        {
            if (LiveGuard.IsOptedIn())
            {
                return; // opt-in run: the guard's behaviour is covered by the LiveCitect tests themselves
            }

            Xunit.Sdk.SkipException ex = Assert.Throws<Xunit.Sdk.SkipException>(delegate { LiveGuard.EnsureLive(); });
            Assert.Contains(LiveGuard.OptInEnvironmentVariable, ex.Message);
        }
    }

    /// <summary>
    /// Ticket #17 live hardening suite (<c>Category=LiveCitect</c>):
    /// end-to-end proof on the canonical machine against a disposable
    /// cloned <b>Project</b> in a TEMP user root (copied
    /// <c>MASTER.DBF</c> registry + the real default Tab starter
    /// <c>.ctz</c> discovered through overridden roots; the real User
    /// root is read-only and never written). Production services and
    /// the real Graphics Builder bridge are composed through
    /// <see cref="ProductionComposition"/> — the same factory
    /// <c>Program.Main</c> hosts.
    ///
    /// Two tests: the DBF-side sequence (diagnose → create → Topology →
    /// IO Device → Equipment → Variable Tags → delete → library
    /// listing), which needs no Builder session, and the Builder
    /// sequence (inspect_genie → create page from a real Template →
    /// mutate → inspect → preview → pack → compile → induced compile
    /// error). Ticket #17 Phase B alt-ini lane: before any
    /// bridge-attached call, the harness copies the real
    /// <c>citect.ini</c> into the temp fixture (only `[CTEDIT] USER`,
    /// `LASTDATABASE`, `LASTDATABASEPATH`, `Logs` redirected —
    /// see <c>PrepareAltIni</c>) and launches
    /// <c>CtDraw32.exe /I"&lt;temp ini&gt;" /e</c> (the launch form
    /// Studio used for the user's session), so the single running
    /// instance auto-opens the temp <b>Project</b> via
    /// `LASTDATABASE` and the unchanged bridge attach-only rule
    /// (ADR 0007) binds to it — no `ProjectSelect` change, no
    /// production-code change. If auto-open does not happen the
    /// test stops there and reports the exact observed state
    /// (selected project + a diagnostic `PageOpen` result). The
    /// launched Builder is never killed by the suite; its PID/ini
    /// are reported for manual close. The suite never creates
    /// anything in the real User root as a fallback.
    /// </summary>
    [Trait("Category", "LiveCitect")]
    public sealed class LiveCitectEndToEndTests : IDisposable
    {
        private const string ProjectName = "Live17Proj";
        private const string ClusterName = "Cluster1";
        private const string ComputerName = "StandaloneServer";
        private const string IoDeviceName = "LiveMemDev";
        private const string EquipmentRoot = "Plant";
        private const string EquipmentChild = "Plant.Area1.Pump01";
        private const string KeptTag = "LiveTag_Run";
        private const string DeletedTag = "LiveTag_TempDelete";
        private const string PageName = "LivePage17";
        private const string BadTagName = "Live17BadTag";
        private const string BadUnitName = "NoSuchUnit_Live17";

        /// <summary>
        /// Concrete <b>Genie</b> candidates statically researched from
        /// the Tab starter chain library <c>Tab_Style_Include\tab_base.ctl</c>
        /// (object-name strings in the library file). Live setup tries
        /// each via <c>inspect_genie</c> in the resolved genie library
        /// until one probes successfully, then reports the chosen name
        /// through test output — the probe is the proof, the list is
        /// only discovery order.
        /// </summary>
        private static readonly string[] GenieCandidates =
        {
            "quick_launch_pad", "arrow_01_down", "arrow_01_right",
            "cicode_large", "cicode_medium", "cicode_small",
            "alarm_banner", "button_frame_01_down", "button_frame_01_up"
        };

        private readonly ITestOutputHelper _output;
        private LiveFixture _fixture;

        public LiveCitectEndToEndTests(ITestOutputHelper output)
        {
            _output = output;
        }

        public void Dispose()
        {
            if (_fixture != null)
            {
                _fixture.Dispose();
                _fixture = null;
            }
        }

        [LiveFact]
        public void Live_DbfSideSequence_CreateTopoTagsDeleteAndLibraryListing()
        {
            LiveGuard.EnsureLive();
            _fixture = new LiveFixture(_output);
            _fixture.RunDbfSideSequence();

            Dictionary<string, object> library = _fixture.ListGraphicsLibrary();
            string templateStyle = _fixture.PickTemplateStyle(library);
            string genieLibrary = _fixture.PickGenieLibrary(library);
            _output.WriteLine("Live library: template style='" + templateStyle + "', genie library='" + genieLibrary + "'.");
            Assert.False(string.IsNullOrEmpty(templateStyle), "No template (.ctt) style found in the clip chain library listing.");
            Assert.False(string.IsNullOrEmpty(genieLibrary), "No genie library (.ctl) found in the library listing.");

            // Physically-present-but-logically-deleted row before Pack.
            RawTagCount counts = _fixture.RawTagCounts(DeletedTag);
            Assert.Equal(1, counts.Total);
            Assert.Equal(1, counts.Deleted);
            Assert.Equal(0, counts.Live);

            // Phase M-revised (ADR 0010): native DBF Pack with NO Builder
            // session running (this lane launched none) must physically
            // remove the logically deleted row — the DBF lane itself
            // proves pack_project needs no COM/Studio.
            Assert.Empty(Process.GetProcessesByName("CtDraw32"));
            Assert.Empty(Process.GetProcessesByName("CitectIDE"));
            ToolResult pack = _fixture.Call("pack_project", Args("project_name", ProjectName));
            Dictionary<string, object> packData = LiveFixture.DataOf(pack);
            int removedRecords = Convert.ToInt32(packData["removed_records"]);
            _output.WriteLine(
                "Live native pack (DBF lane): operation_id=" + Convert.ToString(packData["operation_id"])
                + ", removed_records=" + removedRecords
                + ", removed_indexes=" + Convert.ToInt32(packData["removed_indexes"])
                + ", indexes_rebuilt=[" + string.Join(", ",
                    ((List<object>)packData["indexes_rebuilt"]).Select(Convert.ToString).ToArray()) + "]"
                + ", warnings=[" + string.Join(" ;; ", pack.Warnings.ToArray()) + "]"
                + ", backups=" + ((List<object>)packData["backups"]).Count + ".");
            Assert.True(removedRecords >= 1, "Native pack must remove at least the deleted tag row.");

            // Phase N (ADR 0011): vendor ReIndex rebuilds VARIABLE.NDX
            // (deleted by the tag upsert) as part of pack.
            Assert.True(_fixture.HasVariableNdx(),
                "VARIABLE.NDX must exist again after pack (ReIndex rebuild). Inventory: "
                + _fixture.DescribeProjectNdxInventory());
            _output.WriteLine(
                "Live native pack (DBF lane): VARIABLE.NDX rebuilt; inventory: "
                + _fixture.DescribeProjectNdxInventory() + ".");

            RawTagCount afterPack = _fixture.RawTagCounts(DeletedTag);
            Assert.Equal(0, afterPack.Total);
            Assert.Equal(0, afterPack.Deleted);
            Assert.Equal(0, afterPack.Live);
            _output.WriteLine("Live native pack (DBF lane): deleted-tag raw rows 1 -> 0.");
        }

        [LiveFact]
        public void Live_BuilderSequence_GeniePageMutatePreviewPackCompileAndInducedError()
        {
            LiveGuard.EnsureLive();

            // Phase O restructure: the Phase H hunt session and the
            // G4/G4b/G3 variant matrix are superseded. Smoke coordinates
            // are encoded from Phase I evidence (Example/BOILER/Smoke,
            // probed via the source seam in the post-Example stage
            // below), and clean-compile success is proven FIRST in the
            // G3 Tab-only chain (no Example) before Example artifacts
            // (E2021/E2078) enter the diagnostic baseline. Up to two
            // G3 attempts (Builder spawn timing is nondeterministic;
            // rejected fixtures are disposed, closing only their own
            // ini-verified PIDs).

            string matrix = string.Empty;
            LiveFixture acceptedFixture = null;
            for (int attemptNo = 1; attemptNo <= 2 && acceptedFixture == null; attemptNo++)
            {
                LiveFixture attempt = null;
                try
                {
                    attempt = new LiveFixture(_output, RegistryVariant.MinimalAlignedG3);
                    attempt.RunDbfSideSequence();

                    bool accepted = attempt.AttemptStudioVariant();
                    bool selected = attempt.LastAttemptVerified;
                    matrix += "--- attempt " + attemptNo + ": " + attempt.VariantOutcomeSummary + Environment.NewLine;
                    _output.WriteLine(
                        "G3 attempt " + attemptNo + " accepted=" + accepted + " selectedVerified=" + selected + ".");
                    if (accepted && selected)
                    {
                        acceptedFixture = attempt;
                        break;
                    }

                    attempt.Dispose();
                    attempt = null;
                }
                catch
                {
                    if (attempt != null)
                    {
                        attempt.Dispose();
                    }

                    throw;
                }
            }

            Assert.True(
                acceptedFixture != null,
                "G3 session did not verify ProjectSelected == '" + ProjectName + "'. Attempts:\n" + matrix);
            _fixture = acceptedFixture;

            // Experiment 2: paired Builder launch on the accepted
            // registry (bind-only poll; no bridge attach until verified).
            Assert.True(
                _fixture.LaunchPairedBuilderAndPoll(),
                "Paired Builder launch did not verify ProjectSelected == '" + ProjectName + "'. Matrix:\n"
                + matrix + "\nPaired: " + _fixture.PairedDiagnostic);

            // --- Verify-script Check B (Phase M-revised, ADR 0010): the
            // production bridge sets OptionDisplayPropertiesOnNew=false
            // once per bound session. Read the property from this (32-bit
            // x86) test process's STA invoker BEFORE any bridge-attached
            // call in this session (bind-only polls used separate
            // invokers; this fixture's bridge has not attached yet), then
            // trigger a bridge-attached tool (inspect_genie attaches via
            // ProbeGenieSchema -> EnsureAttachedOnSta) and read again;
            // finally toggle true/false via PropertyPut to prove clean
            // toggling. Session is disposable; suppression left ON. ---
            _fixture.VerifyOptionDisplayPropertiesOnNew();

            Dictionary<string, object> library = _fixture.ListGraphicsLibrary();
            string templateStyle = _fixture.PickTemplateStyle(library);
            string genieLibraryHint = _fixture.PickGenieLibrary(library);
            _output.WriteLine("Live template style='" + templateStyle + "', genie library hint='" + genieLibraryHint + "'.");

            // Phase O: Genie discovery/probing deferred to the
            // post-Example stage (Smoke via source seam, encoded
            // coordinates). The G3 stage places a Symbol only.
            // Phase D bind-not-spawn proof retained: Builder PID
            // identity must be identical before the first
            // bridge-attached tool call (create_graphics_page below)
            // and after it (bridge binds the verified instance).
            List<int> builderPidsBeforeFirstTool = _fixture.CurrentBuilderPids();
            _output.WriteLine(
                "Phase O G3 stage: Genie discovery deferred to post-Example stage; "
                + "Builder PIDs before first tool: ["
                + string.Join(", ", builderPidsBeforeFirstTool.Select(p => p.ToString()).ToArray()) + "].");

            // --- Production explicit-template create test (Phase K Step 1) ---
            ToolResult explicitCreate = _fixture.Call("create_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", PageName,
                "template_name", templateStyle + ".blank@HD1080"));
            _output.WriteLine(
                "Production explicit-template create (\"" + templateStyle + ".blank@HD1080\"): ok="
                + explicitCreate.Ok
                + (explicitCreate.Ok ? string.Empty
                    : " code=" + explicitCreate.Error.WireCode + " message=" + explicitCreate.Error.Message) + ".");
            bool pageCreated = explicitCreate.Ok;
            ToolResult createResult = null;
            if (!pageCreated)
            {
                // Phase J diagnostic combos (harness STA lane), then tool fallback.
                bool diagnosedCreated = _fixture.DiagnosePageNewCombos(templateStyle);
                if (diagnosedCreated)
                {
                    pageCreated = true;
                    _output.WriteLine(
                        "Live page created via PageNew diagnostic combo + PageSaveAs: " + PageName + ".");
                }
            }

            if (!pageCreated)
            {

            // --- Create Graphics Page from a real Template ---
            createResult = _fixture.Call("create_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", PageName,
                "template_name", templateStyle));
            if (!createResult.Ok)
            {
                // Phase H evidence: template enumeration (type=3) does
                // not resolve the own-dir copied .ctt in the minimal
                // registry context (registered-context enumeration is
                // required, as with type-1 Genies). Fall back to the
                // tool's documented blank-page creation and log it.
                _output.WriteLine(
                    "Template-based create failed (" + createResult.Error.WireCode + ": "
                    + createResult.Error.Message + "); retrying blank page creation (documented fallback).");
                createResult = _fixture.Call("create_graphics_page", Args(
                    "project_name", ProjectName,
                    "page_name", PageName));
                _output.WriteLine("Blank-page fallback used (template lane live-unproven in minimal registry).");
            }

            _fixture.RequireBuilderOk(createResult, "create_graphics_page");
            _output.WriteLine("Live page created (template '" + templateStyle + "' attempted): " + PageName + ".");

            } // end tool-create fallback (diagnostic combo did not persist)

            Assert.Equal(builderPidsBeforeFirstTool, _fixture.CurrentBuilderPids());

            // Phase P Step 2: PageNew combo matrix on diagnostic pages
            // (production explicit-template create above already proved
            // the production lane; these raw combos test the template
            // "blank" and blank-path shapes production does not use).
            _fixture.DiagnoseAllPageNewCombos(templateStyle);
            _fixture.RequireBuilderOk(
                _fixture.Call("inspect_graphics_page", Args(
                    "project_name", ProjectName,
                    "page_name", PageName)),
                "inspect_graphics_page(after PageNew combos)");

            // Phase P Step 2 production blank lane: combo evidence
            // (production-blank shape fails DISP_E_EXCEPTION live;
            // help-include-standard persists) led the bridge to adopt
            // the help shape for blank creates. Prove the tool lane.
            ToolResult blankCreate = _fixture.Call("create_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", "Live17Blank"));
            _fixture.RequireBuilderOk(blankCreate, "create_graphics_page(blank)");
            string blankFile = Directory.GetFiles(_fixture.ProjectDirectoryForHunt())
                .FirstOrDefault(f => string.Equals(
                    Path.GetFileNameWithoutExtension(f), "Live17Blank", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Path.GetExtension(f), ".ctg", StringComparison.OrdinalIgnoreCase));
            Assert.True(blankFile != null,
                "Production blank create must persist Live17Blank.ctg (help-shape PageNew).");
            _output.WriteLine("Live production blank create persisted: " + blankFile + ".");

            // --- Primitive mapping (Phase K Step 1, disposable pages) ---
            // Phase M-revised (ADR 0010): Check B above proved the bridge
            // suppressed OptionDisplayPropertiesOnNew at attach, so raw
            // STA draws must now be silent for ALL six primitive types
            // (Phase K: button/line_pipe/ellipse/rectangle opened
            // property-sheet modals). Any modal here = the suppression
            // patch is not taking effect; fail loudly with per-type
            // outcomes instead of silently narrowing the batch.
            _fixture.MapPrimitiveDialogs();
            string[] allPrimitiveTypes = { "text", "number_display", "button", "line_pipe", "ellipse", "rectangle" };
            foreach (string primitiveType in allPrimitiveTypes)
            {
                string outcome;
                Assert.True(
                    _fixture.PrimitiveOutcomes.TryGetValue(primitiveType, out outcome)
                        && string.Equals(outcome, "silent", StringComparison.Ordinal),
                    "Primitive '" + primitiveType + "' must draw silently under OptionDisplayPropertiesOnNew "
                    + "suppression; outcome='" + (outcome ?? "(unmapped)") + "'. All outcomes: "
                    + string.Join("; ", _fixture.PrimitiveOutcomes
                        .Select(pair => pair.Key + "=" + pair.Value).ToArray()) + ".");
            }

            _output.WriteLine("Primitive mapping (patched): all six types silent.");

            // Phase O G3 stage: Symbol placement only (Smoke Genie is
            // probed/placed cross-project in the post-Example stage).
            Dictionary<string, object> firstPlacementOp = Op(
                "kind", "place_symbol", "library_name", "tab_base", "symbol_name", "page_footer",
                "x", 120, "y", 120);

            // Success batch (Phase M-revised): placed object + ALL SIX
            // primitive types. Button/line_pipe/ellipse/rectangle are
            // included unconditionally now that Check B proved modal
            // suppression; a modal here fails the batch honestly.
            var batch1Ops = new List<object> { firstPlacementOp };
            foreach (string primitiveType in allPrimitiveTypes)
            {
                batch1Ops.Add(PrimitiveOp(primitiveType));
            }

            ToolResult batch1 = _fixture.Call("mutate_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", PageName,
                "operations", batch1Ops));
            Dictionary<string, object> batch1Data = _fixture.RequireBuilderOk(batch1, "mutate_graphics_page(place)");
            List<Dictionary<string, object>> applied1 = Rows(batch1Data["applied"]);
            Assert.Equal(batch1Ops.Count, applied1.Count);
            int placedObjectAn = Convert.ToInt32(applied1[0]["an"]);
            var primitiveAns = applied1.Skip(1).Select(row => Convert.ToInt32(row["an"])).ToList();
            Assert.Equal(allPrimitiveTypes.Length, primitiveAns.Count);
            // Ops order: text, number_display, button, line_pipe, ellipse, rectangle.
            // Phase M live evidence: PropertiesDisplayValuePut rejects a
            // rectangle (DISP_E_EXCEPTION) — display-value belongs on the
            // number_display (Phase K targeted the text object). Target
            // number_display for the set_properties ops.
            int setPropsTargetAn = primitiveAns[Array.IndexOf(allPrimitiveTypes, "number_display")];
            int deleteTargetAn = primitiveAns[Array.IndexOf(allPrimitiveTypes, "ellipse")];

            _output.WriteLine(
                "Live placements: placed-object AN=" + placedObjectAn
                + ", primitives [" + string.Join(", ", allPrimitiveTypes) + "] ANs=["
                + string.Join(", ", primitiveAns.Select(an => an.ToString()).ToArray()) + "].");

            var batch2Ops = new List<object>
            {
                Op("kind", "set_properties", "an", setPropsTargetAn,
                    "properties", new Dictionary<string, object>
                    {
                        { "fill_color", 5 },
                        { "visibility", KeptTag },
                        { "display_value", KeptTag }
                    }),
                Op("kind", "set_properties", "an", setPropsTargetAn,
                    "properties", new Dictionary<string, object>
                    {
                        { "display_value", "NoSuchTag_Live17" }
                    })
            };
            batch2Ops.Add(Op("kind", "delete_objects", "ans", new List<object> { deleteTargetAn }));

            ToolResult batch2 = _fixture.Call("mutate_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", PageName,
                "operations", batch2Ops));
            Dictionary<string, object> batch2Data = _fixture.RequireBuilderOk(batch2, "mutate_graphics_page(set_properties+delete)");
            List<object> wiringWarnings = Assert.IsType<List<object>>(batch2Data["warnings"]);
            _output.WriteLine(
                "Live wiring warnings: " + wiringWarnings.Count + " (unresolved-reference op must warn, non-blocking).");
            Assert.Contains(wiringWarnings, w =>
                Convert.ToString(w).IndexOf("NoSuchTag_Live17", StringComparison.Ordinal) >= 0
                || (w is Dictionary<string, object> dict
                    && dict.Values.Any(v => Convert.ToString(v).IndexOf("NoSuchTag_Live17", StringComparison.Ordinal) >= 0)));

            // --- Inspect: live AN enumeration proof + scratch-fidelity
            // record (ticket #4/#14 deferral). The bridge DTO carries
            // AN + class only, so placed-object property fidelity
            // against the FirstPropertyEx parameter list can be
            // recorded (parameter names probed, placed AN/class live)
            // but per-property value fidelity needs attribute reads
            // the bridge does not surface in V1; the standard-field
            // marking is therefore left unchanged on current evidence. ---
            ToolResult inspectResult = _fixture.Call("inspect_graphics_page", Args(
                "project_name", ProjectName, "page_name", PageName));
            Dictionary<string, object> inspectData = _fixture.RequireBuilderOk(inspectResult, "inspect_graphics_page");
            List<Dictionary<string, object>> objects = Rows(inspectData["objects"]);
            List<int> presentAns = objects.Select(o => Convert.ToInt32(o["an"])).ToList();
            _output.WriteLine(
                "Live page objects: " + string.Join(", ",
                    objects.Select(o => "AN " + o["an"] + " (" + Convert.ToString(o["object_type"]) + ")").ToArray())
                + "; G3 stage: Symbol placement (Smoke Genie probed/placed post-Example).");
            Assert.Contains(placedObjectAn, presentAns);
            Assert.Contains(setPropsTargetAn, presentAns);

            // Phase P Step 3: raw display_value acceptance per placed class.
            var anToClass = new Dictionary<int, string>();
            foreach (Dictionary<string, object> obj in objects)
            {
                anToClass[Convert.ToInt32(obj["an"])] = Convert.ToString(obj["object_type"]);
            }

            _fixture.MapDisplayValueAcceptance(anToClass);
            // Every placed primitive except the deleted ellipse must be
            // inspect-visible; the deleted ellipse must be absent.
            foreach (string primitiveType in allPrimitiveTypes)
            {
                int an = primitiveAns[Array.IndexOf(allPrimitiveTypes, primitiveType)];
                if (string.Equals(primitiveType, "ellipse", StringComparison.Ordinal))
                {
                    Assert.DoesNotContain(an, presentAns);
                }
                else
                {
                    Assert.Contains(an, presentAns);
                }
            }

            // --- Preview: live lane provenance + dimensions ---
            ToolResult previewResult = _fixture.Call("preview_graphics_page", Args(
                "project_name", ProjectName, "page_name", PageName));
            Dictionary<string, object> previewData = _fixture.RequireBuilderOk(previewResult, "preview_graphics_page");
            string captureSource = Convert.ToString(previewData["capture_source"]);
            string mime = Convert.ToString(previewData["mime_type"]);
            int width = Convert.ToInt32(previewData["width"]);
            int height = Convert.ToInt32(previewData["height"]);
            _output.WriteLine(
                "Live preview: lane='" + captureSource + "', mime='" + mime + "', "
                + width + "x" + height + ", bytes=" + (previewResult.ImageBytes != null ? previewResult.ImageBytes.Length : 0) + ".");
            Assert.True(
                captureSource == PreviewCaptureSources.ComThumbnail || captureSource == PreviewCaptureSources.ClipboardThumbnail,
                "Unexpected preview lane provenance: '" + captureSource + "'.");
            Assert.True(width > 0 && height > 0, "Preview dimensions must be positive.");
            Assert.NotNull(previewResult.ImageBytes);
            Assert.True(previewResult.ImageBytes.Length > 0, "Preview image bytes must be non-empty.");

            // --- Pack split (Phase M-revised, ADR 0010): native DBF pack
            // needs no Builder and no COM. Close ONLY this fixture's
            // temp-ini Studio+Builder launches (verified), prove zero
            // Citect processes remain, then pack_project: the logically
            // deleted tag row must physically disappear. ---
            _output.WriteLine("NDX inventory before pack: " + _fixture.DescribeProjectNdxInventory() + ".");
            RawTagCount beforePack = _fixture.RawTagCounts(DeletedTag);
            Assert.Equal(1, beforePack.Total);
            Assert.Equal(1, beforePack.Deleted);
            Assert.Equal(0, beforePack.Live);
            _fixture.CloseLaunchedSessionForPack();
            ToolResult packResult = _fixture.Call("pack_project", Args("project_name", ProjectName));
            Dictionary<string, object> packData = _fixture.RequireBuilderOk(packResult, "pack_project(native, session closed)");
            int removedRecords = Convert.ToInt32(packData["removed_records"]);
            _output.WriteLine(
                "Live native pack: operation_id=" + Convert.ToString(packData["operation_id"])
                + ", removed_records=" + removedRecords
                + ", removed_indexes=" + Convert.ToInt32(packData["removed_indexes"])
                + ", indexes_rebuilt=[" + string.Join(", ",
                    ((List<object>)packData["indexes_rebuilt"]).Select(Convert.ToString).ToArray()) + "]"
                + ", warnings=[" + string.Join(" ;; ", packResult.Warnings.ToArray()) + "]"
                + ", packed_files=" + ((List<object>)packData["packed_files"]).Count
                + ", backups=" + ((List<object>)packData["backups"]).Count + ".");
            Assert.True(removedRecords >= 1, "Native pack must remove at least the deleted tag row.");
            Assert.True(_fixture.HasVariableNdx(),
                "VARIABLE.NDX must exist after pack (ADR 0011 ReIndex rebuild). Inventory: "
                + _fixture.DescribeProjectNdxInventory());
            RawTagCount afterPack = _fixture.RawTagCounts(DeletedTag);
            Assert.Equal(0, afterPack.Total);
            Assert.Equal(0, afterPack.Deleted);
            _output.WriteLine("Live native pack: deleted-tag raw rows " + beforePack.Total + " -> " + afterPack.Total + ".");
            _output.WriteLine("NDX inventory after pack: " + _fixture.DescribeProjectNdxInventory() + ".");

            // --- Relaunch the G4 Studio+Builder session for compiles
            // (selection re-verified LIVE17PROJ by the fixture) ---
            _fixture.RelaunchStudioFirstSession();
            _output.WriteLine("NDX inventory after relaunch open: " + _fixture.DescribeProjectNdxInventory() + ".");

            // --- Clean compile (patched bridge waits for CtCmp32 exit;
            // PackCompileService merges Errlog.dbf): success=true and no
            // ERROR/FATAL diagnostics. ---
            DateTime? cleanErrlogBefore = _fixture.ErrlogLastWriteUtc();
            ToolResult compileOk = _fixture.Call("compile_project", Args(
                "project_name", ProjectName, "pack_first", false));
            Dictionary<string, object> compileOkData = _fixture.RequireBuilderOk(compileOk, "compile_project(clean)");
            DateTime? cleanErrlogAfter = _fixture.ErrlogLastWriteUtc();
            List<object> cleanDiagnostics = Assert.IsType<List<object>>(compileOkData["diagnostics"]);
            string cleanRaw = Convert.ToString(compileOkData["raw_text"]) ?? string.Empty;
            _output.WriteLine(
                "Live clean compile: success=" + (bool)compileOkData["success"]
                + ", diagnostics=" + cleanDiagnostics.Count
                + ", errlogMtime " + FormatMtime(cleanErrlogBefore) + " -> " + FormatMtime(cleanErrlogAfter)
                + ", raw_head='" + Head(cleanRaw, 300) + "'."
                + (cleanDiagnostics.Count > 0
                    ? " diagnostics_excerpt: " + DescribeDiagnosticRows(cleanDiagnostics) + "."
                    : string.Empty));
            _output.WriteLine("NDX inventory after clean compile #1: " + _fixture.DescribeProjectNdxInventory() + ".");

            // Phase M F4019 evidence (runs 5-8): Core writes delete stale
            // Phase O stage b precondition: VARIABLE.NDX present (pack
            // rebuilt it, ADR 0011) — compiler must reach validation
            // instead of stopping at the Phase M F4019 index fatal.
            bool variableNdxPresent = _fixture.HasVariableNdx();
            _output.WriteLine(
                "Clean compile precondition: VARIABLE.NDX present=" + variableNdxPresent + ".");

            // Phase O stage b (ADR 0011): in the G3 Tab-only chain (no
            // Example yet) clean compile MUST now succeed: pack rebuilt
            // the missing indexes, so no F4019/F4002 rows, zero blocking
            // diagnostics (warnings such as W1037 allowed), success=true.
            // The success verdict is captured here and asserted at test
            // END (after stage c) so a blocked clean lane still yields
            // induced-delta evidence instead of aborting the sequence —
            // the assertion itself is NOT weakened (Phase O task): any
            // blocking Tab-chain artifacts fail the test with codes.
            Assert.True(variableNdxPresent,
                "VARIABLE.NDX must have been rebuilt by pack (ADR 0011) before clean compile. Inventory: "
                + _fixture.DescribeProjectNdxInventory());
            AssertMtimeAdvanced(cleanErrlogBefore, cleanErrlogAfter, "clean compile");
            Assert.DoesNotContain(cleanDiagnostics, row =>
                string.Equals(CodeOf(row), "F4019", StringComparison.OrdinalIgnoreCase)
                || string.Equals(CodeOf(row), "F4002", StringComparison.OrdinalIgnoreCase));
            bool g3CleanSuccess = (bool)compileOkData["success"]
                && !cleanDiagnostics.Any(HasBlockingSeverity);
            string g3CleanCodes = string.Join(", ",
                cleanDiagnostics.Select(CodeOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            _output.WriteLine(
                "Live G3 clean compile: success=" + (bool)compileOkData["success"]
                + ", diagnostics=" + cleanDiagnostics.Count
                + ", verdictSuccess=" + g3CleanSuccess
                + ", codes=[" + g3CleanCodes + "]: " + DescribeDiagnosticRows(cleanDiagnostics) + ".");
            _output.WriteLine(
                "Live G3 clean compile FULL diagnostics: " + DescribeAllDiagnosticRows(cleanDiagnostics) + ".");

            // --- Stage c (Phase O): append Example, probe + place
            // Smoke, fresh baseline compile, then induced delta ---
            // Close this session's launches (verified), append the
            // Example registration (temp MASTER row + library-level
            // folder + own INCLUDE row, Phase I shape), relaunch, probe
            // Smoke via the source seam, place it cross-project on the
            // existing page, inspect, then take a FRESH baseline compile
            // (success may be false from G4 chain artifacts E2021/E2078 —
            // that diagnostic set is the baseline; no success asserted).
            _fixture.CloseLaunchedSessionForPack();
            _fixture.AppendExampleRegistration();
            _fixture.RelaunchStudioFirstSession();
            _output.WriteLine("NDX inventory after stage-c relaunch: " + _fixture.DescribeProjectNdxInventory() + ".");

            GenieSchema smokeSchema = _fixture.ProbeSmokeViaSeam();
            Assert.True(smokeSchema != null,
                "Smoke probe via source seam must succeed in post-Example context (Example/BOILER/Smoke, Phase I).");
            var smokeSubstitutions = new Dictionary<string, object>();
            foreach (GenieParameter parameter in smokeSchema.Parameters)
            {
                if (parameter == null || string.IsNullOrWhiteSpace(parameter.Name))
                {
                    continue;
                }

                // "Tag" is the standard placement field (Phase I); every
                // other parameter takes its probed default (or KeptTag).
                if (string.Equals(parameter.Name.Trim(), "Tag", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                smokeSubstitutions[parameter.Name] = string.IsNullOrWhiteSpace(parameter.DefaultValue)
                    ? KeptTag
                    : parameter.DefaultValue;
            }

            _output.WriteLine(
                "Stage-c Smoke probed: parameters=["
                + string.Join(", ", smokeSchema.Parameters.Select(p => p.Name).ToArray())
                + "], substitutions=[" + string.Join(", ", smokeSubstitutions.Keys.ToArray()) + "].");

            ToolResult placeSmoke = _fixture.Call("mutate_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", PageName,
                "operations", new List<object>
                {
                    Op("kind", "place_genie", "library_name", "BOILER",
                        "library_project_name", "Example", "genie_name", "Smoke",
                        "x", 120, "y", 120, "substitutions", smokeSubstitutions)
                }));
            Dictionary<string, object> smokeData = _fixture.RequireBuilderOk(placeSmoke, "mutate_graphics_page(place Smoke)");
            int smokeAn = Convert.ToInt32(Rows(smokeData["applied"])[0]["an"]);
            _output.WriteLine("Live Smoke placement (post-Example): AN=" + smokeAn + ".");

            ToolResult inspectStageC = _fixture.Call("inspect_graphics_page", Args(
                "project_name", ProjectName, "page_name", PageName));
            Dictionary<string, object> inspectStageCData = _fixture.RequireBuilderOk(inspectStageC, "inspect_graphics_page(stage-c)");
            List<int> presentAnsStageC = Rows(inspectStageCData["objects"]).Select(o => Convert.ToInt32(o["an"])).ToList();
            Assert.Contains(smokeAn, presentAnsStageC);

            // Phase P Step 3: Smoke (Genie) display_value acceptance, raw STA.
            _fixture.MapDisplayValueAcceptance(
                new Dictionary<int, string> { { smokeAn, "SmokeGenie" } });

            DateTime? baselineErrlogBefore = _fixture.ErrlogLastWriteUtc();
            ToolResult baselineCompile = _fixture.Call("compile_project", Args(
                "project_name", ProjectName, "pack_first", false));
            Dictionary<string, object> baselineData = _fixture.RequireBuilderOk(baselineCompile, "compile_project(stage-c baseline)");
            DateTime? baselineErrlogAfter = _fixture.ErrlogLastWriteUtc();
            List<object> baselineDiagnostics = Assert.IsType<List<object>>(baselineData["diagnostics"]);
            _output.WriteLine(
                "Stage-c baseline compile: success=" + (bool)baselineData["success"]
                + ", diagnostics=" + baselineDiagnostics.Count
                + ", codes=[" + string.Join(", ", baselineDiagnostics.Select(CodeOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()) + "]"
                + ": " + DescribeDiagnosticRows(baselineDiagnostics) + ".");
            AssertMtimeAdvanced(baselineErrlogBefore, baselineErrlogAfter, "stage-c baseline compile");
            var stageCBaselineKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object row in baselineDiagnostics)
            {
                stageCBaselineKeys.Add(DiagnosticKeyOf(row));
            }

            // Induced delta: append bad rows raw (keep rebuilt
            // VARIABLE.NDX), compile again, require NEW diagnostics
            // vs the post-Example baseline carrying an induced token
            // (Phase O fix 1: E2015 "Bad raw data type" {INVALIDTYPE99}
            // is the observed live signal for the bad-TYPE row).
            _fixture.AppendBadTagRowViaEngine(removeVariableNdx: false);
            _output.WriteLine("NDX inventory after induced append: " + _fixture.DescribeProjectNdxInventory() + ".");
            DateTime? inducedErrlogBefore = _fixture.ErrlogLastWriteUtc();
            ToolResult compileBad = _fixture.Call("compile_project", Args(
                "project_name", ProjectName, "pack_first", false));
            Dictionary<string, object> compileBadData = _fixture.RequireBuilderOk(compileBad, "compile_project(induced-unit-row)");
            DateTime? inducedErrlogAfter = _fixture.ErrlogLastWriteUtc();
            List<object> inducedDiagnostics = Assert.IsType<List<object>>(compileBadData["diagnostics"]);
            List<object> newDiagnostics = inducedDiagnostics
                .Where(row => !stageCBaselineKeys.Contains(DiagnosticKeyOf(row)))
                .ToList();
            _output.WriteLine(
                "Live induced compile (UNIT row, post-Example baseline): success=" + (bool)compileBadData["success"]
                + ", diagnostics=" + inducedDiagnostics.Count + ", newVsBaseline=" + newDiagnostics.Count
                + ", errlogMtime " + FormatMtime(inducedErrlogBefore) + " -> " + FormatMtime(inducedErrlogAfter) + "."
                + " new_rows: " + DescribeDiagnosticRows(newDiagnostics) + ".");
            AssertMtimeAdvanced(inducedErrlogBefore, inducedErrlogAfter, "induced-unit-row compile");

            // Phase O fix 1: observed live signal for the induced rows is
            // E2015 "Bad raw data type" with context {INVALIDTYPE99} —
            // the compiler does not echo the unit/tag names there. Any
            // token counts, still gated on new-vs-baseline membership.
            string[] inducedTokens = { BadUnitName, BadTagName, "Live17BadType", "INVALIDTYPE99", "E2015", "Bad raw data type" };
            bool inducedReference = newDiagnostics.Any(row =>
            {
                var dict = row as Dictionary<string, object>;
                string text = dict == null
                    ? Convert.ToString(row)
                    : string.Join("|", dict.Values.Select(Convert.ToString).ToArray());
                return inducedTokens.Any(token => text.Contains(token));
            });
            Assert.False((bool)compileBadData["success"],
                "Induced compile must fail. Baseline: " + DescribeDiagnosticRows(baselineDiagnostics)
                + ". Induced: " + DescribeDiagnosticRows(inducedDiagnostics) + ".");
            Assert.True(inducedReference,
                "Induced compile must add NEW diagnostics carrying an induced token "
                + "(" + string.Join(", ", inducedTokens) + "). "
                + "New rows: " + DescribeDiagnosticRows(newDiagnostics)
                + ". All induced: " + DescribeDiagnosticRows(inducedDiagnostics) + ".");
            _output.WriteLine("Induced compile rejected by class: bad-unit-row (E2015 delta vs post-Example baseline).");

            // Phase O deferred verdict (see stage-b note): G3 clean
            // success is asserted only after stage-c evidence is captured.
            Assert.True(g3CleanSuccess,
                "G3 clean compile must succeed (Tab-only chain, indexes rebuilt, zero blocking). "
                + "Codes: " + g3CleanCodes + ". Diagnostics: " + DescribeDiagnosticRows(cleanDiagnostics)
                + ". Raw: " + cleanRaw);
        }


        // --------------------------------------------------------------
        // Ticket #32 V2 live lanes (1)-(6). Lanes 1-3 are [LiveFact]
        // (Studio/Builder-closed guard, temp Studio-first session);
        // lanes 4-6 are [RuntimeLiveFact] (a Studio-launched Runtime
        // is already serving; see LiveGuard.TryGetRuntimeLaneSkipReason).
        // --------------------------------------------------------------

        /// <summary>
        /// Shared G3/G4-style opening (existing builder lane pattern):
        /// up to two MinimalAlignedG3 attempts (DBF sequence, then
        /// Studio-first temp-ini launch), returning the fixture whose
        /// session verified ProjectSelected == Live17Proj and whose
        /// paired Builder poll verified the same. Session left OPEN.
        /// </summary>
        private LiveFixture EstablishVerifiedG3Fixture()
        {
            string matrix = string.Empty;
            for (int attemptNo = 1; attemptNo <= 2; attemptNo++)
            {
                LiveFixture attempt = null;
                try
                {
                    attempt = new LiveFixture(_output, RegistryVariant.MinimalAlignedG3);
                    attempt.RunDbfSideSequence();
                    bool accepted = attempt.AttemptStudioVariant();
                    bool selected = attempt.LastAttemptVerified;
                    matrix += "--- attempt " + attemptNo + ": " + attempt.VariantOutcomeSummary + Environment.NewLine;
                    _output.WriteLine(
                        "EstablishG3 attempt " + attemptNo + " accepted=" + accepted + " selectedVerified=" + selected + ".");
                    if (accepted && selected)
                    {
                        Assert.True(
                            attempt.LaunchPairedBuilderAndPoll(),
                            "Paired Builder launch did not verify ProjectSelected == '" + ProjectName
                            + "'. Matrix:\n" + matrix + "\nPaired: " + attempt.PairedDiagnostic);
                        return attempt;
                    }

                    attempt.Dispose();
                    attempt = null;
                }
                catch
                {
                    if (attempt != null)
                    {
                        attempt.Dispose();
                    }

                    throw;
                }
            }

            Assert.Fail(
                "G3 session did not verify ProjectSelected == '" + ProjectName + "'. Attempts:\n" + matrix);
            return null;
        }

        /// <summary>compile_project(pack_first:false) with verbatim diagnostic output; returns the data dict.</summary>
        private Dictionary<string, object> CompileLive(string label)
        {
            ToolResult compile = _fixture.Call("compile_project", Args(
                "project_name", ProjectName, "pack_first", false));
            Dictionary<string, object> data = _fixture.RequireBuilderOk(compile, "compile_project(" + label + ")");
            List<object> diagnostics = Assert.IsType<List<object>>(data["diagnostics"]);
            _output.WriteLine(
                "Live compile [" + label + "]: success=" + (bool)data["success"]
                + ", diagnostics=" + diagnostics.Count
                + ", raw_head='" + Head(Convert.ToString(data["raw_text"]) ?? string.Empty, 200) + "'."
                + " diagnostics_verbatim: " + DescribeAllDiagnosticRows(diagnostics) + ".");
            return data;
        }

        private void AssertCleanCompile(Dictionary<string, object> data, string label)
        {
            List<object> diagnostics = Assert.IsType<List<object>>(data["diagnostics"]);
            Assert.True((bool)data["success"],
                "Compile [" + label + "] must succeed. Diagnostics: " + DescribeAllDiagnosticRows(diagnostics));
            Assert.DoesNotContain(diagnostics, HasBlockingSeverity);
        }

        private static string FlattenValue(object value)
        {
            if (value == null)
            {
                return "(null)";
            }

            var dict = value as Dictionary<string, object>;
            if (dict != null)
            {
                return "{" + string.Join(", ", dict.Select(pair => pair.Key + "=" + FlattenValue(pair.Value)).ToArray()) + "}";
            }

            var list = value as System.Collections.IEnumerable;
            if (list != null && !(value is string))
            {
                var parts = new List<string>();
                foreach (object item in list)
                {
                    parts.Add(FlattenValue(item));
                }

                return "[" + string.Join(", ", parts.ToArray()) + "]";
            }

            return Convert.ToString(value);
        }

        private static string DescribeToolError(ToolResult result)
        {
            if (result.Ok || result.Error == null)
            {
                return "(ok)";
            }

            return result.Error.WireCode + ": " + result.Error.Message
                + " | details=" + FlattenValue(result.Error.Details);
        }

        private static void AssertPngWithDims(byte[] bytes, int expectedWidth, int expectedHeight, string label)
        {
            Assert.True(bytes != null && bytes.Length > 24, label + ": image bytes missing/too small.");
            Assert.Equal((byte)0x89, bytes[0]);
            Assert.Equal((byte)'P', bytes[1]);
            Assert.Equal((byte)'N', bytes[2]);
            Assert.Equal((byte)'G', bytes[3]);
            int width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            int height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
            Assert.Equal(expectedWidth, width);
            Assert.Equal(expectedHeight, height);
        }

        /// <summary>
        /// Decodability/dimension proof for either image lane encoding:
        /// PNG (IHDR, full-window + runtime screenshot lanes) or BMP
        /// (COM thumbnail lane returns BMP bytes, ticket #32 live
        /// evidence: first byte 'B' where PNG magic was assumed).
        /// </summary>
        private static void AssertImageWithDims(byte[] bytes, int expectedWidth, int expectedHeight, string label)
        {
            Assert.True(bytes != null && bytes.Length > 24, label + ": image bytes missing/too small.");
            if (bytes[0] == (byte)0x89 && bytes[1] == (byte)'P' && bytes[2] == (byte)'N' && bytes[3] == (byte)'G')
            {
                AssertPngWithDims(bytes, expectedWidth, expectedHeight, label + " (png)");
                return;
            }

            if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            {
                int width = bytes[18] | (bytes[19] << 8) | (bytes[20] << 16) | (bytes[21] << 24);
                int height = bytes[22] | (bytes[23] << 8) | (bytes[24] << 16) | (bytes[25] << 24);
                Assert.Equal(expectedWidth, width);
                Assert.Equal(expectedHeight, Math.Abs(height));
                return;
            }

            Assert.Fail(label + ": unrecognized image magic 0x" + bytes[0].ToString("X2")
                + " 0x" + bytes[1].ToString("X2") + " (expected PNG or BMP).");
        }

        private static string FileSha256(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
            }
        }

        private static string EnvOrDefault(string name, string defaultValue)
        {
            string value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();
        }

        private static List<int> RuntimePids()
        {
            var pids = new List<int>();
            foreach (string processName in new[] { "Citect32", "RuntimeManager" })
            {
                foreach (Process process in Process.GetProcessesByName(processName))
                {
                    pids.Add(process.Id);
                    process.Dispose();
                }
            }

            pids.Sort();
            return pids;
        }

        /// <summary>
        /// Lane 1+2 (ticket #32): alarms/categories/trends/Cicode loop
        /// on the G3 temp Project with the session CLOSED for every DBF
        /// write (Studio Lockout), Studio-first relaunch only to
        /// compile. Clean compile first (success, no ERROR/FATAL), then
        /// induced errors: a syntax-broken .ci (diagnostic table=file,
        /// record=line from E_CONTEXT Line[N], ADR 0015 Lane E) and a
        /// plain-identifier trend EXPR to a missing tag (tool refusal
        /// verbatim, then raw-appended so the compiler itself must
        /// surface it). Fixes only via MCP tools; final compile clean.
        /// </summary>
        [LiveFact]
        public void Live_V2_AlarmsTrendsCicodeLoop_CompileAndInducedDiagnostics()
        {
            LiveGuard.EnsureLive();
            _fixture = EstablishVerifiedG3Fixture();

            // Session closed for all DBF/Cicode writes below.
            _fixture.CloseLaunchedSessionForPack();

            string customCategory = null;
            const string digAlarm = "Live32DigAlm";
            const string anaAlarm = "Live32AnaAlm";
            const string advAlarm = "Live32AdvAlm";
            const string trendPlain = "Live32TrendPlain";
            const string trendExpr = "Live32TrendExpr";
            const string trendBad = "Live32TrendBad";
            const string missingTag = "Live32MissingTag";
            const string ciFile = "Live32Loop.ci";

            // Custom category via tool; log_device taken from the
            // project's own first category row (no invented device).
            ToolResult catList = _fixture.Call("list_alarm_categories", Args("project_name", ProjectName));
            List<Dictionary<string, object>> catRows = Rows(LiveFixture.DataOf(catList)["categories"]);
            string logDevice = catRows
                .Select(row => Convert.ToString(row["log_device"]))
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            if (string.IsNullOrWhiteSpace(logDevice))
            {
                logDevice = "AlarmDisk";
            }

            _output.WriteLine("V2 lane1: existing log_device='" + logDevice + "' from " + catRows.Count + " category row(s).");

            // Ticket #32 live evidence: the compiler requires INTEGER
            // category names (E2006 "Bad integer value" for a text name
            // such as LIVE32CAT; shipped categories are 0..4/255). Pick
            // the first unused numeric name starting at 32.
            var existingCategoryNames = new HashSet<string>(
                catRows.Select(row => Convert.ToString(row["name"])), StringComparer.OrdinalIgnoreCase);
            int categoryNumber = 32;
            while (existingCategoryNames.Contains(categoryNumber.ToString(CultureInfo.InvariantCulture)))
            {
                categoryNumber++;
            }

            customCategory = categoryNumber.ToString(CultureInfo.InvariantCulture);
            _output.WriteLine("V2 lane1: custom category name='" + customCategory + "' (numeric, compiler-required).");
            ToolResult catUpsert = _fixture.Call("upsert_alarm_categories", Args(
                "project_name", ProjectName,
                "categories", new List<object>
                {
                    Args("name", customCategory, "priority", 5, "log_device", logDevice,
                        "display_format", "{TAG} live32", "comment", "ticket32 live category",
                        "ack_on_color", "AlmAckOn_Set1", "log_on", true, "show_alarm", "TRUE")
                }));
            Dictionary<string, object> catData = LiveFixture.DataOf(catUpsert);
            _output.WriteLine(
                "V2 lane1 upsert_alarm_categories: created=["
                + string.Join(", ", ((List<object>)catData["created"]).Select(Convert.ToString).ToArray()) + "].");
            Assert.Contains(customCategory, ((List<object>)catData["created"]).Select(Convert.ToString).ToArray());

            // Digital (plain var_a), analog (plain var), advanced
            // (expression-shaped expr) alarms in one bulk upsert.
            // Items are alarm-unique (E2138 live evidence: equip+item
            // must not duplicate the tag's equip+item "Run").
            ToolResult alarms = _fixture.Call("bulk_upsert_alarms", Args(
                "project_name", ProjectName,
                "alarms", new List<object>
                {
                    Args("name", digAlarm, "type", "digital", "display_name", "Live32 Digital",
                        "var_a", KeptTag, "category", customCategory, "cluster", ClusterName,
                        "equipment", EquipmentChild, "item", "Live32Dig", "comment", "ticket32 digital"),
                    Args("name", anaAlarm, "type", "analog", "display_name", "Live32 Analog",
                        "var", KeptTag, "setpoint", "50", "high_high", "95", "high", "80",
                        "low", "15", "low_low", "1",
                        "category", customCategory, "cluster", ClusterName,
                        "equipment", EquipmentChild, "item", "Live32Ana", "comment", "ticket32 analog"),
                    Args("name", advAlarm, "type", "advanced", "display_name", "Live32 Advanced",
                        "expr", KeptTag + " > 0",
                        "category", customCategory, "cluster", ClusterName,
                        "equipment", EquipmentChild, "item", "Live32Adv", "comment", "ticket32 advanced")
                }));
            Dictionary<string, object> alarmData = LiveFixture.DataOf(alarms);
            _output.WriteLine(
                "V2 lane1 bulk_upsert_alarms: created=["
                + string.Join(", ", ((List<object>)alarmData["created"]).Select(Convert.ToString).ToArray()) + "]"
                + ", warnings=[" + string.Join(" ;; ", alarms.Warnings.ToArray()) + "].");

            // Trends: plain-identifier EXPR (strict) + expression EXPR/TRIG.
            ToolResult trends = _fixture.Call("bulk_upsert_trends", Args(
                "project_name", ProjectName,
                "trends", new List<object>
                {
                    Args("name", trendPlain, "expr", KeptTag, "sample_period", "00:00:02",
                        "period", "24:00:00", "type", "TRN_PERIODIC", "cluster", ClusterName,
                        "equipment", EquipmentChild, "comment", "ticket32 plain trend"),
                    Args("name", trendExpr, "expr", KeptTag + " * 1.8 + 32", "trig", KeptTag + " > 90",
                        "sample_period", "00:00:02", "period", "24:00:00", "type", "TRN_PERIODIC",
                        "cluster", ClusterName, "equipment", EquipmentChild, "comment", "ticket32 expr trend")
                }));
            Dictionary<string, object> trendData = LiveFixture.DataOf(trends);
            _output.WriteLine(
                "V2 lane1 bulk_upsert_trends: created=["
                + string.Join(", ", ((List<object>)trendData["created"]).Select(Convert.ToString).ToArray()) + "]"
                + ", warnings=[" + string.Join(" ;; ", trends.Warnings.ToArray()) + "].");

            // Lane 2 valid Cicode (a function using a tag), cost: session closed.
            string validCi =
                "INT FUNCTION Live32Fn()\r\n" +
                "\tINT x32;\r\n" +
                "\tx32 = " + KeptTag + ";\r\n" +
                "\tRETURN x32;\r\n" +
                "END\r\n";
            ToolResult ciWrite = _fixture.Call("write_cicode_file", Args(
                "project_name", ProjectName, "filename", ciFile, "content", validCi));
            Dictionary<string, object> ciData = LiveFixture.DataOf(ciWrite);
            _output.WriteLine(
                "V2 lane2 write_cicode_file(valid): file='" + ciData["filename"]
                + "', bytes_written=" + ciData["bytes_written"] + ", overwritten=" + ciData["overwritten"] + ".");

            // Native pack rebuilds indexes deleted by the writes (ADR 0011).
            ToolResult pack = _fixture.Call("pack_project", Args("project_name", ProjectName));
            Dictionary<string, object> packData = LiveFixture.DataOf(pack);
            _output.WriteLine(
                "V2 lane1 pack: removed_records=" + Convert.ToInt32(packData["removed_records"])
                + ", indexes_rebuilt=[" + string.Join(", ",
                    ((List<object>)packData["indexes_rebuilt"]).Select(Convert.ToString).ToArray()) + "].");

            _fixture.RelaunchStudioFirstSession();
            AssertCleanCompile(CompileLive("lane1+2 clean"), "lane1+2 clean");

            // ---- Induced errors (session closed again) ----
            _fixture.CloseLaunchedSessionForPack();

            // (ii-a) Tool-level strict refusal: plain-identifier trend
            // EXPR to a missing tag must fail validation naming the tag.
            ToolResult trendRefusal = _fixture.Call("bulk_upsert_trends", Args(
                "project_name", ProjectName,
                "trends", new List<object>
                {
                    Args("name", trendBad, "expr", missingTag, "sample_period", "00:00:02",
                        "period", "24:00:00", "type", "TRN_PERIODIC", "cluster", ClusterName,
                        "comment", "ticket32 induced missing-tag trend")
                }));
            _output.WriteLine("V2 lane1 induced trend tool refusal (verbatim): " + DescribeToolError(trendRefusal) + ".");
            Assert.False(trendRefusal.Ok, "Plain missing-tag trend EXPR must be refused by the tool.");
            Assert.Contains(missingTag, DescribeToolError(trendRefusal));

            // (ii-b) Raw-append the same trend row (temp copy only) so
            // the compiler itself must surface the missing tag.
            _fixture.AppendBadTrendRowViaEngine(trendBad, missingTag);
            LiveFixture.DataOf(_fixture.Call("pack_project", Args("project_name", ProjectName)));

            // (i) Break the .ci via overwrite; error token on line 4.
            string badCi =
                "INT FUNCTION Live32Fn()\r\n" +
                "\tINT x32;\r\n" +
                "\tx32 = " + KeptTag + ";\r\n" +
                "\tx32 = ((1 + {;}\r\n" +
                "\tRETURN x32;\r\n" +
                "END\r\n";
            _output.WriteLine("V2 lane2 bad .ci content (line 4 carries the syntax error):\n" + badCi);
            ToolResult ciBad = _fixture.Call("write_cicode_file", Args(
                "project_name", ProjectName, "filename", ciFile, "content", badCi, "overwrite", true));
            LiveFixture.DataOf(ciBad);
            _output.WriteLine("V2 lane2 write_cicode_file(bad, overwrite:true) ok; backups=" + FlattenValue(LiveFixture.DataOf(ciBad)["backups"]) + ".");

            _fixture.RelaunchStudioFirstSession();
            Dictionary<string, object> badCompile = CompileLive("lane1+2 induced");
            List<object> badDiagnostics = Assert.IsType<List<object>>(badCompile["diagnostics"]);
            Assert.False((bool)badCompile["success"],
                "Induced compile must fail. Diagnostics: " + DescribeAllDiagnosticRows(badDiagnostics));

            // ADR 0015 Lane E shape: table = <file>.ci path-ish, record = line 4.
            bool ciLineDiagnostic = badDiagnostics.Any(row =>
            {
                var dict = row as Dictionary<string, object>;
                string table = dict == null ? string.Empty : (Convert.ToString(DictValue(dict, "table")) ?? string.Empty);
                string record = dict == null ? string.Empty : (Convert.ToString(DictValue(dict, "record")) ?? string.Empty);
                return table.IndexOf(ciFile, StringComparison.OrdinalIgnoreCase) >= 0
                    && string.Equals(record.Trim(), "4", StringComparison.Ordinal);
            });
            Assert.True(ciLineDiagnostic,
                "Induced .ci compile must surface a diagnostic with table naming '" + ciFile
                + "' and record='4' (line from E_CONTEXT Line[4]). Diagnostics: "
                + DescribeAllDiagnosticRows(badDiagnostics));

            string rawCiRows = _fixture.DumpRawErrlogCiRows();
            _output.WriteLine("V2 lane2 raw Errlog .ci rows (verbatim): " + rawCiRows);
            Assert.Contains("Line[4]", rawCiRows);

            // The raw-appended missing-tag trend is present in this
            // compile too, but a trend diagnostic is NOT asserted here:
            // the .ci FATAL (F4028) may mask trend validation. The
            // structured diagnostic for this class is the tool refusal
            // asserted verbatim above. A trend-only induced compile
            // follows after the valid .ci is restored.
            _output.WriteLine(
                "V2 lane1 note: trend token '" + missingTag + "'/'" + trendBad + "' in induced-.ci compile diagnostics = "
                + badDiagnostics.Any(row =>
                {
                    var dict = row as Dictionary<string, object>;
                    string text = dict == null
                        ? Convert.ToString(row)
                        : string.Join("|", dict.Values.Select(Convert.ToString).ToArray());
                    return text.IndexOf(missingTag, StringComparison.OrdinalIgnoreCase) >= 0
                        || text.IndexOf(trendBad, StringComparison.OrdinalIgnoreCase) >= 0;
                }) + " (not asserted in this compile; see trend-only compile below).");

            // ---- Trend-only induced compile (valid .ci restored) ----
            _fixture.CloseLaunchedSessionForPack();
            LiveFixture.DataOf(_fixture.Call("write_cicode_file", Args(
                "project_name", ProjectName, "filename", ciFile, "content", validCi, "overwrite", true)));
            _output.WriteLine("V2 lane2: valid Cicode restored via write_cicode_file(overwrite:true) for trend-only compile.");
            _fixture.RelaunchStudioFirstSession();
            Dictionary<string, object> trendOnlyCompile = CompileLive("lane1 trend-only induced");
            List<object> trendOnlyDiagnostics = Assert.IsType<List<object>>(trendOnlyCompile["diagnostics"]);
            bool trendOnlyDiagnostic = trendOnlyDiagnostics.Any(row =>
            {
                var dict = row as Dictionary<string, object>;
                string text = dict == null
                    ? Convert.ToString(row)
                    : string.Join("|", dict.Values.Select(Convert.ToString).ToArray());
                return text.IndexOf(missingTag, StringComparison.OrdinalIgnoreCase) >= 0
                    || text.IndexOf(trendBad, StringComparison.OrdinalIgnoreCase) >= 0;
            });
            bool trendOnlySuccess = (bool)trendOnlyCompile["success"];
            _output.WriteLine(
                "V2 lane1 trend-only induced verdict: compileSuccess=" + trendOnlySuccess
                + ", diagnosticMentionsTagOrTrend=" + trendOnlyDiagnostic
                + ". If success=true the compiler accepts an unknown plain trend EXPR silently and the "
                + "structured diagnostic for this class is the tool refusal asserted above (recorded finding).");
            Assert.True(trendOnlySuccess || trendOnlyDiagnostic,
                "Trend-only induced compile must either fail naming the tag/trend or be recorded "
                + "verbatim as compiler-accepted. Diagnostics: " + DescribeAllDiagnosticRows(trendOnlyDiagnostics));

            // ---- Fixes via MCP tools only ----
            _fixture.CloseLaunchedSessionForPack();
            LiveFixture.DataOf(_fixture.Call("bulk_upsert_trends", Args(
                "project_name", ProjectName,
                "trends", new List<object> { Args("name", trendBad, "expr", KeptTag) })));
            _output.WriteLine("V2 lane1 fix: trend '" + trendBad + "' EXPR corrected to '" + KeptTag + "' via bulk_upsert_trends.");
            LiveFixture.DataOf(_fixture.Call("write_cicode_file", Args(
                "project_name", ProjectName, "filename", ciFile, "content", validCi, "overwrite", true)));
            _output.WriteLine("V2 lane2 fix: valid Cicode restored via write_cicode_file(overwrite:true).");
            LiveFixture.DataOf(_fixture.Call("pack_project", Args("project_name", ProjectName)));

            _fixture.RelaunchStudioFirstSession();
            AssertCleanCompile(CompileLive("lane1+2 after-fix"), "lane1+2 after-fix");
        }

        /// <summary>
        /// Lane 3 (ticket #32): graphics lifecycle + full-res preview +
        /// rich inspection in the verified Studio-first temp session.
        /// Delete runs with the session closed (delete_graphics_page is
        /// the coordinated Core fallback and correctly takes Studio
        /// Lockout while Studio runs); copy/create/mutate/inspect/
        /// preview run in-session. Smoke joins post-Example (existing
        /// fixture stage) so the inspected page carries Text +
        /// SquareV3 + Button + Smoke placements.
        /// </summary>
        [LiveFact]
        public void Live_V2_GraphicsLifecycleFullResPreviewAndRichInspect()
        {
            LiveGuard.EnsureLive();
            _fixture = EstablishVerifiedG3Fixture();

            const string mainPage = "Live32Main";
            const string copyPage = "Live32Copy";
            const string scratchPage = "Live32Scratch";

            Dictionary<string, object> library = _fixture.ListGraphicsLibrary();
            string templateStyle = _fixture.PickTemplateStyle(library);
            Assert.False(string.IsNullOrEmpty(templateStyle), "No template style found in library listing.");
            _output.WriteLine("V2 lane3 template style='" + templateStyle + "'.");

            // Create main page style-only first; documented fallbacks
            // (explicit template form, then blank) only if style-only
            // fails live, with the lane used reported verbatim.
            ToolResult createMain = _fixture.Call("create_graphics_page", Args(
                "project_name", ProjectName, "page_name", mainPage, "template_name", templateStyle));
            string createLane = "style-only";
            if (!createMain.Ok)
            {
                _output.WriteLine(
                    "V2 lane3 style-only create failed (verbatim): " + DescribeToolError(createMain)
                    + "; trying explicit template form.");
                createMain = _fixture.Call("create_graphics_page", Args(
                    "project_name", ProjectName, "page_name", mainPage,
                    "template_name", templateStyle + ".blank@HD1080"));
                createLane = "explicit-template";
            }

            if (!createMain.Ok)
            {
                _output.WriteLine(
                    "V2 lane3 explicit-template create failed (verbatim): " + DescribeToolError(createMain)
                    + "; trying blank create.");
                createMain = _fixture.Call("create_graphics_page", Args(
                    "project_name", ProjectName, "page_name", mainPage));
                createLane = "blank";
            }

            _fixture.RequireBuilderOk(createMain, "create_graphics_page(main)");
            _output.WriteLine("V2 lane3 main page created via lane='" + createLane + "': " + mainPage + ".");

            // Copy (COM PageOpen+PageSaveAs), then mutate the copy.
            ToolResult copy = _fixture.Call("copy_graphics_page", Args(
                "project_name", ProjectName, "source_page_name", mainPage, "target_page_name", copyPage));
            Dictionary<string, object> copyData = _fixture.RequireBuilderOk(copy, "copy_graphics_page");
            _output.WriteLine("V2 lane3 copy_graphics_page: " + FlattenValue(copyData["backups"]) + " backups.");

            ToolResult listed = _fixture.Call("list_graphics_pages", Args("project_name", ProjectName));
            List<string> listedNames = Rows(LiveFixture.DataOf(listed)["pages"])
                .Select(row => Convert.ToString(row["name"])).ToList();
            Assert.Contains(mainPage, listedNames);
            Assert.Contains(copyPage, listedNames);
            _output.WriteLine("V2 lane3 list_graphics_pages contains main+copy: [" + string.Join(", ", listedNames.ToArray()) + "].");

            var mutateOps = new List<object>
            {
                PrimitiveOp("text"),
                PrimitiveOp("rectangle"),
                PrimitiveOp("button")
            };
            ToolResult mutate = _fixture.Call("mutate_graphics_page", Args(
                "project_name", ProjectName, "page_name", copyPage, "operations", mutateOps));
            Dictionary<string, object> mutateData = _fixture.RequireBuilderOk(mutate, "mutate_graphics_page(copy primitives)");
            List<Dictionary<string, object>> applied = Rows(mutateData["applied"]);
            Assert.Equal(mutateOps.Count, applied.Count);
            _output.WriteLine(
                "V2 lane3 copy primitives placed: ANs=["
                + string.Join(", ", applied.Select(row => Convert.ToString(row["an"])).ToArray()) + "].");

            // Scratch page for the delete lane + shared-decoy hash
            // (the source page's own .ctF must survive untouched).
            ToolResult scratch = _fixture.Call("create_graphics_page", Args(
                "project_name", ProjectName, "page_name", scratchPage));
            _fixture.RequireBuilderOk(scratch, "create_graphics_page(scratch)");
            string projectDir = _fixture.ProjectDirectoryForHunt();
            string decoyCtf = Directory.GetFiles(projectDir)
                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), mainPage + ".ctF", StringComparison.OrdinalIgnoreCase));
            Assert.True(decoyCtf != null, "Decoy page-owned file '" + mainPage + ".ctF' not found for hash baseline.");
            string decoyHashBefore = FileSha256(decoyCtf);
            _output.WriteLine("V2 lane3 decoy " + decoyCtf + " sha256(before delete)=" + decoyHashBefore + ".");

            // Delete with the session closed (Core fallback lane).
            _fixture.CloseLaunchedSessionForPack();
            ToolResult delete = _fixture.Call("delete_graphics_page", Args(
                "project_name", ProjectName, "page_name", scratchPage));
            Dictionary<string, object> deleteData = LiveFixture.DataOf(delete);
            _output.WriteLine(
                "V2 lane3 delete_graphics_page: deleted_files=" + FlattenValue(deleteData["deleted_files"])
                + ", deleted_pages_row=" + FlattenValue(deleteData["deleted_pages_row"]) + ".");
            Assert.False(Directory.GetFiles(projectDir).Any(f =>
                    string.Equals(Path.GetFileNameWithoutExtension(f), scratchPage, StringComparison.OrdinalIgnoreCase)),
                "Scratch page files must be gone after delete.");
            ToolResult listedAfterDelete = _fixture.Call("list_graphics_pages", Args("project_name", ProjectName));
            Assert.DoesNotContain(
                Rows(LiveFixture.DataOf(listedAfterDelete)["pages"]),
                row => string.Equals(Convert.ToString(row["name"]), scratchPage, StringComparison.OrdinalIgnoreCase));
            string decoyHashAfter = FileSha256(decoyCtf);
            _output.WriteLine("V2 lane3 decoy sha256(after delete)=" + decoyHashAfter + " (unchanged=" + (decoyHashBefore == decoyHashAfter) + ").");
            Assert.Equal(decoyHashBefore, decoyHashAfter);

            // Post-Example stage: Smoke inspection joins the page.
            _fixture.AppendExampleRegistration();
            _fixture.RelaunchStudioFirstSession();

            GenieSchema smokeSchema = _fixture.ProbeSmokeViaSeam();
            Assert.True(smokeSchema != null, "Smoke probe via source seam must succeed post-Example.");
            var smokeSubstitutions = new Dictionary<string, object>();
            foreach (GenieParameter parameter in smokeSchema.Parameters)
            {
                if (parameter == null || string.IsNullOrWhiteSpace(parameter.Name))
                {
                    continue;
                }

                if (string.Equals(parameter.Name.Trim(), "Tag", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                smokeSubstitutions[parameter.Name] = string.IsNullOrWhiteSpace(parameter.DefaultValue)
                    ? KeptTag
                    : parameter.DefaultValue;
            }

            ToolResult placeSmoke = _fixture.Call("mutate_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", copyPage,
                "operations", new List<object>
                {
                    Op("kind", "place_genie", "library_name", "BOILER",
                        "library_project_name", "Example", "genie_name", "Smoke",
                        "x", 300, "y", 300, "substitutions", smokeSubstitutions)
                }));
            Dictionary<string, object> smokeData = _fixture.RequireBuilderOk(placeSmoke, "mutate_graphics_page(place Smoke)");
            int smokeAn = Convert.ToInt32(Rows(smokeData["applied"])[0]["an"]);
            _output.WriteLine("V2 lane3 Smoke placed on copy: AN=" + smokeAn + ".");

            // Rich inspection: gated fields per class.
            ToolResult inspect = _fixture.Call("inspect_graphics_page", Args(
                "project_name", ProjectName, "page_name", copyPage));
            Dictionary<string, object> inspectData = _fixture.RequireBuilderOk(inspect, "inspect_graphics_page(copy rich)");
            List<Dictionary<string, object>> objects = Rows(inspectData["objects"]);
            foreach (Dictionary<string, object> obj in objects)
            {
                _output.WriteLine(
                    "V2 lane3 rich object AN=" + obj["an"] + " type='" + Convert.ToString(obj["object_type"])
                    + "' keys=[" + string.Join(", ", obj.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray()) + "].");
            }

            Dictionary<string, object> textRow = objects.FirstOrDefault(row =>
                string.Equals(Convert.ToString(row["object_type"]), "Text", StringComparison.OrdinalIgnoreCase));
            Dictionary<string, object> squareRow = objects.FirstOrDefault(row =>
                string.Equals(Convert.ToString(row["object_type"]), "SquareV3", StringComparison.OrdinalIgnoreCase));
            Dictionary<string, object> buttonRow = objects.FirstOrDefault(row =>
                string.Equals(Convert.ToString(row["object_type"]), "Button", StringComparison.OrdinalIgnoreCase));
            Dictionary<string, object> smokeRow = objects.FirstOrDefault(row =>
                string.Equals(Convert.ToString(DictValue(row, "genie_name")), "Smoke", StringComparison.OrdinalIgnoreCase))
                ?? objects.FirstOrDefault(row =>
                    string.Equals(Convert.ToString(row["object_type"]), "Genie", StringComparison.OrdinalIgnoreCase));
            Assert.True(textRow != null, "Rich inspect must contain a Text object.");
            Assert.True(squareRow != null, "Rich inspect must contain a SquareV3 object.");
            Assert.True(buttonRow != null, "Rich inspect must contain a Button object.");
            Assert.True(smokeRow != null, "Rich inspect must contain the Smoke Genie object.");

            foreach (string key in new[] { "x", "y", "width", "height", "fill_color", "line_color" })
            {
                Assert.True(textRow.ContainsKey(key), "Text object must carry gated geometry/fill/line field '" + key + "'.");
                Assert.True(squareRow.ContainsKey(key), "SquareV3 object must carry gated geometry/fill/line field '" + key + "'.");
            }

            // Text-family fields ONLY on Text (Builder-crash hazard, ADR 0015 Lane C).
            foreach (string key in new[] { "text", "text_color", "text_font" })
            {
                Assert.True(textRow.ContainsKey(key), "Text object must carry text-family field '" + key + "'.");
                Assert.False(squareRow.ContainsKey(key), "SquareV3 object must NOT carry text-family field '" + key + "'.");
            }

            Assert.False(squareRow.ContainsKey("display_value"), "SquareV3 object must NOT carry display_value.");
            Assert.False(smokeRow.ContainsKey("text"), "Smoke Genie object must NOT carry a 'text' field.");
            Assert.True(smokeRow.ContainsKey("genie_library") && smokeRow.ContainsKey("genie_name"),
                "Smoke Genie object must carry genie_library/genie_name.");
            Assert.Equal("Smoke", Convert.ToString(smokeRow["genie_name"]));

            Assert.True(buttonRow.ContainsKey("button"), "Button object must carry the button sub-object.");
            var buttonSub = Assert.IsType<Dictionary<string, object>>(buttonRow["button"]);
            Assert.True(buttonSub.ContainsKey("text"), "Button sub-object must carry 'text'.");
            _output.WriteLine(
                "V2 lane3 rich inspect verdict: Text text='" + Convert.ToString(textRow["text"])
                + "', SquareV3 keys-ok (no text fields), Button text='" + Convert.ToString(buttonSub["text"])
                + "', Smoke library='" + Convert.ToString(smokeRow["genie_library"]) + "'.");

            // Full-res preview: restore-first PrintWindow lane (the
            // embedded Builder window starts minimized, ADR 0015).
            ToolResult previewFull = _fixture.Call("preview_graphics_page", Args(
                "project_name", ProjectName, "page_name", copyPage, "mode", "full"));
            Dictionary<string, object> fullData = _fixture.RequireBuilderOk(previewFull, "preview_graphics_page(full)");
            int fullW = Convert.ToInt32(fullData["width"]);
            int fullH = Convert.ToInt32(fullData["height"]);
            _output.WriteLine(
                "V2 lane3 preview full: capture_source='" + Convert.ToString(fullData["capture_source"])
                + "', dims=" + fullW + "x" + fullH + ", bytes="
                + (previewFull.ImageBytes != null ? previewFull.ImageBytes.Length : 0) + ".");
            Assert.Equal("full_window", Convert.ToString(fullData["capture_source"]));
            Assert.True(fullW > 200 && fullH > 110, "Full preview must exceed thumbnail dims 200x110.");
            AssertPngWithDims(previewFull.ImageBytes, fullW, fullH, "preview full");

            // Thumbnail regression (V1 default lane).
            ToolResult previewThumb = _fixture.Call("preview_graphics_page", Args(
                "project_name", ProjectName, "page_name", copyPage, "mode", "thumbnail"));
            Dictionary<string, object> thumbData = _fixture.RequireBuilderOk(previewThumb, "preview_graphics_page(thumbnail)");
            _output.WriteLine(
                "V2 lane3 preview thumbnail: capture_source='" + Convert.ToString(thumbData["capture_source"])
                + "', dims=" + Convert.ToInt32(thumbData["width"]) + "x" + Convert.ToInt32(thumbData["height"]) + ".");
            Assert.True(
                Convert.ToString(thumbData["capture_source"]) == PreviewCaptureSources.ComThumbnail
                || Convert.ToString(thumbData["capture_source"]) == PreviewCaptureSources.ClipboardThumbnail,
                "Thumbnail preview must use a thumbnail lane.");
            Assert.Equal(200, Convert.ToInt32(thumbData["width"]));
            Assert.Equal(110, Convert.ToInt32(thumbData["height"]));
            AssertImageWithDims(previewThumb.ImageBytes, 200, 110, "preview thumbnail");

            // Overwrite:true recreate on the existing copy page
            // (backup-first PageNew+PageSaveAs lane), after inspection.
            ToolResult overwrite = _fixture.Call("create_graphics_page", Args(
                "project_name", ProjectName, "page_name", copyPage,
                "template_name", templateStyle, "overwrite", true));
            if (!overwrite.Ok)
            {
                _output.WriteLine(
                    "V2 lane3 overwrite style-only failed (verbatim): " + DescribeToolError(overwrite)
                    + "; retrying blank overwrite.");
                overwrite = _fixture.Call("create_graphics_page", Args(
                    "project_name", ProjectName, "page_name", copyPage, "overwrite", true));
            }

            Dictionary<string, object> overwriteData = _fixture.RequireBuilderOk(overwrite, "create_graphics_page(overwrite:true)");
            _output.WriteLine(
                "V2 lane3 overwrite:true recreate: overwritten="
                + FlattenValue(overwriteData.ContainsKey("overwritten") ? overwriteData["overwritten"] : null)
                + ", backups=" + FlattenValue(overwriteData["backups"]) + ".");
            ToolResult listedFinal = _fixture.Call("list_graphics_pages", Args("project_name", ProjectName));
            Assert.Contains(
                Rows(LiveFixture.DataOf(listedFinal)["pages"]),
                row => string.Equals(Convert.ToString(row["name"]), copyPage, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Lane 4 (ticket #32): read-only Runtime loop against the
        /// serving Runtime (Studio-launched; ADR 0016). Runs over a
        /// fresh server SUBPROCESS (real binaries, real roots).
        /// Tag names come from CITECHMCP_LIVE_RUNTIME_TAGS (comma
        /// separated; default the temp-fixture tag). A CtAPI timeout
        /// or unreadable tags skip as LIVE-BLOCKED with the verbatim
        /// envelope instead of hanging or fabricating values.
        /// </summary>
        [RuntimeLiveFact]
        public void Live_V2_RuntimeReadOnlyLoopAgainstServingRuntime()
        {
            // Guarded by [RuntimeLiveFact] (opt-in + Runtime present);
            // the Studio-closed [LiveFact] guard must NOT apply here.
            string tagsEnv = EnvOrDefault("CITECHMCP_LIVE_RUNTIME_TAGS", KeptTag);
            var tagNames = new List<object>(
                tagsEnv.Split(',').Select(tag => (object)tag.Trim()).Where(tag => ((string)tag).Length > 0).ToArray());
            Assert.True(tagNames.Count > 0, "CITECHMCP_LIVE_RUNTIME_TAGS produced no tag names.");

            using (LiveStdioClient client = LiveStdioClient.Start())
            {
                JObject status = client.CallTool("runtime_status", Args());
                _output.WriteLine("V2 lane4 runtime_status (verbatim): " + status.ToString(Formatting.None));
                Assert.True((bool)status["ok"], "runtime_status must return data.");
                Assert.True((bool)status["data"]["running"], "runtime_status must report running=true under the RuntimePresent guard.");

                JObject sample1 = client.CallTool("runtime_read_tags", Args("tag_names", tagNames));
                _output.WriteLine("V2 lane4 read sample1 (verbatim): " + sample1.ToString(Formatting.None));
                if (!(bool)sample1["ok"])
                {
                    throw LiveSkip.Because(
                        "LIVE-BLOCKED lane4: runtime_read_tags failed against the serving Runtime "
                        + "(tags=" + tagsEnv + "). Verbatim: " + sample1.ToString(Formatting.None)
                        + ". Likely a degraded Runtime (connect/read timeout) — relaunch via Studio Run and re-run.");
                }

                JArray tags1 = (JArray)sample1["data"]["tags"];
                Assert.Equal(tagNames.Count, tags1.Count);
                bool anyOk = tags1.Any(entry => (bool)entry["ok"]);
                if (!anyOk)
                {
                    throw LiveSkip.Because(
                        "LIVE-BLOCKED lane4: no requested tag read ok against the serving Runtime "
                        + "(tags=" + tagsEnv + "; set CITECHMCP_LIVE_RUNTIME_TAGS to tags of the serving Project). "
                        + "Verbatim: " + sample1.ToString(Formatting.None) + ".");
                }

                Thread.Sleep(2000);
                JObject sample2 = client.CallTool("runtime_read_tags", Args("tag_names", tagNames));
                _output.WriteLine("V2 lane4 read sample2 (verbatim, ~2s later): " + sample2.ToString(Formatting.None));
                Assert.True((bool)sample2["ok"], "Second runtime_read_tags sample must return ok=true data: " + sample2.ToString(Formatting.None));

                byte[] image;
                JObject shot = client.CallTool("runtime_capture_screenshot", Args(), out image);
                _output.WriteLine("V2 lane4 runtime_capture_screenshot (verbatim): " + shot.ToString(Formatting.None));
                Assert.True((bool)shot["ok"], "runtime_capture_screenshot must succeed while Runtime is up.");
                Assert.Equal("runtime_window", (string)shot["data"]["capture_source"]);
                AssertPngWithDims(image, (int)shot["data"]["width"], (int)shot["data"]["height"], "runtime screenshot");
                _output.WriteLine(
                    "V2 lane4 screenshot: " + (int)shot["data"]["width"] + "x" + (int)shot["data"]["height"]
                    + ", bytes=" + image.Length + ". Read movement sample1->sample2 is in the verbatim lines above "
                    + "(device-backed tags move with the simulator; synthetic tags may be static).");
            }
        }

        /// <summary>
        /// Lane 5 (ticket #32): gated Runtime writes across TWO server
        /// subprocesses. First (no flag): runtime_write_tag +
        /// runtime_call_cicode refuse runtime_writes_disabled with
        /// zero Runtime contact. Then (--allow-runtime-writes):
        /// write the env-named tag (CITECHMCP_LIVE_WRITE_TAG, default
        /// the temp-fixture tag) to its opposite, immediate read-back
        /// proof, restore + read-back, and runtime_call_cicode
        /// Version(0). If the serving Runtime cannot even be read,
        /// the lane skips LIVE-BLOCKED verbatim (no blind writes).
        /// </summary>
        [RuntimeLiveFact]
        public void Live_V2_RuntimeGatedWritesAcrossServerProcesses()
        {
            // Guarded by [RuntimeLiveFact]; see lane 4 note.
            string writeTag = EnvOrDefault("CITECHMCP_LIVE_WRITE_TAG", KeptTag);

            // --- Gate-off server: refusals first, zero effect. ---
            using (LiveStdioClient gatedOff = LiveStdioClient.Start())
            {
                JObject preRead = gatedOff.CallTool("runtime_read_tags", Args(
                    "tag_names", new List<object> { writeTag }));
                _output.WriteLine("V2 lane5 gate-off pre-read (verbatim): " + preRead.ToString(Formatting.None));

                JObject writeRefused = gatedOff.CallTool("runtime_write_tag", Args(
                    "tag_name", writeTag, "value", "0"));
                _output.WriteLine("V2 lane5 gate-off write refusal (verbatim): " + writeRefused.ToString(Formatting.None));
                Assert.False((bool)writeRefused["ok"]);
                Assert.Equal("validation_failed", (string)writeRefused["error"]["code"]);
                Assert.Equal("runtime_writes_disabled", (string)writeRefused["error"]["details"]["reason"]);

                JObject cicodeRefused = gatedOff.CallTool("runtime_call_cicode", Args("expression", "Version(0)"));
                _output.WriteLine("V2 lane5 gate-off cicode refusal (verbatim): " + cicodeRefused.ToString(Formatting.None));
                Assert.False((bool)cicodeRefused["ok"]);
                Assert.Equal("runtime_writes_disabled", (string)cicodeRefused["error"]["details"]["reason"]);

                JObject postRead = gatedOff.CallTool("runtime_read_tags", Args(
                    "tag_names", new List<object> { writeTag }));
                _output.WriteLine("V2 lane5 gate-off post-read (verbatim; a simulator-cycled tag may legitimately differ): " + postRead.ToString(Formatting.None));
            }

            // --- Gate-open server: write/read-back/restore + cicode. ---
            using (LiveStdioClient gatedOn = LiveStdioClient.Start("--allow-runtime-writes"))
            {
                string original = null;
                bool restored = false;
                try
                {
                    JObject read0 = gatedOn.CallTool("runtime_read_tags", Args(
                        "tag_names", new List<object> { writeTag }));
                    _output.WriteLine("V2 lane5 gate-on read-original (verbatim): " + read0.ToString(Formatting.None));
                    original = LiveStdioClient.EntryValue(read0, writeTag);
                    if (original == null)
                    {
                        throw LiveSkip.Because(
                            "LIVE-BLOCKED lane5: cannot read write tag '" + writeTag + "' from the serving Runtime "
                            + "(set CITECHMCP_LIVE_WRITE_TAG). Verbatim: " + read0.ToString(Formatting.None)
                            + ". No write was attempted.");
                    }

                    string opposite = OppositeValue(original);
                    Assert.True(opposite != null,
                        "Original value '" + original + "' is neither 0/1 nor numeric; refusing to write blindly.");

                    JObject write = gatedOn.CallTool("runtime_write_tag", Args(
                        "tag_name", writeTag, "value", opposite));
                    _output.WriteLine("V2 lane5 gate-on write opposite (verbatim): " + write.ToString(Formatting.None));
                    Assert.True((bool)write["ok"], "Gate-on runtime_write_tag must succeed: " + write.ToString(Formatting.None));

                    JObject readBack = gatedOn.CallTool("runtime_read_tags", Args(
                        "tag_names", new List<object> { writeTag }));
                    string readBackValue = LiveStdioClient.EntryValue(readBack, writeTag);
                    _output.WriteLine(
                        "V2 lane5 gate-on read-back after opposite (verbatim): " + readBack.ToString(Formatting.None));
                    Assert.Equal(opposite, readBackValue);

                    JObject restore = gatedOn.CallTool("runtime_write_tag", Args(
                        "tag_name", writeTag, "value", original));
                    _output.WriteLine("V2 lane5 gate-on restore write (verbatim): " + restore.ToString(Formatting.None));
                    Assert.True((bool)restore["ok"], "Restore write must succeed: " + restore.ToString(Formatting.None));

                    JObject readRestored = gatedOn.CallTool("runtime_read_tags", Args(
                        "tag_names", new List<object> { writeTag }));
                    string restoredValue = LiveStdioClient.EntryValue(readRestored, writeTag);
                    _output.WriteLine("V2 lane5 gate-on read-back after restore (verbatim): " + readRestored.ToString(Formatting.None));
                    Assert.Equal(original, restoredValue);
                    restored = true;

                    JObject cicode = gatedOn.CallTool("runtime_call_cicode", Args("expression", "Version(0)"));
                    _output.WriteLine("V2 lane5 gate-on runtime_call_cicode Version(0) (verbatim): " + cicode.ToString(Formatting.None));
                    Assert.True((bool)cicode["ok"], "Gate-on runtime_call_cicode must return ok=true data.");
                    Assert.True((bool)cicode["data"]["success"],
                        "Version(0) must report success=true: " + cicode.ToString(Formatting.None));
                }
                finally
                {
                    if (!restored && original != null)
                    {
                        try
                        {
                            JObject cleanup = gatedOn.CallTool("runtime_write_tag", Args(
                                "tag_name", writeTag, "value", original));
                            _output.WriteLine("V2 lane5 cleanup restore (verbatim): " + cleanup.ToString(Formatting.None));
                        }
                        catch (Exception ex)
                        {
                            _output.WriteLine("V2 lane5 cleanup restore failed: " + ex.GetType().Name + ": " + ex.Message);
                        }
                    }
                }
            }
        }

        private static string OppositeValue(string original)
        {
            if (string.Equals(original, "1", StringComparison.Ordinal))
            {
                return "0";
            }

            if (string.Equals(original, "0", StringComparison.Ordinal))
            {
                return "1";
            }

            double numeric;
            if (double.TryParse(original, NumberStyles.Float, CultureInfo.InvariantCulture, out numeric))
            {
                return (numeric + 1).ToString("R", CultureInfo.InvariantCulture);
            }

            return null;
        }

        /// <summary>
        /// Lane 6 (ticket #32): lifecycle refusal proof with NO launch
        /// needed. A FRESH server subprocess (owns nothing) must
        /// refuse runtime_stop with runtime_not_owned and
        /// runtime_start with runtime_already_running while a
        /// user/Studio-launched Runtime is up, leaving every Runtime
        /// PID alive (asserted unchanged). Actual start/stop of a
        /// Runtime THIS session launched is not exercised here (no
        /// documented CLI starts a named Project, ADR 0016 Lane C).
        /// Project name: CITECHMCP_LIVE_RUNTIME_PROJECT (default
        /// PumpDemoLive); skipped LIVE-BLOCKED if that Project folder
        /// is absent from the real user root.
        /// </summary>
        [RuntimeLiveFact]
        public void Live_V2_RuntimeLifecycleRefusalsLeaveForeignRuntimeUntouched()
        {
            // Guarded by [RuntimeLiveFact]; see lane 4 note.
            string projectName = EnvOrDefault("CITECHMCP_LIVE_RUNTIME_PROJECT", "PumpDemoLive");

            var probe = new CitectHostEnvironment();
            ResolvedPath userRoot = probe.ResolveUserRootPath();
            string projectDir = userRoot != null && !string.IsNullOrWhiteSpace(userRoot.Path)
                ? Path.Combine(userRoot.Path, projectName)
                : null;
            if (projectDir == null || !Directory.Exists(projectDir))
            {
                throw LiveSkip.Because(
                    "LIVE-BLOCKED lane6: Project '" + projectName + "' folder not found under the real user root ("
                    + (projectDir ?? "(user root unresolved)") + "); set CITECHMCP_LIVE_RUNTIME_PROJECT "
                    + "to the serving disposal/demos Project and re-run.");
            }

            List<int> pidsBefore = RuntimePids();
            Assert.True(pidsBefore.Count > 0, "RuntimePresent guard passed but no Runtime PIDs found.");
            _output.WriteLine("V2 lane6 Runtime PIDs before: [" + string.Join(", ", pidsBefore.Select(p => p.ToString()).ToArray()) + "].");

            using (LiveStdioClient client = LiveStdioClient.Start())
            {
                JObject status = client.CallTool("runtime_status", Args());
                _output.WriteLine("V2 lane6 runtime_status (verbatim): " + status.ToString(Formatting.None));
                Assert.True((bool)status["ok"] && (bool)status["data"]["running"]);

                JObject stop = client.CallTool("runtime_stop", Args());
                _output.WriteLine("V2 lane6 runtime_stop refusal (verbatim): " + stop.ToString(Formatting.None));
                Assert.False((bool)stop["ok"]);
                Assert.Equal("validation_failed", (string)stop["error"]["code"]);
                Assert.Equal("runtime_not_owned", (string)stop["error"]["details"]["reason"]);

                JObject start = client.CallTool("runtime_start", Args("project_name", projectName));
                _output.WriteLine("V2 lane6 runtime_start refusal (verbatim): " + start.ToString(Formatting.None));
                Assert.False((bool)start["ok"]);
                Assert.Equal("runtime_already_running", (string)start["error"]["details"]["reason"]);
            }

            List<int> pidsAfter = RuntimePids();
            _output.WriteLine("V2 lane6 Runtime PIDs after: [" + string.Join(", ", pidsAfter.Select(p => p.ToString()).ToArray()) + "].");
            Assert.Equal(pidsBefore, pidsAfter);
        }

        // --------------------------------------------------------------
        // Ticket #41 V3 live hardening & done gate (ValveDemoV3).
        // One opt-in [LiveFact] zero-touch loop on a disposable temp
        // project: list_starter_styles -> create_project(starter_style)
        // + set_project_includes add/remove -> topology/equipment/tags
        // -> search_graphics_library (template + valve/motor/pump/
        // indicator, cached) -> create_graphics_page from a real
        // discovered Template + REAL industrial Symbol/Genie placement
        // (zero raw rectangle/circle fallback) -> full-window preview
        // -> [Page]Startup in param.dbf -> pack -> clean compile ->
        // configure_computer_setup (dry-run + live + idempotent, stale
        // [Page]Startup cleared) -> bounded Runtime launch/screenshot.
        // The Runtime step is honest-bounded (Spike A keyless modal):
        // a blocked screenshot is logged verbatim, never faked.
        // --------------------------------------------------------------

        private Dictionary<string, object> V3RequireOk(ToolResult result, string step)
        {
            if (!result.Ok)
            {
                _output.WriteLine("V3 step '" + step + "' FAILED verbatim: " + DescribeToolError(result) + ".");
            }

            return LiveFixture.DataOf(result);
        }

        private static List<string> V3StringList(Dictionary<string, object> data, string key)
        {
            var values = new List<string>();
            object raw;
            if (data != null && data.TryGetValue(key, out raw) && raw is IEnumerable<object>)
            {
                foreach (object item in (IEnumerable<object>)raw)
                {
                    values.Add(Convert.ToString(item));
                }
            }

            return values;
        }

        private static int V3PlacementRank(Dictionary<string, object> entry)
        {
            string kind = (Convert.ToString(entry["kind"]) ?? string.Empty).ToLowerInvariant();
            string name = (Convert.ToString(entry["name"]) ?? string.Empty).ToLowerInvariant();
            string library = (Convert.ToString(entry["library"]) ?? string.Empty).ToLowerInvariant();
            bool valve = name.Contains("valve") || library.Contains("valve");
            bool motorPump = name.Contains("motor") || name.Contains("pump");
            if (string.Equals(kind, "symbol", StringComparison.Ordinal) && valve) return 0;
            if (string.Equals(kind, "super_genie", StringComparison.Ordinal) && name.Contains("valve")) return 1;
            if (string.Equals(kind, "super_genie", StringComparison.Ordinal) && library.Contains("valve")) return 2;
            if (string.Equals(kind, "symbol", StringComparison.Ordinal) && motorPump) return 3;
            if (string.Equals(kind, "super_genie", StringComparison.Ordinal) && motorPump) return 4;
            if (string.Equals(kind, "symbol", StringComparison.Ordinal)) return 5;
            if (string.Equals(kind, "super_genie", StringComparison.Ordinal)) return 6;
            return 99;
        }

        private void SaveV3Png(byte[] bytes, string fileName)
        {
            Assert.True(bytes != null && bytes.Length > 0, "PNG evidence bytes missing for " + fileName + ".");
            string directory = Environment.GetEnvironmentVariable("CITECHMCP_V3_EVIDENCE_DIR");
            const string preferredDirectory = @"C:\Users\DELL\.t3\userdata\providers\antigravity\ac0a3dfd6dddb20962cecff6ee5fe65e19d3923be20e52c5ab52ff877f7e4c32\antigravity-acp\brain\b38dfbc7-4099-44db-b3c5-102b5ba9d58d\scratch";
            if (string.IsNullOrWhiteSpace(directory))
            {
                directory = Directory.Exists(preferredDirectory) ? preferredDirectory : Path.GetTempPath();
            }

            try
            {
                Directory.CreateDirectory(directory);
                string destination = Path.Combine(directory, fileName);
                File.WriteAllBytes(destination, bytes);
                _output.WriteLine("V3 saved PNG evidence copy: " + destination + " (" + bytes.Length + " bytes).");
            }
            catch (Exception ex)
            {
                _output.WriteLine(
                    "V3 PNG evidence save to '" + directory + "' failed (non-fatal, bytes still asserted in-run): "
                    + ex.GetType().Name + ": " + ex.Message);
            }
        }

        [LiveFact]
        public void Live_V3_ZeroTouchRealScadaLoop_ValveDemoV3()
        {
            LiveGuard.EnsureLive();

            const string proj = "ValveDemoV3";
            const string page = "ValveMain";
            const string cluster = "Cluster1";
            const string computer = "ValveServer";
            const string ioDevice = "MemDev1";
            const string equipment = "Plant.Valve01";
            const string boolTag = "Bool_ValveOpen";
            const string realTag = "Real_ValvePos";

            string starterStyle = EnvOrDefault("CITECHMCP_V3_STARTER_STYLE", "situational_awareness").Trim().ToLowerInvariant();
            _output.WriteLine(
                "V3 gate start: project=" + proj + ", starter_style='"
                + starterStyle + "' (env CITECHMCP_V3_STARTER_STYLE or default situational_awareness).");

            // Real workstation files: hash-recorded before, asserted after.
            var hostProbe = new CitectHostEnvironment();
            string realUserRoot = hostProbe.ResolveUserRootPath().Path;
            string realDataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string realMasterPath = Path.Combine(realUserRoot, "MASTER.DBF");
            string realIniPath = Path.Combine(realDataRoot, "Config", "citect.ini");
            string masterHashBefore = FileSha256(realMasterPath);
            string iniHashBefore = FileSha256(realIniPath);
            _output.WriteLine("V3 real MASTER.DBF sha256(before)=" + masterHashBefore + " (" + realMasterPath + ").");
            _output.WriteLine("V3 real citect.ini sha256(before)=" + iniHashBefore + " (" + realIniPath + ").");

            _fixture = new LiveFixture(_output, RegistryVariant.ValveDemoV3, proj);
            _fixture.V3StarterStyle = starterStyle;

            // ---------- Step A: list_starter_styles ----------
            ToolResult stylesResult = _fixture.Call("list_starter_styles", Args());
            Dictionary<string, object> stylesData = V3RequireOk(stylesResult, "list_starter_styles");
            List<Dictionary<string, object>> styleRows = Rows(stylesData["styles"]);
            _output.WriteLine(
                "V3 StepA list_starter_styles: total_starters=" + Convert.ToInt32(stylesData["total_starters"])
                + ", styles=[" + string.Join(", ", styleRows.Select(s => Convert.ToString(s["style"])).ToArray()) + "].");
            foreach (Dictionary<string, object> styleRow in styleRows)
            {
                _output.WriteLine(
                    "V3 StepA style '" + Convert.ToString(styleRow["style"]) + "': default_starter='"
                    + Convert.ToString(styleRow["default_starter"]) + "', starters=["
                    + string.Join(", ", V3StringList(styleRow, "starters").ToArray()) + "], default_includes=["
                    + string.Join(", ", V3StringList(styleRow, "default_includes").ToArray()) + "], transitive_includes=["
                    + string.Join(", ", V3StringList(styleRow, "transitive_includes").ToArray()) + "], sample_templates=["
                    + string.Join(", ", V3StringList(styleRow, "sample_templates").ToArray()) + "].");
            }

            Assert.Contains(styleRows, s => string.Equals(Convert.ToString(s["style"]), "situational_awareness", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(styleRows, s => string.Equals(Convert.ToString(s["style"]), "tab_style", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(styleRows, s => string.Equals(Convert.ToString(s["style"]), starterStyle, StringComparison.OrdinalIgnoreCase));

            // ---------- Step B: create_project + set_project_includes add/remove ----------
            Dictionary<string, object> createArgs = Args("project_name", proj, "starter_style", starterStyle);
            if (string.Equals(starterStyle, "tab_style", StringComparison.Ordinal))
            {
                createArgs["includes"] = new List<object> { "Include" };
            }

            ToolResult createResult = _fixture.Call("create_project", createArgs);
            Dictionary<string, object> createData = V3RequireOk(createResult, "create_project(starter_style=" + starterStyle + ")");
            _output.WriteLine(
                "V3 StepB create_project: starter_name='" + Convert.ToString(createData["starter_name"])
                + "', starter_style='" + Convert.ToString(createData["starter_style"]) + "', directory='"
                + Convert.ToString(createData["directory"]) + "', includes=["
                + string.Join(", ", V3StringList(createData, "includes").ToArray()) + "].");
            Assert.Equal(_fixture.ProjectDirectoryPath, Convert.ToString(createData["directory"]));
            Assert.Equal(starterStyle, Convert.ToString(createData["starter_style"]));

            string scratchInclude = string.Equals(starterStyle, "tab_style", StringComparison.Ordinal)
                ? "Library_Controls"
                : "Include";
            ToolResult addResult = _fixture.Call("set_project_includes", Args(
                "project_name", proj, "mode", "add", "includes", new List<object> { scratchInclude }));
            Dictionary<string, object> addData = V3RequireOk(addResult, "set_project_includes(mode=add, " + scratchInclude + ")");
            _output.WriteLine(
                "V3 StepB set_project_includes(add " + scratchInclude + "): mode='" + Convert.ToString(addData["mode"])
                + "', chain_health='" + Convert.ToString(addData["chain_health"]) + "', includes=["
                + string.Join(", ", V3StringList(addData, "includes").ToArray()) + "].");
            Assert.Equal("add", Convert.ToString(addData["mode"]));
            Assert.Contains(scratchInclude, V3StringList(addData, "includes"),
                StringComparer.OrdinalIgnoreCase);

            ToolResult removeResult = _fixture.Call("set_project_includes", Args(
                "project_name", proj, "mode", "remove", "includes", new List<object> { scratchInclude }));
            Dictionary<string, object> removeData = V3RequireOk(removeResult, "set_project_includes(mode=remove, " + scratchInclude + ")");
            _output.WriteLine(
                "V3 StepB set_project_includes(remove " + scratchInclude + "): mode='" + Convert.ToString(removeData["mode"])
                + "', chain_health='" + Convert.ToString(removeData["chain_health"]) + "', includes=["
                + string.Join(", ", V3StringList(removeData, "includes").ToArray()) + "].");
            Assert.Equal("remove", Convert.ToString(removeData["mode"]));
            Assert.DoesNotContain(scratchInclude, V3StringList(removeData, "includes"),
                StringComparer.OrdinalIgnoreCase);

            // ---------- Step C: topology + equipment + tags ----------
            Dictionary<string, object> topoData = V3RequireOk(_fixture.Call("provision_standalone_topology", Args(
                "project_name", proj,
                "cluster_name", cluster,
                "computer_name", computer,
                "dns_name", "localhost")), "provision_standalone_topology");
            _output.WriteLine("V3 StepC provision_standalone_topology: " + FlattenValue(topoData) + ".");

            Dictionary<string, object> ioData = V3RequireOk(_fixture.Call("provision_io_device", Args(
                "project_name", proj,
                "preset", "memory_disk",
                "io_device_name", ioDevice,
                "computer_name", computer)), "provision_io_device(memory_disk)");
            _output.WriteLine("V3 StepC provision_io_device: " + FlattenValue(ioData) + ".");

            Dictionary<string, object> equipData = V3RequireOk(_fixture.Call("bulk_upsert_equipment", Args(
                "project_name", proj,
                "equipment", new List<object>
                {
                    Args("name", "Plant", "cluster", cluster),
                    Args("name", equipment, "cluster", cluster)
                })), "bulk_upsert_equipment");
            _output.WriteLine("V3 StepC bulk_upsert_equipment: " + FlattenValue(equipData) + ".");

            Dictionary<string, object> tagData = V3RequireOk(_fixture.Call("bulk_upsert_variable_tags", Args(
                "project_name", proj,
                "tags", new List<object>
                {
                    // Memory (DISK) device addressing is type-prefixed
                    // (Example DISK_PLC rows: DIGITAL=Dnnn, REAL=Rnnn, INT=Inn);
                    // Modbus-style 00002/40001 addresses fail E2014 on a
                    // MEMORY=TRUE device (first V3 live run evidence).
                    Args("name", boolTag, "type", "DIGITAL", "io_device", ioDevice, "address", "D2",
                        "cluster", cluster, "equipment", equipment, "item", "ValveOpen"),
                    Args("name", realTag, "type", "REAL", "io_device", ioDevice, "address", "R1",
                        "cluster", cluster, "equipment", equipment, "item", "ValvePos")
                })), "bulk_upsert_variable_tags");
            _output.WriteLine("V3 StepC bulk_upsert_variable_tags: " + FlattenValue(tagData) + ".");
            foreach (string tagName in new[] { boolTag, realTag })
            {
                Dictionary<string, object> queried = V3RequireOk(_fixture.Call("query_variable_tags", Args(
                    "project_name", proj, "name_pattern", tagName)), "query_variable_tags(" + tagName + ")");
                _output.WriteLine(
                    "V3 StepC query_variable_tags(" + tagName + "): total_count=" + Convert.ToInt32(queried["total_count"]) + ".");
                Assert.True(Convert.ToInt32(queried["total_count"]) >= 1,
                    "Tag '" + tagName + "' must be queryable after upsert.");
            }

            // ---------- Step D: search_graphics_library ----------
            Dictionary<string, object> templateData = V3RequireOk(_fixture.Call("search_graphics_library", Args(
                "project_name", proj, "kind", "template", "limit", 50)), "search_graphics_library(kind=template)");
            List<Dictionary<string, object>> templateEntries = Rows(templateData["entries"]);
            _output.WriteLine(
                "V3 StepD search(kind=template): total_count=" + Convert.ToInt32(templateData["total_count"])
                + ", cached=" + Convert.ToString(templateData["cached"]) + ", chain=["
                + string.Join(", ", V3StringList(templateData, "chain_projects").ToArray()) + "], first=["
                + string.Join(" ;; ", templateEntries.Take(5).Select(e =>
                    Convert.ToString(e["kind"]) + "/" + Convert.ToString(e["name"]) + "@"
                    + Convert.ToString(e["library"]) + "(" + Convert.ToString(e["source_project"]) + ")").ToArray()) + "].");
            Assert.True(Convert.ToInt32(templateData["total_count"]) > 0,
                "Template search must return real Templates from the active Include chain.");

            Dictionary<string, object> chosenTemplate =
                templateEntries.FirstOrDefault(e => string.Equals(Convert.ToString(e["name"]), "blank@-HD1080", StringComparison.OrdinalIgnoreCase))
                ?? templateEntries.FirstOrDefault(e => string.Equals(Convert.ToString(e["name"]), "blank@HD1080", StringComparison.OrdinalIgnoreCase))
                ?? templateEntries.FirstOrDefault(e => (Convert.ToString(e["name"]) ?? string.Empty).StartsWith("blank@", StringComparison.OrdinalIgnoreCase))
                ?? templateEntries.First();
            string templateLibrary = Convert.ToString(chosenTemplate["library"]);
            string templateName = Convert.ToString(chosenTemplate["name"]);
            string templateSource = Convert.ToString(chosenTemplate["source_project"]);
            string templateRef = templateLibrary + "." + templateName;
            _output.WriteLine(
                "V3 StepD chosen template: '" + templateRef + "' (library_file='"
                + Convert.ToString(chosenTemplate["library_file"]) + "', source_project='" + templateSource + "').");

            Dictionary<string, object> valveData = V3RequireOk(_fixture.Call("search_graphics_library", Args(
                "project_name", proj, "query", "valve", "limit", 500)), "search_graphics_library(query=valve)");
            List<Dictionary<string, object>> valveEntries = Rows(valveData["entries"]);
            int valveTotal = Convert.ToInt32(valveData["total_count"]);
            _output.WriteLine(
                "V3 StepD search(query=valve): total_count=" + valveTotal
                + ", cached=" + Convert.ToString(valveData["cached"]) + ", first=["
                + string.Join(" ;; ", valveEntries.Take(10).Select(e =>
                    Convert.ToString(e["kind"]) + "/" + Convert.ToString(e["name"]) + "@"
                    + Convert.ToString(e["library"]) + "(" + Convert.ToString(e["source_project"]) + ")").ToArray()) + "].");
            Assert.True(valveTotal > 0, "Valve search must return real industrial Symbols/Genies (zero COM, metadata-only).");

            Dictionary<string, object> valveCached = V3RequireOk(_fixture.Call("search_graphics_library", Args(
                "project_name", proj, "query", "valve", "limit", 500)), "search_graphics_library(query=valve, repeat)");
            Assert.True((bool)valveCached["cached"],
                "Second identical search must be served from the in-memory catalog (cached=true, zero COM).");
            Assert.Equal(valveTotal, Convert.ToInt32(valveCached["total_count"]));
            _output.WriteLine(
                "V3 StepD search(query=valve, repeat): cached=true, total_count=" + Convert.ToInt32(valveCached["total_count"]) + " (catalog cache proved).");

            var placementPool = new List<Dictionary<string, object>>();
            var poolKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<List<Dictionary<string, object>>> addToPool = delegate (List<Dictionary<string, object>> entries)
            {
                foreach (Dictionary<string, object> entry in entries)
                {
                    string key = Convert.ToString(entry["kind"]) + "|" + Convert.ToString(entry["source_project"])
                        + "|" + Convert.ToString(entry["library"]) + "|" + Convert.ToString(entry["name"]);
                    if (poolKeys.Add(key))
                    {
                        placementPool.Add(entry);
                    }
                }
            };
            addToPool(valveEntries);
            foreach (string query in new[] { "motor", "pump", "indicator" })
            {
                Dictionary<string, object> qData = V3RequireOk(_fixture.Call("search_graphics_library", Args(
                    "project_name", proj, "query", query, "limit", 100)), "search_graphics_library(query=" + query + ")");
                int qTotal = Convert.ToInt32(qData["total_count"]);
                _output.WriteLine(
                    "V3 StepD search(query=" + query + "): total_count=" + qTotal
                    + ", first=["
                    + string.Join(" ;; ", Rows(qData["entries"]).Take(5).Select(e =>
                        Convert.ToString(e["kind"]) + "/" + Convert.ToString(e["name"]) + "@"
                        + Convert.ToString(e["library"]) + "(" + Convert.ToString(e["source_project"]) + ")").ToArray()) + "].");
                Assert.True(qTotal > 0,
                    "Search query '" + query + "' must return real industrial entries on the canonical machine.");
                addToPool(Rows(qData["entries"]));
            }

            List<Dictionary<string, object>> candidates = placementPool
                .Where(e => V3PlacementRank(e) < 99)
                .OrderBy(e => V3PlacementRank(e))
                .ThenBy(e => Convert.ToString(e["name"]), StringComparer.OrdinalIgnoreCase)
                .ToList();
            _output.WriteLine(
                "V3 StepD placement candidates (ranked, top 10): ["
                + string.Join(" ;; ", candidates.Take(10).Select(e =>
                    "#" + V3PlacementRank(e) + " " + Convert.ToString(e["kind"]) + "/" + Convert.ToString(e["name"])
                    + "@" + Convert.ToString(e["library"]) + "(" + Convert.ToString(e["source_project"]) + ")").ToArray()) + "].");
            Assert.True(candidates.Count > 0, "No placeable Symbol/Genie candidates from the library searches.");

            // ---------- Studio-first session (graphics lane) ----------
            bool accepted = _fixture.AttemptStudioVariant();
            _output.WriteLine("V3 session attempt: accepted=" + accepted + " verified=" + _fixture.LastAttemptVerified + ".");
            Assert.True(accepted && _fixture.LastAttemptVerified,
                "Studio-first session did not verify ProjectSelected == '" + proj + "'. Outcome: " + _fixture.VariantOutcomeSummary);
            Assert.True(
                _fixture.LaunchPairedBuilderAndPoll(),
                "Paired Builder launch did not verify ProjectSelected == '" + proj + "'. Paired: " + _fixture.PairedDiagnostic);

            // ---------- Step E: graphics page with a REAL Symbol/Genie ----------
            ToolResult createPage = _fixture.Call("create_graphics_page", Args(
                "project_name", proj, "page_name", page, "template_name", templateRef));
            string createLane = "explicit-template";
            if (!createPage.Ok)
            {
                _output.WriteLine(
                    "V3 StepE explicit-template create ('" + templateRef + "') failed verbatim: "
                    + DescribeToolError(createPage) + "; trying style-only template create ('" + templateLibrary + "').");
                createPage = _fixture.Call("create_graphics_page", Args(
                    "project_name", proj, "page_name", page, "template_name", templateLibrary));
                createLane = "style-only";
            }

            Dictionary<string, object> createPageData = _fixture.RequireBuilderOk(createPage, "create_graphics_page(" + page + ")");
            _output.WriteLine(
                "V3 StepE create_graphics_page: lane='" + createLane + "', template='" + templateRef
                + "' (source_project='" + templateSource + "'), data=" + FlattenValue(createPageData) + ".");

            Dictionary<string, object> chosenPlacement = null;
            int placedAn = -1;
            Dictionary<string, object> placedAppliedRow = null;
            int placementAttempts = 0;
            foreach (Dictionary<string, object> candidate in candidates)
            {
                if (placementAttempts >= 8)
                {
                    break;
                }

                string candKind = Convert.ToString(candidate["kind"]);
                string candName = Convert.ToString(candidate["name"]);
                string candLibrary = Convert.ToString(candidate["library"]);
                string candSource = Convert.ToString(candidate["source_project"]);
                Dictionary<string, object> placeOp = null;
                if (string.Equals(candKind, "symbol", StringComparison.OrdinalIgnoreCase))
                {
                    placeOp = Op("kind", "place_symbol", "library_name", candLibrary, "symbol_name", candName,
                        "library_project_name", candSource, "x", 300, "y", 250);
                }
                else if (string.Equals(candKind, "super_genie", StringComparison.OrdinalIgnoreCase))
                {
                    ToolResult genieProbe = _fixture.Call("inspect_genie", Args(
                        "project_name", proj, "genie_name", candName, "library_name", candLibrary));
                    if (!genieProbe.Ok)
                    {
                        _output.WriteLine(
                            "V3 StepE candidate super_genie '" + candName + "@" + candLibrary + "' (" + candSource
                            + ") probe failed verbatim: " + DescribeToolError(genieProbe) + "; trying next candidate.");
                        placementAttempts++;
                        continue;
                    }

                    Dictionary<string, object> probeData = LiveFixture.DataOf(genieProbe);
                    var substitutions = new Dictionary<string, object>();
                    foreach (Dictionary<string, object> paramRow in Rows(probeData["parameters"]))
                    {
                        string paramName = Convert.ToString(paramRow["name"]);
                        if (string.IsNullOrWhiteSpace(paramName))
                        {
                            continue;
                        }

                        if (string.Equals(paramName.Trim(), "Tag", StringComparison.OrdinalIgnoreCase))
                        {
                            substitutions[paramName] = boolTag;
                            continue;
                        }

                        string defaultValue = paramRow.ContainsKey("default_value")
                            ? Convert.ToString(paramRow["default_value"])
                            : null;
                        substitutions[paramName] = !string.IsNullOrWhiteSpace(defaultValue)
                            ? defaultValue
                            : (paramName.IndexOf("equip", StringComparison.OrdinalIgnoreCase) >= 0 ? equipment : boolTag);
                    }

                    _output.WriteLine(
                        "V3 StepE candidate super_genie '" + candName + "@" + candLibrary + "' (" + candSource
                        + ") probed: substitutions=[" + string.Join(", ", substitutions.Keys.ToArray()) + "].");
                    placeOp = Op("kind", "place_genie", "library_name", candLibrary, "genie_name", candName,
                        "library_project_name", candSource, "x", 300, "y", 250, "substitutions", substitutions);
                }
                else
                {
                    continue;
                }

                placementAttempts++;
                var ops = new List<object>
                {
                    placeOp,
                    Op("kind", "place_primitive", "primitive_type", "text", "x", 70, "y", 90,
                        "text", "ValveDemoV3 ValveMain")
                };
                _output.WriteLine(
                    "V3 StepE placement attempt " + placementAttempts + ": kind=" + candKind + " name='"
                    + candName + "' library='" + candLibrary + "' source='" + candSource
                    + "' (place_symbol/place_genie + title Text only; ZERO rectangle/ellipse ops).");
                ToolResult mutate = _fixture.Call("mutate_graphics_page", Args(
                    "project_name", proj, "page_name", page, "operations", ops));
                if (!mutate.Ok)
                {
                    _output.WriteLine(
                        "V3 StepE placement attempt " + placementAttempts + " failed verbatim: "
                        + DescribeToolError(mutate) + "; trying next candidate.");
                    continue;
                }

                Dictionary<string, object> mutateData = LiveFixture.DataOf(mutate);
                List<Dictionary<string, object>> appliedRows = Rows(mutateData["applied"]);
                Assert.True(appliedRows.Count >= 1, "Placement batch must report at least one applied operation.");
                chosenPlacement = candidate;
                placedAppliedRow = appliedRows[0];
                placedAn = Convert.ToInt32(appliedRows[0]["an"]);
                _output.WriteLine(
                    "V3 StepE placement SUCCEEDED on attempt " + placementAttempts + ": " + candKind + " '"
                    + candName + "@" + candLibrary + "' (" + candSource + ") AN=" + placedAn
                    + ", applied=" + FlattenValue(appliedRows) + ".");
                break;
            }

            Assert.True(chosenPlacement != null,
                "No real industrial Symbol/Genie candidate could be placed after "
                + placementAttempts + " attempts (see verbatim per-attempt failures above).");
            _output.WriteLine(
                "V3 StepE chosen placement: kind='" + Convert.ToString(chosenPlacement["kind"]) + "' name='"
                + Convert.ToString(chosenPlacement["name"]) + "' library='" + Convert.ToString(chosenPlacement["library"])
                + "' source_project='" + Convert.ToString(chosenPlacement["source_project"]) + "' AN=" + placedAn
                + ", applied object_type='" + Convert.ToString(DictValue(placedAppliedRow, "object_type")) + "'.");

            ToolResult inspectResult = _fixture.Call("inspect_graphics_page", Args(
                "project_name", proj, "page_name", page));
            Dictionary<string, object> inspectData = _fixture.RequireBuilderOk(inspectResult, "inspect_graphics_page(" + page + ")");
            List<Dictionary<string, object>> pageObjects = Rows(inspectData["objects"]);
            foreach (Dictionary<string, object> obj in pageObjects)
            {
                _output.WriteLine(
                    "V3 StepE inspect object AN=" + Convert.ToString(obj["an"]) + " type='"
                    + Convert.ToString(obj["object_type"]) + "' genie_name='"
                    + Convert.ToString(DictValue(obj, "genie_name")) + "' genie_library='"
                    + Convert.ToString(DictValue(obj, "genie_library")) + "' text='"
                    + Convert.ToString(DictValue(obj, "text")) + "'.");
            }

            Dictionary<string, object> placedRow = pageObjects.FirstOrDefault(o => Convert.ToInt32(o["an"]) == placedAn);
            Assert.True(placedRow != null,
                "inspect_graphics_page must show the placed real Symbol/Genie AN " + placedAn + " on page " + page + ".");
            string placedType = Convert.ToString(placedRow["object_type"]) ?? string.Empty;
            Assert.False(
                string.Equals(placedType, "SquareV3", StringComparison.OrdinalIgnoreCase)
                || string.Equals(placedType, "CircleV2", StringComparison.OrdinalIgnoreCase),
                "Placed object must be a real Symbol/Genie, not a raw rectangle/circle primitive (type='" + placedType + "').");
            string placedGenieName = Convert.ToString(DictValue(placedRow, "genie_name"));
            if (!string.IsNullOrWhiteSpace(placedGenieName))
            {
                Assert.Equal(Convert.ToString(chosenPlacement["name"]), placedGenieName);
            }

            Assert.True(pageObjects.Any(o =>
                    string.Equals(Convert.ToString(o["object_type"]), "Text", StringComparison.OrdinalIgnoreCase)
                    && (Convert.ToString(DictValue(o, "text")) ?? string.Empty).IndexOf("ValveDemoV3", StringComparison.Ordinal) >= 0),
                "Page must carry the readable title Text label placed with the real Symbol/Genie.");
            _output.WriteLine(
                "V3 StepE inspect verdict: placed AN " + placedAn + " present as type='" + placedType
                + "' genie_name='" + (placedGenieName ?? "(absent)") + "' (chosen '" + Convert.ToString(chosenPlacement["name"]) + "'); title Text present.");

            ToolResult previewResult = _fixture.Call("preview_graphics_page", Args(
                "project_name", proj, "page_name", page, "mode", "full"));
            Dictionary<string, object> previewData = _fixture.RequireBuilderOk(previewResult, "preview_graphics_page(full)");
            int previewW = Convert.ToInt32(previewData["width"]);
            int previewH = Convert.ToInt32(previewData["height"]);
            _output.WriteLine(
                "V3 StepE preview(full): capture_source='" + Convert.ToString(previewData["capture_source"])
                + "', dims=" + previewW + "x" + previewH + ", bytes="
                + (previewResult.ImageBytes != null ? previewResult.ImageBytes.Length : 0) + ".");
            Assert.Equal("full_window", Convert.ToString(previewData["capture_source"]));
            Assert.True(previewW > 200 && previewH > 110,
                "Full-window preview must exceed thumbnail dims 200x110 (got " + previewW + "x" + previewH + ").");
            AssertPngWithDims(previewResult.ImageBytes, previewW, previewH, "V3 preview full");
            SaveV3Png(previewResult.ImageBytes, "v3-valvedemo-preview.png");

            // ---------- Step F: param Startup + pack + clean compile ----------
            _fixture.CloseLaunchedSessionForPack();

            var paramRows = new List<object>
            {
                Args("section", "Page", "name", "Startup", "value", page, "comment", "V3 live gate startup page"),
                Args("section", "V3Gate", "name", "ScratchToDelete", "value", "scratch", "comment", "V3 delete_parameters scratch")
            };
            if (string.Equals(starterStyle, "situational_awareness", StringComparison.Ordinal))
            {
                // SA starters drive Runtime startup from the MultiMonitors
                // screen profile ([MultiMonitors]StartupPageScreen1 =
                // Master_PageMenu1_HD1080 in the SA starter param.DBF; no
                // (Page,Startup)/(Client,StartupCode) rows exist there), so
                // [Page]Startup alone lands on the empty SA master workspace
                // (fourth V3 live run screenshot). Point Screen1's startup
                // page at the built page as well; [Page]Startup remains the
                // project-portable declaration configure_computer_setup
                // keys its INI clearing on.
                paramRows.Add(Args("section", "MultiMonitors", "name", "StartupPageScreen1", "value", page,
                    "comment", "V3 live gate SA screen startup page"));
            }

            ToolResult paramUpsert = _fixture.Call("bulk_upsert_parameters", Args(
                "project_name", proj,
                "parameters", paramRows));
            Dictionary<string, object> paramData = V3RequireOk(paramUpsert, "bulk_upsert_parameters([Page]Startup)");
            string paramWarnings = string.Join(" ;; ", paramUpsert.Warnings.ToArray());
            _output.WriteLine(
                "V3 StepF bulk_upsert_parameters: created=" + FlattenValue(paramData["created"])
                + ", updated=" + FlattenValue(paramData["updated"]) + ", warnings=[" + paramWarnings + "].");
            Assert.DoesNotContain(paramUpsert.Warnings, w =>
                w.IndexOf("startup_page_not_found", StringComparison.OrdinalIgnoreCase) >= 0);

            Dictionary<string, object> startupList = V3RequireOk(_fixture.Call("list_parameters", Args(
                "project_name", proj, "section", "Page", "name", "Startup", "include_inherited", false)),
                "list_parameters([Page]Startup)");
            List<Dictionary<string, object>> startupRows = Rows(startupList["parameters"]);
            _output.WriteLine(
                "V3 StepF list_parameters([Page]Startup, own): rows=" + startupRows.Count
                + (startupRows.Count > 0
                    ? ", value='" + Convert.ToString(startupRows[0]["value"]) + "', source_project='"
                        + Convert.ToString(startupRows[0]["source_project"]) + "'"
                    : string.Empty) + ".");
            Assert.Single(startupRows);
            Assert.Equal(page, Convert.ToString(startupRows[0]["value"]));

            if (string.Equals(starterStyle, "situational_awareness", StringComparison.Ordinal))
            {
                Dictionary<string, object> mmList = V3RequireOk(_fixture.Call("list_parameters", Args(
                    "project_name", proj, "section", "MultiMonitors", "name", "StartupPageScreen1", "include_inherited", false)),
                    "list_parameters([MultiMonitors]StartupPageScreen1)");
                List<Dictionary<string, object>> mmRows = Rows(mmList["parameters"]);
                _output.WriteLine(
                    "V3 StepF list_parameters([MultiMonitors]StartupPageScreen1, own): rows=" + mmRows.Count
                    + (mmRows.Count > 0
                        ? ", value='" + Convert.ToString(mmRows[0]["value"]) + "' (starter-shipped Master_PageMenu1_HD1080 overridden)"
                        : string.Empty) + ".");
                Assert.Single(mmRows);
                Assert.Equal(page, Convert.ToString(mmRows[0]["value"]));
            }

            Dictionary<string, object> paramDelete = V3RequireOk(_fixture.Call("delete_parameters", Args(
                "project_name", proj,
                "parameters", new List<object> { Args("section", "V3Gate", "name", "ScratchToDelete") })),
                "delete_parameters(scratch)");
            _output.WriteLine("V3 StepF delete_parameters(scratch): deleted=" + FlattenValue(paramDelete["deleted"]) + ".");
            Dictionary<string, object> scratchList = V3RequireOk(_fixture.Call("list_parameters", Args(
                "project_name", proj, "section", "V3Gate", "name", "ScratchToDelete", "include_inherited", false)),
                "list_parameters(scratch after delete)");
            Assert.Empty(Rows(scratchList["parameters"]));

            Dictionary<string, object> packData = V3RequireOk(_fixture.Call("pack_project", Args("project_name", proj)), "pack_project");
            _output.WriteLine(
                "V3 StepF pack_project: removed_records=" + Convert.ToInt32(packData["removed_records"])
                + ", indexes_rebuilt=[" + string.Join(", ", V3StringList(packData, "indexes_rebuilt").ToArray()) + "].");

            _fixture.RelaunchStudioFirstSession();
            DateTime? errlogBefore = _fixture.ErrlogLastWriteUtc();
            Dictionary<string, object> compileData = CompileLiveV3("V3 gate clean compile");
            DateTime? errlogAfter = _fixture.ErrlogLastWriteUtc();
            // Recorded, not asserted: a fully clean compile (0 diagnostics)
            // leaves Errlog.dbf untouched, so its mtime does not advance
            // (second V3 live run evidence). success=true + zero
            // diagnostics from the bridge's compiler-exit wait is the verdict.
            _output.WriteLine(
                "V3 StepF Errlog.dbf mtime (clean compile): " + FormatMtime(errlogBefore)
                + " -> " + FormatMtime(errlogAfter) + " (not asserted; clean compiles may not rewrite Errlog.dbf).");
            AssertCleanCompileV3(compileData, "V3 gate clean compile");
            _output.WriteLine("V3 StepF compile verdict: success=true with zero ERROR/FATAL diagnostics (asserted).");

            // ---------- Step G: configure_computer_setup ----------
            _fixture.CloseLaunchedSessionForPack();

            string iniPath = _fixture.TempIniPathValue;
            _output.WriteLine("V3 StepG temp ini: " + iniPath);
            Assert.True(!string.IsNullOrEmpty(iniPath) && File.Exists(iniPath),
                "Temp sibling Config\\citect.ini must exist for configure_computer_setup.");
            string iniHashDryBefore = FileSha256(iniPath);
            string iniTextBeforeDry = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
            Assert.Contains("Startup=OldStalePage", iniTextBeforeDry);
            Assert.Contains("; V3-live-gate preserved comment", iniTextBeforeDry);
            _output.WriteLine("V3 StepG ini sha256(before dry_run)=" + iniHashDryBefore + " (stale [Page]Startup=OldStalePage seeded).");

            Dictionary<string, object> dryData = V3RequireOk(_fixture.Call("configure_computer_setup", Args(
                "project_name", proj, "dry_run", true)), "configure_computer_setup(dry_run:true)");
            List<Dictionary<string, object>> dryChanges = Rows(dryData["changes"]);
            _output.WriteLine(
                "V3 StepG configure(dry_run:true): ini_path='" + Convert.ToString(dryData["ini_path"])
                + "', cluster='" + Convert.ToString(dryData["cluster"]) + "', startup_page_from_param='"
                + Convert.ToString(dryData["startup_page_from_param"]) + "', change_count="
                + Convert.ToInt32(dryData["change_count"]) + ", backups=" + FlattenValue(dryData["backups"]) + ".");
            foreach (Dictionary<string, object> change in dryChanges)
            {
                _output.WriteLine(
                    "V3 StepG dry change: [" + Convert.ToString(change["section"]) + "] "
                    + Convert.ToString(change["key"]) + ": '" + (Convert.ToString(change["before"]) ?? "(absent)")
                    + "' -> '" + (Convert.ToString(change["after"]) ?? "(removed)") + "'.");
            }

            Assert.Equal(iniPath, Convert.ToString(dryData["ini_path"]));
            Assert.True((bool)dryData["dry_run"]);
            Assert.Empty((List<object>)dryData["backups"]);
            Assert.Equal(iniHashDryBefore, FileSha256(iniPath));
            _output.WriteLine("V3 StepG dry_run left temp ini bytes UNCHANGED (sha256 identical).");
            Assert.Equal(page, Convert.ToString(dryData["startup_page_from_param"]));
            Assert.Contains(dryChanges, c =>
                string.Equals(Convert.ToString(c["section"]), "Page", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(c["key"]), "Startup", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(c["before"]), "OldStalePage", StringComparison.Ordinal)
                && c["after"] == null);
            // [CtEdit]RUN is already converged before Step G (Studio rewrites
            // RUN to the opened Project in the temp ini during the graphics/
            // compile sessions), so it correctly produces NO dry change; the
            // remaining CtEdit diff is LASTSETUPPATH. RUN convergence itself
            // is asserted on the ini text below (before and after live).
            string runLineBefore = iniTextBeforeDry.Split('\n')
                .Select(l => l.Trim())
                .FirstOrDefault(l => l.StartsWith("RUN=", StringComparison.OrdinalIgnoreCase));
            _output.WriteLine("V3 StepG [CtEdit]RUN line before dry_run: '" + (runLineBefore ?? "(absent)") + "'.");
            Assert.True(runLineBefore != null
                && string.Equals(runLineBefore.Substring(4).Trim(), _fixture.ProjectDirectoryPath, StringComparison.OrdinalIgnoreCase),
                "[CtEdit]RUN must already point at the temp ValveDemoV3 directory before configure (Studio-converged; absent from the dry diff for that reason).");
            Assert.Contains(dryChanges, c =>
                string.Equals(Convert.ToString(c["section"]), "CtEdit", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(c["key"]), "LASTSETUPPATH", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Convert.ToString(c["after"]), _fixture.ProjectDirectoryPath, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(dryChanges, c =>
                string.Equals(Convert.ToString(c["section"]), "Client", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(dryChanges, c =>
                (Convert.ToString(c["section"]) ?? string.Empty).IndexOf("IOServer.", StringComparison.OrdinalIgnoreCase) >= 0);

            Dictionary<string, object> liveData = V3RequireOk(_fixture.Call("configure_computer_setup", Args(
                "project_name", proj, "dry_run", false)), "configure_computer_setup(dry_run:false)");
            List<Dictionary<string, object>> liveChanges = Rows(liveData["changes"]);
            _output.WriteLine(
                "V3 StepG configure(live): operation_id='" + Convert.ToString(liveData["operation_id"])
                + "', backups=" + FlattenValue(liveData["backups"]) + ", change_count="
                + Convert.ToInt32(liveData["change_count"]) + ", changes_match_dry="
                + (V3ChangeTuples(dryChanges).SequenceEqual(V3ChangeTuples(liveChanges))) + ".");
            Assert.False(string.IsNullOrWhiteSpace(Convert.ToString(liveData["operation_id"])));
            Assert.True(((List<object>)liveData["backups"]).Count >= 1,
                "Live configure must take a Snapshot Backup of the temp ini first.");
            Assert.True(V3ChangeTuples(dryChanges).SequenceEqual(V3ChangeTuples(liveChanges)),
                "Live configure changes must exactly match the dry_run diff (same ini, no intervening write).");

            string iniTextAfterLive = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
            Assert.DoesNotContain("Startup=OldStalePage", iniTextAfterLive);
            Assert.Contains("; V3-live-gate preserved comment", iniTextAfterLive);
            Assert.Contains("ScanTime=250", iniTextAfterLive);
            Assert.Contains("[Client]", iniTextAfterLive);
            Assert.Contains("ComputerRole=0", iniTextAfterLive);
            Assert.Contains("RUN=" + _fixture.ProjectDirectoryPath, iniTextAfterLive);
            foreach (Dictionary<string, object> serverRow in Rows(liveData["servers"]))
            {
                string sectionName = Convert.ToString(serverRow["section"]);
                _output.WriteLine(
                    "V3 StepG live server section: [" + sectionName + "] role='"
                    + Convert.ToString(serverRow["role"]) + "' name='" + Convert.ToString(serverRow["name"]) + "'.");
                Assert.Contains("[" + sectionName + "]", iniTextAfterLive);
            }
            _output.WriteLine(
                "V3 StepG live ini verdict: stale [Page]Startup removed, preserved comment + [Page]ScanTime=250 + [Client]ComputerRole=0 + [CtEdit]RUN written (asserted in text).");

            Dictionary<string, object> secondData = V3RequireOk(_fixture.Call("configure_computer_setup", Args(
                "project_name", proj, "dry_run", false)), "configure_computer_setup(second live, idempotency)");
            _output.WriteLine(
                "V3 StepG configure(second live): change_count=" + Convert.ToInt32(secondData["change_count"])
                + ", operation_id='" + Convert.ToString(secondData["operation_id"]) + "' (idempotent convergence asserted).");
            Assert.Equal(0, Convert.ToInt32(secondData["change_count"]));
            Assert.Empty(Rows(secondData["changes"]));

            // ---------- Step H: bounded Runtime launch + screenshot ----------
            _output.WriteLine("V3 StepH runtime attempt (single bounded attempt, Spike A verdict): launching Runtime from the configure-written temp ini.");
            List<int> runtimeBefore = _fixture.SnapshotRuntimePids();
            _output.WriteLine(
                "V3 StepH runtime pids before: [" + string.Join(", ", runtimeBefore.Select(p => p.ToString()).ToArray()) + "].");
            bool screenshotProved = false;
            string screenshotEvidence = "(not attempted)";
            try
            {
                ToolResult startResult = _fixture.Call("runtime_start", Args("project_name", proj));
                _output.WriteLine(
                    "V3 StepH runtime_start: ok=" + startResult.Ok
                    + (startResult.Ok
                        ? ", data=" + FlattenValue(startResult.Data)
                        : ", verbatim error=" + DescribeToolError(startResult))
                    + ", warnings=[" + string.Join(" ;; ", startResult.Warnings.ToArray()) + "].");

                DateTime deadline = DateTime.UtcNow.AddSeconds(90);
                bool modalDismissed = false;
                string lastWindowsDescription = "(none yet)";
                while (DateTime.UtcNow < deadline && !screenshotProved)
                {
                    List<int> ownedNow = _fixture.SnapshotRuntimePids()
                        .Where(p => !runtimeBefore.Contains(p)).ToList();
                    string windowsNow = _fixture.DescribeRuntimeWindows(ownedNow);
                    if (!string.Equals(windowsNow, lastWindowsDescription, StringComparison.Ordinal))
                    {
                        // Change-only logging: the owned tree-stable window list
                        // is long and repeats verbatim every poll otherwise.
                        string trimmedWindows = windowsNow.Length > 600
                            ? windowsNow.Substring(0, 600) + "...(truncated)"
                            : windowsNow;
                        _output.WriteLine(
                            "V3 StepH poll (windows changed): owned runtime pids=[" + string.Join(", ", ownedNow.Select(p => p.ToString()).ToArray())
                            + "], windows: " + trimmedWindows + ".");
                        lastWindowsDescription = windowsNow;
                    }

                    if (ownedNow.Count > 0 && !modalDismissed)
                    {
                        modalDismissed = _fixture.DismissRuntimeDemoModeModal(ownedNow);
                    }

                    ToolResult shot = _fixture.Call("runtime_capture_screenshot", Args("project_name", proj));
                    string shotLane = "project_name-filtered";
                    if (!shot.Ok)
                    {
                        // SA Client window titles are template-driven
                        // ("Master (startup) page for HD1080 res", fourth V3
                        // live run) and contain no Project name, so the
                        // project-filtered lane legitimately finds nothing.
                        // Fall back to the tool's documented no-filter lane
                        // (first visible titled Citect32 window); safety here
                        // rests on the before-set being empty, so the only
                        // visible titled Citect32 Client can be this test's
                        // own launched Runtime. Both lanes logged verbatim.
                        _output.WriteLine(
                            "V3 StepH project-filtered screenshot failed verbatim: " + DescribeToolError(shot)
                            + "; trying no-filter lane (Args() with no project_name).");
                        shot = _fixture.Call("runtime_capture_screenshot", Args());
                        shotLane = "no-filter";
                    }

                    if (shot.Ok)
                    {
                        Dictionary<string, object> shotData = LiveFixture.DataOf(shot);
                        int shotW = Convert.ToInt32(shotData["width"]);
                        int shotH = Convert.ToInt32(shotData["height"]);
                        _output.WriteLine(
                            "V3 StepH runtime_capture_screenshot (" + shotLane + " lane): capture_source='"
                            + Convert.ToString(shotData["capture_source"]) + "', dims=" + shotW + "x" + shotH
                            + ", bytes=" + (shot.ImageBytes != null ? shot.ImageBytes.Length : 0)
                            + ", project_name='" + Convert.ToString(shotData["project_name"]) + "'.");
                        if (shotW > 200 && shotH > 110 && shot.ImageBytes != null && shot.ImageBytes.Length > 24
                            && shot.ImageBytes[0] == (byte)0x89)
                        {
                            AssertPngWithDims(shot.ImageBytes, shotW, shotH, "V3 runtime screenshot");
                            SaveV3Png(shot.ImageBytes, "v3-valvedemo-runtime.png");
                            screenshotProved = true;
                            screenshotEvidence = "runtime_capture_screenshot ok (" + shotLane + " lane), capture_source='"
                                + Convert.ToString(shotData["capture_source"]) + "', " + shotW + "x" + shotH
                                + " PNG, saved v3-valvedemo-runtime.png";
                            break;
                        }

                        screenshotEvidence = "capture returned " + shotW + "x" + shotH
                            + " (modal-sized or non-PNG); continuing bounded poll";
                        _output.WriteLine("V3 StepH " + screenshotEvidence + ".");
                    }
                    else
                    {
                        screenshotEvidence = "runtime_capture_screenshot verbatim: " + DescribeToolError(shot);
                        _output.WriteLine("V3 StepH screenshot attempt: " + screenshotEvidence + ".");
                    }

                    Thread.Sleep(3000);
                }
            }
            finally
            {
                List<int> ownedAtTeardown = _fixture.SnapshotRuntimePids()
                    .Where(p => !runtimeBefore.Contains(p)).ToList();
                screenshotEvidence = screenshotProved
                    ? screenshotEvidence
                    : screenshotEvidence + "; final owned pids=["
                        + string.Join(", ", ownedAtTeardown.Select(p => p.ToString()).ToArray()) + "], windows: "
                        + _fixture.DescribeRuntimeWindows(ownedAtTeardown);
                _fixture.TeardownRuntimeProcesses(runtimeBefore);
                List<int> runtimeAfter = _fixture.SnapshotRuntimePids();
                _output.WriteLine(
                    "V3 StepH runtime pids after teardown: [" + string.Join(", ", runtimeAfter.Select(p => p.ToString()).ToArray())
                    + "] (before-set preserved verbatim).");
                Assert.True(new HashSet<int>(runtimeAfter).SetEquals(runtimeBefore),
                    "Runtime teardown must leave exactly the before-set (foreign pids untouched, owned pids gone).");
            }

            _output.WriteLine(
                screenshotProved
                    ? "V3 StepH RUNTIME_SCREENSHOT_PROVED: " + screenshotEvidence + "."
                    : "V3 StepH RUNTIME_SCREENSHOT_NOT_PROVED (keyless Demo Mode / RuntimeManager bounded attempt exhausted; recorded honestly): "
                        + screenshotEvidence + ".");

            // Real workstation files untouched throughout.
            string masterHashAfter = FileSha256(realMasterPath);
            string iniHashAfter = FileSha256(realIniPath);
            _output.WriteLine("V3 real MASTER.DBF sha256(after)=" + masterHashAfter + " (unchanged=" + (masterHashAfter == masterHashBefore) + ").");
            _output.WriteLine("V3 real citect.ini sha256(after)=" + iniHashAfter + " (unchanged=" + (iniHashAfter == iniHashBefore) + ").");
            Assert.Equal(masterHashBefore, masterHashAfter);
            Assert.Equal(iniHashBefore, iniHashAfter);

            _output.WriteLine(
                "V3 gate complete: Steps A-G proved live (see verdicts above); StepH screenshotProved="
                + screenshotProved + ".");
        }

        // --------------------------------------------------------------
        // Ticket #48 V3.1 live hardening & two-screenshot animated
        // Runtime done gate (AnimDemoV31). Drives the REAL
        // CitechMcp.Server.exe over stdio JSON-RPC pinned to the temp
        // isolated Data\User root (--user-root + CITECHMCP_USER_ROOT),
        // an in-process Modbus TCP simulator on an ephemeral localhost
        // port (never the user's :1504 pump simulator), real library
        // Symbols in a Symbol Set, every V3.1 animation family via
        // mutate_graphics_page, inspect round-trip, 0-error compile,
        // configure_computer_setup on the temp ini, then Runtime +
        // CtAPI tag polling + TWO screenshots across a PLC state flip
        // with a pixel-diff proof. ADR-0020 quirks honoured: fill-colour
        // index-0 may not survive reopen (asserted tolerantly, logged),
        // touch repeat_rate never round-trips (not asserted).
        // --------------------------------------------------------------

        private const string V31Project = "AnimDemoV31";
        private const string V31Page = "AnimMain";
        private const string V31Cluster = "Cluster1";
        private const string V31Computer = "AnimServer";
        private const string V31Board = "AnimBoard";
        private const string V31PortName = "AnimPort";
        private const string V31IoDevice = "AnimPLC";
        private const string V31Equipment = "Plant.Anim01";
        private const string V31PumpTag = "Pump_Run";
        private const string V31TankTag = "Tank_Level";

        private static bool V31IsOk(JObject envelope)
        {
            return envelope != null && envelope["ok"] != null
                && envelope["ok"].Type == JTokenType.Boolean && (bool)envelope["ok"];
        }

        private static string V31ErrText(JObject envelope)
        {
            if (envelope == null) return "(null envelope)";
            JToken err = envelope["error"];
            if (err == null || err.Type == JTokenType.Null) return envelope.ToString(Formatting.None);
            string code = err["code"] != null ? err["code"].ToString(Formatting.None) : "(no code)";
            string msg = err["message"] != null ? (string)err["message"] : string.Empty;
            string details = err["details"] != null ? err["details"].ToString(Formatting.None) : string.Empty;
            string text = code + ": " + msg + " | details=" + details;
            return text.Length > 1600 ? text.Substring(0, 1600) + "...(truncated)" : text;
        }

        private JObject V31Call(LiveStdioClient client, string tool, Dictionary<string, object> args, string step, out byte[] image)
        {
            JObject envelope = client.CallTool(tool, args, out image);
            _output.WriteLine(
                "V31 " + step + " (" + tool + "): ok=" + V31IsOk(envelope)
                + (V31IsOk(envelope) ? string.Empty : " verbatim=" + V31ErrText(envelope))
                + (image != null ? ", image_bytes=" + image.Length : string.Empty) + ".");
            return envelope;
        }

        private JObject V31Call(LiveStdioClient client, string tool, Dictionary<string, object> args, string step)
        {
            byte[] image;
            return V31Call(client, tool, args, step, out image);
        }

        private JObject V31RequireData(JObject envelope, string step)
        {
            Assert.True(V31IsOk(envelope), "V31 step '" + step + "' FAILED verbatim: " + V31ErrText(envelope) + ".");
            JObject data = envelope["data"] as JObject;
            Assert.NotNull(data);
            return data;
        }

        private static string V31Str(JObject obj, string key)
        {
            if (obj == null) return null;
            JToken token = obj[key];
            if (token == null || token.Type == JTokenType.Null) return null;
            return token.Type == JTokenType.String ? (string)token : token.ToString(Formatting.None);
        }

        private static double V31Num(JObject obj, string key)
        {
            if (obj == null) return 0;
            JToken token = obj[key];
            if (token == null || token.Type == JTokenType.Null) return 0;
            return Convert.ToDouble(token, CultureInfo.InvariantCulture);
        }

        private static int V31Int(JObject obj, string key)
        {
            return (int)Math.Round(V31Num(obj, key));
        }

        private static bool V31Bool(JObject obj, string key)
        {
            if (obj == null) return false;
            JToken token = obj[key];
            return token != null && token.Type == JTokenType.Boolean && (bool)token;
        }

        private static JObject V31Obj(JObject obj, string key)
        {
            return obj == null ? null : obj[key] as JObject;
        }

        private static JArray V31Arr(JObject obj, string key)
        {
            return obj == null ? null : obj[key] as JArray;
        }

        private static JObject V31ByAn(JArray objects, int an)
        {
            if (objects == null) return null;
            foreach (JToken token in objects)
            {
                var row = token as JObject;
                if (row != null && V31Int(row, "an") == an) return row;
            }

            return null;
        }

        private static JObject V31StateByIndex(JArray states, int index)
        {
            if (states == null) return null;
            foreach (JToken token in states)
            {
                var row = token as JObject;
                if (row == null) continue;
                // fill/display states use "index"; Symbol Set frames use
                // "state_index" (SymbolSetFrame.ToDictionary) — accept both.
                int rowIndex = row["index"] != null ? V31Int(row, "index") : V31Int(row, "state_index");
                if (rowIndex == index) return row;
            }

            return null;
        }

        private static void V31AssertColor(JToken colorToken, string expectedHex, string label)
        {
            Assert.True(colorToken != null && colorToken.Type != JTokenType.Null,
                label + ": colour token missing (expected " + expectedHex + ").");
            if (colorToken.Type == JTokenType.String)
            {
                Assert.True(string.Equals((string)colorToken, expectedHex, StringComparison.OrdinalIgnoreCase),
                    label + ": expected colour " + expectedHex + ", got '" + (string)colorToken + "'.");
                return;
            }

            var colorObj = colorToken as JObject;
            Assert.True(colorObj != null && string.Equals(V31Str(colorObj, "color"), expectedHex, StringComparison.OrdinalIgnoreCase),
                label + ": expected colour " + expectedHex + ", got " + colorToken.ToString(Formatting.None) + ".");
        }

        private void V31SavePng(byte[] bytes, string fileName)
        {
            Assert.True(bytes != null && bytes.Length > 0, "V31 PNG evidence bytes missing for " + fileName + ".");
            const string preferredDirectory = @"C:\Users\DELL\.t3\userdata\providers\antigravity\ac0a3dfd6dddb20962cecff6ee5fe65e19d3923be20e52c5ab52ff877f7e4c32\antigravity-acp\brain\b38dfbc7-4099-44db-b3c5-102b5ba9d58d\scratch";
            string directory = Directory.Exists(preferredDirectory) ? preferredDirectory : Path.GetTempPath();
            try
            {
                Directory.CreateDirectory(directory);
                string destination = Path.Combine(directory, fileName);
                File.WriteAllBytes(destination, bytes);
                _output.WriteLine("V31 saved PNG evidence copy: " + destination + " (" + bytes.Length + " bytes).");
            }
            catch (Exception ex)
            {
                _output.WriteLine(
                    "V31 PNG evidence save to '" + directory + "' failed (non-fatal, bytes still asserted in-run): "
                    + ex.GetType().Name + ": " + ex.Message);
            }
        }

        private static void V31PngDims(byte[] bytes, out int width, out int height)
        {
            Assert.True(bytes != null && bytes.Length > 24, "V31 screenshot bytes missing/too small.");
            Assert.Equal((byte)0x89, bytes[0]);
            Assert.Equal((byte)'P', bytes[1]);
            Assert.Equal((byte)'N', bytes[2]);
            Assert.Equal((byte)'G', bytes[3]);
            width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
            height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        }

        private void V31PixelDiff(byte[] first, byte[] second, string label, out int changedPixels, out int totalPixels)
        {
            changedPixels = 0;
            totalPixels = 0;
            using (var msA = new MemoryStream(first))
            using (var msB = new MemoryStream(second))
            using (var bmpA = new Bitmap(msA))
            using (var bmpB = new Bitmap(msB))
            {
                Assert.Equal(bmpA.Width, bmpB.Width);
                Assert.Equal(bmpA.Height, bmpB.Height);
                totalPixels = bmpA.Width * bmpA.Height;
                var dataA = bmpA.LockBits(
                    new Rectangle(0, 0, bmpA.Width, bmpA.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var dataB = bmpB.LockBits(
                        new Rectangle(0, 0, bmpB.Width, bmpB.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int stride = Math.Abs(dataA.Stride);
                        var pixelsA = new byte[stride * dataA.Height];
                        var pixelsB = new byte[stride * dataB.Height];
                        Marshal.Copy(dataA.Scan0, pixelsA, 0, pixelsA.Length);
                        Marshal.Copy(dataB.Scan0, pixelsB, 0, pixelsB.Length);
                        for (int i = 0; i + 3 < pixelsA.Length; i += 4)
                        {
                            if (pixelsA[i] != pixelsB[i]
                                || pixelsA[i + 1] != pixelsB[i + 1]
                                || pixelsA[i + 2] != pixelsB[i + 2]
                                || pixelsA[i + 3] != pixelsB[i + 3])
                            {
                                changedPixels++;
                            }
                        }
                    }
                    finally
                    {
                        bmpB.UnlockBits(dataB);
                    }
                }
                finally
                {
                    bmpA.UnlockBits(dataA);
                }
            }

            double pct = totalPixels > 0 ? 100.0 * changedPixels / totalPixels : 0;
            _output.WriteLine(
                "V31 pixel-diff [" + label + "]: changed_pixels=" + changedPixels
                + " of " + totalPixels + " (" + pct.ToString("0.00", CultureInfo.InvariantCulture) + "% changed).");
        }

        /// <summary>Live tag values via runtime_read_tags, or null when the call
        /// is not ok (Runtime/CtAPI not ready yet during the poll).</summary>
        private Dictionary<string, string> V31TryReadTags(LiveStdioClient client)
        {
            byte[] image;
            JObject envelope = client.CallTool("runtime_read_tags", Args(
                "project_name", V31Project,
                "tag_names", new List<object> { V31PumpTag, V31TankTag }), out image);
            if (!V31IsOk(envelope)) return null;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            JArray tags = V31Arr(V31Obj(envelope, "data"), "tags");
            if (tags == null) return values;
            foreach (JToken token in tags)
            {
                var entry = token as JObject;
                if (entry == null || !V31Bool(entry, "ok")) continue;
                string name = V31Str(entry, "name");
                JToken valueToken = entry["value"];
                string value = valueToken == null || valueToken.Type == JTokenType.Null
                    ? null
                    : valueToken.Type == JTokenType.String ? (string)valueToken : valueToken.ToString(Formatting.None);
                if (name != null) values[name] = value;
            }

            return values;
        }

        private static bool V31TagEquals(Dictionary<string, string> values, string tag, int expected)
        {
            if (values == null) return false;
            string raw;
            if (!values.TryGetValue(tag, out raw) || string.IsNullOrWhiteSpace(raw)) return false;
            double parsed;
            return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                && (int)Math.Round(parsed) == expected;
        }

        private byte[] V31CaptureScreenshot(LiveStdioClient client, string label)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            string lastError = "(none)";
            while (DateTime.UtcNow < deadline)
            {
                byte[] image;
                JObject shot = client.CallTool("runtime_capture_screenshot", Args(
                    "project_name", V31Project), out image);
                string lane = "project_name-filtered";
                if (!V31IsOk(shot) || image == null)
                {
                    lastError = V31ErrText(shot);
                    // SA Client titles carry no Project name (ticket #41 Step H):
                    // fall back to the documented no-filter lane; safe here
                    // because this test's Runtime is the only one serving.
                    shot = client.CallTool("runtime_capture_screenshot", Args(), out image);
                    lane = "no-filter";
                    lastError = V31ErrText(shot);
                }

                if (V31IsOk(shot) && image != null && image.Length > 24 && image[0] == (byte)0x89)
                {
                    int w, h;
                    V31PngDims(image, out w, out h);
                    _output.WriteLine(
                        "V31 screenshot [" + label + "] (" + lane + " lane): dims=" + w + "x" + h
                        + ", bytes=" + image.Length + ".");
                    if (w > 200 && h > 110) return image;
                    lastError = "modal-sized capture " + w + "x" + h + "; retrying";
                }

                Thread.Sleep(3000);
            }

            Assert.Fail("V31 screenshot [" + label + "] never succeeded within 60s. Last verbatim: " + lastError);
            return null;
        }

        [LiveFact]
        public void Live_V31_AnimatedScadaLoop_TwoScreenshotRuntimeProof()
        {
            LiveGuard.EnsureLive();

            var hostProbe = new CitectHostEnvironment();
            string realUserRoot = hostProbe.ResolveUserRootPath().Path;
            string realDataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string realMasterPath = Path.Combine(realUserRoot, "MASTER.DBF");
            string realIniPath = Path.Combine(realDataRoot, "Config", "citect.ini");
            string masterHashBefore = FileSha256(realMasterPath);
            string iniHashBefore = FileSha256(realIniPath);
            _output.WriteLine("V31 real MASTER.DBF sha256(before)=" + masterHashBefore + " (" + realMasterPath + ").");
            _output.WriteLine("V31 real citect.ini sha256(before)=" + iniHashBefore + " (" + realIniPath + ").");

            // In-process Modbus TCP PLC simulator on an ephemeral port
            // (State 1 at boot). Never binds the user's :1504 simulator.
            using (var sim = new V31ModbusSimulator(false, 20))
            {
                _output.WriteLine(
                    "V31 Modbus simulator listening 127.0.0.1:" + sim.Port
                    + " (ephemeral; State1 Pump_Run=0 Tank_Level=20).");
                _fixture = new LiveFixture(_output, RegistryVariant.AnimDemoV31, V31Project);
                _fixture.V3StarterStyle = "situational_awareness";

                using (var client = LiveStdioClient.StartIsolated(_fixture.UserRootPath))
                {
                    client.CallTimeoutMs = 600000;
                    _output.WriteLine(
                        "V31 stdio server started isolated: --user-root " + _fixture.UserRootPath
                        + " (initialize handshake OK in StartIsolated).");

                    // ---------- Step 1: tools/list == 55 ----------
                    JArray tools = client.ListTools();
                    _output.WriteLine("V31 tools/list count=" + tools.Count + " (expected exactly 65).");
                    Assert.Equal(65, tools.Count);

                    // ---------- Step A: starter styles ----------
                    JObject stylesData = V31RequireData(
                        V31Call(client, "list_starter_styles", Args(), "list_starter_styles"),
                        "list_starter_styles");
                    JArray styleRows = V31Arr(stylesData, "styles");
                    Assert.True(styleRows != null && styleRows.Any(t =>
                        string.Equals(V31Str(t as JObject, "style"), "situational_awareness", StringComparison.OrdinalIgnoreCase)),
                        "situational_awareness starter style must be listed.");
                    _output.WriteLine("V31 StepA list_starter_styles: total_starters=" + V31Int(stylesData, "total_starters")
                        + ", styles=[" + string.Join(", ", styleRows.Select(t => V31Str(t as JObject, "style")).ToArray()) + "].");

                    // ---------- Step B: create project (SA) ----------
                    JObject createData = V31RequireData(V31Call(client, "create_project", Args(
                        "project_name", V31Project, "starter_style", "situational_awareness"), "create_project(SA)"),
                        "create_project(SA)");
                    _output.WriteLine(
                        "V31 StepB create_project: starter_name='" + V31Str(createData, "starter_name")
                        + "', starter_style='" + V31Str(createData, "starter_style") + "', directory='"
                        + V31Str(createData, "directory") + "'.");
                    Assert.Equal(_fixture.ProjectDirectoryPath, V31Str(createData, "directory"));

                    // ---------- Step C: topology + Modbus TCP + tags ----------
                    V31RequireData(V31Call(client, "provision_standalone_topology", Args(
                        "project_name", V31Project, "cluster_name", V31Cluster,
                        "computer_name", V31Computer, "dns_name", "localhost"), "provision_standalone_topology"),
                        "provision_standalone_topology");
                    _output.WriteLine("V31 StepC provision_standalone_topology OK (Cluster1/" + V31Computer + ").");

                    V31RequireData(V31Call(client, "provision_io_device", Args(
                        "project_name", V31Project, "preset", "modbus_tcp",
                        "io_device_name", V31IoDevice, "computer_name", V31Computer,
                        "board_name", V31Board, "port_name", V31PortName,
                        "port_overrides", Args("OPTIONS", "-I127.0.0.1 -P" + sim.Port + " -T"),
                        "unit_overrides", Args("ADDR", "1")), "provision_io_device(modbus_tcp)"),
                        "provision_io_device(modbus_tcp)");
                    _output.WriteLine(
                        "V31 StepC provision_io_device: preset=modbus_tcp MODNET/TCPIP -> 127.0.0.1:"
                        + sim.Port + " unit 1 (board " + V31Board + ", port " + V31PortName + ").");

                    V31RequireData(V31Call(client, "bulk_upsert_equipment", Args(
                        "project_name", V31Project,
                        "equipment", new List<object>
                        {
                            Args("name", "Plant", "cluster", V31Cluster),
                            Args("name", V31Equipment, "cluster", V31Cluster)
                        }), "bulk_upsert_equipment"), "bulk_upsert_equipment");

                    V31RequireData(V31Call(client, "bulk_upsert_variable_tags", Args(
                        "project_name", V31Project,
                        "tags", new List<object>
                        {
                            Args("name", V31PumpTag, "type", "DIGITAL", "io_device", V31IoDevice,
                                "address", "00001", "cluster", V31Cluster, "equipment", V31Equipment,
                                "item", "PumpRun", "comment", "V31.1 gate pump run coil 00001"),
                            Args("name", V31TankTag, "type", "INT", "io_device", V31IoDevice,
                                "address", "40001", "cluster", V31Cluster, "equipment", V31Equipment,
                                "item", "TankLevel", "comment", "V31.1 gate tank level register 40001")
                        }), "bulk_upsert_variable_tags"), "bulk_upsert_variable_tags");
                    _output.WriteLine("V31 StepC tags: Pump_Run DIGITAL 00001, Tank_Level INT 40001 on " + V31IoDevice + " OK.");

                    // ---------- Step D: library discovery ----------
                    JObject templateData = V31RequireData(V31Call(client, "search_graphics_library", Args(
                        "project_name", V31Project, "kind", "template", "limit", 50), "search(kind=template)"),
                        "search(kind=template)");
                    JArray templateEntries = V31Arr(templateData, "entries");
                    Assert.True(templateEntries != null && templateEntries.Count > 0,
                        "Template search must return real Templates.");
                    JObject chosenTemplate = null;
                    foreach (JToken token in templateEntries)
                    {
                        var e = token as JObject;
                        if (e != null
                            && string.Equals(V31Str(e, "name"), "blank@-HD1080", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(e, "library"), "situational_awareness", StringComparison.OrdinalIgnoreCase))
                        {
                            chosenTemplate = e;
                            break;
                        }
                    }

                    if (chosenTemplate == null)
                    {
                        foreach (JToken token in templateEntries)
                        {
                            var e = token as JObject;
                            if (e != null && (V31Str(e, "name") ?? string.Empty).StartsWith("blank@", StringComparison.OrdinalIgnoreCase))
                            {
                                chosenTemplate = e;
                                break;
                            }
                        }
                    }

                    if (chosenTemplate == null) chosenTemplate = templateEntries[0] as JObject;
                    string templateRef = V31Str(chosenTemplate, "library") + "." + V31Str(chosenTemplate, "name");
                    _output.WriteLine(
                        "V31 StepD chosen template: '" + templateRef + "' (total_count=" + V31Int(templateData, "total_count")
                        + ", source_project='" + V31Str(chosenTemplate, "source_project") + "').");

                    var symbolPool = new List<JObject>();
                    var poolKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string query in new[] { "pump", "valve", "motor" })
                    {
                        JObject qData = V31RequireData(V31Call(client, "search_graphics_library", Args(
                            "project_name", V31Project, "query", query, "kind", "symbol", "limit", 500),
                            "search(query=" + query + ",symbol)"), "search(query=" + query + ")");
                        JArray entries = V31Arr(qData, "entries");
                        _output.WriteLine(
                            "V31 StepD search(query=" + query + "): total_count=" + V31Int(qData, "total_count")
                            + ", entries=" + (entries == null ? 0 : entries.Count) + ".");
                        if (entries == null) continue;
                        foreach (JToken token in entries)
                        {
                            var e = token as JObject;
                            if (e == null) continue;
                            string key = V31Str(e, "library") + "|" + V31Str(e, "name");
                            if (poolKeys.Add(key)) symbolPool.Add(e);
                        }
                    }

                    Assert.True(symbolPool.Count >= 2,
                        "Symbol pool must contain at least 2 real Symbols (got " + symbolPool.Count + ").");

                    // Ranked distinct Symbol pairs for the Symbol Set: same
                    // library, off-like + on-like names preferred, shared
                    // stems boosted; fallback = first two distinct symbols
                    // in one library. Placement attempts try up to 8 pairs.
                    var candidatePairs = V31RankSymbolPairs(symbolPool);
                    _output.WriteLine(
                        "V31 StepD symbol-set candidate pairs (" + candidatePairs.Count + "): ["
                        + string.Join(" ;; ", candidatePairs.Take(8).Select(p =>
                            "'" + p.Item2 + "@" + p.Item1 + "'(off) vs '" + p.Item4 + "@" + p.Item3 + "'(on)").ToArray()) + "].");
                    Assert.True(candidatePairs.Count > 0, "No distinct same-library Symbol pair for the Symbol Set.");

                    // ---------- Studio-first session ----------
                    bool accepted = _fixture.AttemptStudioVariant();
                    _output.WriteLine("V31 session attempt: accepted=" + accepted + " verified=" + _fixture.LastAttemptVerified + ".");
                    Assert.True(accepted && _fixture.LastAttemptVerified,
                        "Studio-first session did not verify ProjectSelected == '" + V31Project + "'. Outcome: " + _fixture.VariantOutcomeSummary);
                    Assert.True(_fixture.LaunchPairedBuilderAndPoll(),
                        "Paired Builder launch did not verify ProjectSelected == '" + V31Project + "'. Paired: " + _fixture.PairedDiagnostic);

                    // ---------- Step E: page + Symbol Set + primitives ----------
                    JObject createPageData = null;
                    JObject createPageEnv = V31Call(client, "create_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page, "template_name", templateRef),
                        "create_graphics_page(explicit-template)");
                    if (!V31IsOk(createPageEnv))
                    {
                        string styleOnly = V31Str(chosenTemplate, "library");
                        _output.WriteLine("V31 explicit-template create failed verbatim: " + V31ErrText(createPageEnv)
                            + "; trying style-only create ('" + styleOnly + "').");
                        createPageEnv = V31Call(client, "create_graphics_page", Args(
                            "project_name", V31Project, "page_name", V31Page, "template_name", styleOnly),
                            "create_graphics_page(style-only)");
                    }

                    createPageData = V31RequireData(createPageEnv, "create_graphics_page(" + V31Page + ")");
                    _output.WriteLine("V31 StepE create_graphics_page data=" + createPageData.ToString(Formatting.None).Substring(0, Math.Min(400, createPageData.ToString(Formatting.None).Length)) + ".");

                    // Fresh-template inspect -> layout band (cooling-driver algorithm).
                    JObject insp0 = V31RequireData(V31Call(client, "inspect_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page), "inspect_graphics_page(template)"),
                        "inspect_graphics_page(template)");
                    JArray templateObjects = V31Arr(insp0, "objects");
                    double topBandBottom = 150;
                    double bottomLimitD = 1060;
                    if (templateObjects != null)
                    {
                        foreach (JToken token in templateObjects)
                        {
                            var o = token as JObject;
                            if (o == null) continue;
                            double oy = V31Num(o, "y");
                            double oh = V31Num(o, "height");
                            if (oy < 250 && oy + oh > topBandBottom) topBandBottom = oy + oh;
                            if (oy >= 900 && oy < bottomLimitD) bottomLimitD = oy;
                        }
                    }

                    int contentTop = (int)Math.Min(320, Math.Max(170, topBandBottom + 20));
                    int bottomLimit = (int)bottomLimitD;
                    int titleY = contentTop;
                    int symY = titleY + 70;
                    int midY = symY + 200;
                    int tankH = Math.Min(340, bottomLimit - 10 - midY);
                    int stateTextY = midY + 140;
                    int moveY = midY + 230;
                    int sliderY = moveY + 90;
                    Assert.True(tankH >= 180 && sliderY + 60 <= bottomLimit - 10,
                        "V31 layout overflow: contentTop=" + contentTop + " bottomLimit=" + bottomLimit
                        + " tankH=" + tankH + " sliderBottom=" + (sliderY + 60) + ".");
                    _output.WriteLine(
                        "V31 layout: content_top=" + contentTop + " bottom_limit=" + bottomLimit
                        + " titleY=" + titleY + " symY=" + symY + " midY=" + midY + " tankH=" + tankH + ".");

                    var anByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    Tuple<string, string, string, string> chosenPair = null;
                    int placementAttempts = 0;
                    foreach (var pair in candidatePairs.Take(8))
                    {
                        placementAttempts++;
                        var ops = new List<object>
                        {
                            Args("kind", "place_symbol_set", "x", 150, "y", symY,
                                "mode", "on_off",
                                "expressions", new List<object> { V31PumpTag },
                                "symbols", new List<object>
                                {
                                    Args("state_index", 0, "library_name", pair.Item1, "symbol_name", pair.Item2),
                                    Args("state_index", 1, "library_name", pair.Item3, "symbol_name", pair.Item4)
                                }),
                            Op("kind", "place_primitive", "primitive_type", "text", "x", 60, "y", titleY,
                                "width", 1700, "height", 55, "text", "AnimDemoV31 Animated SCADA Loop"),
                            Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 150, "y", midY,
                                "width", 200, "height", tankH),
                            Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 420, "y", midY,
                                "width", 360, "height", 120),
                            Op("kind", "place_primitive", "primitive_type", "text", "x", 420, "y", stateTextY,
                                "width", 360, "height", 70, "text", "STOPPED"),
                            Op("kind", "place_primitive", "primitive_type", "ellipse", "x", 420, "y", moveY,
                                "width", 70, "height", 70),
                            Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 420, "y", sliderY,
                                "width", 60, "height", 60),
                            Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 860, "y", midY,
                                "width", 100, "height", 100)
                        };
                        _output.WriteLine(
                            "V31 StepE placement attempt " + placementAttempts + ": SymbolSet off='"
                            + pair.Item2 + "@" + pair.Item1 + "' on='" + pair.Item4 + "@" + pair.Item3
                            + "' + 7 primitives (title/tank/status/text/move/slider/scratch).");
                        JObject mutateEnv = V31Call(client, "mutate_graphics_page", Args(
                            "project_name", V31Project, "page_name", V31Page, "operations", ops),
                            "mutate_graphics_page(placement attempt " + placementAttempts + ")");
                        if (!V31IsOk(mutateEnv))
                        {
                            _output.WriteLine("V31 placement attempt " + placementAttempts + " failed verbatim: "
                                + V31ErrText(mutateEnv) + "; trying next pair.");
                            continue;
                        }

                        JObject mutateData = V31Obj(mutateEnv, "data");
                        JArray applied = V31Arr(mutateData, "applied");
                        Assert.True(applied != null && applied.Count == ops.Count,
                            "Placement batch must report " + ops.Count + " applied rows (got "
                            + (applied == null ? 0 : applied.Count) + ").");
                        string[] keys = { "symbolset", "title", "tank", "status", "statetext", "move", "slider", "scratch" };
                        for (int i = 0; i < keys.Length; i++)
                        {
                            var row = applied[i] as JObject;
                            JToken anToken = row == null ? null : (row["an"] ?? row["animation_number"]);
                            JToken idxToken = row == null ? null : (row["index"] ?? row["operation_index"]);
                            int an = anToken != null ? Convert.ToInt32(anToken, CultureInfo.InvariantCulture) : -1;
                            int idx = idxToken != null ? Convert.ToInt32(idxToken, CultureInfo.InvariantCulture) : i;
                            // Prefer explicit index mapping; fall back to row position.
                            string key = idx >= 0 && idx < keys.Length ? keys[idx] : keys[i];
                            anByKey[key] = an;
                            Assert.True(an > 0, "Placement row for '" + key + "' has no AN: " + (row == null ? "(null)" : row.ToString(Formatting.None)));
                        }

                        chosenPair = pair;
                        _output.WriteLine(
                            "V31 StepE placement SUCCEEDED on attempt " + placementAttempts
                            + ": AN map [" + string.Join(", ", anByKey.Select(kv => kv.Key + "=" + kv.Value).ToArray()) + "].");
                        break;
                    }

                    Assert.True(chosenPair != null,
                        "No Symbol Set pair could be placed after " + placementAttempts + " attempts (see verbatim failures above).");
                    int tankAn = anByKey["tank"];
                    int statusAn = anByKey["status"];
                    int stateTextAn = anByKey["statetext"];
                    int titleAn = anByKey["title"];
                    int moveAn = anByKey["move"];
                    int sliderAn = anByKey["slider"];
                    int scratchAn = anByKey["scratch"];

                    // Batch B1: tank static TrueColor + dynamic fill level.
                    V31RequireData(V31Call(client, "mutate_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page,
                        "operations", new List<object>
                        {
                            Op("kind", "set_properties", "an", tankAn,
                                "properties", Args(
                                    "fill_color", "#00B4D8",
                                    "fill_level", Args(
                                        "expression", V31TankTag, "range_enabled", true,
                                        "range_min", 0.0, "range_max", 100.0,
                                        "offset_min", 0, "offset_max", 100,
                                        "direction", "up", "background_color", "#1E293B")))
                        }), "mutate tank fill_level"), "mutate tank fill_level");
                    _output.WriteLine("V31 StepE tank AN=" + tankAn + ": static fill_color #00B4D8 + fill_level up 0..100 bg #1E293B OK.");

                    // Batch B2: status threshold fill colour (TrueColor +
                    // flashing low state) + multi-action touch + access.
                    V31RequireData(V31Call(client, "mutate_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page,
                        "operations", new List<object>
                        {
                            Op("kind", "set_properties", "an", statusAn,
                                "properties", Args(
                                    "fill_color_animation", Args(
                                        "mode", "threshold",
                                        "expressions", new List<object> { V31TankTag },
                                        "range_enabled", true, "range_min", 0.0, "range_max", 100.0,
                                        "states", new List<object>
                                        {
                                            Args("index", 0,
                                                "color", Args("color", "#EF4444", "flash_color", "#FACC15"),
                                                "limit", 50, "operator", "<"),
                                            Args("index", 1, "color", "#22C55E", "limit", 50, "operator", ">=")
                                        }),
                                    "touch", Args(
                                        "down", Args("expression", "Pump_Run = 1", "log_message", "V31 pump start"),
                                        "up", Args("expression", "Pump_Run = 0")),
                                    "access", Args(
                                        "name", "AnimStatus",
                                        "description", "V3.1 animated tank status",
                                        "tooltip", "Tank level status",
                                        "disable", Args(
                                            "expression", "Tank_Level > 90",
                                            "insufficient_privilege", false, "style", "grayed"))))
                        }), "mutate status threshold+touch+access"), "mutate status threshold+touch+access");
                    _output.WriteLine("V31 StepE status AN=" + statusAn + ": threshold fill colour + touch down/up + access OK.");

                    // Batch B3: display states text + TrueColors.
                    V31RequireData(V31Call(client, "mutate_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page,
                        "operations", new List<object>
                        {
                            Op("kind", "set_properties", "an", stateTextAn,
                                "properties", Args(
                                    "text_color", "#F8FAFC",
                                    "display_states", Args(
                                        "mode", "on_off",
                                        "expressions", new List<object> { V31PumpTag },
                                        "states", new List<object>
                                        {
                                            Args("index", 0, "text", "STOPPED"),
                                            Args("index", 1, "text", "RUNNING")
                                        }))),
                            Op("kind", "set_properties", "an", titleAn,
                                "properties", Args("text_color", "#FFD166"))
                        }), "mutate display_states+textcolors"), "mutate display_states+textcolors");
                    _output.WriteLine("V31 StepE text AN=" + stateTextAn + ": display_states STOPPED/RUNNING + TrueColor text OK.");

                    // Batch B4: movement transformation.
                    V31RequireData(V31Call(client, "mutate_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page,
                        "operations", new List<object>
                        {
                            Op("kind", "set_properties", "an", moveAn,
                                "properties", Args(
                                    "movement", Args(
                                        "horizontal", Args(
                                            "expression", V31TankTag, "range_enabled", true,
                                            "range_min", 0.0, "range_max", 100.0,
                                            "offset_min", 0, "offset_max", 200))))
                        }), "mutate movement"), "mutate movement");
                    _output.WriteLine("V31 StepE move AN=" + moveAn + ": movement.horizontal Tank_Level 0..100 -> 0..200px OK.");

                    // Batch B5: interactive slider.
                    V31RequireData(V31Call(client, "mutate_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page,
                        "operations", new List<object>
                        {
                            Op("kind", "set_properties", "an", sliderAn,
                                "properties", Args(
                                    "slider", Args(
                                        "horizontal", Args(
                                            "expression", V31TankTag, "continuous_update", true,
                                            "offset_min", 0, "offset_max", 200))))
                        }), "mutate slider"), "mutate slider");
                    _output.WriteLine("V31 StepE slider AN=" + sliderAn + ": slider.horizontal Tank_Level OK.");

                    // Batches B6/B7: explicit-null clear proof on scratch.
                    V31RequireData(V31Call(client, "mutate_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page,
                        "operations", new List<object>
                        {
                            Op("kind", "set_properties", "an", scratchAn,
                                "properties", Args(
                                    "fill_level", Args(
                                        "expression", V31TankTag, "background_color", "#334155")))
                        }), "mutate scratch set fill_level"), "mutate scratch set fill_level");
                    V31RequireData(V31Call(client, "mutate_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page,
                        "operations", new List<object>
                        {
                            Op("kind", "set_properties", "an", scratchAn,
                                "properties", Args("fill_level", null))
                        }), "mutate scratch clear fill_level (explicit null)"), "mutate scratch clear fill_level (explicit null)");
                    _output.WriteLine("V31 StepE scratch AN=" + scratchAn + ": fill_level set then cleared via explicit null OK.");

                    // ---------- Step E2: inspect round-trip ----------
                    JObject inspData = V31RequireData(V31Call(client, "inspect_graphics_page", Args(
                        "project_name", V31Project, "page_name", V31Page), "inspect_graphics_page(animated)"),
                        "inspect_graphics_page(animated)");
                    JArray pageObjects = V31Arr(inspData, "objects");
                    Assert.True(pageObjects != null && pageObjects.Count > 0, "Animated inspect must return objects.");

                    JObject ssObj = V31ByAn(pageObjects, anByKey["symbolset"]);
                    Assert.True(ssObj != null, "SymbolSet object AN " + anByKey["symbolset"] + " missing from inspect.");
                    JObject ssBlock = V31Obj(ssObj, "symbol_set");
                    Assert.True(ssBlock != null, "SymbolSet object must carry symbol_set block; got " + ssObj.ToString(Formatting.None));
                    Assert.Equal("on_off", V31Str(ssBlock, "mode"));
                    JArray ssExprs = V31Arr(ssBlock, "expressions");
                    Assert.True(ssExprs != null && ssExprs.Count >= 1 && string.Equals((string)ssExprs[0], V31PumpTag, StringComparison.OrdinalIgnoreCase),
                        "symbol_set expressions[0] must be Pump_Run; got " + (ssExprs == null ? "(null)" : ssExprs.ToString(Formatting.None)) + ".");
                    JArray ssSymbols = V31Arr(ssBlock, "symbols");
                    Assert.True(ssSymbols != null && ssSymbols.Count >= 2,
                        "symbol_set must round-trip 2 frames; got " + (ssSymbols == null ? "(null)" : ssSymbols.ToString(Formatting.None)) + ".");
                    JObject frame0 = V31StateByIndex(ssSymbols, 0);
                    JObject frame1 = V31StateByIndex(ssSymbols, 1);
                    Assert.True(frame0 != null && frame1 != null,
                        "symbol_set frames 0/1 must both round-trip; symbols=" + ssSymbols.ToString(Formatting.None) + ".");
                    Assert.True(string.Equals(V31Str(frame0, "symbol_name"), chosenPair.Item2, StringComparison.OrdinalIgnoreCase),
                        "frame0 symbol must be '" + chosenPair.Item2 + "', got '" + V31Str(frame0, "symbol_name") + "'.");
                    Assert.True(string.Equals(V31Str(frame1, "symbol_name"), chosenPair.Item4, StringComparison.OrdinalIgnoreCase),
                        "frame1 symbol must be '" + chosenPair.Item4 + "', got '" + V31Str(frame1, "symbol_name") + "'.");
                    _output.WriteLine(
                        "V31 inspect symbol_set: mode=on_off expr=Pump_Run frames=[0:'" + V31Str(frame0, "symbol_name")
                        + "@" + V31Str(frame0, "library_name") + "', 1:'" + V31Str(frame1, "symbol_name")
                        + "@" + V31Str(frame1, "library_name") + "'] (chosen off '" + chosenPair.Item2 + "@" + chosenPair.Item1
                        + "' / on '" + chosenPair.Item4 + "@" + chosenPair.Item3 + "').");

                    JObject tankObj = V31ByAn(pageObjects, tankAn);
                    Assert.True(tankObj != null, "Tank object AN " + tankAn + " missing from inspect.");
                    JObject fillLevel = V31Obj(tankObj, "fill_level");
                    Assert.True(fillLevel != null, "Tank must carry fill_level block; got " + tankObj.ToString(Formatting.None));
                    Assert.Equal(V31TankTag, V31Str(fillLevel, "expression"));
                    Assert.True(V31Bool(fillLevel, "range_enabled"), "fill_level.range_enabled must round-trip true.");
                    Assert.Equal(0.0, V31Num(fillLevel, "range_min"));
                    Assert.Equal(100.0, V31Num(fillLevel, "range_max"));
                    Assert.Equal("up", V31Str(fillLevel, "direction"));
                    Assert.Equal(100, V31Int(fillLevel, "offset_max"));
                    V31AssertColor(fillLevel["background_color"], "#1E293B", "fill_level.background_color");
                    Assert.True(string.Equals(V31Str(tankObj, "fill_color_hex"), "#00B4D8", StringComparison.OrdinalIgnoreCase),
                        "Tank static TrueColor fill_color_hex must be #00B4D8, got '" + (V31Str(tankObj, "fill_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V31 inspect tank: fill_level Tank_Level 0..100 up bg #1E293B + fill_color_hex #00B4D8 round-trip OK.");

                    JObject statusObj = V31ByAn(pageObjects, statusAn);
                    Assert.True(statusObj != null, "Status object AN " + statusAn + " missing from inspect.");
                    JObject fillAnim = V31Obj(statusObj, "fill_color_animation");
                    Assert.True(fillAnim != null, "Status must carry fill_color_animation block; got " + statusObj.ToString(Formatting.None));
                    Assert.Equal("threshold", V31Str(fillAnim, "mode"));
                    JArray faExprs = V31Arr(fillAnim, "expressions");
                    Assert.True(faExprs != null && faExprs.Count >= 1 && string.Equals((string)faExprs[0], V31TankTag, StringComparison.OrdinalIgnoreCase),
                        "fill_color_animation expression must be Tank_Level.");
                    Assert.True(V31Bool(fillAnim, "range_enabled"), "fill_color_animation.range_enabled must round-trip true.");
                    Assert.Equal(100.0, V31Num(fillAnim, "range_max"));
                    JArray faStates = V31Arr(fillAnim, "states");
                    JObject fa1 = V31StateByIndex(faStates, 1);
                    Assert.True(fa1 != null, "Threshold state index 1 must round-trip (index-0 persistence quirk, ADR-0020 §6, does not apply); states="
                        + (faStates == null ? "(null)" : faStates.ToString(Formatting.None)) + ".");
                    V31AssertColor(fa1["color"], "#22C55E", "threshold state1.color");
                    Assert.Equal(50, V31Int(fa1, "limit"));
                    Assert.Equal(">=", V31Str(fa1, "operator"));
                    JObject fa0 = V31StateByIndex(faStates, 0);
                    if (fa0 == null)
                    {
                        _output.WriteLine(
                            "V31 inspect threshold state0 ABSENT after reopen — recorded ADR-0020 §6 idx-0 persistence quirk "
                            + "(page file may still hold it; runtime rendering is the verdict). states="
                            + (faStates == null ? "(null)" : faStates.ToString(Formatting.None)) + ".");
                    }
                    else
                    {
                        V31AssertColor(fa0["color"], "#EF4444", "threshold state0.color");
                        _output.WriteLine("V31 inspect threshold state0 present: color " + fa0["color"].ToString(Formatting.None)
                            + " limit=" + V31Int(fa0, "limit") + " operator='" + V31Str(fa0, "operator") + "'.");
                    }

                    _output.WriteLine("V31 inspect status fill_color_animation: mode=threshold expr=Tank_Level range 0..100 state1 #22C55E >=50 round-trip OK.");
                    JObject touchBlock = V31Obj(statusObj, "touch");
                    Assert.True(touchBlock != null, "Status must carry touch block; got " + statusObj.ToString(Formatting.None));
                    JObject touchDown = V31Obj(touchBlock, "down");
                    JObject touchUp = V31Obj(touchBlock, "up");
                    Assert.True(touchDown != null && string.Equals(V31Str(touchDown, "expression"), "Pump_Run = 1", StringComparison.Ordinal),
                        "touch.down.expression must round-trip 'Pump_Run = 1', got " + (touchDown == null ? "(absent)" : touchDown.ToString(Formatting.None)) + ".");
                    Assert.True(touchUp != null && string.Equals(V31Str(touchUp, "expression"), "Pump_Run = 0", StringComparison.Ordinal),
                        "touch.up.expression must round-trip 'Pump_Run = 0', got " + (touchUp == null ? "(absent)" : touchUp.ToString(Formatting.None)) + ".");
                    _output.WriteLine("V31 inspect status touch: down 'Pump_Run = 1' + up 'Pump_Run = 0' round-trip OK (repeat_rate 0-readback quirk not asserted, ADR-0020 §1).");
                    JObject accessBlock = V31Obj(statusObj, "access");
                    Assert.True(accessBlock != null, "Status must carry access block; got " + statusObj.ToString(Formatting.None));
                    Assert.Equal("AnimStatus", V31Str(accessBlock, "name"));
                    Assert.True((V31Str(accessBlock, "tooltip") ?? string.Empty).IndexOf("Tank level", StringComparison.OrdinalIgnoreCase) >= 0,
                        "access.tooltip must round-trip, got '" + V31Str(accessBlock, "tooltip") + "'.");
                    JObject disableBlock = V31Obj(accessBlock, "disable");
                    Assert.True(disableBlock != null && string.Equals(V31Str(disableBlock, "expression"), "Tank_Level > 90", StringComparison.Ordinal),
                        "access.disable.expression must round-trip, got " + (disableBlock == null ? "(absent)" : disableBlock.ToString(Formatting.None)) + ".");
                    Assert.Equal("grayed", V31Str(disableBlock, "style"));
                    _output.WriteLine("V31 inspect status access: name AnimStatus + tooltip + disable 'Tank_Level > 90' grayed round-trip OK.");

                    JObject textObj = V31ByAn(pageObjects, stateTextAn);
                    Assert.True(textObj != null, "State text object AN " + stateTextAn + " missing from inspect.");
                    JObject displayStates = V31Obj(textObj, "display_states");
                    Assert.True(displayStates != null, "Text must carry display_states block; got " + textObj.ToString(Formatting.None));
                    Assert.Equal("on_off", V31Str(displayStates, "mode"));
                    JArray dsExprs = V31Arr(displayStates, "expressions");
                    Assert.True(dsExprs != null && dsExprs.Count >= 1 && string.Equals((string)dsExprs[0], V31PumpTag, StringComparison.OrdinalIgnoreCase),
                        "display_states expression must be Pump_Run.");
                    JArray dsStates = V31Arr(displayStates, "states");
                    JObject ds0 = V31StateByIndex(dsStates, 0);
                    JObject ds1 = V31StateByIndex(dsStates, 1);
                    Assert.True(ds0 != null && string.Equals(V31Str(ds0, "text"), "STOPPED", StringComparison.Ordinal),
                        "display_states[0] must be STOPPED, got " + (ds0 == null ? "(absent)" : ds0.ToString(Formatting.None)) + ".");
                    Assert.True(ds1 != null && string.Equals(V31Str(ds1, "text"), "RUNNING", StringComparison.Ordinal),
                        "display_states[1] must be RUNNING, got " + (ds1 == null ? "(absent)" : ds1.ToString(Formatting.None)) + ".");
                    Assert.True(string.Equals(V31Str(textObj, "text_color_hex"), "#F8FAFC", StringComparison.OrdinalIgnoreCase),
                        "State text text_color_hex must be #F8FAFC, got '" + (V31Str(textObj, "text_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V31 inspect text: display_states on_off Pump_Run [0 STOPPED, 1 RUNNING] + text_color_hex #F8FAFC round-trip OK.");

                    JObject titleObj = V31ByAn(pageObjects, titleAn);
                    Assert.True(titleObj != null, "Title object AN " + titleAn + " missing from inspect.");
                    Assert.True(string.Equals(V31Str(titleObj, "text_color_hex"), "#FFD166", StringComparison.OrdinalIgnoreCase),
                        "Title text_color_hex must be #FFD166, got '" + (V31Str(titleObj, "text_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V31 inspect title: text_color_hex #FFD166 static TrueColor round-trip OK.");

                    JObject moveObj = V31ByAn(pageObjects, moveAn);
                    Assert.True(moveObj != null, "Movement object AN " + moveAn + " missing from inspect.");
                    JObject movementH = V31Obj(V31Obj(moveObj, "movement"), "horizontal");
                    Assert.True(movementH != null, "Movement object must carry movement.horizontal; got " + moveObj.ToString(Formatting.None));
                    Assert.Equal(V31TankTag, V31Str(movementH, "expression"));
                    Assert.True(V31Bool(movementH, "range_enabled"), "movement.range_enabled must round-trip true.");
                    Assert.Equal(0.0, V31Num(movementH, "range_min"));
                    Assert.Equal(100.0, V31Num(movementH, "range_max"));
                    Assert.Equal(0, V31Int(movementH, "offset_min"));
                    Assert.Equal(200, V31Int(movementH, "offset_max"));
                    _output.WriteLine("V31 inspect movement: horizontal Tank_Level 0..100 -> offsets 0..200 round-trip OK.");

                    JObject sliderObj = V31ByAn(pageObjects, sliderAn);
                    Assert.True(sliderObj != null, "Slider object AN " + sliderAn + " missing from inspect.");
                    JObject sliderH = V31Obj(V31Obj(sliderObj, "slider"), "horizontal");
                    Assert.True(sliderH != null, "Slider object must carry slider.horizontal; got " + sliderObj.ToString(Formatting.None));
                    Assert.Equal(V31TankTag, V31Str(sliderH, "expression"));
                    Assert.Equal(200, V31Int(sliderH, "offset_max"));
                    _output.WriteLine("V31 inspect slider: horizontal Tank_Level offsets 0..200 round-trip OK (continuous_update="
                        + (sliderH["continuous_update"] == null ? "(absent)" : sliderH["continuous_update"].ToString(Formatting.None)) + ").");

                    JObject scratchObj = V31ByAn(pageObjects, scratchAn);
                    Assert.True(scratchObj != null, "Scratch object AN " + scratchAn + " missing from inspect.");
                    Assert.True(scratchObj["fill_level"] == null || scratchObj["fill_level"].Type == JTokenType.Null,
                        "Scratch fill_level must be OMITTED after explicit-null clear; got "
                        + (scratchObj["fill_level"] == null ? "(absent)" : scratchObj["fill_level"].ToString(Formatting.None)) + ".");
                    _output.WriteLine("V31 inspect scratch: fill_level omitted after explicit-null clear (null-clear semantics proved).");

                    // ---------- Step F: params + pack + compile ----------
                    _fixture.CloseLaunchedSessionForPack();
                    var paramRows = new List<object>
                    {
                        Args("section", "Page", "name", "Startup", "value", V31Page, "comment", "V31.1 live gate startup page"),
                        Args("section", "MultiMonitors", "name", "StartupPageScreen1", "value", V31Page, "comment", "V31.1 live gate SA screen startup page")
                    };
                    JObject paramEnv = V31Call(client, "bulk_upsert_parameters", Args(
                        "project_name", V31Project, "parameters", paramRows), "bulk_upsert_parameters(Startup)");
                    JObject paramData = V31RequireData(paramEnv, "bulk_upsert_parameters(Startup)");
                    _output.WriteLine("V31 StepF bulk_upsert_parameters data=" + paramData.ToString(Formatting.None));
                    JArray paramWarnings = paramEnv["warnings"] as JArray;
                    if (paramWarnings != null)
                    {
                        Assert.True(paramWarnings.All(w => (w.ToString(Formatting.None)).IndexOf("startup_page_not_found", StringComparison.OrdinalIgnoreCase) < 0),
                            "No startup_page_not_found warning expected (AnimMain exists in PAGES.DBF).");
                    }

                    JObject packData = V31RequireData(V31Call(client, "pack_project", Args(
                        "project_name", V31Project), "pack_project"), "pack_project");
                    _output.WriteLine("V31 StepF pack_project: removed_records=" + V31Int(packData, "removed_records") + ".");

                    _fixture.RelaunchStudioFirstSession();
                    // Stale-RCW retry (harness iteration, cooling-driver proven
                    // pattern): the stdio server's bridge still holds the DEAD
                    // Builder RCW from the pre-pack session; its first
                    // post-relaunch call fails 0x800706BA, the bridge resets
                    // the dead session (ADR-0015 ResetComSessionOnSta), and
                    // the NEXT call re-binds to the relaunched Builder. This
                    // is the bridge's documented "next call re-binds"
                    // semantics, not a #44-#47 defect — retry bounded.
                    JObject compileEnv = null;
                    for (int compileAttempt = 1; compileAttempt <= 3; compileAttempt++)
                    {
                        compileEnv = V31Call(client, "compile_project", Args(
                            "project_name", V31Project, "pack_first", false),
                            "compile_project(clean) attempt " + compileAttempt);
                        if (V31IsOk(compileEnv)) break;
                        string errText = V31ErrText(compileEnv);
                        if (errText.IndexOf("800706BA", StringComparison.OrdinalIgnoreCase) >= 0 && compileAttempt < 3)
                        {
                            _output.WriteLine(
                                "V31 compile attempt " + compileAttempt + " hit stale-RCW 0x800706BA (dead pre-pack Builder); "
                                + "bridge reset done by design — retrying so it re-binds to the relaunched Builder.");
                            Thread.Sleep(3000);
                            continue;
                        }

                        break;
                    }

                    JObject compileData = V31RequireData(compileEnv, "compile_project(clean)");
                    JArray diagnostics = V31Arr(compileData, "diagnostics");
                    string diagText = diagnostics == null ? "(none)" : diagnostics.ToString(Formatting.None);
                    _output.WriteLine(
                        "V31 StepF compile: success=" + V31Bool(compileData, "success")
                        + ", diagnostics=" + (diagnostics == null ? 0 : diagnostics.Count)
                        + ", verbatim=" + (diagText.Length > 1200 ? diagText.Substring(0, 1200) + "...(truncated)" : diagText) + ".");
                    Assert.True(V31Bool(compileData, "success"), "compile_project must succeed (0 ERROR/FATAL). Diagnostics: " + diagText);
                    if (diagnostics != null)
                    {
                        foreach (JToken token in diagnostics)
                        {
                            var d = token as JObject;
                            string severity = d == null ? null : V31Str(d, "severity");
                            Assert.False(
                                string.Equals(severity, "ERROR", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(severity, "FATAL", StringComparison.OrdinalIgnoreCase),
                                "Compile diagnostic must not be ERROR/FATAL: " + (d == null ? token.ToString(Formatting.None) : d.ToString(Formatting.None)));
                        }
                    }

                    _output.WriteLine("V31 StepF compile verdict: success=true with zero ERROR/FATAL diagnostics (asserted).");

                    // ---------- Step G: configure_computer_setup (temp ini) ----------
                    _fixture.CloseLaunchedSessionForPack();
                    string iniPath = _fixture.TempIniPathValue;
                    _output.WriteLine("V31 StepG temp ini: " + iniPath);
                    Assert.True(!string.IsNullOrEmpty(iniPath) && File.Exists(iniPath),
                        "Temp sibling Config\\citect.ini must exist for configure_computer_setup.");
                    // Harness iteration (live run 3 evidence): Citect Studio's
                    // own ini convergence during the relaunched compile
                    // session had already rewritten/removed the seeded stale
                    // [Page]Startup=OldStalePage from the TEMP ini before
                    // configure ran (no production code path writes that key;
                    // ParameterService only warns). Log the [Page] section
                    // verbatim, then re-seed the harness-owned temp ini so
                    // the configure clearing proof (dry OldStalePage->removed,
                    // live removal) still proves the real behaviour.
                    const string v31IniEncodingName = "V31 StepG";
                    string iniTextBefore = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    var pageSectionLines = new List<string>();
                    bool inPageSection = false;
                    foreach (string rawLine in iniTextBefore.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                    {
                        string trimmed = rawLine.Trim();
                        if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                        {
                            inPageSection = string.Equals(trimmed, "[Page]", StringComparison.OrdinalIgnoreCase);
                            if (inPageSection) pageSectionLines.Add(rawLine);
                            continue;
                        }

                        if (inPageSection) pageSectionLines.Add(rawLine);
                    }

                    _output.WriteLine("V31 StepG temp ini [Page] section before configure: ["
                        + string.Join(" | ", pageSectionLines.ToArray()) + "].");
                    if (!iniTextBefore.Contains("Startup=OldStalePage"))
                    {
                        _output.WriteLine(
                            "V31 StepG stale seed absent (Studio convergence during relaunched session) — re-seeding "
                            + "Startup=OldStalePage (+ ScanTime=250 if missing) into the TEMP ini only: " + v31IniEncodingName + ".");
                        var reseeded = new List<string>();
                        string sectionNow = null;
                        bool pageSeededNow = false;
                        bool scanSeededNow = false;
                        foreach (string rawLine in iniTextBefore.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                        {
                            string trimmed = rawLine.Trim();
                            if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                            {
                                sectionNow = trimmed;
                                reseeded.Add(rawLine);
                                if (string.Equals(sectionNow, "[Page]", StringComparison.OrdinalIgnoreCase))
                                {
                                    pageSeededNow = true;
                                    reseeded.Add("Startup=OldStalePage");
                                }

                                continue;
                            }

                            if (string.Equals(sectionNow ?? string.Empty, "[Page]", StringComparison.OrdinalIgnoreCase))
                            {
                                int eq = rawLine.IndexOf('=');
                                string key = eq > 0 ? rawLine.Substring(0, eq).Trim() : null;
                                if (string.Equals(key, "Startup", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue; // replaced by the seeded line above
                                }

                                if (string.Equals(key, "ScanTime", StringComparison.OrdinalIgnoreCase))
                                {
                                    scanSeededNow = true;
                                }
                            }

                            reseeded.Add(rawLine);
                        }

                        if (!pageSeededNow)
                        {
                            reseeded.Add("[Page]");
                            reseeded.Add("Startup=OldStalePage");
                        }

                        if (!scanSeededNow)
                        {
                            int startupIdx = reseeded.FindIndex(l => string.Equals(l.Trim(), "Startup=OldStalePage", StringComparison.OrdinalIgnoreCase));
                            reseeded.Insert(startupIdx >= 0 ? startupIdx + 1 : reseeded.Count, "ScanTime=250");
                        }

                        File.WriteAllLines(iniPath, reseeded.ToArray(), Encoding.GetEncoding(1252));
                        iniTextBefore = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    }

                    string iniHashDryBefore = FileSha256(iniPath);
                    Assert.Contains("Startup=OldStalePage", iniTextBefore);
                    _output.WriteLine("V31 StepG ini sha256(before dry_run)=" + iniHashDryBefore + " (stale [Page]Startup=OldStalePage seeded).");

                    JObject dryData = V31RequireData(V31Call(client, "configure_computer_setup", Args(
                        "project_name", V31Project, "dry_run", true), "configure_computer_setup(dry_run)"),
                        "configure_computer_setup(dry_run)");
                    _output.WriteLine(
                        "V31 StepG configure(dry_run): startup_page_from_param='" + V31Str(dryData, "startup_page_from_param")
                        + "', change_count=" + V31Int(dryData, "change_count") + ", changes=" + (V31Arr(dryData, "changes") == null ? "(null)" : V31Arr(dryData, "changes").ToString(Formatting.None)) + ".");
                    Assert.Equal(V31Page, V31Str(dryData, "startup_page_from_param"));
                    Assert.Equal(iniHashDryBefore, FileSha256(iniPath));
                    _output.WriteLine("V31 StepG dry_run left temp ini bytes UNCHANGED (sha256 identical).");
                    JArray dryChanges = V31Arr(dryData, "changes");
                    Assert.True(dryChanges != null && dryChanges.Any(t =>
                        {
                            var c = t as JObject;
                            return c != null
                                && string.Equals(V31Str(c, "section"), "Page", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(c, "key"), "Startup", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(c, "before"), "OldStalePage", StringComparison.Ordinal)
                                && (c["after"] == null || c["after"].Type == JTokenType.Null);
                        }), "Dry diff must remove stale [Page]Startup=OldStalePage. Changes: "
                        + (dryChanges == null ? "(null)" : dryChanges.ToString(Formatting.None)));

                    JObject liveData = V31RequireData(V31Call(client, "configure_computer_setup", Args(
                        "project_name", V31Project, "dry_run", false), "configure_computer_setup(live)"),
                        "configure_computer_setup(live)");
                    _output.WriteLine(
                        "V31 StepG configure(live): operation_id='" + V31Str(liveData, "operation_id")
                        + "', change_count=" + V31Int(liveData, "change_count") + ".");
                    Assert.False(string.IsNullOrWhiteSpace(V31Str(liveData, "operation_id")));
                    string iniTextAfter = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    Assert.DoesNotContain("Startup=OldStalePage", iniTextAfter);
                    Assert.Contains("ScanTime=250", iniTextAfter);
                    Assert.Contains("[Client]", iniTextAfter);
                    _output.WriteLine("V31 StepG live ini verdict: stale [Page]Startup removed, ScanTime preserved, [Client] written (asserted in text).");

                    // ---------- Step H: Runtime + two screenshots ----------
                    List<int> runtimeBefore = _fixture.SnapshotRuntimePids();
                    _output.WriteLine("V31 StepH runtime pids before: [" + string.Join(", ", runtimeBefore.Select(p => p.ToString()).ToArray()) + "].");
                    JObject startEnv = V31Call(client, "runtime_start", Args("project_name", V31Project), "runtime_start");
                    _output.WriteLine(
                        "V31 StepH runtime_start: ok=" + V31IsOk(startEnv)
                        + (V31IsOk(startEnv)
                            ? ", data=" + (startEnv["data"] == null ? "(null)" : startEnv["data"].ToString(Formatting.None))
                            : ", verbatim=" + V31ErrText(startEnv) + "."));

                    bool modalDone = false;
                    byte[] shot1 = null;
                    byte[] shot2 = null;
                    try
                    {
                        // Poll State 1 (Pump_Run=0, Tank_Level=20).
                        string lastDesc = "(none yet)";
                        bool state1 = false;
                        DateTime deadline1 = DateTime.UtcNow.AddSeconds(150);
                        while (DateTime.UtcNow < deadline1 && !state1)
                        {
                            List<int> ownedNow = _fixture.SnapshotRuntimePids()
                                .Where(p => !runtimeBefore.Contains(p)).ToList();
                            if (ownedNow.Count > 0 && !modalDone)
                            {
                                modalDone = _fixture.DismissRuntimeDemoModeModal(ownedNow);
                                if (modalDone) _output.WriteLine("V31 StepH demo-mode modal dismissed on OWNED Runtime pid(s): [" + string.Join(", ", ownedNow.Select(p => p.ToString()).ToArray()) + "].");
                            }

                            Dictionary<string, string> values = V31TryReadTags(client);
                            string desc = values == null
                                ? "(read_tags not ok yet)"
                                : "Pump_Run=" + (values.ContainsKey(V31PumpTag) ? values[V31PumpTag] : "(absent)")
                                    + " Tank_Level=" + (values.ContainsKey(V31TankTag) ? values[V31TankTag] : "(absent)");
                            if (!string.Equals(desc, lastDesc, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V31 StepH State1 poll: " + desc + ".");
                                lastDesc = desc;
                            }

                            if (V31TagEquals(values, V31PumpTag, 0) && V31TagEquals(values, V31TankTag, 20))
                            {
                                state1 = true;
                            }
                            else
                            {
                                Thread.Sleep(2000);
                            }
                        }

                        Assert.True(state1,
                            "Runtime never served State1 (Pump_Run=0, Tank_Level=20) from the Modbus simulator within 150s. Last: "
                            + lastDesc + ". Simulator requests=" + sim.RequestCount + ". Server stderr tail: " + client.StderrTail());
                        _output.WriteLine("V31 StepH State1 SERVED: Pump_Run=0 Tank_Level=20 via live Modbus TCP (" + sim.RequestCount + " requests so far).");

                        shot1 = V31CaptureScreenshot(client, "State1");
                        int w1, h1;
                        V31PngDims(shot1, out w1, out h1);
                        Assert.True(w1 > 200 && h1 > 110, "Screenshot1 dims must exceed modal size (got " + w1 + "x" + h1 + ").");
                        V31SavePng(shot1, "v31-runtime-state1.png");

                        // Flip the PLC to State 2.
                        sim.SetState(true, 85);
                        _output.WriteLine("V31 StepH simulator flipped to State2 (Pump_Run=1, Tank_Level=85); polling CtAPI...");
                        string lastDesc2 = "(none yet)";
                        bool state2 = false;
                        DateTime deadline2 = DateTime.UtcNow.AddSeconds(150);
                        while (DateTime.UtcNow < deadline2 && !state2)
                        {
                            List<int> ownedNow2 = _fixture.SnapshotRuntimePids()
                                .Where(p => !runtimeBefore.Contains(p)).ToList();
                            if (ownedNow2.Count > 0 && !modalDone)
                            {
                                modalDone = _fixture.DismissRuntimeDemoModeModal(ownedNow2);
                            }

                            Dictionary<string, string> values2 = V31TryReadTags(client);
                            string desc2 = values2 == null
                                ? "(read_tags not ok yet)"
                                : "Pump_Run=" + (values2.ContainsKey(V31PumpTag) ? values2[V31PumpTag] : "(absent)")
                                    + " Tank_Level=" + (values2.ContainsKey(V31TankTag) ? values2[V31TankTag] : "(absent)");
                            if (!string.Equals(desc2, lastDesc2, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V31 StepH State2 poll: " + desc2 + ".");
                                lastDesc2 = desc2;
                            }

                            if (V31TagEquals(values2, V31PumpTag, 1) && V31TagEquals(values2, V31TankTag, 85))
                            {
                                state2 = true;
                            }
                            else
                            {
                                Thread.Sleep(2000);
                            }
                        }

                        Assert.True(state2,
                            "Runtime never served State2 (Pump_Run=1, Tank_Level=85) within 150s. Last: " + lastDesc2
                            + ". Simulator requests=" + sim.RequestCount + ".");
                        _output.WriteLine("V31 StepH State2 SERVED: Pump_Run=1 Tank_Level=85 via live Modbus TCP.");

                        Thread.Sleep(1500);
                        shot2 = V31CaptureScreenshot(client, "State2");
                        int w2, h2;
                        V31PngDims(shot2, out w2, out h2);
                        Assert.True(w2 > 200 && h2 > 110, "Screenshot2 dims must exceed modal size (got " + w2 + "x" + h2 + ").");
                        V31SavePng(shot2, "v31-runtime-state2.png");

                        int changedPixels, totalPixels;
                        V31PixelDiff(shot1, shot2, "State1 vs State2", out changedPixels, out totalPixels);
                        double pct = totalPixels > 0 ? 100.0 * changedPixels / totalPixels : 0;
                        Assert.True(changedPixels > 1000 && pct > 1.0,
                            "Animated runtime proof: screenshots must differ substantially (changed="
                            + changedPixels + " pixels, " + pct.ToString("0.00", CultureInfo.InvariantCulture)
                            + "%); got changed=" + changedPixels + " pct=" + pct.ToString("0.00", CultureInfo.InvariantCulture) + ".");
                        _output.WriteLine(
                            "V31 RUNTIME_ANIMATION_PROVED: State1 vs State2 screenshots differ by "
                            + changedPixels + " pixels (" + pct.ToString("0.00", CultureInfo.InvariantCulture)
                            + "% > 1% threshold) — Symbol Set, fill level, threshold colour, state text and movement updated live.");
                    }
                    finally
                    {
                        try
                        {
                            JObject stopEnv = V31Call(client, "runtime_stop", Args("project_name", V31Project), "runtime_stop");
                            _output.WriteLine("V31 StepH runtime_stop verdict: ok=" + V31IsOk(stopEnv)
                                + (V31IsOk(stopEnv) ? string.Empty : " verbatim=" + V31ErrText(stopEnv)) + ".");
                        }
                        catch (Exception ex)
                        {
                            _output.WriteLine("V31 StepH runtime_stop threw (teardown backstop follows): " + ex.GetType().Name + ": " + ex.Message);
                        }

                        _fixture.TeardownRuntimeProcesses(runtimeBefore);
                        List<int> runtimeAfter = _fixture.SnapshotRuntimePids();
                        _output.WriteLine(
                            "V31 StepH runtime pids after teardown: [" + string.Join(", ", runtimeAfter.Select(p => p.ToString()).ToArray())
                            + "] (before-set preserved verbatim).");
                        Assert.True(new HashSet<int>(runtimeAfter).SetEquals(runtimeBefore),
                            "Runtime teardown must leave exactly the before-set (foreign pids untouched, owned pids gone).");
                    }
                }

                _output.WriteLine("V31 simulator total Modbus requests served: " + sim.RequestCount + ".");
            }

            // Hygiene: real files byte-identical, zero Citect processes.
            string masterHashAfter = FileSha256(realMasterPath);
            string iniHashAfter = FileSha256(realIniPath);
            _output.WriteLine("V31 real MASTER.DBF sha256(after)=" + masterHashAfter + " (unchanged=" + (masterHashAfter == masterHashBefore) + ").");
            _output.WriteLine("V31 real citect.ini sha256(after)=" + iniHashAfter + " (unchanged=" + (iniHashAfter == iniHashBefore) + ").");
            Assert.Equal(masterHashBefore, masterHashAfter);
            Assert.Equal(iniHashBefore, iniHashAfter);

            var leftover = new List<string>();
            foreach (string procName in new[] { "CtDraw32", "CitectIDE", "CtCmp32", "Citect32", "RuntimeManager", "SE.SCADA.RuntimeManager.BackEndHost" })
            {
                foreach (Process p in Process.GetProcessesByName(procName))
                {
                    leftover.Add(procName + " PID " + p.Id);
                    p.Dispose();
                }
            }

            _output.WriteLine("V31 leftover Citect processes: [" + string.Join(", ", leftover.ToArray()) + "] (expected none).");
            Assert.Empty(leftover);
            _output.WriteLine("V31 gate complete: stdio 55 tools, animated page inspect round-trip, 0-error compile, configure, State1/State2 CtAPI reads, two-screenshot pixel-diff — all proved.");
        }

        // --------------------------------------------------------------
        // Ticket #55: V3.2 live visual hardening & modern dark-theme
        // SCADA done gate (DesignDemoV32). Drives the REAL
        // CitechMcp.Server.exe over stdio JSON-RPC against an isolated
        // temp --user-root, an in-process Modbus TCP simulator on an
        // ephemeral loopback port (never the user's :1504 simulator),
        // and real Citect SCADA 2018 R2 Studio/Builder/Runtime. Proves:
        // 55 tools, the citech://guides/hmi-design MCP resource, a
        // dark-theme ISA-101 page authored in ONE atomic
        // mutate_graphics_page batch ($ref handles + inline properties:
        // set_page_properties, rounded gradient cards, typography,
        // multi-bend pipe + polygon arrow, scaled Symbol Set, styled
        // button, live Trend Object, group, V3.1 animations),
        // inspect_graphics_page round-trip, 0-error compile, and two
        // live Runtime screenshots across a simulator state flip with
        // a pixel-diff proof. Real MASTER.DBF / citect.ini SHA-256 are
        // asserted byte-identical before/after (the temp ini also
        // redirects [CTEDIT] Config=/RUN= into the temp roots — ADR-0021
        // Spike section 10 hygiene).
        // --------------------------------------------------------------

        private const string V32Project = "DesignDemoV32";
        private const string V32Page = "DesignMain";
        private const string V32Cluster = "Cluster1";
        private const string V32Computer = "DesignServer";
        private const string V32Board = "DesignBoard";
        private const string V32PortName = "DesignPort";
        private const string V32IoDevice = "DesignPLC";
        private const string V32Equipment = "Plant.Design01";
        private const string V32PumpTag = "Pump_Run";
        private const string V32TankTag = "Tank_Level";
        private const string V32ReactorTag = "Reactor_Temp";

        private JObject V32Call(LiveStdioClient client, string tool, Dictionary<string, object> args, string step)
        {
            byte[] image;
            JObject envelope = client.CallTool(tool, args, out image);
            _output.WriteLine(
                "V32 " + step + " (" + tool + "): ok=" + V31IsOk(envelope)
                + (V31IsOk(envelope) ? string.Empty : " verbatim=" + V31ErrText(envelope))
                + (image != null ? ", image_bytes=" + image.Length : string.Empty) + ".");
            return envelope;
        }

        private JObject V32RequireData(JObject envelope, string step)
        {
            Assert.True(V31IsOk(envelope), "V32 step '" + step + "' FAILED verbatim: " + V31ErrText(envelope) + ".");
            JObject data = envelope["data"] as JObject;
            Assert.NotNull(data);
            return data;
        }

        private static List<object> V32Points(params int[] xy)
        {
            var points = new List<object>();
            for (int i = 0; i + 1 < xy.Length; i += 2)
            {
                points.Add(Args("x", xy[i], "y", xy[i + 1]));
            }

            return points;
        }

        private static Dictionary<string, object> V32CardProps()
        {
            return Args(
                "corner_radius", 12,
                "fill_color", "#1E293B",
                "gradient", Args("mode", "top_to_bottom", "color", "#0F172A"),
                "line_width", 2,
                "line_color", "#334155",
                "filled", true,
                "effect_3d", Args("style", "raised", "depth", 2));
        }

        /// <summary>All six Citect process names as "name:pid" strings
        /// (sorted) for the before/after hygiene snapshot. A foreign
        /// pre-existing session is preserved verbatim (before-set
        /// equality is the owned-leak verdict).</summary>
        private static List<string> V32SnapshotCitectPids()
        {
            var snapshot = new List<string>();
            foreach (string procName in new[] { "CtDraw32", "CitectIDE", "CtCmp32", "Citect32", "RuntimeManager", "SE.SCADA.RuntimeManager.BackEndHost" })
            {
                foreach (Process p in Process.GetProcessesByName(procName))
                {
                    snapshot.Add(procName + ":" + p.Id);
                    p.Dispose();
                }
            }

            snapshot.Sort(StringComparer.OrdinalIgnoreCase);
            return snapshot;
        }

        /// <summary>Live tag values via runtime_read_tags, or null when the call
        /// is not ok (Runtime/CtAPI not ready yet during the poll).</summary>
        private Dictionary<string, string> V32TryReadTags(LiveStdioClient client)
        {
            byte[] image;
            JObject envelope = client.CallTool("runtime_read_tags", Args(
                "project_name", V32Project,
                "tag_names", new List<object> { V32PumpTag, V32TankTag, V32ReactorTag }), out image);
            if (!V31IsOk(envelope)) return null;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            JArray tags = V31Arr(V31Obj(envelope, "data"), "tags");
            if (tags == null) return values;
            foreach (JToken token in tags)
            {
                var entry = token as JObject;
                if (entry == null || !V31Bool(entry, "ok")) continue;
                string name = V31Str(entry, "name");
                JToken valueToken = entry["value"];
                string value = valueToken == null || valueToken.Type == JTokenType.Null
                    ? null
                    : valueToken.Type == JTokenType.String ? (string)valueToken : valueToken.ToString(Formatting.None);
                if (name != null) values[name] = value;
            }

            return values;
        }

        private static string V32TagDesc(Dictionary<string, string> values)
        {
            if (values == null) return "(read_tags not ok yet)";
            return V32PumpTag + "=" + (values.ContainsKey(V32PumpTag) ? values[V32PumpTag] : "(absent)")
                + " " + V32TankTag + "=" + (values.ContainsKey(V32TankTag) ? values[V32TankTag] : "(absent)")
                + " " + V32ReactorTag + "=" + (values.ContainsKey(V32ReactorTag) ? values[V32ReactorTag] : "(absent)");
        }

        private byte[] V32CaptureScreenshot(LiveStdioClient client, string label)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            string lastError = "(none)";
            while (DateTime.UtcNow < deadline)
            {
                byte[] image;
                JObject shot = client.CallTool("runtime_capture_screenshot", Args(
                    "project_name", V32Project), out image);
                string lane = "project_name-filtered";
                if (!V31IsOk(shot) || image == null)
                {
                    lastError = V31ErrText(shot);
                    // SA Client titles carry no Project name (ticket #41 Step H):
                    // fall back to the documented no-filter lane; safe here
                    // because this test's Runtime is the only one serving
                    // (the before-set snapshot is logged at test start).
                    shot = client.CallTool("runtime_capture_screenshot", Args(), out image);
                    lane = "no-filter";
                    lastError = V31ErrText(shot);
                }

                if (V31IsOk(shot) && image != null && image.Length > 24 && image[0] == (byte)0x89)
                {
                    int w, h;
                    V31PngDims(image, out w, out h);
                    _output.WriteLine(
                        "V32 screenshot [" + label + "] (" + lane + " lane): dims=" + w + "x" + h
                        + ", bytes=" + image.Length + ".");
                    if (w > 200 && h > 110) return image;
                    lastError = "modal-sized capture " + w + "x" + h + "; retrying";
                }

                Thread.Sleep(3000);
            }

            Assert.Fail("V32 screenshot [" + label + "] never succeeded within 60s. Last verbatim: " + lastError);
            return null;
        }

        [LiveFact]
        public void Live_V32_ModernDarkThemeScadaLoop_VisualDesignDoneGate()
        {
            LiveGuard.EnsureLive();

            var hostProbe = new CitectHostEnvironment();
            string realUserRoot = hostProbe.ResolveUserRootPath().Path;
            string realDataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string realMasterPath = Path.Combine(realUserRoot, "MASTER.DBF");
            string realIniPath = Path.Combine(realDataRoot, "Config", "citect.ini");
            string masterHashBefore = FileSha256(realMasterPath);
            string iniHashBefore = FileSha256(realIniPath);
            _output.WriteLine("V32 real MASTER.DBF sha256(before)=" + masterHashBefore + " (" + realMasterPath + ").");
            _output.WriteLine("V32 real citect.ini sha256(before)=" + iniHashBefore + " (" + realIniPath + ").");

            // Hygiene baselines: Citect process before-set (a foreign
            // pre-existing session, if any, is preserved — never killed)
            // and the user's pump simulator PID 9904 on 127.0.0.1:1504.
            List<string> citectBefore = V32SnapshotCitectPids();
            _output.WriteLine("V32 Citect processes before: [" + string.Join(", ", citectBefore.ToArray()) + "].");
            int pumpSimPid = 9904;
            string pumpSimNameBefore = null;
            DateTime pumpSimStartBefore = DateTime.MinValue;
            try
            {
                using (Process pumpSim = Process.GetProcessById(pumpSimPid))
                {
                    pumpSimNameBefore = pumpSim.ProcessName;
                    pumpSimStartBefore = pumpSim.StartTime;
                }

                _output.WriteLine(
                    "V32 pump simulator before: pid=9904 name=" + pumpSimNameBefore
                    + " start=" + pumpSimStartBefore.ToString("o") + " (must remain untouched).");
            }
            catch (Exception ex)
            {
                _output.WriteLine("V32 pump simulator pid 9904 not present before: " + ex.GetType().Name + ": " + ex.Message);
            }

            // In-process Modbus TCP PLC simulator on an ephemeral port
            // (State 1 at boot: Pump_Run=0 Tank_Level=22 Reactor_Temp=32).
            // Never binds the user's :1504 simulator.
            using (var sim = new V31ModbusSimulator(false, 22, 32))
            {
                _output.WriteLine(
                    "V32 Modbus simulator listening 127.0.0.1:" + sim.Port
                    + " (ephemeral; State1 Pump_Run=0 Tank_Level=22 Reactor_Temp=32).");
                Assert.True(sim.Port != 1504, "Ephemeral simulator port must never be the user's :1504 simulator.");
                _fixture = new LiveFixture(_output, RegistryVariant.DesignDemoV32, V32Project);
                _fixture.V3StarterStyle = "situational_awareness";

                using (var client = LiveStdioClient.StartIsolated(_fixture.UserRootPath))
                {
                    client.CallTimeoutMs = 600000;
                    _output.WriteLine(
                        "V32 stdio server started isolated: --user-root " + _fixture.UserRootPath
                        + " (initialize handshake OK in StartIsolated).");

                    // ---------- Protocol & resource gate ----------
                    JArray tools = client.ListTools();
                    _output.WriteLine("V32 tools/list count=" + tools.Count + " (expected exactly 65).");
                    Assert.Equal(65, tools.Count);

                    JArray resources = client.ListResources();
                    var resourceUris = new List<string>();
                    foreach (JToken token in resources)
                    {
                        var r = token as JObject;
                        if (r != null && r["uri"] != null) resourceUris.Add((string)r["uri"]);
                    }

                    _output.WriteLine("V32 resources/list uris=[" + string.Join(", ", resourceUris.ToArray()) + "].");
                    Assert.Contains("citech://guides/hmi-design", resourceUris);

                    string guideText = client.ReadResource("citech://guides/hmi-design");
                    Assert.False(string.IsNullOrWhiteSpace(guideText), "resources/read guide must be non-empty.");
                    Assert.True(guideText.IndexOf("ISA-101", StringComparison.Ordinal) >= 0,
                        "HMI design guide must mention ISA-101; head='" + guideText.Substring(0, Math.Min(200, guideText.Length)) + "'.");
                    Assert.True(guideText.IndexOf("#0F172A", StringComparison.Ordinal) >= 0,
                        "HMI design guide must carry the dark-slate token #0F172A.");
                    _output.WriteLine(
                        "V32 resources/read citech://guides/hmi-design: chars=" + guideText.Length
                        + " (ISA-101 + #0F172A tokens present).");

                    // ---------- Starter + create (SA) ----------
                    JObject stylesData = V32RequireData(
                        V32Call(client, "list_starter_styles", Args(), "list_starter_styles"),
                        "list_starter_styles");
                    JArray styleRows = V31Arr(stylesData, "styles");
                    Assert.True(styleRows != null && styleRows.Any(t =>
                        string.Equals(V31Str(t as JObject, "style"), "situational_awareness", StringComparison.OrdinalIgnoreCase)),
                        "situational_awareness starter style must be listed.");
                    _output.WriteLine("V32 list_starter_styles: total_starters=" + V31Int(stylesData, "total_starters")
                        + ", styles=[" + string.Join(", ", styleRows.Select(t => V31Str(t as JObject, "style")).ToArray()) + "].");

                    JObject createData = V32RequireData(V32Call(client, "create_project", Args(
                        "project_name", V32Project, "starter_style", "situational_awareness"), "create_project(SA)"),
                        "create_project(SA)");
                    _output.WriteLine(
                        "V32 create_project: starter_name='" + V31Str(createData, "starter_name")
                        + "', starter_style='" + V31Str(createData, "starter_style") + "', directory='"
                        + V31Str(createData, "directory") + "'.");
                    Assert.Equal(_fixture.ProjectDirectoryPath, V31Str(createData, "directory"));

                    // ---------- Topology + Modbus TCP + tags + trend tags ----------
                    V32RequireData(V32Call(client, "provision_standalone_topology", Args(
                        "project_name", V32Project, "cluster_name", V32Cluster,
                        "computer_name", V32Computer, "dns_name", "localhost"), "provision_standalone_topology"),
                        "provision_standalone_topology");
                    _output.WriteLine("V32 provision_standalone_topology OK (Cluster1/" + V32Computer + ").");

                    V32RequireData(V32Call(client, "provision_io_device", Args(
                        "project_name", V32Project, "preset", "modbus_tcp",
                        "io_device_name", V32IoDevice, "computer_name", V32Computer,
                        "board_name", V32Board, "port_name", V32PortName,
                        "port_overrides", Args("OPTIONS", "-I127.0.0.1 -P" + sim.Port + " -T"),
                        "unit_overrides", Args("ADDR", "1")), "provision_io_device(modbus_tcp)"),
                        "provision_io_device(modbus_tcp)");
                    _output.WriteLine(
                        "V32 provision_io_device: preset=modbus_tcp MODNET/TCPIP -> 127.0.0.1:"
                        + sim.Port + " unit 1 (board " + V32Board + ", port " + V32PortName + ").");

                    V32RequireData(V32Call(client, "bulk_upsert_equipment", Args(
                        "project_name", V32Project,
                        "equipment", new List<object>
                        {
                            Args("name", "Plant", "cluster", V32Cluster),
                            Args("name", V32Equipment, "cluster", V32Cluster)
                        }), "bulk_upsert_equipment"), "bulk_upsert_equipment");

                    V32RequireData(V32Call(client, "bulk_upsert_variable_tags", Args(
                        "project_name", V32Project,
                        "tags", new List<object>
                        {
                            Args("name", V32PumpTag, "type", "DIGITAL", "io_device", V32IoDevice,
                                "address", "00001", "cluster", V32Cluster, "equipment", V32Equipment,
                                "item", "PumpRun", "comment", "V32 gate pump run coil 00001"),
                            Args("name", V32TankTag, "type", "INT", "io_device", V32IoDevice,
                                "address", "40001", "cluster", V32Cluster, "equipment", V32Equipment,
                                "item", "TankLevel", "comment", "V32 gate tank level register 40001"),
                            Args("name", V32ReactorTag, "type", "INT", "io_device", V32IoDevice,
                                "address", "40002", "cluster", V32Cluster, "equipment", V32Equipment,
                                "item", "ReactorTemp", "comment", "V32 gate reactor temp register 40002")
                        }), "bulk_upsert_variable_tags"), "bulk_upsert_variable_tags");
                    _output.WriteLine("V32 tags: Pump_Run DIGITAL 00001, Tank_Level INT 40001, Reactor_Temp INT 40002 on " + V32IoDevice + " OK.");

                    V32RequireData(V32Call(client, "bulk_upsert_trends", Args(
                        "project_name", V32Project,
                        "trends", new List<object>
                        {
                            Args("name", "Tr_TankLevel", "expr", V32TankTag, "trig", "",
                                "sample_period", "00:00:02", "period", "24:00:00",
                                "format", "###.#", "eng_units", "%", "filename", "[data]:v32tanklevel",
                                "type", "TRN_PERIODIC", "cluster", V32Cluster,
                                "equipment", V32Equipment, "item", "TankLevel",
                                "comment", "V32 gate tank level trend tag", "eng_zero", 0, "eng_full", 100, "deadband", "0.5"),
                            Args("name", "Tr_ReactorTemp", "expr", V32ReactorTag, "trig", "",
                                "sample_period", "00:00:02", "period", "24:00:00",
                                "format", "###.#", "eng_units", "degC", "filename", "[data]:v32reactortemp",
                                "type", "TRN_PERIODIC", "cluster", V32Cluster,
                                "equipment", V32Equipment, "item", "ReactorTemp",
                                "comment", "V32 gate reactor temp trend tag", "eng_zero", 0, "eng_full", 100, "deadband", "0.5")
                        }), "bulk_upsert_trends"), "bulk_upsert_trends");
                    _output.WriteLine("V32 trend tags: Tr_TankLevel (Tank_Level), Tr_ReactorTemp (Reactor_Temp) OK.");

                    // ---------- Library discovery (template + mandated pump pair) ----------
                    JObject templateData = V32RequireData(V32Call(client, "search_graphics_library", Args(
                        "project_name", V32Project, "kind", "template", "limit", 50), "search(kind=template)"),
                        "search(kind=template)");
                    JArray templateEntries = V31Arr(templateData, "entries");
                    Assert.True(templateEntries != null && templateEntries.Count > 0,
                        "Template search must return real Templates.");
                    JObject chosenTemplate = null;
                    foreach (JToken token in templateEntries)
                    {
                        var e = token as JObject;
                        if (e != null
                            && string.Equals(V31Str(e, "name"), "blank@-HD1080", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(e, "library"), "situational_awareness", StringComparison.OrdinalIgnoreCase))
                        {
                            chosenTemplate = e;
                            break;
                        }
                    }

                    if (chosenTemplate == null)
                    {
                        foreach (JToken token in templateEntries)
                        {
                            var e = token as JObject;
                            if (e != null && (V31Str(e, "name") ?? string.Empty).StartsWith("blank@", StringComparison.OrdinalIgnoreCase))
                            {
                                chosenTemplate = e;
                                break;
                            }
                        }
                    }

                    if (chosenTemplate == null) chosenTemplate = templateEntries[0] as JObject;
                    string templateRef = V31Str(chosenTemplate, "library") + "." + V31Str(chosenTemplate, "name");
                    _output.WriteLine(
                        "V32 chosen template: '" + templateRef + "' (total_count=" + V31Int(templateData, "total_count")
                        + ", source_project='" + V31Str(chosenTemplate, "source_project") + "').");

                    JObject pumpSearchData = V32RequireData(V32Call(client, "search_graphics_library", Args(
                        "project_name", V32Project, "query", "pump", "kind", "symbol", "limit", 500),
                        "search(query=pump,symbol)"), "search(query=pump)");
                    JArray pumpEntries = V31Arr(pumpSearchData, "entries");
                    _output.WriteLine(
                        "V32 search(pump): total_count=" + V31Int(pumpSearchData, "total_count")
                        + ", entries=" + (pumpEntries == null ? 0 : pumpEntries.Count) + ".");
                    string greyLibrary = null;
                    string greenLibrary = null;
                    if (pumpEntries != null)
                    {
                        foreach (JToken token in pumpEntries)
                        {
                            var e = token as JObject;
                            if (e == null) continue;
                            if (string.Equals(V31Str(e, "name"), "left_grey", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(e, "library"), "pumps_base_large", StringComparison.OrdinalIgnoreCase))
                            {
                                greyLibrary = V31Str(e, "library");
                            }

                            if (string.Equals(V31Str(e, "name"), "left_green", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(e, "library"), "pumps_base_large", StringComparison.OrdinalIgnoreCase))
                            {
                                greenLibrary = V31Str(e, "library");
                            }
                        }
                    }

                    Assert.True(greyLibrary != null && greenLibrary != null,
                        "Mandated Symbol Set pair left_grey@pumps_base_large / left_green@pumps_base_large must exist in the active chain (grey found="
                        + (greyLibrary != null) + ", green found=" + (greenLibrary != null) + ").");
                    _output.WriteLine("V32 Symbol Set pair verified in catalog: 'left_grey@" + greyLibrary + "' (off) vs 'left_green@" + greenLibrary + "' (on).");

                    // ---------- Studio-first session ----------
                    bool accepted = _fixture.AttemptStudioVariant();
                    _output.WriteLine("V32 session attempt: accepted=" + accepted + " verified=" + _fixture.LastAttemptVerified + ".");
                    Assert.True(accepted && _fixture.LastAttemptVerified,
                        "Studio-first session did not verify ProjectSelected == '" + V32Project + "'. Outcome: " + _fixture.VariantOutcomeSummary);
                    Assert.True(_fixture.LaunchPairedBuilderAndPoll(),
                        "Paired Builder launch did not verify ProjectSelected == '" + V32Project + "'. Paired: " + _fixture.PairedDiagnostic);

                    // ---------- Page create + fresh-template layout ----------
                    JObject createPageEnv = V32Call(client, "create_graphics_page", Args(
                        "project_name", V32Project, "page_name", V32Page, "template_name", templateRef),
                        "create_graphics_page(explicit-template)");
                    if (!V31IsOk(createPageEnv))
                    {
                        string styleOnly = V31Str(chosenTemplate, "library");
                        _output.WriteLine("V32 explicit-template create failed verbatim: " + V31ErrText(createPageEnv)
                            + "; trying style-only create ('" + styleOnly + "').");
                        createPageEnv = V32Call(client, "create_graphics_page", Args(
                            "project_name", V32Project, "page_name", V32Page, "template_name", styleOnly),
                            "create_graphics_page(style-only)");
                    }

                    JObject createPageData = V32RequireData(createPageEnv, "create_graphics_page(" + V32Page + ")");
                    _output.WriteLine("V32 create_graphics_page data=" + createPageData.ToString(Formatting.None).Substring(0, Math.Min(400, createPageData.ToString(Formatting.None).Length)) + ".");

                    JObject insp0 = V32RequireData(V32Call(client, "inspect_graphics_page", Args(
                        "project_name", V32Project, "page_name", V32Page), "inspect_graphics_page(template)"),
                        "inspect_graphics_page(template)");
                    JObject appearance0 = V31Obj(insp0, "page_appearance");
                    string templateBefore = appearance0 == null ? null : V31Str(appearance0, "template");
                    _output.WriteLine(
                        "V32 fresh-template page_appearance: "
                        + (appearance0 == null ? "(absent)" : appearance0.ToString(Formatting.None))
                        + " (template_before='" + (templateBefore ?? "(absent)") + "').");
                    JArray templateObjects = V31Arr(insp0, "objects");
                    double topBandBottom = 150;
                    double bottomLimitD = 1060;
                    if (templateObjects != null)
                    {
                        foreach (JToken token in templateObjects)
                        {
                            var o = token as JObject;
                            if (o == null) continue;
                            double oy = V31Num(o, "y");
                            double oh = V31Num(o, "height");
                            if (oy < 250 && oy + oh > topBandBottom) topBandBottom = oy + oh;
                            if (oy >= 900 && oy < bottomLimitD) bottomLimitD = oy;
                        }
                    }

                    int contentTop = (int)Math.Min(320, Math.Max(170, topBandBottom + 20));
                    int bottomLimit = (int)bottomLimitD;
                    int titleY = contentTop;
                    int cardY = contentTop + 70;
                    int cardH = Math.Min(560, bottomLimit - 10 - cardY);
                    Assert.True(cardH >= 480,
                        "V32 layout overflow: contentTop=" + contentTop + " bottomLimit=" + bottomLimit + " cardH=" + cardH + ".");
                    int pumpY = cardY + 90;
                    int pumpMidY = cardY + 180;
                    int tankX = 800;
                    int tankY = cardY + 180;
                    int tankH = 300;
                    int tankMidY = tankY + tankH / 2;
                    int bottomRowY = cardY + cardH - 65;
                    _output.WriteLine(
                        "V32 layout: content_top=" + contentTop + " bottom_limit=" + bottomLimit
                        + " titleY=" + titleY + " cardY=" + cardY + " cardH=" + cardH + " bottomRowY=" + bottomRowY + ".");

                    // ---------- ONE atomic design batch ($ref + inline properties) ----------
                    var cardPropsA = V32CardProps();
                    var cardPropsB = V32CardProps();
                    var ops = new List<object>
                    {
                        Op("kind", "set_page_properties",
                            "background_color", "#0F172A",
                            "title", "V3.2 Modern Dark-Theme SCADA",
                            "description", "ISA-101 Visual Design Gate"),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "main_card",
                            "x", 60, "y", cardY, "width", 900, "height", cardH,
                            "properties", cardPropsA),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "tank_card",
                            "x", 1000, "y", cardY, "width", 840, "height", cardH,
                            "properties", cardPropsB),
                        Op("kind", "arrange_objects", "an", "$main_card", "z_order", "back"),
                        Op("kind", "arrange_objects", "an", "$tank_card", "z_order", "back"),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "page_title",
                            "x", 60, "y", titleY, "width", 1500, "height", 55,
                            "text", "V3.2 Modern Dark-Theme SCADA",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 22,
                                "text_style", new List<object> { "bold" },
                                "text_color", "#38BDF8")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "card_header",
                            "x", 90, "y", cardY + 18, "width", 500, "height", 35,
                            "text", "Pump P-101",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 13,
                                "text_style", new List<object> { "bold" },
                                "text_color", "#94A3B8")),
                        Op("kind", "place_pipe", "ref", "process_pipe",
                            "points", V32Points(400, pumpMidY, 570, pumpMidY, 570, tankMidY, 790, tankMidY),
                            "properties", Args(
                                "line_width", 6,
                                "fill_color", "#06B6D4",
                                "effect_3d", Args("style", "raised", "depth", 2))),
                        Op("kind", "place_polygon", "ref", "flow_arrow", "closed", true,
                            "points", V32Points(736, tankMidY - 22, 798, tankMidY, 736, tankMidY + 22),
                            "properties", Args("fill_color", "#38BDF8")),
                        Op("kind", "place_symbol_set", "ref", "pump_set",
                            "x", 120, "y", pumpY,
                            "mode", "on_off",
                            "expressions", new List<object> { V32PumpTag },
                            "symbols", new List<object>
                            {
                                Args("state_index", 0, "library_name", greyLibrary, "symbol_name", "left_grey"),
                                Args("state_index", 1, "library_name", greenLibrary, "symbol_name", "left_green")
                            },
                            "properties", Args("scale_x", 1.5, "scale_y", 1.5)),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "tank_vessel",
                            "x", tankX, "y", tankY, "width", 140, "height", tankH,
                            "properties", Args(
                                "fill_color", "#06B6D4",
                                "fill_level", Args(
                                    "expression", V32TankTag, "range_enabled", true,
                                    "range_min", 0.0, "range_max", 100.0,
                                    "offset_min", 0, "offset_max", 100,
                                    "direction", "up", "background_color", "#0F172A"))),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "status_pill",
                            "x", 660, "y", bottomRowY, "width", 280, "height", 45,
                            "properties", Args(
                                "fill_color_animation", Args(
                                    "mode", "threshold",
                                    "expressions", new List<object> { V32TankTag },
                                    "range_enabled", true, "range_min", 0.0, "range_max", 100.0,
                                    "states", new List<object>
                                    {
                                        Args("index", 0,
                                            "color", Args("color", "#EF4444", "flash_color", "#FACC15"),
                                            "limit", 50, "operator", "<"),
                                        Args("index", 1, "color", "#22C55E", "limit", 50, "operator", ">=")
                                    }))),
                        Op("kind", "set_properties", "an", "$status_pill",
                            "properties", Args(
                                "alarm_indicator_style", Args(
                                    "frame_color", "#F59E0B", "border_width", 3, "border_padding", 4,
                                    "border_is_inside", false, "flag_enabled", true,
                                    "flag_location", "top_right", "equip_hierarchy", "equipment_only",
                                    "include", false))),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "state_text",
                            "x", 400, "y", bottomRowY, "width", 240, "height", 45,
                            "text", "STANDBY",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 16,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC",
                                "display_states", Args(
                                    "mode", "on_off",
                                    "expressions", new List<object> { V32PumpTag },
                                    "states", new List<object>
                                    {
                                        Args("index", 0, "text", "STANDBY"),
                                        Args("index", 1, "text", "RUNNING")
                                    }))),
                        Op("kind", "place_primitive", "primitive_type", "button", "ref", "toggle_button",
                            "x", 120, "y", bottomRowY, "width", 260, "height", 45,
                            "text", "TOGGLE PUMP",
                            "properties", Args(
                                // Live run 4 evidence: PGBUTTON.FONT is
                                // compile-validated against project-defined
                                // logical fonts (fonts.DBF chain); a literal
                                // face name ("Segoe UI") fails compile with
                                // E2026 Invalid font name. The SA chain
                                // defines SA_Button (SA_Include), so the
                                // styled button uses it; page typography
                                // keeps "Segoe UI" (page fonts are not
                                // compile-validated — run 4 diagnostics=1
                                // named PGBUTTON only).
                                "button", Args(
                                    "type", "text", "text", "TOGGLE PUMP", "font", "SA_Button",
                                    "fill_color_up", "#2563EB", "fill_color_down", "#1D4ED8"),
                                "touch", Args(
                                    "down", Args("expression", "Pump_Run = 1", "log_message", "V32 pump start"),
                                    "up", Args("expression", "Pump_Run = 0")),
                                "access", Args(
                                    "name", "DesignToggle",
                                    "description", "V3.2 design gate toggle button",
                                    "tooltip", "Toggle pump P-101",
                                    "disable", Args(
                                        "expression", "Tank_Level > 90",
                                        "insufficient_privilege", false, "style", "grayed")))),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "process_header",
                            "x", 1030, "y", cardY + 18, "width", 500, "height", 35,
                            "text", "Process Values",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 13,
                                "text_style", new List<object> { "bold" },
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "number_display", "ref", "kpi_tank",
                            "x", 1030, "y", cardY + 70, "width", 380, "height", 60,
                            "properties", Args(
                                "display_value", V32TankTag,
                                "display_format", "###.#",
                                "font", "Segoe UI", "font_size", 20,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "kpi_tank_label",
                            "x", 1030, "y", cardY + 135, "width", 380, "height", 30,
                            "text", "Tank Level %",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "number_display", "ref", "kpi_reactor",
                            "x", 1030, "y", cardY + 185, "width", 380, "height", 60,
                            "properties", Args(
                                "display_value", V32ReactorTag,
                                "display_format", "###.#",
                                "font", "Segoe UI", "font_size", 20,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "kpi_reactor_label",
                            "x", 1030, "y", cardY + 250, "width", 380, "height", 30,
                            "text", "Reactor Temp degC",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        Op("kind", "place_trend", "ref", "live_trend",
                            "x", 1030, "y", cardY + 300, "width", 780, "height", 170,
                            "samples", 120, "pixels_per_sample", 2,
                            "pens", new List<object>
                            {
                                Args("expression", V32TankTag, "color", "#06B6D4"),
                                Args("expression", V32ReactorTag, "color", "#F59E0B")
                            }),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "legend_a",
                            "x", 1030, "y", bottomRowY, "width", 120, "height", 36,
                            "properties", Args("fill_color", "#06B6D4", "line_width", 1)),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "legend_b",
                            "x", 1170, "y", bottomRowY, "width", 120, "height", 36,
                            "properties", Args("fill_color", "#F59E0B", "line_width", 1)),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "legend_label",
                            "x", 1310, "y", bottomRowY + 5, "width", 300, "height", 30,
                            "text", "Live trend",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_color", "#94A3B8")),
                        Op("kind", "group_objects", "ans", new List<object> { "$legend_a", "$legend_b" },
                            "ref", "legend_group")
                    };
                    _output.WriteLine("V32 design batch: " + ops.Count + " ops (set_page_properties + 2 cards + 2 arrange + title/header texts + pipe + polygon + scaled Symbol Set + tank fill_level + status pill + alarm style via $ref + display_states + styled button/touch/access + KPIs + Trend Object + legend group).");
                    JObject designEnv = V32Call(client, "mutate_graphics_page", Args(
                        "project_name", V32Project, "page_name", V32Page, "operations", ops),
                        "mutate_graphics_page(design batch)");
                    JObject designData = V32RequireData(designEnv, "mutate_graphics_page(design batch)");
                    JArray applied = V31Arr(designData, "applied");
                    Assert.True(applied != null && applied.Count == ops.Count,
                        "Design batch must report " + ops.Count + " applied rows (got " + (applied == null ? 0 : applied.Count) + ").");
                    JObject refs = designData["refs"] as JObject;
                    Assert.True(refs != null, "mutate response must carry a 'refs' map ($ref handles). Data: " + designData.ToString(Formatting.None));
                    var refAns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (string refName in new[]
                    {
                        "main_card", "tank_card", "page_title", "card_header", "process_pipe", "flow_arrow",
                        "pump_set", "tank_vessel", "status_pill", "state_text", "toggle_button",
                        "process_header", "kpi_tank", "kpi_reactor", "live_trend", "legend_a", "legend_b", "legend_group"
                    })
                    {
                        JToken refToken = refs[refName];
                        int refAn = refToken != null ? Convert.ToInt32(refToken, CultureInfo.InvariantCulture) : -1;
                        refAns[refName] = refAn;
                        Assert.True(refAn > 0, "refs map must resolve '$" + refName + "' to a positive AN (got " + (refToken == null ? "(absent)" : refToken.ToString(Formatting.None)) + "). Refs: " + refs.ToString(Formatting.None) + ".");
                    }

                    _output.WriteLine(
                        "V32 design batch refs: [" + string.Join(", ", refAns.Select(kv => kv.Key + "=" + kv.Value).ToArray()) + "].");
                    _output.WriteLine("V32 design batch applied=" + applied.Count + " ops OK (single atomic batch).");

                    // ---------- inspect round-trip ----------
                    JObject inspData = V32RequireData(V32Call(client, "inspect_graphics_page", Args(
                        "project_name", V32Project, "page_name", V32Page), "inspect_graphics_page(design)"),
                        "inspect_graphics_page(design)");
                    JArray pageObjects = V31Arr(inspData, "objects");
                    Assert.True(pageObjects != null && pageObjects.Count > 0, "Design inspect must return objects.");

                    JObject appearance = V31Obj(inspData, "page_appearance");
                    Assert.True(appearance != null, "inspect must return page_appearance after set_page_properties. Data keys: " + string.Join(",", inspData.Properties().Select(p => p.Name).ToArray()) + ".");
                    Assert.True(string.Equals(V31Str(appearance, "background_color"), "#0F172A", StringComparison.OrdinalIgnoreCase),
                        "page_appearance.background_color must be #0F172A, got '" + (V31Str(appearance, "background_color") ?? "(absent)") + "'. Full: " + appearance.ToString(Formatting.None) + ".");
                    Assert.Equal("V3.2 Modern Dark-Theme SCADA", V31Str(appearance, "title"));
                    Assert.Equal("ISA-101 Visual Design Gate", V31Str(appearance, "description"));
                    string templateAfter = V31Str(appearance, "template");
                    Assert.False(string.IsNullOrWhiteSpace(templateAfter), "Linked Template must survive set_page_properties (merge-safe). Appearance: " + appearance.ToString(Formatting.None) + ".");
                    if (!string.IsNullOrWhiteSpace(templateBefore))
                    {
                        Assert.Equal(templateBefore, templateAfter);
                    }

                    _output.WriteLine(
                        "V32 inspect page_appearance: background=#0F172A title+description round-trip, template before='"
                        + (templateBefore ?? "(absent)") + "' after='" + templateAfter + "' (merge-safe, Template intact).");

                    JObject cardObj = V31ByAn(pageObjects, refAns["main_card"]);
                    Assert.True(cardObj != null, "main_card AN " + refAns["main_card"] + " missing from inspect.");
                    Assert.Equal(12, V31Int(cardObj, "corner_radius"));
                    JObject gradient = V31Obj(cardObj, "gradient");
                    Assert.True(gradient != null, "Card must carry gradient block; got " + cardObj.ToString(Formatting.None));
                    Assert.Equal("top_to_bottom", V31Str(gradient, "mode"));
                    V31AssertColor(gradient["color"], "#0F172A", "card gradient.color");
                    JObject effect = V31Obj(cardObj, "effect_3d");
                    Assert.True(effect != null, "Card must carry effect_3d block; got " + cardObj.ToString(Formatting.None));
                    Assert.Equal("raised", V31Str(effect, "style"));
                    Assert.Equal(2, V31Int(effect, "depth"));
                    Assert.Equal(2, V31Int(cardObj, "line_width"));
                    Assert.True(string.Equals(V31Str(cardObj, "line_color_hex"), "#334155", StringComparison.OrdinalIgnoreCase),
                        "Card line_color_hex must be #334155, got '" + (V31Str(cardObj, "line_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V32 inspect main_card: corner_radius=12 gradient top_to_bottom #0F172A effect_3d raised/2 line 2x#334155 round-trip OK.");

                    JObject titleObj = V31ByAn(pageObjects, refAns["page_title"]);
                    Assert.True(titleObj != null, "page_title AN missing from inspect.");
                    Assert.Equal("Segoe UI", V31Str(titleObj, "text_font"));
                    Assert.Equal(22, V31Int(titleObj, "text_font_size"));
                    Assert.Equal(1, V31Int(titleObj, "text_style"));
                    Assert.True(string.Equals(V31Str(titleObj, "text_color_hex"), "#38BDF8", StringComparison.OrdinalIgnoreCase),
                        "Title text_color_hex must be #38BDF8, got '" + (V31Str(titleObj, "text_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V32 inspect page_title: Segoe UI 22pt bold(1) #38BDF8 round-trip OK.");

                    JObject headerObj = V31ByAn(pageObjects, refAns["card_header"]);
                    Assert.True(headerObj != null, "card_header AN missing from inspect.");
                    Assert.Equal(13, V31Int(headerObj, "text_font_size"));
                    Assert.Equal(1, V31Int(headerObj, "text_style"));
                    Assert.True(string.Equals(V31Str(headerObj, "text_color_hex"), "#94A3B8", StringComparison.OrdinalIgnoreCase),
                        "Card header text_color_hex must be #94A3B8, got '" + (V31Str(headerObj, "text_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V32 inspect card_header: Segoe UI 13pt bold #94A3B8 round-trip OK.");

                    JObject kpiObj = V31ByAn(pageObjects, refAns["kpi_tank"]);
                    Assert.True(kpiObj != null, "kpi_tank AN missing from inspect.");
                    Assert.Equal(20, V31Int(kpiObj, "text_font_size"));
                    Assert.Equal(1, V31Int(kpiObj, "text_style"));
                    Assert.Equal("center", V31Str(kpiObj, "text_align"));
                    Assert.Equal("###.#", V31Str(kpiObj, "display_format"));
                    Assert.True(string.Equals(V31Str(kpiObj, "text_color_hex"), "#F8FAFC", StringComparison.OrdinalIgnoreCase),
                        "KPI text_color_hex must be #F8FAFC, got '" + (V31Str(kpiObj, "text_color_hex") ?? "(absent)") + "'.");
                    JObject displayValue = V31Obj(kpiObj, "display_value");
                    Assert.True(displayValue != null, "KPI must carry display_value block; got " + kpiObj.ToString(Formatting.None));
                    _output.WriteLine(
                        "V32 inspect kpi_tank: 20pt bold center ###.# #F8FAFC display_value="
                        + displayValue.ToString(Formatting.None) + " round-trip OK.");

                    JObject pipeObj = V31ByAn(pageObjects, refAns["process_pipe"]);
                    Assert.True(pipeObj != null, "process_pipe AN missing from inspect.");
                    Assert.True(string.Equals(V31Str(pipeObj, "class"), "Pipe", StringComparison.OrdinalIgnoreCase),
                        "Pipe class must be 'Pipe', got '" + V31Str(pipeObj, "class") + "'.");
                    JArray pipePoints = V31Arr(pipeObj, "points");
                    Assert.True(pipePoints != null && pipePoints.Count == 4,
                        "Pipe must round-trip 4 vertices; got " + (pipePoints == null ? "(null)" : pipePoints.ToString(Formatting.None)) + ".");
                    int[,] expectedPipe = { { 400, pumpMidY }, { 570, pumpMidY }, { 570, tankMidY }, { 790, tankMidY } };
                    for (int i = 0; i < 4; i++)
                    {
                        var pt = pipePoints[i] as JObject;
                        Assert.True(pt != null && V31Int(pt, "x") == expectedPipe[i, 0] && V31Int(pt, "y") == expectedPipe[i, 1],
                            "Pipe vertex " + i + " must be (" + expectedPipe[i, 0] + "," + expectedPipe[i, 1] + "), got " + (pt == null ? "(null)" : pt.ToString(Formatting.None)) + ".");
                    }

                    Assert.Equal(6, V31Int(pipeObj, "line_width"));
                    JObject pipeEffect = V31Obj(pipeObj, "effect_3d");
                    Assert.True(pipeEffect != null && string.Equals(V31Str(pipeEffect, "style"), "raised", StringComparison.OrdinalIgnoreCase),
                        "Pipe effect_3d must be raised; got " + (pipeEffect == null ? "(absent)" : pipeEffect.ToString(Formatting.None)) + ".");
                    Assert.True(string.Equals(V31Str(pipeObj, "fill_color_hex"), "#06B6D4", StringComparison.OrdinalIgnoreCase),
                        "Pipe fill_color_hex must be #06B6D4, got '" + (V31Str(pipeObj, "fill_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V32 inspect process_pipe: class Pipe, 4 vertices verbatim, line_width=6, effect_3d raised, fill #06B6D4 round-trip OK.");

                    JObject arrowObj = V31ByAn(pageObjects, refAns["flow_arrow"]);
                    Assert.True(arrowObj != null, "flow_arrow AN missing from inspect.");
                    Assert.True(string.Equals(V31Str(arrowObj, "class"), "PolyLineV2", StringComparison.OrdinalIgnoreCase),
                        "Polygon class must be 'PolyLineV2', got '" + V31Str(arrowObj, "class") + "'.");
                    Assert.True(arrowObj["closed"] != null && (bool)arrowObj["closed"], "Polygon must round-trip closed=true; got " + arrowObj.ToString(Formatting.None) + ".");
                    JArray arrowPoints = V31Arr(arrowObj, "points");
                    Assert.True(arrowPoints != null && arrowPoints.Count == 3,
                        "Polygon must round-trip 3 vertices; got " + (arrowPoints == null ? "(null)" : arrowPoints.ToString(Formatting.None)) + ".");
                    _output.WriteLine(
                        "V32 inspect flow_arrow: class PolyLineV2 closed=true points=" + arrowPoints.ToString(Formatting.None)
                        + " fill_color_hex='" + (V31Str(arrowObj, "fill_color_hex") ?? "(absent)") + "' (logged verbatim).");

                    JObject pumpSetObj = V31ByAn(pageObjects, refAns["pump_set"]);
                    Assert.True(pumpSetObj != null, "pump_set AN missing from inspect.");
                    JObject ssBlock = V31Obj(pumpSetObj, "symbol_set");
                    Assert.True(ssBlock != null, "pump_set must carry symbol_set block; got " + pumpSetObj.ToString(Formatting.None));
                    Assert.Equal("on_off", V31Str(ssBlock, "mode"));
                    JArray ssSymbols = V31Arr(ssBlock, "symbols");
                    JObject frame0 = V31StateByIndex(ssSymbols, 0);
                    JObject frame1 = V31StateByIndex(ssSymbols, 1);
                    Assert.True(frame0 != null && string.Equals(V31Str(frame0, "symbol_name"), "left_grey", StringComparison.OrdinalIgnoreCase),
                        "SymbolSet frame0 must be left_grey; got " + (frame0 == null ? "(absent)" : frame0.ToString(Formatting.None)) + ".");
                    Assert.True(frame1 != null && string.Equals(V31Str(frame1, "symbol_name"), "left_green", StringComparison.OrdinalIgnoreCase),
                        "SymbolSet frame1 must be left_green; got " + (frame1 == null ? "(absent)" : frame1.ToString(Formatting.None)) + ".");
                    _output.WriteLine(
                        "V32 inspect pump_set: mode=on_off frames [0:'left_grey@" + V31Str(frame0, "library_name")
                        + "', 1:'left_green@" + V31Str(frame1, "library_name") + "'] scaled extent "
                        + V31Int(pumpSetObj, "width") + "x" + V31Int(pumpSetObj, "height")
                        + " (inline scale_x/scale_y=1.5 baked on save) round-trip OK.");

                    JObject tankObj = V31ByAn(pageObjects, refAns["tank_vessel"]);
                    Assert.True(tankObj != null, "tank_vessel AN missing from inspect.");
                    JObject fillLevel = V31Obj(tankObj, "fill_level");
                    Assert.True(fillLevel != null, "Tank must carry fill_level block; got " + tankObj.ToString(Formatting.None));
                    Assert.Equal(V32TankTag, V31Str(fillLevel, "expression"));
                    Assert.Equal(100.0, V31Num(fillLevel, "range_max"));
                    Assert.Equal("up", V31Str(fillLevel, "direction"));
                    V31AssertColor(fillLevel["background_color"], "#0F172A", "tank fill_level.background_color");
                    Assert.True(string.Equals(V31Str(tankObj, "fill_color_hex"), "#06B6D4", StringComparison.OrdinalIgnoreCase),
                        "Tank fill_color_hex must be #06B6D4, got '" + (V31Str(tankObj, "fill_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V32 inspect tank_vessel: fill_level Tank_Level 0..100 up bg #0F172A + fill #06B6D4 round-trip OK.");

                    JObject pillObj = V31ByAn(pageObjects, refAns["status_pill"]);
                    Assert.True(pillObj != null, "status_pill AN missing from inspect.");
                    JObject fillAnim = V31Obj(pillObj, "fill_color_animation");
                    Assert.True(fillAnim != null, "Status pill must carry fill_color_animation; got " + pillObj.ToString(Formatting.None));
                    Assert.Equal("threshold", V31Str(fillAnim, "mode"));
                    JArray faStates = V31Arr(fillAnim, "states");
                    JObject fa1 = V31StateByIndex(faStates, 1);
                    Assert.True(fa1 != null, "Threshold state index 1 must round-trip; states=" + (faStates == null ? "(null)" : faStates.ToString(Formatting.None)) + ".");
                    V31AssertColor(fa1["color"], "#22C55E", "pill threshold state1.color");
                    Assert.Equal(">=", V31Str(fa1, "operator"));
                    JObject fa0 = V31StateByIndex(faStates, 0);
                    if (fa0 == null)
                    {
                        _output.WriteLine("V32 inspect pill threshold state0 ABSENT after reopen (ADR-0020 idx-0 quirk; state1 + runtime rendering are the verdict).");
                    }
                    else
                    {
                        V31AssertColor(fa0["color"], "#EF4444", "pill threshold state0.color");
                        _output.WriteLine("V32 inspect pill threshold state0 present: " + fa0.ToString(Formatting.None) + ".");
                    }

                    JObject alarmBlock = V31Obj(pillObj, "alarm_indicator");
                    Assert.True(alarmBlock != null, "Status pill must carry alarm_indicator read-back (alarm_indicator_style); got " + pillObj.ToString(Formatting.None));
                    Assert.Equal(3, V31Int(alarmBlock, "border_width"));
                    Assert.Equal(4, V31Int(alarmBlock, "border_padding"));
                    Assert.Equal(0x00F59E0B, V31Int(alarmBlock, "frame_color"));
                    _output.WriteLine(
                        "V32 inspect status_pill: threshold fill_color_animation + alarm_indicator_style (frame #F59E0B border 3/4) round-trip OK. alarm_indicator="
                        + alarmBlock.ToString(Formatting.None) + ".");

                    JObject stateTextObj = V31ByAn(pageObjects, refAns["state_text"]);
                    Assert.True(stateTextObj != null, "state_text AN missing from inspect.");
                    JObject displayStates = V31Obj(stateTextObj, "display_states");
                    Assert.True(displayStates != null, "State text must carry display_states; got " + stateTextObj.ToString(Formatting.None));
                    Assert.Equal("on_off", V31Str(displayStates, "mode"));
                    JArray dsStates = V31Arr(displayStates, "states");
                    JObject ds0 = V31StateByIndex(dsStates, 0);
                    JObject ds1 = V31StateByIndex(dsStates, 1);
                    Assert.True(ds0 != null && string.Equals(V31Str(ds0, "text"), "STANDBY", StringComparison.Ordinal),
                        "display_states[0] must be STANDBY, got " + (ds0 == null ? "(absent)" : ds0.ToString(Formatting.None)) + ".");
                    Assert.True(ds1 != null && string.Equals(V31Str(ds1, "text"), "RUNNING", StringComparison.Ordinal),
                        "display_states[1] must be RUNNING, got " + (ds1 == null ? "(absent)" : ds1.ToString(Formatting.None)) + ".");
                    _output.WriteLine("V32 inspect state_text: display_states on_off [0 STANDBY, 1 RUNNING] round-trip OK.");

                    JObject buttonObj = V31ByAn(pageObjects, refAns["toggle_button"]);
                    Assert.True(buttonObj != null, "toggle_button AN missing from inspect.");
                    JObject buttonBlock = V31Obj(buttonObj, "button");
                    Assert.True(buttonBlock != null, "Button must carry button block; got " + buttonObj.ToString(Formatting.None));
                    Assert.Equal(0, V31Int(buttonBlock, "type"));
                    Assert.True((V31Str(buttonBlock, "text") ?? string.Empty).IndexOf("TOGGLE PUMP", StringComparison.OrdinalIgnoreCase) >= 0,
                        "button.text must round-trip 'TOGGLE PUMP', got '" + V31Str(buttonBlock, "text") + "'.");
                    Assert.Equal("SA_Button", V31Str(buttonBlock, "text_font"));
                    JObject touchBlock = V31Obj(buttonObj, "touch");
                    Assert.True(touchBlock != null, "Button must carry touch block; got " + buttonObj.ToString(Formatting.None));
                    JObject touchDown = V31Obj(touchBlock, "down");
                    JObject touchUp = V31Obj(touchBlock, "up");
                    Assert.True(touchDown != null && string.Equals(V31Str(touchDown, "expression"), "Pump_Run = 1", StringComparison.Ordinal),
                        "touch.down.expression must be 'Pump_Run = 1', got " + (touchDown == null ? "(absent)" : touchDown.ToString(Formatting.None)) + ".");
                    Assert.True(touchUp != null && string.Equals(V31Str(touchUp, "expression"), "Pump_Run = 0", StringComparison.Ordinal),
                        "touch.up.expression must be 'Pump_Run = 0', got " + (touchUp == null ? "(absent)" : touchUp.ToString(Formatting.None)) + ".");
                    JObject accessBlock = V31Obj(buttonObj, "access");
                    Assert.True(accessBlock != null, "Button must carry access block; got " + buttonObj.ToString(Formatting.None));
                    Assert.Equal("DesignToggle", V31Str(accessBlock, "name"));
                    Assert.True((V31Str(accessBlock, "tooltip") ?? string.Empty).IndexOf("Toggle pump", StringComparison.OrdinalIgnoreCase) >= 0,
                        "access.tooltip must round-trip, got '" + V31Str(accessBlock, "tooltip") + "'.");
                    _output.WriteLine(
                        "V32 inspect toggle_button: button type=0 text='TOGGLE PUMP' (fills write-only per ADR-0021 spike; block="
                        + buttonBlock.ToString(Formatting.None) + ") + touch down/up + access tooltip round-trip OK.");

                    JObject trendObj = V31ByAn(pageObjects, refAns["live_trend"]);
                    Assert.True(trendObj != null, "live_trend AN missing from inspect.");
                    Assert.True(string.Equals(V31Str(trendObj, "class"), "Trend", StringComparison.OrdinalIgnoreCase),
                        "Trend class must be 'Trend', got '" + V31Str(trendObj, "class") + "'.");
                    JObject trendBlock = V31Obj(trendObj, "trend");
                    Assert.True(trendBlock != null, "Trend object must carry trend block; got " + trendObj.ToString(Formatting.None));
                    Assert.Equal(120, V31Int(trendBlock, "samples"));
                    Assert.Equal(2, V31Int(trendBlock, "pixels_per_sample"));
                    JArray pens = V31Arr(trendBlock, "pens");
                    Assert.True(pens != null && pens.Count >= 2, "Trend must round-trip at least 2 pens; got " + (pens == null ? "(null)" : pens.ToString(Formatting.None)) + ".");
                    JObject pen0 = pens[0] as JObject;
                    JObject pen1 = pens[1] as JObject;
                    Assert.True(pen0 != null && string.Equals(V31Str(pen0, "expression"), V32TankTag, StringComparison.OrdinalIgnoreCase),
                        "Trend pen0 expression must be Tank_Level; got " + (pen0 == null ? "(null)" : pen0.ToString(Formatting.None)) + ".");
                    V31AssertColor(pen0["color"], "#06B6D4", "trend pen0.color");
                    Assert.True(pen1 != null && string.Equals(V31Str(pen1, "expression"), V32ReactorTag, StringComparison.OrdinalIgnoreCase),
                        "Trend pen1 expression must be Reactor_Temp; got " + (pen1 == null ? "(null)" : pen1.ToString(Formatting.None)) + ".");
                    V31AssertColor(pen1["color"], "#F59E0B", "trend pen1.color");
                    _output.WriteLine(
                        "V32 inspect live_trend: samples=120 px=2 pens [Tank_Level #06B6D4, Reactor_Temp #F59E0B] round-trip OK. trend="
                        + trendBlock.ToString(Formatting.None) + ".");

                    JObject groupObj = V31ByAn(pageObjects, refAns["legend_group"]);
                    Assert.True(groupObj != null, "legend_group AN " + refAns["legend_group"] + " (from refs) must be inspect-visible as a Group object.");
                    Assert.True(string.Equals(V31Str(groupObj, "class"), "Group", StringComparison.OrdinalIgnoreCase),
                        "Grouped object class must be 'Group', got '" + V31Str(groupObj, "class") + "'.");
                    // Live #55 evidence (run 2): after PageSave the grouped
                    // children are absorbed into the Group and do NOT
                    // re-enumerate by their placement ANs (the bridge verify
                    // exemption covers exactly this). Record presence
                    // verbatim; the Group AN + class are the gate.
                    bool legendAPresent = V31ByAn(pageObjects, refAns["legend_a"]) != null;
                    bool legendBPresent = V31ByAn(pageObjects, refAns["legend_b"]) != null;
                    _output.WriteLine(
                        "V32 inspect legend_group: refs AN=" + refAns["legend_group"] + " class=Group "
                        + "(children legend_a present=" + legendAPresent + " legend_b present=" + legendBPresent
                        + " post-save - absorbed-into-Group semantics recorded verbatim) - grouping round-trip OK.");

                    // ---------- Params + pack + compile ----------
                    _fixture.CloseLaunchedSessionForPack();
                    var paramRows = new List<object>
                    {
                        Args("section", "Page", "name", "Startup", "value", V32Page, "comment", "V3.2 live gate startup page"),
                        Args("section", "MultiMonitors", "name", "StartupPageScreen1", "value", V32Page, "comment", "V3.2 live gate SA screen startup page")
                    };
                    JObject paramEnv = V32Call(client, "bulk_upsert_parameters", Args(
                        "project_name", V32Project, "parameters", paramRows), "bulk_upsert_parameters(Startup)");
                    JObject paramData = V32RequireData(paramEnv, "bulk_upsert_parameters(Startup)");
                    _output.WriteLine("V32 bulk_upsert_parameters data=" + paramData.ToString(Formatting.None));
                    JArray paramWarnings = paramEnv["warnings"] as JArray;
                    if (paramWarnings != null)
                    {
                        Assert.True(paramWarnings.All(w => (w.ToString(Formatting.None)).IndexOf("startup_page_not_found", StringComparison.OrdinalIgnoreCase) < 0),
                            "No startup_page_not_found warning expected (DesignMain must exist in PAGES.DBF).");
                    }

                    JObject packData = V32RequireData(V32Call(client, "pack_project", Args(
                        "project_name", V32Project), "pack_project"), "pack_project");
                    _output.WriteLine("V32 pack_project: removed_records=" + V31Int(packData, "removed_records") + ".");

                    _fixture.RelaunchStudioFirstSession();
                    // Stale-RCW retry (V3.1/run-2 proven pattern): first
                    // post-relaunch compile may fail 0x800706BA on the dead
                    // pre-pack RCW; the bridge resets by design and the
                    // next call re-binds to the relaunched Builder.
                    JObject compileEnv = null;
                    for (int compileAttempt = 1; compileAttempt <= 3; compileAttempt++)
                    {
                        compileEnv = V32Call(client, "compile_project", Args(
                            "project_name", V32Project, "pack_first", false),
                            "compile_project(clean) attempt " + compileAttempt);
                        if (V31IsOk(compileEnv)) break;
                        string errText = V31ErrText(compileEnv);
                        if (errText.IndexOf("800706BA", StringComparison.OrdinalIgnoreCase) >= 0 && compileAttempt < 3)
                        {
                            _output.WriteLine(
                                "V32 compile attempt " + compileAttempt + " hit stale-RCW 0x800706BA (dead pre-pack Builder); "
                                + "bridge reset done by design — retrying so it re-binds to the relaunched Builder.");
                            Thread.Sleep(3000);
                            continue;
                        }

                        break;
                    }

                    JObject compileData = V32RequireData(compileEnv, "compile_project(clean)");
                    JArray diagnostics = V31Arr(compileData, "diagnostics");
                    string diagText = diagnostics == null ? "(none)" : diagnostics.ToString(Formatting.None);
                    _output.WriteLine(
                        "V32 compile: success=" + V31Bool(compileData, "success")
                        + ", diagnostics=" + (diagnostics == null ? 0 : diagnostics.Count)
                        + ", verbatim=" + (diagText.Length > 1200 ? diagText.Substring(0, 1200) + "...(truncated)" : diagText) + ".");
                    Assert.True(V31Bool(compileData, "success"), "compile_project must succeed (0 ERROR/FATAL). Diagnostics: " + diagText);
                    if (diagnostics != null)
                    {
                        foreach (JToken token in diagnostics)
                        {
                            var d = token as JObject;
                            string severity = d == null ? null : V31Str(d, "severity");
                            Assert.False(
                                string.Equals(severity, "ERROR", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(severity, "FATAL", StringComparison.OrdinalIgnoreCase),
                                "Compile diagnostic must not be ERROR/FATAL: " + (d == null ? token.ToString(Formatting.None) : d.ToString(Formatting.None)));
                        }
                    }

                    _output.WriteLine("V32 compile verdict: success=true with zero ERROR/FATAL diagnostics (asserted).");

                    // ---------- configure_computer_setup (temp ini) ----------
                    _fixture.CloseLaunchedSessionForPack();
                    string iniPath = _fixture.TempIniPathValue;
                    _output.WriteLine("V32 temp ini: " + iniPath);
                    Assert.True(!string.IsNullOrEmpty(iniPath) && File.Exists(iniPath),
                        "Temp sibling Config\\citect.ini must exist for configure_computer_setup.");
                    // Studio convergence during the relaunched compile
                    // session may have removed the seeded stale
                    // [Page]Startup (V3.1 run-3 evidence): log the section
                    // verbatim, then re-seed the harness-owned temp ini so
                    // the configure clearing proof still proves the real
                    // behaviour. Temp ini only; the real ini is never written.
                    string iniTextBefore = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    var pageSectionLines = new List<string>();
                    bool inPageSection = false;
                    foreach (string rawLine in iniTextBefore.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                    {
                        string trimmed = rawLine.Trim();
                        if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                        {
                            inPageSection = string.Equals(trimmed, "[Page]", StringComparison.OrdinalIgnoreCase);
                            if (inPageSection) pageSectionLines.Add(rawLine);
                            continue;
                        }

                        if (inPageSection) pageSectionLines.Add(rawLine);
                    }

                    _output.WriteLine("V32 temp ini [Page] section before configure: [" + string.Join(" | ", pageSectionLines.ToArray()) + "].");
                    if (!iniTextBefore.Contains("Startup=OldStalePage"))
                    {
                        _output.WriteLine("V32 stale seed absent (Studio convergence) — re-seeding Startup=OldStalePage (+ ScanTime=250 if missing) into the TEMP ini only.");
                        var reseeded = new List<string>();
                        string sectionNow = null;
                        bool pageSeededNow = false;
                        bool scanSeededNow = false;
                        foreach (string rawLine in iniTextBefore.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                        {
                            string trimmed = rawLine.Trim();
                            if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                            {
                                sectionNow = trimmed;
                                reseeded.Add(rawLine);
                                if (string.Equals(sectionNow, "[Page]", StringComparison.OrdinalIgnoreCase))
                                {
                                    pageSeededNow = true;
                                    reseeded.Add("Startup=OldStalePage");
                                }

                                continue;
                            }

                            if (string.Equals(sectionNow ?? string.Empty, "[Page]", StringComparison.OrdinalIgnoreCase))
                            {
                                int eq = rawLine.IndexOf('=');
                                string key = eq > 0 ? rawLine.Substring(0, eq).Trim() : null;
                                if (string.Equals(key, "Startup", StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }

                                if (string.Equals(key, "ScanTime", StringComparison.OrdinalIgnoreCase))
                                {
                                    scanSeededNow = true;
                                }
                            }

                            reseeded.Add(rawLine);
                        }

                        if (!pageSeededNow)
                        {
                            reseeded.Add("[Page]");
                            reseeded.Add("Startup=OldStalePage");
                        }

                        if (!scanSeededNow)
                        {
                            int startupIdx = reseeded.FindIndex(l => string.Equals(l.Trim(), "Startup=OldStalePage", StringComparison.OrdinalIgnoreCase));
                            reseeded.Insert(startupIdx >= 0 ? startupIdx + 1 : reseeded.Count, "ScanTime=250");
                        }

                        File.WriteAllLines(iniPath, reseeded.ToArray(), Encoding.GetEncoding(1252));
                        iniTextBefore = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    }

                    string iniHashDryBefore = FileSha256(iniPath);
                    Assert.Contains("Startup=OldStalePage", iniTextBefore);
                    _output.WriteLine("V32 temp ini sha256(before dry_run)=" + iniHashDryBefore + " (stale [Page]Startup=OldStalePage seeded).");

                    JObject dryData = V32RequireData(V32Call(client, "configure_computer_setup", Args(
                        "project_name", V32Project, "dry_run", true), "configure_computer_setup(dry_run)"),
                        "configure_computer_setup(dry_run)");
                    _output.WriteLine(
                        "V32 configure(dry_run): startup_page_from_param='" + V31Str(dryData, "startup_page_from_param")
                        + "', change_count=" + V31Int(dryData, "change_count") + ", changes=" + (V31Arr(dryData, "changes") == null ? "(null)" : V31Arr(dryData, "changes").ToString(Formatting.None)) + ".");
                    Assert.Equal(V32Page, V31Str(dryData, "startup_page_from_param"));
                    Assert.Equal(iniHashDryBefore, FileSha256(iniPath));
                    _output.WriteLine("V32 dry_run left temp ini bytes UNCHANGED (sha256 identical).");
                    JArray dryChanges = V31Arr(dryData, "changes");
                    Assert.True(dryChanges != null && dryChanges.Any(t =>
                        {
                            var c = t as JObject;
                            return c != null
                                && string.Equals(V31Str(c, "section"), "Page", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(c, "key"), "Startup", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(c, "before"), "OldStalePage", StringComparison.Ordinal)
                                && (c["after"] == null || c["after"].Type == JTokenType.Null);
                        }), "Dry diff must remove stale [Page]Startup=OldStalePage. Changes: "
                        + (dryChanges == null ? "(null)" : dryChanges.ToString(Formatting.None)));

                    JObject liveData = V32RequireData(V32Call(client, "configure_computer_setup", Args(
                        "project_name", V32Project, "dry_run", false), "configure_computer_setup(live)"),
                        "configure_computer_setup(live)");
                    _output.WriteLine(
                        "V32 configure(live): operation_id='" + V31Str(liveData, "operation_id")
                        + "', change_count=" + V31Int(liveData, "change_count") + ".");
                    Assert.False(string.IsNullOrWhiteSpace(V31Str(liveData, "operation_id")));
                    string iniTextAfter = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    Assert.DoesNotContain("Startup=OldStalePage", iniTextAfter);
                    Assert.Contains("ScanTime=250", iniTextAfter);
                    Assert.Contains("[Client]", iniTextAfter);
                    _output.WriteLine("V32 live ini verdict: stale [Page]Startup removed, ScanTime preserved, [Client] written (asserted in text).");

                    // ---------- Runtime + two screenshots ----------
                    List<int> runtimeBefore = _fixture.SnapshotRuntimePids();
                    _output.WriteLine("V32 runtime pids before: [" + string.Join(", ", runtimeBefore.Select(p => p.ToString()).ToArray()) + "].");
                    JObject startEnv = V32Call(client, "runtime_start", Args("project_name", V32Project), "runtime_start");
                    _output.WriteLine(
                        "V32 runtime_start: ok=" + V31IsOk(startEnv)
                        + (V31IsOk(startEnv)
                            ? ", data=" + (startEnv["data"] == null ? "(null)" : startEnv["data"].ToString(Formatting.None))
                            : ", verbatim=" + V31ErrText(startEnv) + "."));

                    bool modalDone = false;
                    byte[] shot1 = null;
                    byte[] shot2 = null;
                    try
                    {
                        // Poll State 1 (Pump_Run=0, Tank_Level=22, Reactor_Temp=32).
                        string lastDesc = "(none yet)";
                        bool state1 = false;
                        DateTime deadline1 = DateTime.UtcNow.AddSeconds(150);
                        while (DateTime.UtcNow < deadline1 && !state1)
                        {
                            List<int> ownedNow = _fixture.SnapshotRuntimePids()
                                .Where(p => !runtimeBefore.Contains(p)).ToList();
                            if (ownedNow.Count > 0 && !modalDone)
                            {
                                modalDone = _fixture.DismissRuntimeDemoModeModal(ownedNow);
                                if (modalDone) _output.WriteLine("V32 demo-mode modal dismissed on OWNED Runtime pid(s): [" + string.Join(", ", ownedNow.Select(p => p.ToString()).ToArray()) + "].");
                            }

                            Dictionary<string, string> values = V32TryReadTags(client);
                            string desc = V32TagDesc(values);
                            if (!string.Equals(desc, lastDesc, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V32 State1 poll: " + desc + ".");
                                lastDesc = desc;
                            }

                            if (V31TagEquals(values, V32PumpTag, 0) && V31TagEquals(values, V32TankTag, 22) && V31TagEquals(values, V32ReactorTag, 32))
                            {
                                state1 = true;
                            }
                            else
                            {
                                Thread.Sleep(2000);
                            }
                        }

                        Assert.True(state1,
                            "Runtime never served State1 (Pump_Run=0, Tank_Level=22, Reactor_Temp=32) within 150s. Last: "
                            + lastDesc + ". Simulator requests=" + sim.RequestCount + ". Server stderr tail: " + client.StderrTail());
                        _output.WriteLine("V32 State1 SERVED: Pump_Run=0 Tank_Level=22 Reactor_Temp=32 via live Modbus TCP (" + sim.RequestCount + " requests so far).");

                        shot1 = V32CaptureScreenshot(client, "State1");
                        int w1, h1;
                        V31PngDims(shot1, out w1, out h1);
                        Assert.True(w1 > 200 && h1 > 110, "Screenshot1 dims must exceed modal size (got " + w1 + "x" + h1 + ").");
                        V31SavePng(shot1, "v32-runtime-state1.png");

                        // Flip the PLC to State 2.
                        sim.SetState(true, 84, 88);
                        _output.WriteLine("V32 simulator flipped to State2 (Pump_Run=1, Tank_Level=84, Reactor_Temp=88); polling CtAPI...");
                        string lastDesc2 = "(none yet)";
                        bool state2 = false;
                        DateTime deadline2 = DateTime.UtcNow.AddSeconds(150);
                        while (DateTime.UtcNow < deadline2 && !state2)
                        {
                            List<int> ownedNow2 = _fixture.SnapshotRuntimePids()
                                .Where(p => !runtimeBefore.Contains(p)).ToList();
                            if (ownedNow2.Count > 0 && !modalDone)
                            {
                                modalDone = _fixture.DismissRuntimeDemoModeModal(ownedNow2);
                            }

                            Dictionary<string, string> values2 = V32TryReadTags(client);
                            string desc2 = V32TagDesc(values2);
                            if (!string.Equals(desc2, lastDesc2, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V32 State2 poll: " + desc2 + ".");
                                lastDesc2 = desc2;
                            }

                            if (V31TagEquals(values2, V32PumpTag, 1) && V31TagEquals(values2, V32TankTag, 84) && V31TagEquals(values2, V32ReactorTag, 88))
                            {
                                state2 = true;
                            }
                            else
                            {
                                Thread.Sleep(2000);
                            }
                        }

                        Assert.True(state2,
                            "Runtime never served State2 (Pump_Run=1, Tank_Level=84, Reactor_Temp=88) within 150s. Last: " + lastDesc2
                            + ". Simulator requests=" + sim.RequestCount + ".");
                        _output.WriteLine("V32 State2 SERVED: Pump_Run=1 Tank_Level=84 Reactor_Temp=88 via live Modbus TCP.");

                        Thread.Sleep(1500);
                        shot2 = V32CaptureScreenshot(client, "State2");
                        int w2, h2;
                        V31PngDims(shot2, out w2, out h2);
                        Assert.True(w2 > 200 && h2 > 110, "Screenshot2 dims must exceed modal size (got " + w2 + "x" + h2 + ").");
                        V31SavePng(shot2, "v32-runtime-state2.png");

                        int changedPixels, totalPixels;
                        V31PixelDiff(shot1, shot2, "State1 vs State2", out changedPixels, out totalPixels);
                        double pct = totalPixels > 0 ? 100.0 * changedPixels / totalPixels : 0;
                        Assert.True(changedPixels > 1000 && pct > 1.0,
                            "Dark-theme runtime proof: screenshots must differ substantially (changed="
                            + changedPixels + " pixels, " + pct.ToString("0.00", CultureInfo.InvariantCulture)
                            + "%); got changed=" + changedPixels + " pct=" + pct.ToString("0.00", CultureInfo.InvariantCulture) + ".");
                        _output.WriteLine(
                            "V32 RUNTIME_DARK_THEME_PROVED: State1 vs State2 screenshots differ by "
                            + changedPixels + " pixels (" + pct.ToString("0.00", CultureInfo.InvariantCulture)
                            + "% > 1% threshold) — scaled Symbol Set, fill level, threshold/flashing pill, display states, KPIs and Trend updated live.");
                    }
                    finally
                    {
                        try
                        {
                            JObject stopEnv = V32Call(client, "runtime_stop", Args("project_name", V32Project), "runtime_stop");
                            _output.WriteLine("V32 runtime_stop verdict: ok=" + V31IsOk(stopEnv)
                                + (V31IsOk(stopEnv) ? string.Empty : " verbatim=" + V31ErrText(stopEnv)) + ".");
                        }
                        catch (Exception ex)
                        {
                            _output.WriteLine("V32 runtime_stop threw (teardown backstop follows): " + ex.GetType().Name + ": " + ex.Message);
                        }

                        _fixture.TeardownRuntimeProcesses(runtimeBefore);
                        List<int> runtimeAfter = _fixture.SnapshotRuntimePids();
                        _output.WriteLine(
                            "V32 runtime pids after teardown: [" + string.Join(", ", runtimeAfter.Select(p => p.ToString()).ToArray())
                            + "] (before-set preserved verbatim).");
                        Assert.True(new HashSet<int>(runtimeAfter).SetEquals(runtimeBefore),
                            "Runtime teardown must leave exactly the before-set (foreign pids untouched, owned pids gone).");
                    }
                }

                _output.WriteLine("V32 simulator total Modbus requests served: " + sim.RequestCount + ".");
            }

            // Hygiene: real files byte-identical; owned Citect processes
            // all gone (after-set == before-set; a foreign pre-existing
            // session is preserved, never killed); pump simulator alive.
            string masterHashAfter = FileSha256(realMasterPath);
            string iniHashAfter = FileSha256(realIniPath);
            _output.WriteLine("V32 real MASTER.DBF sha256(after)=" + masterHashAfter + " (unchanged=" + (masterHashAfter == masterHashBefore) + ").");
            _output.WriteLine("V32 real citect.ini sha256(after)=" + iniHashAfter + " (unchanged=" + (iniHashAfter == iniHashBefore) + ").");
            Assert.Equal(masterHashBefore, masterHashAfter);
            Assert.Equal(iniHashBefore, iniHashAfter);

            List<string> citectAfter = V32SnapshotCitectPids();
            _output.WriteLine("V32 Citect processes after: [" + string.Join(", ", citectAfter.ToArray()) + "] (before: [" + string.Join(", ", citectBefore.ToArray()) + "]).");
            Assert.True(new HashSet<string>(citectAfter, StringComparer.OrdinalIgnoreCase).SetEquals(citectBefore),
                "Citect process after-set must equal the before-set (owned Builder/Studio/Runtime all closed; foreign pre-existing processes preserved verbatim, never killed).");

            if (pumpSimNameBefore != null)
            {
                using (Process pumpSim = Process.GetProcessById(pumpSimPid))
                {
                    Assert.Equal(pumpSimNameBefore, pumpSim.ProcessName);
                    Assert.Equal(pumpSimStartBefore, pumpSim.StartTime);
                }

                _output.WriteLine("V32 pump simulator pid 9904 untouched (same process name + start time).");
            }

            _output.WriteLine("V32 gate complete: stdio 55 tools + HMI guide resource, one-batch dark-theme design, inspect round-trip, 0-error compile, configure, State1/State2 CtAPI reads, two-screenshot pixel-diff — all proved.");
        }

        // --------------------------------------------------------------
        // Ticket #61: V3.3 live hardening & done gate (GuidedDemoV33).
        // Drives the REAL CitechMcp.Server.exe over stdio JSON-RPC with
        // ONLY a disposable temp --user-root and temp Config\citect.ini
        // ([CTEDIT] Config=/USER=/DATA=/RUN=/Logs= redirected to temp via
        // the DesignDemoV32 fixture lane, reused here under the
        // GuidedDemoV33 project name), an in-process Modbus TCP simulator
        // on an OS-ephemeral loopback port (never the user's :1504 pump
        // simulator, never the Hyper-V excluded range), and real Citect
        // SCADA 2018 R2. Proves: initialize capabilities + 55 tools + 6
        // guide resources + 4 prompts; create_graphics_page
        // (set_as_startup:true) with Studio/Runtime closed; ONE atomic
        // guided 1920x1080 dark-theme batch (flat SquareV3 buttons,
        // TREND.DBF pens, arc gauge 270..20/20..60/60..90, pipe+polygon,
        // Symbol Set, tank fill_level, ###.# KPIs) spanning the true
        // canvas; layout_diagnostics clean + >=80% coverage; uncropped
        // preview (clipboard_full 1920x1080, cropped:false); pack +
        // 0-error compile; configure; live Runtime with an oscillating
        // simulator so the Trend Server plots VISIBLE pen curves
        // (exact-colour pixel proof inside the scaled Trend rect).
        // Real MASTER.DBF / citect.ini SHA-256 asserted byte-identical.
        // --------------------------------------------------------------

        private const string V33Project = "GuidedDemoV33";
        private const string V33Page = "GuidedMain";
        private const string V33Cluster = "Cluster1";
        private const string V33Computer = "GuidedServer";
        private const string V33Board = "GuidedBoard";
        private const string V33PortName = "GuidedPort";
        private const string V33IoDevice = "GuidedPLC";
        private const string V33Equipment = "Plant.Guided01";
        private const string V33PumpTag = "V33_PumpRun";
        private const string V33LevelTag = "V33_Level";
        private const string V33PressureTag = "V33_Pressure";
        private const string V33LevelTrend = "Tr_V33_Level";
        private const string V33PressureTrend = "Tr_V33_Pressure";

        private JObject V33Call(LiveStdioClient client, string tool, Dictionary<string, object> args, string step)
        {
            byte[] image;
            JObject envelope = client.CallTool(tool, args, out image);
            _output.WriteLine(
                "V33 " + step + " (" + tool + "): ok=" + V31IsOk(envelope)
                + (V31IsOk(envelope) ? string.Empty : " verbatim=" + V31ErrText(envelope))
                + (image != null ? ", image_bytes=" + image.Length : string.Empty) + ".");
            return envelope;
        }

        private JObject V33RequireData(JObject envelope, string step)
        {
            Assert.True(V31IsOk(envelope), "V33 step '" + step + "' FAILED verbatim: " + V31ErrText(envelope) + ".");
            JObject data = envelope["data"] as JObject;
            Assert.NotNull(data);
            return data;
        }

        private static Dictionary<string, object> V33CardProps()
        {
            return Args(
                "corner_radius", 12,
                "fill_color", "#1E293B",
                "gradient", Args("mode", "top_to_bottom", "color", "#0F172A"),
                "line_width", 2,
                "line_color", "#334155",
                "filled", true,
                "effect_3d", Args("style", "raised", "depth", 2));
        }

        /// <summary>Live tag values via runtime_read_tags, or null when the
        /// call is not ok (Runtime/CtAPI not ready yet during the poll).</summary>
        private Dictionary<string, string> V33TryReadTags(LiveStdioClient client)
        {
            byte[] image;
            JObject envelope = client.CallTool("runtime_read_tags", Args(
                "project_name", V33Project,
                "tag_names", new List<object> { V33PumpTag, V33LevelTag, V33PressureTag }), out image);
            if (!V31IsOk(envelope)) return null;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            JArray tags = V31Arr(V31Obj(envelope, "data"), "tags");
            if (tags == null) return values;
            foreach (JToken token in tags)
            {
                var entry = token as JObject;
                if (entry == null || !V31Bool(entry, "ok")) continue;
                string name = V31Str(entry, "name");
                JToken valueToken = entry["value"];
                string value = valueToken == null || valueToken.Type == JTokenType.Null
                    ? null
                    : valueToken.Type == JTokenType.String ? (string)valueToken : valueToken.ToString(Formatting.None);
                if (name != null) values[name] = value;
            }

            return values;
        }

        private static string V33TagDesc(Dictionary<string, string> values)
        {
            if (values == null) return "(read_tags not ok yet)";
            return V33PumpTag + "=" + (values.ContainsKey(V33PumpTag) ? values[V33PumpTag] : "(absent)")
                + " " + V33LevelTag + "=" + (values.ContainsKey(V33LevelTag) ? values[V33LevelTag] : "(absent)")
                + " " + V33PressureTag + "=" + (values.ContainsKey(V33PressureTag) ? values[V33PressureTag] : "(absent)");
        }

        private byte[] V33CaptureScreenshot(LiveStdioClient client, string label)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            string lastError = "(none)";
            while (DateTime.UtcNow < deadline)
            {
                byte[] image;
                JObject shot = client.CallTool("runtime_capture_screenshot", Args(
                    "project_name", V33Project), out image);
                string lane = "project_name-filtered";
                if (!V31IsOk(shot) || image == null)
                {
                    lastError = V31ErrText(shot);
                    shot = client.CallTool("runtime_capture_screenshot", Args(), out image);
                    lane = "no-filter";
                    lastError = V31ErrText(shot);
                }

                if (V31IsOk(shot) && image != null && image.Length > 24 && image[0] == (byte)0x89)
                {
                    int w, h;
                    V31PngDims(image, out w, out h);
                    _output.WriteLine(
                        "V33 screenshot [" + label + "] (" + lane + " lane): dims=" + w + "x" + h
                        + ", bytes=" + image.Length + ".");
                    if (w > 200 && h > 110) return image;
                    lastError = "modal-sized capture " + w + "x" + h + "; retrying";
                }

                Thread.Sleep(3000);
            }

            Assert.Fail("V33 screenshot [" + label + "] never succeeded within 60s. Last verbatim: " + lastError);
            return null;
        }

        /// <summary>Count pixels exactly matching an RGB colour inside a
        /// rectangle of a PNG (ticket #61 Trend pen-colour proof).</summary>
        private static int V33CountExactColor(byte[] png, int x0, int y0, int x1, int y1, int r, int g, int b)
        {
            int count = 0;
            using (var ms = new MemoryStream(png))
            using (var bmp = new Bitmap(ms))
            {
                int left = Math.Max(0, Math.Min(x0, bmp.Width - 1));
                int top = Math.Max(0, Math.Min(y0, bmp.Height - 1));
                int right = Math.Max(left + 1, Math.Min(x1, bmp.Width));
                int bottom = Math.Max(top + 1, Math.Min(y1, bmp.Height));
                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int strideAbs = Math.Abs(data.Stride);
                    var pixels = new byte[strideAbs * bmp.Height];
                    Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                    for (int y = top; y < bottom; y++)
                    {
                        int rowBase = data.Stride >= 0 ? y * strideAbs : (bmp.Height - 1 - y) * strideAbs;
                        for (int x = left; x < right; x++)
                        {
                            int o = rowBase + x * 4; // BGRA byte order
                            if (pixels[o] == (byte)b && pixels[o + 1] == (byte)g && pixels[o + 2] == (byte)r) count++;
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }

            return count;
        }

        /// <summary>Count pixels visibly different from the dark canvas
        /// #0F172A inside a rectangle (ticket #61 uncropped-preview
        /// bottom/right card presence proof).</summary>
        private static int V33CountNonBackground(byte[] png, int x0, int y0, int x1, int y1)
        {
            int count = 0;
            using (var ms = new MemoryStream(png))
            using (var bmp = new Bitmap(ms))
            {
                int left = Math.Max(0, Math.Min(x0, bmp.Width - 1));
                int top = Math.Max(0, Math.Min(y0, bmp.Height - 1));
                int right = Math.Max(left + 1, Math.Min(x1, bmp.Width));
                int bottom = Math.Max(top + 1, Math.Min(y1, bmp.Height));
                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int strideAbs = Math.Abs(data.Stride);
                    var pixels = new byte[strideAbs * bmp.Height];
                    Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                    for (int y = top; y < bottom; y++)
                    {
                        int rowBase = data.Stride >= 0 ? y * strideAbs : (bmp.Height - 1 - y) * strideAbs;
                        for (int x = left; x < right; x++)
                        {
                            int o = rowBase + x * 4; // BGRA; canvas #0F172A = R15 G23 B42
                            int diff = Math.Abs(pixels[o] - 42) + Math.Abs(pixels[o + 1] - 23) + Math.Abs(pixels[o + 2] - 15);
                            if (diff > 30) count++;
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }

            return count;
        }

        [DllImport("user32.dll")]
        private static extern uint GetClipboardSequenceNumber();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        /// <summary>Ticket #61 diagnostic (run 9-12 evidence): direct STA
        /// PageThumbnailToClipboard probe mirroring the ADR-0022 spike
        /// invocation, trying the production short form, an int form, and
        /// the 512 thumbnail size, with EXCEPINFO description surfaced.</summary>
        private string StaV33ThumbnailProbe(object sizeArgument, string label)
        {
            string result = null;
            var thread = new Thread(delegate ()
            {
                object application = null;
                try
                {
                    var invoker = new RawComDispatchInvoker();
                    application = invoker.BindActiveApplication();
                    string selected = Convert.ToString(invoker.Invoke(application, "ProjectSelected", null).ReturnValue);
                    string pageOpenOutcome;
                    try
                    {
                        invoker.Invoke(application, "PageOpen", new object[] { V33Project, V33Page });
                        pageOpenOutcome = "PageOpen ok";
                    }
                    catch (ComInvocationException ex)
                    {
                        pageOpenOutcome = "PageOpen THREW hr=0x" + ex.HResultCode.ToString("X8") + " desc='" + (ex.Description ?? "(null)") + "'";
                    }

                    string page;
                    try
                    {
                        page = Convert.ToString(invoker.Invoke(application, "PageName", null).ReturnValue);
                    }
                    catch (ComInvocationException ex)
                    {
                        page = "(threw hr=0x" + ex.HResultCode.ToString("X8") + " desc='" + (ex.Description ?? "(null)") + "')";
                    }

                    string prefix = label + ": selected='" + selected + "' " + pageOpenOutcome + " page='" + page + "'";
                    uint clipSeqBefore = GetClipboardSequenceNumber();
                    bool clipOpened = OpenClipboard(IntPtr.Zero);
                    string clipState = "clipSeq=" + clipSeqBefore + " open=" + clipOpened;
                    if (clipOpened)
                    {
                        bool emptied = EmptyClipboard();
                        clipState += " empty=" + emptied;
                        CloseClipboard();
                    }

                    prefix += " [" + clipState + "]";
                    if (label.StartsWith("dirty", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            invoker.Invoke(application, "DrawRectangle", new object[] { (short)20, (short)20, (short)120, (short)100 });
                            prefix += " DrawRectangle ok (page now dirty in editor)";
                        }
                        catch (ComInvocationException ex)
                        {
                            prefix += " DrawRectangle THREW hr=0x" + ex.HResultCode.ToString("X8") + " desc='" + (ex.Description ?? "(null)") + "'";
                        }
                    }
                    try
                    {
                        ComInvocationResult invokeResult = invoker.Invoke(application, "PageThumbnailToClipboard", new object[] { sizeArgument });
                        object rv = invokeResult.ReturnValue;
                        result = prefix + " thumbnail OK return="
                            + (rv == null ? "(null/VT_EMPTY)" : rv.ToString()) + " (" + (rv == null ? "null" : rv.GetType().Name) + ")";
                    }
                    catch (ComInvocationException ex)
                    {
                        result = prefix + " thumbnail THREW hr=0x" + ex.HResultCode.ToString("X8")
                            + " desc='" + (ex.Description ?? "(null)") + "' argErr=" + (ex.ArgErr.HasValue ? ex.ArgErr.Value.ToString() : "(null)");
                    }
                }
                catch (ComInvocationException ex)
                {
                    result = label + ": THREW member=" + ex.Member + " hr=0x" + ex.HResultCode.ToString("X8")
                        + " desc='" + (ex.Description ?? "(null)") + "' argErr=" + (ex.ArgErr.HasValue ? ex.ArgErr.Value.ToString() : "(null)")
                        + " message='" + ex.Message + "'";
                }
                catch (Exception ex)
                {
                    result = label + ": THREW " + ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    if (application != null)
                    {
                        try { Marshal.ReleaseComObject(application); } catch { }
                    }
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            if (!thread.Join(TimeSpan.FromSeconds(90)))
            {
                return label + ": TIMEOUT (STA probe did not finish within 90s)";
            }

            return result ?? (label + ": (no result)");
        }

        [LiveFact]
        public void Live_V33_GuidedFullCanvasAndLiveTrendDoneGate()
        {
            LiveGuard.EnsureLive();

            var hostProbe = new CitectHostEnvironment();
            string realUserRoot = hostProbe.ResolveUserRootPath().Path;
            string realDataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string realMasterPath = Path.Combine(realUserRoot, "MASTER.DBF");
            string realIniPath = Path.Combine(realDataRoot, "Config", "citect.ini");
            string masterHashBefore = FileSha256(realMasterPath);
            string iniHashBefore = FileSha256(realIniPath);
            _output.WriteLine("V33 real MASTER.DBF sha256(before)=" + masterHashBefore + " (" + realMasterPath + ").");
            _output.WriteLine("V33 real citect.ini sha256(before)=" + iniHashBefore + " (" + realIniPath + ").");

            List<string> citectBefore = V32SnapshotCitectPids();
            _output.WriteLine("V33 Citect processes before: [" + string.Join(", ", citectBefore.ToArray()) + "].");
            int pumpSimPid = 9904;
            string pumpSimNameBefore = null;
            DateTime pumpSimStartBefore = DateTime.MinValue;
            try
            {
                using (Process pumpSim = Process.GetProcessById(pumpSimPid))
                {
                    pumpSimNameBefore = pumpSim.ProcessName;
                    pumpSimStartBefore = pumpSim.StartTime;
                }

                _output.WriteLine(
                    "V33 pump simulator before: pid=9904 name=" + pumpSimNameBefore
                    + " start=" + pumpSimStartBefore.ToString("o") + " (must remain untouched).");
            }
            catch (Exception ex)
            {
                _output.WriteLine("V33 pump simulator pid 9904 not present before: " + ex.GetType().Name + ": " + ex.Message);
            }

            // In-process Modbus TCP PLC simulator on an OS-ephemeral port
            // (TcpListener port 0 => OS pick outside Hyper-V 55123-55222).
            using (var sim = new V31ModbusSimulator(false, 50, 50))
            {
                _output.WriteLine("V33 Modbus simulator listening 127.0.0.1:" + sim.Port + " (ephemeral).");
                Assert.True(sim.Port != 1504, "Ephemeral simulator port must never be the user's :1504 simulator.");
                Assert.False(sim.Port >= 55123 && sim.Port <= 55222,
                    "Ephemeral simulator port " + sim.Port + " falls in the Hyper-V excluded range 55123-55222 (ADR-0022 spike).");
                _fixture = new LiveFixture(_output, RegistryVariant.DesignDemoV32, V33Project);
                _fixture.V3StarterStyle = "situational_awareness";

                using (var client = LiveStdioClient.StartIsolated(_fixture.UserRootPath))
                {
                    client.CallTimeoutMs = 600000;
                    _output.WriteLine(
                        "V33 stdio server started isolated: --user-root " + _fixture.UserRootPath
                        + " (initialize handshake OK in StartIsolated).");

                    // ---------- Protocol, guides & prompts gate ----------
                    Assert.NotNull(client.InitializeResult);
                    JObject capabilities = client.InitializeResult["result"] != null
                        ? client.InitializeResult["result"]["capabilities"] as JObject : null;
                    Assert.True(capabilities != null, "initialize must return capabilities. Frame: " + client.InitializeResult.ToString(Formatting.None));
                    Assert.True(capabilities["tools"] != null, "initialize capabilities must advertise tools. Got: " + capabilities.ToString(Formatting.None));
                    Assert.True(capabilities["resources"] != null, "initialize capabilities must advertise resources. Got: " + capabilities.ToString(Formatting.None));
                    Assert.True(capabilities["prompts"] != null, "initialize capabilities must advertise prompts (ticket #58). Got: " + capabilities.ToString(Formatting.None));
                    _output.WriteLine("V33 initialize capabilities=" + capabilities.ToString(Formatting.None) + ".");

                    JArray tools = client.ListTools();
                    _output.WriteLine("V33 tools/list count=" + tools.Count + " (expected exactly 65).");
                    Assert.Equal(65, tools.Count);

                    JArray resources = client.ListResources();
                    var resourceUris = new List<string>();
                    foreach (JToken token in resources)
                    {
                        var r = token as JObject;
                        if (r != null && r["uri"] != null) resourceUris.Add((string)r["uri"]);
                    }

                    _output.WriteLine("V33 resources/list uris=[" + string.Join(", ", resourceUris.ToArray()) + "].");
                    string[] guideUris =
                    {
                        "citech://guides/hmi-design", "citech://guides/scada-bootstrap",
                        "citech://guides/hmi-layout-theme", "citech://guides/pid-graphics",
                        "citech://guides/instrumentation-trends-alarms", "citech://guides/visual-qa"
                    };
                    foreach (string uri in guideUris)
                    {
                        Assert.Contains(uri, resourceUris);
                    }

                    foreach (string uri in guideUris)
                    {
                        string text = client.ReadResource(uri);
                        Assert.False(string.IsNullOrWhiteSpace(text), "resources/read '" + uri + "' must be non-empty.");
                        _output.WriteLine("V33 resources/read " + uri + ": chars=" + text.Length + ".");
                    }

                    JArray prompts = client.ListPrompts();
                    var promptNames = new List<string>();
                    foreach (JToken token in prompts)
                    {
                        var p = token as JObject;
                        if (p != null && p["name"] != null) promptNames.Add((string)p["name"]);
                    }

                    _output.WriteLine("V33 prompts/list names=[" + string.Join(", ", promptNames.ToArray()) + "] (expected 5).");
                    Assert.Equal(5, promptNames.Count);
                    foreach (string expected in new[] { "bootstrap_scada_project", "design_hmi_page", "layout_grid", "wire_pid_and_animations", "qa_graphics_page" })
                    {
                        Assert.Contains(expected, promptNames);
                    }

                    JObject designPrompt = client.GetPromptResult("design_hmi_page",
                        new Dictionary<string, string> { { "project_name", V33Project }, { "page_name", V33Page }, { "theme", "dark" } });
                    string designPromptText = (string)designPrompt["messages"][0]["content"]["text"];
                    Assert.False(string.IsNullOrWhiteSpace(designPromptText), "prompts/get design_hmi_page must return message text.");
                    Assert.Contains("1920x1080", designPromptText);
                    Assert.Contains("citech://guides/hmi-layout-theme", designPromptText);
                    _output.WriteLine("V33 prompts/get design_hmi_page: chars=" + designPromptText.Length + " (1920x1080 + layout guide present).");

                    JObject qaPrompt = client.GetPromptResult("qa_graphics_page",
                        new Dictionary<string, string> { { "project_name", V33Project }, { "page_name", V33Page } });
                    string qaPromptText = (string)qaPrompt["messages"][0]["content"]["text"];
                    Assert.False(string.IsNullOrWhiteSpace(qaPromptText), "prompts/get qa_graphics_page must return message text.");
                    Assert.Contains("layout_diagnostics", qaPromptText);
                    Assert.Contains("citech://guides/visual-qa", qaPromptText);
                    _output.WriteLine("V33 prompts/get qa_graphics_page: chars=" + qaPromptText.Length + " (layout_diagnostics + visual-qa guide present).");

                    // ---------- Starter + project + topology + PLC + tags ----------
                    JObject stylesData = V33RequireData(V33Call(client, "list_starter_styles", Args(), "list_starter_styles"), "list_starter_styles");
                    JArray styleRows = V31Arr(stylesData, "styles");
                    Assert.True(styleRows != null && styleRows.Any(t =>
                        string.Equals(V31Str(t as JObject, "style"), "situational_awareness", StringComparison.OrdinalIgnoreCase)),
                        "situational_awareness starter style must be listed.");
                    _output.WriteLine("V33 list_starter_styles: total_starters=" + V31Int(stylesData, "total_starters")
                        + ", styles=[" + string.Join(", ", styleRows.Select(t => V31Str(t as JObject, "style")).ToArray()) + "].");

                    JObject createData = V33RequireData(V33Call(client, "create_project", Args(
                        "project_name", V33Project, "starter_style", "situational_awareness"), "create_project(SA)"), "create_project(SA)");
                    _output.WriteLine(
                        "V33 create_project: starter_name='" + V31Str(createData, "starter_name")
                        + "', starter_style='" + V31Str(createData, "starter_style") + "', directory='"
                        + V31Str(createData, "directory") + "'.");
                    Assert.Equal(_fixture.ProjectDirectoryPath, V31Str(createData, "directory"));

                    V33RequireData(V33Call(client, "provision_standalone_topology", Args(
                        "project_name", V33Project, "cluster_name", V33Cluster,
                        "computer_name", V33Computer, "dns_name", "localhost"), "provision_standalone_topology"),
                        "provision_standalone_topology");
                    _output.WriteLine("V33 provision_standalone_topology OK (Cluster1/" + V33Computer + ").");

                    V33RequireData(V33Call(client, "provision_io_device", Args(
                        "project_name", V33Project, "preset", "modbus_tcp",
                        "io_device_name", V33IoDevice, "computer_name", V33Computer,
                        "board_name", V33Board, "port_name", V33PortName,
                        "port_overrides", Args("OPTIONS", "-I127.0.0.1 -P" + sim.Port + " -T"),
                        "unit_overrides", Args("ADDR", "1")), "provision_io_device(modbus_tcp)"),
                        "provision_io_device(modbus_tcp)");
                    _output.WriteLine(
                        "V33 provision_io_device: preset=modbus_tcp MODNET/TCPIP -> 127.0.0.1:"
                        + sim.Port + " unit 1 (board " + V33Board + ", port " + V33PortName + ").");

                    V33RequireData(V33Call(client, "bulk_upsert_equipment", Args(
                        "project_name", V33Project,
                        "equipment", new List<object>
                        {
                            Args("name", "Plant", "cluster", V33Cluster),
                            Args("name", V33Equipment, "cluster", V33Cluster)
                        }), "bulk_upsert_equipment"), "bulk_upsert_equipment");

                    V33RequireData(V33Call(client, "bulk_upsert_variable_tags", Args(
                        "project_name", V33Project,
                        "tags", new List<object>
                        {
                            Args("name", V33PumpTag, "type", "DIGITAL", "io_device", V33IoDevice,
                                "address", "00001", "cluster", V33Cluster, "equipment", V33Equipment,
                                "item", "PumpRun", "comment", "V33 gate pump run coil 00001"),
                            Args("name", V33LevelTag, "type", "INT", "io_device", V33IoDevice,
                                "address", "40001", "cluster", V33Cluster, "equipment", V33Equipment,
                                "item", "Level", "comment", "V33 gate level register 40001"),
                            Args("name", V33PressureTag, "type", "INT", "io_device", V33IoDevice,
                                "address", "40002", "cluster", V33Cluster, "equipment", V33Equipment,
                                "item", "Pressure", "comment", "V33 gate pressure register 40002")
                        }), "bulk_upsert_variable_tags"), "bulk_upsert_variable_tags");
                    _output.WriteLine("V33 tags: V33_PumpRun DIGITAL 00001, V33_Level INT 40001, V33_Pressure INT 40002 on " + V33IoDevice + " OK.");

                    V33RequireData(V33Call(client, "bulk_upsert_trends", Args(
                        "project_name", V33Project,
                        "trends", new List<object>
                        {
                            Args("name", V33LevelTrend, "expr", V33LevelTag, "trig", "",
                                "sample_period", "00:00:01", "period", "24:00:00",
                                "format", "###.#", "eng_units", "%", "filename", "[data]:v33level",
                                "type", "TRN_PERIODIC", "cluster", V33Cluster,
                                "equipment", V33Equipment, "item", "Level",
                                "comment", "V33 gate level trend tag", "eng_zero", 0, "eng_full", 100, "deadband", "0.1"),
                            Args("name", V33PressureTrend, "expr", V33PressureTag, "trig", "",
                                "sample_period", "00:00:01", "period", "24:00:00",
                                "format", "###.#", "eng_units", "bar", "filename", "[data]:v33pressure",
                                "type", "TRN_PERIODIC", "cluster", V33Cluster,
                                "equipment", V33Equipment, "item", "Pressure",
                                "comment", "V33 gate pressure trend tag", "eng_zero", 0, "eng_full", 100, "deadband", "0.1")
                        }), "bulk_upsert_trends"), "bulk_upsert_trends");
                    _output.WriteLine("V33 trend tags: Tr_V33_Level (EXPR=V33_Level, SAMPLEPER 1s), Tr_V33_Pressure (EXPR=V33_Pressure, SAMPLEPER 1s) OK.");

                    // Cicode toggle functions called by the flat buttons.
                    string cicode =
                        "INT FUNCTION V33PumpSet()\r\n" +
                        "\t" + V33PumpTag + " = 1;\r\n" +
                        "\tRETURN " + V33PumpTag + ";\r\n" +
                        "END\r\n" +
                        "\r\n" +
                        "INT FUNCTION V33PumpStop()\r\n" +
                        "\t" + V33PumpTag + " = 0;\r\n" +
                        "\tRETURN " + V33PumpTag + ";\r\n" +
                        "END\r\n";
                    JObject ciData = V33RequireData(V33Call(client, "write_cicode_file", Args(
                        "project_name", V33Project, "filename", "GuidedPump.ci", "content", cicode), "write_cicode_file(GuidedPump.ci)"),
                        "write_cicode_file(GuidedPump.ci)");
                    _output.WriteLine(
                        "V33 write_cicode_file: file='" + V31Str(ciData, "filename")
                        + "', bytes_written=" + V31Int(ciData, "bytes_written") + " (V33PumpSet/V33PumpStop).");

                    // ---------- Library discovery (template + pump pair) ----------
                    JObject templateData = V33RequireData(V33Call(client, "search_graphics_library", Args(
                        "project_name", V33Project, "kind", "template", "limit", 50), "search(kind=template)"), "search(kind=template)");
                    JArray templateEntries = V31Arr(templateData, "entries");
                    Assert.True(templateEntries != null && templateEntries.Count > 0, "Template search must return real Templates.");
                    JObject chosenTemplate = null;
                    foreach (JToken token in templateEntries)
                    {
                        var e = token as JObject;
                        if (e != null
                            && string.Equals(V31Str(e, "name"), "blank@-HD1080", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(e, "library"), "situational_awareness", StringComparison.OrdinalIgnoreCase))
                        {
                            chosenTemplate = e;
                            break;
                        }
                    }

                    if (chosenTemplate == null)
                    {
                        foreach (JToken token in templateEntries)
                        {
                            var e = token as JObject;
                            if (e != null && (V31Str(e, "name") ?? string.Empty).StartsWith("blank@", StringComparison.OrdinalIgnoreCase))
                            {
                                chosenTemplate = e;
                                break;
                            }
                        }
                    }

                    if (chosenTemplate == null) chosenTemplate = templateEntries[0] as JObject;
                    string templateRef = V31Str(chosenTemplate, "library") + "." + V31Str(chosenTemplate, "name");
                    _output.WriteLine(
                        "V33 chosen template: '" + templateRef + "' (total_count=" + V31Int(templateData, "total_count")
                        + ", source_project='" + V31Str(chosenTemplate, "source_project") + "').");
                    Assert.Equal("situational_awareness.blank@-HD1080", templateRef);

                    JObject pumpSearchData = V33RequireData(V33Call(client, "search_graphics_library", Args(
                        "project_name", V33Project, "query", "pump", "kind", "symbol", "limit", 500),
                        "search(query=pump,symbol)"), "search(query=pump)");
                    JArray pumpEntries = V31Arr(pumpSearchData, "entries");
                    _output.WriteLine(
                        "V33 search(pump): total_count=" + V31Int(pumpSearchData, "total_count")
                        + ", entries=" + (pumpEntries == null ? 0 : pumpEntries.Count) + ".");
                    string greyLibrary = null;
                    string greenLibrary = null;
                    if (pumpEntries != null)
                    {
                        foreach (JToken token in pumpEntries)
                        {
                            var e = token as JObject;
                            if (e == null) continue;
                            if (string.Equals(V31Str(e, "name"), "left_grey", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(e, "library"), "pumps_base_large", StringComparison.OrdinalIgnoreCase))
                            {
                                greyLibrary = V31Str(e, "library");
                            }

                            if (string.Equals(V31Str(e, "name"), "left_green", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(e, "library"), "pumps_base_large", StringComparison.OrdinalIgnoreCase))
                            {
                                greenLibrary = V31Str(e, "library");
                            }
                        }
                    }

                    Assert.True(greyLibrary != null && greenLibrary != null,
                        "Mandated Symbol Set pair left_grey@pumps_base_large / left_green@pumps_base_large must exist (grey="
                        + (greyLibrary != null) + ", green=" + (greenLibrary != null) + ").");
                    _output.WriteLine("V33 Symbol Set pair verified in catalog: 'left_grey@" + greyLibrary + "' (off) vs 'left_green@" + greenLibrary + "' (on).");

                    // ---------- Studio-first session, then Studio CLOSED ----------
                    // create_graphics_page(set_as_startup:true) enforces Studio
                    // Lockout BEFORE any Builder contact (ticket #59), so the
                    // page create below must run with CitectIDE closed while a
                    // temp-ini Builder (launched by the fixture, never a
                    // bridge-spawned real-ini instance) stays bound.
                    bool accepted = _fixture.AttemptStudioVariant();
                    _output.WriteLine("V33 session attempt: accepted=" + accepted + " verified=" + _fixture.LastAttemptVerified + ".");
                    Assert.True(accepted && _fixture.LastAttemptVerified,
                        "Studio-first session did not verify ProjectSelected == '" + V33Project + "'. Outcome: " + _fixture.VariantOutcomeSummary);
                    Assert.True(_fixture.LaunchPairedBuilderAndPoll(),
                        "Paired Builder launch did not verify ProjectSelected == '" + V33Project + "'. Paired: " + _fixture.PairedDiagnostic);

                    // Live evidence (runs 1-6): graceful Studio close,
                    // force-killing Studio, killing/closing the Builder's
                    // CitectIDE companion, and both standalone launch forms
                    // all couple CtDraw32 to a CitectIDE companion through
                    // the shared kernel — a bound Builder with zero
                    // CitectIDE processes does not exist on this install.
                    // Lane: fully close the Studio-first session, relaunch
                    // Builder standalone (no /e) on the temp ini, and rely on
                    // the ticket #61 companion-aware production lockout
                    // (independent-Studio probe; companion parented by
                    // CtDraw32 does not block set_as_startup).
                    _fixture.CloseLaunchedSessionForPack();
                    Assert.True(_fixture.LaunchStandaloneBuilderOnlyAndPoll(),
                        "Standalone temp-ini Builder launch did not verify ProjectSelected == '" + V33Project + "'. Diagnostic: " + _fixture.PairedDiagnostic);
                    int studioCompanionCount = Process.GetProcessesByName("CitectIDE").Length;
                    int builderAfterClose = Process.GetProcessesByName("CtDraw32").Length;
                    int runtimeBeforeCreate = Process.GetProcessesByName("Citect32").Length;
                    _output.WriteLine(
                        "V33 standalone Builder lane: CitectIDE(companion)=" + studioCompanionCount
                        + " CtDraw32=" + builderAfterClose + " Citect32=" + runtimeBeforeCreate
                        + " (no independent Studio session; temp-ini Builder bound standalone).");
                    Assert.True(builderAfterClose >= 1,
                        "Temp-ini Graphics Builder must be running standalone (bridge binds to it; a bridge-spawned builder would use the real ini and is forbidden).");
                    Assert.Equal(0, runtimeBeforeCreate);

                    // ---------- create_graphics_page(set_as_startup:true) ----------
                    JObject createPageEnv = V33Call(client, "create_graphics_page", Args(
                        "project_name", V33Project, "page_name", V33Page, "template_name", templateRef,
                        "set_as_startup", true), "create_graphics_page(set_as_startup:true)");
                    JObject createPageData = V33RequireData(createPageEnv, "create_graphics_page(" + V33Page + ", set_as_startup)");
                    JArray startupWritten = V31Arr(createPageData, "startup_parameters_written");
                    Assert.True(startupWritten != null && startupWritten.Count == 2,
                        "startup_parameters_written must carry BOTH keys. Data: " + createPageData.ToString(Formatting.None));
                    bool wrotePageStartup = startupWritten.Any(t =>
                    {
                        var w = t as JObject;
                        return w != null
                            && string.Equals(V31Str(w, "section"), "Page", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(w, "name"), "Startup", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(w, "value"), V33Page, StringComparison.OrdinalIgnoreCase);
                    });
                    bool wroteMmStartup = startupWritten.Any(t =>
                    {
                        var w = t as JObject;
                        return w != null
                            && string.Equals(V31Str(w, "section"), "MultiMonitors", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(w, "name"), "StartupPageScreen1", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(w, "value"), V33Page, StringComparison.OrdinalIgnoreCase);
                    });
                    Assert.True(wrotePageStartup, "(Page,Startup)=" + V33Page + " must be in startup_parameters_written. Got: " + startupWritten.ToString(Formatting.None));
                    Assert.True(wroteMmStartup, "(MultiMonitors,StartupPageScreen1)=" + V33Page + " must be in startup_parameters_written (SA project). Got: " + startupWritten.ToString(Formatting.None));
                    JArray createBackups = V31Arr(createPageData, "backups");
                    Assert.True(createBackups != null && createBackups.Any(b =>
                        (b.ToString(Formatting.None) ?? string.Empty).IndexOf("param", StringComparison.OrdinalIgnoreCase) >= 0),
                        "param.dbf Snapshot Backup must be listed in backups. Data: " + createPageData.ToString(Formatting.None));
                    _output.WriteLine(
                        "V33 create_graphics_page(set_as_startup:true): written=" + startupWritten.ToString(Formatting.None)
                        + " param_backup_present=true operation_id='" + V31Str(createPageData, "operation_id") + "'.");

                    foreach (string[] keyPair in new[]
                    {
                        new[] { "Page", "Startup" },
                        new[] { "MultiMonitors", "StartupPageScreen1" }
                    })
                    {
                        JObject listData = V33RequireData(V33Call(client, "list_parameters", Args(
                            "project_name", V33Project, "section", keyPair[0], "name", keyPair[1],
                            "include_inherited", false), "list_parameters(" + keyPair[0] + "/" + keyPair[1] + ")"),
                            "list_parameters(" + keyPair[0] + "/" + keyPair[1] + ")");
                        JArray rows = V31Arr(listData, "parameters");
                        Assert.True(rows != null && rows.Count == 1,
                            "list_parameters (" + keyPair[0] + "," + keyPair[1] + ") must return exactly the own row. Got: "
                            + (rows == null ? "(null)" : rows.ToString(Formatting.None)));
                        Assert.Equal(V33Page, V31Str(rows[0] as JObject, "value"));
                        _output.WriteLine("V33 list_parameters (" + keyPair[0] + "," + keyPair[1] + "): value='" + V33Page + "' (own row).");
                    }

                    // ---------- Fresh-template layout geometry ----------
                    JObject insp0 = V33RequireData(V33Call(client, "inspect_graphics_page", Args(
                        "project_name", V33Project, "page_name", V33Page), "inspect_graphics_page(template)"),
                        "inspect_graphics_page(template)");
                    JObject appearance0 = V31Obj(insp0, "page_appearance");
                    string templateBefore = appearance0 == null ? null : V31Str(appearance0, "template");
                    _output.WriteLine(
                        "V33 fresh-template page_appearance: "
                        + (appearance0 == null ? "(absent)" : appearance0.ToString(Formatting.None))
                        + " (template_before='" + (templateBefore ?? "(absent)") + "').");
                    Assert.True(appearance0 != null && V31Int(appearance0, "width") == 1920 && V31Int(appearance0, "height") == 1080,
                        "situational_awareness.blank@-HD1080 must be a true 1920x1080 page. Appearance: "
                        + (appearance0 == null ? "(absent)" : appearance0.ToString(Formatting.None)));
                    JArray templateObjects = V31Arr(insp0, "objects");
                    double topBandBottom = 150;
                    double bottomLimitD = 1060;
                    if (templateObjects != null)
                    {
                        foreach (JToken token in templateObjects)
                        {
                            var o = token as JObject;
                            if (o == null) continue;
                            double oy = V31Num(o, "y");
                            double oh = V31Num(o, "height");
                            if (oy < 250 && oy + oh > topBandBottom) topBandBottom = oy + oh;
                            if (oy >= 900 && oy < bottomLimitD) bottomLimitD = oy;
                        }
                    }

                    int contentTop = (int)Math.Min(320, Math.Max(170, topBandBottom + 20));
                    int bottomLimit = (int)bottomLimitD;
                    int titleY = contentTop;
                    int cardY = contentTop + 64;
                    int available = bottomLimit - 8 - cardY;
                    int trendCardH = Math.Max(180, (int)(available * 0.38));
                    int topCardH = available - trendCardH - 16;
                    int trendCardY = cardY + topCardH + 16;
                    Assert.True(topCardH >= 300 && trendCardH >= 180,
                        "V33 layout overflow: contentTop=" + contentTop + " bottomLimit=" + bottomLimit
                        + " cardY=" + cardY + " topCardH=" + topCardH + " trendCardH=" + trendCardH + ".");
                    int gaugeSize = topCardH - 190;
                    if (gaugeSize > 220) gaugeSize = 220;
                    if (gaugeSize < 120) gaugeSize = 120;
                    int gaugeX = 740;
                    int gaugeY = cardY + 64;
                    int gaugeNumY = gaugeY + gaugeSize + 10;
                    // Run 7 evidence: nominal 4px text gaps read back as
                    // overlaps (builder geometry shifts boxes by ~13px), so
                    // every Text/number_display pair below keeps >=20px gaps.
                    int gaugeUnitY = gaugeNumY + 72;
                    int tankH = Math.Min(240, topCardH - 160);
                    if (tankH < 140) tankH = 140;
                    int tankX = 430;
                    int tankY = cardY + 128;
                    int tankMidY = tankY + tankH / 2;
                    int pumpMidY = cardY + 114;
                    int trendObjX = 1272;
                    int trendObjY = trendCardY + 54;
                    int trendObjH = trendCardH - 68;
                    _output.WriteLine(
                        "V33 layout: content_top=" + contentTop + " bottom_limit=" + bottomLimit
                        + " titleY=" + titleY + " cardY=" + cardY + " topCardH=" + topCardH
                        + " trendCardY=" + trendCardY + " trendCardH=" + trendCardH
                        + " gauge=" + gaugeSize + "x" + gaugeSize + " tankH=" + tankH
                        + " trendObj=(x=" + trendObjX + ",y=" + trendObjY + ",w=600,h=" + trendObjH + ").");

                    // ---------- ONE atomic guided batch ----------
                    var ops = new List<object>
                    {
                        Op("kind", "set_page_properties",
                            "background_color", "#0F172A",
                            "title", "V3.3 Guided Full-Canvas SCADA",
                            "description", "V3.3 Live Hardening Done Gate"),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "process_card",
                            "x", 24, "y", cardY, "width", 640, "height", topCardH,
                            "properties", V33CardProps()),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "telemetry_card",
                            "x", 680, "y", cardY, "width", 1216, "height", topCardH,
                            "properties", V33CardProps()),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "trend_card",
                            "x", 24, "y", trendCardY, "width", 1872, "height", trendCardH,
                            "properties", V33CardProps()),
                        Op("kind", "arrange_objects", "an", "$process_card", "z_order", "back"),
                        Op("kind", "arrange_objects", "an", "$telemetry_card", "z_order", "back"),
                        Op("kind", "arrange_objects", "an", "$trend_card", "z_order", "back"),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "page_title",
                            "x", 24, "y", titleY, "width", 1200, "height", 48,
                            "text", "V3.3 Guided Full-Canvas SCADA",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 22,
                                "text_style", new List<object> { "bold" },
                                "text_color", "#38BDF8")),
                        // Process card: header, pump Symbol Set, pipe + arrow, tank.
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "pump_header",
                            "x", 48, "y", cardY + 14, "width", 420, "height", 28,
                            "text", "Pump P-101",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 13,
                                "text_style", new List<object> { "bold" },
                                "text_color", "#94A3B8")),
                        Op("kind", "place_pipe", "ref", "process_pipe",
                            "points", V32Points(190, pumpMidY, 300, pumpMidY, 300, tankMidY, tankX, tankMidY),
                            "properties", Args(
                                "line_width", 6,
                                "fill_color", "#06B6D4",
                                "effect_3d", Args("style", "raised", "depth", 2))),
                        Op("kind", "place_polygon", "ref", "flow_arrow", "closed", true,
                            "points", V32Points(366, tankMidY - 20, 420, tankMidY, 366, tankMidY + 20),
                            "properties", Args("fill_color", "#38BDF8")),
                        Op("kind", "place_symbol_set", "ref", "pump_set",
                            "x", 90, "y", cardY + 66,
                            "mode", "on_off",
                            "expressions", new List<object> { V33PumpTag },
                            "symbols", new List<object>
                            {
                                Args("state_index", 0, "library_name", greyLibrary, "symbol_name", "left_grey"),
                                Args("state_index", 1, "library_name", greenLibrary, "symbol_name", "left_green")
                            },
                            "properties", Args("scale_x", 1.5, "scale_y", 1.5)),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "pump_label",
                            "x", 48, "y", cardY + 178, "width", 280, "height", 24,
                            "text", "Pump P-101",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "tank_label",
                            "x", 400, "y", cardY + 96, "width", 220, "height", 24,
                            "text", "Tank 101",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "tank_vessel",
                            "x", tankX, "y", tankY, "width", 150, "height", tankH,
                            "properties", Args(
                                "fill_color", "#06B6D4",
                                "fill_level", Args(
                                    "expression", V33LevelTag, "range_enabled", true,
                                    "range_min", 0.0, "range_max", 100.0,
                                    "offset_min", 0, "offset_max", 100,
                                    "direction", "up", "background_color", "#0F172A"))),
                        Op("kind", "place_primitive", "primitive_type", "number_display", "ref", "kpi_level",
                            "x", 48, "y", cardY + topCardH - 104, "width", 280, "height", 52,
                            "properties", Args(
                                "display_value", V33LevelTag,
                                "display_format", "###.#",
                                "font", "Segoe UI", "font_size", 20,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "kpi_level_label",
                            "x", 48, "y", cardY + topCardH - 36, "width", 280, "height", 24,
                            "text", "Level %",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        // Telemetry card: header, segmented arc gauge, KPIs,
                        // state text, flat dark buttons, legend.
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "tele_header",
                            "x", 704, "y", cardY + 14, "width", 500, "height", 28,
                            "text", "Live Telemetry",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 13,
                                "text_style", new List<object> { "bold" },
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "ellipse", "ref", "gauge_green",
                            "x", gaugeX, "y", gaugeY, "width", gaugeSize, "height", gaugeSize,
                            "properties", Args("ellipse_style", "arc", "start_angle", 270, "end_angle", 20,
                                "line_width", 10, "line_color", "#22C55E", "filled", false)),
                        Op("kind", "place_primitive", "primitive_type", "ellipse", "ref", "gauge_amber",
                            "x", gaugeX, "y", gaugeY, "width", gaugeSize, "height", gaugeSize,
                            "properties", Args("ellipse_style", "arc", "start_angle", 20, "end_angle", 60,
                                "line_width", 10, "line_color", "#F59E0B", "filled", false)),
                        Op("kind", "place_primitive", "primitive_type", "ellipse", "ref", "gauge_red",
                            "x", gaugeX, "y", gaugeY, "width", gaugeSize, "height", gaugeSize,
                            "properties", Args("ellipse_style", "arc", "start_angle", 60, "end_angle", 90,
                                "line_width", 10, "line_color", "#EF4444", "filled", false)),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "gauge_label",
                            "x", gaugeX, "y", gaugeY + 20, "width", gaugeSize, "height", 22,
                            "text", "LEVEL",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "number_display", "ref", "gauge_num",
                            "x", gaugeX, "y", gaugeNumY, "width", gaugeSize, "height", 52,
                            "properties", Args(
                                "display_value", V33LevelTag,
                                "display_format", "###.#",
                                "font", "Segoe UI", "font_size", 24,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "gauge_unit",
                            "x", gaugeX, "y", gaugeUnitY, "width", gaugeSize, "height", 24,
                            "text", "% level",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "pressure_label",
                            "x", 1020, "y", cardY + 56, "width", 320, "height", 24,
                            "text", "Pressure",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "number_display", "ref", "kpi_pressure",
                            "x", 1020, "y", cardY + 104, "width", 320, "height", 56,
                            "properties", Args(
                                "display_value", V33PressureTag,
                                "display_format", "###.#",
                                "font", "Segoe UI", "font_size", 20,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "state_text",
                            "x", 1020, "y", cardY + 180, "width", 320, "height", 40,
                            "text", "STOPPED",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 16,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC",
                                "display_states", Args(
                                    "mode", "on_off",
                                    "expressions", new List<object> { V33PumpTag },
                                    "states", new List<object>
                                    {
                                        Args("index", 0, "text", "STOPPED"),
                                        Args("index", 1, "text", "RUNNING")
                                    }))),
                        // Flat dark-theme buttons (guide recipe): SquareV3
                        // #334155 fill / #475569 border / corner_radius 6 +
                        // touch Cicode call + centered #F8FAFC bold Text at
                        // AttributeX (label x = button centre 1180).
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "btn_on",
                            "x", 1020, "y", cardY + 240, "width", 320, "height", 56,
                            "properties", Args(
                                "fill_color", "#334155", "line_color", "#475569",
                                "corner_radius", 6, "line_width", 1, "filled", true,
                                "touch", Args("down", Args("expression", "V33PumpSet()", "log_message", "V33 pump set")))),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "btn_on_label",
                            "x", 1180, "y", cardY + 254, "width", 200, "height", 28,
                            "text", "PUMP ON",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 14,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "btn_off",
                            "x", 1020, "y", cardY + 310, "width", 320, "height", 56,
                            "properties", Args(
                                "fill_color", "#334155", "line_color", "#475569",
                                "corner_radius", 6, "line_width", 1, "filled", true,
                                "touch", Args("down", Args("expression", "V33PumpStop()", "log_message", "V33 pump stop")))),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "btn_off_label",
                            "x", 1180, "y", cardY + 324, "width", 200, "height", 28,
                            "text", "PUMP OFF",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 14,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "legend_level_rect",
                            "x", 1400, "y", cardY + 64, "width", 36, "height", 24,
                            "properties", Args("fill_color", "#06B6D4", "line_width", 1)),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "legend_level_label",
                            "x", 1448, "y", cardY + 64, "width", 220, "height", 24,
                            "text", "Level",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "legend_pressure_rect",
                            "x", 1400, "y", cardY + 104, "width", 36, "height", 24,
                            "properties", Args("fill_color", "#F59E0B", "line_width", 1)),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "legend_pressure_label",
                            "x", 1448, "y", cardY + 104, "width", 220, "height", 24,
                            "text", "Pressure",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_color", "#94A3B8")),
                        // Trend card: KPIs left, live Trend Object right
                        // (samples*pps = 60*10 = 600px, right edge anchored).
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "trend_header",
                            "x", 48, "y", trendCardY + 14, "width", 760, "height", 28,
                            "text", "Live Trends",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 13,
                                "text_style", new List<object> { "bold" },
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "number_display", "ref", "trend_kpi_level",
                            "x", 48, "y", trendCardY + 68, "width", 300, "height", 52,
                            "properties", Args(
                                "display_value", V33LevelTag,
                                "display_format", "###.#",
                                "font", "Segoe UI", "font_size", 20,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "trend_kpi_level_label",
                            "x", 48, "y", trendCardY + 140, "width", 300, "height", 24,
                            "text", "Level %",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "number_display", "ref", "trend_kpi_pressure",
                            "x", 384, "y", trendCardY + 68, "width", 300, "height", 52,
                            "properties", Args(
                                "display_value", V33PressureTag,
                                "display_format", "###.#",
                                "font", "Segoe UI", "font_size", 20,
                                "text_style", new List<object> { "bold" },
                                "text_align", "center",
                                "text_color", "#F8FAFC")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "trend_kpi_pressure_label",
                            "x", 384, "y", trendCardY + 140, "width", 300, "height", 24,
                            "text", "Pressure bar",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_align", "center",
                                "text_color", "#94A3B8")),
                        Op("kind", "place_primitive", "primitive_type", "text", "ref", "trend_note",
                            "x", 48, "y", trendCardY + 184, "width", 900, "height", 24,
                            "text", "Pens Tr_V33_Level / Tr_V33_Pressure",
                            "properties", Args(
                                "font", "Segoe UI", "font_size", 11,
                                "text_color", "#94A3B8")),
                        Op("kind", "place_trend", "ref", "live_trend",
                            "x", trendObjX, "y", trendObjY, "width", 600, "height", trendObjH,
                            "samples", 60, "pixels_per_sample", 10,
                            "pens", new List<object>
                            {
                                Args("expression", V33LevelTrend, "color", "#06B6D4"),
                                Args("expression", V33PressureTrend, "color", "#F59E0B")
                            })
                    };
                    _output.WriteLine("V33 guided batch: " + ops.Count + " ops (set_page_properties + 3 full-canvas cards + arrange + title + process P&ID + telemetry gauge/KPIs/flat buttons/legend + trend card KPIs + place_trend 60x10 TREND.DBF pens).");
                    JObject designEnv = V33Call(client, "mutate_graphics_page", Args(
                        "project_name", V33Project, "page_name", V33Page, "operations", ops),
                        "mutate_graphics_page(guided batch)");
                    JObject designData = V33RequireData(designEnv, "mutate_graphics_page(guided batch)");
                    string designEnvText = designEnv.ToString(Formatting.None);
                    Assert.True(designEnvText.IndexOf("Trend pen", StringComparison.Ordinal) < 0
                        && designEnvText.IndexOf("trend.pens", StringComparison.Ordinal) < 0,
                        "Guided batch must carry ZERO trend pen warnings (pens are TREND.DBF names). Envelope: "
                        + (designEnvText.Length > 2000 ? designEnvText.Substring(0, 2000) : designEnvText));
                    _output.WriteLine("V33 guided batch trend-pen warnings: ZERO (asserted absent from envelope).");
                    JArray applied = V31Arr(designData, "applied");
                    Assert.True(applied != null && applied.Count == ops.Count,
                        "Guided batch must report " + ops.Count + " applied rows (got " + (applied == null ? 0 : applied.Count) + ").");
                    JObject refs = designData["refs"] as JObject;
                    Assert.True(refs != null, "mutate response must carry a 'refs' map. Data: " + designData.ToString(Formatting.None));
                    var refAns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (string refName in new[]
                    {
                        "process_card", "telemetry_card", "trend_card", "page_title", "pump_header",
                        "process_pipe", "flow_arrow", "pump_set", "tank_vessel", "kpi_level",
                        "tele_header", "gauge_green", "gauge_amber", "gauge_red", "gauge_num",
                        "kpi_pressure", "state_text", "btn_on", "btn_on_label", "btn_off", "btn_off_label",
                        "live_trend"
                    })
                    {
                        JToken refToken = refs[refName];
                        int refAn = refToken != null ? Convert.ToInt32(refToken, CultureInfo.InvariantCulture) : -1;
                        refAns[refName] = refAn;
                        Assert.True(refAn > 0, "refs map must resolve '$" + refName + "' (got " + (refToken == null ? "(absent)" : refToken.ToString(Formatting.None)) + "). Refs: " + refs.ToString(Formatting.None) + ".");
                    }

                    _output.WriteLine("V33 guided batch refs: [" + string.Join(", ", refAns.Select(kv => kv.Key + "=" + kv.Value).ToArray()) + "].");
                    _output.WriteLine("V33 guided batch applied=" + applied.Count + " ops OK (single atomic batch).");

                    // ---------- Variable-Tag pen warning scratch proof ----------
                    var tempWarnOps = new List<object>
                    {
                        Op("kind", "place_trend", "ref", "temp_varpen_trend",
                            "x", 48, "y", trendCardY + trendCardH - 64, "width", 200, "height", 50,
                            "samples", 20, "pixels_per_sample", 10,
                            "pens", new List<object> { Args("expression", V33LevelTag, "color", "#06B6D4") })
                    };
                    JObject warnEnv = V33Call(client, "mutate_graphics_page", Args(
                        "project_name", V33Project, "page_name", V33Page, "operations", tempWarnOps),
                        "mutate_graphics_page(temp Variable-Tag pen)");
                    JObject warnData = V33RequireData(warnEnv, "mutate_graphics_page(temp Variable-Tag pen)");
                    string warnText = warnEnv.ToString(Formatting.None);
                    Assert.True(warnText.IndexOf("did you mean Trend Tag 'Tr_V33_Level'", StringComparison.Ordinal) >= 0,
                        "Variable-Tag pen must warn with the EXPR-matched suggestion \"did you mean Trend Tag 'Tr_V33_Level'\". Envelope: "
                        + (warnText.Length > 2000 ? warnText.Substring(0, 2000) : warnText));
                    _output.WriteLine("V33 variable-tag pen warning PROVED: \"did you mean Trend Tag 'Tr_V33_Level'\" present in mutate envelope.");
                    JObject warnRefs = warnData["refs"] as JObject;
                    Assert.True(warnRefs != null && warnRefs["temp_varpen_trend"] != null,
                        "Temp trend refs missing. Data: " + warnData.ToString(Formatting.None));
                    int tempTrendAn = Convert.ToInt32(warnRefs["temp_varpen_trend"], CultureInfo.InvariantCulture);
                    var deleteOps = new List<object>
                    {
                        Op("kind", "delete_objects", "ans", new List<object> { tempTrendAn })
                    };
                    V33RequireData(V33Call(client, "mutate_graphics_page", Args(
                        "project_name", V33Project, "page_name", V33Page, "operations", deleteOps),
                        "mutate_graphics_page(delete temp trend)"), "mutate_graphics_page(delete temp trend)");
                    _output.WriteLine("V33 temp Variable-Tag trend AN=" + tempTrendAn + " deleted (warning scratch check leaves no page residue).");

                    // ---------- inspect + layout_diagnostics ----------
                    JObject inspData = V33RequireData(V33Call(client, "inspect_graphics_page", Args(
                        "project_name", V33Project, "page_name", V33Page), "inspect_graphics_page(guided)"),
                        "inspect_graphics_page(guided)");
                    JArray pageObjects = V31Arr(inspData, "objects");
                    Assert.True(pageObjects != null && pageObjects.Count > 0, "Guided inspect must return objects.");
                    JObject appearance = V31Obj(inspData, "page_appearance");
                    Assert.True(appearance != null, "inspect must return page_appearance. Keys: " + string.Join(",", inspData.Properties().Select(p => p.Name).ToArray()) + ".");
                    Assert.True(string.Equals(V31Str(appearance, "background_color"), "#0F172A", StringComparison.OrdinalIgnoreCase),
                        "page_appearance.background_color must be #0F172A, got '" + (V31Str(appearance, "background_color") ?? "(absent)") + "'. Full: " + appearance.ToString(Formatting.None) + ".");
                    Assert.Equal("V3.3 Guided Full-Canvas SCADA", V31Str(appearance, "title"));
                    string templateAfter = V31Str(appearance, "template");
                    Assert.False(string.IsNullOrWhiteSpace(templateAfter), "Linked Template must survive set_page_properties. Appearance: " + appearance.ToString(Formatting.None) + ".");
                    if (!string.IsNullOrWhiteSpace(templateBefore))
                    {
                        Assert.Equal(templateBefore, templateAfter);
                    }

                    _output.WriteLine(
                        "V33 inspect page_appearance: background=#0F172A title round-trip, template before='"
                        + (templateBefore ?? "(absent)") + "' after='" + templateAfter + "' (merge-safe).");

                    JObject diag = V31Obj(inspData, "layout_diagnostics");
                    Assert.True(diag != null, "inspect must emit layout_diagnostics by default. Data keys: " + string.Join(",", inspData.Properties().Select(p => p.Name).ToArray()) + ".");
                    _output.WriteLine("V33 layout_diagnostics=" + diag.ToString(Formatting.None) + ".");
                    Assert.Equal(1920, V31Int(diag, "canvas_width"));
                    Assert.Equal(1080, V31Int(diag, "canvas_height"));
                    double coverage = V31Num(diag, "canvas_coverage_pct");
                    Assert.True(coverage >= 80.0,
                        "canvas_coverage_pct must be >= 80.0 (full 1920x1080 fill, zero dead zone); got "
                        + coverage.ToString("0.0", CultureInfo.InvariantCulture) + ". Diagnostics: " + diag.ToString(Formatting.None));
                    JArray outOfBounds = V31Arr(diag, "out_of_bounds");
                    JArray clipped = V31Arr(diag, "clipped_objects");
                    JArray textOverlaps = V31Arr(diag, "text_overlaps");
                    Assert.True(outOfBounds != null && outOfBounds.Count == 0,
                        "out_of_bounds must be empty. Diagnostics: " + diag.ToString(Formatting.None));
                    Assert.True(clipped != null && clipped.Count == 0,
                        "clipped_objects must be empty. Diagnostics: " + diag.ToString(Formatting.None));
                    Assert.True(textOverlaps != null && textOverlaps.Count == 0 && V31Int(diag, "text_overlap_count") == 0,
                        "text_overlaps must be empty with text_overlap_count==0. Diagnostics: " + diag.ToString(Formatting.None));
                    _output.WriteLine(
                        "V33 layout_diagnostics verdict: canvas=1920x1080 coverage="
                        + coverage.ToString("0.0", CultureInfo.InvariantCulture)
                        + "% out_of_bounds=0 clipped=0 text_overlaps=0 (all asserted).");

                    // Spot round-trips for the guided elements.
                    JObject trendObj = V31ByAn(pageObjects, refAns["live_trend"]);
                    Assert.True(trendObj != null, "live_trend AN missing from inspect.");
                    int trendPageX = V31Int(trendObj, "x");
                    int trendPageY = V31Int(trendObj, "y");
                    int trendPageW = V31Int(trendObj, "width");
                    int trendPageH = V31Int(trendObj, "height");
                    JObject trendBlock = V31Obj(trendObj, "trend");
                    Assert.True(trendBlock != null, "Trend object must carry trend block; got " + trendObj.ToString(Formatting.None));
                    Assert.Equal(60, V31Int(trendBlock, "samples"));
                    Assert.Equal(10, V31Int(trendBlock, "pixels_per_sample"));
                    JArray pens = V31Arr(trendBlock, "pens");
                    Assert.True(pens != null && pens.Count >= 2, "Trend must round-trip at least 2 pens; got " + (pens == null ? "(null)" : pens.ToString(Formatting.None)) + ".");
                    JObject pen0 = pens[0] as JObject;
                    JObject pen1 = pens[1] as JObject;
                    Assert.True(pen0 != null && string.Equals(V31Str(pen0, "expression"), V33LevelTrend, StringComparison.OrdinalIgnoreCase),
                        "Trend pen0 must be Tr_V33_Level; got " + (pen0 == null ? "(null)" : pen0.ToString(Formatting.None)) + ".");
                    V31AssertColor(pen0["color"], "#06B6D4", "trend pen0.color");
                    Assert.True(pen1 != null && string.Equals(V31Str(pen1, "expression"), V33PressureTrend, StringComparison.OrdinalIgnoreCase),
                        "Trend pen1 must be Tr_V33_Pressure; got " + (pen1 == null ? "(null)" : pen1.ToString(Formatting.None)) + ".");
                    V31AssertColor(pen1["color"], "#F59E0B", "trend pen1.color");
                    _output.WriteLine(
                        "V33 inspect live_trend: rect=(" + trendPageX + "," + trendPageY + "," + trendPageW + "x" + trendPageH
                        + ") samples=60 pps=10 pens [Tr_V33_Level #06B6D4, Tr_V33_Pressure #F59E0B] round-trip OK.");

                    JObject pumpSetObj = V31ByAn(pageObjects, refAns["pump_set"]);
                    Assert.True(pumpSetObj != null, "pump_set AN missing from inspect.");
                    JObject ssBlock = V31Obj(pumpSetObj, "symbol_set");
                    Assert.True(ssBlock != null, "pump_set must carry symbol_set block; got " + pumpSetObj.ToString(Formatting.None));
                    Assert.Equal("on_off", V31Str(ssBlock, "mode"));
                    _output.WriteLine("V33 inspect pump_set: mode=on_off scaled extent " + V31Int(pumpSetObj, "width") + "x" + V31Int(pumpSetObj, "height") + " round-trip OK.");

                    JObject tankObj = V31ByAn(pageObjects, refAns["tank_vessel"]);
                    Assert.True(tankObj != null, "tank_vessel AN missing from inspect.");
                    JObject fillLevel = V31Obj(tankObj, "fill_level");
                    Assert.True(fillLevel != null, "Tank must carry fill_level block; got " + tankObj.ToString(Formatting.None));
                    Assert.Equal(V33LevelTag, V31Str(fillLevel, "expression"));
                    _output.WriteLine("V33 inspect tank_vessel: fill_level V33_Level round-trip OK.");

                    JObject gaugeGreen = V31ByAn(pageObjects, refAns["gauge_green"]);
                    Assert.True(gaugeGreen != null, "gauge_green AN missing from inspect.");
                    _output.WriteLine("V33 inspect gauge_green: " + gaugeGreen.ToString(Formatting.None) + ".");

                    JObject btnOnObj = V31ByAn(pageObjects, refAns["btn_on"]);
                    Assert.True(btnOnObj != null, "btn_on AN missing from inspect.");
                    Assert.Equal(6, V31Int(btnOnObj, "corner_radius"));
                    Assert.True(string.Equals(V31Str(btnOnObj, "fill_color_hex"), "#334155", StringComparison.OrdinalIgnoreCase),
                        "Flat button fill_color_hex must be #334155, got '" + (V31Str(btnOnObj, "fill_color_hex") ?? "(absent)") + "'. Object: " + btnOnObj.ToString(Formatting.None));
                    Assert.True(string.Equals(V31Str(btnOnObj, "line_color_hex"), "#475569", StringComparison.OrdinalIgnoreCase),
                        "Flat button line_color_hex must be #475569, got '" + (V31Str(btnOnObj, "line_color_hex") ?? "(absent)") + "'. Object: " + btnOnObj.ToString(Formatting.None));
                    JObject btnTouch = V31Obj(btnOnObj, "touch");
                    _output.WriteLine(
                        "V33 inspect btn_on (flat button): corner_radius=6 fill=#334155 line=#475569 round-trip OK. touch="
                        + (btnTouch == null ? "(absent)" : btnTouch.ToString(Formatting.None)) + ".");

                    JObject kpiObj = V31ByAn(pageObjects, refAns["kpi_level"]);
                    Assert.True(kpiObj != null, "kpi_level AN missing from inspect.");
                    Assert.Equal("###.#", V31Str(kpiObj, "display_format"));
                    Assert.Equal("Segoe UI", V31Str(kpiObj, "text_font"));
                    _output.WriteLine("V33 inspect kpi_level: Segoe UI ###.# centered round-trip OK.");

                    // ---------- Pack + compile (clean) ----------
                    _fixture.CloseLaunchedSessionForPack();
                    JObject packData = V33RequireData(V33Call(client, "pack_project", Args(
                        "project_name", V33Project), "pack_project"), "pack_project");
                    _output.WriteLine("V33 pack_project: removed_records=" + V31Int(packData, "removed_records") + ".");

                    _fixture.RelaunchStudioFirstSession();
                    // ---------- Uncropped full-canvas preview ----------
                    _output.WriteLine("V33 thumbnail probe short1920: " + StaV33ThumbnailProbe((short)1920, "short1920"));
                    _output.WriteLine("V33 thumbnail probe int1920: " + StaV33ThumbnailProbe((int)1920, "int1920"));
                    _output.WriteLine("V33 thumbnail probe short512: " + StaV33ThumbnailProbe((short)512, "short512"));
                    _output.WriteLine("V33 thumbnail probe dirty512: " + StaV33ThumbnailProbe((short)512, "dirty512"));
                    _output.WriteLine("V33 thumbnail probe dirty1920: " + StaV33ThumbnailProbe((short)1920, "dirty1920"));

                    byte[] previewImage = null;
                    JObject previewEnv = null;
                    for (int previewAttempt = 1; previewAttempt <= 3; previewAttempt++)
                    {
                        previewEnv = client.CallTool("preview_graphics_page", Args(
                            "project_name", V33Project, "page_name", V33Page, "mode", "full"), out previewImage);
                        _output.WriteLine(
                            "V33 preview_graphics_page(mode=full) attempt " + previewAttempt + ": ok=" + V31IsOk(previewEnv)
                            + (V31IsOk(previewEnv) ? string.Empty : " verbatim=" + V31ErrText(previewEnv))
                            + (previewImage != null ? ", image_bytes=" + previewImage.Length : ", image_bytes=(null)") + ".");
                        if (V31IsOk(previewEnv)) break;
                        // Stale-RCW after relaunch (dead pre-pack Builder):
                        // the bridge resets by design; retry rebinds.
                        if (V31ErrText(previewEnv).IndexOf("800706BA", StringComparison.OrdinalIgnoreCase) >= 0 && previewAttempt < 3)
                        {
                            Thread.Sleep(3000);
                            continue;
                        }

                        break;
                    }
                    foreach (string stderrLine in client.StderrTail().Split('\n'))
                    {
                        if (stderrLine.IndexOf("clipboard_full lane failed", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _output.WriteLine("V33 server stderr: " + stderrLine.Trim());
                        }
                    }

                    if (previewImage != null && previewImage.Length > 24 && previewImage[0] == (byte)0x89)
                    {
                        V31SavePng(previewImage, "v33-builder-preview-fallback.png");
                    }

                    JObject previewData = V33RequireData(previewEnv, "preview_graphics_page(mode=full)");
                    _output.WriteLine("V33 preview data=" + previewData.ToString(Formatting.None) + ".");
                    Assert.Equal("clipboard_full", V31Str(previewData, "capture_source"));
                    Assert.Equal("image/png", V31Str(previewData, "mime_type"));
                    Assert.Equal(1920, V31Int(previewData, "capture_width"));
                    Assert.Equal(1080, V31Int(previewData, "capture_height"));
                    Assert.Equal(1920, V31Int(previewData, "page_width"));
                    Assert.Equal(1080, V31Int(previewData, "page_height"));
                    Assert.True(previewData["cropped"] != null && previewData["cropped"].Type == JTokenType.Boolean && !(bool)previewData["cropped"],
                        "cropped must be false for the uncropped full-canvas lane. Data: " + previewData.ToString(Formatting.None));
                    Assert.NotNull(previewImage);
                    Assert.True(previewImage.Length > 24 && previewImage[0] == (byte)0x89, "Preview image must be PNG bytes.");
                    int previewW, previewH;
                    V31PngDims(previewImage, out previewW, out previewH);
                    Assert.Equal(1920, previewW);
                    Assert.Equal(1080, previewH);
                    V31SavePng(previewImage, "v33-builder-preview.png");
                    int bottomRightNonBg = V33CountNonBackground(previewImage, 1600, 900, 1920, 1080);
                    int rightNonBg = V33CountNonBackground(previewImage, 1600, 0, 1920, 1080);
                    _output.WriteLine(
                        "V33 preview pixel proof: non-background px bottom-right(1600<x,900<y)=" + bottomRightNonBg
                        + " right(1600<x)=" + rightNonBg + " (both must be > 1000; bottom/right cards uncropped).");
                    Assert.True(bottomRightNonBg > 1000,
                        "Bottom/right preview region must contain rendered cards (non-background px=" + bottomRightNonBg + ").");
                    Assert.True(rightNonBg > 1000,
                        "Right preview region must contain rendered cards (non-background px=" + rightNonBg + ").");

                    JObject compileEnv = null;
                    for (int compileAttempt = 1; compileAttempt <= 3; compileAttempt++)
                    {
                        compileEnv = V33Call(client, "compile_project", Args(
                            "project_name", V33Project, "pack_first", false),
                            "compile_project(clean) attempt " + compileAttempt);
                        if (V31IsOk(compileEnv)) break;
                        string errText = V31ErrText(compileEnv);
                        if (errText.IndexOf("800706BA", StringComparison.OrdinalIgnoreCase) >= 0 && compileAttempt < 3)
                        {
                            _output.WriteLine(
                                "V33 compile attempt " + compileAttempt + " hit stale-RCW 0x800706BA; retrying on relaunched Builder.");
                            Thread.Sleep(3000);
                            continue;
                        }

                        break;
                    }

                    JObject compileData = V33RequireData(compileEnv, "compile_project(clean)");
                    JArray diagnostics = V31Arr(compileData, "diagnostics");
                    string diagText = diagnostics == null ? "(none)" : diagnostics.ToString(Formatting.None);
                    _output.WriteLine(
                        "V33 compile: success=" + V31Bool(compileData, "success")
                        + ", diagnostics=" + (diagnostics == null ? 0 : diagnostics.Count)
                        + ", verbatim=" + (diagText.Length > 1500 ? diagText.Substring(0, 1500) + "...(truncated)" : diagText) + ".");
                    Assert.True(V31Bool(compileData, "success"), "compile_project must succeed. Diagnostics: " + diagText);
                    Assert.True(diagText.IndexOf("F4019", StringComparison.OrdinalIgnoreCase) < 0,
                        "Compile must not surface F4019 (unindexed pg table). Diagnostics: " + diagText);
                    if (diagnostics != null)
                    {
                        foreach (JToken token in diagnostics)
                        {
                            var d = token as JObject;
                            string severity = d == null ? null : V31Str(d, "severity");
                            Assert.False(
                                string.Equals(severity, "ERROR", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(severity, "FATAL", StringComparison.OrdinalIgnoreCase),
                                "Compile diagnostic must not be ERROR/FATAL: " + (d == null ? token.ToString(Formatting.None) : d.ToString(Formatting.None)));
                        }
                    }

                    _output.WriteLine("V33 compile verdict: success=true, 0 ERROR/FATAL, 0 F4019 (asserted).");

                    // ---------- configure_computer_setup (temp ini) ----------
                    _fixture.CloseLaunchedSessionForPack();
                    string iniPath = _fixture.TempIniPathValue;
                    _output.WriteLine("V33 temp ini: " + iniPath);
                    Assert.True(!string.IsNullOrEmpty(iniPath) && File.Exists(iniPath),
                        "Temp sibling Config\\citect.ini must exist for configure_computer_setup.");
                    string iniTextBeforeCfg = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    _output.WriteLine(
                        "V33 temp ini contains stale [Page]Startup=OldStalePage before configure: "
                        + iniTextBeforeCfg.Contains("Startup=OldStalePage") + ".");
                    string iniHashDryBefore = FileSha256(iniPath);
                    JObject dryData = V33RequireData(V33Call(client, "configure_computer_setup", Args(
                        "project_name", V33Project, "dry_run", true), "configure_computer_setup(dry_run)"),
                        "configure_computer_setup(dry_run)");
                    _output.WriteLine(
                        "V33 configure(dry_run): startup_page_from_param='" + V31Str(dryData, "startup_page_from_param")
                        + "', change_count=" + V31Int(dryData, "change_count") + ", changes="
                        + (V31Arr(dryData, "changes") == null ? "(null)" : V31Arr(dryData, "changes").ToString(Formatting.None)) + ".");
                    Assert.Equal(V33Page, V31Str(dryData, "startup_page_from_param"));
                    Assert.Equal(iniHashDryBefore, FileSha256(iniPath));
                    _output.WriteLine("V33 configure dry_run left temp ini bytes UNCHANGED (sha256 identical).");

                    JObject liveCfg = V33RequireData(V33Call(client, "configure_computer_setup", Args(
                        "project_name", V33Project, "dry_run", false), "configure_computer_setup(live)"),
                        "configure_computer_setup(live)");
                    _output.WriteLine(
                        "V33 configure(live): operation_id='" + V31Str(liveCfg, "operation_id")
                        + "', change_count=" + V31Int(liveCfg, "change_count") + ".");
                    Assert.False(string.IsNullOrWhiteSpace(V31Str(liveCfg, "operation_id")));
                    string iniTextAfterCfg = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    _output.WriteLine(
                        "V33 live ini verdict: stale Startup present after=" + iniTextAfterCfg.Contains("Startup=OldStalePage") + ".");
                    if (iniTextBeforeCfg.Contains("Startup=OldStalePage"))
                    {
                        Assert.DoesNotContain("Startup=OldStalePage", iniTextAfterCfg);
                    }

                    Assert.Equal(masterHashBefore, FileSha256(realMasterPath));
                    Assert.Equal(iniHashBefore, FileSha256(realIniPath));
                    _output.WriteLine("V33 real-file hygiene mid-gate: MASTER.DBF + citect.ini byte-identical so far.");

                    // ---------- Live Runtime with oscillating trend ----------
                    sim.StartOscillation();
                    _output.WriteLine("V33 simulator oscillation STARTED (Level=50+35*sin(2pi*t/12s), Pressure=50+35*cos(2pi*t/12s), SAMPLEPER=1s).");
                    List<int> runtimeBefore = _fixture.SnapshotRuntimePids();
                    _output.WriteLine("V33 runtime pids before: [" + string.Join(", ", runtimeBefore.Select(p => p.ToString()).ToArray()) + "].");
                    JObject startEnv = V33Call(client, "runtime_start", Args("project_name", V33Project), "runtime_start");
                    _output.WriteLine(
                        "V33 runtime_start: ok=" + V31IsOk(startEnv)
                        + (V31IsOk(startEnv)
                            ? ", data=" + (startEnv["data"] == null ? "(null)" : startEnv["data"].ToString(Formatting.None))
                            : ", verbatim=" + V31ErrText(startEnv) + "."));

                    bool modalDone = false;
                    byte[] shot1 = null;
                    byte[] shot2 = null;
                    var distinctLevels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        // Phase 1: poll CtAPI live + accumulate trend samples.
                        string lastDesc = "(none yet)";
                        DateTime? firstGoodUtc = null;
                        bool phase1 = false;
                        DateTime deadline1 = DateTime.UtcNow.AddSeconds(240);
                        while (DateTime.UtcNow < deadline1 && !phase1)
                        {
                            List<int> ownedNow = _fixture.SnapshotRuntimePids()
                                .Where(p => !runtimeBefore.Contains(p)).ToList();
                            if (ownedNow.Count > 0 && !modalDone)
                            {
                                modalDone = _fixture.DismissRuntimeDemoModeModal(ownedNow);
                                if (modalDone) _output.WriteLine("V33 demo-mode modal dismissed on OWNED Runtime pid(s): [" + string.Join(", ", ownedNow.Select(p => p.ToString()).ToArray()) + "].");
                            }

                            Dictionary<string, string> values = V33TryReadTags(client);
                            string desc = V33TagDesc(values);
                            if (!string.Equals(desc, lastDesc, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V33 Runtime poll: " + desc + ".");
                                lastDesc = desc;
                            }

                            if (values != null && values.ContainsKey(V33PumpTag) && values.ContainsKey(V33LevelTag) && values.ContainsKey(V33PressureTag))
                            {
                                if (firstGoodUtc == null) firstGoodUtc = DateTime.UtcNow;
                                string lv = values[V33LevelTag];
                                if (!string.IsNullOrWhiteSpace(lv)) distinctLevels.Add(lv.Trim());
                                double elapsed = DateTime.UtcNow.Subtract(firstGoodUtc.Value).TotalSeconds;
                                if (elapsed >= 18.0 && distinctLevels.Count >= 5) phase1 = true;
                            }

                            if (!phase1) Thread.Sleep(2000);
                        }

                        Assert.True(phase1,
                            "Runtime never served live oscillating tags for >=18s with >=5 distinct Level values within 240s. Last: "
                            + lastDesc + ". DistinctLevels=" + distinctLevels.Count
                            + ". Simulator requests=" + sim.RequestCount + ". Server stderr tail: " + client.StderrTail());
                        _output.WriteLine(
                            "V33 State1 SERVED: live oscillating CtAPI reads (distinct Level values="
                            + distinctLevels.Count + ": [" + string.Join(", ", distinctLevels.OrderBy(v => v).ToArray()) + "]) after >=18s of Trend sampling.");

                        shot1 = V33CaptureScreenshot(client, "State1");
                        int w1, h1;
                        V31PngDims(shot1, out w1, out h1);
                        Assert.True(w1 > 200 && h1 > 110, "Screenshot1 dims must exceed modal size (got " + w1 + "x" + h1 + ").");
                        V31SavePng(shot1, "v33-runtime-state1.png");

                        // Trend-curve pixel proof inside the scaled Trend rect.
                        int rx0 = (int)Math.Round(trendPageX * w1 / 1920.0);
                        int ry0 = (int)Math.Round(trendPageY * h1 / 1080.0);
                        int rx1 = (int)Math.Round((trendPageX + trendPageW) * w1 / 1920.0);
                        int ry1 = (int)Math.Round((trendPageY + trendPageH) * h1 / 1080.0);
                        int penLevel1 = V33CountExactColor(shot1, rx0, ry0, rx1, ry1, 0x06, 0xB6, 0xD4);
                        int penPress1 = V33CountExactColor(shot1, rx0, ry0, rx1, ry1, 0xF5, 0x9E, 0x0B);
                        _output.WriteLine(
                            "V33 State1 trend pixels (scaled rect x=" + rx0 + ".." + rx1 + " y=" + ry0 + ".." + ry1
                            + " of " + w1 + "x" + h1 + "): #06B6D4=" + penLevel1 + "px #F59E0B=" + penPress1 + "px.");
                        Assert.True(penLevel1 > 20,
                            "State1 must show a VISIBLE plotted Tr_V33_Level curve (#06B6D4 px=" + penLevel1 + " <= 20).");
                        Assert.True(penPress1 > 20,
                            "State1 must show a VISIBLE plotted Tr_V33_Pressure curve (#F59E0B px=" + penPress1 + " <= 20).");

                        // Phase 2: pump ON + more wave samples, then State2.
                        sim.SetPumpOn(true);
                        DateTime flipUtc = DateTime.UtcNow;
                        _output.WriteLine("V33 simulator pump flipped ON; polling for RUNNING + >=8s further trend sampling...");
                        string lastDesc2 = "(none yet)";
                        bool phase2 = false;
                        DateTime deadline2 = DateTime.UtcNow.AddSeconds(180);
                        while (DateTime.UtcNow < deadline2 && !phase2)
                        {
                            Dictionary<string, string> values2 = V33TryReadTags(client);
                            string desc2 = V33TagDesc(values2);
                            if (!string.Equals(desc2, lastDesc2, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V33 Runtime poll2: " + desc2 + ".");
                                lastDesc2 = desc2;
                            }

                            if (values2 != null && values2.ContainsKey(V33LevelTag))
                            {
                                string lv2 = values2[V33LevelTag];
                                if (!string.IsNullOrWhiteSpace(lv2)) distinctLevels.Add(lv2.Trim());
                            }

                            double sinceFlip = DateTime.UtcNow.Subtract(flipUtc).TotalSeconds;
                            if (V31TagEquals(values2, V33PumpTag, 1) && sinceFlip >= 8.0) phase2 = true;
                            if (!phase2) Thread.Sleep(2000);
                        }

                        Assert.True(phase2,
                            "Runtime never served V33_PumpRun=1 with >=8s post-flip sampling within 180s. Last: " + lastDesc2 + ".");
                        _output.WriteLine("V33 State2 SERVED: V33_PumpRun=1 via live Modbus TCP; distinct Level values total=" + distinctLevels.Count + ".");

                        shot2 = V33CaptureScreenshot(client, "State2");
                        int w2, h2;
                        V31PngDims(shot2, out w2, out h2);
                        Assert.True(w2 > 200 && h2 > 110, "Screenshot2 dims must exceed modal size (got " + w2 + "x" + h2 + ").");
                        V31SavePng(shot2, "v33-runtime-state2.png");

                        int penLevel2 = V33CountExactColor(shot2, rx0, ry0, rx1, ry1, 0x06, 0xB6, 0xD4);
                        int penPress2 = V33CountExactColor(shot2, rx0, ry0, rx1, ry1, 0xF5, 0x9E, 0x0B);
                        _output.WriteLine(
                            "V33 State2 trend pixels (same scaled rect): #06B6D4=" + penLevel2 + "px #F59E0B=" + penPress2 + "px.");
                        Assert.True(penLevel2 > 20,
                            "State2 must show a VISIBLE plotted Tr_V33_Level curve (#06B6D4 px=" + penLevel2 + " <= 20).");
                        Assert.True(penPress2 > 20,
                            "State2 must show a VISIBLE plotted Tr_V33_Pressure curve (#F59E0B px=" + penPress2 + " <= 20).");
                        Assert.True(distinctLevels.Count >= 6,
                            "Oscillating simulator must produce many distinct Level values (got " + distinctLevels.Count + ").");

                        int changedPixels, totalPixels;
                        V31PixelDiff(shot1, shot2, "V33 State1 vs State2", out changedPixels, out totalPixels);
                        double pct = totalPixels > 0 ? 100.0 * changedPixels / totalPixels : 0;
                        Assert.True(changedPixels > 500,
                            "Runtime screenshots must differ (wave + pump flip). Changed=" + changedPixels
                            + " px (" + pct.ToString("0.00", CultureInfo.InvariantCulture) + "%).");
                        _output.WriteLine(
                            "V33 RUNTIME_TREND_PROVED: State1 vs State2 differ by " + changedPixels + " pixels ("
                            + pct.ToString("0.00", CultureInfo.InvariantCulture) + "%); trend pen pixels State1 [#06B6D4="
                            + penLevel1 + ", #F59E0B=" + penPress1 + "] State2 [#06B6D4=" + penLevel2
                            + ", #F59E0B=" + penPress2 + "] — visible live plotted curves at Runtime.");
                    }
                    finally
                    {
                        try
                        {
                            JObject stopEnv = V33Call(client, "runtime_stop", Args("project_name", V33Project), "runtime_stop");
                            _output.WriteLine("V33 runtime_stop verdict: ok=" + V31IsOk(stopEnv)
                                + (V31IsOk(stopEnv) ? string.Empty : " verbatim=" + V31ErrText(stopEnv)) + ".");
                        }
                        catch (Exception ex)
                        {
                            _output.WriteLine("V33 runtime_stop threw (teardown backstop follows): " + ex.GetType().Name + ": " + ex.Message);
                        }

                        _fixture.TeardownRuntimeProcesses(runtimeBefore);
                        List<int> runtimeAfter = _fixture.SnapshotRuntimePids();
                        _output.WriteLine(
                            "V33 runtime pids after teardown: [" + string.Join(", ", runtimeAfter.Select(p => p.ToString()).ToArray())
                            + "] (before-set preserved verbatim).");
                        Assert.True(new HashSet<int>(runtimeAfter).SetEquals(runtimeBefore),
                            "Runtime teardown must leave exactly the before-set (foreign pids untouched, owned pids gone).");
                    }
                }

                _output.WriteLine("V33 simulator total Modbus requests served: " + sim.RequestCount + ".");
            }

            // Hygiene: real files byte-identical; owned Citect processes gone.
            string masterHashAfter = FileSha256(realMasterPath);
            string iniHashAfter = FileSha256(realIniPath);
            _output.WriteLine("V33 real MASTER.DBF sha256(after)=" + masterHashAfter + " (unchanged=" + (masterHashAfter == masterHashBefore) + ").");
            _output.WriteLine("V33 real citect.ini sha256(after)=" + iniHashAfter + " (unchanged=" + (iniHashAfter == iniHashBefore) + ").");
            Assert.Equal(masterHashBefore, masterHashAfter);
            Assert.Equal(iniHashBefore, iniHashAfter);

            List<string> citectAfter = V32SnapshotCitectPids();
            _output.WriteLine("V33 Citect processes after: [" + string.Join(", ", citectAfter.ToArray()) + "] (before: [" + string.Join(", ", citectBefore.ToArray()) + "]).");
            Assert.True(new HashSet<string>(citectAfter, StringComparer.OrdinalIgnoreCase).SetEquals(citectBefore),
                "Citect process after-set must equal the before-set (owned Builder/Studio/Runtime all closed; foreign pre-existing processes preserved verbatim, never killed).");

            if (pumpSimNameBefore != null)
            {
                using (Process pumpSim = Process.GetProcessById(pumpSimPid))
                {
                    Assert.Equal(pumpSimNameBefore, pumpSim.ProcessName);
                    Assert.Equal(pumpSimStartBefore, pumpSim.StartTime);
                }

                _output.WriteLine("V33 pump simulator pid 9904 untouched (same process name + start time).");
            }

            _output.WriteLine("V33 gate complete: initialize/tools/resources/prompts, set_as_startup create, guided 1920x1080 batch, layout_diagnostics clean, uncropped preview, 0-error compile, configure, live oscillating Runtime trend curves — all proved.");
        }

        // --------------------------------------------------------------
        // Ticket #67: V3.4 operator-grade HMI done gate (OperatorDemoV34).
        // Mirrors Live_V33 harness (isolated temp --user-root + temp
        // citect.ini, ephemeral Modbus sim) and the gold-standard
        // examples/operator-hmi-v34 driver layout op-for-op: clean
        // standard.blank 1920x1080 canvas, isa101_dark tokens only,
        // 72px header / 56px footer, PolyLineV2 runs, MovementHorizontal
        // pointer, fit_width trend on TREND.DBF pens, safe START/STOP
        // with privilege "2" + Cicode interlock, UnitOverview <->
        // UnitControl. Proves LayoutDiagnostics v2 fully clean, compile
        // 0 errors, and a live two-state Runtime proof (quiet -> run +
        // P1 alarm) with pointer/trend/banner/tank pixel proofs.
        // --------------------------------------------------------------

        private const string V34Project = "OperatorDemoV34";
        private const string V34Page = "UnitOverview";
        private const string V34Page2 = "UnitControl";
        private const string V34Cluster = "Cluster1";
        private const string V34Computer = "OperatorServer";
        private const string V34Board = "OperatorBoard";
        private const string V34PortName = "OperatorPort";
        private const string V34IoDevice = "OperatorPLC";
        private const string V34Equipment = "Plant.Area02";
        private const string V34PumpTag = "V34_PumpRun";
        private const string V34AlarmTag = "V34_Alarm";
        private const string V34CmdTag = "V34_PumpCmd";
        private const string V34LevelTag = "V34_Level";
        private const string V34PressureTag = "V34_Pressure";
        private const string V34SetpointTag = "V34_Setpoint";
        private const string V34LevelTrend = "Tr_V34_Level";
        private const string V34PressureTrend = "Tr_V34_Pressure";
        private const string V34Title = "Area 02 - Condensate & Feedwater Unit";
        private const string V34Title2 = "Unit Control - Pump P-101 Faceplate";
        private const int V34BarX = 992;
        private const int V34BarTravel = 536;

        private JObject V34Call(LiveStdioClient client, string tool, Dictionary<string, object> args, string step)
        {
            byte[] image;
            JObject envelope = client.CallTool(tool, args, out image);
            _output.WriteLine(
                "V34 " + step + " (" + tool + "): ok=" + V31IsOk(envelope)
                + (V31IsOk(envelope) ? string.Empty : " verbatim=" + V31ErrText(envelope))
                + (image != null ? ", image_bytes=" + image.Length : string.Empty) + ".");
            return envelope;
        }

        private JObject V34RequireData(JObject envelope, string step)
        {
            Assert.True(V31IsOk(envelope), "V34 step '" + step + "' FAILED verbatim: " + V31ErrText(envelope) + ".");
            JObject data = envelope["data"] as JObject;
            Assert.NotNull(data);
            return data;
        }

        private Dictionary<string, string> V34TryReadTags(LiveStdioClient client)
        {
            byte[] image;
            JObject envelope = client.CallTool("runtime_read_tags", Args(
                "project_name", V34Project,
                "tag_names", new List<object> { V34PumpTag, V34AlarmTag, V34CmdTag, V34LevelTag, V34PressureTag, V34SetpointTag }), out image);
            if (!V31IsOk(envelope)) return null;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            JArray tags = V31Arr(V31Obj(envelope, "data"), "tags");
            if (tags == null) return values;
            foreach (JToken token in tags)
            {
                var entry = token as JObject;
                if (entry == null || !V31Bool(entry, "ok")) continue;
                string name = V31Str(entry, "name");
                JToken valueToken = entry["value"];
                string value = valueToken == null || valueToken.Type == JTokenType.Null
                    ? null
                    : valueToken.Type == JTokenType.String ? (string)valueToken : valueToken.ToString(Formatting.None);
                if (name != null) values[name] = value;
            }

            return values;
        }

        private static string V34TagDesc(Dictionary<string, string> values)
        {
            if (values == null) return "(read_tags not ok yet)";
            Func<string, string> get = tag => values.ContainsKey(tag) ? values[tag] : "(absent)";
            return V34PumpTag + "=" + get(V34PumpTag) + " " + V34AlarmTag + "=" + get(V34AlarmTag)
                + " " + V34CmdTag + "=" + get(V34CmdTag) + " " + V34LevelTag + "=" + get(V34LevelTag)
                + " " + V34PressureTag + "=" + get(V34PressureTag) + " " + V34SetpointTag + "=" + get(V34SetpointTag);
        }

        private static bool V34TagNear(Dictionary<string, string> values, string tag, double expected, double tolerance)
        {
            if (values == null || !values.ContainsKey(tag) || values[tag] == null) return false;
            double actual;
            return double.TryParse(values[tag].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out actual)
                && Math.Abs(actual - expected) <= tolerance;
        }

        private byte[] V34CaptureScreenshot(LiveStdioClient client, string label)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            string lastError = "(none)";
            while (DateTime.UtcNow < deadline)
            {
                byte[] image;
                JObject shot = client.CallTool("runtime_capture_screenshot", Args(
                    "project_name", V34Project), out image);
                string lane = "project_name-filtered";
                if (!V31IsOk(shot) || image == null)
                {
                    lastError = V31ErrText(shot);
                    shot = client.CallTool("runtime_capture_screenshot", Args(), out image);
                    lane = "no-filter";
                    lastError = V31ErrText(shot);
                }

                if (V31IsOk(shot) && image != null && image.Length > 24 && image[0] == (byte)0x89)
                {
                    int w, h;
                    V31PngDims(image, out w, out h);
                    _output.WriteLine(
                        "V34 screenshot [" + label + "] (" + lane + " lane): dims=" + w + "x" + h
                        + ", bytes=" + image.Length + ".");
                    if (w > 200 && h > 110) return image;
                    lastError = "modal-sized capture " + w + "x" + h + "; retrying";
                }

                Thread.Sleep(3000);
            }

            Assert.Fail("V34 screenshot [" + label + "] never succeeded within 60s. Last verbatim: " + lastError);
            return null;
        }

        /// <summary>Centroid-x + count of near-#F8FAFC pixels in a rect
        /// (MovementHorizontal pointer proof, driver-proven lane).</summary>
        private static int V34NearWhiteCentroidX(byte[] png, int x0, int y0, int x1, int y1, out double centroidX)
        {
            int count = 0;
            long sumX = 0;
            centroidX = -1;
            using (var ms = new MemoryStream(png))
            using (var bmp = new Bitmap(ms))
            {
                int left = Math.Max(0, Math.Min(x0, bmp.Width - 1));
                int top = Math.Max(0, Math.Min(y0, bmp.Height - 1));
                int right = Math.Max(left + 1, Math.Min(x1, bmp.Width));
                int bottom = Math.Max(top + 1, Math.Min(y1, bmp.Height));
                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    int strideAbs = Math.Abs(data.Stride);
                    var pixels = new byte[strideAbs * bmp.Height];
                    Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
                    for (int y = top; y < bottom; y++)
                    {
                        int rowBase = data.Stride >= 0 ? y * strideAbs : (bmp.Height - 1 - y) * strideAbs;
                        for (int x = left; x < right; x++)
                        {
                            int o = rowBase + x * 4; // BGRA; #F8FAFC = R248 G250 B252
                            if (Math.Abs(pixels[o + 2] - 248) <= 14
                                && Math.Abs(pixels[o + 1] - 250) <= 14
                                && Math.Abs(pixels[o] - 252) <= 14)
                            {
                                count++;
                                sumX += x;
                            }
                        }
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }

            if (count > 0) centroidX = (double)sumX / count;
            return count;
        }

        // ---- V34 page-op builders (mirror examples/operator-hmi-v34) ----

        private static Dictionary<string, object> V34CardOp(string refName, int x, int y, int w, int h)
        {
            return Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", refName,
                "x", x, "y", y, "width", w, "height", h,
                "properties", Args("corner_radius", 8, "fill_color", "#1E293B",
                    "line_color", "#334155", "line_width", 1, "filled", true));
        }

        private static Dictionary<string, object> V34TextOp(
            string refName, int x, int y, int w, int h, string text, int size, string color,
            bool bold = false, string align = null, Dictionary<string, object> extra = null)
        {
            var props = Args("font", "Segoe UI", "font_size", size, "text_color", color);
            if (bold) props["text_style"] = new List<object> { "bold" };
            if (align != null) props["text_align"] = align;
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> kv in extra) props[kv.Key] = kv.Value;
            }

            return Op("kind", "place_primitive", "primitive_type", "text", "ref", refName,
                "x", x, "y", y, "width", w, "height", h, "text", text, "properties", props);
        }

        private static Dictionary<string, object> V34StatesExtra(string expr, string off, string on)
        {
            return Args("display_states", Args(
                "mode", "on_off", "expressions", new List<object> { expr },
                "states", new List<object>
                {
                    Args("index", 0, "text", off),
                    Args("index", 1, "text", on)
                }));
        }

        private static void V34NumOps(List<object> ops, string refName, int x, int y, int w, int h,
            string expr, int size, string unitRef, string unitText, int unitX)
        {
            ops.Add(Op("kind", "place_primitive", "primitive_type", "number_display", "ref", refName,
                "x", x, "y", y, "width", w, "height", h,
                "properties", Args(
                    "display_value", expr, "display_format", "###.#",
                    "font", "Segoe UI", "font_size", size,
                    "text_style", new List<object> { "bold" },
                    "text_align", "center", "text_color", "#F8FAFC")));
            if (unitRef != null)
            {
                ops.Add(V34TextOp(unitRef, unitX, y + 6, 64, 28, unitText, 16, "#94A3B8", bold: true));
            }
        }

        private static void V34FlatButton(List<object> ops, string prefix, int x, int y, int w, int h,
            string label, string fill, string line, string touchExpr, string accessName, string tooltip)
        {
            // NO access.disable block: live Runtime proof (showcase driver
            // run 5) renders the grayed disable style as hatched light-grey
            // Win32 boxes on the dark canvas. Privilege "2" metadata stays;
            // gating lives in the Cicode interlock + feedback readouts.
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", prefix + "_bg",
                "x", x, "y", y, "width", w, "height", h,
                "properties", Args(
                    "corner_radius", 8, "fill_color", fill, "line_color", line,
                    "line_width", 1, "filled", true,
                    "touch", Args("down", Args("expression", touchExpr, "log_message", accessName + ": " + label)),
                    "access", Args("name", accessName, "description", tooltip, "tooltip", tooltip, "privilege", "2"))));
            int labelSize = h >= 56 ? 16 : 12;
            ops.Add(V34TextOp(prefix + "_lbl", x, y + (h - 24) / 2, w, 24, label, labelSize, "#F8FAFC", bold: true, align: "center"));
        }

        private static void V34HeaderFooterOps(List<object> ops, string title, string activeTab)
        {
            ops.Add(V34CardOp("header_card", 24, 24, 1872, 72));
            ops.Add(Op("kind", "arrange_objects", "an", "$header_card", "z_order", "back"));
            ops.Add(V34TextOp("page_title", 48, 40, 640, 32, title, 20, "#F8FAFC", bold: true));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "alarm_banner",
                "x", 704, "y", 40, "width", 520, "height", 40,
                "properties", Args(
                    "corner_radius", 6, "fill_color", "#1E293B", "line_color", "#334155",
                    "line_width", 1, "filled", true,
                    "fill_color_animation", Args(
                        "mode", "on_off", "expressions", new List<object> { V34AlarmTag },
                        "states", new List<object>
                        {
                            Args("index", 0, "color", "#1E293B"),
                            Args("index", 1, "color", "#DC2626")
                        }))));
            ops.Add(V34TextOp("alarm_banner_text", 720, 48, 488, 24, "NO ACTIVE ALARMS", 13, "#F8FAFC",
                bold: true, align: "center",
                extra: V34StatesExtra(V34AlarmTag, "NO ACTIVE ALARMS", "P1 [!] HIGH HEADER PRESSURE - ACK")));
            ops.Add(V34TextOp("scan_text", 1240, 48, 144, 24, "SCAN 250 ms", 11, "#94A3B8", align: "right"));
            var tabs = new[]
            {
                new[] { "overview", "OVERVIEW", "1400", "136", V34Page },
                new[] { "unit", "UNIT CONTROL", "1552", "176", V34Page2 },
                new[] { "trends", "TRENDS", "1744", "128", V34Page2 }
            };
            foreach (string[] tab in tabs)
            {
                string key = tab[0];
                int tx = int.Parse(tab[2], CultureInfo.InvariantCulture);
                int tw = int.Parse(tab[3], CultureInfo.InvariantCulture);
                string fill = string.Equals(activeTab, key, StringComparison.Ordinal) ? "#263348" : "#334155";
                ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "nav_" + key + "_bg",
                    "x", tx, "y", 40, "width", tw, "height", 40,
                    "properties", Args(
                        "corner_radius", 6, "fill_color", fill, "line_color", "#334155",
                        "line_width", 1, "filled", true,
                        "touch", Args("down", Args("expression", "PageDisplay(\"" + tab[4] + "\")",
                            "log_message", "Go to " + tab[4])),
                        "access", Args("name", "Nav" + key.Substring(0, 1).ToUpperInvariant() + key.Substring(1),
                            "description", "Navigate to " + tab[4], "tooltip", "Open " + tab[4] + " page", "privilege", "1"))));
                ops.Add(V34TextOp("nav_" + key + "_lbl", tx, 48, tw, 24, tab[1], 12, "#F8FAFC", bold: true, align: "center"));
            }

            ops.Add(V34CardOp("footer_card", 24, 1000, 1872, 56));
            ops.Add(Op("kind", "arrange_objects", "an", "$footer_card", "z_order", "back"));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "comms_badge",
                "x", 48, "y", 1012, "width", 192, "height", 32,
                "properties", Args("corner_radius", 6, "fill_color", "#0F172A",
                    "line_color", "#334155", "line_width", 1, "filled", true)));
            ops.Add(V34TextOp("comms_text", 48, 1018, 192, 20, "COMMS: GOOD", 11, "#94A3B8", bold: true, align: "center"));
            ops.Add(V34TextOp("privilege_text", 264, 1018, 320, 20, "PRIVILEGE: L2 OPERATOR", 11, "#94A3B8"));
            ops.Add(V34TextOp("equip_summary", 600, 1018, 640, 20,
                "AREA 02 - P-101 FEEDWATER - TK-101 CONDENSATE", 11, "#94A3B8", align: "center"));
            ops.Add(V34TextOp("nav_hint", 1400, 1018, 472, 20, "UNIT CONTROL > for faceplate", 11, "#94A3B8", align: "right"));
        }

        private static List<object> V34OverviewOps(string pumpLibrary, string pumpSymbol)
        {
            var ops = new List<object>
            {
                Op("kind", "set_page_properties",
                    "background_color", "#0F172A", "width", 1920, "height", 1080,
                    "title", V34Title,
                    "description", "V3.4 operator-grade HMI - Area 02 Condensate & Feedwater (L1 Overview)")
            };
            V34HeaderFooterOps(ops, V34Title, "overview");

            // Process card.
            ops.Add(V34CardOp("process_card", 24, 112, 928, 544));
            ops.Add(Op("kind", "arrange_objects", "an", "$process_card", "z_order", "back"));
            ops.Add(V34TextOp("process_header", 48, 128, 560, 24,
                "CONDENSATE & FEEDWATER - PROCESS", 14, "#F8FAFC", bold: true));
            ops.Add(V34TextOp("pump_caption", 48, 160, 300, 20,
                "FEEDWATER PUMP P-101", 11, "#94A3B8", bold: true));
            ops.Add(V34TextOp("tank_caption", 560, 160, 320, 20,
                "CONDENSATE TANK TK-101", 11, "#94A3B8", bold: true, align: "center"));
            ops.Add(Op("kind", "place_polygon", "ref", "pipe_pump_tank", "closed", false,
                "points", V32Points(210, 280, 400, 280, 400, 380, 560, 380),
                "properties", Args("line_width", 4, "line_color", "#0E7490", "fill_color", "#0E7490", "filled", false)));
            ops.Add(Op("kind", "place_polygon", "ref", "flow_arrow", "closed", true,
                "points", V32Points(430, 268, 470, 280, 430, 292),
                "properties", Args("fill_color", "#0E7490", "line_color", "#0E7490", "line_width", 1)));
            ops.Add(Op("kind", "place_polygon", "ref", "pipe_tank_outlet", "closed", false,
                "points", V32Points(800, 448, 880, 448, 880, 560, 912, 560),
                "properties", Args("line_width", 4, "line_color", "#0E7490", "fill_color", "#0E7490", "filled", false)));
            ops.Add(Op("kind", "place_polygon", "ref", "outlet_arrow", "closed", true,
                "points", V32Points(896, 548, 920, 560, 896, 572),
                "properties", Args("fill_color", "#0E7490", "line_color", "#0E7490", "line_width", 1)));
            // Top-left anchor lands the pump top at y=216 with mid-height on the y=280 run.
            ops.Add(Op("kind", "place_symbol_set", "ref", "pump_set",
                "x", 96, "y", 216, "anchor", "top_left",
                "mode", "on_off", "expressions", new List<object> { V34PumpTag },
                "symbols", new List<object>
                {
                    Args("state_index", 0, "library_name", pumpLibrary, "symbol_name", pumpSymbol),
                    Args("state_index", 1, "library_name", pumpLibrary, "symbol_name", pumpSymbol)
                },
                "properties", Args("scale_x", 2.0, "scale_y", 2.0,
                    "fill_color", "#1E293B", "line_color", "#1E293B", "line_width", 1)));
            ops.Add(V34TextOp("flow_lbl", 256, 256, 120, 20, "FEEDWATER", 11, "#94A3B8", align: "center"));
            ops.Add(V34TextOp("to_header_lbl", 832, 580, 120, 20, "TO HEADER", 11, "#94A3B8", align: "center"));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "ellipse", "ref", "run_lamp",
                "x", 360, "y", 208, "width", 32, "height", 32,
                "properties", Args(
                    "fill_color", "#475569", "line_color", "#E2E8F0", "line_width", 2, "filled", true,
                    "fill_color_animation", Args(
                        "mode", "on_off", "expressions", new List<object> { V34PumpTag },
                        "states", new List<object>
                        {
                            Args("index", 0, "color", "#475569"),
                            Args("index", 1, "color", "#E2E8F0")
                        }))));
            ops.Add(V34TextOp("run_lamp_lbl", 400, 212, 80, 24, "RUN", 11, "#94A3B8", bold: true));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "tank_vessel",
                "x", 560, "y", 192, "width", 240, "height", 288,
                "properties", Args(
                    "corner_radius", 8, "fill_color", "#0E7490",
                    "line_color", "#475569", "line_width", 2, "filled", true,
                    "fill_level", Args(
                        "expression", V34LevelTag, "range_enabled", true,
                        "range_min", 0.0, "range_max", 100.0,
                        "offset_min", 0, "offset_max", 100,
                        "direction", "up", "background_color", "#1E293B"))));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "tile_level",
                "x", 48, "y", 512, "width", 264, "height", 112,
                "properties", Args("corner_radius", 8, "fill_color", "#0F172A",
                    "line_color", "#334155", "line_width", 1, "filled", true)));
            ops.Add(V34TextOp("tile_level_lbl", 64, 524, 232, 20, "TANK LEVEL", 11, "#94A3B8", align: "center"));
            V34NumOps(ops, "kpi_level", 64, 548, 168, 40, V34LevelTag, 20, "kpi_level_unit", "%", 240);
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "tile_pumpstate",
                "x", 328, "y", 512, "width", 216, "height", 112,
                "properties", Args("corner_radius", 8, "fill_color", "#0F172A",
                    "line_color", "#334155", "line_width", 1, "filled", true)));
            ops.Add(V34TextOp("tile_pumpstate_lbl", 344, 524, 184, 20, "PUMP STATE", 11, "#94A3B8", align: "center"));
            ops.Add(V34TextOp("pump_state_text", 344, 548, 184, 28, "STOPPED", 20, "#F8FAFC",
                bold: true, align: "center", extra: V34StatesExtra(V34PumpTag, "STOPPED", "RUNNING")));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "tile_pressure",
                "x", 560, "y", 512, "width", 264, "height", 112,
                "properties", Args("corner_radius", 8, "fill_color", "#0F172A",
                    "line_color", "#334155", "line_width", 1, "filled", true)));
            ops.Add(V34TextOp("tile_pressure_lbl", 576, 524, 232, 20, "HEADER PRESSURE", 11, "#94A3B8", align: "center"));
            V34NumOps(ops, "kpi_pressure", 576, 548, 168, 40, V34PressureTag, 20, "kpi_pressure_unit", "bar", 752);

            // Analog indicator card.
            ops.Add(V34CardOp("analog_card", 968, 112, 928, 256));
            ops.Add(Op("kind", "arrange_objects", "an", "$analog_card", "z_order", "back"));
            ops.Add(V34TextOp("analog_header", 992, 128, 560, 24,
                "HEADER PRESSURE - ANALOG INDICATOR", 14, "#F8FAFC", bold: true));
            ops.Add(V34TextOp("analog_sub", 992, 156, 520, 20,
                "PV / SP / DEVIATION - RANGE 0-100 bar", 11, "#94A3B8"));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "analog_track",
                "x", V34BarX, "y", 224, "width", 560, "height", 24,
                "properties", Args("corner_radius", 4, "fill_color", "#334155",
                    "line_color", "#334155", "line_width", 1, "filled", true)));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "analog_zone",
                "x", V34BarX, "y", 224, "width", 280, "height", 24,
                "properties", Args("corner_radius", 4, "fill_color", "#475569",
                    "line_color", "#475569", "line_width", 1, "filled", true)));
            int spTickX = V34BarX + 280 - 6;
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "sp_tick",
                "x", spTickX, "y", 212, "width", 12, "height", 48,
                "properties", Args("corner_radius", 2, "fill_color", "#F59E0B",
                    "line_color", "#F59E0B", "line_width", 1, "filled", true)));
            ops.Add(V34TextOp("sp_lbl", spTickX - 24, 184, 60, 20, "SP", 11, "#F59E0B", bold: true, align: "center"));
            ops.Add(V34TextOp("scale_min_lbl", V34BarX, 284, 64, 20, "0", 11, "#94A3B8"));
            ops.Add(V34TextOp("scale_max_lbl", 1488, 284, 64, 20, "100", 11, "#94A3B8", align: "right"));
            ops.Add(Op("kind", "place_polygon", "ref", "analog_pointer", "closed", true,
                "points", V32Points(V34BarX, 256, V34BarX + 24, 256, V34BarX + 12, 276),
                "properties", Args(
                    "fill_color", "#F8FAFC", "line_color", "#F8FAFC", "line_width", 2,
                    "movement", Args("horizontal", Args(
                        "expression", V34PressureTag, "range_enabled", true,
                        "range_min", 0.0, "range_max", 100.0,
                        "offset_min", 0, "offset_max", V34BarTravel)))));
            ops.Add(V34TextOp("pv_lbl", 1584, 156, 288, 20, "PV - HEADER PRESSURE", 11, "#94A3B8", bold: true));
            V34NumOps(ops, "pv_num", 1584, 180, 168, 40, V34PressureTag, 20, "pv_unit", "bar", 1760);
            ops.Add(V34TextOp("sp_num_lbl", 1584, 228, 288, 20, "SP - SETPOINT", 11, "#94A3B8", bold: true));
            V34NumOps(ops, "sp_num", 1584, 252, 168, 40, V34SetpointTag, 20, "sp_unit", "bar", 1760);
            ops.Add(V34TextOp("dev_lbl", 1584, 300, 288, 20, "DEVIATION (PV-SP)", 11, "#94A3B8", bold: true));
            V34NumOps(ops, "dev_num", 1584, 324, 168, 40, V34PressureTag + " - " + V34SetpointTag, 20, "dev_unit", "bar", 1760);

            // Safe controls card.
            ops.Add(V34CardOp("controls_card", 968, 384, 928, 272));
            ops.Add(Op("kind", "arrange_objects", "an", "$controls_card", "z_order", "back"));
            ops.Add(V34TextOp("controls_header", 992, 400, 480, 24,
                "PUMP P-101 - OPERATOR CONTROL", 14, "#F8FAFC", bold: true));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "permissive_bg",
                "x", 1400, "y", 400, "width", 472, "height", 40,
                "properties", Args("corner_radius", 6, "fill_color", "#0F172A",
                    "line_color", "#334155", "line_width", 1, "filled", true)));
            ops.Add(V34TextOp("permissive_text", 1416, 408, 440, 24, "PERMISSIVE: READY", 12, "#94A3B8",
                bold: true, align: "center",
                extra: V34StatesExtra(V34PumpTag, "PERMISSIVE: READY", "RUNNING - START INHIBITED")));
            V34FlatButton(ops, "btn_start", 992, 464, 344, 64, "START PUMP",
                "#2563EB", "#2563EB", "V34PumpStart()", "PumpStart",
                "START PUMP P-101 (confirm + interlock checked in Cicode)");
            V34FlatButton(ops, "btn_stop", 1352, 464, 344, 64, "STOP PUMP",
                "#334155", "#475569", "V34PumpStop()", "PumpStop", "STOP PUMP P-101");
            ops.Add(V34TextOp("cmd_lbl", 992, 544, 200, 20, "COMMANDED", 11, "#94A3B8", bold: true));
            ops.Add(V34TextOp("cmd_text", 992, 568, 200, 28, "STOPPED", 16, "#F8FAFC",
                bold: true, extra: V34StatesExtra(V34CmdTag, "STOPPED", "RUNNING")));
            ops.Add(V34TextOp("act_lbl", 1232, 544, 200, 20, "ACTUAL", 11, "#94A3B8", bold: true));
            ops.Add(V34TextOp("act_text", 1232, 568, 200, 28, "STOPPED", 16, "#F8FAFC",
                bold: true, extra: V34StatesExtra(V34PumpTag, "STOPPED", "RUNNING")));
            ops.Add(V34TextOp("lock_lbl", 1472, 544, 400, 20, "INTERLOCK", 11, "#94A3B8", bold: true));
            ops.Add(V34TextOp("lock_text", 1472, 568, 400, 28, "READY TO START", 16, "#F8FAFC",
                bold: true, extra: V34StatesExtra(V34PumpTag, "READY TO START", "RUNNING - START INHIBITED")));

            // Full-width trend card.
            ops.Add(V34CardOp("trend_card", 24, 672, 1872, 312));
            ops.Add(Op("kind", "arrange_objects", "an", "$trend_card", "z_order", "back"));
            ops.Add(V34TextOp("trend_header", 48, 688, 640, 24,
                "LIVE TRENDS - HEADER PRESSURE & TANK LEVEL", 14, "#F8FAFC", bold: true));
            ops.Add(V34TextOp("trend_timespan", 48, 716, 400, 20, "Last 2 min - 1s sample", 11, "#94A3B8"));
            ops.Add(V34TextOp("y100_lbl", 48, 744, 64, 20, "100", 11, "#94A3B8", align: "right"));
            ops.Add(V34TextOp("y50_lbl", 48, 840, 64, 20, "50", 11, "#94A3B8", align: "right"));
            ops.Add(V34TextOp("y0_lbl", 48, 940, 64, 20, "0", 11, "#94A3B8", align: "right"));
            ops.Add(Op("kind", "place_trend", "ref", "live_trend",
                "x", 128, "y", 744, "width", 1328, "height", 216,
                "fit_width", true, "samples", 120,
                "pens", new List<object>
                {
                    Args("expression", V34LevelTrend, "color", "#38BDF8"),
                    Args("expression", V34PressureTrend, "color", "#C084FC")
                }));
            ops.Add(Op("kind", "set_properties", "an", "$live_trend",
                "properties", Args("fill_color", "#0F172A", "line_color", "#334155", "line_width", 1)));
            ops.Add(V34TextOp("xaxis_lbl", 128, 960, 320, 20, "Last 2 min - 1s sample", 11, "#94A3B8"));
            ops.Add(V34TextOp("legend_header", 1504, 744, 320, 20, "PEN LEGEND", 11, "#94A3B8", bold: true));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "legend_level_swatch",
                "x", 1504, "y", 776, "width", 40, "height", 16,
                "properties", Args("fill_color", "#38BDF8", "line_color", "#38BDF8", "line_width", 1, "filled", true)));
            ops.Add(V34TextOp("legend_level_lbl", 1552, 772, 320, 20, "Tr_V34_Level - Tank Level %", 11, "#94A3B8"));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "legend_pressure_swatch",
                "x", 1504, "y", 808, "width", 40, "height", 16,
                "properties", Args("fill_color", "#C084FC", "line_color", "#C084FC", "line_width", 1, "filled", true)));
            ops.Add(V34TextOp("legend_pressure_lbl", 1552, 804, 320, 20, "Tr_V34_Pressure - Header Pressure", 11, "#94A3B8"));
            ops.Add(V34TextOp("trend_note", 1504, 848, 368, 20, "Sample 1s - Trend Server", 11, "#94A3B8"));
            ops.Add(V34TextOp("trend_scale_note", 1504, 876, 368, 20, "Scale 0-100 for both pens", 11, "#94A3B8"));
            return ops;
        }

        private static List<object> V34UnitOps(string pumpLibrary, string pumpSymbol)
        {
            var ops = new List<object>
            {
                Op("kind", "set_page_properties",
                    "background_color", "#0F172A", "width", 1920, "height", 1080,
                    "title", V34Title2,
                    "description", "V3.4 operator-grade HMI - Pump P-101 faceplate (L2/L3 Unit Control)")
            };
            V34HeaderFooterOps(ops, V34Title2, "unit");
            ops.Add(V34CardOp("faceplate_card", 512, 192, 896, 712));
            ops.Add(Op("kind", "arrange_objects", "an", "$faceplate_card", "z_order", "back"));
            ops.Add(V34TextOp("fp_title", 544, 216, 600, 28, "PUMP P-101 FACEPLATE", 16, "#F8FAFC", bold: true));
            ops.Add(V34TextOp("fp_cmd_lbl", 544, 256, 300, 20, "FEEDWATER PUMP P-101", 11, "#94A3B8", bold: true));
            ops.Add(Op("kind", "place_symbol_set", "ref", "fp_pump_set",
                "x", 544, "y", 296, "anchor", "top_left",
                "mode", "on_off", "expressions", new List<object> { V34PumpTag },
                "symbols", new List<object>
                {
                    Args("state_index", 0, "library_name", pumpLibrary, "symbol_name", pumpSymbol),
                    Args("state_index", 1, "library_name", pumpLibrary, "symbol_name", pumpSymbol)
                },
                "properties", Args("scale_x", 1.5, "scale_y", 1.5,
                    "fill_color", "#1E293B", "line_color", "#1E293B", "line_width", 1)));
            ops.Add(Op("kind", "place_primitive", "primitive_type", "ellipse", "ref", "fp_run_lamp",
                "x", 760, "y", 288, "width", 32, "height", 32,
                "properties", Args(
                    "fill_color", "#475569", "line_color", "#E2E8F0", "line_width", 2, "filled", true,
                    "fill_color_animation", Args(
                        "mode", "on_off", "expressions", new List<object> { V34PumpTag },
                        "states", new List<object>
                        {
                            Args("index", 0, "color", "#475569"),
                            Args("index", 1, "color", "#E2E8F0")
                        }))));
            ops.Add(V34TextOp("fp_run_lbl", 800, 292, 120, 24, "RUN", 11, "#94A3B8", bold: true));
            ops.Add(V34TextOp("fp_state_text", 544, 408, 300, 28, "STOPPED", 16, "#F8FAFC",
                bold: true, extra: V34StatesExtra(V34PumpTag, "STOPPED", "RUNNING")));
            var tiles = new[]
            {
                new[] { "pv", "544", V34PressureTag, "PV - HEADER bar" },
                new[] { "sp", "824", V34SetpointTag, "SP - SETPOINT bar" },
                new[] { "dev", "1104", V34PressureTag + " - " + V34SetpointTag, "DEV (PV-SP) bar" }
            };
            foreach (string[] tile in tiles)
            {
                int tx = int.Parse(tile[1], CultureInfo.InvariantCulture);
                ops.Add(Op("kind", "place_primitive", "primitive_type", "rectangle", "ref", "fp_tile_" + tile[0],
                    "x", tx, "y", 448, "width", 264, "height", 104,
                    "properties", Args("corner_radius", 8, "fill_color", "#0F172A",
                        "line_color", "#334155", "line_width", 1, "filled", true)));
                ops.Add(V34TextOp("fp_" + tile[0] + "_lbl", tx + 16, 460, 232, 20, tile[3], 11, "#94A3B8", align: "center"));
                V34NumOps(ops, "fp_" + tile[0] + "_num", tx + 16, 484, 168, 40, tile[2], 20,
                    "fp_" + tile[0] + "_unit", "bar", tx + 192);
            }

            V34FlatButton(ops, "fp_btn_start", 536, 584, 416, 72, "START PUMP",
                "#2563EB", "#2563EB", "V34PumpStart()", "FpPumpStart",
                "START PUMP P-101 (confirm + interlock checked in Cicode)");
            V34FlatButton(ops, "fp_btn_stop", 968, 584, 416, 72, "STOP PUMP",
                "#334155", "#475569", "V34PumpStop()", "FpPumpStop", "STOP PUMP P-101");
            ops.Add(V34TextOp("fp_permissive_text", 544, 680, 832, 24, "PERMISSIVE: READY", 13, "#94A3B8",
                bold: true, align: "center",
                extra: V34StatesExtra(V34PumpTag, "PERMISSIVE: READY", "RUNNING - START INHIBITED")));
            ops.Add(V34TextOp("fp_cmd_lbl2", 544, 720, 200, 20, "COMMANDED", 11, "#94A3B8", bold: true));
            ops.Add(V34TextOp("fp_cmd_text", 544, 744, 200, 28, "STOPPED", 16, "#F8FAFC",
                bold: true, extra: V34StatesExtra(V34CmdTag, "STOPPED", "RUNNING")));
            ops.Add(V34TextOp("fp_act_lbl", 952, 720, 200, 20, "ACTUAL", 11, "#94A3B8", bold: true));
            ops.Add(V34TextOp("fp_act_text", 952, 744, 200, 28, "STOPPED", 16, "#F8FAFC",
                bold: true, extra: V34StatesExtra(V34PumpTag, "STOPPED", "RUNNING")));
            V34FlatButton(ops, "fp_btn_back", 544, 800, 832, 56, "BACK TO OVERVIEW",
                "#334155", "#475569", "PageDisplay(\"" + V34Page + "\")", "FpBackOverview",
                "Back to Area 02 overview");
            return ops;
        }

        /// <summary>inspect with the fresh-session Ex-colour artifact retry
        /// (showcase driver runs 4-5: in-session reads can return every Ex
        /// colour as #000000; a recycled session reads the saved page
        /// correctly). Genuine few-object entries are NOT retried.</summary>
        private JObject V34InspectOnce(LiveStdioClient client, string pageName, string step)
        {
            // Stale-RCW 0x800706BA is the documented post-relaunch lane
            // (V33 preview/compile retry pattern): the bridge resets by
            // design; retrying rebinds to the relaunched Builder.
            JObject envelope = null;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                envelope = V34Call(client, "inspect_graphics_page", Args(
                    "project_name", V34Project, "page_name", pageName),
                    step + " attempt " + attempt);
                if (V31IsOk(envelope)) break;
                if (V31ErrText(envelope).IndexOf("800706BA", StringComparison.OrdinalIgnoreCase) >= 0 && attempt < 3)
                {
                    Thread.Sleep(3000);
                    continue;
                }

                break;
            }

            return V34RequireData(envelope, step);
        }

        private JObject V34InspectPage(LiveStdioClient client, string pageName, string step)
        {
            JObject inspData = V34InspectOnce(client, pageName, step);
            JObject diag = V31Obj(inspData, "layout_diagnostics");
            JArray off = diag == null ? null : V31Arr(diag, "off_palette_colors");
            bool artifact = off != null && off.Count == 1
                && string.Equals(V31Str(off[0] as JObject, "hex"), "#000000", StringComparison.OrdinalIgnoreCase)
                && V31Arr(off[0] as JObject, "animation_numbers") != null
                && V31Arr(off[0] as JObject, "animation_numbers").Count > 20;
            if (artifact)
            {
                _output.WriteLine(
                    "V34 " + step + ": in-session Ex-colour artifact (#000000 on >20 ANs); "
                    + "recycling standalone Builder session and re-inspecting saved page.");
                _fixture.CloseLaunchedSessionForPack();
                Assert.True(_fixture.LaunchStandaloneBuilderOnlyAndPoll(),
                    "Standalone Builder relaunch for fresh inspect failed. Diagnostic: " + _fixture.PairedDiagnostic);
                inspData = V34InspectOnce(client, pageName, step + "(fresh)");
            }

            return inspData;
        }

        private static void V34AssertDiagnosticsClean(JObject inspData, string pageLabel, ITestOutputHelper output)
        {
            JObject diag = V31Obj(inspData, "layout_diagnostics");
            Assert.True(diag != null, pageLabel + " inspect must emit layout_diagnostics.");
            output.WriteLine("V34 layout_diagnostics[" + pageLabel + "]=" + diag.ToString(Formatting.None) + ".");
            Assert.Equal(1920, V31Int(diag, "canvas_width"));
            Assert.Equal(1080, V31Int(diag, "canvas_height"));
            Assert.Equal("isa101_dark", V31Str(diag, "active_theme"));
            foreach (string key in new[]
            {
                "object_overlaps", "text_overlaps", "out_of_bounds", "clipped_objects",
                "pipe_endpoints_unattached", "off_palette_colors", "contrast_issues"
            })
            {
                JArray arr = V31Arr(diag, key);
                Assert.True(arr != null && arr.Count == 0,
                    "layout_diagnostics." + key + " must be empty on " + pageLabel + ". Diagnostics: " + diag.ToString(Formatting.None));
            }

            Assert.Equal(0, V31Int(diag, "object_overlap_count"));
            Assert.Equal(0, V31Int(diag, "text_overlap_count"));
            double occupancy = V31Num(diag, "occupancy_coverage_pct");
            Assert.True(occupancy >= 15.0,
                "occupancy_coverage_pct must be >= 15 on " + pageLabel + " (got "
                + occupancy.ToString("0.0", CultureInfo.InvariantCulture) + ").");
        }

        private static Dictionary<string, int> V34ResolveRefs(JObject designData, List<object> ops, string pageLabel)
        {
            JObject refs = designData["refs"] as JObject;
            Assert.True(refs != null, pageLabel + " mutate response must carry a 'refs' map.");
            var refAns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (object opObj in ops)
            {
                var op = opObj as Dictionary<string, object>;
                object refValue;
                if (op == null || !op.TryGetValue("ref", out refValue) || refValue == null) continue;
                string refName = Convert.ToString(refValue);
                JToken refToken = refs[refName];
                int refAn = refToken != null ? Convert.ToInt32(refToken, CultureInfo.InvariantCulture) : -1;
                refAns[refName] = refAn;
                Assert.True(refAn > 0,
                    pageLabel + " refs map must resolve '$" + refName + "'. Refs: " + refs.ToString(Formatting.None) + ".");
            }

            return refAns;
        }

        [LiveFact]
        public void Live_V34_OperatorGradeHmiDoneGate()
        {
            LiveGuard.EnsureLive();

            var hostProbe = new CitectHostEnvironment();
            string realUserRoot = hostProbe.ResolveUserRootPath().Path;
            string realDataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string realMasterPath = Path.Combine(realUserRoot, "MASTER.DBF");
            string realIniPath = Path.Combine(realDataRoot, "Config", "citect.ini");
            string masterHashBefore = FileSha256(realMasterPath);
            string iniHashBefore = FileSha256(realIniPath);
            _output.WriteLine("V34 real MASTER.DBF sha256(before)=" + masterHashBefore + " (" + realMasterPath + ").");
            _output.WriteLine("V34 real citect.ini sha256(before)=" + iniHashBefore + " (" + realIniPath + ").");

            List<string> citectBefore = V32SnapshotCitectPids();
            _output.WriteLine("V34 Citect processes before: [" + string.Join(", ", citectBefore.ToArray()) + "].");
            int pumpSimPid = 9904;
            string pumpSimNameBefore = null;
            DateTime pumpSimStartBefore = DateTime.MinValue;
            try
            {
                using (Process pumpSim = Process.GetProcessById(pumpSimPid))
                {
                    pumpSimNameBefore = pumpSim.ProcessName;
                    pumpSimStartBefore = pumpSim.StartTime;
                }

                _output.WriteLine(
                    "V34 pump simulator before: pid=9904 name=" + pumpSimNameBefore
                    + " start=" + pumpSimStartBefore.ToString("o") + " (must remain untouched).");
            }
            catch (Exception ex)
            {
                _output.WriteLine("V34 pump simulator pid 9904 not present before: " + ex.GetType().Name + ": " + ex.Message);
            }

            using (var sim = new V31ModbusSimulator(false, 38, 42))
            {
                sim.SetV34State(false, false, false, 38, 42, 50);
                _output.WriteLine("V34 Modbus simulator listening 127.0.0.1:" + sim.Port + " (ephemeral).");
                Assert.True(sim.Port != 1504, "Ephemeral simulator port must never be the user's :1504 simulator.");
                Assert.False(sim.Port >= 55123 && sim.Port <= 55222,
                    "Ephemeral simulator port " + sim.Port + " falls in the Hyper-V excluded range 55123-55222 (ADR-0022 spike).");
                _fixture = new LiveFixture(_output, RegistryVariant.DesignDemoV32, V34Project);
                _fixture.V3StarterStyle = "situational_awareness";

                using (var client = LiveStdioClient.StartIsolated(_fixture.UserRootPath))
                {
                    client.CallTimeoutMs = 600000;
                    _output.WriteLine(
                        "V34 stdio server started isolated: --user-root " + _fixture.UserRootPath
                        + " (initialize handshake OK in StartIsolated).");

                    // ---------- Protocol, guides & prompts gate ----------
                    Assert.NotNull(client.InitializeResult);
                    JObject capabilities = client.InitializeResult["result"] != null
                        ? client.InitializeResult["result"]["capabilities"] as JObject : null;
                    Assert.True(capabilities != null && capabilities["tools"] != null
                        && capabilities["resources"] != null && capabilities["prompts"] != null,
                        "initialize capabilities must advertise tools/resources/prompts. Got: "
                        + (capabilities == null ? "(null)" : capabilities.ToString(Formatting.None)));

                    JArray tools = client.ListTools();
                    _output.WriteLine("V34 tools/list count=" + tools.Count + " (expected exactly 65).");
                    Assert.Equal(65, tools.Count);

                    JArray resources = client.ListResources();
                    var resourceUris = new List<string>();
                    foreach (JToken token in resources)
                    {
                        var r = token as JObject;
                        if (r != null && r["uri"] != null) resourceUris.Add((string)r["uri"]);
                    }

                    _output.WriteLine("V34 resources/list uris=[" + string.Join(", ", resourceUris.ToArray()) + "].");
                    Assert.Equal(7, resourceUris.Count);
                    string[] guideUris =
                    {
                        "citech://guides/hmi-design", "citech://guides/scada-bootstrap",
                        "citech://guides/hmi-layout-theme", "citech://guides/pid-graphics",
                        "citech://guides/instrumentation-trends-alarms", "citech://guides/visual-qa",
                        "citech://guides/theme.json"
                    };
                    foreach (string uri in guideUris)
                    {
                        Assert.Contains(uri, resourceUris);
                        string text = client.ReadResource(uri);
                        Assert.False(string.IsNullOrWhiteSpace(text), "resources/read '" + uri + "' must be non-empty.");
                        _output.WriteLine("V34 resources/read " + uri + ": chars=" + text.Length + ".");
                        if (uri.EndsWith("theme.json", StringComparison.OrdinalIgnoreCase))
                        {
                            Assert.Contains("isa101_dark", text);
                            Assert.Contains("#0F172A", text);
                            Assert.Contains("#DC2626", text);
                        }
                    }

                    JArray prompts = client.ListPrompts();
                    var promptNames = new List<string>();
                    foreach (JToken token in prompts)
                    {
                        var p = token as JObject;
                        if (p != null && p["name"] != null) promptNames.Add((string)p["name"]);
                    }

                    _output.WriteLine("V34 prompts/list names=[" + string.Join(", ", promptNames.ToArray()) + "] (expected 5).");
                    Assert.Equal(5, promptNames.Count);
                    foreach (string expected in new[] { "bootstrap_scada_project", "design_hmi_page", "layout_grid", "wire_pid_and_animations", "qa_graphics_page" })
                    {
                        Assert.Contains(expected, promptNames);
                    }

                    JObject layoutPrompt = client.GetPromptResult("layout_grid",
                        new Dictionary<string, string> { { "archetype", "overview" } });
                    string layoutText = (string)layoutPrompt["messages"][0]["content"]["text"];
                    Assert.False(string.IsNullOrWhiteSpace(layoutText), "prompts/get layout_grid must return message text.");
                    Assert.Contains("header_bar", layoutText);
                    Assert.Contains("footer_bar", layoutText);
                    Assert.Contains("1240", layoutText);
                    _output.WriteLine("V34 prompts/get layout_grid(overview): chars=" + layoutText.Length + " (header/footer/rects present).");

                    JObject facePrompt = client.GetPromptResult("layout_grid",
                        new Dictionary<string, string> { { "archetype", "faceplate" } });
                    string faceText = (string)facePrompt["messages"][0]["content"]["text"];
                    Assert.Contains("faceplate_card", faceText);
                    Assert.Contains("896", faceText);
                    _output.WriteLine("V34 prompts/get layout_grid(faceplate): chars=" + faceText.Length + " (faceplate_card 896x712 present).");

                    JObject qaPrompt = client.GetPromptResult("qa_graphics_page",
                        new Dictionary<string, string> { { "project_name", V34Project }, { "page_name", V34Page } });
                    string qaText = (string)qaPrompt["messages"][0]["content"]["text"];
                    Assert.Contains("layout_diagnostics", qaText);
                    Assert.Contains("20-point", qaText);
                    Assert.Contains(">= 16/20", qaText);
                    _output.WriteLine("V34 prompts/get qa_graphics_page: chars=" + qaText.Length + " (20-point rubric >=16/20 present).");

                    // ---------- Starter + project + topology + PLC + tags ----------
                    JObject stylesData = V34RequireData(V34Call(client, "list_starter_styles", Args(), "list_starter_styles"), "list_starter_styles");
                    JArray styleRows = V31Arr(stylesData, "styles");
                    Assert.True(styleRows != null && styleRows.Any(t =>
                        string.Equals(V31Str(t as JObject, "style"), "situational_awareness", StringComparison.OrdinalIgnoreCase)),
                        "situational_awareness starter style must be listed.");

                    JObject createData = V34RequireData(V34Call(client, "create_project", Args(
                        "project_name", V34Project, "starter_style", "situational_awareness"), "create_project(SA)"), "create_project(SA)");
                    Assert.Equal(_fixture.ProjectDirectoryPath, V31Str(createData, "directory"));

                    V34RequireData(V34Call(client, "provision_standalone_topology", Args(
                        "project_name", V34Project, "cluster_name", V34Cluster,
                        "computer_name", V34Computer, "dns_name", "localhost"), "provision_standalone_topology"),
                        "provision_standalone_topology");

                    V34RequireData(V34Call(client, "provision_io_device", Args(
                        "project_name", V34Project, "preset", "modbus_tcp",
                        "io_device_name", V34IoDevice, "computer_name", V34Computer,
                        "board_name", V34Board, "port_name", V34PortName,
                        "port_overrides", Args("OPTIONS", "-I127.0.0.1 -P" + sim.Port + " -T"),
                        "unit_overrides", Args("ADDR", "1")), "provision_io_device(modbus_tcp)"),
                        "provision_io_device(modbus_tcp)");
                    _output.WriteLine("V34 provision_io_device: MODNET/TCPIP -> 127.0.0.1:" + sim.Port + " unit 1 OK.");

                    V34RequireData(V34Call(client, "bulk_upsert_equipment", Args(
                        "project_name", V34Project,
                        "equipment", new List<object>
                        {
                            Args("name", "Plant", "cluster", V34Cluster),
                            Args("name", V34Equipment, "cluster", V34Cluster)
                        }), "bulk_upsert_equipment"), "bulk_upsert_equipment");

                    V34RequireData(V34Call(client, "bulk_upsert_variable_tags", Args(
                        "project_name", V34Project,
                        "tags", new List<object>
                        {
                            Args("name", V34PumpTag, "type", "DIGITAL", "io_device", V34IoDevice,
                                "address", "00001", "cluster", V34Cluster, "equipment", V34Equipment,
                                "item", "PumpRun", "comment", "V34 gate pump actual coil 00001"),
                            Args("name", V34AlarmTag, "type", "DIGITAL", "io_device", V34IoDevice,
                                "address", "00002", "cluster", V34Cluster, "equipment", V34Equipment,
                                "item", "HighHeaderAlarm", "comment", "V34 gate high header alarm coil 00002"),
                            Args("name", V34CmdTag, "type", "DIGITAL", "io_device", V34IoDevice,
                                "address", "00003", "cluster", V34Cluster, "equipment", V34Equipment,
                                "item", "PumpCmd", "comment", "V34 gate pump commanded coil 00003"),
                            Args("name", V34LevelTag, "type", "INT", "io_device", V34IoDevice,
                                "address", "40001", "cluster", V34Cluster, "equipment", V34Equipment,
                                "item", "TankLevel", "eng_units", "%",
                                "raw_zero", "0", "raw_full", "100", "eng_zero", "0", "eng_full", "100",
                                "comment", "V34 gate tank level register 40001"),
                            Args("name", V34PressureTag, "type", "INT", "io_device", V34IoDevice,
                                "address", "40002", "cluster", V34Cluster, "equipment", V34Equipment,
                                "item", "HeaderPressure", "eng_units", "bar",
                                "raw_zero", "0", "raw_full", "100", "eng_zero", "0", "eng_full", "100",
                                "comment", "V34 gate header pressure register 40002"),
                            Args("name", V34SetpointTag, "type", "INT", "io_device", V34IoDevice,
                                "address", "40003", "cluster", V34Cluster, "equipment", V34Equipment,
                                "item", "PressureSetpoint", "eng_units", "bar",
                                "raw_zero", "0", "raw_full", "100", "eng_zero", "0", "eng_full", "100",
                                "comment", "V34 gate pressure setpoint register 40003")
                        }), "bulk_upsert_variable_tags"), "bulk_upsert_variable_tags");
                    _output.WriteLine("V34 tags: pump/alarm/cmd DIGITAL 00001-3, level/pressure/setpoint INT 40001-3 OK.");

                    V34RequireData(V34Call(client, "upsert_alarm_categories", Args(
                        "project_name", V34Project,
                        "categories", new List<object> { Args("name", "75", "comment", "V34 gate process alarms") }),
                        "upsert_alarm_categories"), "upsert_alarm_categories");
                    V34RequireData(V34Call(client, "bulk_upsert_alarms", Args(
                        "project_name", V34Project,
                        "alarms", new List<object>
                        {
                            Args("name", "Alm_HighHeaderPressure", "type", "digital",
                                "display_name", "High Header Pressure", "cluster", V34Cluster, "category", "75",
                                "equipment", V34Equipment, "description", "High header pressure (V34_Alarm on)",
                                "var_a", V34AlarmTag, "comment", "V34 gate P1 alarm")
                        }), "bulk_upsert_alarms"), "bulk_upsert_alarms");

                    V34RequireData(V34Call(client, "bulk_upsert_trends", Args(
                        "project_name", V34Project,
                        "trends", new List<object>
                        {
                            Args("name", V34LevelTrend, "expr", V34LevelTag, "trig", "",
                                "sample_period", "00:00:01", "period", "24:00:00",
                                "format", "###.#", "eng_units", "%", "filename", "[data]:v34level",
                                "type", "TRN_PERIODIC", "cluster", V34Cluster,
                                "equipment", V34Equipment, "item", "TankLevel",
                                "comment", "V34 gate level trend tag", "eng_zero", 0, "eng_full", 100, "deadband", "0.1"),
                            Args("name", V34PressureTrend, "expr", V34PressureTag, "trig", "",
                                "sample_period", "00:00:01", "period", "24:00:00",
                                "format", "###.#", "eng_units", "bar", "filename", "[data]:v34pressure",
                                "type", "TRN_PERIODIC", "cluster", V34Cluster,
                                "equipment", V34Equipment, "item", "HeaderPressure",
                                "comment", "V34 gate pressure trend tag", "eng_zero", 0, "eng_full", 100, "deadband", "0.1")
                        }), "bulk_upsert_trends"), "bulk_upsert_trends");
                    _output.WriteLine("V34 trend tags: Tr_V34_Level / Tr_V34_Pressure (SAMPLEPER 1s) OK.");

                    string cicode =
                        "INT FUNCTION V34PumpStart()\r\n" +
                        "\tINT nResult;\r\n" +
                        "\tnResult = 0;\r\n" +
                        "\tIF " + V34LevelTag + " < 90 THEN\r\n" +
                        "\t\tIF " + V34PumpTag + " = 0 THEN\r\n" +
                        "\t\t\t" + V34CmdTag + " = 1;\r\n" +
                        "\t\t\t" + V34PumpTag + " = 1;\r\n" +
                        "\t\t\tnResult = 1;\r\n" +
                        "\t\tEND\r\n" +
                        "\tEND\r\n" +
                        "\tRETURN nResult;\r\n" +
                        "END\r\n" +
                        "\r\n" +
                        "INT FUNCTION V34PumpStop()\r\n" +
                        "\t" + V34CmdTag + " = 0;\r\n" +
                        "\t" + V34PumpTag + " = 0;\r\n" +
                        "\tRETURN 1;\r\n" +
                        "END\r\n";
                    V34RequireData(V34Call(client, "write_cicode_file", Args(
                        "project_name", V34Project, "filename", "OperatorPump.ci", "content", cicode), "write_cicode_file(OperatorPump.ci)"),
                        "write_cicode_file(OperatorPump.ci)");
                    _output.WriteLine("V34 write_cicode_file: OperatorPump.ci (interlocked V34PumpStart/V34PumpStop) OK.");

                    // ---------- Library discovery (standard.blank + grey pump) ----------
                    JObject templateData = V34RequireData(V34Call(client, "search_graphics_library", Args(
                        "project_name", V34Project, "query", "standard", "kind", "template", "limit", 500),
                        "search(kind=template,query=standard)"), "search(kind=template,query=standard)");
                    JArray templateEntries = V31Arr(templateData, "entries");
                    Assert.True(templateEntries != null && templateEntries.Any(e =>
                        string.Equals(V31Str(e as JObject, "library"), "STANDARD", StringComparison.OrdinalIgnoreCase)),
                        "STANDARD template library must be present in the catalog (standard.blank locked lane).");
                    string templateRef = "standard.blank";
                    _output.WriteLine(
                        "V34 template lane: STANDARD library present (total=" + V31Int(templateData, "total_count")
                        + "); using locked template_name 'standard.blank' (PageNew Include/Standard/blank).");

                    JObject pumpSearchData = V34RequireData(V34Call(client, "search_graphics_library", Args(
                        "project_name", V34Project, "query", "pump", "kind", "symbol", "limit", 500),
                        "search(query=pump,symbol)"), "search(query=pump)");
                    JArray pumpEntries = V31Arr(pumpSearchData, "entries");
                    string pumpLibrary = null;
                    string pumpSymbol = null;
                    if (pumpEntries != null)
                    {
                        foreach (JToken token in pumpEntries)
                        {
                            var e = token as JObject;
                            if (e != null
                                && string.Equals(V31Str(e, "name"), "left_grey", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(V31Str(e, "library"), "pumps_base_large", StringComparison.OrdinalIgnoreCase))
                            {
                                pumpLibrary = V31Str(e, "library");
                                pumpSymbol = V31Str(e, "name");
                            }
                        }
                    }

                    Assert.True(pumpLibrary != null && pumpSymbol != null,
                        "Grey pump symbol left_grey@pumps_base_large must exist in the catalog.");
                    _output.WriteLine("V34 pump symbol: '" + pumpSymbol + "@" + pumpLibrary + "' (both states; running via lamp/text).");

                    // ---------- Studio-first session, then standalone Builder ----------
                    bool accepted = _fixture.AttemptStudioVariant();
                    _output.WriteLine("V34 session attempt: accepted=" + accepted + " verified=" + _fixture.LastAttemptVerified + ".");
                    Assert.True(accepted && _fixture.LastAttemptVerified,
                        "Studio-first session did not verify ProjectSelected == '" + V34Project + "'. Outcome: " + _fixture.VariantOutcomeSummary);
                    Assert.True(_fixture.LaunchPairedBuilderAndPoll(),
                        "Paired Builder launch did not verify ProjectSelected == '" + V34Project + "'. Paired: " + _fixture.PairedDiagnostic);
                    _fixture.CloseLaunchedSessionForPack();
                    Assert.True(_fixture.LaunchStandaloneBuilderOnlyAndPoll(),
                        "Standalone temp-ini Builder launch did not verify ProjectSelected == '" + V34Project + "'. Diagnostic: " + _fixture.PairedDiagnostic);
                    int builderAfterClose = Process.GetProcessesByName("CtDraw32").Length;
                    int runtimeBeforeCreate = Process.GetProcessesByName("Citect32").Length;
                    _output.WriteLine(
                        "V34 standalone Builder lane: CtDraw32=" + builderAfterClose
                        + " Citect32=" + runtimeBeforeCreate + ".");
                    Assert.True(builderAfterClose >= 1, "Temp-ini Graphics Builder must be running standalone.");
                    Assert.Equal(0, runtimeBeforeCreate);

                    // ---------- create pages from standard.blank ----------
                    JObject createPageData = V34RequireData(V34Call(client, "create_graphics_page", Args(
                        "project_name", V34Project, "page_name", V34Page, "template_name", templateRef,
                        "set_as_startup", true), "create_graphics_page(UnitOverview,set_as_startup:true)"),
                        "create_graphics_page(UnitOverview,set_as_startup)");
                    JArray startupWritten = V31Arr(createPageData, "startup_parameters_written");
                    Assert.True(startupWritten != null && startupWritten.Count == 2,
                        "startup_parameters_written must carry BOTH keys. Data: " + createPageData.ToString(Formatting.None));
                    bool wrotePageStartup = startupWritten.Any(t =>
                    {
                        var w = t as JObject;
                        return w != null
                            && string.Equals(V31Str(w, "section"), "Page", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(w, "name"), "Startup", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(w, "value"), V34Page, StringComparison.OrdinalIgnoreCase);
                    });
                    bool wroteMmStartup = startupWritten.Any(t =>
                    {
                        var w = t as JObject;
                        return w != null
                            && string.Equals(V31Str(w, "section"), "MultiMonitors", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(w, "name"), "StartupPageScreen1", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(w, "value"), V34Page, StringComparison.OrdinalIgnoreCase);
                    });
                    Assert.True(wrotePageStartup && wroteMmStartup,
                        "Both startup keys must be written. Got: " + startupWritten.ToString(Formatting.None));
                    _output.WriteLine("V34 create_graphics_page(UnitOverview, standard.blank, set_as_startup): both keys written.");

                    V34RequireData(V34Call(client, "create_graphics_page", Args(
                        "project_name", V34Project, "page_name", V34Page2, "template_name", templateRef),
                        "create_graphics_page(UnitControl)"), "create_graphics_page(UnitControl)");
                    _output.WriteLine("V34 create_graphics_page(UnitControl, standard.blank) OK.");

                    // ---------- ONE atomic overview batch ----------
                    List<object> ops = V34OverviewOps(pumpLibrary, pumpSymbol);
                    JObject designEnv = V34Call(client, "mutate_graphics_page", Args(
                        "project_name", V34Project, "page_name", V34Page, "operations", ops),
                        "mutate_graphics_page(UnitOverview batch)");
                    JObject designData = V34RequireData(designEnv, "mutate_graphics_page(UnitOverview batch)");
                    string designEnvText = designEnv.ToString(Formatting.None);
                    Assert.True(designEnvText.IndexOf("Trend pen", StringComparison.Ordinal) < 0
                        && designEnvText.IndexOf("trend.pens", StringComparison.Ordinal) < 0,
                        "Overview batch must carry ZERO trend pen warnings. Envelope: "
                        + (designEnvText.Length > 2000 ? designEnvText.Substring(0, 2000) : designEnvText));
                    JArray applied = V31Arr(designData, "applied");
                    Assert.True(applied != null && applied.Count == ops.Count,
                        "Overview batch must report " + ops.Count + " applied rows (got "
                        + (applied == null ? 0 : applied.Count) + ").");
                    Dictionary<string, int> refAns = V34ResolveRefs(designData, ops, "UnitOverview");
                    foreach (string required in new[]
                    {
                        "header_card", "alarm_banner", "process_card", "pipe_pump_tank", "pump_set",
                        "tank_vessel", "analog_pointer", "btn_start_bg", "btn_stop_bg", "live_trend", "footer_card"
                    })
                    {
                        Assert.True(refAns.ContainsKey(required), "UnitOverview refs must include '" + required + "'.");
                    }

                    _output.WriteLine("V34 overview batch: applied=" + applied.Count + " ops, refs=" + refAns.Count + " resolved, trend-pen warnings ZERO.");

                    // ---------- Inspect + diagnostics (overview) ----------
                    JObject inspData = V34InspectPage(client, V34Page, "inspect_graphics_page(UnitOverview)");
                    JArray pageObjects = V31Arr(inspData, "objects");
                    Assert.True(pageObjects != null && pageObjects.Count > 0, "UnitOverview inspect must return objects.");
                    JObject appearance = V31Obj(inspData, "page_appearance");
                    Assert.True(appearance != null, "inspect must return page_appearance.");
                    Assert.True(string.Equals(V31Str(appearance, "background_color"), "#0F172A", StringComparison.OrdinalIgnoreCase),
                        "page_appearance.background_color must be #0F172A. Full: " + appearance.ToString(Formatting.None) + ".");
                    Assert.Equal(1920, V31Int(appearance, "width"));
                    Assert.Equal(1080, V31Int(appearance, "height"));
                    Assert.Equal(V34Title, V31Str(appearance, "title"));
                    Assert.Equal("blank", V31Str(appearance, "template"));
                    _output.WriteLine("V34 inspect UnitOverview appearance: 1920x1080 #0F172A template=blank (standard.blank lane).");
                    V34AssertDiagnosticsClean(inspData, V34Page, _output);

                    JObject trendObj = V31ByAn(pageObjects, refAns["live_trend"]);
                    Assert.True(trendObj != null, "live_trend AN missing from inspect.");
                    int trendPageX = V31Int(trendObj, "x");
                    int trendPageY = V31Int(trendObj, "y");
                    int trendPageW = V31Int(trendObj, "width");
                    int trendPageH = V31Int(trendObj, "height");
                    JObject trendBlock = V31Obj(trendObj, "trend");
                    Assert.True(trendBlock != null, "Trend object must carry trend block.");
                    Assert.Equal(120, V31Int(trendBlock, "samples"));
                    JArray pens = V31Arr(trendBlock, "pens");
                    Assert.True(pens != null && pens.Count >= 2, "Trend must round-trip at least 2 pens.");
                    JObject pen0 = pens[0] as JObject;
                    JObject pen1 = pens[1] as JObject;
                    Assert.True(pen0 != null && string.Equals(V31Str(pen0, "expression"), V34LevelTrend, StringComparison.OrdinalIgnoreCase),
                        "Trend pen0 must be Tr_V34_Level; got " + (pen0 == null ? "(null)" : pen0.ToString(Formatting.None)) + ".");
                    V31AssertColor(pen0["color"], "#38BDF8", "trend pen0.color");
                    Assert.True(pen1 != null && string.Equals(V31Str(pen1, "expression"), V34PressureTrend, StringComparison.OrdinalIgnoreCase),
                        "Trend pen1 must be Tr_V34_Pressure; got " + (pen1 == null ? "(null)" : pen1.ToString(Formatting.None)) + ".");
                    V31AssertColor(pen1["color"], "#C084FC", "trend pen1.color");
                    Assert.True(trendPageW >= 1123,
                        "Trend width must be >= 60% of its 1872px card (fit_width). Got " + trendPageW + ".");
                    _output.WriteLine(
                        "V34 inspect live_trend: rect=(" + trendPageX + "," + trendPageY + "," + trendPageW + "x" + trendPageH
                        + ") samples=120 pens [Tr_V34_Level #38BDF8, Tr_V34_Pressure #C084FC] OK.");

                    JObject pointerObj = V31ByAn(pageObjects, refAns["analog_pointer"]);
                    Assert.True(pointerObj != null, "analog_pointer AN missing from inspect.");
                    JObject movementH = V31Obj(V31Obj(pointerObj, "movement"), "horizontal");
                    Assert.True(movementH != null, "analog_pointer must carry movement.horizontal; got " + pointerObj.ToString(Formatting.None));
                    Assert.Equal(V34PressureTag, V31Str(movementH, "expression"));
                    Assert.True(V31Bool(movementH, "range_enabled"), "movement.range_enabled must round-trip true.");
                    Assert.Equal(0.0, V31Num(movementH, "range_min"));
                    Assert.Equal(100.0, V31Num(movementH, "range_max"));
                    Assert.Equal(0, V31Int(movementH, "offset_min"));
                    Assert.Equal(V34BarTravel, V31Int(movementH, "offset_max"));
                    _output.WriteLine("V34 inspect analog_pointer: movement.horizontal V34_Pressure 0..100 -> 0.." + V34BarTravel + "px OK.");

                    JObject bannerObj = V31ByAn(pageObjects, refAns["alarm_banner"]);
                    Assert.True(bannerObj != null, "alarm_banner AN missing from inspect.");
                    JObject bannerAnim = V31Obj(bannerObj, "fill_color_animation");
                    Assert.True(bannerAnim != null, "alarm_banner must carry fill_color_animation.");
                    JObject bannerState1 = V31StateByIndex(V31Arr(bannerAnim, "states"), 1);
                    Assert.True(bannerState1 != null, "alarm_banner state1 must round-trip.");
                    V31AssertColor(bannerState1["color"], "#DC2626", "alarm_banner state1.color");
                    _output.WriteLine("V34 inspect alarm_banner: on_off V34_Alarm state1 #DC2626 OK.");

                    JObject startBtnObj = V31ByAn(pageObjects, refAns["btn_start_bg"]);
                    Assert.True(startBtnObj != null, "btn_start_bg AN missing from inspect.");
                    string privilege = null;
                    JObject accessBlock = V31Obj(startBtnObj, "access");
                    if (accessBlock != null && accessBlock["privilege"] != null)
                    {
                        privilege = accessBlock["privilege"].Type == JTokenType.String
                            ? (string)accessBlock["privilege"]
                            : accessBlock["privilege"].ToString(Formatting.None);
                    }

                    if (privilege == null)
                    {
                        JObject accessGeneral = V31Obj(startBtnObj, "access_general");
                        if (accessGeneral != null && accessGeneral["privilege"] != null)
                        {
                            privilege = accessGeneral["privilege"].ToString(Formatting.None);
                        }
                    }

                    Assert.Equal("2", privilege);
                    _output.WriteLine("V34 inspect btn_start_bg: access privilege='2' OK (safe START control).");

                    JObject tankObj = V31ByAn(pageObjects, refAns["tank_vessel"]);
                    Assert.True(tankObj != null, "tank_vessel AN missing from inspect.");
                    JObject fillLevel = V31Obj(tankObj, "fill_level");
                    Assert.True(fillLevel != null, "tank_vessel must carry fill_level block.");
                    Assert.Equal(V34LevelTag, V31Str(fillLevel, "expression"));
                    Assert.True(string.Equals(V31Str(tankObj, "fill_color_hex"), "#0E7490", StringComparison.OrdinalIgnoreCase),
                        "tank fill_color_hex must be #0E7490, got '" + (V31Str(tankObj, "fill_color_hex") ?? "(absent)") + "'.");
                    _output.WriteLine("V34 inspect tank_vessel: fill_level V34_Level + fill #0E7490 OK.");

                    JObject pumpSetObj = V31ByAn(pageObjects, refAns["pump_set"]);
                    Assert.True(pumpSetObj != null, "pump_set AN missing from inspect.");
                    JObject ssBlock = V31Obj(pumpSetObj, "symbol_set");
                    Assert.True(ssBlock != null, "pump_set must carry symbol_set block.");
                    Assert.Equal("on_off", V31Str(ssBlock, "mode"));
                    JObject frame0 = V31StateByIndex(V31Arr(ssBlock, "symbols"), 0);
                    Assert.True(frame0 != null
                        && string.Equals(V31Str(frame0, "symbol_name"), pumpSymbol, StringComparison.OrdinalIgnoreCase),
                        "pump_set frame0 must be " + pumpSymbol + ".");
                    _output.WriteLine(
                        "V34 inspect pump_set: on_off " + pumpSymbol + " bounds=(" + V31Int(pumpSetObj, "x") + ","
                        + V31Int(pumpSetObj, "y") + "," + V31Int(pumpSetObj, "width") + "x" + V31Int(pumpSetObj, "height") + ") OK.");

                    // ---------- UnitControl faceplate batch + inspect ----------
                    List<object> ops2 = V34UnitOps(pumpLibrary, pumpSymbol);
                    JObject design2Data = V34RequireData(V34Call(client, "mutate_graphics_page", Args(
                        "project_name", V34Project, "page_name", V34Page2, "operations", ops2),
                        "mutate_graphics_page(UnitControl batch)"), "mutate_graphics_page(UnitControl batch)");
                    JArray applied2 = V31Arr(design2Data, "applied");
                    Assert.True(applied2 != null && applied2.Count == ops2.Count,
                        "UnitControl batch must report " + ops2.Count + " applied rows (got "
                        + (applied2 == null ? 0 : applied2.Count) + ").");
                    Dictionary<string, int> refAns2 = V34ResolveRefs(design2Data, ops2, "UnitControl");
                    _output.WriteLine("V34 UnitControl batch: applied=" + applied2.Count + " ops, refs=" + refAns2.Count + " resolved.");

                    JObject insp2Data = V34InspectPage(client, V34Page2, "inspect_graphics_page(UnitControl)");
                    V34AssertDiagnosticsClean(insp2Data, V34Page2, _output);
                    JArray page2Objects = V31Arr(insp2Data, "objects");
                    JObject backBtnObj = V31ByAn(page2Objects, refAns2["fp_btn_back_bg"]);
                    Assert.True(backBtnObj != null, "fp_btn_back_bg AN missing from UnitControl inspect.");
                    JObject backTouch = V31Obj(backBtnObj, "touch");
                    JObject backDown = backTouch == null ? null : V31Obj(backTouch, "down");
                    string backExpr = backDown == null ? null : V31Str(backDown, "expression");
                    Assert.Equal("PageDisplay(\"" + V34Page + "\")", backExpr);
                    _output.WriteLine("V34 inspect UnitControl: faceplate back nav PageDisplay(\"" + V34Page + "\") OK.");

                    // ---------- Pack + preview + compile ----------
                    _fixture.CloseLaunchedSessionForPack();
                    JObject packData = V34RequireData(V34Call(client, "pack_project", Args(
                        "project_name", V34Project), "pack_project"), "pack_project");
                    _output.WriteLine("V34 pack_project: removed_records=" + V31Int(packData, "removed_records") + ".");

                    _fixture.RelaunchStudioFirstSession();

                    byte[] previewImage = null;
                    JObject previewEnv = null;
                    for (int previewAttempt = 1; previewAttempt <= 3; previewAttempt++)
                    {
                        previewEnv = client.CallTool("preview_graphics_page", Args(
                            "project_name", V34Project, "page_name", V34Page, "mode", "full"), out previewImage);
                        _output.WriteLine(
                            "V34 preview_graphics_page(mode=full) attempt " + previewAttempt + ": ok=" + V31IsOk(previewEnv)
                            + (V31IsOk(previewEnv) ? string.Empty : " verbatim=" + V31ErrText(previewEnv))
                            + (previewImage != null ? ", image_bytes=" + previewImage.Length : ", image_bytes=(null)") + ".");
                        if (V31IsOk(previewEnv)) break;
                        if (V31ErrText(previewEnv).IndexOf("800706BA", StringComparison.OrdinalIgnoreCase) >= 0 && previewAttempt < 3)
                        {
                            Thread.Sleep(3000);
                            continue;
                        }

                        break;
                    }

                    foreach (string stderrLine in client.StderrTail().Split('\n'))
                    {
                        if (stderrLine.IndexOf("clipboard_full lane failed", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _output.WriteLine("V34 server stderr: " + stderrLine.Trim());
                        }
                    }

                    JObject previewData = V34RequireData(previewEnv, "preview_graphics_page(mode=full)");
                    string captureSource = V31Str(previewData, "capture_source");
                    _output.WriteLine("V34 preview data=" + previewData.ToString(Formatting.None) + ".");
                    Assert.NotNull(previewImage);
                    Assert.True(previewImage.Length > 24 && previewImage[0] == (byte)0x89, "Preview image must be PNG bytes.");
                    if (string.Equals(captureSource, "clipboard_full", StringComparison.OrdinalIgnoreCase))
                    {
                        Assert.Equal(1920, V31Int(previewData, "capture_width"));
                        Assert.Equal(1080, V31Int(previewData, "capture_height"));
                        Assert.True(previewData["cropped"] != null && previewData["cropped"].Type == JTokenType.Boolean
                            && !(bool)previewData["cropped"], "cropped must be false for clipboard_full.");
                        int previewW, previewH;
                        V31PngDims(previewImage, out previewW, out previewH);
                        Assert.Equal(1920, previewW);
                        Assert.Equal(1080, previewH);
                        int bottomRightNonBg = V33CountNonBackground(previewImage, 1600, 900, 1920, 1080);
                        Assert.True(bottomRightNonBg > 1000,
                            "Bottom/right preview region must contain rendered cards (non-background px=" + bottomRightNonBg + ").");
                        _output.WriteLine("V34 preview PROVED clipboard_full 1920x1080 uncropped (bottom-right non-bg px=" + bottomRightNonBg + ").");
                    }
                    else
                    {
                        // Non-interactive session: clipboard lane unavailable.
                        // Full 1920x1080 layout is asserted via inspect
                        // appearance (above) and the Runtime screenshots.
                        _output.WriteLine(
                            "V34 preview NOTE: capture_source='" + captureSource + "' (clipboard_full unavailable "
                            + "in this non-interactive session); 1920x1080 layout asserted via inspect + Runtime.");
                    }

                    V31SavePng(previewImage, "v34-live-builder-preview.png");

                    JObject compileEnv = null;
                    for (int compileAttempt = 1; compileAttempt <= 3; compileAttempt++)
                    {
                        compileEnv = V34Call(client, "compile_project", Args(
                            "project_name", V34Project, "pack_first", false),
                            "compile_project(clean) attempt " + compileAttempt);
                        if (V31IsOk(compileEnv)) break;
                        if (V31ErrText(compileEnv).IndexOf("800706BA", StringComparison.OrdinalIgnoreCase) >= 0 && compileAttempt < 3)
                        {
                            Thread.Sleep(3000);
                            continue;
                        }

                        break;
                    }

                    JObject compileData = V34RequireData(compileEnv, "compile_project(clean)");
                    JArray diagnostics = V31Arr(compileData, "diagnostics");
                    string diagText = diagnostics == null ? "(none)" : diagnostics.ToString(Formatting.None);
                    _output.WriteLine(
                        "V34 compile: success=" + V31Bool(compileData, "success")
                        + ", diagnostics=" + (diagnostics == null ? 0 : diagnostics.Count)
                        + ", verbatim=" + (diagText.Length > 1200 ? diagText.Substring(0, 1200) + "...(truncated)" : diagText) + ".");
                    Assert.True(V31Bool(compileData, "success"), "compile_project must succeed. Diagnostics: " + diagText);
                    if (diagnostics != null)
                    {
                        foreach (JToken token in diagnostics)
                        {
                            var d = token as JObject;
                            string severity = d == null ? null : V31Str(d, "severity");
                            Assert.False(
                                string.Equals(severity, "ERROR", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(severity, "FATAL", StringComparison.OrdinalIgnoreCase),
                                "Compile diagnostic must not be ERROR/FATAL: " + (d == null ? token.ToString(Formatting.None) : d.ToString(Formatting.None)));
                        }
                    }

                    _output.WriteLine("V34 compile verdict: success=true, 0 ERROR/FATAL (asserted).");

                    // ---------- configure_computer_setup (temp ini) ----------
                    _fixture.CloseLaunchedSessionForPack();
                    string iniPath = _fixture.TempIniPathValue;
                    Assert.True(!string.IsNullOrEmpty(iniPath) && File.Exists(iniPath),
                        "Temp sibling Config\\citect.ini must exist for configure_computer_setup.");
                    string iniHashDryBefore = FileSha256(iniPath);
                    JObject dryData = V34RequireData(V34Call(client, "configure_computer_setup", Args(
                        "project_name", V34Project, "dry_run", true), "configure_computer_setup(dry_run)"),
                        "configure_computer_setup(dry_run)");
                    Assert.Equal(V34Page, V31Str(dryData, "startup_page_from_param"));
                    Assert.Equal(iniHashDryBefore, FileSha256(iniPath));
                    _output.WriteLine("V34 configure dry_run left temp ini bytes UNCHANGED (sha256 identical).");
                    JObject liveCfg = V34RequireData(V34Call(client, "configure_computer_setup", Args(
                        "project_name", V34Project, "dry_run", false), "configure_computer_setup(live)"),
                        "configure_computer_setup(live)");
                    Assert.False(string.IsNullOrWhiteSpace(V31Str(liveCfg, "operation_id")));

                    Assert.Equal(masterHashBefore, FileSha256(realMasterPath));
                    Assert.Equal(iniHashBefore, FileSha256(realIniPath));
                    _output.WriteLine("V34 real-file hygiene mid-gate: MASTER.DBF + citect.ini byte-identical so far.");

                    // ---------- Live Runtime two-state proof ----------
                    sim.StartOscillation();
                    _output.WriteLine("V34 simulator oscillation STARTED (warming Trend Server samples).");
                    List<int> runtimeBefore = _fixture.SnapshotRuntimePids();
                    _output.WriteLine("V34 runtime pids before: [" + string.Join(", ", runtimeBefore.Select(p => p.ToString()).ToArray()) + "].");
                    JObject startEnv = V34Call(client, "runtime_start", Args("project_name", V34Project), "runtime_start");
                    _output.WriteLine(
                        "V34 runtime_start: ok=" + V31IsOk(startEnv)
                        + (V31IsOk(startEnv)
                            ? ", data=" + (startEnv["data"] == null ? "(null)" : startEnv["data"].ToString(Formatting.None))
                            : ", verbatim=" + V31ErrText(startEnv) + "."));

                    bool modalDone = false;
                    byte[] shot1 = null;
                    byte[] shot2 = null;
                    double pointerCentroid1 = -1;
                    double pointerCentroid2 = -1;
                    var distinctLevels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        string lastDesc = "(none yet)";
                        DateTime? firstGoodUtc = null;
                        bool phase1 = false;
                        DateTime deadline1 = DateTime.UtcNow.AddSeconds(240);
                        while (DateTime.UtcNow < deadline1 && !phase1)
                        {
                            List<int> ownedNow = _fixture.SnapshotRuntimePids()
                                .Where(p => !runtimeBefore.Contains(p)).ToList();
                            if (ownedNow.Count > 0 && !modalDone)
                            {
                                modalDone = _fixture.DismissRuntimeDemoModeModal(ownedNow);
                                if (modalDone) _output.WriteLine("V34 demo-mode modal dismissed on OWNED Runtime pid(s).");
                            }

                            Dictionary<string, string> values = V34TryReadTags(client);
                            string desc = V34TagDesc(values);
                            if (!string.Equals(desc, lastDesc, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V34 Runtime poll: " + desc + ".");
                                lastDesc = desc;
                            }

                            if (values != null && values.ContainsKey(V34PumpTag)
                                && values.ContainsKey(V34LevelTag) && values.ContainsKey(V34PressureTag))
                            {
                                if (firstGoodUtc == null) firstGoodUtc = DateTime.UtcNow;
                                string lv = values[V34LevelTag];
                                if (!string.IsNullOrWhiteSpace(lv)) distinctLevels.Add(lv.Trim());
                                double elapsed = DateTime.UtcNow.Subtract(firstGoodUtc.Value).TotalSeconds;
                                if (elapsed >= 18.0 && distinctLevels.Count >= 5) phase1 = true;
                            }

                            if (!phase1) Thread.Sleep(2000);
                        }

                        Assert.True(phase1,
                            "Runtime never served live oscillating tags for >=18s with >=5 distinct Level values within 240s. Last: "
                            + lastDesc + ". DistinctLevels=" + distinctLevels.Count
                            + ". Simulator requests=" + sim.RequestCount + ". Server stderr tail: " + client.StderrTail());
                        _output.WriteLine("V34 State1 wave SERVED (distinct Level values=" + distinctLevels.Count + ").");

                        // Freeze exact State 1 (Quiet Normal) + settle trend.
                        sim.SetV34State(false, false, false, 38, 42, 50);
                        bool frozen1 = false;
                        DateTime deadlineF1 = DateTime.UtcNow.AddSeconds(120);
                        string lastDescF = "(none yet)";
                        while (DateTime.UtcNow < deadlineF1 && !frozen1)
                        {
                            Dictionary<string, string> values = V34TryReadTags(client);
                            string desc = V34TagDesc(values);
                            if (!string.Equals(desc, lastDescF, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V34 Runtime freeze1 poll: " + desc + ".");
                                lastDescF = desc;
                            }

                            frozen1 = V34TagNear(values, V34PumpTag, 0, 0.5)
                                && V34TagNear(values, V34AlarmTag, 0, 0.5)
                                && V34TagNear(values, V34CmdTag, 0, 0.5)
                                && V34TagNear(values, V34LevelTag, 38, 0.75)
                                && V34TagNear(values, V34PressureTag, 42, 0.75)
                                && V34TagNear(values, V34SetpointTag, 50, 0.75);
                            if (!frozen1) Thread.Sleep(2000);
                        }

                        Assert.True(frozen1, "Runtime never served frozen State1 (38/42/50, pump/alarm/cmd 0). Last: " + lastDescF + ".");
                        Thread.Sleep(10000);
                        shot1 = V34CaptureScreenshot(client, "State1");
                        int w1, h1;
                        V31PngDims(shot1, out w1, out h1);
                        Assert.True(w1 > 200 && h1 > 110, "Screenshot1 dims must exceed modal size (got " + w1 + "x" + h1 + ").");
                        V31SavePng(shot1, "v34-live-runtime-state1.png");

                        int tx0 = (int)Math.Round(trendPageX * w1 / 1920.0);
                        int ty0 = (int)Math.Round(trendPageY * h1 / 1080.0);
                        int tx1 = (int)Math.Round((trendPageX + trendPageW) * w1 / 1920.0);
                        int ty1 = (int)Math.Round((trendPageY + trendPageH) * h1 / 1080.0);
                        int penLevel1 = V33CountExactColor(shot1, tx0, ty0, tx1, ty1, 0x38, 0xBD, 0xF8);
                        int penPress1 = V33CountExactColor(shot1, tx0, ty0, tx1, ty1, 0xC0, 0x84, 0xFC);
                        _output.WriteLine(
                            "V34 State1 trend pixels (rect " + tx0 + ".." + tx1 + "x" + ty0 + ".." + ty1
                            + " of " + w1 + "x" + h1 + "): pen1 #38BDF8=" + penLevel1 + " pen2 #C084FC=" + penPress1 + ".");
                        Assert.True(penLevel1 > 20 && penPress1 > 20,
                            "State1 must show plotted trend pens (pen1=" + penLevel1 + " pen2=" + penPress1 + ").");

                        int bx0 = (int)Math.Round((V34BarX - 8) * w1 / 1920.0);
                        int by0 = (int)Math.Round(252 * h1 / 1080.0);
                        int bx1 = (int)Math.Round((V34BarX + 560 + 32) * w1 / 1920.0);
                        int by1 = (int)Math.Round(280 * h1 / 1080.0);
                        int pointerCount1 = V34NearWhiteCentroidX(shot1, bx0, by0, bx1, by1, out pointerCentroid1);
                        double expected1 = (V34BarX + 42.0 / 100.0 * V34BarTravel + 12) * w1 / 1920.0;
                        _output.WriteLine(
                            "V34 State1 pointer: near-white px=" + pointerCount1 + " centroidX="
                            + pointerCentroid1.ToString("0.0", CultureInfo.InvariantCulture)
                            + " expected=" + expected1.ToString("0.0", CultureInfo.InvariantCulture) + " (PV=42).");
                        Assert.True(pointerCount1 >= 30, "State1 pointer marker pixels must be >= 30 (got " + pointerCount1 + ").");
                        Assert.True(Math.Abs(pointerCentroid1 - expected1) <= 18,
                            "State1 pointer centroid must match PV=42 within 18px (got "
                            + pointerCentroid1.ToString("0.0", CultureInfo.InvariantCulture) + " vs "
                            + expected1.ToString("0.0", CultureInfo.InvariantCulture) + ").");

                        int bannerRed1 = V33CountExactColor(shot1,
                            (int)Math.Round(704 * w1 / 1920.0), (int)Math.Round(40 * h1 / 1080.0),
                            (int)Math.Round(1224 * w1 / 1920.0), (int)Math.Round(80 * h1 / 1080.0), 0xDC, 0x26, 0x26);
                        int tankTeal1 = V33CountExactColor(shot1,
                            (int)Math.Round(560 * w1 / 1920.0), (int)Math.Round(192 * h1 / 1080.0),
                            (int)Math.Round(800 * w1 / 1920.0), (int)Math.Round(480 * h1 / 1080.0), 0x0E, 0x74, 0x90);
                        _output.WriteLine("V34 State1 banner #DC2626 px=" + bannerRed1 + " tank #0E7490 px=" + tankTeal1 + ".");
                        Assert.True(bannerRed1 <= 300, "State1 alarm banner must be quiet (red px=" + bannerRed1 + " > 300).");
                        Assert.True(tankTeal1 >= 3000, "State1 tank fill must be visible (teal px=" + tankTeal1 + ").");

                        // State 2: Active Run + High Alarm.
                        sim.SetV34State(true, true, true, 76, 86, 50);
                        bool frozen2 = false;
                        DateTime deadlineF2 = DateTime.UtcNow.AddSeconds(180);
                        string lastDescF2 = "(none yet)";
                        while (DateTime.UtcNow < deadlineF2 && !frozen2)
                        {
                            Dictionary<string, string> values = V34TryReadTags(client);
                            string desc = V34TagDesc(values);
                            if (!string.Equals(desc, lastDescF2, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V34 Runtime freeze2 poll: " + desc + ".");
                                lastDescF2 = desc;
                            }

                            frozen2 = V34TagNear(values, V34PumpTag, 1, 0.5)
                                && V34TagNear(values, V34AlarmTag, 1, 0.5)
                                && V34TagNear(values, V34CmdTag, 1, 0.5)
                                && V34TagNear(values, V34LevelTag, 76, 0.75)
                                && V34TagNear(values, V34PressureTag, 86, 0.75)
                                && V34TagNear(values, V34SetpointTag, 50, 0.75);
                            if (!frozen2) Thread.Sleep(2000);
                        }

                        Assert.True(frozen2, "Runtime never served frozen State2 (76/86/50, pump/alarm/cmd 1). Last: " + lastDescF2 + ".");
                        Thread.Sleep(10000);
                        shot2 = V34CaptureScreenshot(client, "State2");
                        int w2, h2;
                        V31PngDims(shot2, out w2, out h2);
                        Assert.True(w2 > 200 && h2 > 110, "Screenshot2 dims must exceed modal size (got " + w2 + "x" + h2 + ").");
                        V31SavePng(shot2, "v34-live-runtime-state2.png");

                        int penLevel2 = V33CountExactColor(shot2, tx0, ty0, tx1, ty1, 0x38, 0xBD, 0xF8);
                        int penPress2 = V33CountExactColor(shot2, tx0, ty0, tx1, ty1, 0xC0, 0x84, 0xFC);
                        _output.WriteLine("V34 State2 trend pixels: pen1=" + penLevel2 + " pen2=" + penPress2 + ".");
                        Assert.True(penLevel2 > 20 && penPress2 > 20,
                            "State2 must show plotted trend pens (pen1=" + penLevel2 + " pen2=" + penPress2 + ").");

                        int pointerCount2 = V34NearWhiteCentroidX(shot2, bx0, by0, bx1, by1, out pointerCentroid2);
                        double expected2 = (V34BarX + 86.0 / 100.0 * V34BarTravel + 12) * w2 / 1920.0;
                        _output.WriteLine(
                            "V34 State2 pointer: near-white px=" + pointerCount2 + " centroidX="
                            + pointerCentroid2.ToString("0.0", CultureInfo.InvariantCulture)
                            + " expected=" + expected2.ToString("0.0", CultureInfo.InvariantCulture) + " (PV=86).");
                        Assert.True(pointerCount2 >= 30, "State2 pointer marker pixels must be >= 30 (got " + pointerCount2 + ").");
                        Assert.True(Math.Abs(pointerCentroid2 - expected2) <= 18,
                            "State2 pointer centroid must match PV=86 within 18px.");
                        double moved = pointerCentroid2 - pointerCentroid1;
                        Assert.True(moved >= 80,
                            "Pointer must move >= 80px between states (moved "
                            + moved.ToString("0.0", CultureInfo.InvariantCulture) + ").");

                        int bannerRed2 = V33CountExactColor(shot2,
                            (int)Math.Round(704 * w2 / 1920.0), (int)Math.Round(40 * h2 / 1080.0),
                            (int)Math.Round(1224 * w2 / 1920.0), (int)Math.Round(80 * h2 / 1080.0), 0xDC, 0x26, 0x26);
                        int tankTeal2 = V33CountExactColor(shot2,
                            (int)Math.Round(560 * w2 / 1920.0), (int)Math.Round(192 * h2 / 1080.0),
                            (int)Math.Round(800 * w2 / 1920.0), (int)Math.Round(480 * h2 / 1080.0), 0x0E, 0x74, 0x90);
                        _output.WriteLine("V34 State2 banner #DC2626 px=" + bannerRed2 + " tank #0E7490 px=" + tankTeal2 + ".");
                        Assert.True(bannerRed2 >= 1000, "State2 alarm banner must be active red (red px=" + bannerRed2 + " < 1000).");
                        Assert.True(tankTeal2 > tankTeal1,
                            "State2 tank fill must grow (teal " + tankTeal2 + " <= " + tankTeal1 + ").");

                        int changedPixels, totalPixels;
                        V31PixelDiff(shot1, shot2, "V34 State1 vs State2", out changedPixels, out totalPixels);
                        Assert.True(changedPixels > 1000,
                            "Runtime screenshots must differ (pointer/banner/tank/trend). Changed=" + changedPixels + ".");
                        _output.WriteLine(
                            "V34 RUNTIME_TWO_STATE_PROVED: pointer moved " + moved.ToString("0.0", CultureInfo.InvariantCulture)
                            + "px; banner red " + bannerRed1 + " -> " + bannerRed2
                            + "; tank teal " + tankTeal1 + " -> " + tankTeal2
                            + "; trend pens S1 [" + penLevel1 + "," + penPress1 + "] S2 [" + penLevel2 + "," + penPress2
                            + "]; pixel diff=" + changedPixels + "px.");
                    }
                    finally
                    {
                        try
                        {
                            JObject stopEnv = V34Call(client, "runtime_stop", Args("project_name", V34Project), "runtime_stop");
                            _output.WriteLine("V34 runtime_stop verdict: ok=" + V31IsOk(stopEnv)
                                + (V31IsOk(stopEnv) ? string.Empty : " verbatim=" + V31ErrText(stopEnv)) + ".");
                        }
                        catch (Exception ex)
                        {
                            _output.WriteLine("V34 runtime_stop threw (teardown backstop follows): " + ex.GetType().Name + ": " + ex.Message);
                        }

                        _fixture.TeardownRuntimeProcesses(runtimeBefore);
                        List<int> runtimeAfter = _fixture.SnapshotRuntimePids();
                        _output.WriteLine(
                            "V34 runtime pids after teardown: [" + string.Join(", ", runtimeAfter.Select(p => p.ToString()).ToArray()) + "].");
                        Assert.True(new HashSet<int>(runtimeAfter).SetEquals(runtimeBefore),
                            "Runtime teardown must leave exactly the before-set.");
                    }
                }

                _output.WriteLine("V34 simulator total Modbus requests served: " + sim.RequestCount + ".");
            }

            string masterHashAfter = FileSha256(realMasterPath);
            string iniHashAfter = FileSha256(realIniPath);
            _output.WriteLine("V34 real MASTER.DBF sha256(after)=" + masterHashAfter + " (unchanged=" + (masterHashAfter == masterHashBefore) + ").");
            _output.WriteLine("V34 real citect.ini sha256(after)=" + iniHashAfter + " (unchanged=" + (iniHashAfter == iniHashBefore) + ").");
            Assert.Equal(masterHashBefore, masterHashAfter);
            Assert.Equal(iniHashBefore, iniHashAfter);

            List<string> citectAfter = V32SnapshotCitectPids();
            _output.WriteLine("V34 Citect processes after: [" + string.Join(", ", citectAfter.ToArray()) + "] (before: [" + string.Join(", ", citectBefore.ToArray()) + "]).");
            Assert.True(new HashSet<string>(citectAfter, StringComparer.OrdinalIgnoreCase).SetEquals(citectBefore),
                "Citect process after-set must equal the before-set.");

            if (pumpSimNameBefore != null)
            {
                using (Process pumpSim = Process.GetProcessById(pumpSimPid))
                {
                    Assert.Equal(pumpSimNameBefore, pumpSim.ProcessName);
                    Assert.Equal(pumpSimStartBefore, pumpSim.StartTime);
                }

                _output.WriteLine("V34 pump simulator pid 9904 untouched (same process name + start time).");
            }

            _output.WriteLine("V34 gate complete: 55 tools + 7 resources + 5 prompts, standard.blank pages, zero-defect LayoutDiagnostics v2, 0-error compile, live two-state Runtime pointer/trend/banner/tank proof — all proved.");
        }

        // ------------------------------------------------------------------
        // Ticket #75 (V4.0 Live Hardening & Commissioning Done Gate):
        // Live_V40_CommissioningAuditAndPortabilityDoneGate drives the
        // REAL CitechMcp.Server.exe over stdio JSON-RPC with
        // --user-root <temp> + --allow-runtime-writes. Phase 1 proves
        // offline canonical I/O import (dry-run zero writes + live),
        // find_tag_references, audit_project (induced defect caught,
        // then clean) and .ctz export/import portability; Phase 2
        // packs/compiles (Studio-first lane), configures Computer
        // Setup against the temp ini and commissions the live Runtime:
        // alarms list/ack/disable/enable, trend query over archived
        // samples, and a declarative FAT suite with auto-restore +
        // out-of-Project JSON/Markdown reports. Simulator: CDAB
        // Real_TempC at 40011, INT Int_Setpoint at 40015, Bool coil
        // 00001 (see V40 state on V31ModbusSimulator).
        // ------------------------------------------------------------------

        private const string V40Project = "CommDemoV40";
        private const string V40CloneProject = "CommDemoV40Clone";
        private const string V40Page = "Main";
        private const string V40Cluster = "Cluster1";
        private const string V40Computer = "CommServer";
        private const string V40Board = "CommBoard";
        private const string V40PortName = "CommPort";
        private const string V40IoDevice = "CommPLC";
        private const string V40BoolTag = "Bool_PumpFault";
        private const string V40RealTag = "Real_TempC";
        private const string V40IntTag = "Int_Setpoint";
        private const string V40DigAlm = "Alm_PumpFault";
        private const string V40AnaAlm = "Alm_TempHigh";
        private const string V40Trend = "Tr_TempC";
        private const int V40OriginalSetpoint = 33;

        private JObject V40Call(LiveStdioClient client, string tool, Dictionary<string, object> args, string step)
        {
            byte[] image;
            JObject envelope = client.CallTool(tool, args, out image);
            _output.WriteLine(
                "V40 " + step + " (" + tool + "): ok=" + V31IsOk(envelope)
                + (V31IsOk(envelope) ? string.Empty : " verbatim=" + V31ErrText(envelope))
                + (image != null ? ", image_bytes=" + image.Length : string.Empty) + ".");
            return envelope;
        }

        private JObject V40RequireData(JObject envelope, string step)
        {
            Assert.True(V31IsOk(envelope), "V40 step '" + step + "' FAILED verbatim: " + V31ErrText(envelope) + ".");
            JObject data = envelope["data"] as JObject;
            Assert.NotNull(data);
            return data;
        }

        private Dictionary<string, string> V40TryReadTags(LiveStdioClient client)
        {
            byte[] image;
            JObject envelope = client.CallTool("runtime_read_tags", Args(
                "project_name", V40Project,
                "tag_names", new List<object> { V40BoolTag, V40RealTag, V40IntTag }), out image);
            if (!V31IsOk(envelope)) return null;
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            JArray tags = V31Arr(V31Obj(envelope, "data"), "tags");
            if (tags == null) return values;
            foreach (JToken token in tags)
            {
                var entry = token as JObject;
                if (entry == null || !V31Bool(entry, "ok")) continue;
                string name = V31Str(entry, "name");
                JToken valueToken = entry["value"];
                string value = valueToken == null || valueToken.Type == JTokenType.Null
                    ? null
                    : valueToken.Type == JTokenType.String ? (string)valueToken : valueToken.ToString(Formatting.None);
                if (name != null) values[name] = value;
            }

            return values;
        }

        private static string V40TagDesc(Dictionary<string, string> values)
        {
            if (values == null) return "(read_tags not ok yet)";
            Func<string, string> get = tag => values.ContainsKey(tag) ? values[tag] : "(absent)";
            return V40BoolTag + "=" + get(V40BoolTag) + " " + V40RealTag + "=" + get(V40RealTag)
                + " " + V40IntTag + "=" + get(V40IntTag);
        }

        private static bool V40TagNear(Dictionary<string, string> values, string tag, double expected, double tolerance)
        {
            if (values == null || !values.ContainsKey(tag) || values[tag] == null) return false;
            double actual;
            return double.TryParse(values[tag].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out actual)
                && Math.Abs(actual - expected) <= tolerance;
        }

        private static JObject V40FindAlarmRow(JArray alarms, string tag)
        {
            if (alarms == null) return null;
            foreach (JToken token in alarms)
            {
                var row = token as JObject;
                if (row != null && string.Equals(V31Str(row, "tag"), tag, StringComparison.OrdinalIgnoreCase))
                {
                    return row;
                }
            }

            return null;
        }

        private string V40ProjectFileHash(string stem)
        {
            string file = Directory.GetFiles(_fixture.ProjectDirectoryPath)
                .FirstOrDefault(f => string.Equals(
                    Path.GetFileNameWithoutExtension(f), stem, StringComparison.OrdinalIgnoreCase));
            Assert.True(file != null, "Project table file '" + stem + ".DBF' must exist in " + _fixture.ProjectDirectoryPath + ".");
            return FileSha256(file);
        }

        [LiveFact]
        public void Live_V40_CommissioningAuditAndPortabilityDoneGate()
        {
            LiveGuard.EnsureLive();

            var hostProbe = new CitectHostEnvironment();
            string realUserRoot = hostProbe.ResolveUserRootPath().Path;
            string realDataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string realMasterPath = Path.Combine(realUserRoot, "MASTER.DBF");
            string realIniPath = Path.Combine(realDataRoot, "Config", "citect.ini");
            string masterHashBefore = FileSha256(realMasterPath);
            string iniHashBefore = FileSha256(realIniPath);
            _output.WriteLine("V40 real MASTER.DBF sha256(before)=" + masterHashBefore + " (" + realMasterPath + ").");
            _output.WriteLine("V40 real citect.ini sha256(before)=" + iniHashBefore + " (" + realIniPath + ").");

            List<string> citectBefore = V32SnapshotCitectPids();
            _output.WriteLine("V40 Citect processes before: [" + string.Join(", ", citectBefore.ToArray()) + "].");
            Assert.Empty(citectBefore);
            int pumpSimPid = 9904;
            string pumpSimNameBefore = null;
            DateTime pumpSimStartBefore = DateTime.MinValue;
            try
            {
                using (Process pumpSim = Process.GetProcessById(pumpSimPid))
                {
                    pumpSimNameBefore = pumpSim.ProcessName;
                    pumpSimStartBefore = pumpSim.StartTime;
                }

                _output.WriteLine(
                    "V40 pump simulator before: pid=9904 name=" + pumpSimNameBefore
                    + " start=" + pumpSimStartBefore.ToString("o") + " (must remain untouched).");
            }
            catch (Exception ex)
            {
                _output.WriteLine("V40 pump simulator pid 9904 not present before: " + ex.GetType().Name + ": " + ex.Message);
            }

            using (var sim = new V31ModbusSimulator(false, 0, 0))
            {
                sim.SetV40State(false, 65.0, V40OriginalSetpoint);
                _output.WriteLine("V40 Modbus simulator listening 127.0.0.1:" + sim.Port + " (ephemeral).");
                Assert.True(sim.Port != 1504, "Ephemeral simulator port must never be the user's :1504 simulator.");
                Assert.False(sim.Port >= 55123 && sim.Port <= 55222,
                    "Ephemeral simulator port " + sim.Port + " falls in the Hyper-V excluded range 55123-55222 (ADR-0022 spike).");
                _fixture = new LiveFixture(_output, RegistryVariant.DesignDemoV32, V40Project);
                _fixture.V3StarterStyle = "situational_awareness";

                using (var client = LiveStdioClient.StartIsolated(_fixture.UserRootPath, true))
                {
                    client.CallTimeoutMs = 600000;
                    _output.WriteLine(
                        "V40 stdio server started isolated: --user-root " + _fixture.UserRootPath
                        + " --allow-runtime-writes (initialize handshake OK in StartIsolated).");

                    // ---------- Protocol gate: exactly 64 tools ----------
                    JArray tools = client.ListTools();
                    var toolNames = new List<string>();
                    foreach (JToken token in tools)
                    {
                        var t = token as JObject;
                        if (t != null && t["name"] != null) toolNames.Add((string)t["name"]);
                    }

                    _output.WriteLine("V40 tools/list count=" + tools.Count + " (expected exactly 65).");
                    Assert.Equal(65, tools.Count);
                    foreach (string expected in new[]
                    {
                        "runtime_list_alarms", "runtime_alarm_action", "runtime_query_trends",
                        "runtime_run_fat", "find_tag_references", "audit_project",
                        "import_io_list", "export_project_archive", "import_project_archive"
                    })
                    {
                        Assert.Contains(expected, toolNames);
                    }

                    _output.WriteLine("V40 all 9 new V4.0 tools present in tools/list.");

                    // ---------- Phase 1: project + topology + PLC ----------
                    JObject createData = V40RequireData(V40Call(client, "create_project", Args(
                        "project_name", V40Project, "starter_style", "situational_awareness"), "create_project(SA)"), "create_project(SA)");
                    Assert.Equal(_fixture.ProjectDirectoryPath, V31Str(createData, "directory"));
                    _output.WriteLine("V40 create_project: directory='" + V31Str(createData, "directory") + "'.");

                    V40RequireData(V40Call(client, "provision_standalone_topology", Args(
                        "project_name", V40Project, "cluster_name", V40Cluster,
                        "computer_name", V40Computer, "dns_name", "localhost"), "provision_standalone_topology"),
                        "provision_standalone_topology");

                    V40RequireData(V40Call(client, "provision_io_device", Args(
                        "project_name", V40Project, "preset", "modbus_tcp",
                        "io_device_name", V40IoDevice, "computer_name", V40Computer,
                        "board_name", V40Board, "port_name", V40PortName,
                        "port_overrides", Args("OPTIONS", "-I127.0.0.1 -P" + sim.Port + " -T"),
                        "unit_overrides", Args("ADDR", "1")), "provision_io_device(modbus_tcp)"),
                        "provision_io_device(modbus_tcp)");
                    _output.WriteLine("V40 provision_io_device: MODNET/TCPIP -> 127.0.0.1:" + sim.Port + " unit 1 OK.");

                    V40RequireData(V40Call(client, "upsert_alarm_categories", Args(
                        "project_name", V40Project,
                        "categories", new List<object> { Args("name", "60", "comment", "V40 gate process alarms") }),
                        "upsert_alarm_categories"), "upsert_alarm_categories");

                    // ---------- Canonical I/O import: dry-run, then live ----------
                    var ioRows = new List<object>
                    {
                        Args("name", V40BoolTag, "type", "DIGITAL", "unit", V40IoDevice,
                            "addr", "00001", "cluster", V40Cluster,
                            "comment", "V40 gate pump fault coil 00001",
                            "alarm", Args("kind", "digital", "name", V40DigAlm,
                                "desc", "Pump fault", "category", "60")),
                        Args("name", V40RealTag, "type", "REAL", "unit", V40IoDevice,
                            "addr", "40011", "cluster", V40Cluster,
                            "eng_units", "degC", "raw_zero", "0", "raw_full", "100",
                            "eng_zero", "0", "eng_full", "100", "format", "###.#",
                            "comment", "V40 gate temperature CDAB float 40011",
                            "alarm", Args("kind", "analog", "name", V40AnaAlm,
                                "desc", "Temperature high", "category", "60",
                                "high", "80", "high_high", "90", "deadband", "0.5"),
                            "trend", Args("enabled", true, "name", V40Trend,
                                "sample_period", "00:00:02", "history_period", "24:00:00",
                                "type", "TRN_PERIODIC")),
                        Args("name", V40IntTag, "type", "INT", "unit", V40IoDevice,
                            "addr", "40015", "cluster", V40Cluster,
                            "eng_units", "rpm", "raw_zero", "0", "raw_full", "100",
                            "eng_zero", "0", "eng_full", "100", "format", "####",
                            "comment", "V40 gate setpoint register 40015")
                    };

                    string[] ioStems = { "VARIABLE", "DIGALM", "ANAALM", "TREND" };
                    var hashesBeforeDry = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string stem in ioStems) hashesBeforeDry[stem] = V40ProjectFileHash(stem);

                    JObject dryData = V40RequireData(V40Call(client, "import_io_list", Args(
                        "project_name", V40Project, "rows", ioRows, "dry_run", true),
                        "import_io_list(dry_run:true)"), "import_io_list(dry_run:true)");
                    _output.WriteLine(
                        "V40 import dry-run: rows_parsed=" + V31Int(dryData, "rows_parsed")
                        + " tags_to_create=" + V31Int(dryData, "tags_to_create")
                        + " alarms_to_create=" + V31Int(dryData, "alarms_to_create")
                        + " trends_to_create=" + V31Int(dryData, "trends_to_create") + ".");
                    Assert.True(V31Bool(dryData, "dry_run"), "dry-run response must carry dry_run=true.");
                    Assert.Equal(3, V31Int(dryData, "rows_parsed"));
                    Assert.Equal(3, V31Int(dryData, "tags_to_create"));
                    Assert.Equal(2, V31Int(dryData, "alarms_to_create"));
                    Assert.Equal(1, V31Int(dryData, "trends_to_create"));
                    foreach (string stem in ioStems)
                    {
                        Assert.Equal(hashesBeforeDry[stem], V40ProjectFileHash(stem));
                    }

                    _output.WriteLine("V40 import dry-run: VARIABLE/DIGALM/ANAALM/TREND DBF hashes UNCHANGED (zero writes).");

                    JObject importData = V40RequireData(V40Call(client, "import_io_list", Args(
                        "project_name", V40Project, "rows", ioRows),
                        "import_io_list(live)"), "import_io_list(live)");
                    _output.WriteLine(
                        "V40 import live: rows_parsed=" + V31Int(importData, "rows_parsed")
                        + " tags_created=" + V31Int(importData, "tags_created_count")
                        + " alarms_created=" + V31Int(importData, "alarms_created_count")
                        + " trends_created=" + V31Int(importData, "trends_created_count")
                        + " backup_id='" + V31Str(importData, "backup_id") + "'.");
                    Assert.Equal(3, V31Int(importData, "rows_parsed"));
                    Assert.Equal(3, V31Int(importData, "tags_created_count"));
                    Assert.Equal(2, V31Int(importData, "alarms_created_count"));
                    Assert.Equal(1, V31Int(importData, "trends_created_count"));
                    Assert.False(string.IsNullOrWhiteSpace(V31Str(importData, "backup_id")),
                        "Live import must return a Snapshot Backup id. Data: " + importData.ToString(Formatting.None));

                    // Cicode referencing both tags (compile-clean shape).
                    string cicode =
                        "INT FUNCTION V40IsFaulted()\r\n" +
                        "\tINT nResult;\r\n" +
                        "\tnResult = 0;\r\n" +
                        "\tIF " + V40BoolTag + " = 1 THEN\r\n" +
                        "\t\tnResult = 1;\r\n" +
                        "\tEND\r\n" +
                        "\tIF " + V40RealTag + " > 80 THEN\r\n" +
                        "\t\tnResult = 1;\r\n" +
                        "\tEND\r\n" +
                        "\tRETURN nResult;\r\n" +
                        "END\r\n";
                    V40RequireData(V40Call(client, "write_cicode_file", Args(
                        "project_name", V40Project, "filename", "Commissioning.ci", "content", cicode),
                        "write_cicode_file(Commissioning.ci)"), "write_cicode_file(Commissioning.ci)");
                    _output.WriteLine("V40 write_cicode_file: Commissioning.ci (V40IsFaulted over Bool_PumpFault/Real_TempC) OK.");

                    // ---------- find_tag_references ----------
                    JObject refsData = V40RequireData(V40Call(client, "find_tag_references", Args(
                        "project_name", V40Project,
                        "tags", new List<object> { V40RealTag, V40BoolTag }),
                        "find_tag_references"), "find_tag_references");
                    JArray refTags = V31Arr(refsData, "tags");
                    Assert.True(refTags != null && refTags.Count == 2,
                        "find_tag_references must return 2 tag rows. Data: "
                        + (refsData.ToString(Formatting.None).Length > 1500
                            ? refsData.ToString(Formatting.None).Substring(0, 1500)
                            : refsData.ToString(Formatting.None)));
                    Assert.Equal(2, V31Int(refsData, "matched_tag_count"));
                    foreach (string wantedTag in new[] { V40RealTag, V40BoolTag })
                    {
                        JObject row = null;
                        foreach (JToken token in refTags)
                        {
                            var r = token as JObject;
                            if (r != null && (string.Equals(V31Str(r, "requested_tag"), wantedTag, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(V31Str(r, "tag"), wantedTag, StringComparison.OrdinalIgnoreCase)))
                            {
                                row = r;
                                break;
                            }
                        }

                        Assert.True(row != null, "find_tag_references row for '" + wantedTag + "' missing. Data: " + refsData.ToString(Formatting.None));
                        Assert.True(V31Bool(row, "found_in_variable_dbf"),
                            "'" + wantedTag + "' must be found_in_variable_dbf. Row: " + row.ToString(Formatting.None));
                        JObject byCategory = V31Obj(row, "references_by_category");
                        Assert.True(byCategory != null, "references_by_category missing for '" + wantedTag + "'.");
                        Func<string, int> catCount = cat =>
                        {
                            JToken t = byCategory[cat];
                            return t == null || t.Type == JTokenType.Null ? 0 : Convert.ToInt32(t, CultureInfo.InvariantCulture);
                        };
                        Assert.True(catCount("variable_tags") >= 1,
                            "'" + wantedTag + "' variable_tags refs >= 1 (got " + catCount("variable_tags") + ").");
                        Assert.True(catCount("cicode_files") >= 1,
                            "'" + wantedTag + "' cicode_files refs >= 1 (got " + catCount("cicode_files") + "). Row: " + row.ToString(Formatting.None));
                        if (string.Equals(wantedTag, V40RealTag, StringComparison.Ordinal))
                        {
                            Assert.True(catCount("analog_alarms") >= 1,
                                "Real_TempC analog_alarms refs >= 1 (got " + catCount("analog_alarms") + ").");
                            Assert.True(catCount("trends") >= 1,
                                "Real_TempC trends refs >= 1 (got " + catCount("trends") + ").");
                        }
                        else
                        {
                            Assert.True(catCount("digital_alarms") >= 1,
                                "Bool_PumpFault digital_alarms refs >= 1 (got " + catCount("digital_alarms") + ").");
                        }

                        _output.WriteLine(
                            "V40 find_tag_references[" + wantedTag + "]: total=" + V31Int(row, "total_reference_count")
                            + " by_category=" + byCategory.ToString(Formatting.None) + ".");
                    }

                    // ---------- audit_project: clean, induced defect, clean ----------
                    JObject audit1 = V40RequireData(V40Call(client, "audit_project", Args(
                        "project_name", V40Project), "audit_project(clean)"), "audit_project(clean)");
                    JObject summary1 = V31Obj(audit1, "summary");
                    _output.WriteLine(
                        "V40 audit clean (pre-defect): summary=" + (summary1 == null ? "(null)" : summary1.ToString(Formatting.None))
                        + " counts_by_rule=" + (V31Obj(audit1, "counts_by_rule") == null ? "(null)" : V31Obj(audit1, "counts_by_rule").ToString(Formatting.None))
                        + " tags_scanned=" + V31Int(audit1, "tags_scanned") + ".");
                    Assert.True(summary1 != null && V31Int(summary1, "errors") == 0,
                        "audit_project must report 0 errors on the imported project. Summary: "
                        + (summary1 == null ? "(null)" : summary1.ToString(Formatting.None))
                        + " Findings: " + V31Arr(audit1, "findings").ToString(Formatting.None));
                    Assert.True(V31Bool(summary1, "clean"), "audit_project clean must be true when errors==0.");

                    // Induced defect lane A: duplicate (cluster, unit, addr).
                    JObject dupEnv = V40Call(client, "bulk_upsert_variable_tags", Args(
                        "project_name", V40Project,
                        "tags", new List<object>
                        {
                            Args("name", "DupAddrTag", "type", "DIGITAL", "io_device", V40IoDevice,
                                "address", "00001", "cluster", V40Cluster,
                                "comment", "V40 induced duplicate address defect")
                        }), "bulk_upsert_variable_tags(duplicate-address defect)");
                    bool inducedViaDuplicate = V31IsOk(dupEnv);
                    string inducedRule = "duplicate_io_address";
                    if (inducedViaDuplicate)
                    {
                        JObject auditDup = V40RequireData(V40Call(client, "audit_project", Args(
                            "project_name", V40Project), "audit_project(duplicate induced)"), "audit_project(duplicate induced)");
                        JObject summaryDup = V31Obj(auditDup, "summary");
                        JArray findingsDup = V31Arr(auditDup, "findings");
                        _output.WriteLine(
                            "V40 audit duplicate-induced: summary=" + (summaryDup == null ? "(null)" : summaryDup.ToString(Formatting.None))
                            + " findings=" + (findingsDup == null ? "(null)" : findingsDup.ToString(Formatting.None)));
                        Assert.True(summaryDup != null && V31Int(summaryDup, "errors") >= 1,
                            "audit_project must catch the induced duplicate_io_address defect (errors>=1).");
                        Assert.True(findingsDup != null && findingsDup.Any(f =>
                            string.Equals(V31Str(f as JObject, "rule_id"), inducedRule, StringComparison.OrdinalIgnoreCase)),
                            "audit findings must include rule_id=duplicate_io_address. Findings: "
                            + (findingsDup == null ? "(null)" : findingsDup.ToString(Formatting.None)));
                        V40RequireData(V40Call(client, "delete_variable_tags", Args(
                            "project_name", V40Project,
                            "names", new List<object> { "DupAddrTag" }),
                            "delete_variable_tags(DupAddrTag)"), "delete_variable_tags(DupAddrTag)");
                        _output.WriteLine("V40 induced duplicate tag deleted (fix applied).");
                    }
                    else
                    {
                        // Lane B: the tag upsert itself refuses duplicates;
                        // induce a dangling Cicode reference instead.
                        inducedRule = "dangling_tag_reference";
                        _output.WriteLine(
                            "V40 duplicate-address write refused verbatim (" + V31ErrText(dupEnv)
                            + "); inducing a dangling Cicode reference instead.");
                        string badCicode =
                            "INT FUNCTION V40BadRef()\r\n" +
                            "\tINT nResult;\r\n" +
                            "\tnResult = NoSuchTagXYZ123;\r\n" +
                            "\tRETURN nResult;\r\n" +
                            "END\r\n";
                        V40RequireData(V40Call(client, "write_cicode_file", Args(
                            "project_name", V40Project, "filename", "InducedDefect.ci", "content", badCicode),
                            "write_cicode_file(InducedDefect.ci)"), "write_cicode_file(InducedDefect.ci)");
                        JObject auditBad = V40RequireData(V40Call(client, "audit_project", Args(
                            "project_name", V40Project), "audit_project(dangling induced)"), "audit_project(dangling induced)");
                        JObject summaryBad = V31Obj(auditBad, "summary");
                        JArray findingsBad = V31Arr(auditBad, "findings");
                        _output.WriteLine(
                            "V40 audit dangling-induced: summary=" + (summaryBad == null ? "(null)" : summaryBad.ToString(Formatting.None))
                            + " findings=" + (findingsBad == null ? "(null)" : findingsBad.ToString(Formatting.None)));
                        Assert.True(summaryBad != null && V31Int(summaryBad, "errors") >= 1,
                            "audit_project must catch the induced dangling_tag_reference defect (errors>=1).");
                        Assert.True(findingsBad != null && findingsBad.Any(f =>
                            string.Equals(V31Str(f as JObject, "rule_id"), inducedRule, StringComparison.OrdinalIgnoreCase)),
                            "audit findings must include rule_id=dangling_tag_reference. Findings: "
                            + (findingsBad == null ? "(null)" : findingsBad.ToString(Formatting.None)));
                        V40RequireData(V40Call(client, "delete_cicode_file", Args(
                            "project_name", V40Project, "filename", "InducedDefect.ci"),
                            "delete_cicode_file(InducedDefect.ci)"), "delete_cicode_file(InducedDefect.ci)");
                        _output.WriteLine("V40 induced-defect Cicode file deleted (fix applied).");
                    }

                    JObject audit2 = V40RequireData(V40Call(client, "audit_project", Args(
                        "project_name", V40Project), "audit_project(clean after fix)"), "audit_project(clean after fix)");
                    JObject summary2 = V31Obj(audit2, "summary");
                    _output.WriteLine(
                        "V40 audit clean (post-fix, rule=" + inducedRule + "): summary="
                        + (summary2 == null ? "(null)" : summary2.ToString(Formatting.None)) + ".");
                    Assert.True(summary2 != null && V31Int(summary2, "errors") == 0 && V31Bool(summary2, "clean"),
                        "Final audit_project must be clean (errors==0). Summary: "
                        + (summary2 == null ? "(null)" : summary2.ToString(Formatting.None)));

                    // ---------- .ctz export -> brand-new import round-trip ----------
                    string archiveDir = Path.Combine(_fixture.RootPath, "archives");
                    Directory.CreateDirectory(archiveDir);
                    string archivePath = Path.Combine(archiveDir, V40Project + ".ctz");
                    JObject exportData = V40RequireData(V40Call(client, "export_project_archive", Args(
                        "project_name", V40Project, "output_path", archivePath),
                        "export_project_archive"), "export_project_archive");
                    string exportHash = V31Str(exportData, "sha256");
                    _output.WriteLine(
                        "V40 export_project_archive: archive_path='" + V31Str(exportData, "archive_path")
                        + "' file_count=" + V31Int(exportData, "file_count")
                        + " excluded_count=" + V31Int(exportData, "excluded_count")
                        + " size_bytes=" + V31Int(exportData, "size_bytes")
                        + " sha256='" + exportHash + "'.");
                    Assert.True(File.Exists(archivePath), "Exported .ctz must exist at " + archivePath + ".");
                    Assert.False(string.IsNullOrWhiteSpace(exportHash), "Export must return a SHA-256 hash.");
                    Assert.Equal(exportHash, FileSha256(archivePath), ignoreCase: true);
                    Assert.True(V31Int(exportData, "file_count") > 0, "Export file_count must be > 0.");

                    JObject importArchiveData = V40RequireData(V40Call(client, "import_project_archive", Args(
                        "archive_path", archivePath, "project_name", V40CloneProject),
                        "import_project_archive(clone)"), "import_project_archive(clone)");
                    string cloneDir = V31Str(importArchiveData, "project_directory");
                    _output.WriteLine(
                        "V40 import_project_archive: project_directory='" + cloneDir + "'"
                        + " file_count=" + V31Int(importArchiveData, "file_count")
                        + " stale_indexes_removed=" + V31Int(importArchiveData, "stale_indexes_removed")
                        + " backup_id='" + V31Str(importArchiveData, "backup_id") + "'.");
                    Assert.True(!string.IsNullOrWhiteSpace(cloneDir) && Directory.Exists(cloneDir),
                        "Imported clone directory must exist. Got: '" + cloneDir + "'.");
                    Assert.Empty(Directory.GetFiles(cloneDir, "*.NDX"));
                    string tempMasterText = Encoding.GetEncoding(1252).GetString(
                        File.ReadAllBytes(Path.Combine(_fixture.UserRootPath, "MASTER.DBF")));
                    Assert.True(tempMasterText.IndexOf(V40CloneProject, StringComparison.OrdinalIgnoreCase) >= 0,
                        "Clone '" + V40CloneProject + "' must be registered in the temp MASTER.DBF.");

                    // Round-trip second hop: the clone itself exports cleanly.
                    string archive2Path = Path.Combine(archiveDir, V40CloneProject + ".ctz");
                    JObject export2Data = V40RequireData(V40Call(client, "export_project_archive", Args(
                        "project_name", V40CloneProject, "output_path", archive2Path),
                        "export_project_archive(clone)"), "export_project_archive(clone)");
                    Assert.True(File.Exists(archive2Path) && V31Int(export2Data, "file_count") > 0,
                        "Clone re-export must produce a non-empty .ctz.");
                    _output.WriteLine("V40 .ctz round-trip: clone re-export file_count=" + V31Int(export2Data, "file_count") + " OK.");

                    // Brand-new-only guard: same clone name must refuse as duplicate.
                    JObject dupImportEnv = V40Call(client, "import_project_archive", Args(
                        "archive_path", archivePath, "project_name", V40CloneProject),
                        "import_project_archive(duplicate guard)");
                    Assert.False(V31IsOk(dupImportEnv),
                        "Second import into existing '" + V40CloneProject + "' must fail (brand-new-only guard).");
                    Assert.True(V31ErrText(dupImportEnv).IndexOf("duplicate", StringComparison.OrdinalIgnoreCase) >= 0,
                        "Duplicate import must fail with a 'duplicate' error. Verbatim: " + V31ErrText(dupImportEnv));
                    _output.WriteLine("V40 import_project_archive duplicate guard: refused with 'duplicate' as required.");

                    // ---------- Phase 2: minimal startup page (Studio-first lane) ----------
                    // Template discovery (SA blank, V31-proven paired lane).
                    JObject templateData = V40RequireData(V40Call(client, "search_graphics_library", Args(
                        "project_name", V40Project, "kind", "template", "limit", 50), "search(kind=template)"), "search(kind=template)");
                    JArray templateEntries = V31Arr(templateData, "entries");
                    Assert.True(templateEntries != null && templateEntries.Count > 0, "Template search must return real Templates.");
                    JObject chosenTemplate = null;
                    foreach (JToken token in templateEntries)
                    {
                        var e = token as JToken;
                        if (e != null
                            && string.Equals(V31Str(e as JObject, "name"), "blank@-HD1080", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(V31Str(e as JObject, "library"), "situational_awareness", StringComparison.OrdinalIgnoreCase))
                        {
                            chosenTemplate = e as JObject;
                            break;
                        }
                    }

                    if (chosenTemplate == null)
                    {
                        foreach (JToken token in templateEntries)
                        {
                            var e = token as JObject;
                            if (e != null && (V31Str(e, "name") ?? string.Empty).StartsWith("blank@", StringComparison.OrdinalIgnoreCase))
                            {
                                chosenTemplate = e;
                                break;
                            }
                        }
                    }

                    if (chosenTemplate == null) chosenTemplate = templateEntries[0] as JObject;
                    string templateRef = V31Str(chosenTemplate, "library") + "." + V31Str(chosenTemplate, "name");
                    _output.WriteLine("V40 chosen template: '" + templateRef + "'.");

                    bool accepted = _fixture.AttemptStudioVariant();
                    _output.WriteLine("V40 session attempt: accepted=" + accepted + " verified=" + _fixture.LastAttemptVerified + ".");
                    Assert.True(accepted && _fixture.LastAttemptVerified,
                        "Studio-first session did not verify ProjectSelected == '" + V40Project + "'. Outcome: " + _fixture.VariantOutcomeSummary);
                    Assert.True(_fixture.LaunchPairedBuilderAndPoll(),
                        "Paired Builder launch did not verify ProjectSelected == '" + V40Project + "'. Paired: " + _fixture.PairedDiagnostic);

                    JObject createPageEnv = V40Call(client, "create_graphics_page", Args(
                        "project_name", V40Project, "page_name", V40Page, "template_name", templateRef),
                        "create_graphics_page(Main,SA template)");
                    if (!V31IsOk(createPageEnv))
                    {
                        _output.WriteLine("V40 templated page create failed verbatim: " + V31ErrText(createPageEnv)
                            + "; falling back to blank page creation.");
                        createPageEnv = V40Call(client, "create_graphics_page", Args(
                            "project_name", V40Project, "page_name", V40Page),
                            "create_graphics_page(Main,blank fallback)");
                    }

                    V40RequireData(createPageEnv, "create_graphics_page(" + V40Page + ")");
                    _output.WriteLine("V40 create_graphics_page(" + V40Page + ") OK.");

                    // Startup params offline (Studio closed), then pack.
                    _fixture.CloseLaunchedSessionForPack();
                    V40RequireData(V40Call(client, "bulk_upsert_parameters", Args(
                        "project_name", V40Project,
                        "parameters", new List<object>
                        {
                            Args("section", "Page", "name", "Startup", "value", V40Page, "comment", "V40 gate startup page"),
                            Args("section", "MultiMonitors", "name", "StartupPageScreen1", "value", V40Page, "comment", "V40 gate SA screen startup page")
                        }), "bulk_upsert_parameters(Startup)"), "bulk_upsert_parameters(Startup)");

                    JObject packData = V40RequireData(V40Call(client, "pack_project", Args(
                        "project_name", V40Project), "pack_project"), "pack_project");
                    _output.WriteLine("V40 pack_project: removed_records=" + V31Int(packData, "removed_records") + ".");

                    // Compile over the relaunched Studio-first session
                    // (stale-RCW retry, V31/V34 proven pattern).
                    _fixture.RelaunchStudioFirstSession();
                    JObject compileEnv = null;
                    for (int compileAttempt = 1; compileAttempt <= 3; compileAttempt++)
                    {
                        compileEnv = V40Call(client, "compile_project", Args(
                            "project_name", V40Project, "pack_first", false),
                            "compile_project(clean) attempt " + compileAttempt);
                        if (V31IsOk(compileEnv)) break;
                        if (V31ErrText(compileEnv).IndexOf("800706BA", StringComparison.OrdinalIgnoreCase) >= 0 && compileAttempt < 3)
                        {
                            Thread.Sleep(3000);
                            continue;
                        }

                        break;
                    }

                    JObject compileData = V40RequireData(compileEnv, "compile_project(clean)");
                    JArray diagnostics = V31Arr(compileData, "diagnostics");
                    string diagText = diagnostics == null ? "(none)" : diagnostics.ToString(Formatting.None);
                    _output.WriteLine(
                        "V40 compile: success=" + V31Bool(compileData, "success")
                        + ", diagnostics=" + (diagnostics == null ? 0 : diagnostics.Count)
                        + ", verbatim=" + (diagText.Length > 1200 ? diagText.Substring(0, 1200) + "...(truncated)" : diagText) + ".");
                    Assert.True(V31Bool(compileData, "success"), "compile_project must succeed. Diagnostics: " + diagText);
                    if (diagnostics != null)
                    {
                        foreach (JToken token in diagnostics)
                        {
                            var d = token as JObject;
                            string severity = d == null ? null : V31Str(d, "severity");
                            Assert.False(
                                string.Equals(severity, "ERROR", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(severity, "FATAL", StringComparison.OrdinalIgnoreCase),
                                "Compile diagnostic must not be ERROR/FATAL: " + (d == null ? token.ToString(Formatting.None) : d.ToString(Formatting.None)));
                        }
                    }

                    _output.WriteLine("V40 compile verdict: success=true, 0 ERROR/FATAL (asserted).");

                    // ---------- configure_computer_setup (temp ini) ----------
                    _fixture.CloseLaunchedSessionForPack();
                    string iniPath = _fixture.TempIniPathValue;
                    Assert.True(!string.IsNullOrEmpty(iniPath) && File.Exists(iniPath),
                        "Temp sibling Config\\citect.ini must exist for configure_computer_setup. Got: '" + iniPath + "'.");
                    string iniHashDryBefore = FileSha256(iniPath);
                    string iniTextBeforeCfg = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    JObject dryCfg = V40RequireData(V40Call(client, "configure_computer_setup", Args(
                        "project_name", V40Project, "dry_run", true), "configure_computer_setup(dry_run)"),
                        "configure_computer_setup(dry_run)");
                    Assert.Equal(V40Page, V31Str(dryCfg, "startup_page_from_param"));
                    Assert.Equal(iniHashDryBefore, FileSha256(iniPath));
                    _output.WriteLine("V40 configure dry_run left temp ini bytes UNCHANGED (sha256 identical).");
                    JObject liveCfg = V40RequireData(V40Call(client, "configure_computer_setup", Args(
                        "project_name", V40Project, "dry_run", false), "configure_computer_setup(live)"),
                        "configure_computer_setup(live)");
                    Assert.False(string.IsNullOrWhiteSpace(V31Str(liveCfg, "operation_id")));
                    string iniTextAfterCfg = File.ReadAllText(iniPath, Encoding.GetEncoding(1252));
                    if (iniTextBeforeCfg.IndexOf("Startup=OldStalePage", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        Assert.True(iniTextAfterCfg.IndexOf("Startup=OldStalePage", StringComparison.OrdinalIgnoreCase) < 0,
                            "Live configure must remove the stale [Page]Startup=OldStalePage from the temp ini.");
                    }

                    _output.WriteLine("V40 configure live verdict: startup_page_from_param='Main', operation_id='" + V31Str(liveCfg, "operation_id") + "' (stale seed present before=" + (iniTextBeforeCfg.IndexOf("Startup=OldStalePage", StringComparison.OrdinalIgnoreCase) >= 0) + ").");
                    Assert.Equal(masterHashBefore, FileSha256(realMasterPath));
                    Assert.Equal(iniHashBefore, FileSha256(realIniPath));
                    _output.WriteLine("V40 real-file hygiene mid-gate: MASTER.DBF + citect.ini byte-identical so far.");

                    // ---------- Live Runtime commissioning ----------
                    sim.StartV40TempOscillation(false);
                    _output.WriteLine("V40 simulator temp oscillation STARTED (Real_TempC sine 60..95, Bool_PumpFault=0).");
                    List<int> runtimeBefore = _fixture.SnapshotRuntimePids();
                    _output.WriteLine("V40 runtime pids before: [" + string.Join(", ", runtimeBefore.Select(p => p.ToString()).ToArray()) + "].");
                    JObject startEnv = V40Call(client, "runtime_start", Args("project_name", V40Project), "runtime_start");
                    _output.WriteLine(
                        "V40 runtime_start: ok=" + V31IsOk(startEnv)
                        + (V31IsOk(startEnv)
                            ? ", data=" + (startEnv["data"] == null ? "(null)" : startEnv["data"].ToString(Formatting.None))
                            : ", verbatim=" + V31ErrText(startEnv) + "."));

                    bool modalDone = false;
                    try
                    {
                        // Poll until Runtime serves tags and Real_TempC varies.
                        var distinctTemps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        bool serving = false;
                        DateTime deadlineServe = DateTime.UtcNow.AddSeconds(240);
                        string lastDesc = "(none yet)";
                        while (DateTime.UtcNow < deadlineServe && !serving)
                        {
                            List<int> ownedNow = _fixture.SnapshotRuntimePids()
                                .Where(p => !runtimeBefore.Contains(p)).ToList();
                            if (ownedNow.Count > 0 && !modalDone)
                            {
                                modalDone = _fixture.DismissRuntimeDemoModeModal(ownedNow);
                                if (modalDone) _output.WriteLine("V40 demo-mode modal dismissed on OWNED Runtime pid(s).");
                            }

                            Dictionary<string, string> values = V40TryReadTags(client);
                            string desc = V40TagDesc(values);
                            if (!string.Equals(desc, lastDesc, StringComparison.Ordinal))
                            {
                                _output.WriteLine("V40 Runtime poll: " + desc + ".");
                                lastDesc = desc;
                            }

                            if (values != null && values.ContainsKey(V40RealTag) && values.ContainsKey(V40BoolTag))
                            {
                                string tv = values[V40RealTag];
                                if (!string.IsNullOrWhiteSpace(tv)) distinctTemps.Add(tv.Trim());
                                if (distinctTemps.Count >= 3) serving = true;
                            }

                            if (!serving) Thread.Sleep(2000);
                        }

                        Assert.True(serving,
                            "Runtime never served varying Real_TempC (>=3 distinct values) within 240s. Last: "
                            + lastDesc + ". DistinctTemps=" + distinctTemps.Count
                            + ". Simulator requests=" + sim.RequestCount + ". Server stderr tail: " + client.StderrTail());
                        _output.WriteLine("V40 Runtime serving varying Real_TempC (distinct=" + distinctTemps.Count + ").");

                        // Trip BOTH alarms: Bool_PumpFault=1 + Real_TempC=95.
                        sim.SetV40State(true, 95.0, V40OriginalSetpoint);
                        bool alarmsActive = false;
                        JObject alarmsData = null;
                        DateTime deadlineAlarms = DateTime.UtcNow.AddSeconds(180);
                        string lastAlarms = "(none yet)";
                        while (DateTime.UtcNow < deadlineAlarms && !alarmsActive)
                        {
                            List<int> ownedNow = _fixture.SnapshotRuntimePids()
                                .Where(p => !runtimeBefore.Contains(p)).ToList();
                            if (ownedNow.Count > 0 && !modalDone)
                            {
                                modalDone = _fixture.DismissRuntimeDemoModeModal(ownedNow);
                                if (modalDone) _output.WriteLine("V40 demo-mode modal dismissed on OWNED Runtime pid(s).");
                            }

                            JObject listEnv = V40Call(client, "runtime_list_alarms", Args(), "runtime_list_alarms(poll)");
                            if (V31IsOk(listEnv))
                            {
                                alarmsData = V31Obj(listEnv, "data");
                                JArray alarms = V31Arr(alarmsData, "alarms");
                                JObject pumpRow = V40FindAlarmRow(alarms, V40DigAlm);
                                JObject tempRow = V40FindAlarmRow(alarms, V40AnaAlm);
                                lastAlarms = "pump=" + (pumpRow == null ? "(absent)" : pumpRow.ToString(Formatting.None))
                                    + " temp=" + (tempRow == null ? "(absent)" : tempRow.ToString(Formatting.None));
                                alarmsActive = pumpRow != null && tempRow != null
                                    && !string.Equals(V31Str(pumpRow, "state"), "OFF", StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(V31Str(tempRow, "state"), "OFF", StringComparison.OrdinalIgnoreCase);
                            }
                            else
                            {
                                lastAlarms = V31ErrText(listEnv);
                            }

                            if (!alarmsActive) Thread.Sleep(2000);
                        }

                        Assert.True(alarmsActive,
                            "Both alarms never became active within 180s. Last: " + lastAlarms
                            + ". Simulator requests=" + sim.RequestCount + ".");
                        _output.WriteLine("V40 both alarms ACTIVE: " + lastAlarms);

                        // Canonical list readback for the assertions below.
                        JObject listData = V40RequireData(V40Call(client, "runtime_list_alarms", Args(), "runtime_list_alarms"), "runtime_list_alarms");
                        JObject counts = V31Obj(listData, "counts");
                        JArray alarmRows = V31Arr(listData, "alarms");
                        JObject pumpAlarm = V40FindAlarmRow(alarmRows, V40DigAlm);
                        JObject tempAlarm = V40FindAlarmRow(alarmRows, V40AnaAlm);
                        Assert.True(pumpAlarm != null, "runtime_list_alarms must include " + V40DigAlm + ". Rows: " + (alarmRows == null ? "(null)" : alarmRows.ToString(Formatting.None)));
                        Assert.True(tempAlarm != null, "runtime_list_alarms must include " + V40AnaAlm + ". Rows: " + (alarmRows == null ? "(null)" : alarmRows.ToString(Formatting.None)));
                        Assert.True(counts != null && V31Int(counts, "active") >= 2,
                            "runtime_list_alarms counts.active must be >= 2. Counts: " + (counts == null ? "(null)" : counts.ToString(Formatting.None)));
                        foreach (JObject alarmRow in new[] { pumpAlarm, tempAlarm })
                        {
                            string tagName = V31Str(alarmRow, "tag");
                            Assert.Equal("60", V31Str(alarmRow, "category"));
                            Assert.Equal(V40Cluster, V31Str(alarmRow, "cluster"));
                            Assert.False(string.Equals(V31Str(alarmRow, "state"), "OFF", StringComparison.OrdinalIgnoreCase),
                                "Alarm '" + tagName + "' must not be OFF. Row: " + alarmRow.ToString(Formatting.None));
                            Assert.True(V31Int(alarmRow, "state_numeric") != 0,
                                "Alarm '" + tagName + "' must carry a non-zero state_numeric. Row: " + alarmRow.ToString(Formatting.None));
                        }

                        _output.WriteLine(
                            "V40 runtime_list_alarms PROVED: counts=" + counts.ToString(Formatting.None)
                            + " pump[state=" + V31Str(pumpAlarm, "state") + " sn=" + V31Int(pumpAlarm, "state_numeric") + "]"
                            + " temp[state=" + V31Str(tempAlarm, "state") + " sn=" + V31Int(tempAlarm, "state_numeric") + " value=" + V31Str(tempAlarm, "value") + "].");

                        // Ack Alm_PumpFault with readback proof.
                        JObject ackData = V40RequireData(V40Call(client, "runtime_alarm_action", Args(
                            "action", "ack", "tag", V40DigAlm, "cluster", V40Cluster),
                            "runtime_alarm_action(ack " + V40DigAlm + ")"), "runtime_alarm_action(ack)");
                        int ackBefore = V31Int(ackData, "state_numeric_before");
                        int ackAfter = V31Int(ackData, "state_numeric_after");
                        _output.WriteLine(
                            "V40 ack: success=" + V31Bool(ackData, "success")
                            + " state_numeric " + ackBefore + " -> " + ackAfter
                            + " acknowledged=" + V31Bool(ackData, "acknowledged")
                            + " expression='" + V31Str(ackData, "expression") + "'.");
                        Assert.True(V31Bool(ackData, "success"), "runtime_alarm_action ack must succeed. Data: " + ackData.ToString(Formatting.None));
                        // Live evidence (runs 3-4): the Alarm table
                        // readback can lag the ack (417 -> 417 immediate
                        // in run 4 vs 417 -> 177 immediate in run 3) —
                        // the alarm server updates asynchronously after
                        // AlarmAckTag returns 0. Poll for the transition
                        // instead of trusting the single immediate readback.
                        bool ackTransitionSeen = ackAfter != ackBefore || V31Bool(ackData, "acknowledged");
                        int ackPollSn = ackAfter;
                        DateTime deadlineAck = DateTime.UtcNow.AddSeconds(60);
                        while (!ackTransitionSeen && DateTime.UtcNow < deadlineAck)
                        {
                            Thread.Sleep(2000);
                            JObject pollEnv = V40Call(client, "runtime_list_alarms", Args("tag", V40DigAlm), "runtime_list_alarms(ack poll)");
                            if (V31IsOk(pollEnv))
                            {
                                JObject row = V40FindAlarmRow(V31Arr(V31Obj(pollEnv, "data"), "alarms"), V40DigAlm);
                                if (row != null)
                                {
                                    ackPollSn = V31Int(row, "state_numeric");
                                    ackTransitionSeen = ackPollSn != ackBefore || V31Bool(row, "acknowledged");
                                }
                            }
                        }

                        Assert.True(ackTransitionSeen,
                            "Ack must converge to a changed state_numeric or acknowledged=true within 60s (before=" + ackBefore
                            + ", immediate_after=" + ackAfter + ", last_poll=" + ackPollSn + "). Ack data: " + ackData.ToString(Formatting.None));
                        _output.WriteLine("V40 ack transition PROVED: state_numeric " + ackBefore + " -> " + ackPollSn + " (converged).");

                        // Disable then enable Alm_PumpFault (poll readback for the 0x200 bit).
                        JObject disData = V40RequireData(V40Call(client, "runtime_alarm_action", Args(
                            "action", "disable", "tag", V40DigAlm, "cluster", V40Cluster),
                            "runtime_alarm_action(disable " + V40DigAlm + ")"), "runtime_alarm_action(disable)");
                        Assert.True(V31Bool(disData, "success"), "runtime_alarm_action disable must succeed. Data: " + disData.ToString(Formatting.None));
                        bool disabledSeen = false;
                        int disabledSn = -1;
                        DateTime deadlineDis = DateTime.UtcNow.AddSeconds(60);
                        while (DateTime.UtcNow < deadlineDis && !disabledSeen)
                        {
                            JObject pollEnv = V40Call(client, "runtime_list_alarms", Args("tag", V40DigAlm), "runtime_list_alarms(disable poll)");
                            if (V31IsOk(pollEnv))
                            {
                                JObject row = V40FindAlarmRow(V31Arr(V31Obj(pollEnv, "data"), "alarms"), V40DigAlm);
                                if (row != null)
                                {
                                    disabledSn = V31Int(row, "state_numeric");
                                    disabledSeen = V31Bool(row, "disabled") || (disabledSn & 0x200) != 0;
                                }
                            }

                            if (!disabledSeen) Thread.Sleep(2000);
                        }

                        Assert.True(disabledSeen,
                            "Alm_PumpFault must read disabled (0x200 bit) after disable within 60s. Last state_numeric=" + disabledSn
                            + ". Disable data: " + disData.ToString(Formatting.None));
                        _output.WriteLine("V40 disable PROVED: state_numeric=" + disabledSn + " (0x200 bit set).");

                        JObject enData = V40RequireData(V40Call(client, "runtime_alarm_action", Args(
                            "action", "enable", "tag", V40DigAlm, "cluster", V40Cluster),
                            "runtime_alarm_action(enable " + V40DigAlm + ")"), "runtime_alarm_action(enable)");
                        Assert.True(V31Bool(enData, "success"), "runtime_alarm_action enable must succeed. Data: " + enData.ToString(Formatting.None));
                        bool enabledSeen = false;
                        int enabledSn = -1;
                        DateTime deadlineEn = DateTime.UtcNow.AddSeconds(60);
                        while (DateTime.UtcNow < deadlineEn && !enabledSeen)
                        {
                            JObject pollEnv = V40Call(client, "runtime_list_alarms", Args("tag", V40DigAlm), "runtime_list_alarms(enable poll)");
                            if (V31IsOk(pollEnv))
                            {
                                JObject row = V40FindAlarmRow(V31Arr(V31Obj(pollEnv, "data"), "alarms"), V40DigAlm);
                                if (row != null)
                                {
                                    enabledSn = V31Int(row, "state_numeric");
                                    enabledSeen = !V31Bool(row, "disabled") && (enabledSn & 0x200) == 0;
                                }
                            }

                            if (!enabledSeen) Thread.Sleep(2000);
                        }

                        Assert.True(enabledSeen,
                            "Alm_PumpFault must read enabled (0x200 bit cleared) after enable within 60s. Last state_numeric=" + enabledSn
                            + ". Enable data: " + enData.ToString(Formatting.None));
                        _output.WriteLine("V40 enable PROVED: state_numeric=" + enabledSn + " (0x200 bit cleared).");

                        // Trend varying phase: sine again (pump fault held), then freeze 95.
                        sim.StartV40TempOscillation(true);
                        Thread.Sleep(10000);
                        sim.SetV40State(true, 95.0, V40OriginalSetpoint);
                        Thread.Sleep(4000);
                        _output.WriteLine("V40 trend phase: 10s sine (60..95) + freeze 95 sampled before runtime_query_trends.");

                        JObject trendData = V40RequireData(V40Call(client, "runtime_query_trends", Args(
                            "trend_name", V40Trend, "duration_seconds", 60, "sample_period_seconds", 2),
                            "runtime_query_trends"), "runtime_query_trends");
                        JObject trendStats = V31Obj(trendData, "statistics");
                        JArray samples = V31Arr(trendData, "samples");
                        Assert.True(trendStats != null, "runtime_query_trends must return statistics. Data head: "
                            + (trendData.ToString(Formatting.None).Length > 1200 ? trendData.ToString(Formatting.None).Substring(0, 1200) : trendData.ToString(Formatting.None)));
                        Assert.True(V31Int(trendStats, "valid_count") >= 2,
                            "Trend valid_count must be >= 2. Statistics: " + trendStats.ToString(Formatting.None));
                        Assert.True(V31Bool(trendStats, "changed"),
                            "Trend samples must vary (changed=true, sine archived). Statistics: " + trendStats.ToString(Formatting.None));
                        double trendMin = V31Num(trendStats, "min");
                        double trendMax = V31Num(trendStats, "max");
                        double trendAvg = V31Num(trendStats, "avg");
                        // Live evidence (run 3): the 60 s window also
                        // archives the Runtime-startup 0 sample (tag at
                        // init before the first Modbus poll), so the raw
                        // min is 0. Sine proof = valid samples inside the
                        // 60..95 band below, plus changed=true above.
                        Assert.True(trendMin < trendMax,
                            "Trend min must be below max (variation archived). min=" + trendMin + " max=" + trendMax + ".");
                        Assert.True(trendMax >= 90.0 && trendMax <= 100.0,
                            "Trend max must reach the frozen 95 sample (90..100). max=" + trendMax + ".");
                        int inBandCount = 0;
                        if (samples != null)
                        {
                            foreach (JToken token in samples)
                            {
                                var sampleRow = token as JObject;
                                if (sampleRow != null && V31Bool(sampleRow, "valid"))
                                {
                                    double v = V31Num(sampleRow, "value");
                                    if (v >= 55.0 && v <= 100.0) inBandCount++;
                                }
                            }
                        }

                        Assert.True(inBandCount >= 2,
                            "At least 2 valid trend samples must lie in the simulated 60..95 band. In-band=" + inBandCount
                            + ". Statistics: " + trendStats.ToString(Formatting.None));
                        Assert.True(trendAvg >= trendMin && trendAvg <= trendMax,
                            "Trend avg must lie within [min,max]. avg=" + trendAvg + ".");
                        Assert.True(samples != null && samples.Count >= 2, "Trend samples array must hold >= 2 rows.");
                        _output.WriteLine(
                            "V40 trend samples head: first=" + samples[0].ToString(Formatting.None)
                            + " last=" + samples[samples.Count - 1].ToString(Formatting.None) + ".");
                        DateTime previousTs = DateTime.MinValue;
                        foreach (JToken token in samples)
                        {
                            var sample = token as JObject;
                            string tsText = sample == null ? null : V31Str(sample, "timestamp");
                            Assert.False(string.IsNullOrWhiteSpace(tsText), "Each trend sample must carry a timestamp.");
                            // Newtonsoft's client-side JObject.Parse turns
                            // ISO-8601 strings into Date tokens, so V31Str
                            // renders them quoted ("2026-...Z"); strip the
                            // render quotes before parsing (test-side only).
                            string tsClean = tsText.Trim().Trim('"');
                            DateTime ts;
                            DateTimeOffset parsedOffset;
                            long epochSeconds;
                            if (DateTimeOffset.TryParse(tsClean, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out parsedOffset))
                            {
                                ts = parsedOffset.UtcDateTime;
                            }
                            else if (long.TryParse(tsClean, NumberStyles.Integer, CultureInfo.InvariantCulture, out epochSeconds))
                            {
                                ts = DateTimeOffset.FromUnixTimeSeconds(epochSeconds).UtcDateTime;
                            }
                            else
                            {
                                Assert.Fail(
                                    "Trend sample timestamp must be ISO-8601 UTC or epoch seconds. Got: '" + tsText
                                    + "' sample=" + (sample == null ? "(null)" : sample.ToString(Formatting.None)) + ".");
                                ts = DateTime.MinValue;
                            }

                            Assert.True(ts >= previousTs,
                                "Trend samples must be sorted ascending (got " + tsText + " after " + previousTs.ToString("o") + ").");
                            previousTs = ts;
                        }

                        _output.WriteLine(
                            "V40 runtime_query_trends PROVED: valid_count=" + V31Int(trendStats, "valid_count")
                            + " count=" + V31Int(trendStats, "count")
                            + " min=" + trendMin.ToString("0.###", CultureInfo.InvariantCulture)
                            + " max=" + trendMax.ToString("0.###", CultureInfo.InvariantCulture)
                            + " avg=" + trendAvg.ToString("0.###", CultureInfo.InvariantCulture)
                            + " in_band_60_95=" + inBandCount
                            + " samples_sorted_ascending=true.");

                        // ---------- Declarative FAT suite ----------
                        var fatSteps = new List<object>
                        {
                            Args("kind", "write_tag", "tag", V40IntTag, "value", "77"),
                            Args("kind", "assert_tags",
                                "assertions", new List<object> { Args("tag", V40IntTag, "equals", "77") },
                                "timeout_ms", 10000, "poll_interval_ms", 250),
                            Args("kind", "assert_alarms",
                                "filter", Args("state", "active"),
                                "min_count", 2, "contains_tag", V40DigAlm,
                                "timeout_ms", 10000, "poll_interval_ms", 500),
                            Args("kind", "alarm_action", "action", "ack", "tag", V40AnaAlm, "cluster", V40Cluster),
                            Args("kind", "assert_trends", "trend_name", V40Trend,
                                "duration_seconds", 60, "sample_period_seconds", 2,
                                "min_valid_samples", 2,
                                "timeout_ms", 10000, "poll_interval_ms", 1000)
                        };
                        JObject fatData = V40RequireData(V40Call(client, "runtime_run_fat", Args(
                            "suite_name", "V40Commissioning", "project_name", V40Project,
                            "steps", fatSteps, "auto_restore", true,
                            "save_report", Args("format", "both")),
                            "runtime_run_fat"), "runtime_run_fat");
                        JArray fatStepRows = V31Arr(fatData, "steps");
                        _output.WriteLine(
                            "V40 runtime_run_fat: passed=" + V31Bool(fatData, "passed")
                            + " total=" + V31Int(fatData, "total_steps")
                            + " passed_steps=" + V31Int(fatData, "passed_steps")
                            + " failed_steps=" + V31Int(fatData, "failed_steps")
                            + " steps=" + (fatStepRows == null ? "(null)" : fatStepRows.ToString(Formatting.None)) + ".");
                        Assert.True(V31Bool(fatData, "passed"),
                            "FAT suite must pass. Data: " + fatData.ToString(Formatting.None));
                        Assert.True(fatStepRows != null && fatStepRows.Count == fatSteps.Count,
                            "FAT must report one row per step (" + fatSteps.Count + ").");
                        foreach (JToken token in fatStepRows)
                        {
                            var stepRow = token as JObject;
                            Assert.True(stepRow != null
                                && string.Equals(V31Str(stepRow, "status"), "passed", StringComparison.OrdinalIgnoreCase),
                                "Every FAT step must pass. Row: " + (stepRow == null ? "(null)" : stepRow.ToString(Formatting.None)));
                        }

                        JArray restored = V31Arr(fatData, "restored_tags");
                        Assert.True(restored != null, "FAT must return restored_tags (auto_restore=true).");
                        JObject restoredRow = null;
                        foreach (JToken token in restored)
                        {
                            var r = token as JObject;
                            if (r != null && string.Equals(V31Str(r, "tag"), V40IntTag, StringComparison.OrdinalIgnoreCase))
                            {
                                restoredRow = r;
                                break;
                            }
                        }

                        Assert.True(restoredRow != null,
                            "restored_tags must contain Int_Setpoint. Rows: " + restored.ToString(Formatting.None));
                        Assert.True(V31Bool(restoredRow, "restored_ok"),
                            "Int_Setpoint restore must report restored_ok=true. Row: " + restoredRow.ToString(Formatting.None));
                        _output.WriteLine(
                            "V40 FAT auto-restore: tag=Int_Setpoint original='" + V31Str(restoredRow, "original_value")
                            + "' restored_ok=true.");

                        // Immediate readback: the tag really returned to its original value.
                        bool restoredReadback = false;
                        DateTime deadlineRestore = DateTime.UtcNow.AddSeconds(60);
                        string lastRestoreDesc = "(none yet)";
                        while (DateTime.UtcNow < deadlineRestore && !restoredReadback)
                        {
                            Dictionary<string, string> values = V40TryReadTags(client);
                            lastRestoreDesc = V40TagDesc(values);
                            restoredReadback = V40TagNear(values, V40IntTag, V40OriginalSetpoint, 0.5);
                            if (!restoredReadback) Thread.Sleep(2000);
                        }

                        Assert.True(restoredReadback,
                            "Int_Setpoint must read back its original value " + V40OriginalSetpoint
                            + " after FAT auto-restore within 60s. Last: " + lastRestoreDesc + ".");
                        _output.WriteLine("V40 FAT restore readback PROVED: Int_Setpoint=" + V40OriginalSetpoint + " again.");

                        // Saved reports: both formats, outside the Project dir.
                        JObject savedReports = V31Obj(fatData, "saved_reports");
                        Assert.True(savedReports != null, "FAT must return saved_reports (save_report format=both).");
                        string jsonReportPath = V31Str(savedReports, "json");
                        string mdReportPath = V31Str(savedReports, "markdown");
                        Assert.False(string.IsNullOrWhiteSpace(jsonReportPath), "saved_reports.json path missing. Got: " + savedReports.ToString(Formatting.None));
                        Assert.False(string.IsNullOrWhiteSpace(mdReportPath), "saved_reports.markdown path missing. Got: " + savedReports.ToString(Formatting.None));
                        Assert.True(File.Exists(jsonReportPath), "JSON FAT report must exist: " + jsonReportPath);
                        Assert.True(File.Exists(mdReportPath), "Markdown FAT report must exist: " + mdReportPath);
                        string projectFull = Path.GetFullPath(_fixture.ProjectDirectoryPath)
                            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        foreach (string reportPath in new[] { jsonReportPath, mdReportPath })
                        {
                            string full = Path.GetFullPath(reportPath);
                            Assert.False(full.StartsWith(projectFull, StringComparison.OrdinalIgnoreCase),
                                "FAT report must reside OUTSIDE the Project directory. Got: " + full);
                            Assert.True(new FileInfo(full).Length > 0, "FAT report must be non-empty: " + full);
                        }

                        JObject jsonReport = JObject.Parse(File.ReadAllText(jsonReportPath));
                        Assert.True(V31Bool(jsonReport, "passed"),
                            "Saved JSON FAT report must record passed=true. Head: "
                            + (File.ReadAllText(jsonReportPath).Length > 600
                                ? File.ReadAllText(jsonReportPath).Substring(0, 600)
                                : File.ReadAllText(jsonReportPath)));
                        string mdReport = File.ReadAllText(mdReportPath);
                        Assert.True(mdReport.IndexOf("V40Commissioning", StringComparison.OrdinalIgnoreCase) >= 0,
                            "Markdown FAT report must name the suite. Head: "
                            + (mdReport.Length > 600 ? mdReport.Substring(0, 600) : mdReport));
                        _output.WriteLine(
                            "V40 FAT reports PROVED outside Project: json='" + jsonReportPath + "' markdown='" + mdReportPath + "'.");
                    }
                    finally
                    {
                        try
                        {
                            JObject stopEnv = V40Call(client, "runtime_stop", Args("project_name", V40Project), "runtime_stop");
                            _output.WriteLine("V40 runtime_stop verdict: ok=" + V31IsOk(stopEnv)
                                + (V31IsOk(stopEnv) ? string.Empty : " verbatim=" + V31ErrText(stopEnv)) + ".");
                        }
                        catch (Exception ex)
                        {
                            _output.WriteLine("V40 runtime_stop threw (teardown backstop follows): " + ex.GetType().Name + ": " + ex.Message);
                        }

                        _fixture.TeardownRuntimeProcesses(runtimeBefore);
                        List<int> runtimeAfter = _fixture.SnapshotRuntimePids();
                        _output.WriteLine(
                            "V40 runtime pids after teardown: [" + string.Join(", ", runtimeAfter.Select(p => p.ToString()).ToArray()) + "].");
                        Assert.True(new HashSet<int>(runtimeAfter).SetEquals(runtimeBefore),
                            "Runtime teardown must leave exactly the before-set.");
                    }
                }

                _output.WriteLine("V40 simulator total Modbus requests served: " + sim.RequestCount + ".");
            }

            string masterHashAfter = FileSha256(realMasterPath);
            string iniHashAfter = FileSha256(realIniPath);
            _output.WriteLine("V40 real MASTER.DBF sha256(after)=" + masterHashAfter + " (unchanged=" + (masterHashAfter == masterHashBefore) + ").");
            _output.WriteLine("V40 real citect.ini sha256(after)=" + iniHashAfter + " (unchanged=" + (iniHashAfter == iniHashBefore) + ").");
            Assert.Equal(masterHashBefore, masterHashAfter);
            Assert.Equal(iniHashBefore, iniHashAfter);

            List<string> citectAfter = V32SnapshotCitectPids();
            _output.WriteLine("V40 Citect processes after: [" + string.Join(", ", citectAfter.ToArray()) + "] (before: [" + string.Join(", ", citectBefore.ToArray()) + "]).");
            Assert.True(new HashSet<string>(citectAfter, StringComparer.OrdinalIgnoreCase).SetEquals(citectBefore),
                "Citect process after-set must equal the before-set.");
            Assert.Empty(citectAfter);

            if (pumpSimNameBefore != null)
            {
                using (Process pumpSim = Process.GetProcessById(pumpSimPid))
                {
                    Assert.Equal(pumpSimNameBefore, pumpSim.ProcessName);
                    Assert.Equal(pumpSimStartBefore, pumpSim.StartTime);
                }

                _output.WriteLine("V40 pump simulator pid 9904 untouched (same process name + start time).");
            }

            _output.WriteLine("V40 gate complete: 65 tools, canonical I/O import dry-run+live, find_tag_references, audit clean with induced defect caught & fixed, .ctz export/import round-trip + duplicate guard, 0-error compile, live alarms (list/ack/disable/enable), trend query, FAT suite with auto-restore + out-of-Project reports — all proved.");
        }

        private static bool V31NameContains(string name, params string[] tokens)
        {
            string lowered = (name ?? string.Empty).ToLowerInvariant();
            foreach (string token in tokens)
            {
                if (lowered.IndexOf(token, StringComparison.Ordinal) >= 0) return true;
            }

            return false;
        }

        private static string V31SymbolStem(string name)
        {
            string s = (name ?? string.Empty).Trim().ToLowerInvariant();
            foreach (string suffix in new[] { "_off", "-off", "_on", "-on", "_grey", "_gray", "_green", "_red", "_closed", "_open", "_stop", "_run", "off", "on" })
            {
                if (s.EndsWith(suffix, StringComparison.Ordinal))
                {
                    s = s.Substring(0, s.Length - suffix.Length).TrimEnd('_', '-');
                    break;
                }
            }

            return s;
        }

        /// <summary>Ranked (offLibrary, offName, onLibrary, onName) Symbol
        /// pairs for the Symbol Set: same-library off-like/on-like pairs
        /// first (shared stems boosted), then any distinct same-library
        /// pair. Pure ranking over search results — the placement loop is
        /// the live proof.</summary>
        private static List<Tuple<string, string, string, string>> V31RankSymbolPairs(List<JObject> pool)
        {
            var scored = new List<Tuple<int, Tuple<string, string, string, string>>>();
            var byLibrary = new Dictionary<string, List<JObject>>(StringComparer.OrdinalIgnoreCase);
            foreach (JObject entry in pool)
            {
                string library = V31Str(entry, "library");
                if (string.IsNullOrWhiteSpace(library)) continue;
                List<JObject> group;
                if (!byLibrary.TryGetValue(library, out group))
                {
                    group = new List<JObject>();
                    byLibrary[library] = group;
                }

                group.Add(entry);
            }

            foreach (KeyValuePair<string, List<JObject>> groupPair in byLibrary)
            {
                string library = groupPair.Key;
                List<JObject> group = groupPair.Value;
                if (group.Count < 2) continue;
                var offs = group.Where(e => V31NameContains(V31Str(e, "name"), "off", "stop", "closed", "grey", "gray", "red")).ToList();
                var ons = group.Where(e => V31NameContains(V31Str(e, "name"), "_on", "-on", "run", "open", "green")).ToList();
                foreach (JObject off in offs)
                {
                    foreach (JObject on in ons)
                    {
                        string offName = V31Str(off, "name");
                        string onName = V31Str(on, "name");
                        if (string.Equals(offName, onName, StringComparison.OrdinalIgnoreCase)) continue;
                        int score = 10;
                        if (string.Equals(V31SymbolStem(offName), V31SymbolStem(onName), StringComparison.Ordinal)) score += 5;
                        scored.Add(Tuple.Create(score, Tuple.Create(library, offName, library, onName)));
                    }
                }

                // Fallback distinct pairs within this library (score 1).
                for (int i = 0; i < group.Count; i++)
                {
                    for (int j = i + 1; j < group.Count; j++)
                    {
                        string a = V31Str(group[i], "name");
                        string b = V31Str(group[j], "name");
                        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) continue;
                        scored.Add(Tuple.Create(1, Tuple.Create(library, a, library, b)));
                    }
                }
            }

            return scored
                .OrderByDescending(s => s.Item1)
                .Select(s => s.Item2)
                .ToList();
        }

        /// <summary>Ticket #48 in-process Modbus TCP PLC simulator
        /// (ephemeral 127.0.0.1 port): FC01/FC02 coils, FC03/FC04 holding
        /// registers (INT Tank_Level at wire offset 0 = Citect 40001),
        /// FC05/FC06/FC15/FC16 writes. Coil wire offset 0 = Citect 00001
        /// (Pump_Run DIGITAL). State flips are programmatic. Modbus
        /// exceptions use standard codes; unknown unit ids are echoed
        /// (tolerant — Citect MODNET sends the configured ADDR).</summary>
        private sealed class V31ModbusSimulator : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly Thread _acceptThread;
            private readonly List<TcpClient> _clients = new List<TcpClient>();
            private readonly object _clientGate = new object();
            private readonly object _stateGate = new object();
            private volatile bool _stopped;
            private bool _pumpOn;
            private int _tankLevel;
            private int _reactorTemp;
            private int _requestCount;
            // Ticket #61 (V3.3 live trend gate): optional continuous wave
            // mode so the Citect Trend Server accumulates VISIBLE changing
            // samples at SAMPLEPER. Level = 50 + 35*sin(2*pi*t/12s),
            // Pressure = 50 + 35*cos(2*pi*t/12s) (phase-shifted twin curve).
            private bool _oscillate;
            private DateTime _oscStartUtc;
            // Ticket #67 (V3.4 gate): frozen scripted state for the
            // two-state Runtime proof (alarm/cmd coils + setpoint reg).
            private bool _alarmOn;
            private bool _cmdOn;
            private int _setpoint;
            // Ticket #75 (V4.0 gate): commissioning state — Real_TempC as a
            // CDAB float32 at wire regs 10-11 (Citect 40011), Int_Setpoint
            // INT at wire reg 14 (Citect 40015). Coil 0 (_pumpOn) doubles
            // as Bool_PumpFault. Temp sine mode varies 60..95 degC.
            private double _tempC;
            private bool _tempOscillate;
            private DateTime _tempOscStartUtc;
            private int _setpointV40;

            public V31ModbusSimulator(bool pumpOn, int tankLevel)
                : this(pumpOn, tankLevel, 0)
            {
            }

            /// <summary>Ticket #55: three-value state (Reactor_Temp at wire
            /// offset 1 = Citect 40002) for the V3.2 design gate.</summary>
            public V31ModbusSimulator(bool pumpOn, int tankLevel, int reactorTemp)
            {
                _pumpOn = pumpOn;
                _tankLevel = tankLevel;
                _reactorTemp = reactorTemp;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _acceptThread = new Thread(AcceptLoop);
                _acceptThread.IsBackground = true;
                _acceptThread.Start();
            }

            public int Port { get; private set; }

            public int RequestCount { get { return _requestCount; } }

            public void SetState(bool pumpOn, int tankLevel)
            {
                lock (_stateGate)
                {
                    _pumpOn = pumpOn;
                    _tankLevel = tankLevel;
                }
            }

            /// <summary>Ticket #55 three-value flip (pump / tank / reactor).</summary>
            public void SetState(bool pumpOn, int tankLevel, int reactorTemp)
            {
                lock (_stateGate)
                {
                    _pumpOn = pumpOn;
                    _tankLevel = tankLevel;
                    _reactorTemp = reactorTemp;
                }
            }

            /// <summary>Ticket #61: start the continuous wave (see
            /// <c>_oscillate</c>) used to prove live plotted Trend Object
            /// curves at Runtime (ADR-0022 Probe 3 wait/sample behaviour).</summary>
            public void StartOscillation()
            {
                lock (_stateGate)
                {
                    _oscillate = true;
                    _oscStartUtc = DateTime.UtcNow;
                }
            }

            /// <summary>Ticket #61: flip only the pump coil (wave values untouched).</summary>
            public void SetPumpOn(bool on)
            {
                lock (_stateGate) _pumpOn = on;
            }

            /// <summary>Ticket #67: freeze the simulator at exact scripted
            /// V3.4 values (oscillation off): pump coil 0, alarm coil 1,
            /// cmd coil 2, Level reg 40001, Pressure reg 40002 (the
            /// reactor-temp slot), Setpoint reg 40003.</summary>
            public void SetV34State(bool pump, bool cmd, bool alarm, int level, int pressure, int setpoint)
            {
                lock (_stateGate)
                {
                    _oscillate = false;
                    _pumpOn = pump;
                    _cmdOn = cmd;
                    _alarmOn = alarm;
                    _tankLevel = level;
                    _reactorTemp = pressure;
                    _setpoint = setpoint;
                }
            }

            /// <summary>Ticket #75 (V4.0 gate): freeze the commissioning
            /// state — Bool_PumpFault coil 0, Real_TempC (degC, CDAB float
            /// at wire regs 10-11 = 40011), Int_Setpoint INT at wire reg
            /// 14 (= 40015). All continuous oscillations off.</summary>
            public void SetV40State(bool pumpFault, double tempC, int setpoint)
            {
                lock (_stateGate)
                {
                    _oscillate = false;
                    _tempOscillate = false;
                    _pumpOn = pumpFault;
                    _tempC = tempC;
                    _setpointV40 = setpoint;
                }
            }

            /// <summary>Ticket #75: Real_TempC sine 60..95 degC
            /// (77.5 + 17.5*sin(2*pi*t/12s)) so the 2 s periodic Trend
            /// Tag archives non-constant samples; Bool_PumpFault coil
            /// set explicitly.</summary>
            public void StartV40TempOscillation(bool pumpFault)
            {
                lock (_stateGate)
                {
                    _oscillate = false;
                    _tempOscillate = true;
                    _tempOscStartUtc = DateTime.UtcNow;
                    _pumpOn = pumpFault;
                }
            }

            private double TempCNow()
            {
                lock (_stateGate)
                {
                    if (!_tempOscillate) return _tempC;
                    double t = DateTime.UtcNow.Subtract(_tempOscStartUtc).TotalSeconds;
                    return 77.5 + 17.5 * Math.Sin(2.0 * Math.PI * t / 12.0);
                }
            }

            private int SetpointV40Now()
            {
                lock (_stateGate) return _setpointV40;
            }

            private int OscillatedValue(bool sinePhase)
            {
                double t = DateTime.UtcNow.Subtract(_oscStartUtc).TotalSeconds;
                double angle = 2.0 * Math.PI * t / 12.0;
                double v = sinePhase ? Math.Sin(angle) : Math.Cos(angle);
                int iv = (int)Math.Round(50.0 + 35.0 * v);
                if (iv < 0) iv = 0;
                if (iv > 100) iv = 100;
                return iv;
            }

            private bool PumpOnNow()
            {
                lock (_stateGate) return _pumpOn;
            }

            private int TankLevelNow()
            {
                lock (_stateGate) return _oscillate ? OscillatedValue(true) : _tankLevel;
            }

            private int ReactorTempNow()
            {
                lock (_stateGate) return _oscillate ? OscillatedValue(false) : _reactorTemp;
            }

            private void SetPump(bool on, int? level)
            {
                lock (_stateGate)
                {
                    _pumpOn = on;
                    if (level.HasValue) _tankLevel = level.Value;
                }
            }

            private void SetPumpTankReactor(bool on, int? level, int? reactor)
            {
                lock (_stateGate)
                {
                    _pumpOn = on;
                    if (level.HasValue) _tankLevel = level.Value;
                    if (reactor.HasValue) _reactorTemp = reactor.Value;
                }
            }

            private void AcceptLoop()
            {
                while (!_stopped)
                {
                    TcpClient client;
                    try
                    {
                        client = _listener.AcceptTcpClient();
                    }
                    catch
                    {
                        break;
                    }

                    lock (_clientGate) _clients.Add(client);
                    var thread = new Thread(delegate () { Serve(client); });
                    thread.IsBackground = true;
                    thread.Start();
                }
            }

            private static byte[] ReadExactly(NetworkStream stream, int count)
            {
                var buffer = new byte[count];
                int offset = 0;
                while (offset < count)
                {
                    int read = stream.Read(buffer, offset, count - offset);
                    if (read <= 0) return null;
                    offset += read;
                }

                return buffer;
            }

            private static int ReadBe16(byte[] bytes, int offset)
            {
                return (bytes[offset] << 8) | bytes[offset + 1];
            }

            private static void WriteBe16(byte[] bytes, int offset, int value)
            {
                bytes[offset] = (byte)((value >> 8) & 0xFF);
                bytes[offset + 1] = (byte)(value & 0xFF);
            }

            private static byte[] Frame(int txn, byte unit, byte[] body)
            {
                var frame = new byte[7 + body.Length];
                WriteBe16(frame, 0, txn);
                WriteBe16(frame, 2, 0);
                WriteBe16(frame, 4, body.Length + 1);
                frame[6] = unit;
                Array.Copy(body, 0, frame, 7, body.Length);
                return frame;
            }

            private static byte[] ExceptionFrame(int txn, byte unit, byte function, byte code)
            {
                return Frame(txn, unit, new[] { (byte)(function | 0x80), code });
            }

            private byte[] Answer(byte[] frame)
            {
                Interlocked.Increment(ref _requestCount);
                if (frame.Length < 8) return null;
                int txn = ReadBe16(frame, 0);
                byte unit = frame[6];
                byte function = frame[7];
                int bodyLength = frame.Length - 8;
                var body = new byte[bodyLength];
                if (bodyLength > 0) Array.Copy(frame, 8, body, 0, bodyLength);

                switch (function)
                {
                    case 0x01: // Read Coils
                    case 0x02: // Read Discrete Inputs
                        {
                            if (body.Length < 4) return ExceptionFrame(txn, unit, function, 0x03);
                            int start = ReadBe16(body, 0);
                            int qty = ReadBe16(body, 2);
                            if (qty == 0 || qty > 2000) return ExceptionFrame(txn, unit, function, 0x03);
                            var packed = new byte[(qty + 7) / 8];
                            bool pump = PumpOnNow();
                            bool alarm;
                            bool cmd;
                            lock (_stateGate)
                            {
                                alarm = _alarmOn;
                                cmd = _cmdOn;
                            }

                            for (int i = 0; i < qty; i++)
                            {
                                // #67 coils: 0=pump (legacy), 1=alarm, 2=cmd.
                                bool on = start + i == 0 && pump
                                    || start + i == 1 && alarm
                                    || start + i == 2 && cmd;
                                if (on) packed[i / 8] |= (byte)(1 << (i % 8));
                            }

                            var reply = new byte[2 + packed.Length];
                            reply[0] = function;
                            reply[1] = (byte)packed.Length;
                            Array.Copy(packed, 0, reply, 2, packed.Length);
                            return Frame(txn, unit, reply);
                        }

                    case 0x03: // Read Holding Registers
                    case 0x04: // Read Input Registers
                        {
                            if (body.Length < 4) return ExceptionFrame(txn, unit, function, 0x03);
                            int start = ReadBe16(body, 0);
                            int qty = ReadBe16(body, 2);
                            if (qty == 0 || qty > 125) return ExceptionFrame(txn, unit, function, 0x03);
                            int level = TankLevelNow();
                            int reactor = ReactorTempNow();
                            int setpoint;
                            lock (_stateGate) setpoint = _setpoint;
                            // Ticket #75 (V4.0 gate): CDAB float32 pair for
                            // Real_TempC at wire regs 10-11 (40011) — low
                            // word first (MODNET-native CDAB) — and the
                            // INT Int_Setpoint at wire reg 14 (40015).
                            int tempBits = BitConverter.ToInt32(
                                BitConverter.GetBytes((float)TempCNow()), 0);
                            int tempLo = tempBits & 0xFFFF;
                            int tempHi = (tempBits >> 16) & 0xFFFF;
                            int setpointV40 = SetpointV40Now();
                            var reply = new byte[2 + qty * 2];
                            reply[0] = function;
                            reply[1] = (byte)(qty * 2);
                            for (int i = 0; i < qty; i++)
                            {
                                // Wire offset 0 = 40001 Tank_Level; offset 1 = 40002 Reactor_Temp (#55);
                                // offset 2 = 40003 Setpoint (#67 V3.4 gate frozen state);
                                // offsets 10-11 = 40011 Real_TempC CDAB float (#75);
                                // offset 14 = 40015 Int_Setpoint INT (#75).
                                int value = start + i == 0 ? level & 0xFFFF
                                    : start + i == 1 ? reactor & 0xFFFF
                                    : start + i == 2 ? setpoint & 0xFFFF
                                    : start + i == 10 ? tempLo
                                    : start + i == 11 ? tempHi
                                    : start + i == 14 ? setpointV40 & 0xFFFF : 0;
                                WriteBe16(reply, 2 + i * 2, value);
                            }

                            return Frame(txn, unit, reply);
                        }

                    case 0x05: // Write Single Coil
                        {
                            if (body.Length < 4) return ExceptionFrame(txn, unit, function, 0x03);
                            int addr = ReadBe16(body, 0);
                            int value = ReadBe16(body, 2);
                            if (value != 0x0000 && value != 0xFF00) return ExceptionFrame(txn, unit, function, 0x03);
                            if (addr == 0) SetPump(value == 0xFF00, null);
                            else if (addr == 1) { lock (_stateGate) _alarmOn = value == 0xFF00; }
                            else if (addr == 2) { lock (_stateGate) _cmdOn = value == 0xFF00; }
                            var reply = new byte[5];
                            reply[0] = function;
                            Array.Copy(body, 0, reply, 1, 4);
                            return Frame(txn, unit, reply);
                        }

                    case 0x06: // Write Single Register
                        {
                            if (body.Length < 4) return ExceptionFrame(txn, unit, function, 0x03);
                            int addr = ReadBe16(body, 0);
                            int value = ReadBe16(body, 2);
                            if (addr == 0) SetPump(PumpOnNow(), (short)value);
                            else if (addr == 1) SetPumpTankReactor(PumpOnNow(), null, (short)value);
                            else if (addr == 14) { lock (_stateGate) _setpointV40 = (short)value; }
                            var reply = new byte[5];
                            reply[0] = function;
                            Array.Copy(body, 0, reply, 1, 4);
                            return Frame(txn, unit, reply);
                        }

                    case 0x0F: // Write Multiple Coils
                        {
                            if (body.Length < 6) return ExceptionFrame(txn, unit, function, 0x03);
                            int addr = ReadBe16(body, 0);
                            int qty = ReadBe16(body, 2);
                            int byteCount = body[4];
                            if (qty == 0 || qty > 1968 || byteCount != (qty + 7) / 8 || body.Length < 5 + byteCount)
                            {
                                return ExceptionFrame(txn, unit, function, 0x03);
                            }

                            if (addr <= 0 && 0 < addr + qty)
                            {
                                bool on = (body[5] & 0x01) != 0;
                                SetPump(on, null);
                            }

                            var reply = new byte[5];
                            reply[0] = function;
                            WriteBe16(reply, 1, addr);
                            WriteBe16(reply, 3, qty);
                            return Frame(txn, unit, reply);
                        }

                    case 0x10: // Write Multiple Registers
                        {
                            if (body.Length < 6) return ExceptionFrame(txn, unit, function, 0x03);
                            int addr = ReadBe16(body, 0);
                            int qty = ReadBe16(body, 2);
                            int byteCount = body[4];
                            if (qty == 0 || qty > 123 || byteCount != qty * 2 || body.Length < 5 + byteCount)
                            {
                                return ExceptionFrame(txn, unit, function, 0x03);
                            }

                            if (addr <= 0 && 0 < addr + qty)
                            {
                                int value = ReadBe16(body, 5);
                                SetPump(PumpOnNow(), (short)value);
                            }

                            if (addr <= 1 && 1 < addr + qty)
                            {
                                int value = ReadBe16(body, 5 + (1 - addr) * 2);
                                SetPumpTankReactor(PumpOnNow(), null, (short)value);
                            }

                            // Ticket #75: Int_Setpoint at wire reg 14 (40015)
                            // via FC16 (FAT write_tag + auto-restore land here).
                            if (addr <= 14 && 14 < addr + qty)
                            {
                                lock (_stateGate)
                                {
                                    _setpointV40 = (short)ReadBe16(body, 5 + (14 - addr) * 2);
                                }
                            }

                            var reply = new byte[5];
                            reply[0] = function;
                            WriteBe16(reply, 1, addr);
                            WriteBe16(reply, 3, qty);
                            return Frame(txn, unit, reply);
                        }

                    default:
                        return ExceptionFrame(txn, unit, function, 0x01);
                }
            }

            private void Serve(TcpClient client)
            {
                try
                {
                    using (client)
                    {
                        NetworkStream stream = client.GetStream();
                        while (!_stopped)
                        {
                            byte[] header = ReadExactly(stream, 7);
                            if (header == null) break;
                            int length = ReadBe16(header, 4);
                            if (length < 1) break;
                            byte[] rest = ReadExactly(stream, length - 1);
                            if (rest == null) break;
                            var frame = new byte[7 + rest.Length];
                            Array.Copy(header, 0, frame, 0, 7);
                            Array.Copy(rest, 0, frame, 7, rest.Length);
                            byte[] reply = Answer(frame);
                            if (reply == null) break;
                            stream.Write(reply, 0, reply.Length);
                            stream.Flush();
                        }
                    }
                }
                catch
                {
                    // Client dropped / listener stopped: close quietly.
                }
                finally
                {
                    lock (_clientGate) _clients.Remove(client);
                }
            }

            public void Dispose()
            {
                _stopped = true;
                try { _listener.Stop(); } catch { }
                lock (_clientGate)
                {
                    foreach (TcpClient client in _clients)
                    {
                        try { client.Close(); } catch { }
                    }

                    _clients.Clear();
                }

                try { _acceptThread.Join(2000); } catch { }
            }
        }

        private Dictionary<string, object> CompileLiveV3(string label)
        {
            ToolResult compile = _fixture.Call("compile_project", Args(
                "project_name", "ValveDemoV3", "pack_first", false));
            Dictionary<string, object> data = _fixture.RequireBuilderOk(compile, "compile_project(" + label + ")");
            List<object> diagnostics = Assert.IsType<List<object>>(data["diagnostics"]);
            _output.WriteLine(
                "V3 compile [" + label + "]: success=" + (bool)data["success"]
                + ", diagnostics=" + diagnostics.Count
                + ", raw_head='" + Head(Convert.ToString(data["raw_text"]) ?? string.Empty, 200) + "'."
                + " diagnostics_verbatim: " + DescribeAllDiagnosticRows(diagnostics) + ".");
            return data;
        }

        private void AssertCleanCompileV3(Dictionary<string, object> data, string label)
        {
            List<object> diagnostics = Assert.IsType<List<object>>(data["diagnostics"]);
            Assert.True((bool)data["success"],
                "Compile [" + label + "] must succeed. Diagnostics: " + DescribeAllDiagnosticRows(diagnostics));
            Assert.DoesNotContain(diagnostics, HasBlockingSeverity);
        }

        private static List<string> V3ChangeTuples(List<Dictionary<string, object>> changes)
        {
            return changes.Select(c =>
                Convert.ToString(c["section"]) + "|" + Convert.ToString(c["key"]) + "|"
                + (Convert.ToString(c["before"]) ?? "(absent)") + "->"
                + (Convert.ToString(c["after"]) ?? "(removed)")).ToList();
        }

        private void AssertMtimeAdvanced(DateTime? before, DateTime? after, string label)
        {
            bool advanced = after.HasValue && (!before.HasValue || after.Value > before.Value);
            _output.WriteLine(
                "Errlog.dbf mtime (" + label + "): " + FormatMtime(before) + " -> " + FormatMtime(after)
                + ", advanced=" + advanced + ".");
            Assert.True(advanced,
                "Errlog.dbf mtime must advance on the " + label + " (compiler ran and rewrote diagnostics).");
        }

        private static string FormatMtime(DateTime? value)
        {
            return value.HasValue ? value.Value.ToString("o") : "(absent)";
        }

        private static string Head(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            string head = text.Length > maxChars ? text.Substring(0, maxChars) : text;
            return head.Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string DescribeCompileData(Dictionary<string, object> compileData)
        {
            List<object> diagnostics = Assert.IsType<List<object>>(compileData["diagnostics"]);
            string raw = Convert.ToString(compileData["raw_text"]) ?? string.Empty;
            return "success=" + (bool)compileData["success"]
                + ", diagnostics=" + DescribeDiagnosticRows(diagnostics)
                + ", raw_head='" + Head(raw, 400) + "'";
        }

        private static string DescribeAllDiagnosticRows(List<object> diagnostics)
        {
            var parts = new List<string>();
            foreach (object row in diagnostics)
            {
                var dict = row as Dictionary<string, object>;
                if (dict == null)
                {
                    parts.Add(Convert.ToString(row));
                    continue;
                }

                parts.Add(string.Join("|", new[]
                {
                    "severity=" + Convert.ToString(DictValue(dict, "severity")),
                    "code=" + Convert.ToString(DictValue(dict, "code")),
                    "table=" + Convert.ToString(DictValue(dict, "table")),
                    "record=" + Convert.ToString(DictValue(dict, "record")),
                    "field=" + Convert.ToString(DictValue(dict, "field")),
                    "message=" + Convert.ToString(DictValue(dict, "message")),
                    "context=" + Convert.ToString(DictValue(dict, "context"))
                }));
            }

            return parts.Count == 0 ? "(none)" : string.Join(" ;; ", parts.ToArray());
        }

        private static string DescribeDiagnosticRows(List<object> diagnostics)
        {
            var parts = new List<string>();
            foreach (object row in diagnostics.Take(5))
            {
                var dict = row as Dictionary<string, object>;
                if (dict == null)
                {
                    parts.Add(Convert.ToString(row));
                    continue;
                }

                parts.Add(string.Join("|", new[]
                {
                    "severity=" + Convert.ToString(DictValue(dict, "severity")),
                    "code=" + Convert.ToString(DictValue(dict, "code")),
                    "table=" + Convert.ToString(DictValue(dict, "table")),
                    "record=" + Convert.ToString(DictValue(dict, "record")),
                    "field=" + Convert.ToString(DictValue(dict, "field")),
                    "message=" + Convert.ToString(DictValue(dict, "message")),
                    "context=" + Convert.ToString(DictValue(dict, "context"))
                }));
            }

            return parts.Count == 0 ? "(none)" : string.Join(" ;; ", parts.ToArray());
        }

        private static object DictValue(Dictionary<string, object> dict, string key)
        {
            object value;
            return dict != null && dict.TryGetValue(key, out value) ? value : null;
        }

        private static bool HasBlockingSeverity(object row)
        {
            var dict = row as Dictionary<string, object>;
            if (dict == null)
            {
                return false;
            }

            string severity = Convert.ToString(DictValue(dict, "severity")) ?? string.Empty;
            return string.Equals(severity, "ERROR", StringComparison.OrdinalIgnoreCase)
                || string.Equals(severity, "FATAL", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Stable identity of a diagnostic row for baseline-vs-induced set comparison (Phase N).</summary>
        private static string DiagnosticKeyOf(object row)
        {
            var dict = row as Dictionary<string, object>;
            if (dict == null)
            {
                return Convert.ToString(row);
            }

            return string.Join("|", new[]
            {
                Convert.ToString(DictValue(dict, "code")),
                Convert.ToString(DictValue(dict, "table")),
                Convert.ToString(DictValue(dict, "record")),
                Convert.ToString(DictValue(dict, "field")),
                Convert.ToString(DictValue(dict, "message")),
                Convert.ToString(DictValue(dict, "context"))
            });
        }

        private static string CodeOf(object row)
        {
            var dict = row as Dictionary<string, object>;
            return dict == null
                ? string.Empty
                : (Convert.ToString(DictValue(dict, "code")) ?? string.Empty).Trim();
        }

        private static bool HasErrorCode(object row)
        {
            var dict = row as Dictionary<string, object>;
            if (dict == null)
            {
                return false;
            }

            string code = Convert.ToString(DictValue(dict, "code")) ?? string.Empty;
            return code.StartsWith("E", StringComparison.OrdinalIgnoreCase)
                || code.StartsWith("F", StringComparison.OrdinalIgnoreCase);
        }

        // Phase O disposition: Live_CtDrawOnlyPackAndInducedCompile (Phase L)
        // removed as superseded. Its expectations predate native pack +
        // ReIndex (ADR 0010/0011): CtDraw-only still spawns a Studio
        // companion so tool pack stays Studio-Lockout-blocked there, and
        // its induced hunt measured hollow S_OK success. The current
        // truths are proved by Live_DbfSideSequence (native pack +
        // ReIndex rebuild, no Builder) and Live_BuilderSequence
        // (pack split with session closed, G3 clean compile, post-
        // Example induced E2015 delta). Standalone CtDraw-only
        // persistence itself remains documented in ADR 0009 Phase L.


        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private static Dictionary<string, object> Args(params object[] nameValues)
        {
            Dictionary<string, object> args = new Dictionary<string, object>();
            for (int i = 0; i + 1 < nameValues.Length; i += 2)
            {
                args[(string)nameValues[i]] = nameValues[i + 1];
            }

            return args;
        }

        private static Dictionary<string, object> Op(params object[] nameValues)
        {
            return Args(nameValues);
        }

        /// <summary>Primitive placement op with the same coordinates the mapping diagnostic draws (Phase K).</summary>
        private static Dictionary<string, object> PrimitiveOp(string primitiveType)
        {
            switch (primitiveType)
            {
                case "rectangle":
                    return Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 420, "y", 120, "width", 160, "height", 80);
                case "ellipse":
                    return Op("kind", "place_primitive", "primitive_type", "ellipse", "x", 420, "y", 260, "width", 120, "height", 60);
                case "text":
                    return Op("kind", "place_primitive", "primitive_type", "text", "x", 70, "y", 90, "text", "Hello");
                case "button":
                    return Op("kind", "place_primitive", "primitive_type", "button", "x", 30, "y", 40, "width", 100, "height", 30, "text", "Start");
                case "number_display":
                    return Op("kind", "place_primitive", "primitive_type", "number_display", "x", 15, "y", 25);
                case "line_pipe":
                    return Op("kind", "place_primitive", "primitive_type", "line_pipe", "x", 420, "y", 120, "width", 100, "height", 0);
                default:
                    throw new ArgumentOutOfRangeException("primitiveType", primitiveType, "Unknown primitive type.");
            }
        }

        /// <summary>
        /// Minimal subprocess MCP stdio client for the ticket #32
        /// Runtime lanes (fresh server PROCESS per lane phase: the
        /// Runtime Write Gate flag and runtime_start ownership are
        /// per-process facts, so in-process contexts cannot prove
        /// them). Adapted from the ProtocolStdioTests StdioSession
        /// pattern. Dispose closes stdin and kills ONLY this client
        /// process if it does not exit promptly.
        /// </summary>
        private sealed class LiveStdioClient : IDisposable
        {
            private const int ResponseTimeoutMs = 180000;

            private readonly Process _process;
            private readonly List<string> _stdoutLines = new List<string>();
            private readonly List<string> _stderrLines = new List<string>();
            private readonly object _gate = new object();
            private int _seq;

            /// <summary>Per-call response timeout (ticket #48: graphics/compile
            /// stdio calls can exceed the 180 s lane default, so the V3.1 gate
            /// raises it per client; existing lanes keep the default).</summary>
            public int CallTimeoutMs { get; set; }

            /// <summary>Ticket #61: the raw <c>initialize</c> response frame
            /// (capabilities proof: tools/resources/prompts).</summary>
            public JObject InitializeResult { get; private set; }

            private LiveStdioClient(Process process)
            {
                CallTimeoutMs = ResponseTimeoutMs;
                _process = process;
                Thread stdoutReader = new Thread(delegate ()
                {
                    string line;
                    while ((line = _process.StandardOutput.ReadLine()) != null)
                    {
                        lock (_gate)
                        {
                            _stdoutLines.Add(line);
                        }
                    }
                });
                stdoutReader.IsBackground = true;
                stdoutReader.Start();

                Thread stderrReader = new Thread(delegate ()
                {
                    string line;
                    while ((line = _process.StandardError.ReadLine()) != null)
                    {
                        lock (_gate)
                        {
                            _stderrLines.Add(line);
                            if (_stderrLines.Count > 400)
                            {
                                _stderrLines.RemoveRange(0, _stderrLines.Count - 400);
                            }
                        }
                    }
                });
                stderrReader.IsBackground = true;
                stderrReader.Start();
            }

            public static LiveStdioClient Start(params string[] arguments)
            {
                string exe = LocateServerExe();
                if (exe == null)
                {
                    throw LiveSkip.Because(
                        "LiveCitect Runtime lane skipped: CitechMcp.Server.exe not found. "
                        + "Build the solution first: dotnet build -p:Platform=x86");
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = string.Join(" ", arguments.Select(Quote).ToArray()),
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                // Real roots on purpose: these lanes target the
                // actually-serving Runtime, never a temp registry.
                startInfo.EnvironmentVariables.Remove("CITECHMCP_CITECT_HOME");
                startInfo.EnvironmentVariables.Remove("CITECHMCP_USER_ROOT");

                var process = new Process { StartInfo = startInfo };
                process.Start();
                var client = new LiveStdioClient(process);
                client.SendInitialize();
                return client;
            }

            /// <summary>Ticket #48: isolated stdio server pinned to a TEMP
            /// user root only (<c>--user-root</c> CLI flag plus
            /// <c>CITECHMCP_USER_ROOT</c> env, same value) so no tool call
            /// through this client can touch the real User root / registry /
            /// <c>citect.ini</c>. Citect home discovery stays registry-based
            /// (read-only).</summary>
            public static LiveStdioClient StartIsolated(string userRootPath)
            {
                return StartIsolated(userRootPath, false);
            }

            /// <summary>Ticket #75 (V4.0 gate): isolated start with the
            /// Runtime Write Gate explicitly opened
            /// (<c>--allow-runtime-writes</c>) so gated tools
            /// (<c>runtime_alarm_action</c>, FAT <c>write_tag</c> steps)
            /// execute against the owned Runtime instead of failing
            /// closed. The gate flag is per-process, so the V4.0 lane
            /// needs its own server process.</summary>
            public static LiveStdioClient StartIsolated(string userRootPath, bool allowRuntimeWrites)
            {
                string exe = LocateServerExe();
                if (exe == null)
                {
                    throw LiveSkip.Because(
                        "LiveCitect V3.1 gate skipped: CitechMcp.Server.exe not found. "
                        + "Build the solution first: dotnet build -p:Platform=x86");
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--user-root " + Quote(userRootPath)
                        + (allowRuntimeWrites ? " --allow-runtime-writes" : string.Empty),
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.EnvironmentVariables.Remove("CITECHMCP_CITECT_HOME");
                startInfo.EnvironmentVariables["CITECHMCP_USER_ROOT"] = userRootPath;

                var process = new Process { StartInfo = startInfo };
                process.Start();
                var client = new LiveStdioClient(process);
                client.CallTimeoutMs = ResponseTimeoutMs;
                client.SendInitialize();
                return client;
            }

            /// <summary><c>tools/list</c> over this session; returns the raw
            /// tools array (ticket #48 asserts exactly 55).</summary>
            public JArray ListTools()
            {
                int id = ++_seq;
                var request = new JObject
                {
                    { "jsonrpc", "2.0" },
                    { "id", id },
                    { "method", "tools/list" },
                    { "params", new JObject() }
                };
                SendRaw(request.ToString(Formatting.None));
                JObject frame = WaitForId(id);
                JArray tools = frame["result"] != null ? frame["result"]["tools"] as JArray : null;
                if (tools == null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "tools/list returned no tools array. Frame: " + frame.ToString(Formatting.None));
                }

                return tools;
            }

            /// <summary><c>resources/list</c> over this session; returns the
            /// raw resources array (ticket #55 asserts the built-in HMI
            /// design guide URI is advertised).</summary>
            public JArray ListResources()
            {
                int id = ++_seq;
                var request = new JObject
                {
                    { "jsonrpc", "2.0" },
                    { "id", id },
                    { "method", "resources/list" },
                    { "params", new JObject() }
                };
                SendRaw(request.ToString(Formatting.None));
                JObject frame = WaitForId(id);
                var error = frame["error"] as JObject;
                if (error != null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "resources/list returned an error. Frame: " + frame.ToString(Formatting.None));
                }

                JArray resources = frame["result"] != null ? frame["result"]["resources"] as JArray : null;
                if (resources == null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "resources/list returned no resources array. Frame: " + frame.ToString(Formatting.None));
                }

                return resources;
            }

            /// <summary><c>resources/read</c> over this session; returns the
            /// first text content of the resource (ticket #55 asserts the
            /// ISA-101 / dark-slate guide markdown is non-empty).</summary>
            public string ReadResource(string uri)
            {
                int id = ++_seq;
                var request = new JObject
                {
                    { "jsonrpc", "2.0" },
                    { "id", id },
                    { "method", "resources/read" },
                    { "params", new JObject { { "uri", uri } } }
                };
                SendRaw(request.ToString(Formatting.None));
                JObject frame = WaitForId(id);
                var error = frame["error"] as JObject;
                if (error != null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "resources/read('" + uri + "') returned an error. Frame: " + frame.ToString(Formatting.None));
                }

                JArray contents = frame["result"] != null ? frame["result"]["contents"] as JArray : null;
                if (contents == null || contents.Count == 0)
                {
                    throw new Xunit.Sdk.XunitException(
                        "resources/read('" + uri + "') returned no contents. Frame: " + frame.ToString(Formatting.None));
                }

                foreach (JToken block in contents)
                {
                    var obj = block as JObject;
                    if (obj != null && obj["text"] != null)
                    {
                        return (string)obj["text"];
                    }
                }

                throw new Xunit.Sdk.XunitException(
                    "resources/read('" + uri + "') returned no text content. Frame: " + frame.ToString(Formatting.None));
            }

            /// <summary><c>prompts/list</c> over this session (ticket #61:
            /// the V3.3 gate asserts the 4 MCP Prompts are advertised).</summary>
            public JArray ListPrompts()
            {
                int id = ++_seq;
                var request = new JObject
                {
                    { "jsonrpc", "2.0" },
                    { "id", id },
                    { "method", "prompts/list" },
                    { "params", new JObject() }
                };
                SendRaw(request.ToString(Formatting.None));
                JObject frame = WaitForId(id);
                var error = frame["error"] as JObject;
                if (error != null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "prompts/list returned an error. Frame: " + frame.ToString(Formatting.None));
                }

                JArray prompts = frame["result"] != null ? frame["result"]["prompts"] as JArray : null;
                if (prompts == null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "prompts/list returned no prompts array. Frame: " + frame.ToString(Formatting.None));
                }

                return prompts;
            }

            /// <summary><c>prompts/get</c> over this session; returns the raw
            /// result object (ticket #61 asserts prompt message text).</summary>
            public JObject GetPromptResult(string name, Dictionary<string, string> arguments)
            {
                int id = ++_seq;
                var args = new JObject();
                if (arguments != null)
                {
                    foreach (KeyValuePair<string, string> entry in arguments)
                    {
                        args[entry.Key] = entry.Value;
                    }
                }

                var request = new JObject
                {
                    { "jsonrpc", "2.0" },
                    { "id", id },
                    { "method", "prompts/get" },
                    { "params", new JObject { { "name", name }, { "arguments", args } } }
                };
                SendRaw(request.ToString(Formatting.None));
                JObject frame = WaitForId(id);
                var error = frame["error"] as JObject;
                if (error != null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "prompts/get('" + name + "') returned an error. Frame: " + frame.ToString(Formatting.None));
                }

                JObject result = frame["result"] as JObject;
                if (result == null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "prompts/get('" + name + "') returned no result. Frame: " + frame.ToString(Formatting.None));
                }

                return result;
            }

            /// <summary>Tail of the server stderr log captured so far (failure
            /// diagnostics for the V3.1 gate).</summary>
            public string StderrTail()
            {
                lock (_gate)
                {
                    return string.Join("\n", _stderrLines.ToArray());
                }
            }

            private static string Quote(string argument)
            {
                return "\"" + argument.Replace("\"", "\\\"") + "\"";
            }

            private void SendRaw(string line)
            {
                _process.StandardInput.WriteLine(line);
                _process.StandardInput.Flush();
            }

            private void SendInitialize()
            {
                var request = new JObject
                {
                    { "jsonrpc", "2.0" },
                    { "id", 1 },
                    { "method", "initialize" },
                    {
                        "params", new JObject
                        {
                            { "protocolVersion", "2024-11-05" },
                            { "capabilities", new JObject() },
                            { "clientInfo", new JObject { { "name", "CitechMcp.Live32" }, { "version", "test" } } }
                        }
                    }
                };
                _seq = 1;
                SendRaw(request.ToString(Formatting.None));
                InitializeResult = WaitForId(1);
                SendRaw("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\",\"params\":{}}");
            }

            /// <summary>Calls a tool and returns the parsed envelope; image bytes (if any) via <paramref name="imageBytes"/>.</summary>
            public JObject CallTool(string toolName, Dictionary<string, object> arguments)
            {
                byte[] image;
                return CallTool(toolName, arguments, out image);
            }

            public JObject CallTool(string toolName, Dictionary<string, object> arguments, out byte[] imageBytes)
            {
                imageBytes = null;
                int id = ++_seq;
                var request = new JObject
                {
                    { "jsonrpc", "2.0" },
                    { "id", id },
                    { "method", "tools/call" },
                    {
                        "params", new JObject
                        {
                            { "name", toolName },
                            { "arguments", arguments == null ? new JObject() : JObject.FromObject(arguments) }
                        }
                    }
                };
                SendRaw(request.ToString(Formatting.None));
                JObject frame = WaitForId(id);
                JArray content = frame["result"] != null ? frame["result"]["content"] as JArray : null;
                JObject envelope = null;
                if (content != null)
                {
                    foreach (JToken block in content)
                    {
                        if (string.Equals((string)block["type"], "text", StringComparison.Ordinal))
                        {
                            envelope = JObject.Parse((string)block["text"]);
                        }
                        else if (string.Equals((string)block["type"], "image", StringComparison.Ordinal))
                        {
                            string dataText = (string)block["data"];
                            imageBytes = Convert.FromBase64String(dataText);
                        }
                    }
                }

                if (envelope == null)
                {
                    throw new Xunit.Sdk.XunitException(
                        "Tool '" + toolName + "' returned no text envelope. Frame: " + frame.ToString(Formatting.None));
                }

                return envelope;
            }

            /// <summary>Value of an ok runtime_read_tags entry for <paramref name="tag"/>, or null when unreadable.</summary>
            public static string EntryValue(JObject envelope, string tag)
            {
                if (envelope == null || !(bool)envelope["ok"])
                {
                    return null;
                }

                JArray tags = envelope["data"] != null ? envelope["data"]["tags"] as JArray : null;
                if (tags == null)
                {
                    return null;
                }

                foreach (JObject entry in tags)
                {
                    if (string.Equals((string)entry["name"], tag, StringComparison.OrdinalIgnoreCase)
                        && (bool)entry["ok"])
                    {
                        return (string)entry["value"];
                    }
                }

                return null;
            }

            private JObject WaitForId(int id)
            {
                long deadline = Environment.TickCount + (CallTimeoutMs > 0 ? CallTimeoutMs : ResponseTimeoutMs);
                while (Environment.TickCount < deadline)
                {
                    List<string> snapshot;
                    lock (_gate)
                    {
                        snapshot = new List<string>(_stdoutLines);
                    }

                    foreach (string line in snapshot)
                    {
                        JObject frame;
                        try
                        {
                            frame = JObject.Parse(line);
                        }
                        catch (JsonException)
                        {
                            continue;
                        }

                        JToken idToken = frame["id"];
                        if (idToken != null && idToken.Type == JTokenType.Integer && (int)idToken == id)
                        {
                            return frame;
                        }
                    }

                    if (_process.HasExited)
                    {
                        break;
                    }

                    Thread.Sleep(50);
                }

                string stderrTail;
                lock (_gate)
                {
                    stderrTail = string.Join("\n", _stderrLines.ToArray());
                }

                throw new Xunit.Sdk.XunitException(
                    "Timed out waiting for response id=" + id + " (tool lane).\nStderr (tail):\n" + stderrTail);
            }

            public void Dispose()
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        try { _process.StandardInput.Close(); } catch { }
                        if (!_process.WaitForExit(20000))
                        {
                            // Only ever this client's own server process.
                            _process.Kill();
                            _process.WaitForExit(5000);
                        }
                    }
                }
                catch
                {
                    // Best-effort client cleanup only.
                }
                finally
                {
                    _process.Dispose();
                }
            }

            private static string LocateServerExe()
            {
                string directory = AppDomain.CurrentDomain.BaseDirectory;
                string solutionRoot = null;
                for (int depth = 0; depth < 12 && directory != null; depth++)
                {
                    if (File.Exists(Path.Combine(directory, "CitechMcp.sln")))
                    {
                        solutionRoot = directory;
                        break;
                    }

                    DirectoryInfo parent = Directory.GetParent(directory);
                    directory = parent != null ? parent.FullName : null;
                }

                if (solutionRoot == null)
                {
                    return null;
                }

                string[] candidates =
                {
                    Path.Combine(solutionRoot, "src", "CitechMcp.Server", "bin", "x86", "Debug", "net48", "CitechMcp.Server.exe"),
                    Path.Combine(solutionRoot, "src", "CitechMcp.Server", "bin", "Debug", "net48", "CitechMcp.Server.exe"),
                    Path.Combine(solutionRoot, "src", "CitechMcp.Server", "bin", "x86", "Release", "net48", "CitechMcp.Server.exe"),
                    Path.Combine(solutionRoot, "src", "CitechMcp.Server", "bin", "Release", "net48", "CitechMcp.Server.exe")
                };
                foreach (string candidate in candidates)
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                return null;
            }
        }

        private static List<Dictionary<string, object>> Rows(object value)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(value))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private sealed class RawTagCount
        {
            public int Total;
            public int Live;
            public int Deleted;
        }

        private sealed class GenieChoice
        {
            public string Name;
            public string Library;
            public string SourceProject;
            public string LibraryProjectName;
            public List<string> ParameterNames;
            public Dictionary<string, string> Substitutions;
        }

        /// <summary>
        /// Self-contained live fixture: temp Data/User root +
        /// copied MASTER.DBF registry + copied real Tab starter +
        /// copied real Tab_Style_Include libraries (read-only sources
        /// under the install), production composition via
        /// <see cref="ProductionComposition"/>. Construction throws
        /// <see cref="Xunit.Sdk.SkipException"/> (not failure) when
        /// the live machine prerequisites are absent.
        /// </summary>
        private sealed class LiveFixture : IDisposable
        {
            private readonly ITestOutputHelper _output;
            private readonly string _root;
            private readonly string _userRoot;
            private readonly string _projectDirectory;
            private IGraphicsBuilderBridge _bridge;
            private readonly ToolRegistry _registry;
            private ToolContext _context;
            private readonly ICitectHostEnvironment _host;
            private readonly string _realHome;
            private readonly string _realIniPath;
            private readonly string _realUserRoot;
            private Process _builderProcess;
            private int _builderPid;
            private Process _studioProcess;
            private int _studioPid;
            private string _tempIniPath;
            private readonly List<int> _launchedPids = new List<int>();
            private volatile bool _childIniMismatch;
            private DateTime _attemptStartUtc;
            private readonly RegistryVariant _variant;
            private string _realMasterSourcePath;
            private string _registryDiffSummary = "(none captured)";
            private readonly string _effectiveProjectName;
            private string _v3StarterStyle = "situational_awareness";

            /// <summary>Ticket #41: the Project this fixture builds (Live17Proj by
            /// default; ValveDemoV3 for the V3 gate). Paths/polls that must name
            /// the built Project (LASTDATABASE, ProjectSelected verification,
            /// PROJECT.CIT stamp) use this instead of the V1 const.</summary>
            public string EffectiveProjectName
            {
                get { return _effectiveProjectName ?? ProjectName; }
            }

            /// <summary>Ticket #41: Starter Style the V3 sequence creates with
            /// ("situational_awareness" by default; read by ApplyRegistryVariant
            /// to pick the temp-registry keep-set). Set before AttemptStudioVariant.</summary>
            public string V3StarterStyle
            {
                get { return _v3StarterStyle; }
                set { _v3StarterStyle = value; }
            }

            public string ProjectDirectoryPath { get { return _projectDirectory; } }
            public string UserRootPath { get { return _userRoot; } }
            public string RootPath { get { return _root; } }
            public string TempIniPathValue { get { return _tempIniPath; } }

            /// <summary>Phase E per-variant outcome bundle text (set by AttemptStudioVariant).</summary>
            public string VariantOutcomeSummary { get; private set; }

            /// <summary>Phase F: whether the attempt's bind-only poll verified ProjectSelected == Live17Proj.</summary>
            public bool LastAttemptVerified { get; private set; }

            /// <summary>Phase G: last ProjectSelected value observed in the attempt poll timeline, if any.</summary>
            public string LastSelectedProject { get; private set; }

            /// <summary>Phase H hunt result: library stem (file stem in source project) holding the found type-1 Genie, if any.</summary>
            public string HuntStem { get; set; }

            /// <summary>Phase H hunt result: source project whose folder holds the hunted library file.</summary>
            public string HuntSourceProject { get; set; }

            /// <summary>Phase H hunt result: preferred Genie name to probe first in discovery.</summary>
            public string PreferredGenieName { get; set; }

            /// <summary>Phase H hunt result: library stem holding the preferred Genie.</summary>
            public string PreferredLibraryHint { get; set; }

            /// <summary>Phase E paired-launch diagnostic bundle text (set by LaunchPairedBuilderAndPoll).</summary>
            public string PairedDiagnostic { get; private set; }

            public LiveFixture(ITestOutputHelper output, RegistryVariant variant = RegistryVariant.EnginePrunedV1, string projectNameOverride = null)
            {
                _output = output;
                _variant = variant;
                _effectiveProjectName = string.IsNullOrWhiteSpace(projectNameOverride) ? ProjectName : projectNameOverride.Trim();

                CitectHostEnvironment probe = new CitectHostEnvironment();
                ResolvedPath realHome = probe.ResolveCitectHomePath();
                if (realHome == null || string.IsNullOrWhiteSpace(realHome.Path) || !Directory.Exists(realHome.Path))
                {
                    throw LiveSkip.Because(
                        "LiveCitect skipped: Citect SCADA 2018 install not found via registry/standard discovery; "
                        + "run on the canonical machine with Citect SCADA 2018 R2 installed.");
                }

                _realHome = realHome.Path;

                string realUserRoot = probe.ResolveUserRootPath().Path;
                _realUserRoot = realUserRoot;
                if (string.IsNullOrWhiteSpace(realUserRoot) || !Directory.Exists(realUserRoot))
                {
                    throw LiveSkip.Because(
                        "LiveCitect skipped: real Citect User root not found; cannot copy the MASTER.DBF registry "
                        + "or Tab starter chain libraries (read-only) into the temp root.");
                }

                _realIniPath = DiscoverRealIniPath(realUserRoot);

                _root = Path.Combine(Path.GetTempPath(), "CitechMcpLive17-" + Guid.NewGuid().ToString("N"));
                string dataRoot = Path.Combine(_root, "Data");
                _userRoot = Path.Combine(dataRoot, "User");
                string starterDirectory = Path.Combine(dataRoot, "Starter");
                _projectDirectory = Path.Combine(_userRoot, EffectiveProjectName);
                Directory.CreateDirectory(_userRoot);
                Directory.CreateDirectory(starterDirectory);
                Directory.CreateDirectory(Path.Combine(_root, "AppData", "CitechMcp", "locks"));
                Directory.CreateDirectory(Path.Combine(_root, "AppData", "CitechMcp", "backups"));
                Directory.CreateDirectory(Path.Combine(_root, "AppData", "CitechMcp", "logs"));

                CopyRegistryWithRemappedPaths(realUserRoot);
                CopyStarterCtz(starterDirectory, realUserRoot);
                CopyTabIncludeLibraries(realUserRoot);

                _host = new CitectHostEnvironment(realHome.Path, _userRoot);
                ICitechMcpLogger logger = new CitechMcpLogger(Path.Combine(_root, "AppData", "CitechMcp", "logs"), null);
                _bridge = ProductionComposition.CreateGraphicsBuilderBridge(_host, logger);
                _registry = ProductionComposition.CreateRegistry();
                _context = ProductionComposition.CreateToolContext(_host, _bridge, logger);
                _context.LocksDirectoryOverride = Path.Combine(_root, "AppData", "CitechMcp", "locks");
                _context.BackupsDirectoryOverride = Path.Combine(_root, "AppData", "CitechMcp", "backups");

                _output.WriteLine("Live fixture: real home='" + realHome.Path + "', temp user root='" + _userRoot + "'.");
            }

            public void Dispose()
            {
                IDisposable disposable = _bridge as IDisposable;
                if (disposable != null)
                {
                    disposable.Dispose();
                }

                // Phase C cleanup: close ONLY the CitectIDE/CtDraw32
                // processes this phase launched, and only after
                // verifying each PID's command line contains the
                // temp fixture ini path. Graceful CloseMainWindow
                // first; force-kill only those verified PIDs if
                // hung (pre-authorized for temp-launched processes
                // when no Citect work is open). Anything else is
                // left untouched and reported.
                CloseLaunchedCitectProcesses();

                if (_builderProcess != null)
                {
                    _builderProcess.Dispose();
                    _builderProcess = null;
                }

                if (_studioProcess != null)
                {
                    _studioProcess.Dispose();
                    _studioProcess = null;
                }

                try
                {
                    if (Directory.Exists(_root))
                    {
                        Directory.Delete(_root, true);
                    }
                }
                catch (Exception ex)
                {
                    // Best-effort: a launched Builder/Studio may
                    // still hold temp files open; report the
                    // leftover root instead of hiding it.
                    _output.WriteLine(
                        "Live fixture cleanup deferred: temp root '" + _root + "' could not be fully deleted ("
                        + ex.GetType().Name + ": " + ex.Message + ")."
                        + (_launchedPids.Count > 0
                            ? " Launched Citect PIDs were: " + string.Join(", ", _launchedPids.Select(p => p.ToString()).ToArray()) + "; close any survivors, then delete the temp root manually."
                            : string.Empty));
                }
            }

            /// <summary>
            /// Close ONLY the Studio process launched this phase
            /// (ini-verified), leaving any Builder child running.
            /// Used before pack_project (Studio Lockout would
            /// otherwise block it by design).
            /// </summary>
            public void CloseStudioOnly()
            {
                if (_studioProcess == null)
                {
                    return;
                }

                string commandLine = GetProcessCommandLine(_studioPid);
                if (!CommandLineContainsTempIni(commandLine))
                {
                    _output.WriteLine(
                        "CloseStudioOnly: PID " + _studioPid + " NOT closed (temp-ini verification failed).");
                    return;
                }

                bool closed = false;
                try { closed = _studioProcess.CloseMainWindow(); } catch { closed = false; }
                bool exited = _studioProcess.WaitForExit(15000);
                if (!exited)
                {
                    _studioProcess.Kill();
                    exited = _studioProcess.WaitForExit(10000);
                }

                _output.WriteLine(
                    "CloseStudioOnly: PID " + _studioPid + " CloseMainWindow=" + closed
                    + " exited=" + exited + ".");
                _launchedPids.Remove(_studioPid);
            }

            /// <summary>
            /// Phase K: close only this phase's temp-ini launches, swap in a
            /// fresh production bridge/context (the old bridge caches a
            /// dead application object), relaunch Studio-first with the
            /// existing temp ini, and bind-only verify selection again.
            /// Used so externally-appended DBF rows are read fresh.
            /// </summary>
            public void RestartBuilderSession()
            {
                CloseLaunchedCitectProcesses();
                IDisposable disposable = _bridge as IDisposable;
                if (disposable != null)
                {
                    disposable.Dispose();
                }

                if (_builderProcess != null)
                {
                    _builderProcess.Dispose();
                    _builderProcess = null;
                }

                if (_studioProcess != null)
                {
                    _studioProcess.Dispose();
                    _studioProcess = null;
                }

                _launchedPids.Clear();
                _builderPid = 0;
                _studioPid = 0;
                _childIniMismatch = false;
                _attemptStartUtc = DateTime.UtcNow;

                ICitechMcpLogger logger = new CitechMcpLogger(
                    Path.Combine(_root, "AppData", "CitechMcp", "logs"), null);
                _bridge = ProductionComposition.CreateGraphicsBuilderBridge(_host, logger);
                ToolContext freshContext = ProductionComposition.CreateToolContext(_host, _bridge, logger);
                freshContext.LocksDirectoryOverride = _context.LocksDirectoryOverride;
                freshContext.BackupsDirectoryOverride = _context.BackupsDirectoryOverride;
                _context = freshContext;

                LaunchStudioFirst(_tempIniPath);
                bool verified = PollBindOnly(120, out string timeline, out string lastError);
                _output.WriteLine(
                    "Restarted session verify: " + verified + " timeline=" + timeline + ".");
                Assert.True(
                    verified,
                    "Restarted session did not verify ProjectSelected == '" + EffectiveProjectName
                    + "'. Last error: " + lastError + ". Timeline: " + timeline);
                _output.WriteLine("Builder PID identity after restart: " + _builderPid + ".");
            }

            /// <summary>
            /// Close ONLY this fixture's temp-ini launches (verified),
            /// then prove zero CitectIDE/CtDraw32/CtCmp32 processes
            /// remain. Prepares the native-pack split (Phase M-revised):
            /// pack_project runs with Studio absent (no Studio Lockout)
            /// and no Builder at all.
            /// </summary>
            public void CloseLaunchedSessionForPack()
            {
                CloseLaunchedCitectProcesses();
                _launchedPids.RemoveAll(pid =>
                {
                    try { Process.GetProcessById(pid); return false; }
                    catch (ArgumentException) { return true; }
                });
                // Phase O: a CtCmp32 from the just-finished compile can
                // outlive the bridge wait (300s timeout returns while the
                // vendor compiler still runs under load). Give it a
                // bounded grace to exit on its own before asserting.
                DateTime compilerDeadline = DateTime.UtcNow.AddSeconds(60);
                while (Process.GetProcessesByName("CtCmp32").Length > 0
                    && DateTime.UtcNow < compilerDeadline)
                {
                    Thread.Sleep(1000);
                }

                int studio = Process.GetProcessesByName("CitectIDE").Length;
                int builder = Process.GetProcessesByName("CtDraw32").Length;
                int compiler = Process.GetProcessesByName("CtCmp32").Length;
                _output.WriteLine(
                    "Close-for-pack: remaining processes CitectIDE=" + studio
                    + " CtDraw32=" + builder + " CtCmp32=" + compiler + ".");
                Assert.Equal(0, studio);
                Assert.Equal(0, builder);
                Assert.Equal(0, compiler);
            }

            /// <summary>
            /// Relaunch the Studio-first temp-ini session after the pack
            /// split: dispose the stale bridge (it caches a dead
            /// application object), swap in a fresh production
            /// bridge/context, launch Studio with the existing temp ini,
            /// and bind-only verify ProjectSelected == Live17Proj.
            /// </summary>
            public void RelaunchStudioFirstSession()
            {
                IDisposable disposable = _bridge as IDisposable;
                if (disposable != null)
                {
                    disposable.Dispose();
                }

                if (_builderProcess != null)
                {
                    _builderProcess.Dispose();
                    _builderProcess = null;
                }

                if (_studioProcess != null)
                {
                    _studioProcess.Dispose();
                    _studioProcess = null;
                }

                _launchedPids.Clear();
                _builderPid = 0;
                _studioPid = 0;
                _childIniMismatch = false;
                _attemptStartUtc = DateTime.UtcNow;

                ICitechMcpLogger logger = new CitechMcpLogger(
                    Path.Combine(_root, "AppData", "CitechMcp", "logs"), null);
                _bridge = ProductionComposition.CreateGraphicsBuilderBridge(_host, logger);
                ToolContext freshContext = ProductionComposition.CreateToolContext(_host, _bridge, logger);
                freshContext.LocksDirectoryOverride = _context.LocksDirectoryOverride;
                freshContext.BackupsDirectoryOverride = _context.BackupsDirectoryOverride;
                _context = freshContext;

                // Phase M relaunch hardening (Phase K run-10 flake, live
                // again): on relaunch Studio can present "Remove Project"
                // modals for shipped projects whose folders are absent in
                // the temp root (e.g. CSV_Include), blocking the Builder
                // child spawn. Prevent by placeholder folders for every
                // real-registry project name (V2-proven "located" check),
                // and dismiss any such modal (No to All, our Studio PID
                // only) between poll chunks below.
                CreatePlaceholderProjectFolders();

                LaunchStudioFirst(_tempIniPath);
                bool verified = false;
                string timeline = string.Empty;
                string lastError = "(none)";
                for (int attempt = 1; attempt <= 4 && !verified; attempt++)
                {
                    verified = PollBindOnly(30, out string chunkTimeline, out string chunkError);
                    timeline = (timeline + " | attempt" + attempt + ": " + chunkTimeline).Trim();
                    lastError = chunkError;
                    if (!verified)
                    {
                        int dismissed = DismissRemoveProjectDialogs();
                        int fieldsDismissed = DismissBuilderGetFieldsInfoDialogs();
                        int refreshDismissed = DismissUnableToRefreshDialogs();
                        _output.WriteLine(
                            "Relaunch attempt " + attempt + ": not verified; dismissed "
                            + dismissed + " Remove Project dialog(s) on this session's Studio,"
                            + " " + fieldsDismissed + " Get Fields Info dialog(s) on its Builder,"
                            + " and " + refreshDismissed + " Unable to Refresh Tags dialog(s).");
                        Thread.Sleep(1000);
                    }
                }

                _output.WriteLine(
                    "Relaunched session verify: " + verified + " timeline=" + timeline + ".");
                Assert.True(
                    verified,
                    "Relaunched session did not verify ProjectSelected == '" + EffectiveProjectName
                    + "'. Last error: " + lastError + ". Timeline: " + timeline);
                LastAttemptVerified = verified;
                _output.WriteLine("Builder PID identity after relaunch: " + _builderPid + ".");
            }

            /// <summary>
            /// Create empty placeholder folders in the temp user root for
            /// every project name in the real registry source, so Studio's
            /// relaunch "could not be located" check passes (Phase E V2
            /// proved placeholders satisfy it). Temp copies only.
            /// </summary>
            private void CreatePlaceholderProjectFolders()
            {
                try
                {
                    DbfTableFile realMaster = DbfTableFile.ReadFromFile(_realMasterSourcePath);
                    int created = 0;
                    foreach (DbfRecord record in realMaster.Records)
                    {
                        if (record.IsDeleted)
                        {
                            continue;
                        }

                        string name = Convert.ToString(record.Values["NAME"]).Trim();
                        if (name.Length == 0)
                        {
                            continue;
                        }

                        string folder = Path.Combine(_userRoot, name);
                        if (!Directory.Exists(folder))
                        {
                            Directory.CreateDirectory(folder);
                            created++;
                        }
                    }

                    _output.WriteLine(
                        "Relaunch placeholders: created " + created
                        + " empty project folder(s) in temp user root (Remove Project prevention).");
                }
                catch (Exception ex)
                {
                    _output.WriteLine(
                        "Relaunch placeholders: skipped (" + ex.GetType().Name + ": " + ex.Message + ").");
                }
            }

            /// <summary>
            /// Dismiss "Remove Project" modals owned by THIS session's
            /// relaunched Studio (BM_CLICK "No to All", falling back to
            /// "No") so the Builder child can spawn. Only windows owned
            /// by the ini-verified launched Studio PID are touched.
            /// Returns dialogs dismissed.
            /// </summary>
            private int DismissRemoveProjectDialogs()
            {
                if (_studioPid <= 0)
                {
                    return 0;
                }

                int dismissed = 0;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    IntPtr dialog = IntPtr.Zero;
                    string dialogTitle = null;
                    EnumWindowProc collect = delegate (IntPtr hWnd, IntPtr lParam)
                    {
                        if (dialog != IntPtr.Zero || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        uint pid;
                        GetWindowThreadProcessId(hWnd, out pid);
                        if ((int)pid != _studioPid)
                        {
                            return true;
                        }

                        string title = WindowTextOf(hWnd);
                        if (title != null && title.IndexOf("Remove Project", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            dialog = hWnd;
                            dialogTitle = title;
                        }

                        return true;
                    };
                    EnumWindows(collect, IntPtr.Zero);
                    if (dialog == IntPtr.Zero)
                    {
                        break;
                    }

                    IntPtr noToAll = IntPtr.Zero;
                    IntPtr noButton = IntPtr.Zero;
                    EnumWindowProc child = delegate (IntPtr childHWnd, IntPtr lParam)
                    {
                        if (!string.Equals(GetClassName(childHWnd), "BUTTON", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        string text = WindowTextOf(childHWnd).Trim();
                        int id = GetDlgCtrlID(childHWnd);
                        if (id == 26226 || text.IndexOf("No to All", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            noToAll = childHWnd;
                        }
                        else if (noButton == IntPtr.Zero
                            && (id == 7 || string.Equals(text, "&No", StringComparison.OrdinalIgnoreCase)
                                || string.Equals(text, "No", StringComparison.OrdinalIgnoreCase)))
                        {
                            noButton = childHWnd;
                        }

                        return true;
                    };
                    EnumChildWindows(dialog, child, IntPtr.Zero);
                    IntPtr target = noToAll != IntPtr.Zero ? noToAll : noButton;
                    if (target == IntPtr.Zero)
                    {
                        _output.WriteLine(
                            "Remove Project dismiss: dialog '" + dialogTitle + "' has no No/No-to-All button.");
                        break;
                    }

                    PostMessage(target, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(750);
                    if (!IsWindow(dialog))
                    {
                        dismissed++;
                        _output.WriteLine(
                            "Remove Project dismiss: clicked '" + (noToAll != IntPtr.Zero ? "No to All" : "No")
                            + "' on dialog '" + dialogTitle + "' (gone).");
                    }
                }

                return dismissed;
            }

            /// <summary>
            /// Dismiss "Unable to Refresh Tags" modals (OK) owned by THIS
            /// session's Studio. Phase M hypothesis under test: Studio's
            /// tag-refresh/index step may only proceed after a user
            /// acknowledges this prompt (a real user clicks OK), which
            /// could rebuild missing .ndx indexes before compile.
            /// Returns dialogs dismissed.
            /// </summary>
            /// <summary>Ticket #61: dismiss modal dialogs owned by THIS
            /// session's standalone Builder whose title or child text
            /// contains <paramref name="fragment"/> (e.g. the standalone
            /// "could not communicate with Project Editor" blocker),
            /// clicking OK (BM_CLICK). Temp-launched Builder PID only.</summary>
            public int DismissBuilderDialogsContaining(string fragment)
            {
                if (_builderPid <= 0)
                {
                    return 0;
                }

                int dismissed = 0;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    IntPtr dialog = IntPtr.Zero;
                    string dialogTitle = null;
                    EnumWindowProc collect = delegate (IntPtr hWnd, IntPtr lParam)
                    {
                        if (dialog != IntPtr.Zero || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        uint pid;
                        GetWindowThreadProcessId(hWnd, out pid);
                        if ((int)pid != _builderPid)
                        {
                            return true;
                        }

                        string title = WindowTextOf(hWnd);
                        bool matches = title.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0;
                        if (!matches)
                        {
                            EnumWindowProc probe = delegate (IntPtr childHWnd, IntPtr lParam2)
                            {
                                if (WindowTextOf(childHWnd).IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    matches = true;
                                }

                                return true;
                            };
                            EnumChildWindows(hWnd, probe, IntPtr.Zero);
                        }

                        if (matches)
                        {
                            dialog = hWnd;
                            dialogTitle = title;
                        }

                        return true;
                    };
                    EnumWindows(collect, IntPtr.Zero);
                    if (dialog == IntPtr.Zero)
                    {
                        break;
                    }

                    IntPtr okButton = IntPtr.Zero;
                    EnumWindowProc child = delegate (IntPtr childHWnd, IntPtr lParam)
                    {
                        if (!string.Equals(GetClassName(childHWnd), "BUTTON", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        string text = WindowTextOf(childHWnd).Trim();
                        if (GetDlgCtrlID(childHWnd) == 2
                            || string.Equals(text, "OK", StringComparison.OrdinalIgnoreCase))
                        {
                            okButton = childHWnd;
                        }

                        return true;
                    };
                    EnumChildWindows(dialog, child, IntPtr.Zero);
                    if (okButton == IntPtr.Zero)
                    {
                        _output.WriteLine("Builder dialog dismiss ('" + fragment + "'): dialog '" + dialogTitle + "' has no OK button.");
                        break;
                    }

                    PostMessage(okButton, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(750);
                    if (!IsWindow(dialog))
                    {
                        dismissed++;
                        _output.WriteLine("Builder dialog dismiss: clicked OK on dialog '" + dialogTitle + "' containing '" + fragment + "' (gone).");
                    }
                }

                return dismissed;
            }

            public int DismissUnableToRefreshDialogs()
            {
                if (_studioPid <= 0)
                {
                    return 0;
                }

                int dismissed = 0;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    IntPtr dialog = IntPtr.Zero;
                    EnumWindowProc collect = delegate (IntPtr hWnd, IntPtr lParam)
                    {
                        if (dialog != IntPtr.Zero || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        uint pid;
                        GetWindowThreadProcessId(hWnd, out pid);
                        if ((int)pid != _studioPid)
                        {
                            return true;
                        }

                        string title = WindowTextOf(hWnd);
                        if (title != null && title.IndexOf("Unable to Refresh Tags", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            dialog = hWnd;
                        }

                        return true;
                    };
                    EnumWindows(collect, IntPtr.Zero);
                    if (dialog == IntPtr.Zero)
                    {
                        break;
                    }

                    IntPtr okButton = IntPtr.Zero;
                    EnumWindowProc child = delegate (IntPtr childHWnd, IntPtr lParam)
                    {
                        if (!string.Equals(GetClassName(childHWnd), "BUTTON", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        string text = WindowTextOf(childHWnd).Trim();
                        if (GetDlgCtrlID(childHWnd) == 2
                            || string.Equals(text, "OK", StringComparison.OrdinalIgnoreCase))
                        {
                            okButton = childHWnd;
                        }

                        return true;
                    };
                    EnumChildWindows(dialog, child, IntPtr.Zero);
                    if (okButton == IntPtr.Zero)
                    {
                        break;
                    }

                    PostMessage(okButton, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(750);
                    if (!IsWindow(dialog))
                    {
                        dismissed++;
                        _output.WriteLine("Unable to Refresh Tags dismiss: clicked OK on this session's Studio dialog (gone).");
                    }
                }

                return dismissed;
            }

            /// <summary>
            /// Dismiss "Get Fields Info / Cannot open file" modals owned by
            /// THIS session's relaunched Builder (BM_CLICK OK). These
            /// appear transiently on relaunch while Builder loads forms;
            /// left alone they can pin the UI thread and stall
            /// ProjectSelected verification (Phase M live evidence).
            /// </summary>
            private int DismissBuilderGetFieldsInfoDialogs()
            {
                var builderPids = new HashSet<int>();
                foreach (Process process in Process.GetProcessesByName("CtDraw32"))
                {
                    builderPids.Add(process.Id);
                    process.Dispose();
                }

                if (builderPids.Count == 0)
                {
                    return 0;
                }

                int dismissed = 0;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    IntPtr dialog = IntPtr.Zero;
                    EnumWindowProc collect = delegate (IntPtr hWnd, IntPtr lParam)
                    {
                        if (dialog != IntPtr.Zero || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        uint pid;
                        GetWindowThreadProcessId(hWnd, out pid);
                        if (!builderPids.Contains((int)pid))
                        {
                            return true;
                        }

                        string title = WindowTextOf(hWnd);
                        if (title != null && title.IndexOf("Get Fields Info", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            dialog = hWnd;
                        }

                        return true;
                    };
                    EnumWindows(collect, IntPtr.Zero);
                    if (dialog == IntPtr.Zero)
                    {
                        break;
                    }

                    IntPtr okButton = IntPtr.Zero;
                    EnumWindowProc child = delegate (IntPtr childHWnd, IntPtr lParam)
                    {
                        if (!string.Equals(GetClassName(childHWnd), "BUTTON", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        string text = WindowTextOf(childHWnd).Trim();
                        if (GetDlgCtrlID(childHWnd) == 2
                            || string.Equals(text, "OK", StringComparison.OrdinalIgnoreCase))
                        {
                            okButton = childHWnd;
                        }

                        return true;
                    };
                    EnumChildWindows(dialog, child, IntPtr.Zero);
                    if (okButton == IntPtr.Zero)
                    {
                        break;
                    }

                    PostMessage(okButton, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(500);
                    if (!IsWindow(dialog))
                    {
                        dismissed++;
                    }
                }

                return dismissed;
            }

            private static string GetClassName(IntPtr hWnd)
            {
                var builder = new StringBuilder(64);
                GetClassName(hWnd, builder, builder.Capacity);
                return builder.ToString();
            }

            /// <summary>
            /// Diagnostic inventory of `*.ndx` files in the temp project
            /// (Phase M: F4019 "File not indexed" investigation — Core
            /// writes delete stale indexes per ADR 0003; this shows
            /// whether Studio/CtCmp32 ever rebuilds them).
            /// </summary>
            public string DescribeProjectNdxInventory()
            {
                try
                {
                    string[] ndxFiles = Directory.GetFiles(_projectDirectory)
                        .Where(f => string.Equals(Path.GetExtension(f), ".ndx", StringComparison.OrdinalIgnoreCase))
                        .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    var parts = new List<string>();
                    bool variablePresent = false;
                    foreach (string file in ndxFiles)
                    {
                        string name = Path.GetFileName(file);
                        if (string.Equals(name, "VARIABLE.NDX", StringComparison.OrdinalIgnoreCase))
                        {
                            variablePresent = true;
                        }

                        parts.Add(name + ":" + new FileInfo(file).Length);
                    }

                    return "ndxCount=" + ndxFiles.Length + " variableNdxPresent=" + variablePresent
                        + " ndx=[" + string.Join(", ", parts.ToArray()) + "]";
                }
                catch (Exception ex)
                {
                    return "(ndx inventory failed: " + ex.GetType().Name + ": " + ex.Message + ")";
                }
            }

            /// <summary>True when VARIABLE.NDX exists in the temp project (compile precondition).</summary>
            public bool HasVariableNdx()
            {
                return Directory.GetFiles(_projectDirectory)
                    .Any(f => string.Equals(Path.GetFileName(f), "VARIABLE.NDX", StringComparison.OrdinalIgnoreCase));
            }

            /// <summary>Errlog.dbf last-write (UTC) in the temp project, or null when absent.</summary>
            public DateTime? ErrlogLastWriteUtc()
            {
                return ErrlogDbfReader.TryGetLastWriteUtc(_projectDirectory);
            }

            /// <summary>
            /// Verify-script Check B (Phase M-revised, ADR 0010): read
            /// `OptionDisplayPropertiesOnNew` from a dedicated STA thread
            /// in this 32-bit (x86) test process BEFORE any
            /// bridge-attached call in this session (expected default
            /// true), trigger the production bridge attach via the
            /// `inspect_genie` tool (ProbeGenieSchema ->
            /// EnsureAttachedOnSta -> suppression), read again (expected
            /// false), then toggle true and false via PropertyPut with a
            /// read-back after each, leaving suppression ON. The session
            /// is disposable. Exact values are logged and asserted.
            /// </summary>
            public void VerifyOptionDisplayPropertiesOnNew()
            {
                string before = StaReadOptionDisplayProperties();
                _output.WriteLine(
                    "Check B: OptionDisplayPropertiesOnNew BEFORE any bridge-attached call = '" + before + "'.");

                ToolResult trigger = Call("inspect_genie", Args(
                    "project_name", ProjectName,
                    "genie_name", "quick_launch_pad",
                    "library_name", "tab_base"));
                _output.WriteLine(
                    "Check B trigger inspect_genie(quick_launch_pad@tab_base): ok=" + trigger.Ok
                    + (trigger.Ok
                        ? string.Empty
                        : " code=" + trigger.Error.WireCode + " message=" + trigger.Error.Message)
                    + " (attach+suppress is expected before the probe outcome).");

                string afterTool = StaReadOptionDisplayProperties();
                _output.WriteLine(
                    "Check B: OptionDisplayPropertiesOnNew AFTER bridge-attached tool = '" + afterTool + "'.");

                string putTrue = StaPutOptionDisplayProperties(true);
                string afterPutTrue = StaReadOptionDisplayProperties();
                _output.WriteLine(
                    "Check B: put true -> '" + putTrue + "'; read back = '" + afterPutTrue + "'.");

                string putFalse = StaPutOptionDisplayProperties(false);
                string afterPutFalse = StaReadOptionDisplayProperties();
                _output.WriteLine(
                    "Check B: put false -> '" + putFalse + "'; read back = '" + afterPutFalse
                    + "' (suppression restored ON for the mutation batch).");

                Assert.Equal("True", before);
                Assert.Equal("False", afterTool);
                Assert.Equal("True", afterPutTrue);
                Assert.Equal("False", afterPutFalse);
            }

            /// <summary>STA read of OptionDisplayPropertiesOnNew; returns "True"/"False"/"(null)"/"THREW …".</summary>
            private string StaReadOptionDisplayProperties()
            {
                string result = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        object value = invoker.InvokePropertyGet(application, "OptionDisplayPropertiesOnNew").ReturnValue;
                        result = value == null ? "(null)" : Convert.ToString(value);
                    }
                    catch (ComInvocationException ex)
                    {
                        result = "THREW 0x" + ex.HResultCode.ToString("X8") + " (" + ex.Message + ")";
                    }
                    catch (Exception ex)
                    {
                        result = "THREW " + ex.GetType().Name + ": " + ex.Message;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(60)))
                {
                    return "THREW timeout (STA read did not finish within 60s)";
                }

                return result ?? "(no read result)";
            }

            /// <summary>STA PropertyPut of OptionDisplayPropertiesOnNew; returns "PUT-OK"/"THREW …".</summary>
            private string StaPutOptionDisplayProperties(bool value)
            {
                string result = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        invoker.InvokePropertyPut(application, "OptionDisplayPropertiesOnNew", value);
                        result = "PUT-OK";
                    }
                    catch (ComInvocationException ex)
                    {
                        result = "THREW 0x" + ex.HResultCode.ToString("X8") + " (" + ex.Message + ")";
                    }
                    catch (Exception ex)
                    {
                        result = "THREW " + ex.GetType().Name + ": " + ex.Message;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(60)))
                {
                    return "THREW timeout (STA put did not finish within 60s)";
                }

                return result ?? "(no put result)";
            }

            private void CloseLaunchedCitectProcesses()
            {
                // Sweep untracked temp-ini processes first (children spawned
                // after the last poll iteration, e.g. during disposal).
                if (!string.IsNullOrEmpty(_tempIniPath))
                {
                    foreach (string processName in new[] { "CtDraw32", "CitectIDE" })
                    {
                        foreach (Process candidate in Process.GetProcessesByName(processName))
                        {
                            try
                            {
                                string cmd = GetProcessCommandLine(candidate.Id);
                                if (CommandLineContainsTempIni(cmd) && !_launchedPids.Contains(candidate.Id))
                                {
                                    _launchedPids.Add(candidate.Id);
                                    _output.WriteLine(
                                        "Cleanup sweep: tracking untracked temp-ini " + processName
                                        + " PID " + candidate.Id + ".");
                                }
                            }
                            catch { }
                            finally { candidate.Dispose(); }
                        }
                    }
                }

                foreach (int pid in _launchedPids.ToArray())
                {
                    Process process = null;
                    try
                    {
                        process = Process.GetProcessById(pid);
                    }
                    catch (ArgumentException)
                    {
                        _output.WriteLine("Cleanup: launched PID " + pid + " already exited.");
                        continue;
                    }

                    try
                    {
                        if (process.HasExited)
                        {
                            _output.WriteLine("Cleanup: launched PID " + pid + " (" + process.ProcessName + ") already exited.");
                            continue;
                        }

                        string commandLine = GetProcessCommandLine(pid);
                        if (!CommandLineContainsTempIni(commandLine))
                        {
                            _output.WriteLine(
                                "Cleanup: PID " + pid + " (" + process.ProcessName + ") NOT closed — command line "
                                + "does not contain the temp ini (verify-before-close rule). CommandLine: "
                                + (commandLine ?? "(unavailable)"));
                            continue;
                        }

                        bool closed = false;
                        try { closed = process.CloseMainWindow(); } catch { closed = false; }
                        _output.WriteLine(
                            "Cleanup: PID " + pid + " (" + process.ProcessName + ") CloseMainWindow -> " + closed + ".");
                        if (!process.WaitForExit(15000))
                        {
                            _output.WriteLine(
                                "Cleanup: PID " + pid + " still running after graceful close; force-killing "
                                + "(temp-launched, ini-verified, pre-authorized).");
                            process.Kill();
                            process.WaitForExit(10000);
                        }

                        _output.WriteLine(
                            "Cleanup: PID " + pid + " (" + process.ProcessName + ") exited="
                            + process.HasExited + ".");
                    }
                    catch (Exception ex)
                    {
                        _output.WriteLine(
                            "Cleanup: PID " + pid + " close attempt failed: " + ex.GetType().Name + ": " + ex.Message);
                    }
                    finally
                    {
                        if (process != null)
                        {
                            process.Dispose();
                        }
                    }
                }
            }

            // ----------------------------------------------------------
            // Ticket #41 Step H: Runtime tracking/teardown helpers.
            // Only processes in the Runtime name set that were NOT in the
            // caller's before-snapshot are ever touched (the V3 gate
            // asserts the before-set is empty, so anything appearing is
            // this test's own launch tree; the pump simulator is a
            // `python` process and can never match).
            // ----------------------------------------------------------

            private static readonly string[] RuntimeProcessNames =
            {
                "Citect32", "RuntimeManager", "SE.SCADA.RuntimeManager.BackEndHost"
            };

            public List<int> SnapshotRuntimePids()
            {
                var pids = new SortedSet<int>();
                foreach (string processName in RuntimeProcessNames)
                {
                    try
                    {
                        foreach (Process process in Process.GetProcessesByName(processName))
                        {
                            pids.Add(process.Id);
                            process.Dispose();
                        }
                    }
                    catch
                    {
                        // Name-based probe is best-effort per name.
                    }
                }

                return new List<int>(pids);
            }

            /// <summary>Top-level window titles owned by the given PIDs, plus
            /// joined child texts for dialog-class windows (licence modal evidence).</summary>
            public string DescribeRuntimeWindows(List<int> pids)
            {
                var owned = new HashSet<int>(pids);
                var parts = new List<string>();
                EnumWindowProc collect = delegate (IntPtr hWnd, IntPtr lParam)
                {
                    uint pid;
                    GetWindowThreadProcessId(hWnd, out pid);
                    if (!owned.Contains((int)pid))
                    {
                        return true;
                    }

                    string title = WindowTextOf(hWnd);
                    string entry = "pid=" + pid + " title='" + (title ?? string.Empty) + "'";
                    if (string.Equals(GetClassName(hWnd), "#32770", StringComparison.OrdinalIgnoreCase))
                    {
                        var childTexts = new List<string>();
                        EnumWindowProc child = delegate (IntPtr childHWnd, IntPtr childLParam)
                        {
                            string text = WindowTextOf(childHWnd);
                            if (!string.IsNullOrWhiteSpace(text))
                            {
                                childTexts.Add(text.Trim());
                            }

                            return true;
                        };
                        EnumChildWindows(hWnd, child, IntPtr.Zero);
                        entry += " dialogTexts=[" + string.Join(" | ", childTexts.ToArray()) + "]";
                    }

                    parts.Add(entry);
                    return true;
                };
                EnumWindows(collect, IntPtr.Zero);
                return parts.Count == 0 ? "(no top-level windows for tracked runtime pids)" : string.Join("; ", parts.ToArray());
            }

            /// <summary>
            /// Dismiss the keyless-machine licence modal ("No protection key
            /// found / Press OK to run in Demo Mode?", Spike A) when it is
            /// owned by one of THIS test's tracked Runtime PIDs. Returns true
            /// when an OK click was posted and the dialog is gone.
            /// </summary>
            public bool DismissRuntimeDemoModeModal(List<int> ownedPids)
            {
                var owned = new HashSet<int>(ownedPids);
                IntPtr dialog = IntPtr.Zero;
                string dialogTitle = null;
                string dialogTexts = null;
                EnumWindowProc collect = delegate (IntPtr hWnd, IntPtr lParam)
                {
                    if (dialog != IntPtr.Zero || !IsWindowVisible(hWnd))
                    {
                        return true;
                    }

                    uint pid;
                    GetWindowThreadProcessId(hWnd, out pid);
                    if (!owned.Contains((int)pid))
                    {
                        return true;
                    }

                    var texts = new List<string>();
                    EnumWindowProc child = delegate (IntPtr childHWnd, IntPtr childLParam)
                    {
                        string text = WindowTextOf(childHWnd);
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            texts.Add(text.Trim());
                        }

                        return true;
                    };
                    EnumChildWindows(hWnd, child, IntPtr.Zero);
                    string joined = string.Join(" | ", texts.ToArray());
                    string title = WindowTextOf(hWnd) ?? string.Empty;
                    if (joined.IndexOf("protection key", StringComparison.OrdinalIgnoreCase) >= 0
                        || joined.IndexOf("Demo Mode", StringComparison.OrdinalIgnoreCase) >= 0
                        || string.Equals(title.Trim(), "Error", StringComparison.OrdinalIgnoreCase)
                            && joined.IndexOf("protection", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        dialog = hWnd;
                        dialogTitle = title;
                        dialogTexts = joined;
                    }

                    return true;
                };
                EnumWindows(collect, IntPtr.Zero);
                if (dialog == IntPtr.Zero)
                {
                    return false;
                }

                _output.WriteLine(
                    "Runtime demo-mode modal found on a tracked pid: title='" + dialogTitle + "' texts=[" + dialogTexts + "]; clicking OK (our own temp Runtime only).");
                IntPtr okButton = IntPtr.Zero;
                EnumWindowProc findOk = delegate (IntPtr childHWnd, IntPtr lParam)
                {
                    if (okButton != IntPtr.Zero
                        || !string.Equals(GetClassName(childHWnd), "BUTTON", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    string text = (WindowTextOf(childHWnd) ?? string.Empty).Trim();
                    int id = GetDlgCtrlID(childHWnd);
                    if (string.Equals(text, "OK", StringComparison.OrdinalIgnoreCase) || id == 1 || id == 2)
                    {
                        okButton = childHWnd;
                    }

                    return true;
                };
                EnumChildWindows(dialog, findOk, IntPtr.Zero);
                if (okButton == IntPtr.Zero)
                {
                    _output.WriteLine("Runtime demo-mode modal has no OK button; leaving it untouched.");
                    return false;
                }

                PostMessage(okButton, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(1000);
                bool gone = !IsWindow(dialog);
                _output.WriteLine("Runtime demo-mode modal OK clicked; dialog gone=" + gone + ".");
                return gone;
            }

            /// <summary>
            /// Tear down ONLY Runtime processes absent from
            /// <paramref name="beforePids"/> (this test's own launch tree):
            /// graceful CloseMainWindow first, then Kill sweeps until the
            /// tracked set is empty (bounded). Foreign PIDs are never touched.
            /// </summary>
            public void TeardownRuntimeProcesses(List<int> beforePids)
            {
                var before = new HashSet<int>(beforePids);
                for (int sweep = 1; sweep <= 4; sweep++)
                {
                    List<int> owned = SnapshotRuntimePids().Where(pid => !before.Contains(pid)).ToList();
                    if (owned.Count == 0)
                    {
                        _output.WriteLine("Runtime teardown sweep " + sweep + ": no owned runtime processes remain.");
                        return;
                    }

                    _output.WriteLine(
                        "Runtime teardown sweep " + sweep + ": owned pids=[" + string.Join(", ", owned.Select(p => p.ToString()).ToArray()) + "].");
                    foreach (int pid in owned)
                    {
                        try
                        {
                            using (Process process = Process.GetProcessById(pid))
                            {
                                bool closed = false;
                                try { closed = process.CloseMainWindow(); } catch { closed = false; }
                                _output.WriteLine("Runtime teardown: pid " + pid + " (" + process.ProcessName + ") CloseMainWindow=" + closed + ".");
                            }
                        }
                        catch (ArgumentException)
                        {
                            // Already exited between snapshot and close.
                        }
                    }

                    Thread.Sleep(5000);
                    foreach (int pid in SnapshotRuntimePids().Where(p => !before.Contains(p)).ToList())
                    {
                        try
                        {
                            using (Process process = Process.GetProcessById(pid))
                            {
                                _output.WriteLine("Runtime teardown: killing owned pid " + pid + " (" + process.ProcessName + ").");
                                process.Kill();
                            }
                        }
                        catch (ArgumentException)
                        {
                            // Already exited.
                        }
                        catch (Exception ex)
                        {
                            _output.WriteLine("Runtime teardown: kill pid " + pid + " failed: " + ex.GetType().Name + ": " + ex.Message);
                        }
                    }

                    Thread.Sleep(2000);
                }

                List<int> remaining = SnapshotRuntimePids().Where(pid => !before.Contains(pid)).ToList();
                _output.WriteLine(
                    "Runtime teardown: remaining owned pids after sweeps=[" + string.Join(", ", remaining.Select(p => p.ToString()).ToArray()) + "] (before-snapshot preserved: [" + string.Join(", ", beforePids.Select(p => p.ToString()).ToArray()) + "]).");
            }

            private bool CommandLineContainsTempIni(string commandLine)
            {
                return !string.IsNullOrEmpty(commandLine)
                    && !string.IsNullOrEmpty(_tempIniPath)
                    && commandLine.IndexOf(_tempIniPath, StringComparison.OrdinalIgnoreCase) >= 0;
            }

            private static string GetProcessCommandLine(int pid)
            {
                try
                {
                    using (var searcher = new ManagementObjectSearcher(
                        "SELECT CommandLine FROM Win32_Process WHERE ProcessId=" + pid))
                    {
                        foreach (ManagementBaseObject result in searcher.Get())
                        {
                            using (result)
                            {
                                return result["CommandLine"] as string;
                            }
                        }
                    }
                }
                catch
                {
                    return null;
                }

                return null;
            }

            private static string DiscoverRealIniPath(string realUserRoot)
            {
                string fromRegistry = null;
                try
                {
                    fromRegistry = new WindowsCitectRegistryReader().GetCitectScadaInfo().DefaultIniPath;
                }
                catch
                {
                    fromRegistry = null;
                }

                if (!string.IsNullOrWhiteSpace(fromRegistry) && File.Exists(fromRegistry))
                {
                    return fromRegistry;
                }

                string dataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                string sibling = dataRoot == null ? null : Path.Combine(dataRoot, "Config", "citect.ini");
                if (sibling != null && File.Exists(sibling))
                {
                    return sibling;
                }

                throw LiveSkip.Because(
                    "LiveCitect skipped: real citect.ini not found (registry DefaultINIPath="
                    + (fromRegistry ?? "(null)") + ", sibling fallback=" + (sibling ?? "(unknown)") + ").");
            }

            // ----------------------------------------------------------
            // Setup copies (read-only sources, temp destinations only)
            // ----------------------------------------------------------

            private static string ComputeSha256Hex(string path)
            {
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (var stream = File.OpenRead(path))
                {
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
                }
            }

            private void CopyRegistryWithRemappedPaths(string realUserRoot)
            {
                string sourceMaster = Path.Combine(realUserRoot, "MASTER.DBF");
                string fixtureMaster = null;
                if (!File.Exists(sourceMaster))
                {
                    string fixtureUserRoot = LocateFixtureDirectory("user-root");
                    fixtureMaster = Path.Combine(fixtureUserRoot, "MASTER.DBF");
                    sourceMaster = fixtureMaster;
                }

                Assert.True(File.Exists(sourceMaster), "No MASTER.DBF registry source found (real User root or fixture).");
                _realMasterSourcePath = sourceMaster;
                _output.WriteLine(
                    "Real MASTER.DBF SHA256 (before): " + ComputeSha256Hex(sourceMaster)
                    + " (" + sourceMaster + ") variant=" + _variant + ".");
                string tempMaster = Path.Combine(_userRoot, "MASTER.DBF");
                File.Copy(sourceMaster, tempMaster);

                if (_variant == RegistryVariant.VerbatimPlaceholderV2
                    || _variant == RegistryVariant.VerbatimFirstV2B
                    || _variant == RegistryVariant.VerbatimMinusSaLibraryV2C
                    || _variant == RegistryVariant.MinimalSystemIncludeG1
                    || _variant == RegistryVariant.ChainSubsetG2
                    || _variant == RegistryVariant.MinimalAlignedG3
                    || _variant == RegistryVariant.RegisteredExampleTabG4
                    || _variant == RegistryVariant.RegisteredExampleOnlyG4b
                    || _variant == RegistryVariant.ValveDemoV3
                    || _variant == RegistryVariant.AnimDemoV31
                    || _variant == RegistryVariant.DesignDemoV32)
                {
                    // V2: verbatim byte copy (no engine rewrite, no
                    // PATH remap) + empty placeholder folders for
                    // every registered project, so "could not be
                    // located" does not fire for uncopied rows. The
                    // DBF sequence's create_project append still
                    // engine-rewrites the file (recorded in the diff).
                    DbfTableFile verbatim = DbfTableFile.ReadFromFile(tempMaster);
                    foreach (DbfRecord record in verbatim.Records)
                    {
                        if (record.IsDeleted)
                        {
                            continue;
                        }

                        string name = Convert.ToString(record.Values["NAME"]).Trim();
                        if (name.Length > 0)
                        {
                            Directory.CreateDirectory(Path.Combine(_userRoot, name));
                        }
                    }

                    _output.WriteLine("V2 verbatim MASTER.DBF copied; placeholder folders created (no remap, no prune).");
                    return;
                }

                DbfTableFile table = DbfTableFile.ReadFromFile(tempMaster);
                DbfFieldDefinition pathField = table.FindField("PATH");
                var names = new List<string>();
                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string name = Convert.ToString(record.Values["NAME"]).Trim();
                    names.Add(name);
                    if (pathField != null)
                    {
                        table.ApplyFieldValue(record.RawBytes, pathField, Path.Combine(_userRoot, name) + "\\");
                        record.Values = table.DecodeRecord(record.RawBytes);
                    }
                }

                File.WriteAllBytes(tempMaster, table.ToBytes());
                foreach (string name in names)
                {
                    Directory.CreateDirectory(Path.Combine(_userRoot, name));
                }
            }

            private void CopyStarterCtz(string starterDirectory, string realUserRoot)
            {
                string dataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (_variant == RegistryVariant.ValveDemoV3 || _variant == RegistryVariant.AnimDemoV31 || _variant == RegistryVariant.DesignDemoV32)
                {
                    // Ticket #41: copy EVERY installed starter archive so
                    // list_starter_styles discovery from the temp sibling
                    // Starter folder sees the SA + Tab (+ SxW) families
                    // exactly as installed (host discovery also sees the
                    // real folder first and dedupes by name).
                    string starterSourceDirectory = dataRoot == null ? null : Path.Combine(dataRoot, "Starter");
                    string[] archives = starterSourceDirectory != null && Directory.Exists(starterSourceDirectory)
                        ? Directory.GetFiles(starterSourceDirectory, "*.ctz")
                        : new string[0];
                    Assert.True(archives.Length > 0,
                        "No starter .ctz archives found beside the real User root (" + (starterSourceDirectory ?? "(unknown)") + ").");
                    foreach (string archive in archives)
                    {
                        CopyFileWithRetry(archive, Path.Combine(starterDirectory, Path.GetFileName(archive)));
                    }

                    _output.WriteLine(
                        "V3 copied " + archives.Length + " starter .ctz archive(s) into the temp Starter folder: ["
                        + string.Join(", ", archives.Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray()) + "].");
                    return;
                }

                string source = dataRoot == null
                    ? null
                    : Path.Combine(dataRoot, "Starter", "Tab_Style_1_HD1080_titlebar.ctz");
                if (source == null || !File.Exists(source))
                {
                    throw LiveSkip.Because(
                        "LiveCitect skipped: default Tab starter "
                        + "'Tab_Style_1_HD1080_titlebar.ctz' not found beside the real User root ("
                        + (source ?? "(unknown)") + ").");
                }

                File.Copy(source, Path.Combine(starterDirectory, Path.GetFileName(source)));
            }

            private void CopyTabIncludeLibraries(string realUserRoot)
            {
                // Phase B alt-ini finding (attempts 1-3): Builder
                // would not stay up / auto-open against a partial
                // Include chain (libraries-only subset). Copy both
                // Include projects in FULL (read-only source ->
                // temp) so the temp chain is a complete,
                // Builder-openable chain: Live17Proj ->
                // Tab_Style_Include -> Library_Controls.
                CopyDirectoryRecursive(
                    Path.Combine(realUserRoot, "Tab_Style_Include"),
                    Path.Combine(_userRoot, "Tab_Style_Include"));
                CopyDirectoryRecursive(
                    Path.Combine(realUserRoot, "Library_Controls"),
                    Path.Combine(_userRoot, "Library_Controls"));

                if (_variant == RegistryVariant.ValveDemoV3 || _variant == RegistryVariant.AnimDemoV31 || _variant == RegistryVariant.DesignDemoV32)
                {
                    // Ticket #41: the V3 gate searches/places real industrial
                    // Symbols/Genies/Templates across the FULL active Include
                    // chain (SA chain by default, Tab+Include on fallback), so
                    // every chain Project folder is copied in FULL (read-only
                    // real source -> temp): System, Include (its .ctl/.ctt
                    // payloads carry the real valve/motor/pump symbols the
                    // catalog must find), SA_Include, SA_Library, SA_Controls.
                    // Remaining shipped projects get tables/indexes only
                    // (compiler chain completeness, Phase M evidence below).
                    foreach (string chainProject in new[]
                    {
                        "System", "Include", "SA_Include", "SA_Library", "SA_Controls"
                    })
                    {
                        string source = Path.Combine(realUserRoot, chainProject);
                        Assert.True(Directory.Exists(source),
                            "V3 chain project folder missing from the real User root: " + source);
                        CopyDirectoryRecursive(source, Path.Combine(_userRoot, chainProject));
                        _output.WriteLine("V3 copied chain project in full: " + chainProject + ".");
                    }

                    foreach (string shipped in new[]
                    {
                        "SxW_Style_Include", "Library_Equipment", "CSV_Include"
                    })
                    {
                        string source = Path.Combine(realUserRoot, shipped);
                        if (Directory.Exists(source))
                        {
                            CopyIncludeProjectTables(source, Path.Combine(_userRoot, shipped));
                        }
                    }

                    return;
                }

                // Phase G variants keep System/Include rows registered,
                // so populate those folders too (otherwise acceptance
                // failures would conflate empty-folder with registry
                // content): System full copy (small); Include tables/
                // indexes/config only (its graphics payloads are not
                // needed by the Live17Proj chain and total ~180MB).
                if (_variant == RegistryVariant.MinimalSystemIncludeG1
                    || _variant == RegistryVariant.ChainSubsetG2
                    || _variant == RegistryVariant.MinimalAlignedG3
                    || _variant == RegistryVariant.RegisteredExampleTabG4
                    || _variant == RegistryVariant.RegisteredExampleOnlyG4b)
                {
                    CopyDirectoryRecursive(
                        Path.Combine(realUserRoot, "System"),
                        Path.Combine(_userRoot, "System"));
                    CopyIncludeProjectTables(
                        Path.Combine(realUserRoot, "Include"),
                        Path.Combine(_userRoot, "Include"));
                    // Phase M live evidence: in the G4 chain the compiler
                    // (CtCmp32) walks the INCLUDE chain and fatals F4002
                    // "Cannot open file" on empty placeholder folders
                    // (SxW_Style_Include, then Library_Equipment, ...).
                    // Copy every shipped system project's tables/indexes
                    // (not multi-MB .ctt payloads) for chain completeness
                    // deterministically instead of hole-by-hole.
                    foreach (string shipped in new[]
                    {
                        "SxW_Style_Include", "Library_Equipment", "CSV_Include",
                        "SA_Include", "SA_Library", "SA_Controls"
                    })
                    {
                        string source = Path.Combine(realUserRoot, shipped);
                        if (Directory.Exists(source))
                        {
                            CopyIncludeProjectTables(source, Path.Combine(_userRoot, shipped));
                        }
                    }
                }

                // Phase I G4/G4b: Example registered — copy its folder at
                // library level (*.ctl/*.ctt/*.ctm + INCLUDE.DBF +
                // PROJECT.CIT; ~2.5MB of .ctl) so registered-context
                // enumeration/probe resolve BOILER in the temp root.
                if (_variant == RegistryVariant.RegisteredExampleTabG4
                    || _variant == RegistryVariant.RegisteredExampleOnlyG4b)
                {
                    CopyLibraryLevelProject(
                        Path.Combine(realUserRoot, "Example"),
                        Path.Combine(_userRoot, "Example"));
                }
            }

            private static void CopyLibraryLevelProject(string sourceDirectory, string destinationDirectory)
            {
                Directory.CreateDirectory(destinationDirectory);
                if (!Directory.Exists(sourceDirectory))
                {
                    return;
                }

                foreach (string file in Directory.GetFiles(sourceDirectory))
                {
                    string extension = Path.GetExtension(file);
                    string fileName = Path.GetFileName(file);
                    if (string.Equals(extension, ".ctl", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extension, ".ctt", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extension, ".ctm", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fileName, "INCLUDE.DBF", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(fileName, "PROJECT.CIT", StringComparison.OrdinalIgnoreCase))
                    {
                        CopyFileWithRetry(file, Path.Combine(destinationDirectory, fileName));
                    }
                }
            }

            private static void CopyIncludeProjectTables(string sourceDirectory, string destinationDirectory)
            {
                Directory.CreateDirectory(destinationDirectory);
                if (!Directory.Exists(sourceDirectory))
                {
                    return;
                }

                foreach (string file in Directory.GetFiles(sourceDirectory))
                {
                    string extension = Path.GetExtension(file);
                    if (string.Equals(extension, ".DBF", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extension, ".NDX", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extension, ".CIT", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extension, ".ini", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(extension, ".pal", StringComparison.OrdinalIgnoreCase))
                    {
                        CopyFileWithRetry(file, Path.Combine(destinationDirectory, Path.GetFileName(file)));
                    }
                }
            }

            /// <summary>
            /// Bounded-retry file copy for fixture setup: a transient
            /// `IOException: The specified network resource or device
            /// is no longer available` was observed copying the large
            /// Include trees (all sources verified readable, no links);
            /// retrying the single file rides over the transient.
            /// </summary>
            private static void CopyFileWithRetry(string source, string destination)
            {
                Exception lastError = null;
                for (int attempt = 1; attempt <= 4; attempt++)
                {
                    try
                    {
                        File.Copy(source, destination, true);
                        return;
                    }
                    catch (IOException ex)
                    {
                        lastError = ex;
                        Thread.Sleep(500 * attempt);
                    }
                }

                throw new IOException(
                    "Fixture copy failed after retries: " + source + " -> " + destination
                    + " (" + (lastError != null ? lastError.Message : "?") + ")", lastError);
            }

            private static void CopyDirectoryRecursive(string sourceDirectory, string destinationDirectory)
            {
                if (!Directory.Exists(sourceDirectory))
                {
                    return;
                }

                Directory.CreateDirectory(destinationDirectory);
                foreach (string file in Directory.GetFiles(sourceDirectory))
                {
                    CopyFileWithRetry(file, Path.Combine(destinationDirectory, Path.GetFileName(file)));
                }

                foreach (string directory in Directory.GetDirectories(sourceDirectory))
                {
                    CopyDirectoryRecursive(directory, Path.Combine(destinationDirectory, Path.GetFileName(directory)));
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
                        break;
                    }

                    DirectoryInfo parent = Directory.GetParent(directory);
                    directory = parent != null ? parent.FullName : null;
                }

                throw LiveSkip.Because("LiveCitect skipped: fixture directory '" + fixtureName + "' not found.");
            }

            // ----------------------------------------------------------
            // Alt-ini Builder lane (ticket #17 Phase B, test-only)
            // ----------------------------------------------------------

            /// <summary>
            /// Copy the real <c>citect.ini</c> (read-only source) into
            /// the temp fixture and redirect exactly these `[CTEDIT]`
            /// keys (every other line preserved verbatim, ANSI/CP1252):
            /// USER → temp User root (Builder registry = temp
            /// MASTER.DBF copy; isolation from the real User root);
            /// LASTDATABASE → the temp Project (auto-open target on
            /// Builder start); LASTDATABASEPATH → the temp Project
            /// directory (companion of LASTDATABASE in the real ini);
            /// Logs → a temp logs dir (keeps Builder diagnostics out
            /// of the real install Logs folder). BIN/DATA/RUN/Config/
            /// Starter/DEPLOY and all other sections stay verbatim.
            /// </summary>
            private string PrepareAltIni()
            {
                Assert.True(File.Exists(_realIniPath), "Real citect.ini not found: " + _realIniPath);
                Encoding iniEncoding = Encoding.GetEncoding(1252);
                string[] lines = File.ReadAllLines(_realIniPath, iniEncoding);

                string builderLogs = Path.Combine(_root, "AppData", "CitechMcp", "builder-logs");
                Directory.CreateDirectory(builderLogs);
                var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "USER", _userRoot },
                    { "LASTDATABASE", EffectiveProjectName },
                    { "LASTDATABASEPATH", _projectDirectory },
                    { "Logs", builderLogs }
                };

                if (_variant == RegistryVariant.DesignDemoV32)
                {
                    // Ticket #55 (ADR-0021 Spike §10 hygiene incident): the
                    // temp Builder transiently rewrote one window-position
                    // value in the REAL citect.ini because the temp ini's
                    // [CTEDIT] Config= still pointed at the real Config dir.
                    // Redirect Config= into the temp sibling Data\Config
                    // (the same dir this lane writes the temp citect.ini
                    // into) and RUN= (the run-project dir in the real ini)
                    // into the temp Project directory, alongside USER= /
                    // Logs= / LASTDATABASE* above.
                    string tempConfigDirectory = Path.Combine(_root, "Data", "Config");
                    Directory.CreateDirectory(tempConfigDirectory);
                    replacements["Config"] = tempConfigDirectory;
                    replacements["RUN"] = _projectDirectory;
                    // Ticket #61 hygiene: DATA= (the Data root holding User/)
                    // also points at the temp Data dir, never the real one.
                    replacements["DATA"] = Path.Combine(_root, "Data");
                    _output.WriteLine(
                        "Alt-ini V3.2 hygiene redirect: [CTEDIT] Config -> '" + tempConfigDirectory
                        + "', RUN -> '" + _projectDirectory + "', DATA -> '" + replacements["DATA"]
                        + "' (Spike §10; real citect.ini must stay byte-identical).");

                    // Live run 1 evidence: with Config= redirected to an
                    // EMPTY temp dir, Studio's Tag Interface init failed
                    // ("Could not initialize Tag Interface System") and no
                    // Builder child ever spawned — the real Config dir
                    // carries tagdriv.ini + driver format files the Tag
                    // Interface reads at init. Seed the temp Config dir
                    // with copies of the real (read-only source) Config
                    // files; the temp citect.ini written below overwrites
                    // the copied ini, so Builder window-position transients
                    // still land in the temp dir only.
                    string realConfigDirectory = Path.GetDirectoryName(_realIniPath);
                    int seededConfigFiles = 0;
                    if (realConfigDirectory != null && Directory.Exists(realConfigDirectory))
                    {
                        foreach (string configFile in Directory.GetFiles(realConfigDirectory))
                        {
                            string destination = Path.Combine(tempConfigDirectory, Path.GetFileName(configFile));
                            File.Copy(configFile, destination, true);
                            // Copies inherit read-only attributes from the
                            // real Config dir; clear them so fixture Dispose
                            // can delete the temp root (live run 2 evidence:
                            // UnauthorizedAccessException on 'OFS.fmt').
                            File.SetAttributes(destination, FileAttributes.Normal);
                            seededConfigFiles++;
                        }
                    }

                    _output.WriteLine(
                        "Alt-ini V3.2 Config seed: copied " + seededConfigFiles
                        + " file(s) from real Config dir '" + realConfigDirectory + "' into temp Config (tagdriv.ini etc.; temp citect.ini overwrites the copy).");
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string section = null;
                int cteditEndIndex = -1;
                for (int i = 0; i < lines.Length; i++)
                {
                    string trimmed = lines[i].Trim();
                    if (trimmed.StartsWith("[") && trimmed.EndsWith("]"))
                    {
                        if (cteditEndIndex < 0 && section != null
                            && string.Equals(section, "CTEDIT", StringComparison.OrdinalIgnoreCase))
                        {
                            cteditEndIndex = i;
                        }

                        section = trimmed.Substring(1, trimmed.Length - 2).Trim();
                        continue;
                    }

                    if (!string.Equals(section, "CTEDIT", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int equals = lines[i].IndexOf('=');
                    if (equals <= 0)
                    {
                        continue;
                    }

                    string key = lines[i].Substring(0, equals).Trim();
                    string newValue;
                    if (replacements.TryGetValue(key, out newValue))
                    {
                        string oldValue = lines[i].Substring(equals + 1).Trim();
                        lines[i] = key + "=" + newValue;
                        seen.Add(key);
                        _output.WriteLine(
                            "Alt-ini [CTEDIT] " + key + ": '" + oldValue + "' -> '" + newValue + "'.");
                    }
                }

                if (cteditEndIndex < 0)
                {
                    cteditEndIndex = lines.Length;
                }

                var missing = replacements
                    .Where(pair => !seen.Contains(pair.Key))
                    .Select(pair => pair.Key + "=" + pair.Value)
                    .ToList();
                if (missing.Count > 0)
                {
                    var rebuilt = new List<string>();
                    rebuilt.AddRange(lines.Take(cteditEndIndex));
                    rebuilt.AddRange(missing);
                    rebuilt.AddRange(lines.Skip(cteditEndIndex));
                    lines = rebuilt.ToArray();
                    _output.WriteLine("Alt-ini appended missing [CTEDIT] keys: " + string.Join(", ", missing.ToArray()) + ".");
                }

                if (_variant == RegistryVariant.ValveDemoV3 || _variant == RegistryVariant.AnimDemoV31 || _variant == RegistryVariant.DesignDemoV32)
                {
                    // Ticket #41: seed a stale machine-local [Page]Startup in
                    // the TEMP ini so configure_computer_setup's conditional
                    // clearing (param.dbf defines [Page]Startup -> INI key
                    // removed, Spike A verdict: INI wins over param.dbf) is
                    // proved live. A marker comment + ScanTime key in the
                    // same section prove surgical preservation of unrelated
                    // lines. Temp copy only; the real ini is never written.
                    var seeded = new List<string>();
                    string pageSection = null;
                    bool pageSeeded = false;
                    bool scanTimePresent = false;
                    foreach (string rawLine in lines)
                    {
                        string trimmedLine = rawLine.Trim();
                        if (trimmedLine.StartsWith("[") && trimmedLine.EndsWith("]"))
                        {
                            pageSection = trimmedLine.Substring(1, trimmedLine.Length - 2).Trim();
                            seeded.Add(rawLine);
                            if (string.Equals(pageSection, "Page", StringComparison.OrdinalIgnoreCase) && !pageSeeded)
                            {
                                seeded.Add("; V3-live-gate preserved comment");
                                pageSeeded = true;
                            }

                            continue;
                        }

                        if (string.Equals(pageSection, "Page", StringComparison.OrdinalIgnoreCase))
                        {
                            int eq = rawLine.IndexOf('=');
                            string pageKey = eq > 0 ? rawLine.Substring(0, eq).Trim() : null;
                            if (string.Equals(pageKey, "Startup", StringComparison.OrdinalIgnoreCase))
                            {
                                _output.WriteLine(
                                    "Alt-ini V3 seed: [Page]Startup '" + rawLine.Substring(eq + 1).Trim() + "' -> 'OldStalePage'.");
                                seeded.Add("Startup=OldStalePage");
                                continue;
                            }

                            if (string.Equals(pageKey, "ScanTime", StringComparison.OrdinalIgnoreCase))
                            {
                                scanTimePresent = true;
                            }
                        }

                        seeded.Add(rawLine);
                    }

                    if (!pageSeeded)
                    {
                        seeded.Add("[Page]");
                        seeded.Add("; V3-live-gate preserved comment");
                        seeded.Add("Startup=OldStalePage");
                        pageSeeded = true;
                    }

                    if (!scanTimePresent)
                    {
                        int startupIndex = seeded.FindIndex(l =>
                            string.Equals(l.Trim(), "Startup=OldStalePage", StringComparison.OrdinalIgnoreCase));
                        seeded.Insert(startupIndex >= 0 ? startupIndex + 1 : seeded.Count, "ScanTime=250");
                    }

                    lines = seeded.ToArray();
                    _output.WriteLine("Alt-ini V3 seed: stale [Page]Startup=OldStalePage + preserved comment + ScanTime=250 written into the temp ini only.");
                }

                // Ticket #41: the V3 temp ini lives at the sibling
                // <dataRoot>\Config\citect.ini the --user-root-isolated
                // resolver (CitectIniPathResolver) resolves for
                // configure_computer_setup / runtime_start, i.e.
                // <temp root>\Data\Config\citect.ini beside the temp
                // <temp root>\Data\User root.
                string configDirectory = (_variant == RegistryVariant.ValveDemoV3 || _variant == RegistryVariant.AnimDemoV31 || _variant == RegistryVariant.DesignDemoV32)
                    ? Path.Combine(_root, "Data", "Config")
                    : Path.Combine(_root, "Config");
                Directory.CreateDirectory(configDirectory);
                string tempIni = Path.Combine(configDirectory, "citect.ini");
                File.WriteAllLines(tempIni, lines, iniEncoding);
                _output.WriteLine("Alt-ini written: '" + tempIni + "' (source '" + _realIniPath + "', rest verbatim).");
                return tempIni;
            }

            /// <summary>
            /// Alt-ini launch lane (ticket #17). Phase C explicitly
            /// selects <paramref name="studioFirst"/> = true:
            /// launch `CitectIDE.exe -i"&lt;temp ini&gt;"` first (the
            /// documented alternative-INI form from the product help
            /// "Using an Alternative INI File"; `/e` belongs to the
            /// Builder-side form Studio passes to CtDraw32, not to
            /// Studio), verify via Win32_Process that Studio AND its
            /// spawned CtDraw32 child carry the temp ini, then poll
            /// the unchanged bridge attach lane for
            /// `ProjectSelected == Live17Proj` (auto-opened from
            /// LASTDATABASE; bound instances are never
            /// ProjectSelect-ed, ADR 0007). Phase B's CtDraw-only
            /// lane (`studioFirst: false`, `CtDraw32.exe
            /// /I"&lt;ini&gt;" /e` — three attempts, modals incl.
            /// "could not communicate with Project Editor", clean
            /// exits) is retained below as documented history.
            /// Failure style: Studio-first failures are a clear FAIL
            /// with the full diagnostic bundle (the lane was
            /// explicitly attempted under `CITECHMCP_LIVECITECT=1`);
            /// the Phase B lane keeps its skip conversion.
            /// Launched processes are closed in Dispose (ini-verified
            /// PIDs only).
            /// </summary>
            public void LaunchAltIniBuilder(bool studioFirst)
            {
                string reason;
                if (LiveGuard.TryGetSkipReason(out reason))
                {
                    throw LiveSkip.Because(
                        reason + " (re-checked immediately before the alt-ini launch; nothing was killed)");
                }

                _attemptStartUtc = DateTime.UtcNow;
                string tempIni = PrepareAltIni();
                _tempIniPath = tempIni;
                string binDirectory = Path.Combine(_realHome, "Bin");

                // Phase D fix 1: prune the temp registry to populated
                // project folders only (eliminates Studio's
                // Remove-Project modals for copied MASTER rows whose
                // folders were never populated in the temp root).
                ApplyRegistryVariant();

                if (studioFirst)
                {
                    LaunchStudioFirst(tempIni);
                }
                else
                {
                    LaunchCtDrawOnly(tempIni);
                }

                // Phase D fix 2 (Studio-first lane): BIND-ONLY poll.
                // Until ProjectSelected == Live17Proj is verified by
                // STA diagnostic reads (GetActiveObject +
                // ProjectSelected), NO bridge attach call is made, so
                // the bridge can never COM-spawn a real-ini
                // `-Embedding` Builder (Phase C attempt 2 hazard).
                // The Phase B CtDraw-only lane keeps its historical
                // bridge AttachOrLaunch poll below.
                bool attached = false;
                bool exitedEarly = false;
                int exitCode = 0;
                ToolException lastError = null;
                string pollTimeline = null;
                string pollLastError = null;
                if (studioFirst)
                {
                    attached = PollBindOnly(120, out pollTimeline, out pollLastError);
                    _output.WriteLine("Bind-only poll timeline: " + pollTimeline);
                }
                else
                {
                    DateTime deadline = DateTime.UtcNow.AddSeconds(180);
                    while (DateTime.UtcNow < deadline && !attached)
                    {
                        if (_childIniMismatch)
                        {
                            break;
                        }

                        if (_builderProcess.HasExited)
                        {
                            exitedEarly = true;
                            exitCode = _builderProcess.ExitCode;
                            break;
                        }

                        try
                        {
                            _bridge.AttachOrLaunch(ProjectName);
                            attached = true;
                        }
                        catch (ToolException tex)
                        {
                            lastError = tex;
                            _output.WriteLine(
                                "Attach poll attempt failed: (" + tex.Code.ToWireString() + "): "
                                + tex.Message + " Details: " + DescribeDetails(tex.Details) + ".");
                            Thread.Sleep(2000);
                        }
                    }
                }

                _output.WriteLine("Alt-ini process observation: " + DescribeCitectProcesses() + ".");

                if (!attached)
                {
                    string diagnostic = DescribeStaDiagnostic();
                    string last = studioFirst
                        ? "bind-only poll last error: " + (pollLastError ?? "(none)")
                        : (lastError == null
                            ? "(no attach attempt completed)"
                            : "(" + lastError.Code.ToWireString() + "): " + lastError.Message
                                + " Details: " + DescribeDetails(lastError.Details));
                    string bundle =
                        "LIVE-BLOCKED alt-ini auto-open (" + (studioFirst ? "Studio-first" : "CtDraw-only")
                        + " lane): ProjectSelected never verified == '" + ProjectName + "'."
                        + (_childIniMismatch
                            ? " INI MISMATCH: a launched process's command line does not contain the temp ini (see process observation). Stop-and-report; no attach-semantics improvisation."
                            : string.Empty)
                        + (exitedEarly
                            ? " Launcher exited early (exit code " + exitCode + ", PID "
                                + (studioFirst ? _studioPid : _builderPid) + ")."
                            : string.Empty)
                        + (studioFirst && !string.IsNullOrEmpty(pollTimeline)
                            ? " Poll timeline: " + pollTimeline + "."
                            : string.Empty)
                        + " Last error: " + last
                        + ". STA diagnostic: " + diagnostic
                        + ". Builder logs: " + DescribeBuilderLogs()
                        + ". Studio logs: " + DescribeStudioLogs()
                        + ". Process observation: " + DescribeCitectProcesses()
                        + ". ini='" + tempIni + "', cwd='" + binDirectory + "'."
                        + " Cleanup closes only ini-verified launched PIDs (see Dispose).";
                    _output.WriteLine(bundle);
                    if (studioFirst)
                    {
                        // Phase C choice: an explicitly attempted lane
                        // under CITECHMCP_LIVECITECT=1 fails loudly
                        // with the bundle (visible in CI/user runs),
                        // rather than silently skipping.
                        Assert.Fail(bundle);
                    }

                    throw LiveSkip.Because(bundle);
                }

                _output.WriteLine(
                    "Alt-ini Builder attached: ProjectSelected verified == '" + ProjectName
                    + "' with no ProjectSelect issued (studio PID " + _studioPid
                    + ", builder PID " + _builderPid + ").");
            }

            /// <summary>
            /// Phase E Experiment 1 per-variant attempt: prepare the
            /// temp ini, apply this fixture's registry variant, launch
            /// Studio (`-i"&lt;temp ini&gt;"`), then bind-only poll
            /// (45s, modal/title/`ProjectSelected` timeline).
            /// Accepted := no "Corrupted or Empty" modal observed AND
            /// Studio still alive with a project-shell title at
            /// window end. The outcome bundle (incl. the V1 byte-diff
            /// summary) is recorded in <see cref="VariantOutcomeSummary"/>.
            /// </summary>
            public bool AttemptStudioVariant()
            {
                _attemptStartUtc = DateTime.UtcNow;
                string tempIni = PrepareAltIni();
                _tempIniPath = tempIni;
                ApplyRegistryVariant();
                LaunchStudioFirst(tempIni);

                bool verified = PollBindOnly(45, out string timeline, out string lastError);
                LastAttemptVerified = verified;
                LastSelectedProject = ExtractLastSelectedProject(timeline);
                bool corruption = !string.IsNullOrEmpty(timeline)
                    && timeline.IndexOf("Corrupted or Empty", StringComparison.OrdinalIgnoreCase) >= 0;
                bool studioAlive = _studioProcess != null && !_studioProcess.HasExited;
                string title = string.Empty;
                if (studioAlive)
                {
                    try { title = _studioProcess.MainWindowTitle ?? string.Empty; }
                    catch { title = string.Empty; }
                }

                bool titleStable = title.IndexOf("Citect Studio", StringComparison.OrdinalIgnoreCase) >= 0;
                bool accepted = !corruption && studioAlive && titleStable;
                VariantOutcomeSummary =
                    "variant=" + _variant + " accepted=" + accepted
                    + " corruptionModal=" + corruption
                    + " verifiedSelected=" + verified
                    + " lastSelected='" + (LastSelectedProject ?? "(none)") + "'"
                    + " studioAlive=" + studioAlive
                    + " title='" + title + "'"
                    + " timeline=" + timeline
                    + " lastError=" + lastError
                    + " diff=" + _registryDiffSummary
                    + " processes=" + DescribeCitectProcesses()
                    + " studioLogs=" + DescribeStudioLogs();
                _output.WriteLine("Variant " + _variant + " outcome: " + VariantOutcomeSummary);
                return accepted;
            }

            /// <summary>
            /// Phase E Experiment 2: with Studio resident on the
            /// accepted temp registry, pair-launch Builder with the
            /// SAME temp ini (`/I"&lt;temp ini&gt;" /e`, the form
            /// Studio itself uses for its child) if Studio has not
            /// already spawned one, then bind-only poll (120s) for
            /// `ProjectSelected == Live17Proj`. Bridge attach calls
            /// remain forbidden during the poll.
            /// </summary>
            public bool LaunchPairedBuilderAndPoll()
            {
                foreach (string name in new[] { "CitectIDE", "CtDraw32" })
                {
                    Process[] processes = Process.GetProcessesByName(name);
                    try
                    {
                        foreach (Process process in processes)
                        {
                            if (!_launchedPids.Contains(process.Id))
                            {
                                PairedDiagnostic =
                                    "foreign " + name + " PID " + process.Id
                                    + " present before paired launch (not launched this phase); stopping.";
                                _output.WriteLine("Paired launch: " + PairedDiagnostic);
                                return false;
                            }
                        }
                    }
                    finally
                    {
                        foreach (Process process in processes)
                        {
                            process.Dispose();
                        }
                    }
                }

                _attemptStartUtc = DateTime.UtcNow;
                if (_builderPid == 0)
                {
                    TrackCtDrawChildren();
                }

                if (_builderPid == 0)
                {
                    LaunchCtDrawOnly(_tempIniPath);
                }
                else
                {
                    _output.WriteLine(
                        "Paired launch: Studio-spawned CtDraw32 PID " + _builderPid + " already present; not relaunched.");
                }

                bool verified = PollBindOnly(120, out string timeline, out string lastError);

                // Phase E Experiment 2b — at most ONE documented
                // variant: the Extensibility-help ProjectSelect
                // command ("Selects the passed project as the current
                // project", help ProjectSelect.html), invoked
                // harness-side only on the suite-launched temp-ini
                // instance. Production attach semantics are unchanged:
                // the bridge still only binds/verifies afterwards.
                // Tried only when the poll ended bound-but-wrong-project
                // (Builder alive), never as a blind first resort.
                string variantResult = "(not attempted)";
                if (!verified && CurrentBuilderPids().Count > 0)
                {
                    variantResult = TrySelectProjectViaSta(EffectiveProjectName);
                    _output.WriteLine("Paired variant ProjectSelect('" + EffectiveProjectName + "'): " + variantResult);
                    if (!verified)
                    {
                        bool repoll = PollBindOnly(30, out string repollTimeline, out string repollError);
                        timeline = (timeline ?? string.Empty) + " | variant: " + variantResult
                            + " | repoll: " + repollTimeline;
                        lastError = repollError;
                        verified = repoll;
                    }
                }

                PairedDiagnostic =
                    "paired launch: builderPid=" + _builderPid + " verified=" + verified
                    + " timeline=" + timeline
                    + " lastError=" + lastError
                    + " processes=" + DescribeCitectProcesses()
                    + " studioLogs=" + DescribeStudioLogs()
                    + " builderLogs=" + DescribeBuilderLogs();
                _output.WriteLine("Paired launch diagnostic: " + PairedDiagnostic);
                return verified;
            }

            /// <summary>Ticket #61: plain standalone Graphics Builder launch
            /// (`CtDraw32.exe /I"<temp ini>"`, NO `/e` Studio-child switch)
            /// with the same detached-window hygiene as LaunchCtDrawOnly.</summary>
            private void LaunchCtDrawStandalone(string tempIni)
            {
                string exe = Path.Combine(_realHome, "Bin", "CTDRAW32.EXE");
                Assert.True(File.Exists(exe), "CtDraw32.exe not found at: " + exe);
                string binDirectory = Path.GetDirectoryName(exe);

                var startInfo = new ProcessStartInfo(exe, "/I\"" + tempIni + "\"");
                startInfo.WorkingDirectory = binDirectory;
                startInfo.UseShellExecute = true;
                _builderProcess = Process.Start(startInfo);
                _builderPid = _builderProcess.Id;
                _launchedPids.Add(_builderPid);
                _output.WriteLine(
                    "Alt-ini standalone Builder launched (no /e): PID=" + _builderPid + ", exe='" + exe
                    + "', args='/I\"" + tempIni + "\"', cwd='" + binDirectory + "'.");
            }

            /// <summary>Ticket #61: launch Graphics Builder STANDALONE with
            /// the temp ini (CtDraw32.exe /I tempIni /e) after the
            /// Studio-first session has been fully closed, then bind-only
            /// poll for ProjectSelected == EffectiveProjectName. This is
            /// the only lane where a Builder exists while Studio is closed
            /// (closing Studio also closes its Builder child — live run 1
            /// evidence), which create_graphics_page(set_as_startup:true)
            /// requires. The bridge never spawns a Builder here (bind-only
            /// poll, ADR 0007): a bridge-spawned instance would carry the
            /// real ini.</summary>
            public bool LaunchStandaloneBuilderOnlyAndPoll()
            {
                if (_builderProcess != null)
                {
                    try { _builderProcess.Dispose(); } catch { }
                    _builderProcess = null;
                }

                if (_studioProcess != null)
                {
                    try { _studioProcess.Dispose(); } catch { }
                    _studioProcess = null;
                }

                _launchedPids.Clear();
                _builderPid = 0;
                _studioPid = 0;
                _childIniMismatch = false;
                _attemptStartUtc = DateTime.UtcNow;
                // Live evidence: run 9 showed PageThumbnailToClipboard
                // raising DISP_E_EXCEPTION (0x80020009) in the no-/e
                // standalone form, while the ADR-0022 spike proved it in
                // the Studio-child /e form. The /e companion is now fine:
                // the ticket #61 companion-aware lockout ignores it.
                LaunchCtDrawOnly(_tempIniPath);

                bool verified = false;
                string timeline = string.Empty;
                string lastError = "(none)";
                for (int attempt = 1; attempt <= 4 && !verified; attempt++)
                {
                    verified = PollBindOnly(30, out string chunkTimeline, out string chunkError);
                    timeline = (timeline + " | attempt" + attempt + ": " + chunkTimeline).Trim();
                    lastError = chunkError;
                    if (!verified)
                    {
                        int dismissed = DismissBuilderDialogsContaining("Project Editor");
                        int fieldsDismissed = DismissBuilderGetFieldsInfoDialogs();
                        _output.WriteLine(
                            "Standalone builder attempt " + attempt + ": not verified; dismissed "
                            + dismissed + " Project Editor dialog(s) and " + fieldsDismissed
                            + " Get Fields Info dialog(s) on this Builder.");
                        Thread.Sleep(1000);
                    }
                }

                PairedDiagnostic =
                    "standalone builder-only: builderPid=" + _builderPid + " verified=" + verified
                    + " timeline=" + timeline + " lastError=" + lastError
                    + " processes=" + DescribeCitectProcesses();
                _output.WriteLine("Standalone builder-only diagnostic: " + PairedDiagnostic);
                LastAttemptVerified = verified;
                return verified;
            }

            /// <summary>
            /// Phase C launch: `CitectIDE.exe -i"&lt;temp ini&gt;"`
            /// (documented alternative-INI form; product help
            /// "Using an Alternative INI File" uses `-i"...\MY.INI"`
            /// for CitectIDE.exe/citect32.exe), then bounded-wait
            /// for the spawned CtDraw32 child, verifying both
            /// command lines carry the temp ini (Win32_Process).
            /// </summary>
            private void LaunchStudioFirst(string tempIni)
            {
                string exe = Path.Combine(_realHome, "Bin", "CitectIDE", "CitectIDE.exe");
                Assert.True(File.Exists(exe), "CitectIDE.exe not found at: " + exe);
                string workingDirectory = Path.GetDirectoryName(exe);

                var startInfo = new ProcessStartInfo(exe, "-i\"" + tempIni + "\"");
                startInfo.WorkingDirectory = workingDirectory;
                startInfo.UseShellExecute = true;
                _studioProcess = Process.Start(startInfo);
                _studioPid = _studioProcess.Id;
                _launchedPids.Add(_studioPid);
                _output.WriteLine(
                    "Studio-first alt-ini launched: PID=" + _studioPid + ", exe='" + exe
                    + "', args='-i\"" + tempIni + "\"', cwd='" + workingDirectory + "'.");

                string studioCommandLine = GetProcessCommandLine(_studioPid);
                _output.WriteLine(
                    "Studio CommandLine (Win32_Process read-back): " + (studioCommandLine ?? "(unavailable)")
                    + " tempIniMatch=" + CommandLineContainsTempIni(studioCommandLine) + ".");
                if (studioCommandLine != null && !CommandLineContainsTempIni(studioCommandLine))
                {
                    _childIniMismatch = true;
                }

                // No child-wait here (Phase D): the bind-only poll
                // discovers/tracks the CtDraw32 child itself.
            }

            /// <summary>
            /// Phase B lane (retained as documented history):
            /// standalone `CtDraw32.exe /I"&lt;temp ini&gt;" /e`.
            /// Three attempts presented "could not communicate with
            /// Project Editor" modals and exited cleanly without a
            /// verifiable attach (see ADR 0009 addendum).
            /// </summary>
            private void LaunchCtDrawOnly(string tempIni)
            {
                string exe = Path.Combine(_realHome, "Bin", "CTDRAW32.EXE");
                Assert.True(File.Exists(exe), "CtDraw32.exe not found at: " + exe);
                string binDirectory = Path.GetDirectoryName(exe);

                var startInfo = new ProcessStartInfo(exe, "/I\"" + tempIni + "\" /e");
                startInfo.WorkingDirectory = binDirectory;
                // UseShellExecute=true: detached window process with
                // no inherited runner pipes (inherited handles made
                // the runner shell hang in Phase B attempt 1) and no
                // redirected stdin (a redirected/closed stdin made
                // CtDraw32 exit cleanly in Phase B attempt 2).
                startInfo.UseShellExecute = true;
                _builderProcess = Process.Start(startInfo);
                _builderPid = _builderProcess.Id;
                _launchedPids.Add(_builderPid);
                _output.WriteLine(
                    "Alt-ini Builder launched: PID=" + _builderPid + ", exe='" + exe
                    + "', args='/I\"" + tempIni + "\" /e', cwd='" + binDirectory + "'.");
            }

            /// <summary>
            /// Phase D fix 1: rewrite the temp `MASTER.DBF` (temp copy
            /// only, Core DBF engine) keeping ONLY live rows whose
            /// project folder exists in the temp root AND is populated
            /// (the full-copied Include projects + the project created
            /// by the DBF sequence). The copied real registry lists
            /// projects whose folders were never populated here;
            /// Studio prunes those with "Remove Project" modals
            /// ("project could not be located"), which is eliminated
            /// by keeping the temp registry exactly the populated set.
            /// Logs kept vs pruned names and verifies `list_projects`
            /// returns exactly the kept rows.
            /// </summary>
            /// <summary>
            /// Phase E variant dispatch (temp copy only).
            /// V1: engine prune (Phase D form) + byte-diff vs real source.
            /// V2: verbatim (no prune) — note the DBF sequence's
            /// `create_project` registration already engine-rewrote
            /// the file once by appending Live17Proj; that is recorded
            /// in the diff rather than hidden.
            /// V3: raw-byte filter prune (header/EOF/trailing bytes
            /// preserved exactly; only record-count field patched).
            /// </summary>
            private void ApplyRegistryVariant()
            {
                switch (_variant)
                {
                    case RegistryVariant.VerbatimPlaceholderV2:
                        string masterPath = Path.Combine(_userRoot, "MASTER.DBF");
                        _registryDiffSummary = DescribeMasterDiff(
                            File.ReadAllBytes(_realMasterSourcePath), File.ReadAllBytes(masterPath));
                        _output.WriteLine(
                            "V2 verbatim registry (no prune). Diff vs real: " + _registryDiffSummary);
                        ToolResult listed = Call("list_projects", Args());
                        Dictionary<string, object> data = DataOf(listed);
                        var names = new List<string>();
                        foreach (object item in Assert.IsType<List<object>>(data["projects"]))
                        {
                            names.Add(Convert.ToString(((Dictionary<string, object>)item)["name"]));
                        }

                        Assert.Contains(ProjectName, names);
                        _output.WriteLine(
                            "V2 registry verified via list_projects: " + names.Count
                            + " rows incl. " + ProjectName + " (append step engine-rewrote the file once).");
                        break;

                    case RegistryVariant.RawBytePrunedV3:
                        PruneTempRegistryRawBytes();
                        break;

                    case RegistryVariant.VerbatimFirstV2B:
                        RelocateLive17ProjToFirst();
                        break;

                    case RegistryVariant.VerbatimMinusSaLibraryV2C:
                        RemoveSaLibraryRecordRaw();
                        break;

                    case RegistryVariant.MinimalSystemIncludeG1:
                        FilterMasterRowsRaw(
                            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                { "System", "Include", ProjectName },
                            "G1");
                        break;

                    case RegistryVariant.ChainSubsetG2:
                        FilterMasterRowsRaw(
                            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                { "System", "Include", "Tab_Style_Include", "Library_Controls", ProjectName },
                            "G2");
                        break;

                    case RegistryVariant.MinimalAlignedG3:
                        // Phase P completeness: restore Tab_Style_Include +
                        // Library_Controls rows (verbatim) and keep the own
                        // INCLUDE.DBF Tab row intact (chain-complete for
                        // compile; Phase G's row removal caused E2031-class
                        // unresolved-Cicode artifacts). Selection must still
                        // verify Live17Proj (production stamp).
                        FilterMasterRowsRaw(
                            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                { "System", "Include", "Tab_Style_Include", "Library_Controls", ProjectName },
                            "G3-complete");
                        VerifyProductionStamp();
                        CopyLibrariesIntoOwnProject();
                        break;

                    case RegistryVariant.RegisteredExampleTabG4:
                        FilterMasterRowsRaw(
                            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                { "System", "Include", "Tab_Style_Include", "Library_Controls", "Example", ProjectName },
                            "G4");
                        VerifyProductionStamp();
                        CopyLibrariesIntoOwnProject();
                        AppendExampleIncludeRow();
                        break;

                    case RegistryVariant.RegisteredExampleOnlyG4b:
                        FilterMasterRowsRaw(
                            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                { "System", "Include", "Example", ProjectName },
                            "G4b");
                        VerifyProductionStamp();
                        CopyLibrariesIntoOwnProject();
                        AppendExampleIncludeRow();
                        RemoveTabIncludeRowFromOwnProject();
                        break;

                    case RegistryVariant.ValveDemoV3:
                    case RegistryVariant.AnimDemoV31:
                    case RegistryVariant.DesignDemoV32:
                        // Ticket #41: keep exactly the active Starter-Style
                        // chain registered (verbatim rows) so Studio/Builder
                        // resolve the chain from the temp root. SA default:
                        // System/Include/SA_Include/SA_Library/SA_Controls;
                        // Tab fallback: System/Include/Tab_Style_Include/
                        // Library_Controls. No own-dir library copies: the
                        // chain folders are copied in full and placements
                        // name their explicit source Project.
                        HashSet<string> v3Keep = string.Equals(_v3StarterStyle, "tab_style", StringComparison.OrdinalIgnoreCase)
                            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                { "System", "Include", "Tab_Style_Include", "Library_Controls", EffectiveProjectName }
                            : new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                                { "System", "Include", "SA_Include", "SA_Library", "SA_Controls", EffectiveProjectName };
                        FilterMasterRowsRaw(v3Keep, "V3-" + _v3StarterStyle);
                        VerifyProductionStamp();
                        _output.WriteLine(
                            "V3 registry: no own-dir library copies (full chain folders copied at fixture build; explicit library_project_name placements resolve source Projects).");
                        break;

                    default:
                        PruneTempRegistryEngine();
                        break;
                }
            }

            private static void ParseMasterNameField(byte[] bytes, int headerLength, out int nameOffset, out int nameWidth)
            {
                Encoding ansi = Encoding.GetEncoding(1252);
                nameOffset = -1;
                nameWidth = 0;
                int runningOffset = 1;
                int fieldOffset = 32;
                while (fieldOffset < headerLength && bytes[fieldOffset] != 0x0D)
                {
                    int length = 0;
                    while (length < 11 && bytes[fieldOffset + length] != 0)
                    {
                        length++;
                    }

                    string fieldName = ansi.GetString(bytes, fieldOffset, length).Trim();
                    int width = bytes[fieldOffset + 16];
                    if (string.Equals(fieldName, "NAME", StringComparison.OrdinalIgnoreCase))
                    {
                        nameOffset = runningOffset;
                        nameWidth = width;
                    }

                    runningOffset += width;
                    fieldOffset += 32;
                }
            }

            private List<byte[]> ReadMasterChunks(byte[] original, int headerLength, int recordLength, int recordCount, int nameOffset, int nameWidth, out List<string> names)
            {
                Encoding ansi = Encoding.GetEncoding(1252);
                names = new List<string>();
                var chunks = new List<byte[]>();
                for (int i = 0; i < recordCount; i++)
                {
                    int start = headerLength + i * recordLength;
                    var chunk = new byte[recordLength];
                    Array.Copy(original, start, chunk, 0, recordLength);
                    chunks.Add(chunk);
                    names.Add(ansi.GetString(original, start + nameOffset, nameWidth).Trim());
                }

                return chunks;
            }

            /// <summary>
            /// Phase F V-B: relocate the Live17Proj record to the
            /// FIRST record position in the temp MASTER copy by raw
            /// record relocation (all other records/bytes/order and
            /// the record count preserved exactly).
            /// </summary>
            private void RelocateLive17ProjToFirst()
            {
                string masterPath = Path.Combine(_userRoot, "MASTER.DBF");
                byte[] original = File.ReadAllBytes(masterPath);
                int recordCount = BitConverter.ToInt32(original, 4);
                int headerLength = BitConverter.ToUInt16(original, 8);
                int recordLength = BitConverter.ToUInt16(original, 10);
                int nameOffset, nameWidth;
                ParseMasterNameField(original, headerLength, out nameOffset, out nameWidth);
                Assert.True(nameOffset > 0, "MASTER.DBF NAME field not found for relocation.");
                List<string> names;
                List<byte[]> chunks = ReadMasterChunks(original, headerLength, recordLength, recordCount, nameOffset, nameWidth, out names);
                int index = names.FindIndex(n => string.Equals(n, ProjectName, StringComparison.OrdinalIgnoreCase));
                Assert.True(index >= 0, "Live17Proj record not found in temp MASTER for relocation.");

                var rebuilt = new List<byte>();
                byte[] header = new byte[headerLength];
                Array.Copy(original, 0, header, 0, headerLength);
                rebuilt.AddRange(header);
                rebuilt.AddRange(chunks[index]);
                for (int i = 0; i < chunks.Count; i++)
                {
                    if (i != index)
                    {
                        rebuilt.AddRange(chunks[i]);
                    }
                }

                int trailerStart = headerLength + recordCount * recordLength;
                if (trailerStart < original.Length)
                {
                    var trailer = new byte[original.Length - trailerStart];
                    Array.Copy(original, trailerStart, trailer, 0, trailer.Length);
                    rebuilt.AddRange(trailer);
                }

                File.WriteAllBytes(masterPath, rebuilt.ToArray());
                _registryDiffSummary = DescribeMasterDiff(
                    File.ReadAllBytes(_realMasterSourcePath), rebuilt.ToArray());
                DbfTableFile verify = DbfTableFile.ReadFromFile(masterPath);
                string firstName = Convert.ToString(verify.Records[0].Values["NAME"]).Trim();
                Assert.Equal(ProjectName, firstName);
                _output.WriteLine(
                    "V-B relocated " + ProjectName + " from record index " + index + " to first. Diff vs real: "
                    + _registryDiffSummary);

                ToolResult listed = Call("list_projects", Args());
                Dictionary<string, object> data = DataOf(listed);
                var listedNames = new List<string>();
                foreach (object item in Assert.IsType<List<object>>(data["projects"]))
                {
                    listedNames.Add(Convert.ToString(((Dictionary<string, object>)item)["name"]));
                }

                Assert.Contains(ProjectName, listedNames);
                _output.WriteLine(
                    "V-B registry verified via list_projects: " + listedNames.Count + " rows incl. " + ProjectName + ".");
            }

            /// <summary>
            /// Phase F V-C: remove ONLY the SA_Library row from the
            /// temp MASTER copy by raw single-record filter (all other
            /// bytes/order preserved; only the record-count field
            /// patched). Placeholders remain as V2.
            /// </summary>
            private void RemoveSaLibraryRecordRaw()
            {
                string masterPath = Path.Combine(_userRoot, "MASTER.DBF");
                byte[] original = File.ReadAllBytes(masterPath);
                int recordCount = BitConverter.ToInt32(original, 4);
                int headerLength = BitConverter.ToUInt16(original, 8);
                int recordLength = BitConverter.ToUInt16(original, 10);
                int nameOffset, nameWidth;
                ParseMasterNameField(original, headerLength, out nameOffset, out nameWidth);
                Assert.True(nameOffset > 0, "MASTER.DBF NAME field not found for SA_Library filter.");
                List<string> names;
                List<byte[]> chunks = ReadMasterChunks(original, headerLength, recordLength, recordCount, nameOffset, nameWidth, out names);

                var keptChunks = new List<byte[]>();
                var removed = new List<string>();
                for (int i = 0; i < chunks.Count; i++)
                {
                    if (string.Equals(names[i], "SA_Library", StringComparison.OrdinalIgnoreCase))
                    {
                        removed.Add(names[i]);
                    }
                    else
                    {
                        keptChunks.Add(chunks[i]);
                    }
                }

                var rebuilt = new List<byte>();
                byte[] header = new byte[headerLength];
                Array.Copy(original, 0, header, 0, headerLength);
                Array.Copy(BitConverter.GetBytes(keptChunks.Count), 0, header, 4, 4);
                rebuilt.AddRange(header);
                foreach (byte[] chunk in keptChunks)
                {
                    rebuilt.AddRange(chunk);
                }

                int trailerStart = headerLength + recordCount * recordLength;
                if (trailerStart < original.Length)
                {
                    var trailer = new byte[original.Length - trailerStart];
                    Array.Copy(original, trailerStart, trailer, 0, trailer.Length);
                    rebuilt.AddRange(trailer);
                }

                File.WriteAllBytes(masterPath, rebuilt.ToArray());
                _registryDiffSummary = DescribeMasterDiff(
                    File.ReadAllBytes(_realMasterSourcePath), rebuilt.ToArray());
                _output.WriteLine(
                    "V-C removed SA_Library row(s): [" + string.Join(", ", removed.ToArray())
                    + "] diff vs real: " + _registryDiffSummary);

                ToolResult listed = Call("list_projects", Args());
                Dictionary<string, object> data = DataOf(listed);
                var listedNames = new List<string>();
                foreach (object item in Assert.IsType<List<object>>(data["projects"]))
                {
                    listedNames.Add(Convert.ToString(((Dictionary<string, object>)item)["name"]));
                }

                Assert.Contains(ProjectName, listedNames);
                Assert.DoesNotContain(listedNames, n => string.Equals(n, "SA_Library", StringComparison.OrdinalIgnoreCase));
                _output.WriteLine(
                    "V-C registry verified via list_projects: " + listedNames.Count
                    + " rows, Live17Proj present, SA_Library absent.");
            }

            /// <summary>
            /// Phase G minimal-registry construction: raw byte filter
            /// keeping only records whose NAME is in
            /// <paramref name="keepNames"/> (all other bytes/order and
            /// the trailer preserved; only the record-count header
            /// field patched). Verifies `list_projects` returns
            /// exactly the kept live names.
            /// </summary>
            private void FilterMasterRowsRaw(HashSet<string> keepNames, string label)
            {
                string masterPath = Path.Combine(_userRoot, "MASTER.DBF");
                byte[] original = File.ReadAllBytes(masterPath);
                int recordCount = BitConverter.ToInt32(original, 4);
                int headerLength = BitConverter.ToUInt16(original, 8);
                int recordLength = BitConverter.ToUInt16(original, 10);
                int nameOffset, nameWidth;
                ParseMasterNameField(original, headerLength, out nameOffset, out nameWidth);
                Assert.True(nameOffset > 0, "MASTER.DBF NAME field not found for " + label + " filter.");
                List<string> names;
                List<byte[]> chunks = ReadMasterChunks(original, headerLength, recordLength, recordCount, nameOffset, nameWidth, out names);

                var keptNames = new List<string>();
                var prunedNames = new List<string>();
                var keptChunks = new List<byte[]>();
                for (int i = 0; i < chunks.Count; i++)
                {
                    if (keepNames.Contains(names[i]))
                    {
                        keptChunks.Add(chunks[i]);
                        if (!keptNames.Contains(names[i]))
                        {
                            keptNames.Add(names[i]);
                        }
                    }
                    else
                    {
                        prunedNames.Add(names[i]);
                    }
                }

                var rebuilt = new List<byte>();
                byte[] header = new byte[headerLength];
                Array.Copy(original, 0, header, 0, headerLength);
                Array.Copy(BitConverter.GetBytes(keptChunks.Count), 0, header, 4, 4);
                rebuilt.AddRange(header);
                foreach (byte[] chunk in keptChunks)
                {
                    rebuilt.AddRange(chunk);
                }

                int trailerStart = headerLength + recordCount * recordLength;
                if (trailerStart < original.Length)
                {
                    var trailer = new byte[original.Length - trailerStart];
                    Array.Copy(original, trailerStart, trailer, 0, trailer.Length);
                    rebuilt.AddRange(trailer);
                }

                File.WriteAllBytes(masterPath, rebuilt.ToArray());
                _registryDiffSummary = DescribeMasterDiff(
                    File.ReadAllBytes(_realMasterSourcePath), rebuilt.ToArray());
                _output.WriteLine(
                    label + " minimal registry: kept=[" + string.Join(", ", keptNames.ToArray())
                    + "] pruned=[" + string.Join(", ", prunedNames.ToArray()) + "] diff vs real: "
                    + _registryDiffSummary);

                ToolResult listed = Call("list_projects", Args());
                Dictionary<string, object> data = DataOf(listed);
                var listedNames = new List<string>();
                foreach (object item in Assert.IsType<List<object>>(data["projects"]))
                {
                    listedNames.Add(Convert.ToString(((Dictionary<string, object>)item)["name"]));
                }

                Assert.Equal(
                    keptNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
                    listedNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());
                _output.WriteLine(label + " registry verified via list_projects: exactly the kept rows.");
            }

            /// <summary>
            /// Phase H: production `create_project` now stamps the
            /// PROJECT.CIT internal name itself (ProjectCitReader);
            /// the harness only verifies the stamp after the DBF
            /// sequence (no manual alignment anymore).
            /// </summary>
            private void VerifyProductionStamp()
            {
                string internalName = ProjectCitReader.TryReadInternalName(_projectDirectory);
                Assert.True(
                    string.Equals(internalName, EffectiveProjectName, StringComparison.OrdinalIgnoreCase),
                    "Production PROJECT.CIT stamp missing: internal name='" + (internalName ?? "(null)")
                    + "' expected '" + EffectiveProjectName + "'.");
                _output.WriteLine(
                    "Production PROJECT.CIT stamp verified: internal name == '" + EffectiveProjectName + "'.");
            }

            /// <summary>
            /// Phase G G3 library reachability (temp copies only):
            /// the minimal registry deliberately leaves
            /// Tab_Style_Include unregistered (registering it flips
            /// Builder's default selection to LIBRARY_CONTROLS), so
            /// copy the chain libraries the sequence needs
            /// (`tab_base.ctl`, `tab_style_1.ctt`) from the copied
            /// Tab_Style_Include folder into the temp project's own
            /// folder, where both the Core resolvers and Builder
            /// library resolution find own-project libraries.
            /// </summary>
            private void CopyLibrariesIntoOwnProject()
            {
                string sourceDirectory = Path.Combine(_userRoot, "Tab_Style_Include");
                foreach (string fileName in new[] { "tab_base.ctl", "tab_style_1.ctt" })
                {
                    // Phase I: in G4 the Tab_Style_Include project is
                    // registered, so template resolution/enumeration
                    // must use that registered context — an own-dir copy
                    // shadows it (Core own-first) and type-3 enumeration
                    // there returns nothing (Phase H evidence).
                    if (_variant == RegistryVariant.RegisteredExampleTabG4
                        && string.Equals(fileName, "tab_style_1.ctt", StringComparison.OrdinalIgnoreCase))
                    {
                        _output.WriteLine(
                            "G4: not copying tab_style_1.ctt own-dir (registered Tab_Style_Include context wins).");
                        continue;
                    }

                    string source = Path.Combine(sourceDirectory, fileName);
                    Assert.True(File.Exists(source), "Chain library missing from copied Tab_Style_Include: " + source);
                    string destination = Path.Combine(_projectDirectory, fileName);
                    CopyFileWithRetry(source, destination);
                    _output.WriteLine(
                        "G3 copied chain library into own project: " + fileName + " -> " + destination + ".");
                }

                // Phase G evidence: tab_base.ctl enumerates zero type-1
                // Genies (its objects are type-0 Symbols), so also copy
                // Library_Controls' Progress.ctl (the chain tail's genie
                // library) into the own project for discovery.
                string progressSource = Path.Combine(_userRoot, "Library_Controls", "Progress.ctl");
                Assert.True(File.Exists(progressSource), "Progress.ctl missing from copied Library_Controls: " + progressSource);
                CopyFileWithRetry(progressSource, Path.Combine(_projectDirectory, "Progress.ctl"));
                _output.WriteLine("G3 copied chain library into own project: Progress.ctl (from Library_Controls).");

                // Phase G evidence: tab_base/global/Progress enumerate
                // zero type-1 Genies (tab_base objects are Symbols).
                // Also copy all SA_Library .ctl libraries (read-only
                // real source -> temp own project) so discovery can
                // enumerate/probe actual type-1 Genies.
                string saDirectory = Path.Combine(_realUserRoot, "SA_Library");
                Assert.True(Directory.Exists(saDirectory), "Real SA_Library folder missing: " + saDirectory);
                foreach (string source in Directory.GetFiles(saDirectory, "*.ctl"))
                {
                    string fileName = Path.GetFileName(source);
                    CopyFileWithRetry(source, Path.Combine(_projectDirectory, fileName));
                    _output.WriteLine("G3 copied SA library into own project: " + fileName + " (from SA_Library).");
                }

                // Phase G evidence: tab_base/global/Progress/SA .ctl
                // libraries enumerate zero type-1 Genies. The product
                // help's own probe example uses library "motors" /
                // object "Motor_2_east" in project "Include" — copy
                // MOTORS.CTL (real Include folder, read-only source)
                // into the own project for enumeration/probe.
                string motorsSource = Directory.GetFiles(
                    Path.Combine(_realUserRoot, "Include"), "*.ctl")
                    .FirstOrDefault(f => string.Equals(
                        Path.GetFileName(f), "MOTORS.CTL", StringComparison.OrdinalIgnoreCase));
                Assert.True(motorsSource != null, "MOTORS.CTL not found in real Include folder.");
                CopyFileWithRetry(motorsSource, Path.Combine(_projectDirectory, "MOTORS.CTL"));
                _output.WriteLine("G3 copied Include library into own project: MOTORS.CTL (from Include).");

                // Phase H hunt: if the registered-context hunt found a
                // type-1 Genie in some source project's library, copy
                // that .ctl into the own project for probe/placement.
                if (!string.IsNullOrEmpty(HuntStem) && !string.IsNullOrEmpty(HuntSourceProject))
                {
                    string huntDirectory = Path.Combine(_realUserRoot, HuntSourceProject);
                    string huntSource = Directory.GetFiles(huntDirectory, "*.ctl")
                        .FirstOrDefault(f => string.Equals(
                            Path.GetFileNameWithoutExtension(f), HuntStem, StringComparison.OrdinalIgnoreCase));
                    Assert.True(huntSource != null, "Hunted library file not found: stem=" + HuntStem + " in " + huntDirectory);
                    CopyFileWithRetry(huntSource, Path.Combine(_projectDirectory, Path.GetFileName(huntSource)));
                    _output.WriteLine(
                        "G3 copied hunted library into own project: " + Path.GetFileName(huntSource)
                        + " (from " + HuntSourceProject + ").");
                }
            }

            /// <summary>
            /// Phase G G3: remove the now-unresolvable Tab_Style_Include
            /// row from the temp project's own INCLUDE.DBF (Core engine,
            /// temp copy only), so Builder compile does not chase an
            /// unregistered include. The copied libraries above make
            /// the row unnecessary for probe/template/mutate lanes.
            /// </summary>
            private void RemoveTabIncludeRowFromOwnProject()
            {
                string includePath = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(
                        Path.GetFileName(f), "INCLUDE.DBF", StringComparison.OrdinalIgnoreCase));
                Assert.True(includePath != null, "INCLUDE.DBF not found in temp project: " + _projectDirectory);
                DbfTableFile table = DbfTableFile.ReadFromFile(includePath);
                int before = table.Records.Count;
                table.Records.RemoveAll(record =>
                    string.Equals(
                        Convert.ToString(record.Values["NAME"]).Trim(),
                        "Tab_Style_Include",
                        StringComparison.OrdinalIgnoreCase));
                File.WriteAllBytes(includePath, table.ToBytes());
                _output.WriteLine(
                    "G3 removed Tab_Style_Include row from own INCLUDE.DBF (temp copy): records "
                    + before + " -> " + table.Records.Count + ".");
            }

            /// <summary>
            /// Phase J: append an `Example` include row to the temp
            /// project's own INCLUDE.DBF (Core engine, temp copy only)
            /// so Builder's include chain resolves the hunted Genie's
            /// source project (production `create_project` clones the
            /// starter's own include list, which lacks Example).
            /// </summary>
            private void AppendExampleIncludeRow()
            {
                string includePath = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(
                        Path.GetFileName(f), "INCLUDE.DBF", StringComparison.OrdinalIgnoreCase));
                Assert.True(includePath != null, "INCLUDE.DBF not found in temp project: " + _projectDirectory);
                DbfTableFile table = DbfTableFile.ReadFromFile(includePath);
                bool present = table.Records.Any(record => !record.IsDeleted
                    && string.Equals(
                        Convert.ToString(record.Values["NAME"]).Trim(), "Example", StringComparison.OrdinalIgnoreCase));
                if (present)
                {
                    _output.WriteLine("G4: Example include row already present; not appended.");
                    return;
                }

                byte[] raw = table.CreateBlankRecordBytes();
                DbfFieldDefinition nameField = table.FindField("NAME");
                Assert.True(nameField != null, "INCLUDE.DBF has no NAME field for Example append.");
                table.ApplyFieldValue(raw, nameField, "Example");
                table.Records.Add(new DbfRecord(table.Records.Count, false, raw, table.DecodeRecord(raw)));
                File.WriteAllBytes(includePath, table.ToBytes());
                string ndx = Path.ChangeExtension(includePath, ".NDX");
                if (File.Exists(ndx))
                {
                    File.Delete(ndx);
                }

                _output.WriteLine("G4 appended Example include row to own INCLUDE.DBF (temp copy).");
            }

            /// <summary>
            /// Phase O stage c: register the real <c>Example</c> project
            /// in the TEMP registry (clone its real MASTER row field
            /// values, PATH remapped to the temp user root), copy its
            /// library-level folder, and append the own-project INCLUDE
            /// row — the Phase I G4 registration shape, applied to this
            /// already-running G3 fixture after clean-compile proof.
            /// Temp copies only; caller closes/relaunches around it.
            /// </summary>
            public void AppendExampleRegistration()
            {
                CopyLibraryLevelProject(
                    Path.Combine(_realUserRoot, "Example"),
                    Path.Combine(_userRoot, "Example"));

                string masterPath = Path.Combine(_userRoot, "MASTER.DBF");
                Assert.True(File.Exists(masterPath), "Temp MASTER.DBF missing for Example registration: " + masterPath);
                DbfTableFile tempMaster = DbfTableFile.ReadFromFile(masterPath);
                bool present = tempMaster.Records.Any(record => !record.IsDeleted
                    && string.Equals(
                        Convert.ToString(record.Values["NAME"]).Trim(), "Example", StringComparison.OrdinalIgnoreCase));
                if (!present)
                {
                    DbfTableFile realMaster = DbfTableFile.ReadFromFile(_realMasterSourcePath);
                    DbfRecord exampleRecord = realMaster.Records.First(record => !record.IsDeleted
                        && string.Equals(
                            Convert.ToString(record.Values["NAME"]).Trim(), "Example", StringComparison.OrdinalIgnoreCase));
                    byte[] raw = tempMaster.CreateBlankRecordBytes();
                    foreach (DbfFieldDefinition field in tempMaster.Fields)
                    {
                        string value = null;
                        object cell;
                        if (exampleRecord.Values.TryGetValue(field.Name, out cell) && cell != null)
                        {
                            value = Convert.ToString(cell).Trim();
                        }

                        if (string.Equals(field.Name, "NAME", StringComparison.OrdinalIgnoreCase))
                        {
                            value = "Example";
                        }

                        // PATH intentionally kept as the REAL Example path
                        // (Phase O live evidence): G4-proven registry rows
                        // are verbatim, so CtCmp32 reads the real Example
                        // tables. Remapping to the temp library-level copy
                        // fatals F4002 on missing LABELS.DBF etc. Builder
                        // library resolution still uses the temp folder
                        // copy above (temp USER root).

                        if (!string.IsNullOrEmpty(value))
                        {
                            tempMaster.ApplyFieldValue(raw, field, value);
                        }
                    }

                    tempMaster.Records.Add(new DbfRecord(tempMaster.Records.Count, false, raw, tempMaster.DecodeRecord(raw)));
                    File.WriteAllBytes(masterPath, tempMaster.ToBytes());
                    string ndx = Directory.GetFiles(_userRoot)
                        .FirstOrDefault(f => string.Equals(
                            Path.GetFileName(f), "MASTER.NDX", StringComparison.OrdinalIgnoreCase));
                    if (ndx != null)
                    {
                        File.Delete(ndx);
                    }

                    _output.WriteLine("Stage-c appended Example registry row to temp MASTER.DBF (temp copy, real PATH kept per G4 shape).");
                }
                else
                {
                    _output.WriteLine("Stage-c: Example registry row already present in temp MASTER.DBF.");
                }

                AppendExampleIncludeRow();
            }

            /// <summary>Winning PlaceEx coordinates from DiagnosePlaceExCoordinates (null when none).</summary>
            public string PlaceWinnerProject { get; private set; }
            public string PlaceWinnerLibrary { get; private set; }
            public short PlaceWinnerGenieOrSymbol { get; private set; }

            /// <summary>
            /// Phase J PlaceEx diagnosis (harness STA lane): try the
            /// evidenced coordinate sets for placing the chosen Genie
            /// on the just-created page, discarding each diagnostic
            /// placement via PageClose + PageOpen restore. Records the
            /// first winner's coordinates for the tool mutate attempt.
            /// </summary>
            public bool DiagnosePlaceExCoordinates(GenieChoice genie)
            {
                if (genie == null)
                {
                    return false;
                }

                string sourceProject = !string.IsNullOrEmpty(genie.LibraryProjectName)
                    ? genie.LibraryProjectName
                    : (string.IsNullOrEmpty(HuntSourceProject) ? ProjectName : HuntSourceProject);
                var combos = new[]
                {
                    Tuple.Create("source-genie1", new object[] { sourceProject, genie.Library, genie.Name, (short)1, true, (short)120, (short)120 }),
                    Tuple.Create("source-auto0", new object[] { sourceProject, genie.Library, genie.Name, (short)0, true, (short)120, (short)120 }),
                    Tuple.Create("own-genie1", new object[] { ProjectName, genie.Library, genie.Name, (short)1, true, (short)120, (short)120 })
                };
                foreach (Tuple<string, object[]> combo in combos)
                {
                    string outcome = TryPlaceExCombo(combo.Item2);
                    _output.WriteLine("PlaceEx combo " + combo.Item1 + ": " + outcome + ".");
                    if (outcome != null && outcome.StartsWith("PLACED", StringComparison.Ordinal))
                    {
                        PlaceWinnerProject = Convert.ToString(combo.Item2[0]);
                        PlaceWinnerLibrary = Convert.ToString(combo.Item2[1]);
                        PlaceWinnerGenieOrSymbol = (short)combo.Item2[3];
                        return true;
                    }
                }

                return false;
            }

            private string TryPlaceExCombo(object[] placeArgs)
            {
                string result = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        try
                        {
                            invoker.Invoke(application, "LibraryObjectPlaceEx", placeArgs);
                        }
                        catch (ComInvocationException ex)
                        {
                            result = "PlaceEx failed HRESULT 0x" + ex.HResultCode.ToString("X8")
                                + " (" + ex.Message + ")";
                            return;
                        }

                        string discard;
                        try
                        {
                            invoker.Invoke(application, "PageClose", null);
                            invoker.Invoke(application, "PageOpen", new object[] { ProjectName, PageName });
                            discard = "discarded via PageClose + page reopened";
                        }
                        catch (Exception ex)
                        {
                            discard = "discard/reopen failed: " + ex.Message;
                        }

                        result = "PLACED (" + discard + ")";
                    }
                    catch (Exception ex)
                    {
                        result = "PlaceEx combo threw " + ex.GetType().Name + ": " + ex.Message;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(90)))
                {
                    return "PlaceEx combo thread did not finish within 90s";
                }

                return result ?? "(no combo result)";
            }

            private void PruneTempRegistryRawBytes()
            {
                string masterPath = Path.Combine(_userRoot, "MASTER.DBF");
                byte[] original = File.ReadAllBytes(masterPath);
                Assert.True(original.Length >= 33, "Temp MASTER.DBF too short for raw filter.");
                int recordCount = BitConverter.ToInt32(original, 4);
                int headerLength = BitConverter.ToUInt16(original, 8);
                int recordLength = BitConverter.ToUInt16(original, 10);

                // NAME field offset/width from the field descriptors.
                int nameOffset = -1;
                int nameWidth = 0;
                int fieldOffset = 32;
                int runningOffset = 1;
                Encoding ansi = Encoding.GetEncoding(1252);
                while (fieldOffset < headerLength && original[fieldOffset] != 0x0D)
                {
                    int length = 0;
                    while (length < 11 && original[fieldOffset + length] != 0)
                    {
                        length++;
                    }

                    string fieldName = ansi.GetString(original, fieldOffset, length).Trim();
                    int width = original[fieldOffset + 16];
                    if (string.Equals(fieldName, "NAME", StringComparison.OrdinalIgnoreCase))
                    {
                        nameOffset = runningOffset;
                        nameWidth = width;
                    }

                    runningOffset += width;
                    fieldOffset += 32;
                }

                Assert.True(nameOffset > 0, "MASTER.DBF NAME field not found for raw filter.");

                var keptNames = new List<string>();
                var prunedNames = new List<string>();
                var keptChunks = new List<byte[]>();
                for (int i = 0; i < recordCount; i++)
                {
                    int start = headerLength + i * recordLength;
                    bool deleted = original[start] == 0x2A;
                    string name = ansi.GetString(original, start + nameOffset, nameWidth).Trim();
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    string directory = Path.Combine(_userRoot, name);
                    bool populated = !deleted && Directory.Exists(directory)
                        && Directory.EnumerateFileSystemEntries(directory).Any();
                    if (populated)
                    {
                        keptNames.Add(name);
                        var chunk = new byte[recordLength];
                        Array.Copy(original, start, chunk, 0, recordLength);
                        keptChunks.Add(chunk);
                    }
                    else
                    {
                        prunedNames.Add(name);
                    }
                }

                var rebuilt = new List<byte>();
                byte[] header = new byte[headerLength];
                Array.Copy(original, 0, header, 0, headerLength);
                Array.Copy(BitConverter.GetBytes(keptChunks.Count), 0, header, 4, 4);
                rebuilt.AddRange(header);
                foreach (byte[] chunk in keptChunks)
                {
                    rebuilt.AddRange(chunk);
                }

                int trailerStart = headerLength + recordCount * recordLength;
                if (trailerStart < original.Length)
                {
                    var trailer = new byte[original.Length - trailerStart];
                    Array.Copy(original, trailerStart, trailer, 0, trailer.Length);
                    rebuilt.AddRange(trailer);
                }

                File.WriteAllBytes(masterPath, rebuilt.ToArray());
                _registryDiffSummary = DescribeMasterDiff(
                    File.ReadAllBytes(_realMasterSourcePath), rebuilt.ToArray());
                _output.WriteLine(
                    "V3 raw-byte pruned MASTER.DBF: kept=[" + string.Join(", ", keptNames.ToArray())
                    + "] pruned=[" + string.Join(", ", prunedNames.ToArray()) + "]. Diff vs real: "
                    + _registryDiffSummary);

                ToolResult listed = Call("list_projects", Args());
                Dictionary<string, object> data = DataOf(listed);
                var listedNames = new List<string>();
                foreach (object item in Assert.IsType<List<object>>(data["projects"]))
                {
                    listedNames.Add(Convert.ToString(((Dictionary<string, object>)item)["name"]));
                }

                Assert.Equal(
                    keptNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
                    listedNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());
                _output.WriteLine("V3 registry verified via list_projects: exactly the kept rows.");
            }

            /// <summary>
            /// Byte-diff summary of a temp MASTER variant vs the real
            /// source: header differing ranges (within header length),
            /// record counts, record length, EOF-marker presence.
            /// </summary>
            private static string DescribeMasterDiff(byte[] realBytes, byte[] variantBytes)
            {
                if (realBytes == null || variantBytes == null
                    || realBytes.Length < 12 || variantBytes.Length < 12)
                {
                    return "(unavailable)";
                }

                int realCount = BitConverter.ToInt32(realBytes, 4);
                int realHeader = BitConverter.ToUInt16(realBytes, 8);
                int realRecLen = BitConverter.ToUInt16(realBytes, 10);
                int varCount = BitConverter.ToInt32(variantBytes, 4);
                int varHeader = BitConverter.ToUInt16(variantBytes, 8);
                int varRecLen = BitConverter.ToUInt16(variantBytes, 10);

                var ranges = new List<string>();
                int limit = Math.Min(realHeader, varHeader);
                int rangeStart = -1;
                for (int i = 0; i <= limit; i++)
                {
                    bool differs = i < limit && realBytes[i] != variantBytes[i];
                    if (differs && rangeStart < 0)
                    {
                        rangeStart = i;
                    }
                    else if (!differs && rangeStart >= 0)
                    {
                        ranges.Add(rangeStart + ".." + (i - 1));
                        rangeStart = -1;
                    }
                }

                bool realEof = realBytes.Length > 0 && realBytes[realBytes.Length - 1] == 0x1A;
                bool varEof = variantBytes.Length > 0 && variantBytes[variantBytes.Length - 1] == 0x1A;
                return "headerDiffRanges=[" + string.Join(",", ranges.ToArray()) + "]"
                    + " countReal=" + realCount + " countVariant=" + varCount
                    + " headerReal=" + realHeader + " headerVariant=" + varHeader
                    + " recLenReal=" + realRecLen + " recLenVariant=" + varRecLen
                    + " eofReal=" + realEof + " eofVariant=" + varEof
                    + " lenReal=" + realBytes.Length + " lenVariant=" + variantBytes.Length;
            }

            private void PruneTempRegistryEngine()
            {
                string masterPath = Path.Combine(_userRoot, "MASTER.DBF");
                Assert.True(File.Exists(masterPath), "Temp MASTER.DBF missing before prune: " + masterPath);
                DbfTableFile table = DbfTableFile.ReadFromFile(masterPath);

                var keptNames = new List<string>();
                var prunedNames = new List<string>();
                var keptRecords = new List<DbfRecord>();
                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string name = Convert.ToString(record.Values["NAME"]).Trim();
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    string directory = Path.Combine(_userRoot, name);
                    bool populated = Directory.Exists(directory)
                        && Directory.EnumerateFileSystemEntries(directory).Any();
                    if (populated)
                    {
                        keptNames.Add(name);
                        keptRecords.Add(record);
                    }
                    else
                    {
                        prunedNames.Add(name);
                    }
                }

                table.Records.Clear();
                for (int i = 0; i < keptRecords.Count; i++)
                {
                    DbfRecord original = keptRecords[i];
                    table.Records.Add(new DbfRecord(i, original.IsDeleted, original.RawBytes, original.Values));
                }

                File.WriteAllBytes(masterPath, table.ToBytes());
                _registryDiffSummary = DescribeMasterDiff(
                    File.ReadAllBytes(_realMasterSourcePath), File.ReadAllBytes(masterPath));
                _output.WriteLine(
                    "Pruned temp MASTER.DBF (V1 engine): kept=[" + string.Join(", ", keptNames.ToArray())
                    + "] pruned=[" + string.Join(", ", prunedNames.ToArray()) + "]. Diff vs real: "
                    + _registryDiffSummary);

                // Temp registry must still parse and list exactly the kept rows.
                ToolResult listed = Call("list_projects", Args());
                Dictionary<string, object> data = DataOf(listed);
                var listedNames = new List<string>();
                foreach (object item in Assert.IsType<List<object>>(data["projects"]))
                {
                    listedNames.Add(Convert.ToString(((Dictionary<string, object>)item)["name"]));
                }

                Assert.Equal(
                    keptNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
                    listedNames.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());
                _output.WriteLine("Temp registry verified via list_projects: exactly the kept rows.");
            }

            /// <summary>
            /// Phase D fix 2: bind-only startup poll on a dedicated
            /// STA thread. Only `GetActiveObject` + `ProjectSelected`
            /// diagnostic reads — **never** bridge `AttachOrLaunch`
            /// (or any attaching tool) — so the bridge cannot
            /// COM-spawn a real-ini `-Embedding` Builder during
            /// startup. Records a timeline: ROT bind, child PID
            /// appearance (+ command lines), `ProjectSelected`
            /// changes, process snapshots, and best-effort modal
            /// window texts (change-only). Bounded at 120s.
            /// </summary>
            private bool PollBindOnly(int timeoutSeconds, out string timelineSummary, out string lastErrorSummary)
            {
                var timeline = new List<string>();
                object gate = new object();
                Action<string> log = delegate (string message)
                {
                    lock (gate)
                    {
                        timeline.Add(DateTime.Now.ToString("HH:mm:ss") + " " + message);
                    }
                };

                bool verified = false;
                string lastError = null;
                var thread = new Thread(delegate ()
                {
                    var invoker = new RawComDispatchInvoker();
                    object application = null;
                    string lastSelected = null;
                    var seenModals = new HashSet<string>(StringComparer.Ordinal);
                    DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
                    int iteration = 0;
                    while (DateTime.UtcNow < deadline && !verified)
                    {
                        iteration++;
                        TrackCtDrawChildren(log);
                        if (_childIniMismatch)
                        {
                            log("INI mismatch detected; stopping bind-only poll.");
                            break;
                        }

                        if (iteration == 1 || iteration % 15 == 0)
                        {
                            log("processes: " + DescribeCitectProcesses());
                        }

                        foreach (string modal in DescribeVisibleDialogTexts())
                        {
                            if (seenModals.Add(modal))
                            {
                                log("modal: " + modal);
                            }
                        }

                        if (application == null)
                        {
                            try
                            {
                                application = invoker.BindActiveApplication();
                                log("ROT bound (GetActiveObject).");
                            }
                            catch (Exception ex)
                            {
                                lastError = "Bind: " + ex.Message;
                                Thread.Sleep(1000);
                                continue;
                            }
                        }

                        try
                        {
                            string selected = Convert.ToString(
                                invoker.Invoke(application, "ProjectSelected", null).ReturnValue);
                            if (!string.Equals(selected, lastSelected, StringComparison.Ordinal))
                            {
                                log("ProjectSelected='" + (selected ?? "(null)") + "'");
                                lastSelected = selected;
                            }

                            if (string.Equals(selected, EffectiveProjectName, StringComparison.OrdinalIgnoreCase))
                            {
                                verified = true;
                                log("ProjectSelected verified == '" + EffectiveProjectName + "'.");
                                break;
                            }
                        }
                        catch (Exception ex)
                        {
                            lastError = "ProjectSelected: " + ex.Message;
                            log("ProjectSelected read failed: " + ex.Message);
                            try { Marshal.ReleaseComObject(application); } catch { }
                            application = null;
                        }

                        if (_studioProcess != null && _studioProcess.HasExited
                            && Process.GetProcessesByName("CtDraw32").Length == 0)
                        {
                            log("Studio and Builder both exited during bind-only poll.");
                            break;
                        }

                        Thread.Sleep(1000);
                    }

                    if (application != null)
                    {
                        try { Marshal.ReleaseComObject(application); } catch { }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(timeoutSeconds + 15)))
                {
                    log("bind-only poll thread did not finish within " + (timeoutSeconds + 15) + "s.");
                }

                lock (gate)
                {
                    timelineSummary = string.Join(" | ", timeline.ToArray());
                }

                lastErrorSummary = lastError ?? "(none)";
                return verified;
            }

            private delegate bool EnumWindowProc(IntPtr hWnd, IntPtr lParam);

            [DllImport("user32.dll")]
            private static extern bool EnumWindows(EnumWindowProc lpEnumFunc, IntPtr lParam);

            [DllImport("user32.dll")]
            private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowProc lpEnumFunc, IntPtr lParam);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

            [DllImport("user32.dll")]
            private static extern bool IsWindowVisible(IntPtr hWnd);

            [DllImport("user32.dll")]
            private static extern bool IsWindow(IntPtr hWnd);

            [DllImport("user32.dll")]
            private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

            [DllImport("user32.dll")]
            private static extern int GetDlgCtrlID(IntPtr hWnd);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

            private static string WindowTextOf(IntPtr hWnd)
            {
                var builder = new StringBuilder(512);
                GetWindowText(hWnd, builder, builder.Capacity);
                return builder.ToString();
            }

            /// <summary>
            /// Best-effort visible dialog (`#32770`) texts with owning
            /// PIDs — watchdog-style window enumeration in test code
            /// (Phase D fix 2). Returns ""-joined entries; empty when
            /// no dialog is visible.
            /// </summary>
            private static List<string> DescribeVisibleDialogTexts()
            {
                var results = new List<string>();
                try
                {
                    EnumWindowProc collect = delegate (IntPtr hWnd, IntPtr lParam)
                    {
                        try
                        {
                            if (!IsWindowVisible(hWnd))
                            {
                                return true;
                            }

                            var className = new StringBuilder(64);
                            GetClassName(hWnd, className, className.Capacity);
                            if (!string.Equals(className.ToString(), "#32770", StringComparison.Ordinal))
                            {
                                return true;
                            }

                            uint pid;
                            GetWindowThreadProcessId(hWnd, out pid);
                            string title = WindowTextOf(hWnd);
                            var texts = new List<string>();
                            if (title.Length > 0)
                            {
                                texts.Add(title);
                            }

                            EnumWindowProc child = delegate (IntPtr childHWnd, IntPtr childLParam)
                            {
                                string text = WindowTextOf(childHWnd).Trim();
                                if (text.Length > 0)
                                {
                                    var childClass = new StringBuilder(64);
                                    GetClassName(childHWnd, childClass, childClass.Capacity);
                                    if (string.Equals(childClass.ToString(), "BUTTON", StringComparison.OrdinalIgnoreCase))
                                    {
                                        text = text + "#" + GetDlgCtrlID(childHWnd);
                                    }

                                    texts.Add(text);
                                }

                                return true;
                            };
                            EnumChildWindows(hWnd, child, IntPtr.Zero);
                            string joined = string.Join(" | ", texts.Take(8).ToArray());
                            if (joined.Length > 0)
                            {
                                results.Add("PID " + pid + " [" + title + "] "
                                    + joined.Substring(0, Math.Min(400, joined.Length)));
                            }
                        }
                        catch
                        {
                            // Best-effort modal capture only.
                        }

                        return results.Count < 5;
                    };
                    EnumWindows(collect, IntPtr.Zero);
                }
                catch
                {
                    return new List<string>();
                }

                return results;
            }

            /// <summary>
            /// Phase D fix 3: tails of the newest log files from the
            /// real install Logs directory and the temp builder-logs,
            /// filtered to the attempt window (read-only).
            /// </summary>
            private string DescribeStudioLogs()
            {
                string realLogsDir = null;
                if (!string.IsNullOrEmpty(_realUserRoot))
                {
                    string dataRoot = Path.GetDirectoryName(
                        _realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (dataRoot != null)
                    {
                        realLogsDir = Path.Combine(dataRoot, "Logs");
                    }
                }

                return DescribeLogDir(realLogsDir, "real Logs")
                    + " | " + DescribeLogDir(
                        Path.Combine(_root, "AppData", "CitechMcp", "builder-logs"), "temp builder-logs");
            }

            private string DescribeLogDir(string directory, string label)
            {
                try
                {
                    if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
                    {
                        return label + ": (none)";
                    }

                    DateTime windowStart = _attemptStartUtc.AddSeconds(-10);
                    List<string> files = Directory.GetFiles(directory)
                        .Where(f => File.GetLastWriteTimeUtc(f) >= windowStart)
                        .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
                        .Take(3)
                        .ToList();
                    if (files.Count == 0)
                    {
                        return label + ": (no files in attempt window)";
                    }

                    var parts = new List<string>();
                    foreach (string file in files)
                    {
                        string[] lines;
                        try { lines = File.ReadAllLines(file); }
                        catch { lines = new string[0]; }

                        string tail = string.Join(" | ",
                            lines.Skip(Math.Max(0, lines.Length - 8)).Take(8).ToArray());
                        parts.Add(Path.GetFileName(file) + ": " + tail);
                    }

                    return label + ": " + string.Join(" ;; ", parts.ToArray());
                }
                catch (Exception ex)
                {
                    return label + ": (read failed " + ex.GetType().Name + ")";
                }
            }

            public List<int> CurrentBuilderPids()
            {
                var ids = new List<int>();
                Process[] processes = Process.GetProcessesByName("CtDraw32");
                try
                {
                    foreach (Process process in processes)
                    {
                        ids.Add(process.Id);
                    }
                }
                finally
                {
                    foreach (Process process in processes)
                    {
                        process.Dispose();
                    }
                }

                ids.Sort();
                return ids;
            }

            /// <summary>
            /// Discover CtDraw32 processes spawned after our Studio
            /// launch (none were running at test start, per the
            /// guard), record their PIDs as launched-by-this-phase,
            /// and verify each command line contains the temp ini.
            /// A mismatch sets <see cref="_childIniMismatch"/> (the
            /// poll then stops into the diagnostic bundle; cleanup
            /// still only closes ini-verified PIDs).
            /// </summary>
            private void TrackCtDrawChildren(Action<string> log = null)
            {
                Action<string> sink = log ?? _output.WriteLine;
                Process[] processes = Process.GetProcessesByName("CtDraw32");
                try
                {
                    foreach (Process process in processes)
                    {
                        if (_launchedPids.Contains(process.Id))
                        {
                            continue;
                        }

                        string commandLine = GetProcessCommandLine(process.Id);
                        bool match = CommandLineContainsTempIni(commandLine);
                        _launchedPids.Add(process.Id);
                        _builderPid = process.Id;
                        sink(
                            "Discovered CtDraw32 PID " + process.Id + " spawned during Studio-first lane. "
                            + "CommandLine: " + (commandLine ?? "(unavailable)")
                            + " tempIniMatch=" + match + ".");
                        if (commandLine != null && !match)
                        {
                            _childIniMismatch = true;
                        }
                    }
                }
                finally
                {
                    foreach (Process process in processes)
                    {
                        process.Dispose();
                    }
                }
            }

            /// <summary>
            /// Phase E Experiment 2b variant (harness-side only):
            /// invoke the documented `ProjectSelect(project)` COM
            /// command on a dedicated STA thread against the
            /// suite-launched temp-ini Builder, then read back
            /// `ProjectSelected`. Invoked at most once per paired
            /// launch, only after the bind-only poll ended
            /// bound-but-wrong-project. This is not a production
            /// bridge change (ADR 0007 attach-only semantics for
            /// bridge-launched/bound instances are untouched; the
            /// bridge still only binds and verifies afterwards).
            /// </summary>
            private string TrySelectProjectViaSta(string projectName)
            {
                string result = null;
                Exception failure = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        try
                        {
                            invoker.Invoke(application, "ProjectSelect", new object[] { projectName });
                        }
                        catch (Exception ex)
                        {
                            result = "ProjectSelect('" + projectName + "') failed: " + ex.Message;
                            return;
                        }

                        try
                        {
                            string selected = Convert.ToString(
                                invoker.Invoke(application, "ProjectSelected", null).ReturnValue);
                            result = "ProjectSelect('" + projectName + "') returned; ProjectSelected='"
                                + (selected ?? "(null)") + "'";
                        }
                        catch (Exception ex)
                        {
                            result = "ProjectSelect returned; ProjectSelected read failed: " + ex.Message;
                        }
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(60)))
                {
                    return "STA ProjectSelect thread did not finish within 60s";
                }

                if (failure != null)
                {
                    return "STA ProjectSelect threw " + failure.GetType().Name + ": " + failure.Message;
                }

                return result ?? "(no variant result)";
            }

            /// <summary>
            /// Phase P Step 3 mapping: raw STA `PageSelectObject` +
            /// `PropertiesDisplayValuePut(3, KeptTag, ...)` per placed
            /// object (AN -> observed class label). Records accepts vs
            /// DISP_E_EXCEPTION per class in test output; in-memory only
            /// (no PageSave - subsequent tool batches own persistence).
            /// </summary>
            public void MapDisplayValueAcceptance(IReadOnlyDictionary<int, string> anToClass)
            {
                var outcomes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<int, string> entry in anToClass.OrderBy(e => e.Key))
                {
                    string outcome = TryDisplayValuePutViaSta(entry.Key);
                    outcomes[entry.Value ?? "(unknown)"] = outcome;
                    _output.WriteLine(
                        "display_value mapping AN " + entry.Key + " class '" + entry.Value + "': " + outcome + ".");
                }

                DisplayValueOutcomes = outcomes;
            }

            public Dictionary<string, string> DisplayValueOutcomes { get; private set; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            private string TryDisplayValuePutViaSta(int animationNumber)
            {
                string result = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        try
                        {
                            invoker.Invoke(application, "PageSelectObject", new object[] { (short)animationNumber });
                            invoker.Invoke(
                                application, "PropertiesDisplayValuePut",
                                new object[] { (short)3, KeptTag, string.Empty, string.Empty, string.Empty, string.Empty });
                            result = "accepts";
                        }
                        catch (ComInvocationException ex)
                        {
                            result = "rejects: HRESULT 0x" + ex.HResultCode.ToString("X8") + " (" + ex.Message + ")";
                        }
                    }
                    catch (Exception ex)
                    {
                        result = "throws: " + ex.GetType().Name + ": " + ex.Message;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(45)))
                {
                    return "blocked: STA thread did not finish within 45s";
                }

                return result ?? "(no result)";
            }

            /// <summary>
            /// Phase J/P PageNew diagnosis (harness STA lane, production
            /// bridge untouched): evidenced combos in order —
            /// (P-2a) template "blank" + Resolution=2 (help-example shape),
            /// template `blank@HD1080` (present in the tab_style_1.ctt
            /// strings) with Resolution=2, then Resolution=0, then
            /// (P-2b) blank path (style="", template="blank", res=2).
            /// Each combo records HRESULT + EXCEPINFO text; success
            /// requires PageSaveAs plus the `.ctg` file on disk. Stops
            /// at first success.
            /// </summary>
            public bool DiagnosePageNewCombos(string templateStyle)
            {
                var combos = new[]
                {
                    Tuple.Create("template-blank-res2", new object[] { ProjectName, templateStyle, "blank", (short)2, true, true }),
                    Tuple.Create("template-res2", new object[] { ProjectName, templateStyle, "blank@HD1080", (short)2, true, true }),
                    Tuple.Create("template-res0", new object[] { ProjectName, templateStyle, "blank@HD1080", (short)0, true, true }),
                    Tuple.Create("blankpath-res2", new object[] { ProjectName, string.Empty, "blank", (short)2, true, true })
                };
                foreach (Tuple<string, object[]> combo in combos)
                {
                    string outcome = TryPageNewCombo(combo.Item2);
                    bool persisted = outcome != null
                        && outcome.StartsWith("SAVED", StringComparison.Ordinal)
                        && PageFileExistsOnDisk();
                    _output.WriteLine(
                        "PageNew combo " + combo.Item1 + ": " + outcome
                        + (persisted ? " + .ctg exists on disk -> PERSISTED" : string.Empty) + ".");
                    if (persisted)
                    {
                        return true;
                    }
                }

                return false;
            }

            /// <summary>
            /// Phase P Step 2: exercise EVERY PageNew combo (no
            /// stop-at-first-success) in the live Builder session, each
            /// persisted under its own diagnostic page name
            /// (Live17Diag1..6) so outcomes are independent evidence:
            /// template "blank" res2, template blank@HD1080 res2,
            /// template blank@HD1080 res0, blank path ("", "blank",
            /// res2), the production blank shape ("", "", 0, false,
            /// false), and the help-example shape (Include/Standard/
            /// blank res2). Diagnostic only — sequence page untouched;
            /// production adoption decisions follow the outcomes.
            /// </summary>
            public void DiagnoseAllPageNewCombos(string templateStyle)
            {
                var combos = new[]
                {
                    Tuple.Create("template-blank-res2", new object[] { ProjectName, templateStyle, "blank", (short)2, true, true }),
                    Tuple.Create("template-res2", new object[] { ProjectName, templateStyle, "blank@HD1080", (short)2, true, true }),
                    Tuple.Create("template-res0", new object[] { ProjectName, templateStyle, "blank@HD1080", (short)0, true, true }),
                    Tuple.Create("blankpath-res2", new object[] { ProjectName, string.Empty, "blank", (short)2, true, true }),
                    Tuple.Create("production-blank", new object[] { ProjectName, string.Empty, string.Empty, (short)0, false, false }),
                    Tuple.Create("help-include-standard", new object[] { "Include", "Standard", "blank", (short)2, true, true })
                };
                int index = 0;
                foreach (Tuple<string, object[]> combo in combos)
                {
                    index++;
                    string diagPage = "Live17Diag" + index;
                    string outcome = TryPageNewCombo(combo.Item2, diagPage);
                    bool persisted = outcome != null
                        && outcome.StartsWith("SAVED", StringComparison.Ordinal)
                        && PageFileExistsOnDisk(diagPage);
                    _output.WriteLine(
                        "PageNew all-combos " + combo.Item1 + " (page " + diagPage + "): " + outcome
                        + (persisted ? " + .ctg exists on disk -> PERSISTED" : string.Empty) + ".");
                }
            }

            private bool PageFileExistsOnDisk()
            {
                return PageFileExistsOnDisk(PageName);
            }

            private bool PageFileExistsOnDisk(string pageName)
            {
                return Directory.Exists(_projectDirectory)
                    && Directory.GetFiles(_projectDirectory)
                        .Any(f => string.Equals(
                            Path.GetFileNameWithoutExtension(f), pageName, StringComparison.OrdinalIgnoreCase)
                            && string.Equals(Path.GetExtension(f), ".ctg", StringComparison.OrdinalIgnoreCase));
            }

            private string TryPageNewCombo(object[] pageNewArgs)
            {
                return TryPageNewCombo(pageNewArgs, PageName);
            }

            private string TryPageNewCombo(object[] pageNewArgs, string pageName)
            {
                string result = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        try
                        {
                            invoker.Invoke(application, "PageNew", pageNewArgs);
                        }
                        catch (ComInvocationException ex)
                        {
                            result = "PageNew failed HRESULT 0x" + ex.HResultCode.ToString("X8")
                                + " (" + ex.Message + ")";
                            return;
                        }

                        try
                        {
                            invoker.Invoke(application, "PageSaveAs", new object[] { ProjectName, pageName });
                            result = "SAVED (PageNew+PageSaveAs returned)";
                        }
                        catch (ComInvocationException ex)
                        {
                            result = "PageNew ok; PageSaveAs failed HRESULT 0x" + ex.HResultCode.ToString("X8")
                                + " (" + ex.Message + ")";
                        }
                    }
                    catch (Exception ex)
                    {
                        result = "PageNew combo threw " + ex.GetType().Name + ": " + ex.Message;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(90)))
                {
                    return "PageNew combo thread did not finish within 90s";
                }

                return result ?? "(no combo result)";
            }

            /// <summary>Phase K Step 1 per-primitive outcomes ("silent" / "modal: …" / "throws: …" / "create-failed: …").</summary>
            public Dictionary<string, string> PrimitiveOutcomes { get; private set; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Phase K Step 1 primitives that completed silently (mapping order).</summary>
            public List<string> SilentPrimitiveTypes { get; private set; } = new List<string>();

            /// <summary>Temp project directory for hunt file operations.</summary>
            public string ProjectDirectoryForHunt()
            {
                return _projectDirectory;
            }

            /// <summary>Full path of the created sequence page's .ctg file (case-insensitive lookup).</summary>
            public string PageFilePath()
            {
                string file = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(
                        Path.GetFileNameWithoutExtension(f), PageName, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(Path.GetExtension(f), ".ctg", StringComparison.OrdinalIgnoreCase));
                Assert.True(file != null, "Created page file not found for " + PageName + " in " + _projectDirectory);
                return file;
            }

            /// <summary>
            /// Harness-side cleanup between mapping types: BM_CLICK Cancel
            /// on any observed "…Properties" dialog owned by a Builder
            /// process (mirrors the production allow-list dismissal in
            /// ModalDialogWatchdog, applied here so mapping can continue
            /// past a modal-producing type). Returns dialogs dismissed.
            /// </summary>
            public int DismissObservedPropertyDialogs()
            {
                int dismissed = 0;
                var builderPids = new HashSet<int>();
                foreach (Process process in Process.GetProcessesByName("CtDraw32"))
                {
                    builderPids.Add(process.Id);
                    process.Dispose();
                }

                if (builderPids.Count == 0)
                {
                    return 0;
                }

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    IntPtr dialog = IntPtr.Zero;
                    string dialogTitle = null;
                    EnumWindowProc collect = delegate (IntPtr hWnd, IntPtr lParam)
                    {
                        if (dialog != IntPtr.Zero || !IsWindowVisible(hWnd))
                        {
                            return true;
                        }

                        var className = new StringBuilder(64);
                        GetClassName(hWnd, className, className.Capacity);
                        if (!string.Equals(className.ToString(), "#32770", StringComparison.Ordinal))
                        {
                            return true;
                        }

                        uint pid;
                        GetWindowThreadProcessId(hWnd, out pid);
                        if (!builderPids.Contains((int)pid))
                        {
                            return true;
                        }

                        string title = WindowTextOf(hWnd);
                        if (title != null && title.IndexOf("Properties", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            dialog = hWnd;
                            dialogTitle = title;
                        }

                        return true;
                    };
                    EnumWindows(collect, IntPtr.Zero);
                    if (dialog == IntPtr.Zero)
                    {
                        break;
                    }

                    IntPtr cancelButton = IntPtr.Zero;
                    EnumWindowProc child = delegate (IntPtr childHWnd, IntPtr childLParam)
                    {
                        if (cancelButton != IntPtr.Zero)
                        {
                            return true;
                        }

                        var childClass = new StringBuilder(64);
                        GetClassName(childHWnd, childClass, childClass.Capacity);
                        if (!string.Equals(childClass.ToString(), "BUTTON", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }

                        string text = WindowTextOf(childHWnd).Trim();
                        if (GetDlgCtrlID(childHWnd) == 2
                            || string.Equals(text, "Cancel", StringComparison.OrdinalIgnoreCase))
                        {
                            cancelButton = childHWnd;
                        }

                        return true;
                    };
                    EnumChildWindows(dialog, child, IntPtr.Zero);
                    if (cancelButton == IntPtr.Zero)
                    {
                        _output.WriteLine(
                            "Harness dismiss: dialog '" + dialogTitle + "' has no Cancel button; not dismissed.");
                        break;
                    }

                    PostMessage(cancelButton, 0x00F5, IntPtr.Zero, IntPtr.Zero);
                    Thread.Sleep(500);
                    if (!IsWindow(dialog))
                    {
                        dismissed++;
                        _output.WriteLine("Harness dismiss: Cancel-clicked dialog '" + dialogTitle + "' (gone).");
                    }
                }

                return dismissed;
            }

            /// <summary>
            /// Phase L Step 1: CtDraw-only G3 session — pruned registry +
            /// production stamp (no Studio), launch
            /// `CtDraw32.exe /I"&lt;temp ini&gt;" /e`, bind-only poll (120s)
            /// for ROT + `ProjectSelected == Live17Proj`.
            /// </summary>
            public bool LaunchCtDrawOnlyAndPoll()
            {
                _attemptStartUtc = DateTime.UtcNow;
                string tempIni = PrepareAltIni();
                _tempIniPath = tempIni;
                ApplyRegistryVariant();
                LaunchCtDrawOnly(tempIni);
                bool verified = PollBindOnly(120, out string timeline, out string lastError);
                LastAttemptVerified = verified;
                LastSelectedProject = ExtractLastSelectedProject(timeline);
                _output.WriteLine(
                    "CtDraw-only G3 poll: verified=" + verified + " timeline=" + timeline
                    + " lastError=" + lastError + ".");
                return verified;
            }

            /// <summary>Phase L: direct source-seam probe of the hunted Genie (Example/BOILER/Smoke).</summary>
            public GenieSchema ProbeSmokeViaSeam()
            {
                try
                {
                    GenieSchema schema = _bridge.ProbeGenieSchemaInSourceProject("Example", "BOILER", "Smoke");
                    _output.WriteLine(
                        "Source-seam probe Smoke: " + (schema == null
                            ? "null"
                            : "params=" + string.Join(", ", schema.Parameters.Select(p => p.Name).ToArray())));
                    return schema;
                }
                catch (Exception ex)
                {
                    _output.WriteLine("Source-seam probe Smoke threw: " + ex.Message);
                    return null;
                }
            }

            /// <summary>Create a disposable page via the proven combo-1 route (STA PageNew res2 + PageSaveAs). Returns the STA outcome string.</summary>
            public string CreateDisposablePageViaCombo(string pageName)
            {
                return TryCreateMappingPage(pageName);
            }

            /// <summary>Raw-engine patch of a temp PAGES.DBF PAGE_INCL value; returns the original value.</summary>
            public string PatchPageIncl(string pageName, string newValue)
            {
                string pagesPath = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(
                        Path.GetFileName(f), "PAGES.DBF", StringComparison.OrdinalIgnoreCase));
                Assert.True(pagesPath != null, "PAGES.DBF not found in temp project: " + _projectDirectory);
                DbfTableFile table = DbfTableFile.ReadFromFile(pagesPath);
                DbfFieldDefinition inclField = table.FindField("PAGE_INCL");
                Assert.True(inclField != null, "PAGES.DBF has no PAGE_INCL field.");
                string original = null;
                foreach (DbfRecord record in table.Records)
                {
                    if (!record.IsDeleted
                        && string.Equals(Convert.ToString(record.Values["NAME"]).Trim(), pageName, StringComparison.OrdinalIgnoreCase))
                    {
                        original = Convert.ToString(record.Values["PAGE_INCL"]).Trim();
                        table.ApplyFieldValue(record.RawBytes, inclField, newValue);
                        record.Values = table.DecodeRecord(record.RawBytes);
                    }
                }

                Assert.True(original != null, "PAGES row not found for page " + pageName + ".");
                File.WriteAllBytes(pagesPath, table.ToBytes());
                string ndx = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(
                        Path.GetFileName(f), "PAGES.NDX", StringComparison.OrdinalIgnoreCase));
                if (ndx != null)
                {
                    File.Delete(ndx);
                }

                return original;
            }

            /// <summary>
            /// Phase K Step 1 primitive mapping: for each primitive type
            /// (rectangle LAST — known modal-prone in embedded mode), create
            /// a disposable page via the proven combo-1 route, draw once via
            /// raw STA invoker (mirroring bridge sequences), classify as
            /// silent / modal (titles+buttons recorded) / throws, then
            /// PageClose-discard + delete the .ctg. Stops after the first
            /// modal (contamination guard).
            /// </summary>
            public void MapPrimitiveDialogs()
            {
                PrimitiveOutcomes.Clear();
                SilentPrimitiveTypes.Clear();
                string[] order = { "text", "number_display", "button", "line_pipe", "ellipse", "rectangle" };
                foreach (string primitiveType in order)
                {
                    string pageName = "Map" + PascalPrimitiveName(primitiveType);
                    string createOutcome = TryCreateMappingPage(pageName);
                    if (!createOutcome.StartsWith("SAVED", StringComparison.Ordinal))
                    {
                        PrimitiveOutcomes[primitiveType] = "create-failed: " + createOutcome;
                        _output.WriteLine("Primitive mapping " + primitiveType + ": " + PrimitiveOutcomes[primitiveType] + ".");
                        continue;
                    }

                    string outcome = TryDrawPrimitiveViaSta(primitiveType);
                    PrimitiveOutcomes[primitiveType] = outcome;
                    _output.WriteLine("Primitive mapping " + primitiveType + ": " + outcome + ".");
                    if (outcome.StartsWith("silent", StringComparison.Ordinal))
                    {
                        SilentPrimitiveTypes.Add(primitiveType);
                    }

                    int dismissed = 0;
                    if (outcome.StartsWith("modal", StringComparison.Ordinal))
                    {
                        dismissed = DismissObservedPropertyDialogs();
                    }

                    TryCloseMappingPage(pageName);
                    DeleteMappingPageFile(pageName);
                    if (outcome.StartsWith("modal", StringComparison.Ordinal) && dismissed == 0)
                    {
                        _output.WriteLine(
                            "Primitive mapping stopped after undismissed modal at " + primitiveType
                            + " (remaining types unmapped -> treated non-silent).");
                        break;
                    }
                }
            }

            private static string PascalPrimitiveName(string primitiveType)
            {
                var parts = new List<string>();
                foreach (string part in primitiveType.Split('_'))
                {
                    parts.Add(part.Length == 0 ? part : char.ToUpperInvariant(part[0]) + part.Substring(1));
                }

                return string.Join(string.Empty, parts.ToArray());
            }

            private string TryCreateMappingPage(string pageName)
            {
                string result = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        // Phase M harness robustness: PageNew intermittently
                        // throws DISP_E_EXCEPTION immediately after a prior
                        // mapping page's PageClose (vendor state race; the
                        // same combo succeeded 6/6 under identical code in
                        // the prior run). Retry ONCE after PageClose + 1s,
                        // recording Builder-owned dialogs on failure.
                        for (int attempt = 0; attempt < 2; attempt++)
                        {
                            try
                            {
                                invoker.Invoke(application, "PageNew", new object[]
                                {
                                    ProjectName, "tab_style_1", "blank@HD1080", (short)2, true, true
                                });
                            }
                            catch (ComInvocationException ex)
                            {
                                string failure = "PageNew failed HRESULT 0x" + ex.HResultCode.ToString("X8")
                                    + " (" + ex.Message + ") attempt=" + (attempt + 1);
                                if (attempt == 0)
                                {
                                    try { invoker.Invoke(application, "PageClose", null); } catch { }
                                    Thread.Sleep(1000);
                                    result = failure;
                                    continue;
                                }

                                var builderIds = new HashSet<string>();
                                foreach (Process p in Process.GetProcessesByName("CtDraw32"))
                                {
                                    builderIds.Add("PID " + p.Id + " ");
                                    p.Dispose();
                                }

                                List<string> builderDialogs = DescribeVisibleDialogTexts()
                                    .Where(entry => builderIds.Any(prefix => entry.StartsWith(prefix, StringComparison.Ordinal)))
                                    .ToList();
                                result = failure + " builderDialogs=["
                                    + string.Join(" ;; ", builderDialogs.ToArray()) + "]";
                                return;
                            }

                            try
                            {
                                invoker.Invoke(application, "PageSaveAs", new object[] { ProjectName, pageName });
                                result = "SAVED";
                            }
                            catch (ComInvocationException ex)
                            {
                                result = "PageSaveAs failed HRESULT 0x" + ex.HResultCode.ToString("X8") + " (" + ex.Message + ")";
                            }

                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        result = "mapping page create threw " + ex.GetType().Name + ": " + ex.Message;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(90)))
                {
                    return "create thread timeout";
                }

                return result ?? "(no create result)";
            }

            private string TryDrawPrimitiveViaSta(string primitiveType)
            {
                string result = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        try
                        {
                            switch (primitiveType)
                            {
                                case "line_pipe":
                                    invoker.Invoke(application, "DrawPipeStart", new object[] { (short)420, (short)120 });
                                    invoker.Invoke(application, "DrawPipeSection", new object[] { (short)520, (short)120 });
                                    invoker.Invoke(application, "DrawPipeEnd", null);
                                    break;
                                case "rectangle":
                                    invoker.Invoke(application, "DrawRectangle", new object[] { (short)420, (short)120, (short)580, (short)200 });
                                    break;
                                case "ellipse":
                                    invoker.Invoke(application, "DrawEllipse", new object[] { (short)420, (short)260, (short)540, (short)320 });
                                    break;
                                case "text":
                                    invoker.Invoke(application, "DrawText", new object[] { "Hello", (short)70, (short)90 });
                                    break;
                                case "button":
                                    invoker.Invoke(application, "DrawButton", new object[] { (short)30, (short)40, (short)130, (short)70 });
                                    invoker.Invoke(application, "PropertiesButtonPut", new object[] { (short)0, "Start", string.Empty, string.Empty, string.Empty });
                                    break;
                                case "number_display":
                                    invoker.Invoke(application, "DrawNumber", new object[] { (short)15, (short)25 });
                                    break;
                                default:
                                    result = "unknown primitive";
                                    return;
                            }
                        }
                        catch (ComInvocationException ex)
                        {
                            result = "throws: HRESULT 0x" + ex.HResultCode.ToString("X8") + " (" + ex.Message + ")";
                            return;
                        }

                        Thread.Sleep(800);
                        // Phase M harness fix: DescribeVisibleDialogTexts is
                        // system-wide; a foreign "Communication Settings"
                        // dialog (non-Builder PID) was misclassified as a
                        // draw modal. Count only Builder/CtDraw32-owned
                        // dialogs (same PID filter as the dismissal lane).
                        var builderIds = new HashSet<string>();
                        foreach (Process p in Process.GetProcessesByName("CtDraw32"))
                        {
                            builderIds.Add("PID " + p.Id + " ");
                            p.Dispose();
                        }

                        List<string> dialogs = DescribeVisibleDialogTexts()
                            .Where(entry => builderIds.Any(prefix => entry.StartsWith(prefix, StringComparison.Ordinal)))
                            .ToList();
                        result = dialogs.Count == 0
                            ? "silent"
                            : "modal: " + string.Join(" ;; ", dialogs.ToArray());
                    }
                    catch (Exception ex)
                    {
                        result = "throws: " + ex.GetType().Name + ": " + ex.Message;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(45)))
                {
                    return "modal: draw thread did not finish within 45s (modal suspected, thread blocked)";
                }

                return result ?? "(no draw result)";
            }

            private void TryCloseMappingPage(string pageName)
            {
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        try { invoker.Invoke(application, "PageClose", null); } catch { }
                    }
                    catch { }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                thread.Join(TimeSpan.FromSeconds(15));
            }

            private void DeleteMappingPageFile(string pageName)
            {
                try
                {
                    string file = Directory.GetFiles(_projectDirectory)
                        .FirstOrDefault(f => string.Equals(
                            Path.GetFileNameWithoutExtension(f), pageName, StringComparison.OrdinalIgnoreCase));
                    if (file != null)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup only.
                }
            }

            /// <summary>
            /// Diagnostic-only state read on a dedicated STA thread
            /// (the xUnit worker thread is MTA without COM
            /// initialization, which is why the first attempt's
            /// `GetActiveObject` poll never succeeded): bind, read
            /// `ProjectSelected`, then attempt
            /// `PageOpen(tempProject, Alarm)` (navigation only;
            /// nothing saved). Used solely to report the exact
            /// observed state when alt-ini auto-open did not happen.
            /// </summary>
            private string DescribeStaDiagnostic()
            {
                string result = null;
                Exception failure = null;
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        try
                        {
                            application = invoker.BindActiveApplication();
                        }
                        catch (Exception ex)
                        {
                            result = "BindActiveApplication failed: " + ex.Message;
                            return;
                        }

                        string selected;
                        try
                        {
                            selected = Convert.ToString(
                                invoker.Invoke(application, "ProjectSelected", null).ReturnValue);
                        }
                        catch (Exception ex)
                        {
                            selected = "(read failed: " + ex.Message + ")";
                        }

                        string pageOpen;
                        try
                        {
                            invoker.Invoke(application, "PageOpen", new object[] { ProjectName, "Alarm" });
                            pageOpen = "PageOpen('" + ProjectName + "','Alarm') returned without exception";
                        }
                        catch (Exception ex)
                        {
                            pageOpen = "PageOpen('" + ProjectName + "','Alarm') failed: " + ex.Message;
                        }

                        result = "ProjectSelected='" + (selected ?? "(null)") + "'; " + pageOpen;
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try
                            {
                                Marshal.ReleaseComObject(application);
                            }
                            catch
                            {
                                // Diagnostic bind only.
                            }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                if (!thread.Join(TimeSpan.FromSeconds(60)))
                {
                    return "STA diagnostic thread did not finish within 60s";
                }

                if (failure != null)
                {
                    return "STA diagnostic threw " + failure.GetType().Name + ": " + failure.Message;
                }

                return result ?? "(no diagnostic result)";
            }

            private static string DescribeCitectProcesses()
            {
                var parts = new List<string>();
                foreach (string name in new[] { "CtDraw32", "CitectIDE" })
                {
                    Process[] processes = Process.GetProcessesByName(name);
                    try
                    {
                        foreach (Process process in processes)
                        {
                            string title = null;
                            string startTime = null;
                            try { title = process.MainWindowTitle; } catch { title = "?"; }
                            try { startTime = process.StartTime.ToString("HH:mm:ss"); } catch { startTime = "?"; }
                            string commandLine = GetProcessCommandLine(process.Id);
                            parts.Add(name + " PID " + process.Id + " started " + startTime
                                + " title='" + title + "' cmdline='" + (commandLine ?? "(unavailable)") + "'");
                        }
                    }
                    finally
                    {
                        foreach (Process process in processes)
                        {
                            process.Dispose();
                        }
                    }
                }

                return parts.Count == 0 ? "(none running)" : string.Join("; ", parts.ToArray());
            }

            /// <summary>
            /// Tail of the newest alt-ini Builder log (the temp
            /// `Logs` dir), bounded, for the stop-and-report
            /// diagnostic. Returns a marker when no log exists yet.
            /// </summary>
            private string DescribeBuilderLogs()
            {
                string logsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "builder-logs");
                try
                {
                    if (!Directory.Exists(logsDirectory))
                    {
                        return "(no builder-logs directory)";
                    }

                    string[] files = Directory.GetFiles(logsDirectory);
                    if (files.Length == 0)
                    {
                        return "(builder-logs empty)";
                    }

                    string newest = files.OrderByDescending(f => File.GetLastWriteTimeUtc(f)).First();
                    string[] lines = File.ReadAllLines(newest, Encoding.GetEncoding(1252));
                    string tail = string.Join(" | ", lines.Skip(Math.Max(0, lines.Length - 10)).Take(10).ToArray());
                    return Path.GetFileName(newest) + ": " + tail;
                }
                catch (Exception ex)
                {
                    return "(log read failed: " + ex.GetType().Name + ": " + ex.Message + ")";
                }
            }

            private static string ExtractLastSelectedProject(string timeline)
            {
                if (string.IsNullOrEmpty(timeline))
                {
                    return null;
                }

                const string marker = "ProjectSelected='";
                int last = timeline.LastIndexOf(marker, StringComparison.Ordinal);
                if (last < 0)
                {
                    return null;
                }

                int start = last + marker.Length;
                int end = timeline.IndexOf('\'', start);
                return end > start ? timeline.Substring(start, end - start) : null;
            }

            private static string DescribeDetails(object details)
            {
                var dictionary = details as Dictionary<string, object>;
                if (dictionary == null)
                {
                    return Convert.ToString(details);
                }

                return string.Join(", ", dictionary
                    .Select(pair => pair.Key + "=" + (pair.Value ?? "(null)"))
                    .ToArray());
            }

            // ----------------------------------------------------------
            // Dispatch helpers
            // ----------------------------------------------------------

            public ToolResult Call(string tool, Dictionary<string, object> arguments)
            {
                return _registry.Dispatch(tool, arguments, _context);
            }

            public static Dictionary<string, object> DataOf(ToolResult result)
            {
                Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Code + " (" + result.Error.WireCode + "): " + result.Error.Message);
                return Assert.IsType<Dictionary<string, object>>(result.Data);
            }

            /// <summary>
            /// Builder-lane assertion with the documented blocker
            /// conversion: a project-mismatch against the temp-root
            /// project skips with the open-by-path reason (ADR 0009)
            /// instead of failing ambiguously; every other failure is
            /// a hard assertion with the tool error text.
            /// </summary>
            public Dictionary<string, object> RequireBuilderOk(ToolResult result, string step)
            {
                if (result.Ok)
                {
                    return Assert.IsType<Dictionary<string, object>>(result.Data);
                }

                string wireCode = result.Error != null ? result.Error.WireCode : "(none)";
                if (wireCode == "builder_project_mismatch")
                {
                    throw LiveSkip.Because(
                        LiveGuard.OpenByPathBlocker(EffectiveProjectName, step)
                        + " Builder error: " + result.Error.Message);
                }

                Assert.Fail("Live step '" + step + "' failed: " + wireCode + ": " + result.Error.Message);
                return null;
            }

            // ----------------------------------------------------------
            // DBF-side sequence (no Builder session required)
            // ----------------------------------------------------------

            public void RunDbfSideSequence()
            {
                ToolResult diagnose = Call("diagnose_environment", Args());
                Dictionary<string, object> diagnoseData = DataOf(diagnose);
                Assert.False((bool)diagnoseData["studio_running"], "Studio must not be running (guard).");
                Assert.False((bool)diagnoseData["graphics_builder_running"], "Graphics Builder must not be running (guard).");
                Dictionary<string, object> userRoot = Assert.IsType<Dictionary<string, object>>(diagnoseData["user_root"]);
                Assert.Equal(_userRoot, Convert.ToString(userRoot["path"]));
                _output.WriteLine("Live diagnose: temp user root resolved via CLI override as expected.");

                ToolResult create = Call("create_project", Args("project_name", ProjectName));
                Dictionary<string, object> createData = DataOf(create);
                Assert.Equal(_projectDirectory, Convert.ToString(createData["directory"]));
                Assert.Equal("Tab_Style_1_HD1080_titlebar", Convert.ToString(createData["starter_name"]));
                _output.WriteLine("Live create_project: starter='" + createData["starter_name"] + "', dir='" + createData["directory"] + "'.");

                DataOf(Call("provision_standalone_topology", Args(
                    "project_name", ProjectName,
                    "cluster_name", ClusterName,
                    "computer_name", ComputerName,
                    "dns_name", "localhost")));
                _output.WriteLine("Live provision_standalone_topology: Cluster1/StandaloneServer/localhost ensured.");

                DataOf(Call("provision_io_device", Args(
                    "project_name", ProjectName,
                    "preset", "memory_disk",
                    "io_device_name", IoDeviceName,
                    "computer_name", ComputerName)));
                _output.WriteLine("Live provision_io_device: memory_disk '" + IoDeviceName + "' ensured.");

                DataOf(Call("bulk_upsert_equipment", Args(
                    "project_name", ProjectName,
                    "equipment", new List<object>
                    {
                        EquipRow(EquipmentRoot),
                        EquipRow("Plant.Area1"),
                        EquipRow(EquipmentChild)
                    })));
                _output.WriteLine("Live bulk_upsert_equipment: Plant -> Plant.Area1 -> " + EquipmentChild + ".");

                DataOf(Call("bulk_upsert_variable_tags", Args(
                    "project_name", ProjectName,
                    "tags", new List<object>
                    {
                        TagRow(KeptTag, "Run"),
                        TagRow(DeletedTag, "Temp")
                    })));
                _output.WriteLine("Live bulk_upsert_variable_tags: " + KeptTag + ", " + DeletedTag + " created.");

                ToolResult delete = Call("delete_variable_tags", Args(
                    "project_name", ProjectName,
                    "names", new List<object> { DeletedTag }));
                DataOf(delete);
                _output.WriteLine("Live delete_variable_tags: " + DeletedTag + " logically deleted.");

                ToolResult query = Call("query_variable_tags", Args(
                    "project_name", ProjectName, "name_pattern", DeletedTag));
                Dictionary<string, object> queryData = DataOf(query);
                Assert.Equal(0, Convert.ToInt32(queryData["total_count"]));
            }

            private static Dictionary<string, object> EquipRow(string name)
            {
                return Args("name", name, "cluster", ClusterName);
            }

            private static Dictionary<string, object> TagRow(string name, string item)
            {
                return Args(
                    "name", name, "type", "INT", "io_device", IoDeviceName,
                    "address", "I100", "cluster", ClusterName,
                    "equipment", EquipmentChild, "item", item);
            }

            // ----------------------------------------------------------
            // Library listing + Genie discovery
            // ----------------------------------------------------------

            public Dictionary<string, object> ListGraphicsLibrary()
            {
                ToolResult result = Call("list_graphics_library", Args(
                    "project_name", ProjectName, "limit", 5000));
                return DataOf(result);
            }

            public string PickTemplateStyle(Dictionary<string, object> libraryData)
            {
                List<Dictionary<string, object>> entries = Rows(libraryData["entries"]);
                Dictionary<string, object> preferred = entries.FirstOrDefault(e =>
                    string.Equals(Convert.ToString(e["kind"]), "template", StringComparison.Ordinal)
                    && string.Equals(Convert.ToString(e["name"]), "tab_style_1", StringComparison.OrdinalIgnoreCase));
                Dictionary<string, object> chosen = preferred ?? entries.FirstOrDefault(e =>
                    string.Equals(Convert.ToString(e["kind"]), "template", StringComparison.Ordinal));
                return chosen == null ? null : Convert.ToString(chosen["name"]);
            }

            public string PickGenieLibrary(Dictionary<string, object> libraryData)
            {
                List<Dictionary<string, object>> entries = Rows(libraryData["entries"]);
                Dictionary<string, object> preferred = entries.FirstOrDefault(e =>
                    string.Equals(Convert.ToString(e["kind"]), "genie_library", StringComparison.Ordinal)
                    && string.Equals(Convert.ToString(e["name"]), "tab_base", StringComparison.OrdinalIgnoreCase));
                Dictionary<string, object> chosen = preferred ?? entries.FirstOrDefault(e =>
                    string.Equals(Convert.ToString(e["kind"]), "genie_library", StringComparison.Ordinal));
                if (chosen == null)
                {
                    return null;
                }

                object fileName;
                return chosen.TryGetValue("file_name", out fileName) && fileName != null
                    ? Path.GetFileNameWithoutExtension(Convert.ToString(fileName))
                    : Convert.ToString(chosen["name"]);
            }

            public List<string> AllGenieLibraryStems(Dictionary<string, object> libraryData)
            {
                var stems = new List<string>();
                foreach (Dictionary<string, object> entry in Rows(libraryData["entries"]))
                {
                    if (string.Equals(Convert.ToString(entry["kind"]), "genie_library", StringComparison.Ordinal))
                    {
                        string stem = Convert.ToString(entry["name"]);
                        if (!string.IsNullOrEmpty(stem) && !stems.Contains(stem))
                        {
                            stems.Add(stem);
                        }
                    }
                }

                return stems;
            }

            /// <summary>
            /// Phase H Part 2 hunt (registered context): enumerate
            /// type-1 objects across every `*.ctl` library of the
            /// candidate source projects via STA `LibraryFirstObject`
            /// calls against the running temp-ini Builder (source
            /// projects resolve through the verbatim registry rows to
            /// their real folders, read-only). Returns
            /// (sourceProject, libraryStem, firstGenieName) for the
            /// first non-empty type-1 library, or null when every
            /// enumerated library is empty (per-project counts logged).
            /// </summary>
            public Tuple<string, string, string> HuntType1Genies()
            {
                var summary = new List<string>();
                foreach (string sourceProject in new[] { "Example", "ExampleSA", "Library_Equipment", "SA_Library", "Include" })
                {
                    string directory = Path.Combine(_realUserRoot, sourceProject);
                    if (!Directory.Exists(directory))
                    {
                        summary.Add(sourceProject + ": (folder missing)");
                        continue;
                    }

                    List<string> stems = Directory.GetFiles(directory, "*.ctl")
                        .Select(f => Path.GetFileNameWithoutExtension(f))
                        .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    int totalType1 = 0;
                    foreach (string stem in stems.Take(60))
                    {
                        List<string> names = EnumerateLibraryObjectsViaSta(sourceProject, stem, 1);
                        totalType1 += names.Count;
                        if (names.Count > 0)
                        {
                            string line = sourceProject + "/" + stem + ": type1=" + names.Count
                                + " first='" + names[0] + "'";
                            summary.Add(line);
                            _output.WriteLine("Type-1 hunt hit: " + line);
                            _output.WriteLine("Type-1 hunt summary: " + string.Join(" | ", summary.ToArray()));
                            return Tuple.Create(sourceProject, stem, names[0]);
                        }
                    }

                    summary.Add(sourceProject + ": " + stems.Count + " librar(es), type1 total=" + totalType1);
                }

                _output.WriteLine("Type-1 hunt exhausted: " + string.Join(" | ", summary.ToArray()));
                return null;
            }

            public GenieChoice DiscoverGenie(string libraryHint, List<string> allLibraryStems = null)
            {
                var failures = new List<string>();

                // Phase H/I: hunted genie (if any) probes first via the
                // cross-project read-only seam in its source-project
                // context (tool-level inspect_genie on the source
                // project attach-mismatches while Live17Proj is selected).
                if (!string.IsNullOrEmpty(PreferredGenieName) && !string.IsNullOrEmpty(HuntSourceProject))
                {
                    GenieChoice preferred = TryProbeGenieInSourceProject(
                        PreferredGenieName,
                        string.IsNullOrEmpty(PreferredLibraryHint) ? libraryHint : PreferredLibraryHint,
                        HuntSourceProject,
                        failures);
                    if (preferred != null)
                    {
                        return preferred;
                    }
                }
                else if (!string.IsNullOrEmpty(PreferredGenieName))
                {
                    GenieChoice preferred = TryProbeGenie(
                        PreferredGenieName,
                        string.IsNullOrEmpty(PreferredLibraryHint) ? libraryHint : PreferredLibraryHint,
                        failures);
                    if (preferred != null)
                    {
                        return preferred;
                    }
                }

                foreach (string candidate in GenieCandidates)
                {
                    GenieChoice choice = TryProbeGenie(candidate, libraryHint, failures);
                    if (choice != null)
                    {
                        return choice;
                    }
                }

                // Phase G enumeration fallback (read-only STA diagnostic):
                // statically-guessed names may be Symbols, not Genies
                // (tab_base enumerates zero type-1 objects). Enumerate
                // actual type-1 objects per discovered genie library via
                // LibraryFirstObject/NextObject and probe those.
                var stems = new List<string>();
                if (!string.IsNullOrEmpty(libraryHint))
                {
                    stems.Add(libraryHint);
                }

                if (allLibraryStems != null)
                {
                    foreach (string stem in allLibraryStems)
                    {
                        if (!stems.Contains(stem))
                        {
                            stems.Add(stem);
                        }
                    }
                }

                var enumerationNotes = new List<string>();
                foreach (string stem in stems)
                {
                    List<string> enumerated = EnumerateLibraryObjectsViaSta(stem, 1);
                    enumerationNotes.Add("LibraryFirstObject(type=1, '" + stem + "') -> ["
                        + string.Join(", ", enumerated.Take(10).ToArray()) + "]"
                        + (enumerated.Count > 10 ? " (+" + (enumerated.Count - 10) + " more)" : string.Empty));
                    foreach (string candidate in enumerated.Take(3))
                    {
                        GenieChoice choice = TryProbeGenie(candidate, stem, failures);
                        if (choice != null)
                        {
                            return choice;
                        }
                    }
                }

                // Report-only type-2 (Super Genie) enumeration: Super
                // Genie placement is out of V1 (ADR 0007), so names are
                // recorded as evidence but never probed/placed.
                foreach (string stem in stems)
                {
                    List<string> superGenies = EnumerateLibraryObjectsViaSta(stem, 2);
                    if (superGenies.Count > 0)
                    {
                        enumerationNotes.Add("LibraryFirstObject(type=2 SuperGenie, '" + stem + "') -> ["
                            + string.Join(", ", superGenies.Take(10).ToArray()) + "]"
                            + (superGenies.Count > 10 ? " (+" + (superGenies.Count - 10) + " more)" : string.Empty));
                    }
                }

                string enumerationNote = string.Join(" ", enumerationNotes.ToArray());
                if (!string.IsNullOrEmpty(libraryHint))
                {
                    List<string> symbols = EnumerateLibraryObjectsViaSta(libraryHint, 0);
                    enumerationNote += " LibraryFirstObject(type=0 symbols in '" + libraryHint + "') -> ["
                        + string.Join(", ", symbols.Take(10).ToArray()) + "]"
                        + (symbols.Count > 10 ? " (+" + (symbols.Count - 10) + " more)" : string.Empty);
                }

                _output.WriteLine("Genie enumeration fallback: " + enumerationNote);
                _output.WriteLine(
                    "Genie discovery exhausted (no probe succeeded). Failures: "
                    + string.Join(" | ", failures.ToArray()));
                return null;
            }

            private static readonly HashSet<string> StandardParameterNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Tag", "Privilege", "X", "Y", "Width", "Height", "Mode", "ArrayAN", "Row", "RowOffset"
            };

            private GenieChoice TryProbeGenieInSourceProject(
                string candidate, string libraryHint, string sourceProject, List<string> failures)
            {
                GenieSchema schema;
                try
                {
                    schema = _bridge.ProbeGenieSchemaInSourceProject(sourceProject, libraryHint, candidate);
                }
                catch (Exception ex)
                {
                    failures.Add(candidate + " -> source seam (" + sourceProject + "/" + libraryHint + ") failed: " + ex.Message);
                    return null;
                }

                if (schema == null || schema.Parameters == null || schema.Parameters.Count == 0)
                {
                    failures.Add(candidate + " -> not_found via source seam (" + sourceProject + "/" + libraryHint + ")");
                    return null;
                }

                var choice = new GenieChoice
                {
                    Name = string.IsNullOrEmpty(schema.GenieName) ? candidate : schema.GenieName,
                    Library = string.IsNullOrEmpty(schema.LibraryName) ? libraryHint : schema.LibraryName,
                    SourceProject = string.IsNullOrEmpty(schema.SourceProject) ? sourceProject : schema.SourceProject,
                    LibraryProjectName = string.IsNullOrEmpty(schema.SourceProject) ? sourceProject : schema.SourceProject,
                    ParameterNames = new List<string>(),
                    Substitutions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                };
                foreach (GenieParameter parameter in schema.Parameters)
                {
                    if (parameter == null || string.IsNullOrEmpty(parameter.Name))
                    {
                        continue;
                    }

                    choice.ParameterNames.Add(parameter.Name);
                    if (!StandardParameterNames.Contains(parameter.Name.Trim()))
                    {
                        choice.Substitutions[parameter.Name] = string.IsNullOrWhiteSpace(parameter.DefaultValue)
                            ? KeptTag
                            : parameter.DefaultValue;
                    }
                }

                Assert.True(choice.ParameterNames.Count > 0, "Source-seam probe for '" + candidate + "' reported no parameters.");
                return choice;
            }

            private GenieChoice TryProbeGenie(string candidate, string libraryHint, List<string> failures, string probeProject = null)
            {
                Dictionary<string, object> args = Args(
                    "project_name", probeProject ?? ProjectName, "genie_name", candidate);
                if (!string.IsNullOrEmpty(libraryHint))
                {
                    args["library_name"] = libraryHint;
                }

                ToolResult result = Call("inspect_genie", args);
                if (result.Ok)
                {
                    Dictionary<string, object> data = DataOf(result);
                    var choice = new GenieChoice
                    {
                        Name = Convert.ToString(data["genie_name"]),
                        Library = Convert.ToString(data["library_name"]),
                        SourceProject = Convert.ToString(data["source_project"]),
                        LibraryProjectName = Convert.ToString(data["source_project"]),
                        ParameterNames = new List<string>(),
                        Substitutions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    };
                    foreach (Dictionary<string, object> row in Rows(data["parameters"]))
                    {
                        string parameterName = Convert.ToString(row["name"]);
                        choice.ParameterNames.Add(parameterName);
                        bool standard = row.ContainsKey("is_likely_standard") && (bool)row["is_likely_standard"];
                        if (!standard)
                        {
                            string defaultValue = row.ContainsKey("default_value")
                                ? Convert.ToString(row["default_value"]) : null;
                            choice.Substitutions[parameterName] = string.IsNullOrWhiteSpace(defaultValue)
                                ? KeptTag
                                : defaultValue;
                        }
                    }

                    Assert.True(choice.ParameterNames.Count > 0, "Probed Genie '" + candidate + "' reported no parameters.");
                    return choice;
                }

                string wireCode = result.Error != null ? result.Error.WireCode : "(none)";
                if (wireCode == "builder_project_mismatch")
                {
                    throw LiveSkip.Because(
                        LiveGuard.OpenByPathBlocker(ProjectName, "inspect_genie")
                        + " Builder error: " + result.Error.Message);
                }

                failures.Add(candidate + " -> " + wireCode + ": " + result.Error.Message);
                return null;
            }

            /// <summary>
            /// Read-only library-object enumeration on a dedicated STA
            /// thread (`LibraryFirstObject(project, library, type)` +
            /// `LibraryNextObject` — the same member shapes the bridge
            /// uses for template picking). Returns enumerated object
            /// names (empty on any failure; the caller records that).
            /// </summary>
            private List<string> EnumerateLibraryObjectsViaSta(string libraryHint, short typeCode)
            {
                return EnumerateLibraryObjectsViaSta(ProjectName, libraryHint, typeCode);
            }

            private List<string> EnumerateLibraryObjectsViaSta(string projectName, string libraryHint, short typeCode)
            {
                var names = new List<string>();
                var thread = new Thread(delegate ()
                {
                    object application = null;
                    try
                    {
                        var invoker = new RawComDispatchInvoker();
                        application = invoker.BindActiveApplication();
                        ComInvocationResult first = invoker.Invoke(
                            application, "LibraryFirstObject",
                            new object[] { projectName, libraryHint, typeCode, ComOut.Str() });
                        string current = first.OutString(3);
                        while (!string.IsNullOrEmpty(current) && names.Count < 50)
                        {
                            names.Add(current);
                            ComInvocationResult next;
                            try
                            {
                                next = invoker.Invoke(
                                    application, "LibraryNextObject", new object[] { ComOut.Str() });
                            }
                            catch (ComInvocationException)
                            {
                                break;
                            }

                            string nextName = next.OutString(0);
                            if (string.IsNullOrEmpty(nextName) || string.Equals(nextName, current, StringComparison.Ordinal))
                            {
                                break;
                            }

                            current = nextName;
                        }
                    }
                    catch
                    {
                        // Enumeration is diagnostic-only; empty result recorded by caller.
                    }
                    finally
                    {
                        if (application != null)
                        {
                            try { Marshal.ReleaseComObject(application); } catch { }
                        }
                    }
                });
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                thread.Join(TimeSpan.FromSeconds(60));
                return names;
            }

            /// <summary>
            /// Cache behaviour (spec story 28, ticket #14 deferral):
            /// same-context repeats reuse the memory cache
            /// (<c>cached=true</c>); a fresh <b>ToolContext</b>
            /// (CitechMCP process restart) re-probes
            /// (<c>cached=false</c>). <b>Builder-restart invalidation
            /// is a documented limitation</b>: the Core cache
            /// fingerprint is (source library stamp + Include-chain
            /// fingerprint) with no Builder-session component, so a
            /// Builder restart alone does not invalidate a validated
            /// Core entry (the bridge-internal cache does clear when
            /// its session is marked unverified, but the Core cache
            /// short-circuits before the bridge). Recorded for the
            /// hardening report; not asserted as re-probe here.
            /// </summary>
            public void AssertCacheBehaviour(GenieChoice genie)
            {
                // Cross-project genies (Phase I) are probed via the
                // source-context seam, bypassing the tool-level Core
                // cache lane; the cached/re-probe assertions apply to
                // same-project probes only.
                if (!string.IsNullOrEmpty(genie.LibraryProjectName)
                    && !string.Equals(genie.LibraryProjectName, ProjectName, StringComparison.OrdinalIgnoreCase))
                {
                    _output.WriteLine(
                        "Cache-behaviour check skipped for cross-project Genie (source '" + genie.LibraryProjectName
                        + "'): probed via source seam, not the tool-level cache lane.");
                    return;
                }

                Dictionary<string, object> args = Args(
                    "project_name", ProjectName, "genie_name", genie.Name, "library_name", genie.Library);

                ToolResult repeat = Call("inspect_genie", args);
                Dictionary<string, object> repeatData = RequireBuilderOk(repeat, "inspect_genie(cache-repeat)");
                Assert.True((bool)repeatData["cached"], "Same-context repeat probe must be served from cache (cached=true).");

                ToolContext freshContext = ProductionComposition.CreateToolContext(_host, _bridge, null);
                ToolResult reprobe = _registry.Dispatch("inspect_genie", args, freshContext);
                Dictionary<string, object> reprobeData = RequireBuilderOk(reprobe, "inspect_genie(fresh-context-reprobe)");
                Assert.False((bool)reprobeData["cached"], "Fresh-context probe must re-probe the bridge (cached=false).");
                _output.WriteLine("Live Genie cache: same-context cached=true, fresh-context cached=false (re-probe).");
            }

            // ----------------------------------------------------------
            // Raw DBF evidence
            // ----------------------------------------------------------

            private string FindVariableDbf()
            {
                string file = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "variable.DBF", StringComparison.OrdinalIgnoreCase));
                Assert.True(file != null, "variable.DBF not found in live project directory: " + _projectDirectory);
                return file;
            }

            public RawTagCount RawTagCounts(string tagName)
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(FindVariableDbf());
                var counts = new RawTagCount();
                foreach (DbfRecord record in table.Records)
                {
                    string name = Convert.ToString(record.Values["NAME"]).Trim();
                    if (!string.Equals(name, tagName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    counts.Total++;
                    if (record.IsDeleted)
                    {
                        counts.Deleted++;
                    }
                    else
                    {
                        counts.Live++;
                    }
                }

                return counts;
            }

            /// <summary>
            /// Induce a compile error the way ticket #12 prescribes:
            /// raw-append (Core DBF engine, test setup only — bypasses
            /// tool validation deliberately) a Variable Tag row whose
            /// UNIT references a nonexistent IO Device, then compile.
            /// By default the stale variable.NDX is removed (temp copy
            /// only) so Builder reads the appended row during compile;
            /// Phase N passes <paramref name="removeVariableNdx"/> false
            /// to keep the pack-rebuilt index (compile must reach UNIT
            /// validation instead of fataling F4019).
            /// </summary>
            /// <summary>
            /// Ticket #32 lane 1 induced-ii carrier (temp copy only):
            /// raw-append a Trend row whose EXPR is a plain identifier
            /// naming a missing tag, bypassing the tool's strict
            /// plain-identifier validation so the COMPILER must surface
            /// it. Deletes Trend.NDX (pack rebuilds it, ADR 0011).
            /// </summary>
            public void AppendBadTrendRowViaEngine(string trendName, string missingExpr)
            {
                string path = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "trend.dbf", StringComparison.OrdinalIgnoreCase));
                Assert.True(path != null, "Trend.dbf not found in temp project: " + _projectDirectory);
                DbfTableFile table = DbfTableFile.ReadFromFile(path);
                byte[] raw = table.CreateBlankRecordBytes();
                ApplyIfPresent(table, raw, "NAME", trendName);
                ApplyIfPresent(table, raw, "EXPR", missingExpr);
                ApplyIfPresent(table, raw, "SAMPLEPER", "00:00:02");
                ApplyIfPresent(table, raw, "PERIOD", "24:00:00");
                ApplyIfPresent(table, raw, "TYPE", "TRN_PERIODIC");
                ApplyIfPresent(table, raw, "CLUSTER", ClusterName);
                table.Records.Add(new DbfRecord(table.Records.Count, false, raw, table.DecodeRecord(raw)));
                File.WriteAllBytes(path, table.ToBytes());

                string ndx = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "trend.NDX", StringComparison.OrdinalIgnoreCase));
                if (ndx != null)
                {
                    File.Delete(ndx);
                }

                _output.WriteLine(
                    "Live induced trend row appended: NAME='" + trendName + "', EXPR='" + missingExpr
                    + "' (raw engine, temp copy; Trend.NDX removed for pack rebuild).");
            }

            /// <summary>
            /// Ticket #32 lane 2 evidence: verbatim raw Errlog rows
            /// evidencing a `.ci` file (E_TABLE or E_PAGE carrying a
            /// .ci path/stem), read straight from the temp project's
            /// Errlog.dbf so the live row shape (ADR 0015 Lane E:
            /// E_REC='0', line inside E_CONTEXT as Line[N]) is recorded
            /// without production-reader interpretation.
            /// </summary>
            public string DumpRawErrlogCiRows()
            {
                string path = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "errlog.DBF", StringComparison.OrdinalIgnoreCase));
                if (path == null)
                {
                    return "(errlog.DBF absent in temp project)";
                }

                DbfTableFile table = DbfTableFile.ReadFromFile(path);
                var parts = new List<string>();
                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string eTable = Convert.ToString(record.Values["E_TABLE"]) ?? string.Empty;
                    string ePage = Convert.ToString(record.Values["E_PAGE"]) ?? string.Empty;
                    if (eTable.IndexOf(".ci", StringComparison.OrdinalIgnoreCase) < 0
                        && ePage.IndexOf(".ci", StringComparison.OrdinalIgnoreCase) < 0
                        && eTable.IndexOf("Live32Loop", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    parts.Add(
                        "E_TYPE='" + Convert.ToString(record.Values["E_TYPE"]).Trim()
                        + "' E_REC='" + Convert.ToString(record.Values["E_REC"]).Trim()
                        + "' E_PAGE='" + Convert.ToString(record.Values["E_PAGE"]).Trim()
                        + "' E_FIELD='" + Convert.ToString(record.Values["E_FIELD"]).Trim()
                        + "' E_TABLE='" + eTable.Trim()
                        + "' E_ERROR='" + Convert.ToString(record.Values["E_ERROR"]).Trim()
                        + "' E_CONTEXT='" + Convert.ToString(record.Values["E_CONTEXT"]).Trim()
                        + "' E_TAG='" + Convert.ToString(record.Values["E_TAG"]).Trim() + "'");
                }

                return parts.Count == 0 ? "(no .ci Errlog rows)" : string.Join("\n", parts.ToArray());
            }

            public void AppendBadTagRowViaEngine(bool removeVariableNdx = true)
            {
                string path = FindVariableDbf();
                DbfTableFile table = DbfTableFile.ReadFromFile(path);
                byte[] raw = table.CreateBlankRecordBytes();
                ApplyIfPresent(table, raw, "NAME", BadTagName);
                ApplyIfPresent(table, raw, "TYPE", "INT");
                ApplyIfPresent(table, raw, "UNIT", BadUnitName);
                ApplyIfPresent(table, raw, "ADDR", "I100");
                ApplyIfPresent(table, raw, "CLUSTER", ClusterName);
                table.Records.Add(new DbfRecord(table.Records.Count, false, raw, table.DecodeRecord(raw)));
                File.WriteAllBytes(path, table.ToBytes());

                string ndx = Directory.GetFiles(_projectDirectory)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "variable.NDX", StringComparison.OrdinalIgnoreCase));
                if (removeVariableNdx && ndx != null)
                {
                    File.Delete(ndx);
                }

                // Phase K evidence: a nonexistent UNIT alone compiles
                // cleanly (two sessions verified) — the compiler does
                // not error on it. Append a second row with an invalid
                // TYPE enum value as the induced-error carrier.
                byte[] rawBadType = table.CreateBlankRecordBytes();
                ApplyIfPresent(table, rawBadType, "NAME", "Live17BadType");
                ApplyIfPresent(table, rawBadType, "TYPE", "INVALIDTYPE99");
                ApplyIfPresent(table, rawBadType, "UNIT", IoDeviceName);
                ApplyIfPresent(table, rawBadType, "ADDR", "I101");
                ApplyIfPresent(table, rawBadType, "CLUSTER", ClusterName);
                table.Records.Add(new DbfRecord(table.Records.Count, false, rawBadType, table.DecodeRecord(rawBadType)));
                File.WriteAllBytes(path, table.ToBytes());

                _output.WriteLine("Live induced row appended: NAME='" + BadTagName + "', UNIT='" + BadUnitName + "' (raw engine, temp copy).");
                _output.WriteLine("Live induced row appended: NAME='Live17BadType', TYPE='INVALIDTYPE99' (raw engine, temp copy).");
            }

            private static void ApplyIfPresent(DbfTableFile table, byte[] raw, string fieldName, string value)
            {
                DbfFieldDefinition field = table.FindField(fieldName);
                if (field != null)
                {
                    table.ApplyFieldValue(raw, field, value);
                }
            }
        }
    }
}
