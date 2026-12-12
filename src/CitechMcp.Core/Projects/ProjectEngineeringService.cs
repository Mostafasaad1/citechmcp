using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Build;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Projects
{
    /// <summary>
    /// Project Engineering service behind the lifecycle tools
    /// (<c>list_projects</c>, <c>inspect_project</c>, <c>create_project</c>,
    /// <c>set_project_includes</c>). Owns the <c>MASTER.DBF</c> project
    /// registry read path, the recursive <b>Include</b> walk, clone-based
    /// <b>Project</b> creation from a <b>Starter Project</b>, and the guarded
    /// writes (System Project block, <b>Studio Lockout</b>, per-Project /
    /// registry write locks, <b>Snapshot Backup</b>, atomic swap, stale
    /// <c>.ndx</c> removal) shared with the Topology service.
    ///
    /// Documented choices for this ticket:
    /// <list type="bullet">
    /// <item><b>Missing Include table:</b> a Project directory without a
    /// readable <c>INCLUDE.DBF</c> is reported by reads as broken
    /// (<c>missing_include_table</c>), never as a crash and never silently as
    /// "no includes". Writes refuse to replace a table that is not there
    /// (<c>include_broken</c> / <c>include_table_missing</c>) rather than
    /// synthesizing a schema.</item>
    /// <item><b>Registry lock/backup keying:</b> writes to the shared
    /// <c>MASTER.DBF</c> registry file are serialized with an internal
    /// reserved lock key, <c>__citechmcp_registry__</c> (the lock file
    /// <c>__citechmcp_registry__.lock</c> in the same locks directory as the
    /// per-Project locks, fail-fast like every other lock). That exact name
    /// is rejected as a Project name so a real Project can never collide
    /// with it. Snapshot Backups of <c>MASTER.DBF</c> use the same key as
    /// the backup subfolder: <c>backups\__citechmcp_registry__\MASTER.DBF.&lt;timestamp&gt;.&lt;operation8&gt;.bak</c>,
    /// following the #5 naming scheme so the backup-lifecycle ticket can
    /// group them by <c>operation_id</c>.</item>
    /// <item><b>Starter cloning:</b> <c>.ctz</c> files are plain ZIP archives
    /// (proven on <c>Tab_Style_1_HD1080_titlebar.ctz</c>: trial extraction
    /// into a temp directory produced a Project-shaped folder with 86 DBF
    /// tables including <c>include.DBF</c>). Cloning therefore extracts the
    /// ZIP with zip-slip protection into a staging sibling inside the User
    /// root and moves it to the fixed destination. <c>CtBack32.exe</c> exists
    /// in the install Bin but launches a GUI with no console output, so it
    /// is not automated. Folder starters are copied recursively.</item>
    /// <item><b>Registered versions:</b> new registry rows carry blank
    /// <c>MAJOR_VER</c>/<c>MINOR_VER</c> (matching the existing user rows
    /// such as Example) and <c>DATE</c>/<c>TIME</c> in the real rows' format
    /// (<c>dd MMM yyyy</c> / <c>HH:mm</c>, invariant culture).</item>
    /// <item><b>Include replacement:</b> <c>set_project_includes</c> replaces
    /// every live <c>INCLUDE.DBF</c> row with the proposed list (logically
    /// deleted rows are dropped; a retained target keeps its existing
    /// <c>COMMENT</c>).</item>
    /// </list>
    /// </summary>
    public sealed class ProjectEngineeringService
    {
        /// <summary>Internal reserved lock/backup key for the shared <c>MASTER.DBF</c> registry file.</summary>
        public const string RegistryLockKey = "__citechmcp_registry__";

        /// <summary>Installed default <b>Starter Project</b> name used when none is named.</summary>
        public const string DefaultStarterName = "Tab_Style_1_HD1080_titlebar";

        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";
        private const string DateFormat = "dd MMM yyyy";
        private const string TimeFormat = "HH:mm";

        private static readonly string[] MasterRequiredFields =
        {
            "NAME", "TITLE", "PATH", "MAJOR_VER", "MINOR_VER", "DATE", "TIME", "PRIVILEGE", "STATUS"
        };

        /// <summary>Canonical <b>Starter Style</b> order for discovery output (ADR-0019 + Spike B).</summary>
        private static readonly string[] StarterStyleOrder =
        {
            "situational_awareness", "tab_style", "classic", "other"
        };

        private readonly ToolContext _context;

        public ProjectEngineeringService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // list_projects
        // ------------------------------------------------------------------

        /// <summary>
        /// Reads <c>MASTER.DBF</c> read-only (no lock) and returns every live
        /// registry row sorted by name, annotated with on-disk existence and
        /// the <see cref="SystemProjectClassifier"/> verdict (hit + reason).
        /// Rows pointing at missing directories are flagged, not dropped.
        /// Logically deleted rows are excluded and counted separately.
        /// </summary>
        public ToolResult ListProjects(IReadOnlyDictionary<string, object> arguments)
        {
            RequireHost();
            RegistrySnapshot registry = LoadRegistry(ResolveUserRootOrThrow());

            List<RegistryRow> rows = registry.LiveRows
                .OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.Ordinal)
                .ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            List<object> projects = new List<object>();
            int missingCount = 0;
            int systemCount = 0;
            foreach (RegistryRow row in rows)
            {
                bool exists = DirectoryExists(row, registry.UserRoot);
                Dictionary<string, object> described = DescribeRegistryRow(row, exists);
                if (!exists)
                {
                    missingCount++;
                }

                if (row.IsSystemProject)
                {
                    systemCount++;
                }

                projects.Add(described);
            }

            List<string> warnings = new List<string>();
            if (missingCount > 0)
            {
                warnings.Add("missing_on_disk: " + missingCount + " registered Project(s) point at directories that do not exist.");
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "user_root", registry.UserRoot },
                { "registry_file", registry.MasterFilePath },
                { "projects", projects },
                { "project_count", projects.Count },
                { "system_project_count", systemCount },
                { "missing_on_disk_count", missingCount },
                { "total_rows", registry.TotalRows },
                { "deleted_rows", registry.DeletedRows }
            };
            return ToolResult.Success(data, warnings);
        }

        // ------------------------------------------------------------------
        // inspect_project
        // ------------------------------------------------------------------

        /// <summary>
        /// Returns the registry row for one Project (case-insensitive lookup,
        /// canonical registered casing in the output) plus its recursive
        /// Include chain. Unknown names fail with <c>not_found</c>. A missing
        /// directory or Include table is reported in the chain, not as an
        /// error. The walk uses a visited set plus a DFS stack, so cycles are
        /// flagged with their cycle path and never loop forever.
        /// </summary>
        public ToolResult InspectProject(IReadOnlyDictionary<string, object> arguments)
        {
            RequireHost();
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);

            RegistrySnapshot registry = LoadRegistry(ResolveUserRootOrThrow());
            RegistryRow row;
            if (!registry.TryFind(projectName, out row))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + projectName + "' is not registered in MASTER.DBF.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "not_registered" }
                    });
            }

            ChainResult chain = WalkIncludeChain(row.Name, registry);
            bool directoryExists = DirectoryExists(row, registry.UserRoot);

            List<string> warnings = new List<string>();
            if (chain.HasCircularLinks)
            {
                warnings.Add("include_chain_circular: the Include chain of '" + row.Name + "' contains a circular reference.");
            }

            if (chain.HasBrokenLinks)
            {
                warnings.Add("include_chain_broken: the Include chain of '" + row.Name + "' contains missing targets or missing Include tables.");
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", row.Name },
                { "user_root", registry.UserRoot },
                { "registry_row", DescribeRegistryRow(row, directoryExists) },
                { "directory", ResolveRowDirectory(row, registry.UserRoot) },
                { "directory_exists", directoryExists },
                { "include_chain", chain.Entries.Select(e => (object)e.ToDictionary()).ToList() },
                { "chain_health", chain.Health },
                { "has_broken_links", chain.HasBrokenLinks },
                { "has_circular_links", chain.HasCircularLinks }
            };
            return ToolResult.Success(data, warnings);
        }

        // ------------------------------------------------------------------
        // list_starter_styles
        // ------------------------------------------------------------------

        /// <summary>
        /// Dynamically discovers installed <b>Starter Projects</b> through
        /// <see cref="ICitectHostEnvironment.DiscoverStarterProjects"/> —
        /// <c>.ctz</c> archives peeked in memory (zero temp extraction) and
        /// registered starter folders — and groups them into canonical
        /// <b>Starter Styles</b> per ADR-0019 + Spike B: <c>SA_Style_1_*</c>
        /// → <c>situational_awareness</c>, <c>Tab_Style_1_*</c> →
        /// <c>tab_style</c>, classic-named starters → <c>classic</c>,
        /// everything else (including <c>SxW_Style_1_*</c>) → <c>other</c>.
        /// A style with zero installed starters is omitted. The default
        /// starter per style prefers a <c>_HD1080_titlebar</c> stem, else
        /// the name-sorted first (preserving the V1
        /// <c>Tab_Style_1_HD1080_titlebar</c> default).
        /// </summary>
        public ToolResult ListStarterStyles(IReadOnlyDictionary<string, object> arguments)
        {
            RequireHost();
            Dictionary<string, List<StarterProject>> groups = GroupStartersByStyle();
            RegistrySnapshot registry = LoadRegistryOrNull();

            List<object> styles = new List<object>();
            int totalStarters = 0;
            foreach (string style in StarterStyleOrder)
            {
                List<StarterProject> starters;
                if (!groups.TryGetValue(style, out starters) || starters.Count == 0)
                {
                    continue;
                }

                totalStarters += starters.Count;
                List<StarterProject> sorted = starters
                    .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(s => s.Name, StringComparer.Ordinal)
                    .ToList();
                StarterProject defaultStarter = PickDefaultStarter(sorted);
                List<string> defaultIncludes = PeekStarterIncludes(defaultStarter);
                List<string> transitiveIncludes = GetTransitiveIncludes(defaultIncludes, registry);
                List<string> sampleTemplates = GetSampleTemplates(transitiveIncludes, registry);

                styles.Add(new Dictionary<string, object>
                {
                    { "style", style },
                    { "description", StarterStyleDescription(style) },
                    { "default_starter", defaultStarter.Name },
                    { "starters", sorted.Select(s => (object)s.Name).ToList() },
                    { "default_includes", defaultIncludes.Cast<object>().ToList() },
                    { "transitive_includes", transitiveIncludes.Cast<object>().ToList() },
                    { "sample_templates", sampleTemplates.Cast<object>().ToList() }
                });
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "styles", styles },
                { "total_starters", totalStarters }
            };
            return ToolResult.Success(data);
        }

        private static string StarterStyleDescription(string style)
        {
            switch (style)
            {
                case "situational_awareness":
                    return "Situational Awareness (SA Style) starter projects built on SA_Include-based Includes.";
                case "tab_style":
                    return "Tab Style starter projects built on Tab_Style_Include-based Includes.";
                case "classic":
                    return "Classic starter projects built on the classic Include-based Includes.";
                default:
                    return "Other installed Starter Projects (for example SxW Style) outside the canonical styles.";
            }
        }

        /// <summary>Spike B grouping: SA → situational_awareness, Tab → tab_style, SxW/other → other, classic-named → classic.</summary>
        private static string ClassifyStarterStyle(string starterName)
        {
            string name = (starterName ?? string.Empty).Trim();
            if (name.StartsWith("SA_Style", StringComparison.OrdinalIgnoreCase))
            {
                return "situational_awareness";
            }

            if (name.StartsWith("Tab_Style", StringComparison.OrdinalIgnoreCase))
            {
                return "tab_style";
            }

            if (name.StartsWith("Classic", StringComparison.OrdinalIgnoreCase)
                || name.IndexOf("_Classic", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "classic";
            }

            return "other";
        }

        private Dictionary<string, List<StarterProject>> GroupStartersByStyle()
        {
            Dictionary<string, List<StarterProject>> groups = new Dictionary<string, List<StarterProject>>(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<StarterProject> discovered = _context.HostEnvironment.DiscoverStarterProjects()
                ?? new List<StarterProject>();
            HashSet<string> seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (StarterProject starter in discovered)
            {
                if (starter == null || string.IsNullOrWhiteSpace(starter.Name) || !seenNames.Add(starter.Name.Trim()))
                {
                    continue;
                }

                string style = ClassifyStarterStyle(starter.Name);
                List<StarterProject> members;
                if (!groups.TryGetValue(style, out members))
                {
                    members = new List<StarterProject>();
                    groups[style] = members;
                }

                members.Add(starter);
            }

            return groups;
        }

        private static StarterProject PickDefaultStarter(List<StarterProject> sortedStarters)
        {
            foreach (StarterProject starter in sortedStarters)
            {
                if (starter.Name != null && starter.Name.IndexOf("HD1080_titlebar", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return starter;
                }
            }

            return sortedStarters[0];
        }

        /// <summary>
        /// Live <c>INCLUDE.DBF</c> <c>NAME</c> rows of one starter in stored
        /// order: peeked in memory from the <c>.ctz</c> ZIP for archives,
        /// read from disk for folder starters. Unreadable starters yield an
        /// empty list rather than failing discovery.
        /// </summary>
        private List<string> PeekStarterIncludes(StarterProject starter)
        {
            try
            {
                if (starter == null || string.IsNullOrWhiteSpace(starter.FullPath))
                {
                    return new List<string>();
                }

                if (Directory.Exists(starter.FullPath))
                {
                    IncludeLoadResult loaded = LoadIncludes(starter.FullPath);
                    return loaded.Rows.Select(r => r.Name).ToList();
                }

                if (File.Exists(starter.FullPath))
                {
                    using (ZipArchive archive = ZipFile.OpenRead(starter.FullPath))
                    {
                        ZipArchiveEntry entry = FindIncludeEntry(archive);
                        if (entry == null)
                        {
                            return new List<string>();
                        }

                        using (Stream entryStream = entry.Open())
                        using (MemoryStream buffer = new MemoryStream())
                        {
                            entryStream.CopyTo(buffer);
                            return ReadIncludeNamesFromDbfBytes(buffer.ToArray());
                        }
                    }
                }
            }
            catch
            {
                // Discovery is best-effort; an unreadable starter peeks as empty.
            }

            return new List<string>();
        }

        private static ZipArchiveEntry FindIncludeEntry(ZipArchive archive)
        {
            ZipArchiveEntry fallback = null;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string normalized = entry.FullName.Replace('\\', '/');
                string fileName = normalized.Substring(normalized.LastIndexOf('/') + 1);
                if (!string.Equals(fileName, IncludeDbfFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (normalized.IndexOf('/') < 0)
                {
                    return entry; // archive-root INCLUDE.DBF wins
                }

                if (fallback == null)
                {
                    fallback = entry;
                }
            }

            return fallback;
        }

        private static List<string> ReadIncludeNamesFromDbfBytes(byte[] bytes)
        {
            List<string> names = new List<string>();
            DbfTableFile table = DbfTableFile.Parse(bytes);
            if (table.FindField("NAME") == null)
            {
                return names;
            }

            foreach (DbfRecord record in table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = RecordFieldString(record, "NAME");
                if (name.Length > 0)
                {
                    names.Add(name);
                }
            }

            return names;
        }

        private RegistrySnapshot LoadRegistryOrNull()
        {
            try
            {
                return LoadRegistry(ResolveUserRootOrThrow());
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>DFS pre-order transitive resolution over installed Projects, visited-set deduped.</summary>
        private List<string> GetTransitiveIncludes(List<string> defaultIncludes, RegistrySnapshot registry)
        {
            List<string> result = new List<string>();
            HashSet<string> visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string include in defaultIncludes)
            {
                VisitTransitiveInclude(include, registry, visited, result);
            }

            return result;
        }

        private void VisitTransitiveInclude(
            string nameAsWritten,
            RegistrySnapshot registry,
            HashSet<string> visited,
            List<string> result)
        {
            string trimmed = (nameAsWritten ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                return;
            }

            string canonical = trimmed;
            RegistryRow row = null;
            bool registered = registry != null && registry.TryFind(trimmed, out row);
            if (registered)
            {
                canonical = row.Name;
            }

            if (!visited.Add(canonical))
            {
                return;
            }

            result.Add(canonical);
            if (!registered)
            {
                return;
            }

            string directory = ResolveRowDirectory(row, registry.UserRoot);
            if (directory == null || !Directory.Exists(directory))
            {
                return;
            }

            IncludeLoadResult includes = LoadIncludes(directory);
            foreach (IncludeRow include in includes.Rows)
            {
                VisitTransitiveInclude(include.Name, registry, visited, result);
            }
        }

        /// <summary>
        /// Spike B sample algorithm: primary <c>.ctt</c> = first <c>.ctt</c>
        /// file in the style's transitive DFS chain (project order, then
        /// filename); sample = preferred template first, then remaining
        /// live names in directory order, truncated to 5.
        /// </summary>
        private List<string> GetSampleTemplates(List<string> transitiveIncludes, RegistrySnapshot registry)
        {
            List<string> empty = new List<string>();
            if (registry == null)
            {
                return empty;
            }

            foreach (string projectName in transitiveIncludes)
            {
                RegistryRow row;
                if (!registry.TryFind(projectName, out row))
                {
                    continue;
                }

                string directory = ResolveRowDirectory(row, registry.UserRoot);
                if (directory == null || !Directory.Exists(directory))
                {
                    continue;
                }

                List<string> files;
                try
                {
                    files = Directory.GetFiles(directory, "*.ctt")
                        .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }
                catch
                {
                    continue;
                }

                foreach (string file in files)
                {
                    List<string> names = ReadCttTemplateNames(file);
                    if (names.Count == 0)
                    {
                        continue;
                    }

                    string preferred = SelectPreferredTemplate(names);
                    List<string> sample = new List<string>();
                    HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (preferred != null && seen.Add(preferred))
                    {
                        sample.Add(preferred);
                    }

                    foreach (string name in names)
                    {
                        if (sample.Count >= 5)
                        {
                            break;
                        }

                        if (seen.Add(name))
                        {
                            sample.Add(name);
                        }
                    }

                    return sample;
                }
            }

            return empty;
        }

        /// <summary>
        /// Offline <c>.ctt</c> directory parse (Spike B): 16-byte header
        /// with capacity <c>u32</c> at offset 12, then 42-byte records —
        /// live flag at byte 0, 32-byte CP1252 name at +2 read to first NUL.
        /// Only header + directory bytes are read; bodies are never touched.
        /// </summary>
        private static List<string> ReadCttTemplateNames(string path)
        {
            List<string> names = new List<string>();
            try
            {
                using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length < 16)
                    {
                        return names;
                    }

                    byte[] header = new byte[16];
                    if (ReadExactly(stream, header, 0, header.Length) < header.Length)
                    {
                        return names;
                    }

                    uint capacity = BitConverter.ToUInt32(header, 12);
                    long slotsBySize = (stream.Length - 16) / 42;
                    long slots = Math.Min((long)capacity, slotsBySize);
                    byte[] record = new byte[42];
                    for (long i = 0; i < slots; i++)
                    {
                        stream.Position = 16 + (i * 42);
                        if (ReadExactly(stream, record, 0, record.Length) < record.Length || record[0] != 1)
                        {
                            continue;
                        }

                        int length = 0;
                        while (length < 32 && record[2 + length] != 0)
                        {
                            length++;
                        }

                        if (length == 0)
                        {
                            continue;
                        }

                        string name = DbfTableFile.TextEncoding.GetString(record, 2, length).Trim();
                        if (name.Length > 0)
                        {
                            names.Add(name);
                        }
                    }
                }
            }
            catch
            {
                return new List<string>();
            }

            return names;
        }

        private static int ReadExactly(Stream stream, byte[] buffer, int offset, int count)
        {
            int read = 0;
            while (read < count)
            {
                int chunk = stream.Read(buffer, offset + read, count - read);
                if (chunk <= 0)
                {
                    break;
                }

                read += chunk;
            }

            return read;
        }

        /// <summary>Existing preferred-template rule: <c>blank@HD1080</c> exact → first <c>blank</c>/<c>blank@*</c> → first <c>*@HD1080</c> → first live.</summary>
        private static string SelectPreferredTemplate(IReadOnlyList<string> templates)
        {
            if (templates == null || templates.Count == 0)
            {
                return null;
            }

            foreach (string candidate in templates)
            {
                if (string.Equals(candidate, "blank@HD1080", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            foreach (string candidate in templates)
            {
                if (string.Equals(candidate, "blank", StringComparison.OrdinalIgnoreCase)
                    || candidate.StartsWith("blank@", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            foreach (string candidate in templates)
            {
                if (candidate.EndsWith("@HD1080", StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }

            return templates[0];
        }

        // ------------------------------------------------------------------
        // create_project
        // ------------------------------------------------------------------

        /// <summary>
        /// Clones a <b>Starter Project</b> into the fixed destination
        /// <c>&lt;UserRoot&gt;\&lt;project_name&gt;</c> (caller casing preserved; the
        /// caller cannot override the destination) and registers it in
        /// <c>MASTER.DBF</c> as a guarded write under the internal registry
        /// lock. Duplicate names/paths (case-insensitive, registry and
        /// on-disk) fail before anything is written where possible; any
        /// failure after this call created the destination deletes exactly
        /// that just-created directory. A pre-existing directory is never
        /// deleted.
        /// </summary>
        public ToolResult CreateProject(IReadOnlyDictionary<string, object> arguments)
        {
            RequireHost();
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateNewProjectName(projectName);
            string starterArgument = TopologyToolArguments.OptionalString(arguments, "starter_name");
            if (string.IsNullOrWhiteSpace(starterArgument))
            {
                starterArgument = null;
            }

            string starterStyleArgument = TopologyToolArguments.OptionalString(arguments, "starter_style");
            if (string.IsNullOrWhiteSpace(starterStyleArgument))
            {
                starterStyleArgument = null;
            }

            // ADR-0019: starter_name and starter_style are mutually
            // exclusive; passing both fails fast before any guard, lock,
            // or filesystem mutation.
            if (starterArgument != null && starterStyleArgument != null)
            {
                throw TopologyToolArguments.Validation(
                    "Pass either starter_name or starter_style, not both; no Project was created.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "starter_selection_conflict" },
                        { "starter_name", starterArgument },
                        { "starter_style", starterStyleArgument },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Arguments 'starter_name' and 'starter_style' are mutually exclusive; pass only one.", "starter_style"))
                        }
                    }));
            }

            List<string> additiveIncludes = null;
            object includesValue;
            if (arguments.TryGetValue("includes", out includesValue) && includesValue != null)
            {
                additiveIncludes = RequireStringArray(arguments, "includes");
            }

            // Guard order (mirrors the Topology write chain): System Project
            // block on the proposed name, then Studio Lockout, then Runtime
            // Lockout, all before any filesystem mutation. Registry-lock
            // interaction (ticket #19 decision): the Runtime check runs
            // BEFORE both the per-Project lock and the shared registry lock
            // are acquired, so a Runtime-running refusal never touches the
            // registry lock, the destination directory, or MASTER.DBF.
            ThrowIfSystemProject(projectName);
            ThrowIfStudioRunning(projectName);
            ThrowIfRuntimeRunning(projectName);

            string userRoot = ResolveUserRootOrThrow();
            RegistrySnapshot preCheck = LoadRegistry(userRoot);
            string destination = Path.Combine(userRoot, projectName);
            ValidateRegistryPathEncodable(preCheck, projectName, destination);
            ThrowIfDuplicate(preCheck, projectName, destination, checkOnDiskDirectory: true);

            string resolvedStarterStyle = null;
            if (starterStyleArgument != null)
            {
                starterArgument = ResolveStarterStyle(starterStyleArgument, out resolvedStarterStyle);
            }

            ResolvedStarter starter = ResolveStarter(starterArgument);

            string operationId = Guid.NewGuid().ToString("N");
            string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
            string canonicalDestination = CanonicalFullPath(destination);
            string stagingDirectory = Path.Combine(userRoot, ".citechmcp-create-" + Guid.NewGuid().ToString("N"));
            bool destinationCreated = false;
            List<string> backups = new List<string>();
            Dictionary<string, object> registeredRow = null;

            using (ProjectWriteLock projectLock = AcquireProjectLockOnlyOrThrow(projectName))
            {
                try
                {
                    CloneStarter(starter, stagingDirectory);
                    ValidateClonedStarter(stagingDirectory, starter);
                    StampClonedProjectCit(stagingDirectory, projectName, starter);

                    if (Directory.Exists(destination) || File.Exists(destination))
                    {
                        throw DuplicateException(projectName, destination, "duplicate_directory", null, null);
                    }

                    Directory.Move(stagingDirectory, destination);
                    destinationCreated = true;
                    stagingDirectory = null;

                    // ADR-0019 additive includes: wired after the clone
                    // lands (still under the per-Project lock, before
                    // registration) so any validation failure rolls back
                    // through the catch below - deleting the just-cloned
                    // directory with MASTER.DBF untouched.
                    if (additiveIncludes != null && additiveIncludes.Count > 0)
                    {
                        string includeBackup = WireAdditiveIncludes(
                            projectName, destination, additiveIncludes, preCheck, operationId, operationTimestamp);
                        if (includeBackup != null)
                        {
                            backups.Add(includeBackup);
                        }
                    }

                    using (ProjectWriteLock registryLock = AcquireRegistryLockOnlyOrThrow())
                    {
                        RegistrySnapshot current = LoadRegistry(userRoot);
                        // Re-check duplicates under the registry lock. The
                        // on-disk directory check is skipped here because the
                        // directory on disk is the one this call just created.
                        ThrowIfDuplicate(current, projectName, destination, checkOnDiskDirectory: false);

                        Dictionary<string, object> rowValues = BuildNewRegistryRowValues(current, projectName, destination);
                        string backup = BackupFile(RegistryLockKey, current.MasterFilePath, current.ActualMasterFileName, operationId, operationTimestamp);
                        backups.Add(backup);

                        byte[] raw = current.Table.CreateBlankRecordBytes();
                        foreach (KeyValuePair<string, object> entry in rowValues)
                        {
                            DbfFieldDefinition field = current.Table.FindField(entry.Key);
                            current.Table.ApplyFieldValue(raw, field, entry.Value);
                        }

                        current.Table.Records.Add(new DbfRecord(current.Table.Records.Count, false, raw, current.Table.DecodeRecord(raw)));
                        WriteTableAtomically(userRoot, current.ActualMasterFileName, current.MasterFilePath, current.Table);
                        DeleteStaleIndex(userRoot, current.ActualMasterFileName);
                        registeredRow = DescribeRegistryRow(current.LiveRows
                            .Concat(new[] { RegistryRow.FromValues(rowValues) })
                            .First(r => string.Equals(r.Name, projectName, StringComparison.OrdinalIgnoreCase)), true);
                    }
                }
                catch (Exception ex)
                {
                    if (destinationCreated)
                    {
                        DeleteCreatedDestination(canonicalDestination, userRoot);
                    }

                    ToolException toolException = ex as ToolException;
                    if (toolException != null)
                    {
                        throw;
                    }

                    throw new ToolException(
                        ToolErrorCode.InternalError,
                        "Project creation failed during clone/registration and was rolled back where this call had created the destination.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "reason", "create_failed" },
                            { "destination", destination },
                            { "rolled_back", destinationCreated },
                            { "exception_type", ex.GetType().Name },
                            { "exception_message", ex.Message }
                        });
                }
                finally
                {
                    DeleteStagingQuietly(stagingDirectory, userRoot);
                }
            }

            List<object> directIncludes = new List<object>();
            IncludeLoadResult clonedIncludes = LoadIncludes(destination);
            if (clonedIncludes.TablePresent && clonedIncludes.Table != null)
            {
                foreach (IncludeRow include in clonedIncludes.Rows)
                {
                    directIncludes.Add(include.Name);
                }
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "directory", destination },
                { "path", destination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "\\" },
                { "starter_name", starter.Name },
                { "starter_style", resolvedStarterStyle },
                { "starter_path", starter.FullPath },
                { "starter_kind", starter.Kind },
                { "operation_id", operationId },
                { "registry_file", preCheck.MasterFilePath },
                { "registry_row", registeredRow },
                { "includes", directIncludes },
                { "backups", backups.Cast<object>().ToList() }
            };
            return ToolResult.Success(data);
        }

        // ------------------------------------------------------------------
        // set_project_includes
        // ------------------------------------------------------------------

        /// <summary>
        /// Atomically sets the user Include list of one Project through
        /// the guarded-write pipeline. Every proposed target must be a
        /// registered Project whose directory exists; duplicates
        /// (case-insensitive), self-include and cycles in the proposed graph
        /// (targets' current Include lists) are rejected with
        /// <c>include_broken</c>. Canonical registered casing is stored.
        /// ADR-0019 adds optional <c>mode</c>: <c>replace</c> (default,
        /// V1/V2 behavior), <c>add</c> (append non-duplicates onto the
        /// existing rows), or <c>remove</c> (drop matching rows; a target
        /// that is not currently included fails <c>not_found</c>).
        /// </summary>
        public ToolResult SetProjectIncludes(IReadOnlyDictionary<string, object> arguments)
        {
            RequireHost();
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            List<string> proposedRaw = RequireStringArray(arguments, "includes");

            string modeArgument = TopologyToolArguments.OptionalString(arguments, "mode");
            string mode = string.IsNullOrWhiteSpace(modeArgument)
                ? "replace"
                : modeArgument.Trim().ToLowerInvariant();
            if (mode != "replace" && mode != "add" && mode != "remove")
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'mode' must be 'replace', 'add', or 'remove'.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "invalid_mode" },
                        { "mode", modeArgument },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'mode' must be 'replace', 'add', or 'remove'.", "mode"))
                        }
                    }));
            }

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string userRoot = ResolveUserRootOrThrow();
                RegistrySnapshot registry = LoadRegistry(userRoot);
                RegistryRow row;
                if (!registry.TryFind(projectName, out row))
                {
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "Project '" + projectName + "' is not registered in MASTER.DBF.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "reason", "not_registered" }
                        });
                }

                string canonicalProjectName = row.Name;
                string projectDirectory = ResolveRowDirectory(row, userRoot);
                if (projectDirectory == null || !Directory.Exists(projectDirectory))
                {
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "Project '" + canonicalProjectName + "' is registered but its directory does not exist.",
                        new Dictionary<string, object>
                        {
                            { "project_name", canonicalProjectName },
                            { "reason", "directory_missing" },
                            { "path", projectDirectory }
                        });
                }

                // --- Proposal validation (fail before any write) ----------
                List<object> shapeIssues = new List<object>();
                List<string> proposedTrimmed = new List<string>();
                foreach (string raw in proposedRaw)
                {
                    string trimmed = (raw ?? string.Empty).Trim();
                    if (trimmed.Length == 0)
                    {
                        shapeIssues.Add(TopologyToolArguments.Issue("Include names must not be empty.", "includes"));
                    }
                    else
                    {
                        proposedTrimmed.Add(trimmed);
                    }
                }

                if (shapeIssues.Count > 0)
                {
                    throw TopologyToolArguments.Validation(
                        "Argument 'includes' contains empty name(s).",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", canonicalProjectName },
                            { "includes", proposedRaw.Cast<object>().ToList() },
                            { "issues", shapeIssues }
                        }));
                }

                List<string> duplicateNames = FindCaseInsensitiveDuplicates(proposedTrimmed);
                if (duplicateNames.Count > 0)
                {
                    List<object> duplicates = duplicateNames.Select(n => (object)new Dictionary<string, object>
                    {
                        { "name", n },
                        { "count", proposedTrimmed.Count(x => string.Equals(x, n, StringComparison.OrdinalIgnoreCase)) }
                    }).ToList();
                    throw IncludeBrokenException(
                        canonicalProjectName,
                        "duplicate_include",
                        "The proposed Include list contains duplicate Project name(s) (case-insensitive).",
                        new Dictionary<string, object>
                        {
                            { "duplicates", duplicates },
                            { "includes", proposedTrimmed.Cast<object>().ToList() },
                            {
                                "issues", duplicates.Select(d => TopologyToolArguments.Issue(
                                    "Duplicate Include '" + ((Dictionary<string, object>)d)["name"] + "'.", "includes")).ToList()
                            }
                        });
                }

                // --- Existing INCLUDE.DBF (add/remove compute from it) ----
                IncludeLoadResult existing = LoadIncludes(projectDirectory);
                if (!existing.TablePresent)
                {
                    throw IncludeBrokenException(
                        canonicalProjectName,
                        "include_table_missing",
                        "Project '" + canonicalProjectName + "' has no INCLUDE.DBF table to replace; refusing to synthesize one.",
                        new Dictionary<string, object>
                        {
                            { "dbf_file", IncludeDbfFileName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("INCLUDE.DBF was not found in the Project directory.", "includes")) }
                        });
                }

                if (existing.Table == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table 'INCLUDE.DBF' is not a readable dBASE III file: " + existing.ParseError,
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", canonicalProjectName },
                            { "dbf_file", existing.ActualFileName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(existing.ParseError)) }
                        }));
                }

                List<string> existingCanonical = new List<string>();
                foreach (IncludeRow existingRow in existing.Rows)
                {
                    RegistryRow existingTarget;
                    existingCanonical.Add(registry.TryFind(existingRow.Name, out existingTarget) ? existingTarget.Name : existingRow.Name);
                }

                if (mode != "remove" && proposedTrimmed.Any(n => string.Equals(n, canonicalProjectName, StringComparison.OrdinalIgnoreCase)))
                {
                    List<string> cyclePath = new List<string> { canonicalProjectName, canonicalProjectName };
                    throw IncludeBrokenException(
                        canonicalProjectName,
                        "self_include",
                        "Project '" + canonicalProjectName + "' cannot include itself.",
                        new Dictionary<string, object>
                        {
                            { "cycle_path", cyclePath.Cast<object>().ToList() },
                            { "includes", proposedTrimmed.Cast<object>().ToList() },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Self-include is not allowed.", "includes")) }
                        });
                }

                List<string> canonicalIncludes;
                if (mode == "remove")
                {
                    // ADR-0019 remove: matching is purely against the
                    // current INCLUDE.DBF rows (case-insensitive); a
                    // requested target that is not currently included
                    // fails not_found (strict batch convention).
                    List<object> notPresentTargets = new List<object>();
                    foreach (string name in proposedTrimmed)
                    {
                        if (!existing.Rows.Any(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)))
                        {
                            notPresentTargets.Add(new Dictionary<string, object>
                            {
                                { "name", name },
                                { "reason", "not_present" }
                            });
                        }
                    }

                    if (notPresentTargets.Count > 0)
                    {
                        throw new ToolException(
                            ToolErrorCode.NotFound,
                            "Every requested Include to remove must currently be included in Project '" + canonicalProjectName + "'.",
                            new Dictionary<string, object>
                            {
                                { "project_name", canonicalProjectName },
                                { "reason", "include_not_present" },
                                { "mode", mode },
                                { "includes", proposedTrimmed.Cast<object>().ToList() },
                                { "missing_targets", notPresentTargets },
                                {
                                    "issues", notPresentTargets.Select(m => TopologyToolArguments.Issue(
                                        "Include target '" + ((Dictionary<string, object>)m)["name"] + "' is not currently included.", "includes")).ToList()
                                }
                            });
                    }

                    HashSet<string> removeSet = new HashSet<string>(proposedTrimmed, StringComparer.OrdinalIgnoreCase);
                    canonicalIncludes = existingCanonical
                        .Where(n => !removeSet.Contains(n))
                        .ToList();
                }
                else
                {
                    List<object> missingTargets = new List<object>();
                    List<string> canonicalProposed = new List<string>();
                    foreach (string name in proposedTrimmed)
                    {
                        RegistryRow targetRow;
                        if (!registry.TryFind(name, out targetRow))
                        {
                            missingTargets.Add(new Dictionary<string, object>
                            {
                                { "name", name },
                                { "reason", "not_registered" }
                            });
                        }
                        else if (!DirectoryExists(targetRow, userRoot))
                        {
                            missingTargets.Add(new Dictionary<string, object>
                            {
                                { "name", targetRow.Name },
                                { "reason", "directory_missing" }
                            });
                        }
                        else
                        {
                            canonicalProposed.Add(targetRow.Name);
                        }
                    }

                    if (missingTargets.Count > 0)
                    {
                        throw IncludeBrokenException(
                            canonicalProjectName,
                            "missing_target",
                            "Every proposed Include must be a registered Project whose directory exists.",
                            new Dictionary<string, object>
                            {
                                { "missing_targets", missingTargets },
                                { "includes", proposedTrimmed.Cast<object>().ToList() },
                                {
                                    "issues", missingTargets.Select(m => TopologyToolArguments.Issue(
                                        "Include target '" + ((Dictionary<string, object>)m)["name"] + "' is missing (" + ((Dictionary<string, object>)m)["reason"] + ").", "includes")).ToList()
                                }
                            });
                    }

                    if (mode == "add")
                    {
                        // ADR-0019 add: existing rows keep their stored
                        // order; caller targets already present are
                        // idempotent (skipped), new ones append in
                        // caller order.
                        canonicalIncludes = new List<string>(existingCanonical);
                        foreach (string canonicalName in canonicalProposed)
                        {
                            if (!canonicalIncludes.Any(n => string.Equals(n, canonicalName, StringComparison.OrdinalIgnoreCase)))
                            {
                                canonicalIncludes.Add(canonicalName);
                            }
                        }
                    }
                    else
                    {
                        canonicalIncludes = canonicalProposed;
                    }
                }

                if (mode != "remove")
                {
                    Dictionary<string, List<string>> graph = BuildProposedGraph(canonicalProjectName, canonicalIncludes, registry);
                    List<string> cycle = FindCycle(canonicalProjectName, graph);
                    if (cycle != null)
                    {
                        throw IncludeBrokenException(
                            canonicalProjectName,
                            "circular_include",
                            "The proposed Include list would create a circular Include chain.",
                            new Dictionary<string, object>
                            {
                                { "cycle_path", cycle.Cast<object>().ToList() },
                                { "includes", canonicalIncludes.Cast<object>().ToList() },
                                { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Circular Include chain: " + string.Join(" -> ", cycle) + ".", "includes")) }
                            });
                    }
                }

                // --- Guarded write of INCLUDE.DBF rows --------------------
                if (!existing.TablePresent)
                {
                    throw IncludeBrokenException(
                        canonicalProjectName,
                        "include_table_missing",
                        "Project '" + canonicalProjectName + "' has no INCLUDE.DBF table to replace; refusing to synthesize one.",
                        new Dictionary<string, object>
                        {
                            { "dbf_file", IncludeDbfFileName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("INCLUDE.DBF was not found in the Project directory.", "includes")) }
                        });
                }

                if (existing.Table == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table 'INCLUDE.DBF' is not a readable dBASE III file: " + existing.ParseError,
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", canonicalProjectName },
                            { "dbf_file", existing.ActualFileName },
                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(existing.ParseError)) }
                        }));
                }

                DbfTableFile table = existing.Table;
                DbfFieldDefinition nameField = table.FindField("NAME");
                DbfFieldDefinition commentField = table.FindField("COMMENT");
                if (nameField == null || commentField == null)
                {
                    throw TopologyToolArguments.Validation(
                        "Table 'INCLUDE.DBF' does not have the expected NAME/COMMENT schema.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", canonicalProjectName },
                            { "dbf_file", existing.ActualFileName },
                            {
                                "issues", TopologyToolArguments.Issues(
                                    TopologyToolArguments.Issue("INCLUDE.DBF must contain NAME and COMMENT fields.", "dbf_file"))
                            }
                        }));
                }

                Dictionary<string, string> previousComments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (IncludeRow oldRow in existing.Rows)
                {
                    if (!previousComments.ContainsKey(oldRow.Name))
                    {
                        previousComments[oldRow.Name] = oldRow.Comment;
                    }
                }

                List<object> overflowIssues = new List<object>();
                List<object> validationIssues = new List<object>();
                List<DbfRecord> newRecords = new List<DbfRecord>();
                int newIndex = 0;
                foreach (string canonicalName in canonicalIncludes)
                {
                    string comment;
                    if (!previousComments.TryGetValue(canonicalName, out comment))
                    {
                        comment = string.Empty;
                    }

                    byte[] raw = table.CreateBlankRecordBytes();
                    ValidateIncludeField(table, raw, nameField, canonicalName, overflowIssues, validationIssues);
                    ValidateIncludeField(table, raw, commentField, comment, overflowIssues, validationIssues);
                    newRecords.Add(new DbfRecord(newIndex, false, raw, table.DecodeRecord(raw)));
                    newIndex++;
                }

                if (overflowIssues.Count > 0)
                {
                    throw new ToolException(
                        ToolErrorCode.FieldOverflow,
                        "One or more Include values exceed their DBF width in system ANSI encoding; no values were written.",
                        new Dictionary<string, object>
                        {
                            { "project_name", canonicalProjectName },
                            { "dbf_file", existing.ActualFileName },
                            { "issues", overflowIssues }
                        });
                }

                if (validationIssues.Count > 0)
                {
                    throw TopologyToolArguments.Validation(
                        "The proposed Include list failed validation; no values were written.",
                        TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                        {
                            { "project_name", canonicalProjectName },
                            { "dbf_file", existing.ActualFileName },
                            { "issues", validationIssues }
                        }));
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                string backup = BackupFile(canonicalProjectName, existing.FilePath, existing.ActualFileName, operationId, operationTimestamp);

                table.Records.Clear();
                table.Records.AddRange(newRecords);
                WriteTableAtomically(projectDirectory, existing.ActualFileName, existing.FilePath, table);
                DeleteStaleIndex(projectDirectory, existing.ActualFileName);

                ChainResult chain = WalkIncludeChain(canonicalProjectName, LoadRegistry(userRoot));
                List<string> warnings = new List<string>();
                if (chain.HasBrokenLinks)
                {
                    warnings.Add("include_chain_broken: the resulting Include chain still contains broken links below the direct Includes.");
                }

                if (chain.HasCircularLinks)
                {
                    warnings.Add("include_chain_circular: the resulting Include chain contains a circular reference.");
                }

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", canonicalProjectName },
                    { "mode", mode },
                    { "operation_id", operationId },
                    { "includes", canonicalIncludes.Cast<object>().ToList() },
                    { "dbf_file", existing.ActualFileName },
                    { "backups", new List<object> { backup } },
                    { "include_chain", chain.Entries.Select(e => (object)e.ToDictionary()).ToList() },
                    { "chain_health", chain.Health },
                    { "has_broken_links", chain.HasBrokenLinks },
                    { "has_circular_links", chain.HasCircularLinks }
                };
                return ToolResult.Success(data, warnings);
            }
        }

        /// <summary>
        /// Appends caller <c>includes</c> onto a just-cloned project's
        /// built-in <c>INCLUDE.DBF</c> rows (ADR-0019): case-insensitive
        /// deduplication (against the built-ins and within the input),
        /// order preserved, validated through the same
        /// registry/directory/self-include/cycle rules and guarded write
        /// (Snapshot Backup, atomic swap, stale-index removal +
        /// <c>VendorReIndexRunner</c> via <see cref="DeleteStaleIndex"/>)
        /// as <c>set_project_includes</c>. Runs before registration, so a
        /// failure here deletes the just-cloned directory with
        /// <c>MASTER.DBF</c> untouched. Returns the INCLUDE.DBF backup path.
        /// </summary>
        private string WireAdditiveIncludes(
            string projectName,
            string destination,
            List<string> additiveRaw,
            RegistrySnapshot registry,
            string operationId,
            string operationTimestamp)
        {
            List<object> shapeIssues = new List<object>();
            List<string> additiveDeduped = new List<string>();
            HashSet<string> seenAdditive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string raw in additiveRaw)
            {
                string trimmed = (raw ?? string.Empty).Trim();
                if (trimmed.Length == 0)
                {
                    shapeIssues.Add(TopologyToolArguments.Issue("Include names must not be empty.", "includes"));
                }
                else if (seenAdditive.Add(trimmed))
                {
                    additiveDeduped.Add(trimmed);
                }
            }

            if (shapeIssues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'includes' contains empty name(s).",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "includes", additiveRaw.Cast<object>().ToList() },
                        { "issues", shapeIssues }
                    }));
            }

            if (additiveDeduped.Any(n => string.Equals(n, projectName, StringComparison.OrdinalIgnoreCase)))
            {
                throw IncludeBrokenException(
                    projectName,
                    "self_include",
                    "Project '" + projectName + "' cannot include itself.",
                    new Dictionary<string, object>
                    {
                        { "cycle_path", new List<object> { projectName, projectName } },
                        { "includes", additiveDeduped.Cast<object>().ToList() },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Self-include is not allowed.", "includes")) }
                    });
            }

            List<object> missingTargets = new List<object>();
            List<string> canonicalAdditive = new List<string>();
            foreach (string name in additiveDeduped)
            {
                RegistryRow targetRow;
                if (!registry.TryFind(name, out targetRow))
                {
                    missingTargets.Add(new Dictionary<string, object>
                    {
                        { "name", name },
                        { "reason", "not_registered" }
                    });
                }
                else if (!DirectoryExists(targetRow, registry.UserRoot))
                {
                    missingTargets.Add(new Dictionary<string, object>
                    {
                        { "name", targetRow.Name },
                        { "reason", "directory_missing" }
                    });
                }
                else
                {
                    canonicalAdditive.Add(targetRow.Name);
                }
            }

            if (missingTargets.Count > 0)
            {
                throw IncludeBrokenException(
                    projectName,
                    "missing_target",
                    "Every proposed Include must be a registered Project whose directory exists.",
                    new Dictionary<string, object>
                    {
                        { "missing_targets", missingTargets },
                        { "includes", additiveDeduped.Cast<object>().ToList() },
                        {
                            "issues", missingTargets.Select(m => TopologyToolArguments.Issue(
                                "Include target '" + ((Dictionary<string, object>)m)["name"] + "' is missing (" + ((Dictionary<string, object>)m)["reason"] + ").", "includes")).ToList()
                        }
                    });
            }

            IncludeLoadResult existing = LoadIncludes(destination);
            if (!existing.TablePresent || existing.Table == null)
            {
                throw IncludeBrokenException(
                    projectName,
                    "include_table_missing",
                    "The cloned Project has no readable INCLUDE.DBF to append Includes to.",
                    new Dictionary<string, object>
                    {
                        { "dbf_file", IncludeDbfFileName },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("INCLUDE.DBF was not found or unreadable in the cloned Project directory.", "includes")) }
                    });
            }

            DbfTableFile table = existing.Table;
            DbfFieldDefinition nameField = table.FindField("NAME");
            DbfFieldDefinition commentField = table.FindField("COMMENT");
            if (nameField == null || commentField == null)
            {
                throw TopologyToolArguments.Validation(
                    "Table 'INCLUDE.DBF' does not have the expected NAME/COMMENT schema.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "dbf_file", existing.ActualFileName },
                        {
                            "issues", TopologyToolArguments.Issues(
                                TopologyToolArguments.Issue("INCLUDE.DBF must contain NAME and COMMENT fields.", "dbf_file"))
                        }
                    }));
            }

            Dictionary<string, string> previousComments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            List<string> finalIncludes = new List<string>();
            HashSet<string> finalSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (IncludeRow oldRow in existing.Rows)
            {
                if (!previousComments.ContainsKey(oldRow.Name))
                {
                    previousComments[oldRow.Name] = oldRow.Comment;
                }

                if (finalSeen.Add(oldRow.Name))
                {
                    finalIncludes.Add(oldRow.Name);
                }
            }

            foreach (string canonicalName in canonicalAdditive)
            {
                if (finalSeen.Add(canonicalName))
                {
                    finalIncludes.Add(canonicalName);
                }
            }

            Dictionary<string, List<string>> graph = BuildProposedGraph(projectName, finalIncludes, registry);
            List<string> cycle = FindCycle(projectName, graph);
            if (cycle != null)
            {
                throw IncludeBrokenException(
                    projectName,
                    "circular_include",
                    "The proposed Include list would create a circular Include chain.",
                    new Dictionary<string, object>
                    {
                        { "cycle_path", cycle.Cast<object>().ToList() },
                        { "includes", finalIncludes.Cast<object>().ToList() },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Circular Include chain: " + string.Join(" -> ", cycle) + ".", "includes")) }
                    });
            }

            List<object> overflowIssues = new List<object>();
            List<object> validationIssues = new List<object>();
            List<DbfRecord> newRecords = new List<DbfRecord>();
            int newIndex = 0;
            foreach (string finalName in finalIncludes)
            {
                string comment;
                if (!previousComments.TryGetValue(finalName, out comment))
                {
                    comment = string.Empty;
                }

                byte[] raw = table.CreateBlankRecordBytes();
                ValidateIncludeField(table, raw, nameField, finalName, overflowIssues, validationIssues);
                ValidateIncludeField(table, raw, commentField, comment, overflowIssues, validationIssues);
                newRecords.Add(new DbfRecord(newIndex, false, raw, table.DecodeRecord(raw)));
                newIndex++;
            }

            if (overflowIssues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.FieldOverflow,
                    "One or more Include values exceed their DBF width in system ANSI encoding; no values were written.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "dbf_file", existing.ActualFileName },
                        { "issues", overflowIssues }
                    });
            }

            if (validationIssues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "The proposed Include list failed validation; no values were written.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "dbf_file", existing.ActualFileName },
                        { "issues", validationIssues }
                    }));
            }

            string backup = BackupFile(projectName, existing.FilePath, existing.ActualFileName, operationId, operationTimestamp);
            table.Records.Clear();
            table.Records.AddRange(newRecords);
            WriteTableAtomically(destination, existing.ActualFileName, existing.FilePath, table);
            DeleteStaleIndex(destination, existing.ActualFileName);
            return backup;
        }

        // ------------------------------------------------------------------
        // Registry loading / description
        // ------------------------------------------------------------------

        private sealed class RegistryRow
        {
            public string Name { get; set; }

            public string Title { get; set; }

            public string Path { get; set; }

            public string MajorVer { get; set; }

            public string MinorVer { get; set; }

            public string Date { get; set; }

            public string Time { get; set; }

            public string Privilege { get; set; }

            public string Status { get; set; }

            public bool IsDeleted { get; set; }

            public bool IsSystemProject
            {
                get { return SystemProjectClassifier.IsSystemProject(Name); }
            }

            public static RegistryRow FromValues(Dictionary<string, object> values)
            {
                return new RegistryRow
                {
                    Name = ValueString(values, "NAME"),
                    Title = ValueString(values, "TITLE"),
                    Path = ValueString(values, "PATH"),
                    MajorVer = ValueString(values, "MAJOR_VER"),
                    MinorVer = ValueString(values, "MINOR_VER"),
                    Date = ValueString(values, "DATE"),
                    Time = ValueString(values, "TIME"),
                    Privilege = ValueString(values, "PRIVILEGE"),
                    Status = ValueString(values, "STATUS"),
                    IsDeleted = false
                };
            }

            private static string ValueString(Dictionary<string, object> values, string field)
            {
                object value;
                return values != null && values.TryGetValue(field, out value)
                    ? TopologyToolArguments.Stringify(value).Trim()
                    : string.Empty;
            }
        }

        private sealed class RegistrySnapshot
        {
            public string UserRoot { get; set; }

            public string MasterFilePath { get; set; }

            public string ActualMasterFileName { get; set; }

            public DbfTableFile Table { get; set; }

            public List<RegistryRow> AllRows { get; set; }

            public List<RegistryRow> LiveRows
            {
                get { return AllRows.Where(r => !r.IsDeleted).ToList(); }
            }

            public int TotalRows
            {
                get { return AllRows.Count; }
            }

            public int DeletedRows
            {
                get { return AllRows.Count(r => r.IsDeleted); }
            }

            public bool TryFind(string projectName, out RegistryRow row)
            {
                row = null;
                if (string.IsNullOrWhiteSpace(projectName))
                {
                    return false;
                }

                foreach (RegistryRow candidate in LiveRows)
                {
                    if (string.Equals(candidate.Name, projectName.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        row = candidate;
                        return true;
                    }
                }

                return false;
            }
        }

        private RegistrySnapshot LoadRegistry(string userRoot)
        {
            string masterPath = FindFileCaseInsensitive(userRoot, MasterDbfFileName);
            if (masterPath == null)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project registry MASTER.DBF was not found under the resolved User root.",
                    new Dictionary<string, object>
                    {
                        { "user_root", userRoot },
                        { "dbf_file", MasterDbfFileName },
                        { "reason", "master_dbf_not_found" }
                    });
            }

            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(masterPath);
            }
            catch (DbfFormatException ex)
            {
                throw TopologyToolArguments.Validation(
                    "Project registry MASTER.DBF is not a readable dBASE III file: " + ex.Message,
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "dbf_file", Path.GetFileName(masterPath) },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(ex.Message)) }
                    }));
            }

            if (table.FindField("NAME") == null || table.FindField("PATH") == null)
            {
                throw TopologyToolArguments.Validation(
                    "Project registry MASTER.DBF does not have the expected NAME/PATH schema.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "dbf_file", Path.GetFileName(masterPath) },
                        { "reason", "master_schema_unexpected" },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("MASTER.DBF must contain NAME and PATH fields.", "dbf_file")) }
                    }));
            }

            List<RegistryRow> rows = new List<RegistryRow>();
            foreach (DbfRecord record in table.Records)
            {
                rows.Add(new RegistryRow
                {
                    Name = RecordFieldString(record, "NAME"),
                    Title = RecordFieldString(record, "TITLE"),
                    Path = RecordFieldString(record, "PATH"),
                    MajorVer = RecordFieldString(record, "MAJOR_VER"),
                    MinorVer = RecordFieldString(record, "MINOR_VER"),
                    Date = RecordFieldString(record, "DATE"),
                    Time = RecordFieldString(record, "TIME"),
                    Privilege = RecordFieldString(record, "PRIVILEGE"),
                    Status = RecordFieldString(record, "STATUS"),
                    IsDeleted = record.IsDeleted
                });
            }

            return new RegistrySnapshot
            {
                UserRoot = userRoot,
                MasterFilePath = masterPath,
                ActualMasterFileName = Path.GetFileName(masterPath),
                Table = table,
                AllRows = rows
            };
        }

        private Dictionary<string, object> DescribeRegistryRow(RegistryRow row, bool existsOnDisk)
        {
            SystemProjectClassification hitKind = SystemProjectClassifier.Classify(row.Name);
            string classifierHit;
            string classifierReason;
            switch (hitKind)
            {
                case SystemProjectClassification.ShippedName:
                    classifierHit = "shipped_name";
                    classifierReason = "Name is in the frozen shipped System Project set (case-insensitive).";
                    break;
                case SystemProjectClassification.IncludeSuffix:
                    classifierHit = "include_suffix";
                    classifierReason = "Name ends with _Include (fail-closed suffix rule).";
                    break;
                default:
                    classifierHit = null;
                    classifierReason = "Not classified as a System Project.";
                    break;
            }

            bool isSystem = hitKind != SystemProjectClassification.UserProject;
            return new Dictionary<string, object>
            {
                { "name", row.Name },
                { "title", row.Title },
                { "path", row.Path },
                { "major_ver", row.MajorVer },
                { "minor_ver", row.MinorVer },
                { "date", row.Date },
                { "time", row.Time },
                { "privilege", row.Privilege },
                { "status", row.Status },
                { "exists_on_disk", existsOnDisk },
                { "is_system_project", isSystem },
                { "read_only", isSystem },
                { "classifier_hit", classifierHit },
                { "classifier_reason", classifierReason }
            };
        }

        private string ResolveRowDirectory(RegistryRow row, string userRoot)
        {
            string path = (row.Path ?? string.Empty).Trim();
            if (path.Length > 0)
            {
                return TrimTrailingSeparators(path);
            }

            return Path.Combine(userRoot, row.Name);
        }

        private bool DirectoryExists(RegistryRow row, string userRoot)
        {
            string directory = ResolveRowDirectory(row, userRoot);
            return directory != null && Directory.Exists(directory);
        }

        // ------------------------------------------------------------------
        // Include loading and chain walk
        // ------------------------------------------------------------------

        private sealed class IncludeRow
        {
            public string Name { get; set; }

            public string Comment { get; set; }
        }

        private sealed class IncludeLoadResult
        {
            public bool TablePresent { get; set; }

            public string FilePath { get; set; }

            public string ActualFileName { get; set; }

            public DbfTableFile Table { get; set; }

            public string ParseError { get; set; }

            public List<IncludeRow> Rows { get; set; }
        }

        private IncludeLoadResult LoadIncludes(string projectDirectory)
        {
            IncludeLoadResult result = new IncludeLoadResult { Rows = new List<IncludeRow>() };
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return result;
            }

            string filePath = FindFileCaseInsensitive(projectDirectory, IncludeDbfFileName);
            if (filePath == null)
            {
                return result;
            }

            result.TablePresent = true;
            result.FilePath = filePath;
            result.ActualFileName = Path.GetFileName(filePath);
            try
            {
                result.Table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                result.ParseError = ex.Message;
                return result;
            }

            if (result.Table.FindField("NAME") == null)
            {
                result.ParseError = "INCLUDE.DBF does not contain a NAME field.";
                result.Table = null;
                return result;
            }

            foreach (DbfRecord record in result.Table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = RecordFieldString(record, "NAME");
                if (name.Length == 0)
                {
                    continue;
                }

                result.Rows.Add(new IncludeRow { Name = name, Comment = RecordFieldString(record, "COMMENT") });
            }

            return result;
        }

        private sealed class ChainEntry
        {
            public string Project { get; set; }

            public string Parent { get; set; }

            public int Depth { get; set; }

            public int Order { get; set; }

            public string Status { get; set; }

            public bool Registered { get; set; }

            public string Directory { get; set; }

            public bool DirectoryExists { get; set; }

            public string Reason { get; set; }

            public bool DuplicateInChain { get; set; }

            public List<string> CyclePath { get; set; }

            public Dictionary<string, object> ToDictionary()
            {
                return new Dictionary<string, object>
                {
                    { "project", Project },
                    { "parent", Parent },
                    { "depth", Depth },
                    { "order", Order },
                    { "status", Status },
                    { "registered", Registered },
                    { "directory", Directory },
                    { "directory_exists", DirectoryExists },
                    { "reason", Reason },
                    { "duplicate_in_chain", DuplicateInChain },
                    { "cycle_path", (CyclePath ?? new List<string>()).Cast<object>().ToList() }
                };
            }
        }

        private sealed class ChainResult
        {
            public List<ChainEntry> Entries { get; set; }

            public bool HasBrokenLinks
            {
                get { return Entries.Any(e => e.Status == "missing_target" || e.Status == "missing_include_table"); }
            }

            public bool HasCircularLinks
            {
                get { return Entries.Any(e => e.Status == "circular"); }
            }

            public string Health
            {
                get
                {
                    if (HasCircularLinks)
                    {
                        return "circular";
                    }

                    return HasBrokenLinks ? "broken" : "ok";
                }
            }
        }

        private ChainResult WalkIncludeChain(string rootProjectName, RegistrySnapshot registry)
        {
            ChainState state = new ChainState
            {
                Registry = registry,
                Entries = new List<ChainEntry>(),
                Visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                StackKeys = new List<string>(),
                StackDisplay = new List<string>()
            };
            EnterChainNode(state, rootProjectName, null, 0, isRoot: true);
            return new ChainResult { Entries = state.Entries };
        }

        private sealed class ChainState
        {
            public RegistrySnapshot Registry { get; set; }

            public List<ChainEntry> Entries { get; set; }

            public HashSet<string> Visited { get; set; }

            public List<string> StackKeys { get; set; }

            public List<string> StackDisplay { get; set; }
        }

        private void EnterChainNode(ChainState state, string nameAsWritten, string parent, int depth, bool isRoot)
        {
            string trimmed = (nameAsWritten ?? string.Empty).Trim();
            RegistryRow row;
            bool registered = state.Registry.TryFind(trimmed, out row);
            string canonical = registered ? row.Name : trimmed;
            string directory = null;
            bool directoryExists = false;
            if (registered)
            {
                directory = ResolveRowDirectory(row, state.Registry.UserRoot);
                directoryExists = directory != null && Directory.Exists(directory);
            }
            else
            {
                string candidate = Path.Combine(state.Registry.UserRoot, trimmed);
                directory = Directory.Exists(candidate) ? candidate : null;
                directoryExists = directory != null;
            }

            ChainEntry entry = new ChainEntry
            {
                Project = canonical,
                Parent = parent,
                Depth = depth,
                Order = state.Entries.Count,
                Registered = registered,
                Directory = directory,
                DirectoryExists = directoryExists,
                CyclePath = new List<string>()
            };

            if (!isRoot && state.StackKeys.Contains(canonical, StringComparer.OrdinalIgnoreCase))
            {
                int start = state.StackKeys.FindIndex(k => string.Equals(k, canonical, StringComparison.OrdinalIgnoreCase));
                List<string> cyclePath = new List<string>();
                for (int i = start; i < state.StackDisplay.Count; i++)
                {
                    cyclePath.Add(state.StackDisplay[i]);
                }

                cyclePath.Add(canonical);
                entry.Status = "circular";
                entry.Reason = "circular_include";
                entry.CyclePath = cyclePath;
                state.Entries.Add(entry);
                return;
            }

            entry.DuplicateInChain = !isRoot && state.Visited.Contains(canonical);
            IncludeLoadResult includes = null;
            if (!registered)
            {
                entry.Status = "missing_target";
                entry.Reason = "not_registered";
            }
            else if (!directoryExists)
            {
                entry.Status = "missing_target";
                entry.Reason = string.IsNullOrWhiteSpace(row.Path) ? "path_blank_or_unresolvable" : "directory_missing";
            }
            else
            {
                includes = LoadIncludes(directory);
                if (!includes.TablePresent)
                {
                    entry.Status = "missing_include_table";
                    entry.Reason = "include_table_missing";
                }
                else if (includes.Table == null)
                {
                    entry.Status = "missing_include_table";
                    entry.Reason = "include_table_unreadable";
                }
                else
                {
                    entry.Status = "ok";
                    entry.Reason = null;
                }
            }

            state.Entries.Add(entry);
            if (entry.DuplicateInChain)
            {
                // Diamond re-visit: already expanded once; list the entry
                // without recursing again (not a cycle).
                return;
            }

            if (includes == null || includes.Table == null)
            {
                state.Visited.Add(canonical);
                return;
            }

            state.Visited.Add(canonical);
            state.StackKeys.Add(canonical);
            state.StackDisplay.Add(canonical);
            foreach (IncludeRow include in includes.Rows)
            {
                EnterChainNode(state, include.Name, canonical, depth + 1, isRoot: false);
            }

            state.StackKeys.RemoveAt(state.StackKeys.Count - 1);
            state.StackDisplay.RemoveAt(state.StackDisplay.Count - 1);
        }

        private Dictionary<string, List<string>> BuildProposedGraph(
            string rootCanonicalName,
            List<string> canonicalProposedIncludes,
            RegistrySnapshot registry)
        {
            Dictionary<string, List<string>> graph = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            graph[rootCanonicalName] = new List<string>(canonicalProposedIncludes);
            foreach (RegistryRow row in registry.LiveRows)
            {
                if (string.Equals(row.Name, rootCanonicalName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (graph.ContainsKey(row.Name))
                {
                    continue;
                }

                List<string> edges = new List<string>();
                string directory = ResolveRowDirectory(row, registry.UserRoot);
                if (directory != null && Directory.Exists(directory))
                {
                    IncludeLoadResult includes = LoadIncludes(directory);
                    if (includes.TablePresent && includes.Table != null)
                    {
                        foreach (IncludeRow include in includes.Rows)
                        {
                            RegistryRow target;
                            edges.Add(registry.TryFind(include.Name, out target) ? target.Name : include.Name);
                        }
                    }
                }

                graph[row.Name] = edges;
            }

            return graph;
        }

        private static List<string> FindCycle(string rootCanonicalName, Dictionary<string, List<string>> graph)
        {
            Dictionary<string, int> states = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            List<string> stack = new List<string>();
            return VisitForCycle(rootCanonicalName, graph, states, stack);
        }

        private static List<string> VisitForCycle(
            string node,
            Dictionary<string, List<string>> graph,
            Dictionary<string, int> states,
            List<string> stack)
        {
            states[node] = 1;
            stack.Add(node);
            List<string> edges;
            if (graph.TryGetValue(node, out edges))
            {
                foreach (string edge in edges)
                {
                    int edgeState;
                    states.TryGetValue(edge, out edgeState);
                    if (edgeState == 1)
                    {
                        int start = stack.FindIndex(s => string.Equals(s, edge, StringComparison.OrdinalIgnoreCase));
                        List<string> cycle = new List<string>();
                        for (int i = start; i < stack.Count; i++)
                        {
                            cycle.Add(stack[i]);
                        }

                        cycle.Add(edge);
                        return cycle;
                    }

                    if (edgeState == 0)
                    {
                        List<string> found = VisitForCycle(edge, graph, states, stack);
                        if (found != null)
                        {
                            return found;
                        }
                    }
                }
            }

            stack.RemoveAt(stack.Count - 1);
            states[node] = 2;
            return null;
        }

        // ------------------------------------------------------------------
        // create_project: validation, starter resolution and cloning
        // ------------------------------------------------------------------

        private void ValidateNewProjectName(string projectName)
        {
            List<object> issues = new List<object>();
            string name = projectName ?? string.Empty;

            if (!CitectHostEnvironment.IsSinglePathSegment(name))
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'project_name' must be a single Project name without path separators or traversal.", "project_name"));
            }

            foreach (char c in name)
            {
                if (c < 32 || Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0)
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'project_name' contains a character that is illegal in a Windows/Citect Project name.", "project_name"));
                    break;
                }
            }

            if (name.EndsWith(".", StringComparison.Ordinal))
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'project_name' must not end with a dot.", "project_name"));
            }

            string stem = name.Split('.')[0].Trim();
            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            foreach (string candidate in reserved)
            {
                if (string.Equals(stem, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'project_name' is a reserved Windows device name.", "project_name"));
                    break;
                }
            }

            if (string.Equals(name.Trim(), RegistryLockKey, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'project_name' is reserved for CitechMCP internal registry locking.", "project_name"));
            }

            try
            {
                byte[] encoded = DbfTableFile.TextEncoding.GetBytes(name);
                if (encoded.Length > 64)
                {
                    issues.Add(TopologyToolArguments.Issue(
                        "Argument 'project_name' is " + encoded.Length + " byte(s) in system ANSI but the MASTER.DBF NAME field width is 64.", "project_name"));
                }
            }
            catch (EncoderFallbackException)
            {
                issues.Add(TopologyToolArguments.Issue(
                    "Argument 'project_name' contains a character that cannot be encoded in system ANSI (CP1252).", "project_name"));
            }

            if (issues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'project_name' is not a legal Citect Project name; no Project was created.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", issues }
                    }));
            }
        }

        private sealed class ResolvedStarter
        {
            public string Name { get; set; }

            public string FullPath { get; set; }

            public string Kind { get; set; }
        }

        /// <summary>
        /// Resolves a canonical <b>Starter Style</b> (ADR-0019) through the
        /// same dynamic discovery as <c>list_starter_styles</c> to that
        /// style's default starter name. Unknown or uninstalled styles
        /// fail <c>validation_failed</c> listing the available styles.
        /// </summary>
        private string ResolveStarterStyle(string starterStyleArgument, out string canonicalStyle)
        {
            string raw = (starterStyleArgument ?? string.Empty).Trim();
            canonicalStyle = raw.ToLowerInvariant().Replace("-", "_").Replace(" ", "_");
            Dictionary<string, List<StarterProject>> groups = GroupStartersByStyle();
            List<object> availableStyles = StarterStyleOrder
                .Where(s => groups.ContainsKey(s))
                .Cast<object>()
                .ToList();
            IReadOnlyList<StarterProject> discovered = _context.HostEnvironment.DiscoverStarterProjects()
                ?? new List<StarterProject>();
            List<object> availableStarters = discovered.Select(s => (object)new Dictionary<string, object>
            {
                { "name", s.Name },
                { "path", s.FullPath }
            }).ToList();

            List<StarterProject> members;
            if (Array.IndexOf(StarterStyleOrder, canonicalStyle) < 0
                || !groups.TryGetValue(canonicalStyle, out members)
                || members.Count == 0)
            {
                throw TopologyToolArguments.Validation(
                    "Starter Style '" + raw + "' is not installed; available Starter Styles are listed in the details.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "reason", "starter_style_not_found" },
                        { "starter_style", raw },
                        { "available_styles", availableStyles },
                        { "available_starters", availableStarters },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Starter Style '" + raw + "' was not found among the installed Starter Styles.", "starter_style"))
                        }
                    }));
            }

            List<StarterProject> sorted = members
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Name, StringComparer.Ordinal)
                .ToList();
            return PickDefaultStarter(sorted).Name;
        }

        private ResolvedStarter ResolveStarter(string starterArgument)
        {
            ICitectHostEnvironment host = _context.HostEnvironment;
            IReadOnlyList<StarterProject> discovered = host.DiscoverStarterProjects() ?? new List<StarterProject>();
            List<object> available = discovered.Select(s => (object)new Dictionary<string, object>
            {
                { "name", s.Name },
                { "path", s.FullPath }
            }).ToList();

            Func<string, Dictionary<string, object>> starterDetails = delegate (string reason)
            {
                return new Dictionary<string, object>
                {
                    { "reason", reason },
                    { "starter_name", starterArgument },
                    { "default_starter_name", DefaultStarterName },
                    { "available_starters", available },
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                            reason == "default_starter_missing"
                                ? "The default Starter Project '" + DefaultStarterName + "' was not found among the discovered starters."
                                : "Starter Project '" + starterArgument + "' was not found as a discovered starter, an absolute .ctz path, or a folder path.",
                            "starter_name"))
                    }
                };
            };

            if (starterArgument == null)
            {
                foreach (StarterProject starter in discovered)
                {
                    if (string.Equals(starter.Name, DefaultStarterName, StringComparison.OrdinalIgnoreCase))
                    {
                        return new ResolvedStarter { Name = starter.Name, FullPath = starter.FullPath, Kind = "ctz_archive" };
                    }
                }

                throw TopologyToolArguments.Validation(
                    "No starter_name was supplied and the default Starter Project '" + DefaultStarterName + "' is not installed; available starters are listed in the details.",
                    starterDetails("default_starter_missing"));
            }

            string withoutExtension = starterArgument.EndsWith(".ctz", StringComparison.OrdinalIgnoreCase)
                ? starterArgument.Substring(0, starterArgument.Length - ".ctz".Length)
                : starterArgument;
            foreach (StarterProject starter in discovered)
            {
                if (string.Equals(starter.Name, starterArgument, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(starter.Name, withoutExtension, StringComparison.OrdinalIgnoreCase))
                {
                    return new ResolvedStarter { Name = starter.Name, FullPath = starter.FullPath, Kind = "ctz_archive" };
                }
            }

            if (File.Exists(starterArgument))
            {
                if (!starterArgument.EndsWith(".ctz", StringComparison.OrdinalIgnoreCase))
                {
                    Dictionary<string, object> details = starterDetails("starter_not_ctz");
                    details["starter_path"] = starterArgument;
                    throw TopologyToolArguments.Validation(
                        "Starter file '" + starterArgument + "' is not a .ctz archive; only .ctz files or folders can be cloned.",
                        details);
                }

                return new ResolvedStarter
                {
                    Name = Path.GetFileNameWithoutExtension(starterArgument),
                    FullPath = Path.GetFullPath(starterArgument),
                    Kind = "ctz_archive"
                };
            }

            if (Directory.Exists(starterArgument))
            {
                string fullPath = Path.GetFullPath(starterArgument.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                return new ResolvedStarter
                {
                    Name = Path.GetFileName(fullPath),
                    FullPath = fullPath,
                    Kind = "folder"
                };
            }

            throw TopologyToolArguments.Validation(
                "Starter Project '" + starterArgument + "' was not found; available starters are listed in the details.",
                starterDetails("starter_not_found"));
        }

        private void CloneStarter(ResolvedStarter starter, string stagingDirectory)
        {
            Directory.CreateDirectory(stagingDirectory);
            string stagingFullPath = CanonicalFullPath(stagingDirectory);

            if (starter.Kind == "folder")
            {
                CopyDirectoryRecursive(starter.FullPath, stagingDirectory);
                return;
            }

            try
            {
                using (ZipArchive archive = ZipFile.OpenRead(starter.FullPath))
                {
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string entryName = entry.FullName.Replace('\\', '/');
                        if (entryName.Length == 0)
                        {
                            continue;
                        }

                        string destinationPath = CanonicalFullPath(Path.Combine(stagingDirectory, entryName.Replace('/', Path.DirectorySeparatorChar)));
                        if (!string.Equals(destinationPath, stagingFullPath, StringComparison.OrdinalIgnoreCase)
                            && !destinationPath.StartsWith(stagingFullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                            && !destinationPath.StartsWith(stagingFullPath + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        {
                            throw TopologyToolArguments.Validation(
                                "Starter archive entry '" + entry.FullName + "' would escape the staging directory (zip-slip); cloning was refused.",
                                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                                {
                                    { "starter_name", starter.Name },
                                    { "starter_path", starter.FullPath },
                                    { "reason", "starter_archive_invalid" },
                                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Archive entry escapes the destination: " + entry.FullName, "starter_name")) }
                                }));
                        }

                        if (entryName.EndsWith("/", StringComparison.Ordinal))
                        {
                            Directory.CreateDirectory(destinationPath);
                            continue;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath));
                        using (Stream source = entry.Open())
                        using (FileStream target = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            source.CopyTo(target);
                        }
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                throw TopologyToolArguments.Validation(
                    "Starter archive '" + starter.FullPath + "' is not a readable ZIP/.ctz archive: " + ex.Message,
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "starter_name", starter.Name },
                        { "starter_path", starter.FullPath },
                        { "reason", "starter_archive_invalid" },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(ex.Message, "starter_name")) }
                    }));
            }
        }

        private static void CopyDirectoryRecursive(string sourceDirectory, string destinationDirectory)
        {
            Directory.CreateDirectory(destinationDirectory);
            foreach (string file in Directory.GetFiles(sourceDirectory))
            {
                File.Copy(file, Path.Combine(destinationDirectory, Path.GetFileName(file)), false);
            }

            foreach (string subDirectory in Directory.GetDirectories(sourceDirectory))
            {
                CopyDirectoryRecursive(subDirectory, Path.Combine(destinationDirectory, Path.GetFileName(subDirectory)));
            }
        }

        private void ValidateClonedStarter(string stagingDirectory, ResolvedStarter starter)
        {
            string includePath = FindFileCaseInsensitive(stagingDirectory, IncludeDbfFileName);
            string failure = null;
            if (includePath == null)
            {
                failure = "The cloned Starter Project does not contain an INCLUDE.DBF table.";
            }
            else
            {
                try
                {
                    DbfTableFile table = DbfTableFile.ReadFromFile(includePath);
                    if (table.FindField("NAME") == null)
                    {
                        failure = "The cloned Starter Project INCLUDE.DBF does not contain a NAME field.";
                    }
                }
                catch (DbfFormatException ex)
                {
                    failure = "The cloned Starter Project INCLUDE.DBF is not a readable dBASE III file: " + ex.Message;
                }
            }

            if (failure != null)
            {
                throw TopologyToolArguments.Validation(
                    "Cloned Starter Project failed sanity checks and was not installed: " + failure,
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "starter_name", starter.Name },
                        { "starter_path", starter.FullPath },
                        { "reason", "starter_clone_invalid" },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(failure, "starter_name")) }
                    }));
            }
        }

        /// <summary>
        /// Stamp the cloned project's PROJECT.CIT internal name to the
        /// new project name (ticket #17 Phase H). A starter clone
        /// keeps the starter's built-in internal name (e.g.
        /// `Tab_Style_1_HD1080_titlebar`), which Graphics Builder
        /// reports via `ProjectSelected`; without stamping, bridge
        /// verification mismatches every clone not named after its
        /// starter. Only a readable PROJECT.CIT with a non-empty
        /// `Name` stream is stamped (byte-preserving except the name
        /// bytes + stream size field); anything else — missing file,
        /// missing/empty/unreadable Name stream, name too long for
        /// the slot — fails as `starter_clone_invalid` with the same
        /// rollback shape as the other clone sanity checks. The
        /// stamped file is read back and verified before proceeding.
        /// </summary>
        private void StampClonedProjectCit(string stagingDirectory, string projectName, ResolvedStarter starter)
        {
            string failure = null;
            string citPath = ProjectCitReader.FindProjectCit(stagingDirectory);
            if (citPath == null)
            {
                failure = "The cloned Starter Project does not contain a PROJECT.CIT file.";
            }
            else
            {
                try
                {
                    byte[] original = File.ReadAllBytes(citPath);
                    string current = ProjectCitReader.ReadInternalName(original);
                    if (string.IsNullOrWhiteSpace(current))
                    {
                        failure = "The cloned Starter Project PROJECT.CIT has an empty internal project name.";
                    }
                    else if (!string.Equals(current, projectName, StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] stamped = ProjectCitReader.StampInternalName(original, projectName);
                        File.WriteAllBytes(citPath, stamped);
                        string verified = ProjectCitReader.TryReadInternalName(stagingDirectory);
                        if (!string.Equals(verified, projectName, StringComparison.OrdinalIgnoreCase))
                        {
                            failure = "PROJECT.CIT internal-name stamp could not be verified after writing "
                                + "(read back '" + (verified ?? "(null)") + "').";
                        }
                    }
                }
                catch (ProjectCitFormatException ex)
                {
                    failure = "The cloned Starter Project PROJECT.CIT is not stampable: " + ex.Message;
                }
                catch (IOException ex)
                {
                    failure = "The cloned Starter Project PROJECT.CIT could not be read/written for stamping: " + ex.Message;
                }
            }

            if (failure != null)
            {
                throw TopologyToolArguments.Validation(
                    "Cloned Starter Project failed sanity checks and was not installed: " + failure,
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "starter_name", starter.Name },
                        { "starter_path", starter.FullPath },
                        { "reason", "starter_clone_invalid" },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(failure, "starter_name")) }
                    }));
            }
        }

        private Dictionary<string, object> BuildNewRegistryRowValues(RegistrySnapshot registry, string projectName, string destination)
        {
            List<string> missingFields = MasterRequiredFields.Where(f => registry.Table.FindField(f) == null).ToList();
            if (missingFields.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "Project registry MASTER.DBF does not have the expected schema for registration.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "dbf_file", registry.ActualMasterFileName },
                        { "reason", "master_schema_unexpected" },
                        { "missing_fields", missingFields.Cast<object>().ToList() },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("MASTER.DBF is missing field(s): " + string.Join(", ", missingFields) + ".", "dbf_file")) }
                    }));
            }

            DateTime now = DateTime.Now;
            Dictionary<string, object> values = new Dictionary<string, object>
            {
                { "NAME", projectName },
                { "TITLE", projectName },
                { "PATH", destination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "\\" },
                { "MAJOR_VER", string.Empty },
                { "MINOR_VER", string.Empty },
                { "DATE", now.ToString(DateFormat, CultureInfo.InvariantCulture) },
                { "TIME", now.ToString(TimeFormat, CultureInfo.InvariantCulture) },
                { "PRIVILEGE", string.Empty },
                { "STATUS", string.Empty }
            };

            List<object> overflowIssues = new List<object>();
            List<object> validationIssues = new List<object>();
            foreach (KeyValuePair<string, object> entry in values)
            {
                DbfFieldDefinition field = registry.Table.FindField(entry.Key);
                try
                {
                    registry.Table.EncodeField(field, entry.Value);
                }
                catch (DbfFieldEncodeException ex)
                {
                    Dictionary<string, object> issue = new Dictionary<string, object>
                    {
                        { "field", ex.FieldName },
                        { "width", ex.Width },
                        { "kind", ex.Kind == DbfFieldEncodeErrorKind.Overflow ? "field_overflow" : ex.Kind == DbfFieldEncodeErrorKind.UnmappableCharacter ? "unmappable_character" : "type_mismatch" },
                        { "message", ex.Message }
                    };
                    if (ex.ByteLength >= 0)
                    {
                        issue["byte_length"] = ex.ByteLength;
                    }

                    if (ex.Kind == DbfFieldEncodeErrorKind.Overflow)
                    {
                        overflowIssues.Add(issue);
                    }
                    else
                    {
                        validationIssues.Add(issue);
                    }
                }
            }

            if (overflowIssues.Count > 0)
            {
                throw new ToolException(
                    ToolErrorCode.FieldOverflow,
                    "One or more registry values exceed their MASTER.DBF width in system ANSI encoding; no Project was registered.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "dbf_file", registry.ActualMasterFileName },
                        { "issues", overflowIssues }
                    });
            }

            if (validationIssues.Count > 0)
            {
                throw TopologyToolArguments.Validation(
                    "The new registry row failed validation; no Project was registered.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "dbf_file", registry.ActualMasterFileName },
                        { "issues", validationIssues }
                    }));
            }

            return values;
        }

        private void ValidateRegistryPathEncodable(RegistrySnapshot registry, string projectName, string destination)
        {
            DbfFieldDefinition pathField = registry.Table.FindField("PATH");
            if (pathField == null)
            {
                return;
            }

            string registryPath = destination.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "\\";
            try
            {
                registry.Table.EncodeField(pathField, registryPath);
            }
            catch (DbfFieldEncodeException ex)
            {
                Dictionary<string, object> issue = new Dictionary<string, object>
                {
                    { "field", ex.FieldName },
                    { "width", ex.Width },
                    { "kind", ex.Kind == DbfFieldEncodeErrorKind.Overflow ? "field_overflow" : "unmappable_character" },
                    { "message", ex.Message },
                    { "value", registryPath }
                };
                if (ex.ByteLength >= 0)
                {
                    issue["byte_length"] = ex.ByteLength;
                }

                if (ex.Kind == DbfFieldEncodeErrorKind.Overflow)
                {
                    throw new ToolException(
                        ToolErrorCode.FieldOverflow,
                        "The destination path exceeds the MASTER.DBF PATH field width; no Project was created.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "destination", destination },
                            { "dbf_file", registry.ActualMasterFileName },
                            { "issues", new List<object> { issue } }
                        });
                }

                throw TopologyToolArguments.Validation(
                    "The destination path cannot be encoded in system ANSI for MASTER.DBF; no Project was created.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", new List<object> { issue } }
                    }));
            }
        }

        private void ThrowIfDuplicate(RegistrySnapshot registry, string projectName, string destination, bool checkOnDiskDirectory)
        {
            RegistryRow byName;
            if (registry.TryFind(projectName, out byName))
            {
                throw DuplicateException(projectName, destination, "duplicate_name", byName.Name, byName.Path);
            }

            string canonicalDestination = CanonicalFullPath(destination);
            foreach (RegistryRow row in registry.LiveRows)
            {
                string rowDirectory = ResolveRowDirectory(row, registry.UserRoot);
                if (rowDirectory != null && PathsEqual(rowDirectory, canonicalDestination))
                {
                    throw DuplicateException(projectName, destination, "duplicate_path", row.Name, row.Path);
                }
            }

            if (checkOnDiskDirectory && (Directory.Exists(destination) || File.Exists(destination)))
            {
                throw DuplicateException(projectName, destination, "duplicate_directory", null, null);
            }
        }

        private static ToolException DuplicateException(string projectName, string destination, string reason, string existingName, string existingPath)
        {
            return new ToolException(
                ToolErrorCode.Duplicate,
                "A Project named '" + projectName + "' already exists (duplicate registration refused).",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "destination", destination },
                    { "reason", reason },
                    { "existing_name", existingName },
                    { "existing_path", existingPath },
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                            "Duplicate Project name/path '" + projectName + "' (" + reason + ").", "project_name"))
                    }
                });
        }

        // ------------------------------------------------------------------
        // Guards and locks
        // ------------------------------------------------------------------

        private void RequireHost()
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Project lifecycle tools require a host environment, which is not configured.");
            }
        }

        private void ThrowIfSystemProject(string projectName)
        {
            if (!SystemProjectClassifier.IsSystemProject(projectName))
            {
                return;
            }

            SystemProjectClassification hitKind = SystemProjectClassifier.Classify(projectName);
            throw new ToolException(
                ToolErrorCode.SystemProjectReadonly,
                "Project '" + projectName + "' is a System Project and is read-only.",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "reason", "system_project" },
                    { "classifier_hit", hitKind == SystemProjectClassification.ShippedName ? "shipped_name" : "include_suffix" }
                });
        }

        private void ThrowIfStudioRunning(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Project lifecycle write tools require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectStudioRunning())
            {
                throw new ToolException(
                    ToolErrorCode.StudioLockout,
                    "Citect Studio is running; configuration-table writes are blocked (Studio Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "studio_running" }
                    });
            }
        }

        private void ThrowIfRuntimeRunning(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Project lifecycle write tools require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectRuntimeRunning())
            {
                throw new ToolException(
                    ToolErrorCode.RuntimeLockout,
                    "Citect Runtime is running; configuration-table writes are blocked (Runtime Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "runtime_running" }
                    });
            }
        }

        private ProjectWriteLock AcquireWriteLockOrThrow(string projectName)
        {
            // Guard order: system-block -> studio_lockout -> runtime_lockout
            // -> per-Project write lock (ticket #19).
            ThrowIfSystemProject(projectName);
            ThrowIfStudioRunning(projectName);
            ThrowIfRuntimeRunning(projectName);
            return AcquireProjectLockOnlyOrThrow(projectName);
        }

        private ProjectWriteLock AcquireProjectLockOnlyOrThrow(string projectName)
        {
            ProjectLockOwnerInfo owner;
            ProjectWriteLock writeLock = ProjectWriteLock.TryAcquire(ResolveLocksDirectory(), projectName, out owner);
            if (writeLock == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Project '" + projectName + "' is already being written by another CitechMCP process (write lock held).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "project_write_lock_held" },
                        { "lock_file", owner != null ? owner.LockFilePath : null },
                        { "owner_pid", owner != null && owner.OwnerPid.HasValue ? (object)owner.OwnerPid.Value : null },
                        { "owner_timestamp", owner != null ? owner.OwnerTimestamp : null },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "The per-Project write lock is held by another process; retry after it completes.", "project_name"))
                        }
                    });
            }

            return writeLock;
        }

        private ProjectWriteLock AcquireRegistryLockOnlyOrThrow()
        {
            ProjectLockOwnerInfo owner;
            ProjectWriteLock writeLock = ProjectWriteLock.TryAcquire(ResolveLocksDirectory(), RegistryLockKey, out owner);
            if (writeLock == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "The CitechMCP project registry (MASTER.DBF) is being written by another CitechMCP process (registry write lock held).",
                    new Dictionary<string, object>
                    {
                        { "reason", "registry_write_lock_held" },
                        { "lock_key", RegistryLockKey },
                        { "lock_file", owner != null ? owner.LockFilePath : null },
                        { "owner_pid", owner != null && owner.OwnerPid.HasValue ? (object)owner.OwnerPid.Value : null },
                        { "owner_timestamp", owner != null ? owner.OwnerTimestamp : null },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "The shared MASTER.DBF registry write lock is held by another process; retry after it completes.", "project_name"))
                        }
                    });
            }

            return writeLock;
        }

        private string ResolveLocksDirectory()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.LocksDirectoryOverride))
            {
                return _context.LocksDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "locks");
        }

        private string ResolveBackupsRoot()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.BackupsDirectoryOverride))
            {
                return _context.BackupsDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "backups");
        }

        private static void ValidateSingleSegmentProjectName(string projectName)
        {
            if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'project_name' must be a single Project name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'project_name' must be a single Project name without path separators.", "project_name"))
                        }
                    }));
            }
        }

        // ------------------------------------------------------------------
        // Backup, atomic write, index invalidation (Topology #5 scheme)
        // ------------------------------------------------------------------

        private string BackupFile(string backupKey, string sourceFilePath, string actualFileName, string operationId, string operationTimestamp)
        {
            string backupDirectory = Path.Combine(ResolveBackupsRoot(), backupKey.Trim());
            string candidate = SnapshotBackupStore.CopySnapshot(sourceFilePath, backupDirectory, actualFileName, operationId, operationTimestamp);
            SnapshotBackupStore.PruneSource(backupDirectory, actualFileName);
            return candidate;
        }

        private static void WriteTableAtomically(string directory, string actualFileName, string targetFilePath, DbfTableFile table)
        {
            byte[] bytes = table.ToBytes();
            string tempPath = Path.Combine(
                directory,
                actualFileName + ".citechmcp-tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(targetFilePath))
                {
                    File.Replace(tempPath, targetFilePath, null);
                }
                else
                {
                    File.Move(tempPath, targetFilePath);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup; the swapped target is already durable.
                }
            }
        }

        private void DeleteStaleIndex(string directory, string actualFileName)
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            string stem = Path.GetFileNameWithoutExtension(actualFileName);
            string expected = stem + ".ndx";
            foreach (string file in Directory.GetFiles(directory))
            {
                if (string.Equals(Path.GetFileName(file), expected, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                }
            }

            ProjectIndexHelper.TryRebuildAfterWrite(_context, directory, actualFileName);
        }

        // ------------------------------------------------------------------
        // Rollback helpers
        // ------------------------------------------------------------------

        private void DeleteCreatedDestination(string canonicalDestination, string userRoot)
        {
            try
            {
                string canonicalUserRoot = CanonicalFullPath(userRoot);
                if (!IsDirectChildOf(canonicalDestination, canonicalUserRoot))
                {
                    LogWarning("Refusing rollback delete outside the User root: " + canonicalDestination);
                    return;
                }

                if (Directory.Exists(canonicalDestination))
                {
                    Directory.Delete(canonicalDestination, true);
                }
            }
            catch (Exception ex)
            {
                LogWarning("Rollback delete of just-created Project directory failed: " + ex.Message);
            }
        }

        private void DeleteStagingQuietly(string stagingDirectory, string userRoot)
        {
            if (string.IsNullOrWhiteSpace(stagingDirectory))
            {
                return;
            }

            try
            {
                string canonicalStaging = CanonicalFullPath(stagingDirectory);
                string canonicalUserRoot = CanonicalFullPath(userRoot);
                if (!IsDirectChildOf(canonicalStaging, canonicalUserRoot))
                {
                    return;
                }

                if (Directory.Exists(canonicalStaging))
                {
                    Directory.Delete(canonicalStaging, true);
                }
            }
            catch (Exception ex)
            {
                LogWarning("Staging directory cleanup failed: " + ex.Message);
            }
        }

        private void LogWarning(string message)
        {
            if (_context != null && _context.Logger != null)
            {
                _context.Logger.Warning(message);
            }
        }

        // ------------------------------------------------------------------
        // Small helpers
        // ------------------------------------------------------------------

        private string ResolveUserRootOrThrow()
        {
            ICitectHostEnvironment host = _context != null ? _context.HostEnvironment : null;
            if (host == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Project lifecycle tools require a host environment, which is not configured.");
            }

            string userRoot = null;
            ResolvedPath resolved = host.ResolveUserRootPath();
            if (resolved != null)
            {
                userRoot = resolved.Path;
            }

            if (string.IsNullOrWhiteSpace(userRoot))
            {
                userRoot = host.ResolveUserRoot();
            }

            if (string.IsNullOrWhiteSpace(userRoot))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "The Citect user-data root was not found; set --user-root or CITECHMCP_USER_ROOT to override discovery.",
                    new Dictionary<string, object> { { "reason", "user_root_not_found" } });
            }

            return userRoot;
        }

        private static string FindFileCaseInsensitive(string directory, string fileName)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return null;
            }

            foreach (string file in Directory.GetFiles(directory))
            {
                if (string.Equals(Path.GetFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        private static string RecordFieldString(DbfRecord record, string fieldName)
        {
            object value;
            return record.Values.TryGetValue(fieldName, out value)
                ? TopologyToolArguments.Stringify(value).Trim()
                : string.Empty;
        }

        private static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            string trimmed = path.Trim();
            while (trimmed.Length > 3
                && (trimmed.EndsWith("\\", StringComparison.Ordinal) || trimmed.EndsWith("/", StringComparison.Ordinal)))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }

            return trimmed;
        }

        private static string CanonicalFullPath(string path)
        {
            string full = Path.GetFullPath(path);
            return TrimTrailingSeparators(full);
        }

        private static bool PathsEqual(string left, string right)
        {
            if (left == null || right == null)
            {
                return false;
            }

            return string.Equals(CanonicalFullPath(left), CanonicalFullPath(right), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsDirectChildOf(string canonicalChild, string canonicalParent)
        {
            string parent = Path.GetDirectoryName(canonicalChild);
            return parent != null && string.Equals(CanonicalFullPath(parent), canonicalParent, StringComparison.OrdinalIgnoreCase);
        }

        private static List<string> RequireStringArray(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' is required and must be an array of Project names.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument '" + name + "' is required.", name)) }
                    }));
            }

            string single = value as string;
            if (single != null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must be an array of Project names, not a single string.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument '" + name + "' must be an array.", name)) }
                    }));
            }

            IEnumerable enumerable = value as IEnumerable;
            if (enumerable == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must be an array of Project names.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument '" + name + "' must be an array.", name)) }
                    }));
            }

            List<string> items = new List<string>();
            foreach (object item in enumerable)
            {
                string text = item as string;
                if (text == null)
                {
                    // Numbers/booleans stringified for a precise validation
                    // issue; blank handling happens in the caller.
                    items.Add(item == null ? string.Empty : TopologyToolArguments.Stringify(item).Trim());
                    if (item != null && !(item is string))
                    {
                        throw TopologyToolArguments.Validation(
                            "Argument '" + name + "' must contain only Project name strings.",
                            TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                            {
                                { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Each Include must be a string Project name.", name)) }
                            }));
                    }
                }
                else
                {
                    items.Add(text);
                }
            }

            return items;
        }

        private static List<string> FindCaseInsensitiveDuplicates(List<string> names)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> duplicates = new List<string>();
            foreach (string name in names)
            {
                if (!seen.Add(name) && reported.Add(name))
                {
                    duplicates.Add(name);
                }
            }

            duplicates.Sort(StringComparer.OrdinalIgnoreCase);
            return duplicates;
        }

        private static ToolException IncludeBrokenException(
            string projectName,
            string reason,
            string message,
            Dictionary<string, object> extraDetails)
        {
            Dictionary<string, object> details = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "reason", reason }
            };
            if (extraDetails != null)
            {
                foreach (KeyValuePair<string, object> entry in extraDetails)
                {
                    details[entry.Key] = entry.Value;
                }
            }

            if (!details.ContainsKey("issues"))
            {
                details["issues"] = TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, "includes"));
            }

            return new ToolException(ToolErrorCode.IncludeBroken, message, details);
        }

        private static void ValidateIncludeField(
            DbfTableFile table,
            byte[] raw,
            DbfFieldDefinition field,
            string value,
            List<object> overflowIssues,
            List<object> validationIssues)
        {
            try
            {
                table.ApplyFieldValue(raw, field, value);
            }
            catch (DbfFieldEncodeException ex)
            {
                Dictionary<string, object> issue = new Dictionary<string, object>
                {
                    { "field", ex.FieldName },
                    { "width", ex.Width },
                    { "kind", ex.Kind == DbfFieldEncodeErrorKind.Overflow ? "field_overflow" : ex.Kind == DbfFieldEncodeErrorKind.UnmappableCharacter ? "unmappable_character" : "type_mismatch" },
                    { "message", ex.Message },
                    { "value", value }
                };
                if (ex.ByteLength >= 0)
                {
                    issue["byte_length"] = ex.ByteLength;
                }

                if (ex.Kind == DbfFieldEncodeErrorKind.Overflow)
                {
                    overflowIssues.Add(issue);
                }
                else
                {
                    validationIssues.Add(issue);
                }
            }
        }
    }
}
