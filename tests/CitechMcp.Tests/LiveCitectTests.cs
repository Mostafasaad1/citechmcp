using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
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

            Assert.Equal(28, registry.Definitions.Count);
            string[] names = registry.Definitions.Select(d => d.Name).ToArray();
            Assert.Contains("diagnose_environment", names);
            Assert.Contains("create_project", names);
            Assert.Contains("provision_standalone_topology", names);
            Assert.Contains("provision_io_device", names);
            Assert.Contains("bulk_upsert_equipment", names);
            Assert.Contains("bulk_upsert_variable_tags", names);
            Assert.Contains("delete_variable_tags", names);
            Assert.Contains("pack_project", names);
            Assert.Contains("compile_project", names);
            Assert.Contains("list_graphics_library", names);
            Assert.Contains("inspect_genie", names);
            Assert.Contains("create_graphics_page", names);
            Assert.Contains("mutate_graphics_page", names);
            Assert.Contains("inspect_graphics_page", names);
            Assert.Contains("preview_graphics_page", names);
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
    /// error). Builder steps that fail with
    /// <c>builder_project_mismatch</c> against the temp-root project
    /// convert to an explicit skip carrying the open-by-path blocker
    /// (ADR 0009): no <c>ProjectOpen</c>/path member exists, so a
    /// temp-registered project cannot be selected by a launched
    /// Builder. The suite never creates anything in the real User
    /// root as a fallback.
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

            // Physically-present-but-logically-deleted row before Pack:
            // Pack (a Builder lane, proven in the Builder test) is what
            // must remove it.
            RawTagCount counts = _fixture.RawTagCounts(DeletedTag);
            Assert.Equal(1, counts.Total);
            Assert.Equal(1, counts.Deleted);
            Assert.Equal(0, counts.Live);
        }

        [LiveFact]
        public void Live_BuilderSequence_GeniePageMutatePreviewPackCompileAndInducedError()
        {
            LiveGuard.EnsureLive();
            _fixture = new LiveFixture(_output);
            _fixture.RunDbfSideSequence();

            Dictionary<string, object> library = _fixture.ListGraphicsLibrary();
            string templateStyle = _fixture.PickTemplateStyle(library);
            string genieLibraryHint = _fixture.PickGenieLibrary(library);
            _output.WriteLine("Live template style='" + templateStyle + "', genie library hint='" + genieLibraryHint + "'.");

            // --- Genie discovery + probing (FirstPropertyEx route) ---
            GenieChoice genie = _fixture.DiscoverGenie(genieLibraryHint);
            _output.WriteLine(
                "Live Genie chosen: '" + genie.Name + "' in library '" + genie.Library
                + "' (source '" + genie.SourceProject + "'), parameters: "
                + string.Join(", ", genie.ParameterNames.ToArray()) + ".");

            // Cache-on-restart check (ticket #14 deferral): same-context
            // repeat is served from the memory cache; a fresh context
            // (CitechMCP restart) re-probes. Builder-restart
            // invalidation is a documented limitation — see comment in
            // AssertCacheBehaviour.
            _fixture.AssertCacheBehaviour(genie);

            // --- Create Graphics Page from a real Template ---
            ToolResult createResult = _fixture.Call("create_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", PageName,
                "template_name", templateStyle));
            _fixture.RequireBuilderOk(createResult, "create_graphics_page");
            _output.WriteLine("Live page created from template '" + templateStyle + "': " + PageName + ".");

            // --- Mutate: place Genie + rectangle + ellipse, then
            // set_properties on the rectangle and delete the ellipse ---
            Dictionary<string, object> substitutions = new Dictionary<string, object>();
            foreach (KeyValuePair<string, string> pair in genie.Substitutions)
            {
                substitutions[pair.Key] = pair.Value;
            }

            ToolResult batch1 = _fixture.Call("mutate_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", PageName,
                "operations", new List<object>
                {
                    Op("kind", "place_genie", "library_name", genie.Library, "genie_name", genie.Name,
                        "x", 120, "y", 120, "substitutions", substitutions),
                    Op("kind", "place_primitive", "primitive_type", "rectangle", "x", 420, "y", 120, "width", 160, "height", 80),
                    Op("kind", "place_primitive", "primitive_type", "ellipse", "x", 420, "y", 260, "width", 120, "height", 60)
                }));
            Dictionary<string, object> batch1Data = _fixture.RequireBuilderOk(batch1, "mutate_graphics_page(place)");
            List<Dictionary<string, object>> applied1 = Rows(batch1Data["applied"]);
            Assert.Equal(3, applied1.Count);
            int genieAn = Convert.ToInt32(applied1[0]["an"]);
            int rectangleAn = Convert.ToInt32(applied1[1]["an"]);
            int ellipseAn = Convert.ToInt32(applied1[2]["an"]);
            _output.WriteLine("Live placements: genie AN=" + genieAn + ", rectangle AN=" + rectangleAn + ", ellipse AN=" + ellipseAn + ".");

            ToolResult batch2 = _fixture.Call("mutate_graphics_page", Args(
                "project_name", ProjectName,
                "page_name", PageName,
                "operations", new List<object>
                {
                    Op("kind", "set_properties", "an", rectangleAn,
                        "properties", new Dictionary<string, object> { { "fill_color", 5 } }),
                    Op("kind", "delete_objects", "ans", new List<object> { ellipseAn })
                }));
            _fixture.RequireBuilderOk(batch2, "mutate_graphics_page(set_properties+delete)");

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
                + "; probed Genie parameters: " + string.Join(", ", genie.ParameterNames.ToArray()) + ".");
            Assert.Contains(genieAn, presentAns);
            Assert.Contains(rectangleAn, presentAns);
            Assert.DoesNotContain(ellipseAn, presentAns);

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

            // --- Pack: deleted tag physically gone afterwards ---
            RawTagCount beforePack = _fixture.RawTagCounts(DeletedTag);
            Assert.Equal(1, beforePack.Total);
            Assert.Equal(1, beforePack.Deleted);

            ToolResult packResult = _fixture.Call("pack_project", Args("project_name", ProjectName));
            _fixture.RequireBuilderOk(packResult, "pack_project");

            RawTagCount afterPack = _fixture.RawTagCounts(DeletedTag);
            _output.WriteLine("Live pack: '" + DeletedTag + "' raw rows before=" + beforePack.Total + ", after=" + afterPack.Total + ".");
            Assert.Equal(0, afterPack.Total);

            // --- Compile clean pass ---
            ToolResult compileOk = _fixture.Call("compile_project", Args(
                "project_name", ProjectName, "pack_first", false));
            Dictionary<string, object> compileOkData = _fixture.RequireBuilderOk(compileOk, "compile_project(clean)");
            Assert.True((bool)compileOkData["success"], "Clean compile must succeed. raw_text: " + Convert.ToString(compileOkData["raw_text"]));
            _output.WriteLine("Live clean compile: success=true.");

            // --- Induced compile error -> structured diagnostics ---
            _fixture.AppendBadTagRowViaEngine();
            ToolResult compileBad = _fixture.Call("compile_project", Args(
                "project_name", ProjectName, "pack_first", false));
            Dictionary<string, object> compileBadData = _fixture.RequireBuilderOk(compileBad, "compile_project(induced)");
            Assert.False((bool)compileBadData["success"], "Induced-error compile must fail. raw_text: " + Convert.ToString(compileBadData["raw_text"]));
            List<object> diagnostics = Assert.IsType<List<object>>(compileBadData["diagnostics"]);
            Assert.True(diagnostics.Count > 0, "Induced-error compile must return structured diagnostics.");
            string rawText = Convert.ToString(compileBadData["raw_text"]) ?? string.Empty;
            _output.WriteLine(
                "Live induced compile: success=false, diagnostics=" + diagnostics.Count
                + ", raw_text contains induced UNIT '" + BadUnitName + "': " + rawText.Contains(BadUnitName) + ".");
            Assert.True(
                rawText.Contains(BadUnitName) || rawText.Contains(BadTagName),
                "Raw compile text must contain the induced reference ('" + BadUnitName + "' or '" + BadTagName + "'). raw_text: " + rawText);
        }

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
            private readonly IGraphicsBuilderBridge _bridge;
            private readonly ToolRegistry _registry;
            private readonly ToolContext _context;
            private readonly ICitectHostEnvironment _host;

            public LiveFixture(ITestOutputHelper output)
            {
                _output = output;

                CitectHostEnvironment probe = new CitectHostEnvironment();
                ResolvedPath realHome = probe.ResolveCitectHomePath();
                if (realHome == null || string.IsNullOrWhiteSpace(realHome.Path) || !Directory.Exists(realHome.Path))
                {
                    throw LiveSkip.Because(
                        "LiveCitect skipped: Citect SCADA 2018 install not found via registry/standard discovery; "
                        + "run on the canonical machine with Citect SCADA 2018 R2 installed.");
                }

                string realUserRoot = probe.ResolveUserRootPath().Path;
                if (string.IsNullOrWhiteSpace(realUserRoot) || !Directory.Exists(realUserRoot))
                {
                    throw LiveSkip.Because(
                        "LiveCitect skipped: real Citect User root not found; cannot copy the MASTER.DBF registry "
                        + "or Tab starter chain libraries (read-only) into the temp root.");
                }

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

                try
                {
                    if (Directory.Exists(_root))
                    {
                        Directory.Delete(_root, true);
                    }
                }
                catch
                {
                    // Best-effort: a Builder launched by the suite may
                    // still hold temp files open; the runbook covers
                    // closing it. Temp leftovers are harmless.
                }
            }

            // ----------------------------------------------------------
            // Setup copies (read-only sources, temp destinations only)
            // ----------------------------------------------------------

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
                string tempMaster = Path.Combine(_userRoot, "MASTER.DBF");
                File.Copy(sourceMaster, tempMaster);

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
                CopyProjectSubset(
                    Path.Combine(realUserRoot, "Tab_Style_Include"),
                    Path.Combine(_userRoot, "Tab_Style_Include"),
                    new[] { ".ctl", ".ctt", ".ctm" },
                    new[] { "INCLUDE.DBF", "SYMBOL.DBF" });
                CopyProjectSubset(
                    Path.Combine(realUserRoot, "Library_Controls"),
                    Path.Combine(_userRoot, "Library_Controls"),
                    new string[0],
                    new[] { "INCLUDE.DBF" });
            }

            private static void CopyProjectSubset(string sourceDirectory, string destinationDirectory, string[] extensions, string[] namedFiles)
            {
                Directory.CreateDirectory(destinationDirectory);
                if (!Directory.Exists(sourceDirectory))
                {
                    return;
                }

                foreach (string file in Directory.GetFiles(sourceDirectory))
                {
                    string extension = Path.GetExtension(file);
                    bool wanted = extensions.Any(e => string.Equals(e, extension, StringComparison.OrdinalIgnoreCase))
                        || namedFiles.Any(n => string.Equals(n, Path.GetFileName(file), StringComparison.OrdinalIgnoreCase));
                    if (wanted)
                    {
                        File.Copy(file, Path.Combine(destinationDirectory, Path.GetFileName(file)), true);
                    }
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

            public GenieChoice DiscoverGenie(string libraryHint)
            {
                var failures = new List<string>();
                foreach (string candidate in GenieCandidates)
                {
                    Dictionary<string, object> args = Args(
                        "project_name", ProjectName, "genie_name", candidate);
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
                }

                Assert.Fail("No candidate Genie probed successfully. Failures: " + string.Join(" | ", failures.ToArray()));
                return null;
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
            /// The stale variable.NDX is removed (temp copy only) so
            /// Builder reads the appended row during compile.
            /// </summary>
            public void AppendBadTagRowViaEngine()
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
                if (ndx != null)
                {
                    File.Delete(ndx);
                }

                _output.WriteLine("Live induced row appended: NAME='" + BadTagName + "', UNIT='" + BadUnitName + "' (raw engine, temp copy).");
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
