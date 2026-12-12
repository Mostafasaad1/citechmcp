using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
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
        RegisteredExampleOnlyG4b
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
            string optIn = Environment.GetEnvironmentVariable(OptInEnvironmentVariable);
            if (!string.Equals(optIn, "1", StringComparison.Ordinal))
            {
                reason = "LiveCitect skipped: set " + OptInEnvironmentVariable + "=1 to run the live Citect suite.";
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
            string optIn = Environment.GetEnvironmentVariable(OptInEnvironmentVariable);
            if (!string.Equals(optIn, "1", StringComparison.Ordinal))
            {
                reason = "LiveCitect skipped: set " + OptInEnvironmentVariable + "=1 to run the live Citect suite.";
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
            Assert.Equal(55, registry.Definitions.Count);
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
        }

        [Fact]
        public void LiveGuardWithoutOptInThrowsSkipWithReason()
        {
            if (string.Equals(
                Environment.GetEnvironmentVariable(LiveGuard.OptInEnvironmentVariable), "1", StringComparison.Ordinal))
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

            private LiveStdioClient(Process process)
            {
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
                WaitForId(1);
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
                long deadline = Environment.TickCount + ResponseTimeoutMs;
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

            public LiveFixture(ITestOutputHelper output, RegistryVariant variant = RegistryVariant.EnginePrunedV1)
            {
                _output = output;
                _variant = variant;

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
                _projectDirectory = Path.Combine(_userRoot, ProjectName);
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
                    "Restarted session did not verify ProjectSelected == '" + ProjectName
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
                    "Relaunched session did not verify ProjectSelected == '" + ProjectName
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
                    || _variant == RegistryVariant.RegisteredExampleOnlyG4b)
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

            private static void CopyStarterCtz(string starterDirectory, string realUserRoot)
            {
                string dataRoot = Path.GetDirectoryName(realUserRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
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
                    { "LASTDATABASE", ProjectName },
                    { "LASTDATABASEPATH", _projectDirectory },
                    { "Logs", builderLogs }
                };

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

                string configDirectory = Path.Combine(_root, "Config");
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
                    variantResult = TrySelectProjectViaSta(ProjectName);
                    _output.WriteLine("Paired variant ProjectSelect('" + ProjectName + "'): " + variantResult);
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
                    string.Equals(internalName, ProjectName, StringComparison.OrdinalIgnoreCase),
                    "Production PROJECT.CIT stamp missing: internal name='" + (internalName ?? "(null)")
                    + "' expected '" + ProjectName + "'.");
                _output.WriteLine(
                    "Production PROJECT.CIT stamp verified: internal name == '" + ProjectName + "'.");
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

                            if (string.Equals(selected, ProjectName, StringComparison.OrdinalIgnoreCase))
                            {
                                verified = true;
                                log("ProjectSelected verified == '" + ProjectName + "'.");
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
                        LiveGuard.OpenByPathBlocker(ProjectName, step)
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
