using CitechMcp.Core.Build;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Collaborators handed to every tool handler at dispatch time: the
    /// two edge seams and the logger. Production handlers run against the
    /// real host/Builder implementations; tests inject the fakes, so all
    /// business logic runs for real against temporary disk directories.
    /// </summary>
    public sealed class ToolContext
    {
        public ToolContext(ICitectHostEnvironment hostEnvironment, IGraphicsBuilderBridge graphicsBuilder, ICitechMcpLogger logger)
        {
            HostEnvironment = hostEnvironment;
            GraphicsBuilder = graphicsBuilder;
            Logger = logger;
            GraphicsGenieCache = new GenieSchemaCache();
            GraphicsLibraryCatalogCache = new GraphicsLibraryCatalogCache();
            // Ticket #37: clean default shared citect.ini seam over the
            // host environment (--user-root / CITECHMCP_USER_ROOT isolation
            // included); production composition replaces it with one shared
            // instance also handed to the Runtime adapter. Resolution is lazy (the
            // resolver delegate runs only on ResolveIniPath), so a null or
            // fake host environment here touches neither disk nor registry.
            CitectIniStore = new FileCitectIniStore(hostEnvironment);
        }

        public ICitectHostEnvironment HostEnvironment { get; }

        public IGraphicsBuilderBridge GraphicsBuilder { get; }

        /// <summary>
        /// CtAPI <b>Runtime</b> bridge seam (ticket #29), wired by
        /// production composition to the Server-side adapter. Settable
        /// (like <see cref="IndexRebuilder"/>) so contexts built by
        /// pre-Runtime tests keep compiling/running unchanged; null means
        /// "no Runtime bridge configured" — runtime tools then fail
        /// <c>internal_error</c> (except <c>runtime_status</c>, which
        /// still reports not-running data rather than erroring).
        /// </summary>
        public ICtApiRuntimeBridge RuntimeBridge { get; set; }

        /// <summary>
        /// <b>Runtime Write Gate</b> state (ticket #30, ADR 0012): true
        /// only when the server was launched with
        /// <c>--allow-runtime-writes</c>. Defaults false (fail closed):
        /// contexts built by pre-gate tests keep compiling/running and
        /// their <c>runtime_write_tag</c>/<c>runtime_call_cicode</c>
        /// calls refuse with <c>runtime_writes_disabled</c> before any
        /// bridge contact. Production composition sets this once from
        /// the parsed startup flag; the Core runtime service enforces
        /// it, and the production adapter carries the same parsed value
        /// as a second, fail-closed layer.
        /// </summary>
        public bool RuntimeWritesAllowed { get; set; }

        /// <summary>
        /// Shared <c>citect.ini</c> seam (ticket #37), exposed to every tool
        /// handler so Core consumers (e.g. <c>configure_computer_setup</c>,
        /// ticket #40) resolve/read/atomically-write the ini through the
        /// exact store the Server Runtime adapter uses — no duplicated INI
        /// plumbing. Defaults in the constructor to a production
        /// <see cref="FileCitectIniStore"/> over <see cref="HostEnvironment"/>;
        /// settable (like <see cref="RuntimeBridge"/>) so tests inject fakes
        /// and production composition can share one instance with the
        /// adapter. Never null unless a caller explicitly sets it null.
        /// </summary>
        public ICitectIniStore CitectIniStore { get; set; }

        public ICitechMcpLogger Logger { get; }

        /// <summary>
        /// Test seam: full path of the per-Project write-lock directory.
        /// Null (production) means <c>%LOCALAPPDATA%\CitechMcp\locks</c>.
        /// </summary>
        public string LocksDirectoryOverride { get; set; }

        /// <summary>
        /// Test seam: full path of the Snapshot Backup root (the per-Project
        /// subfolder is appended). Null (production) means
        /// <c>%LOCALAPPDATA%\CitechMcp\backups</c> per ADR 0003.
        /// </summary>
        public string BackupsDirectoryOverride { get; set; }

        /// <summary>
        /// Memory-only <b>Genie</b> schema cache shared by every dispatch
        /// on this context (ticket #14). Lives here rather than on a
        /// per-call service instance so repeat <c>inspect_genie</c> calls
        /// reuse probes; never persisted to disk.
        /// </summary>
        public GenieSchemaCache GraphicsGenieCache { get; }

        /// <summary>
        /// Memory-only cached graphics library catalog shared by every
        /// dispatch on this context (ticket #39, ADR-0019): keyed by
        /// <c>(project_name, include_chain_fingerprint)</c> and
        /// stat-validated on every <c>search_graphics_library</c> call,
        /// so <c>INCLUDE.DBF</c>, <c>SYMBOL.DBF</c>, and library-file
        /// changes invalidate transparently. Never persisted.
        /// </summary>
        public GraphicsLibraryCatalogCache GraphicsLibraryCatalogCache { get; }

        /// <summary>
        /// Vendor index rebuilder invoked by native pack after
        /// compaction (ADR 0011). Null (tests that do not wire it) skips
        /// rebuilding silently for back-compatibility; production
        /// composition always wires the Server-side vendor runner.
        /// Rebuild failures surface as pack warnings, never tool errors.
        /// </summary>
        public IProjectIndexRebuilder IndexRebuilder { get; set; }
    }
}
