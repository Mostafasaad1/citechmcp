using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Cicode
{
    /// <summary>
    /// Service behind the V2 Cicode File tools (<c>list_cicode_files</c>,
    /// <c>read_cicode_file</c>, <c>write_cicode_file</c>,
    /// <c>delete_cicode_file</c>; ticket #23). Reuses the guarded-write
    /// pipeline of the Alarm / Trend / Variable Tag services (filename
    /// validation -&gt; <b>System Project</b> block -&gt; <b>Studio Lockout</b>
    /// -&gt; <b>Runtime Lockout</b> -&gt; per-Project write lock -&gt; external
    /// <b>Snapshot Backup</b> -&gt; atomic same-directory swap) minus the DBF
    /// staging/index steps, and the recursive <b>Include</b> walk (DFS
    /// pre-order, visited set, cycle stack) for list/read; broken/circular
    /// links warn, never fail, exactly as in <c>TrendService</c>.
    ///
    /// Frozen filename/encoding rules for this ticket:
    /// <list type="bullet">
    /// <item><b>Filenames:</b> a single flat segment only — no path
    /// separators (<c>\</c>, <c>/</c>), no traversal, no leading dot, no
    /// control characters and no other Windows-invalid filename characters,
    /// no empty/blank names. The name must end in <c>.ci</c>
    /// (case-insensitive). New files are canonicalized to a lowercase
    /// <c>.ci</c> extension (stem casing preserved as supplied); when an
    /// existing file is replaced, its on-disk casing (stem and extension)
    /// wins and is returned as the canonical <c>filename</c>.</item>
    /// <item><b>Write encoding:</b> one leading U+FEFF BOM is stripped,
    /// all line endings (<c>CRLF</c> and lone <c>CR</c>) are normalized to
    /// CRLF, a final CRLF is ensured for non-empty content that lacks one,
    /// and the result is encoded UTF-8 without BOM. Empty content writes a
    /// 0-byte file (allowed).</item>
    /// <item><b>Read decoding:</b> a UTF-8 BOM prefix is stripped when
    /// present, the bytes are decoded as strict UTF-8, and on invalid
    /// UTF-8 the fallback is cp1252; the decoding used is reported as
    /// <c>encoding</c> (<c>utf-8</c> / <c>cp1252</c>).</item>
    /// <item><b>Writes/deletes are own-Project only</b> (chain copies are
    /// never touched); reads/list resolve own-first across the chain and
    /// take no lock and are allowed on <b>System Projects</b>.</item>
    /// </list>
    /// </summary>
    public sealed class CicodeFileService
    {
        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";
        private const string CicodeExtension = ".ci";

        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly ToolContext _context;

        public CicodeFileService(ToolContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------------
        // list_cicode_files
        // ------------------------------------------------------------------

        private sealed class CicodeCandidate
        {
            public int ProjectOrder;
            public string SourceProject;
            public string FileName;
            public long SizeBytes;
            public DateTime ModifiedUtc;
        }

        /// <summary>
        /// Scans the own Project plus its recursive <b>Include</b> chain
        /// (DFS order, own Project first) for top-level <c>*.ci</c> files
        /// (case-insensitive extension, flat files only — subfolders are
        /// never entered). Each entry carries the canonical on-disk
        /// <c>filename</c> casing, <c>source_project</c>, <c>size_bytes</c>,
        /// <c>modified_utc</c> (ISO-8601 round-trip UTC), and
        /// <c>duplicate_in_chain</c> (the same lowercase name live in more
        /// than one chain Project; computed over the whole chain before any
        /// paging, as in <c>list_trends</c>). Broken/circular links warn,
        /// never fail. Takes no lock and is allowed on System Projects.
        /// </summary>
        public ToolResult ListCicodeFiles(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);

            ChainResult chain = BuildChain(projectName);

            var candidates = new List<CicodeCandidate>();
            var projectsByLowerName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (ChainProject project in chain.Projects)
            {
                var seenInProject = new HashSet<string>(StringComparer.Ordinal);
                foreach (CicodeFileOnDisk file in ScanCicodeFiles(project.Directory))
                {
                    candidates.Add(new CicodeCandidate
                    {
                        ProjectOrder = project.SearchOrder,
                        SourceProject = project.Name,
                        FileName = file.FileName,
                        SizeBytes = file.SizeBytes,
                        ModifiedUtc = file.ModifiedUtc
                    });

                    string key = file.FileName.ToLowerInvariant();
                    if (seenInProject.Add(key))
                    {
                        HashSet<string> sources;
                        if (!projectsByLowerName.TryGetValue(key, out sources))
                        {
                            sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            projectsByLowerName[key] = sources;
                        }

                        sources.Add(project.Name);
                    }
                }
            }

            candidates.Sort(delegate (CicodeCandidate left, CicodeCandidate right)
            {
                int byProject = left.ProjectOrder.CompareTo(right.ProjectOrder);
                if (byProject != 0)
                {
                    return byProject;
                }

                int byName = string.Compare(left.FileName, right.FileName, StringComparison.OrdinalIgnoreCase);
                if (byName != 0)
                {
                    return byName;
                }

                return string.Compare(left.FileName, right.FileName, StringComparison.Ordinal);
            });

            List<object> files = new List<object>();
            foreach (CicodeCandidate candidate in candidates)
            {
                HashSet<string> sources;
                bool duplicate = projectsByLowerName.TryGetValue(
                    candidate.FileName.ToLowerInvariant(), out sources) && sources.Count > 1;
                files.Add(new Dictionary<string, object>
                {
                    { "filename", candidate.FileName },
                    { "source_project", candidate.SourceProject },
                    { "size_bytes", candidate.SizeBytes },
                    { "modified_utc", candidate.ModifiedUtc.ToString("o", CultureInfo.InvariantCulture) },
                    { "duplicate_in_chain", duplicate }
                });
            }

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", chain.Own.Name },
                { "cicode_files", files },
                { "total_count", files.Count },
                { "chain_projects", chain.Projects.Select(p => (object)p.Name).ToList() }
            };
            return ToolResult.Success(data, chain.Warnings);
        }

        // ------------------------------------------------------------------
        // read_cicode_file
        // ------------------------------------------------------------------

        /// <summary>
        /// Reads one <b>Cicode File</b>, resolving the own Project first and
        /// then the <b>Include</b> chain in DFS order (name matched
        /// case-insensitively; the canonical on-disk casing is returned).
        /// Decoding: a UTF-8 BOM prefix is stripped when present and the
        /// bytes are decoded as UTF-8 (strict); on invalid UTF-8 the
        /// fallback is cp1252 — the decoding used is reported as
        /// <c>encoding</c>. Missing everywhere fails <c>not_found</c> with the
        /// searched chain Projects in details. Takes no lock and is allowed
        /// on System Projects.
        /// </summary>
        public ToolResult ReadCicodeFile(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            string filename = RequireFilename(arguments);
            ValidateCicodeFilename(filename, projectName);

            ChainResult chain = BuildChain(projectName);

            var projectsByLowerName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (ChainProject project in chain.Projects)
            {
                var seenInProject = new HashSet<string>(StringComparer.Ordinal);
                foreach (CicodeFileOnDisk file in ScanCicodeFiles(project.Directory))
                {
                    string key = file.FileName.ToLowerInvariant();
                    if (seenInProject.Add(key))
                    {
                        HashSet<string> sources;
                        if (!projectsByLowerName.TryGetValue(key, out sources))
                        {
                            sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            projectsByLowerName[key] = sources;
                        }

                        sources.Add(project.Name);
                    }
                }
            }

            foreach (ChainProject project in chain.Projects)
            {
                string actualFileName;
                string fullPath;
                if (!FindCicodeFile(project.Directory, filename, out actualFileName, out fullPath))
                {
                    continue;
                }

                byte[] bytes = File.ReadAllBytes(fullPath);
                string encoding;
                string content = DecodeCicodeBytes(bytes, out encoding);
                HashSet<string> sources;
                bool duplicate = projectsByLowerName.TryGetValue(
                    actualFileName.ToLowerInvariant(), out sources) && sources.Count > 1;

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", chain.Own.Name },
                    { "filename", actualFileName },
                    { "source_project", project.Name },
                    { "content", content },
                    { "size_bytes", (long)bytes.Length },
                    { "duplicate_in_chain", duplicate },
                    { "encoding", encoding }
                };
                return ToolResult.Success(data, chain.Warnings);
            }

            List<object> searched = chain.Projects.Select(p => (object)p.Name).ToList();
            throw new ToolException(
                ToolErrorCode.NotFound,
                "Cicode File '" + filename + "' was not found in Project '" + chain.Own.Name + "' or its Include chain.",
                new Dictionary<string, object>
                {
                    { "project_name", chain.Own.Name },
                    { "filename", filename },
                    { "reason", "cicode_file_not_found" },
                    { "searched_projects", searched },
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                            "Cicode File '" + filename + "' does not exist in any searched Project.", "filename"))
                    }
                });
        }

        // ------------------------------------------------------------------
        // write_cicode_file
        // ------------------------------------------------------------------

        /// <summary>
        /// Writes one whole <b>Cicode File</b> into the own Project.
        /// Guard order: filename validation -&gt; <b>System Project</b> block
        /// -&gt; <b>Studio Lockout</b> -&gt; <b>Runtime Lockout</b> -&gt;
        /// per-Project write lock -&gt; exists-check (an existing file matched
        /// case-insensitively with <c>overwrite:false</c> fails
        /// <c>validation_failed</c> / <c>cicode_exists</c>) -&gt; <b>Snapshot
        /// Backup</b> of the existing file when replacing (single
        /// <c>operation_id</c>) -&gt; atomic temp-file swap in the Project
        /// directory. Content is normalized as documented on the class
        /// (one leading BOM stripped, CRLF normalization, final CRLF when
        /// non-empty, UTF-8 without BOM; empty content writes a 0-byte
        /// file). New files canonicalize the extension to lowercase
        /// <c>.ci</c>; a replaced file keeps its on-disk casing.
        /// </summary>
        public ToolResult WriteCicodeFile(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            string filename = RequireFilename(arguments);
            ValidateCicodeFilename(filename, projectName);
            string content = RequireContent(arguments);
            bool overwrite = TopologyToolArguments.GetBool(arguments, "overwrite", false);

            ThrowIfSystemProject(projectName);
            ThrowIfStudioRunning(projectName);
            ThrowIfRuntimeRunning(projectName);

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                RegistryInfo registry = LoadRegistryOrNull();
                string ownDirectory;
                string ownDisplayName;
                ResolveOwnDirectory(projectName, registry, out ownDirectory, out ownDisplayName);

                string existingFileName;
                string existingPath;
                bool exists = FindCicodeFile(ownDirectory, filename, out existingFileName, out existingPath);
                if (exists && !overwrite)
                {
                    throw new ToolException(
                        ToolErrorCode.ValidationFailed,
                        "Cicode File '" + existingFileName + "' already exists in Project '" + ownDisplayName
                        + "'; pass overwrite:true to replace it.",
                        new Dictionary<string, object>
                        {
                            { "project_name", ownDisplayName },
                            { "filename", existingFileName },
                            { "reason", "cicode_exists" },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Cicode File '" + existingFileName + "' already exists; pass overwrite:true to replace it.", "filename"))
                            }
                        });
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>();

                string targetFileName;
                string targetPath;
                if (exists)
                {
                    backups.Add(BackupExistingFile(ownDisplayName, existingPath, existingFileName, operationId, operationTimestamp));
                    targetFileName = existingFileName;
                    targetPath = existingPath;
                }
                else
                {
                    targetFileName = CanonicalNewFileName(filename);
                    targetPath = Path.Combine(ownDirectory, targetFileName);
                }

                byte[] bytes = Utf8NoBom.GetBytes(NormalizeContent(content));
                WriteBytesAtomically(targetPath, ownDirectory, targetFileName, bytes);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", ownDisplayName },
                    { "filename", targetFileName },
                    { "source_project", ownDisplayName },
                    { "bytes_written", bytes.Length },
                    { "overwritten", exists },
                    { "operation_id", operationId },
                    { "backups", backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data);
            }
        }

        // ------------------------------------------------------------------
        // delete_cicode_file
        // ------------------------------------------------------------------

        /// <summary>
        /// Deletes one <b>Cicode File</b> from the own Project only (chain
        /// copies are untouched), behind the same guard chain as
        /// <see cref="WriteCicodeFile"/> (filename validation -&gt; System
        /// Project block -&gt; Studio Lockout -&gt; Runtime Lockout -&gt;
        /// per-Project write lock). A <b>Snapshot Backup</b> of the file is
        /// taken first under the single <c>operation_id</c>, then the file is
        /// removed. A missing file fails <c>not_found</c> before any backup.
        /// </summary>
        public ToolResult DeleteCicodeFile(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            string filename = RequireFilename(arguments);
            ValidateCicodeFilename(filename, projectName);

            ThrowIfSystemProject(projectName);
            ThrowIfStudioRunning(projectName);
            ThrowIfRuntimeRunning(projectName);

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                RegistryInfo registry = LoadRegistryOrNull();
                string ownDirectory;
                string ownDisplayName;
                ResolveOwnDirectory(projectName, registry, out ownDirectory, out ownDisplayName);

                string existingFileName;
                string existingPath;
                if (!FindCicodeFile(ownDirectory, filename, out existingFileName, out existingPath))
                {
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "Cicode File '" + filename + "' was not found in Project '" + ownDisplayName + "'.",
                        new Dictionary<string, object>
                        {
                            { "project_name", ownDisplayName },
                            { "filename", filename },
                            { "reason", "cicode_file_not_found" },
                            { "searched_projects", new List<object> { ownDisplayName } },
                            {
                                "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                    "Cicode File '" + filename + "' does not exist in the own Project.", "filename"))
                            }
                        });
                }

                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                List<string> backups = new List<string>
                {
                    BackupExistingFile(ownDisplayName, existingPath, existingFileName, operationId, operationTimestamp)
                };

                File.Delete(existingPath);

                Dictionary<string, object> data = new Dictionary<string, object>
                {
                    { "project_name", ownDisplayName },
                    { "filename", existingFileName },
                    { "operation_id", operationId },
                    { "backups", backups.Cast<object>().ToList() }
                };
                return ToolResult.Success(data);
            }
        }

        // ------------------------------------------------------------------
        // Filename / content rules
        // ------------------------------------------------------------------

        private static string RequireFilename(IReadOnlyDictionary<string, object> arguments)
        {
            object value;
            if (!arguments.TryGetValue("filename", out value) || value == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'filename' is required.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument 'filename' is required.", "filename")) }
                    }));
            }

            string text = value as string;
            if (text == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'filename' must be a string.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument 'filename' must be a string.", "filename")) }
                    }));
            }

            string trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'filename' must not be empty.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument 'filename' must not be empty.", "filename")) }
                    }));
            }

            return trimmed;
        }

        private static string RequireContent(IReadOnlyDictionary<string, object> arguments)
        {
            object value;
            if (!arguments.TryGetValue("content", out value) || value == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'content' is required.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument 'content' is required.", "content")) }
                    }));
            }

            string text = value as string;
            if (text == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'content' must be a string.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument 'content' must be a string.", "content")) }
                    }));
            }

            // Content is never trimmed: empty content is allowed (0-byte file).
            return text;
        }

        private static void ValidateCicodeFilename(string filename, string projectName)
        {
            string reason = null;
            if (string.IsNullOrWhiteSpace(filename))
            {
                reason = "filename is empty";
            }
            else if (filename.Any(char.IsControl))
            {
                reason = "filename contains control characters";
            }
            else if (filename.IndexOf('\\') >= 0 || filename.IndexOf('/') >= 0 || filename.IndexOf(':') >= 0)
            {
                reason = "filename must be a single flat file name without path separators";
            }
            else if (filename.StartsWith(".", StringComparison.Ordinal))
            {
                reason = "filename must not start with a dot";
            }
            else if (!filename.EndsWith(CicodeExtension, StringComparison.OrdinalIgnoreCase))
            {
                reason = "filename must end with the .ci extension";
            }
            else if (filename.Substring(0, filename.Length - CicodeExtension.Length).Trim().Length == 0)
            {
                reason = "filename must have a non-empty stem before the .ci extension";
            }
            else if (filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                reason = "filename contains characters that are invalid in a file name";
            }
            else if (!string.Equals(filename, Path.GetFileName(filename), StringComparison.Ordinal))
            {
                reason = "filename must be a single flat file name without path separators";
            }

            if (reason != null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Argument 'filename' is invalid: " + reason + ".",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "filename", filename },
                        { "reason", "invalid_cicode_filename" },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'filename' is invalid: " + reason + ".", "filename"))
                        }
                    });
            }
        }

        /// <summary>New-file canonical name: caller stem casing preserved, extension canonicalized to lowercase <c>.ci</c>.</summary>
        private static string CanonicalNewFileName(string filename)
        {
            string stem = filename.Substring(0, filename.Length - CicodeExtension.Length);
            return stem + CicodeExtension;
        }

        /// <summary>
        /// Write normalization: strip one leading U+FEFF, normalize CRLF and
        /// lone CR to CRLF, ensure a final CRLF for non-empty content.
        /// </summary>
        private static string NormalizeContent(string content)
        {
            string text = content ?? string.Empty;
            if (text.Length > 0 && text[0] == '\uFEFF')
            {
                text = text.Substring(1);
            }

            text = text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
            if (text.Length > 0 && !text.EndsWith("\r\n", StringComparison.Ordinal))
            {
                text += "\r\n";
            }

            return text;
        }

        /// <summary>Read decoding: strip a UTF-8 BOM prefix, strict UTF-8 first, cp1252 on invalid UTF-8.</summary>
        private static string DecodeCicodeBytes(byte[] bytes, out string encoding)
        {
            int offset = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                offset = 3;
            }

            byte[] slice = bytes;
            if (offset > 0)
            {
                slice = new byte[bytes.Length - offset];
                Array.Copy(bytes, offset, slice, 0, slice.Length);
            }

            try
            {
                encoding = "utf-8";
                return StrictUtf8.GetString(slice);
            }
            catch (DecoderFallbackException)
            {
                encoding = "cp1252";
                return Encoding.GetEncoding(1252).GetString(slice);
            }
        }

        // ------------------------------------------------------------------
        // On-disk scanning (flat, top level only)
        // ------------------------------------------------------------------

        private sealed class CicodeFileOnDisk
        {
            public string FileName;
            public string FullPath;
            public long SizeBytes;
            public DateTime ModifiedUtc;
        }

        private static List<CicodeFileOnDisk> ScanCicodeFiles(string projectDirectory)
        {
            var files = new List<CicodeFileOnDisk>();
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return files;
            }

            foreach (string path in Directory.GetFiles(projectDirectory))
            {
                string fileName = Path.GetFileName(path);
                if (!string.Equals(Path.GetExtension(fileName), CicodeExtension, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new FileInfo(path);
                files.Add(new CicodeFileOnDisk
                {
                    FileName = fileName,
                    FullPath = path,
                    SizeBytes = info.Length,
                    ModifiedUtc = info.LastWriteTimeUtc
                });
            }

            return files;
        }

        private static bool FindCicodeFile(string projectDirectory, string filename, out string actualFileName, out string fullPath)
        {
            actualFileName = null;
            fullPath = null;
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return false;
            }

            foreach (string path in Directory.GetFiles(projectDirectory))
            {
                string fileName = Path.GetFileName(path);
                if (string.Equals(fileName, filename, StringComparison.OrdinalIgnoreCase))
                {
                    actualFileName = fileName;
                    fullPath = path;
                    return true;
                }
            }

            return false;
        }

        // ------------------------------------------------------------------
        // Include chain (same walk as TrendService / ProjectEngineeringService)
        // ------------------------------------------------------------------

        private sealed class ChainProject
        {
            public string Name;
            public string Directory;
            public int SearchOrder;
            public bool IsOwn;
        }

        private sealed class ChainResult
        {
            public ChainProject Own;
            public List<ChainProject> Projects;
            public List<string> Warnings;
        }

        private sealed class RegistryRowInfo
        {
            public string Name;
            public string Path;
        }

        private sealed class RegistryInfo
        {
            public readonly Dictionary<string, RegistryRowInfo> Rows =
                new Dictionary<string, RegistryRowInfo>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class ChainWalkState
        {
            public RegistryInfo Registry;
            public string UserRoot;
            public List<ChainProject> Projects = new List<ChainProject>();
            public List<string> Warnings = new List<string>();
            public HashSet<string> WarningKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<string> StackKeys = new List<string>();
            public List<string> StackDisplay = new List<string>();
        }

        private ChainResult BuildChain(string projectName)
        {
            List<string> warnings = new List<string>();
            RegistryInfo registry = LoadRegistryOrNull(warnings);
            string ownDirectory;
            string ownDisplayName;
            ResolveOwnDirectory(projectName, registry, out ownDirectory, out ownDisplayName);

            ChainWalkState state = new ChainWalkState
            {
                Registry = registry,
                UserRoot = ResolveUserRootOrNull(),
                Warnings = warnings
            };
            state.Warnings = warnings;
            EnterChainNode(state, projectName, null, ownDirectory, ownDisplayName, isRoot: true);

            ChainProject own = state.Projects.FirstOrDefault(p => p.IsOwn);
            return new ChainResult
            {
                Own = own,
                Projects = state.Projects,
                Warnings = state.Warnings
            };
        }

        private void EnterChainNode(
            ChainWalkState state,
            string nameAsWritten,
            string parentDisplay,
            string preselectedDirectory,
            string preselectedDisplay,
            bool isRoot)
        {
            string trimmed = (nameAsWritten ?? string.Empty).Trim();
            string key = trimmed.ToUpperInvariant();

            if (!isRoot && state.StackKeys.Contains(key))
            {
                int start = state.StackKeys.IndexOf(key);
                List<string> cyclePath = new List<string>();
                for (int i = start; i < state.StackDisplay.Count; i++)
                {
                    cyclePath.Add(state.StackDisplay[i]);
                }

                cyclePath.Add(preselectedDisplay ?? trimmed);
                AddWarning(state, "circular:" + key,
                    "include_chain_circular: Include '" + trimmed + "' referenced by '" + parentDisplay
                    + "' forms a circular Include chain (" + string.Join(" -> ", cyclePath) + ").");
                return;
            }

            if (state.Visited.Contains(key))
            {
                return;
            }

            string directory = preselectedDirectory;
            string display = preselectedDisplay;
            if (directory == null)
            {
                string reason;
                directory = ResolveChainDirectory(trimmed, state.Registry, state.UserRoot, out reason, out display);
                if (directory == null)
                {
                    state.Visited.Add(key);
                    AddWarning(state, "broken:" + key + ":" + reason,
                        "include_chain_broken: Include '" + trimmed + "' referenced by '" + parentDisplay
                        + "' could not be resolved (" + reason + ").");
                    return;
                }
            }

            if (string.IsNullOrWhiteSpace(display))
            {
                display = trimmed;
            }

            ChainProject project = new ChainProject
            {
                Name = display,
                Directory = directory,
                SearchOrder = state.Projects.Count,
                IsOwn = isRoot
            };
            state.Projects.Add(project);
            state.Visited.Add(key);

            List<string> includes;
            string includeFailure;
            if (!TryLoadIncludes(directory, out includes, out includeFailure))
            {
                AddWarning(state, "noincludes:" + key,
                    "include_chain_broken: Project '" + display + "' has no readable INCLUDE.DBF ("
                    + includeFailure + "); its Includes could not be traversed.");
                return;
            }

            state.StackKeys.Add(key);
            state.StackDisplay.Add(display);
            foreach (string includeName in includes)
            {
                EnterChainNode(state, includeName, display, null, null, isRoot: false);
            }

            state.StackKeys.RemoveAt(state.StackKeys.Count - 1);
            state.StackDisplay.RemoveAt(state.StackDisplay.Count - 1);
        }

        private static void AddWarning(ChainWalkState state, string dedupeKey, string warning)
        {
            if (state.WarningKeys.Add(dedupeKey))
            {
                state.Warnings.Add(warning);
            }
        }

        private bool TryLoadIncludes(string projectDirectory, out List<string> includeNames, out string failure)
        {
            includeNames = new List<string>();
            failure = null;
            string filePath = FindFileCaseInsensitive(projectDirectory, IncludeDbfFileName);
            if (filePath == null)
            {
                failure = "include_table_missing";
                return false;
            }

            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(filePath);
            }
            catch (DbfFormatException ex)
            {
                failure = "include_table_unreadable: " + ex.Message;
                return false;
            }

            if (table.FindField("NAME") == null)
            {
                failure = "include_table_unreadable: INCLUDE.DBF has no NAME field";
                return false;
            }

            foreach (DbfRecord record in table.Records)
            {
                if (record.IsDeleted)
                {
                    continue;
                }

                string name = FieldString(record.Values, "NAME");
                if (name.Length > 0)
                {
                    includeNames.Add(name);
                }
            }

            return true;
        }

        // ------------------------------------------------------------------
        // Own-project resolution and registry
        // ------------------------------------------------------------------

        private void ResolveOwnDirectory(string projectName, RegistryInfo registry, out string directory, out string displayName)
        {
            string reason;
            directory = ResolveChainDirectory(projectName, registry, out reason, out displayName);
            if (directory == null)
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + projectName + "' was not found.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", reason }
                    });
            }
        }

        private string ResolveChainDirectory(
            string name,
            RegistryInfo registry,
            out string reason,
            out string displayName)
        {
            return ResolveChainDirectory(name, registry, ResolveUserRootOrNull(), out reason, out displayName);
        }

        private string ResolveChainDirectory(
            string name,
            RegistryInfo registry,
            string userRoot,
            out string reason,
            out string displayName)
        {
            reason = null;
            displayName = null;
            RegistryRowInfo row = null;
            bool registered = registry != null && registry.Rows.TryGetValue(name, out row);
            if (registered)
            {
                displayName = row.Name;
            }

            string fromHost = null;
            try
            {
                fromHost = _context != null && _context.HostEnvironment != null
                    ? _context.HostEnvironment.ResolveProjectDirectory(name)
                    : null;
            }
            catch (Exception)
            {
                fromHost = null;
            }

            if (!string.IsNullOrWhiteSpace(fromHost) && Directory.Exists(fromHost))
            {
                if (string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = DirectoryLeafName(fromHost, name);
                }

                return fromHost;
            }

            if (registered && !string.IsNullOrWhiteSpace(row.Path))
            {
                string fromRegistry = TrimTrailingSeparators(row.Path.Trim());
                if (Directory.Exists(fromRegistry))
                {
                    return fromRegistry;
                }
            }

            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, name);
                if (Directory.Exists(candidate))
                {
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        displayName = DirectoryLeafName(candidate, name);
                    }

                    return candidate;
                }

                string enumerated = FindDirectoryCaseInsensitive(userRoot, name);
                if (enumerated != null)
                {
                    if (string.IsNullOrWhiteSpace(displayName))
                    {
                        displayName = DirectoryLeafName(enumerated, name);
                    }

                    return enumerated;
                }
            }

            if (registered)
            {
                reason = string.IsNullOrWhiteSpace(row.Path) ? "path_blank_or_unresolvable" : "directory_missing";
            }
            else
            {
                reason = "not_registered";
            }

            return null;
        }

        private static string DirectoryLeafName(string directory, string fallback)
        {
            string trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(leaf) ? fallback : leaf;
        }

        private static string FindDirectoryCaseInsensitive(string parentDirectory, string name)
        {
            if (string.IsNullOrWhiteSpace(parentDirectory) || !Directory.Exists(parentDirectory))
            {
                return null;
            }

            foreach (string directory in Directory.GetDirectories(parentDirectory))
            {
                if (string.Equals(Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), name, StringComparison.OrdinalIgnoreCase))
                {
                    return directory;
                }
            }

            return null;
        }

        private RegistryInfo LoadRegistryOrNull(List<string> warnings = null)
        {
            RegistryInfo registry = new RegistryInfo();
            string userRoot = ResolveUserRootOrNull();
            if (string.IsNullOrWhiteSpace(userRoot))
            {
                return registry;
            }

            string masterPath = FindFileCaseInsensitive(userRoot, MasterDbfFileName);
            if (masterPath == null)
            {
                return registry;
            }

            try
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(masterPath);
                if (table.FindField("NAME") == null || table.FindField("PATH") == null)
                {
                    if (warnings != null)
                    {
                        warnings.Add("include_chain_broken: MASTER.DBF project registry does not have NAME/PATH fields; directories were resolved via the host environment and User root.");
                    }

                    return registry;
                }

                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted)
                    {
                        continue;
                    }

                    string name = FieldString(record.Values, "NAME");
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    RegistryRowInfo row = new RegistryRowInfo
                    {
                        Name = name,
                        Path = FieldString(record.Values, "PATH")
                    };
                    if (!registry.Rows.ContainsKey(name))
                    {
                        registry.Rows[name] = row;
                    }
                }
            }
            catch (DbfFormatException ex)
            {
                if (warnings != null)
                {
                    warnings.Add("include_chain_broken: MASTER.DBF project registry could not be read (" + ex.Message + "); directories were resolved via the host environment and User root.");
                }
            }

            return registry;
        }

        private string ResolveUserRootOrNull()
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                return null;
            }

            try
            {
                ResolvedPath resolved = _context.HostEnvironment.ResolveUserRootPath();
                if (resolved != null && !string.IsNullOrWhiteSpace(resolved.Path))
                {
                    return resolved.Path;
                }
            }
            catch (Exception)
            {
                // Fall through to the plain resolver.
            }

            try
            {
                return _context.HostEnvironment.ResolveUserRoot();
            }
            catch (Exception)
            {
                return null;
            }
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

        // ------------------------------------------------------------------
        // Write guards, backup, atomic write
        // ------------------------------------------------------------------

        private static string RequireProjectName(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            return projectName;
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

        private static void ThrowIfSystemProject(string projectName)
        {
            if (SystemProjectClassifier.IsSystemProject(projectName))
            {
                throw new ToolException(
                    ToolErrorCode.SystemProjectReadonly,
                    "Project '" + projectName + "' is a System Project and is read-only.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "system_project" }
                    });
            }
        }

        private void ThrowIfStudioRunning(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Cicode File write tools require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectStudioRunning())
            {
                throw new ToolException(
                    ToolErrorCode.StudioLockout,
                    "Citect Studio is running; Cicode File writes are blocked (Studio Lockout).",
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
                    "Cicode File write tools require a host environment, which is not configured.");
            }

            if (_context.HostEnvironment.IsCitectRuntimeRunning())
            {
                throw new ToolException(
                    ToolErrorCode.RuntimeLockout,
                    "Citect Runtime is running; Cicode File writes are blocked (Runtime Lockout).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "runtime_running" }
                    });
            }
        }

        private ProjectWriteLock AcquireWriteLockOrThrow(string projectName)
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

        private string BackupExistingFile(string projectDisplayName, string sourceFilePath, string actualFileName, string operationId, string operationTimestamp)
        {
            string backupDirectory = Path.Combine(ResolveBackupsRoot(), projectDisplayName.Trim());
            string candidate = SnapshotBackupStore.CopySnapshot(sourceFilePath, backupDirectory, actualFileName, operationId, operationTimestamp);
            SnapshotBackupStore.PruneSource(backupDirectory, actualFileName);
            return candidate;
        }

        private static void WriteBytesAtomically(string targetFilePath, string projectDirectory, string actualFileName, byte[] bytes)
        {
            string tempPath = Path.Combine(
                projectDirectory,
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
                    // Best-effort temp cleanup; the swapped target is durable.
                }
            }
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

        // ------------------------------------------------------------------
        // Small helpers
        // ------------------------------------------------------------------

        private static string FieldString(IReadOnlyDictionary<string, object> values, string fieldName)
        {
            object value = null;
            if (values == null || !values.TryGetValue(fieldName, out value))
            {
                if (values != null)
                {
                    foreach (KeyValuePair<string, object> pair in values)
                    {
                        if (string.Equals(pair.Key, fieldName, StringComparison.OrdinalIgnoreCase))
                        {
                            value = pair.Value;
                            break;
                        }
                    }
                }
            }

            return TopologyToolArguments.Stringify(value).Trim();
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
    }
}
