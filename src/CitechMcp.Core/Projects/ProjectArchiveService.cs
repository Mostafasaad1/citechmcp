using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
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
    /// Portable <c>.ctz</c> <b>Project Archive</b> service behind
    /// <c>export_project_archive</c> / <c>import_project_archive</c>
    /// (Issue #72, V4.0 ADR-0024).
    ///
    /// Export is read-only on any registered <b>Project</b>: it packages the
    /// Project directory into a sibling temp ZIP and atomically moves it to
    /// the requested <c>.ctz</c> output, excluding compiled/transient
    /// artifacts (<c>.rdb</c>, <c>.ndx</c>, <c>.bak</c>, <c>.tmp</c>,
    /// <c>.old</c>) unless <c>include_compiled</c> is set.
    /// <c>errlog.dbf</c> is NOT excluded (Issue #83 amendment):
    /// CtCmp32 silently aborts without it, hollowing compiles of
    /// freshly imported clones; its stale contents are harmless
    /// (readers mtime-guard Errlog.dbf).
    ///
    /// Import is <b>brand-new Project name ONLY</b> (strict ADR-0024 rule):
    /// it refuses System Projects, names already registered in
    /// <c>MASTER.DBF</c>, and any destination that already exists on disk —
    /// an existing Project is never overwritten. Imports enforce Studio
    /// Lockout, Runtime Lockout and the <c>MASTER.DBF</c> registry write
    /// lock, validate the archive against zip-slip / rooted-path /
    /// entry-count / total-size guards (with a streaming byte counter so a
    /// lying ZIP header cannot bypass the size guard), extract into a
    /// sibling staging directory, delete stale <c>.NDX</c> files, then
    /// atomically move into place and register in <c>MASTER.DBF</c> behind a
    /// Snapshot Backup. Any failure after staging cleans up staging and
    /// (if this call created it) the destination, leaving zero orphans.
    /// <b>Includes</b> missing on the local host are non-blocking warnings.
    /// </summary>
    public sealed class ProjectArchiveService
    {
        internal const int DefaultMaxArchiveEntries = 10000;
        internal const long DefaultMaxArchiveUncompressedBytes = 512L * 1024 * 1024;

        private const string MasterDbfFileName = "MASTER.DBF";
        private const string IncludeDbfFileName = "INCLUDE.DBF";
        private const string DateFormat = "dd MMM yyyy";
        private const string TimeFormat = "HH:mm";

        private static readonly string[] MasterRequiredFields =
        {
            "NAME", "TITLE", "PATH", "MAJOR_VER", "MINOR_VER", "DATE", "TIME", "PRIVILEGE", "STATUS"
        };

        private static readonly HashSet<string> CoreDbfFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "INCLUDE.DBF", "VARIABLE.DBF", "PAGES.DBF", "PARAM.DBF", "CLUSTER.DBF"
        };

        private static readonly HashSet<string> ExcludedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".rdb", ".ndx", ".bak", ".tmp", ".old"
        };

        private readonly ToolContext _context;
        private readonly int _maxArchiveEntries;
        private readonly long _maxArchiveUncompressedBytes;

        public ProjectArchiveService(ToolContext context)
            : this(context, DefaultMaxArchiveEntries, DefaultMaxArchiveUncompressedBytes)
        {
        }

        internal ProjectArchiveService(ToolContext context, int maxArchiveEntries, long maxArchiveUncompressedBytes)
        {
            _context = context;
            _maxArchiveEntries = maxArchiveEntries;
            _maxArchiveUncompressedBytes = maxArchiveUncompressedBytes;
        }

        // ------------------------------------------------------------------
        // export_project_archive
        // ------------------------------------------------------------------

        public ToolResult ExportProjectArchive(IReadOnlyDictionary<string, object> arguments)
        {
            RequireHost();
            string projectNameArg = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectNameArg);
            string outputPathArg = TopologyToolArguments.RequireString(arguments, "output_path");
            bool includeCompiled = TopologyToolArguments.GetBool(arguments, "include_compiled", false);
            bool overwrite = TopologyToolArguments.GetBool(arguments, "overwrite", false);

            if (!outputPathArg.EndsWith(".ctz", StringComparison.OrdinalIgnoreCase))
            {
                throw ArchiveValidation(
                    "Argument 'output_path' must end with '.ctz'.",
                    "output_not_ctz",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectNameArg },
                        { "output_path", outputPathArg },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument 'output_path' must end with '.ctz'.", "output_path")) }
                    });
            }

            string userRoot = ResolveUserRootOrThrow();
            RegistrySnapshot registry = LoadRegistry(userRoot);
            RegistryRow row;
            if (!registry.TryFind(projectNameArg, out row))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + projectNameArg + "' is not registered in MASTER.DBF.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectNameArg },
                        { "output_path", outputPathArg },
                        { "reason", "not_registered" }
                    });
            }

            string sourceDirectory = ResolveRowDirectory(row, userRoot);
            if (sourceDirectory == null || !Directory.Exists(sourceDirectory))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project '" + row.Name + "' is registered but its directory does not exist.",
                    new Dictionary<string, object>
                    {
                        { "project_name", row.Name },
                        { "output_path", outputPathArg },
                        { "reason", "directory_missing" },
                        { "path", sourceDirectory }
                    });
            }

            string canonicalSource = CanonicalFullPath(sourceDirectory, "project_directory");
            string outputFullPath = CanonicalFullPath(outputPathArg, "output_path");
            if (string.Equals(outputFullPath, canonicalSource, StringComparison.OrdinalIgnoreCase)
                || outputFullPath.StartsWith(canonicalSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || outputFullPath.StartsWith(canonicalSource + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw ArchiveValidation(
                    "Argument 'output_path' points inside the source Project directory; refusing to zip a Project into itself.",
                    "output_inside_project",
                    new Dictionary<string, object>
                    {
                        { "project_name", row.Name },
                        { "output_path", outputPathArg },
                        { "project_directory", canonicalSource },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("The archive output must not be inside the source Project directory.", "output_path")) }
                    });
            }

            if (Directory.Exists(outputFullPath))
            {
                throw ArchiveValidation(
                    "Argument 'output_path' points at an existing directory, not a .ctz file.",
                    "output_is_directory",
                    new Dictionary<string, object>
                    {
                        { "project_name", row.Name },
                        { "output_path", outputPathArg },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("The archive output path is an existing directory.", "output_path")) }
                    });
            }

            if (File.Exists(outputFullPath) && !overwrite)
            {
                throw new ToolException(
                    ToolErrorCode.Duplicate,
                    "Archive '" + outputPathArg + "' already exists; pass overwrite:true to replace it.",
                    new Dictionary<string, object>
                    {
                        { "project_name", row.Name },
                        { "archive_path", outputFullPath },
                        { "reason", "archive_exists" },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("The archive output already exists.", "output_path")) }
                    });
            }

            List<ExportFile> allFiles = EnumerateProjectFiles(canonicalSource);
            List<ExportFile> included = new List<ExportFile>();
            int excludedCount = 0;
            foreach (ExportFile file in allFiles)
            {
                if (!includeCompiled && IsExcludedFromExport(file.FullPath))
                {
                    excludedCount++;
                }
                else
                {
                    included.Add(file);
                }
            }

            List<string> includes = LoadIncludeNames(canonicalSource);

            string parentDirectory = Path.GetDirectoryName(outputFullPath);
            if (!string.IsNullOrEmpty(parentDirectory))
            {
                Directory.CreateDirectory(parentDirectory);
            }

            string tempPath = outputFullPath + ".citechmcp-tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (ZipArchive archive = new ZipArchive(stream, ZipArchiveMode.Create))
                {
                    foreach (ExportFile file in included)
                    {
                        ZipArchiveEntry entry = archive.CreateEntry(file.RelativePath, CompressionLevel.Optimal);
                        using (Stream entryStream = entry.Open())
                        using (FileStream source = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            source.CopyTo(entryStream);
                        }
                    }
                }

                if (File.Exists(outputFullPath))
                {
                    File.Replace(tempPath, outputFullPath, null);
                }
                else
                {
                    File.Move(tempPath, outputFullPath);
                }

                tempPath = null;
            }
            catch (Exception ex)
            {
                DeleteFileQuietly(tempPath);
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Project archive export failed; the temporary archive was deleted and no output was replaced.",
                    new Dictionary<string, object>
                    {
                        { "project_name", row.Name },
                        { "archive_path", outputFullPath },
                        { "reason", "export_failed" },
                        { "exception_type", ex.GetType().Name },
                        { "exception_message", ex.Message }
                    });
            }

            string sha256 = ComputeSha256Hex(outputFullPath);
            long sizeBytes = new FileInfo(outputFullPath).Length;

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", row.Name },
                { "archive_path", outputFullPath },
                { "file_count", included.Count },
                { "excluded_count", excludedCount },
                { "size_bytes", sizeBytes },
                { "sha256", sha256 },
                { "include_compiled", includeCompiled },
                { "includes", includes.Cast<object>().ToList() }
            };
            return ToolResult.Success(data);
        }

        // ------------------------------------------------------------------
        // import_project_archive
        // ------------------------------------------------------------------

        public ToolResult ImportProjectArchive(IReadOnlyDictionary<string, object> arguments)
        {
            RequireHost();
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateNewProjectName(projectName);
            string archivePathArg = TopologyToolArguments.RequireString(arguments, "archive_path");
            string comment = TopologyToolArguments.OptionalString(arguments, "comment");
            string title = string.IsNullOrWhiteSpace(comment) ? projectName : comment.Trim();

            // Guard order (mirrors create_project): System Project block,
            // then Studio Lockout, then Runtime Lockout — all before any
            // filesystem or registry mutation.
            ThrowIfSystemProject(projectName);
            ThrowIfStudioRunning(projectName);
            ThrowIfRuntimeRunning(projectName);

            if (!archivePathArg.EndsWith(".ctz", StringComparison.OrdinalIgnoreCase)
                && !archivePathArg.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                throw ArchiveValidation(
                    "Argument 'archive_path' must end with '.ctz' (or be a valid ZIP archive).",
                    "archive_not_ctz",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "archive_path", archivePathArg },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Argument 'archive_path' must end with '.ctz'.", "archive_path")) }
                    });
            }

            string archiveFullPath = CanonicalFullPath(archivePathArg, "archive_path");
            if (!File.Exists(archiveFullPath))
            {
                throw new ToolException(
                    ToolErrorCode.NotFound,
                    "Project archive '" + archivePathArg + "' was not found.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "archive_path", archivePathArg },
                        { "reason", "archive_not_found" }
                    });
            }

            string userRoot = ResolveUserRootOrThrow();
            RegistrySnapshot preCheck = LoadRegistry(userRoot);
            string destination = Path.Combine(userRoot, projectName);
            ValidateRegistryPathEncodable(preCheck, projectName, destination);
            ThrowIfDuplicate(preCheck, projectName, destination, checkOnDiskDirectory: true);
            Dictionary<string, object> rowValues = BuildNewRegistryRowValues(preCheck, projectName, destination, title);

            string operationId = Guid.NewGuid().ToString("N");
            string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
            string canonicalDestination = CanonicalFullPath(destination);
            string stagingDirectory = Path.Combine(userRoot, ".citechmcp-import-" + Guid.NewGuid().ToString("N"));
            bool destinationCreated = false;
            string backupPath = null;
            int fileCount = 0;
            int staleIndexesRemoved = 0;
            Dictionary<string, object> registeredRow = null;

            using (ProjectWriteLock projectLock = AcquireProjectLockOnlyOrThrow(projectName))
            {
                try
                {
                    fileCount = ExtractArchiveToStaging(
                        archiveFullPath, projectName, stagingDirectory, out staleIndexesRemoved);

                    if (Directory.Exists(destination) || File.Exists(destination))
                    {
                        throw DuplicateException(projectName, destination, "duplicate_directory", null, null);
                    }

                    Directory.Move(stagingDirectory, destination);
                    destinationCreated = true;
                    stagingDirectory = null;

                    // Issue #83 live-gate hardening: restamp the
                    // PROJECT.CIT internal name to the NEW Project name
                    // (mirrors create_project's starter-clone stamp).
                    // An archive keeps its source Project's internal
                    // name; imported under a different name it collided
                    // in Citect Studio ("project ... has a name that
                    // already exists") and blocked Builder entirely.
                    // Archives without a readable PROJECT.CIT keep the
                    // historical import-as-is behaviour.
                    StampImportedProjectCit(destination, projectName, archiveFullPath);

                    using (ProjectWriteLock registryLock = AcquireRegistryLockOnlyOrThrow())
                    {
                        RegistrySnapshot current = LoadRegistry(userRoot);
                        // Re-check duplicates under the registry lock; the
                        // on-disk check is skipped because the directory on
                        // disk is the one this call just created.
                        ThrowIfDuplicate(current, projectName, destination, checkOnDiskDirectory: false);

                        backupPath = BackupFile(ProjectEngineeringService.RegistryLockKey, current.MasterFilePath, current.ActualMasterFileName, operationId, operationTimestamp);

                        byte[] raw = current.Table.CreateBlankRecordBytes();
                        foreach (KeyValuePair<string, object> entry in rowValues)
                        {
                            DbfFieldDefinition field = current.Table.FindField(entry.Key);
                            current.Table.ApplyFieldValue(raw, field, entry.Value);
                        }

                        current.Table.Records.Add(new DbfRecord(current.Table.Records.Count, false, raw, current.Table.DecodeRecord(raw)));
                        WriteTableAtomically(userRoot, current.ActualMasterFileName, current.MasterFilePath, current.Table);
                        DeleteStaleMasterIndex(userRoot, current.ActualMasterFileName);
                        registeredRow = DescribeRegistryRow(
                            RegistryRow.FromValues(rowValues), current, userRoot, true);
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
                        "Project archive import failed during extraction/registration and was rolled back where this call had created the destination.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "archive_path", archiveFullPath },
                            { "reason", "import_failed" },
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

            List<string> includes = LoadIncludeNames(destination);
            RegistrySnapshot after = LoadRegistry(userRoot);
            List<string> missingIncludes = new List<string>();
            foreach (string include in includes)
            {
                RegistryRow found;
                if (!after.TryFind(include, out found))
                {
                    missingIncludes.Add(include);
                }
            }

            List<string> warnings = new List<string>();
            foreach (string missing in missingIncludes)
            {
                warnings.Add("missing_include: Include '" + missing + "' from the imported Project is not registered locally; the import succeeded but the Include chain will be broken until it is present.");
            }

            // Rebuild vendor .NDX indexes immediately after extracting a .ctz
            // archive (which intentionally omits .NDX files) so Graphics Builder
            // and Studio can open the imported Project cleanly without "Get
            // Fields Info / Cannot open file" modals (e.g. activex.NDX).
            List<string> rebuiltIndexes = ProjectIndexHelper.RebuildMissingIndexesForDirectory(
                _context, projectName, destination, warnings);

            string backupId = BackupIdFromPath(backupPath);

            Dictionary<string, object> data = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "project_directory", destination },
                { "file_count", fileCount },
                { "stale_indexes_removed", staleIndexesRemoved },
                { "indexes_rebuilt", rebuiltIndexes.Cast<object>().ToList() },
                { "indexes_rebuilt_count", rebuiltIndexes.Count },
                { "includes", includes.Cast<object>().ToList() },
                { "missing_includes", missingIncludes.Cast<object>().ToList() },
                { "backup_id", backupId },
                { "backups", backupPath == null ? new List<object>() : new List<object> { backupPath } },
                { "operation_id", operationId },
                { "registry_row", registeredRow },
                { "warnings", warnings.Cast<object>().ToList() }
            };
            return ToolResult.Success(data, warnings);
        }

        // ------------------------------------------------------------------
        // Archive extraction (staging, guards, stale-index cleanup)
        // ------------------------------------------------------------------

        private sealed class ValidatedEntry
        {
            public ZipArchiveEntry Entry { get; set; }

            public string NormalizedName { get; set; }

            public bool IsDirectory { get; set; }
        }

        private int ExtractArchiveToStaging(string archiveFullPath, string projectName, string stagingDirectory, out int staleIndexesRemoved)
        {
            staleIndexesRemoved = 0;
            Directory.CreateDirectory(stagingDirectory);
            string stagingFullPath = CanonicalFullPath(stagingDirectory);
            int extractedFiles = 0;

            try
            {
                using (ZipArchive archive = ZipFile.OpenRead(archiveFullPath))
                {
                    List<ValidatedEntry> entries = new List<ValidatedEntry>();
                    long declaredTotal = 0;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string normalized;
                        bool isDirectory;
                        ValidateEntryName(entry.FullName, projectName, archiveFullPath, out normalized, out isDirectory);
                        entries.Add(new ValidatedEntry { Entry = entry, NormalizedName = normalized, IsDirectory = isDirectory });
                        declaredTotal += entry.Length;
                        if (declaredTotal < 0)
                        {
                            declaredTotal = long.MaxValue;
                        }
                    }

                    if (entries.Count > _maxArchiveEntries)
                    {
                        throw ArchiveValidation(
                            "Project archive has " + entries.Count + " entries, exceeding the limit of " + _maxArchiveEntries + "; import was refused.",
                            "archive_too_many_entries",
                            new Dictionary<string, object>
                            {
                                { "project_name", projectName },
                                { "archive_path", archiveFullPath },
                                { "entry_count", entries.Count },
                                { "max_entries", _maxArchiveEntries },
                                { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("The archive exceeds the maximum entry count.", "archive_path")) }
                            });
                    }

                    if (declaredTotal > _maxArchiveUncompressedBytes)
                    {
                        throw ArchiveValidation(
                            "Project archive declares " + declaredTotal + " uncompressed bytes, exceeding the limit of " + _maxArchiveUncompressedBytes + "; import was refused.",
                            "archive_too_large",
                            new Dictionary<string, object>
                            {
                                { "project_name", projectName },
                                { "archive_path", archiveFullPath },
                                { "declared_bytes", declaredTotal },
                                { "max_uncompressed_bytes", _maxArchiveUncompressedBytes },
                                { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("The archive exceeds the maximum uncompressed size.", "archive_path")) }
                            });
                    }

                    string wrapperPrefix = WrapperPrefix(entries);
                    HashSet<string> seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (ValidatedEntry validated in entries)
                    {
                        string effective = EffectiveRelativeName(validated.NormalizedName, wrapperPrefix);
                        if (!validated.IsDirectory && !seenNames.Add(effective))
                        {
                            throw EntryInvalid(projectName, archiveFullPath, validated.Entry.FullName, "duplicate_entry");
                        }
                    }

                    if (!HasCoreDbfAtRoot(entries, wrapperPrefix))
                    {
                        throw ArchiveValidation(
                            "Project archive does not contain a Citect Project structure (no INCLUDE.DBF, VARIABLE.DBF, PAGES.DBF, PARAM.DBF or CLUSTER.DBF at the archive root); import was refused.",
                            "archive_structure_invalid",
                            new Dictionary<string, object>
                            {
                                { "project_name", projectName },
                                { "archive_path", archiveFullPath },
                                { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("The archive is not a Citect Project archive (missing core DBF at root).", "archive_path")) }
                            });
                    }

                    long streamedTotal = 0;
                    byte[] buffer = new byte[81920];
                    foreach (ValidatedEntry validated in entries)
                    {
                        if (validated.IsDirectory
                            && !string.IsNullOrEmpty(wrapperPrefix)
                            && string.Equals(validated.NormalizedName + "/", wrapperPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string relative = EffectiveRelativeName(validated.NormalizedName, wrapperPrefix);
                        string destinationPath = CanonicalFullPath(Path.Combine(
                            stagingDirectory,
                            relative.Replace('/', Path.DirectorySeparatorChar)));
                        if (!string.Equals(destinationPath, stagingFullPath, StringComparison.OrdinalIgnoreCase)
                            && !destinationPath.StartsWith(stagingFullPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                            && !destinationPath.StartsWith(stagingFullPath + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        {
                            throw EntryInvalid(projectName, archiveFullPath, validated.Entry.FullName, "zip_slip");
                        }

                        if (validated.IsDirectory)
                        {
                            Directory.CreateDirectory(destinationPath);
                            continue;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath));
                        using (Stream source = validated.Entry.Open())
                        using (FileStream target = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            int read;
                            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                            {
                                streamedTotal += read;
                                if (streamedTotal > _maxArchiveUncompressedBytes)
                                {
                                    throw ArchiveValidation(
                                        "Project archive exceeded the maximum uncompressed size of " + _maxArchiveUncompressedBytes + " bytes while extracting; import was refused.",
                                        "archive_too_large",
                                        new Dictionary<string, object>
                                        {
                                            { "project_name", projectName },
                                            { "archive_path", archiveFullPath },
                                            { "max_uncompressed_bytes", _maxArchiveUncompressedBytes },
                                            { "entry", validated.Entry.FullName },
                                            { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("The archive exceeds the maximum uncompressed size.", "archive_path")) }
                                        });
                                }

                                target.Write(buffer, 0, read);
                            }
                        }

                        extractedFiles++;
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                throw ArchiveValidation(
                    "Project archive '" + archiveFullPath + "' is not a readable ZIP/.ctz archive: " + ex.Message,
                    "archive_invalid",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "archive_path", archiveFullPath },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(ex.Message, "archive_path")) }
                    });
            }

            foreach (string file in Directory.GetFiles(stagingDirectory, "*", SearchOption.AllDirectories))
            {
                if (string.Equals(Path.GetExtension(file), ".ndx", StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(file);
                    staleIndexesRemoved++;
                }
            }

            return extractedFiles - staleIndexesRemoved;
        }

        private static string WrapperPrefix(List<ValidatedEntry> entries)
        {
            List<ValidatedEntry> files = entries.Where(e => !e.IsDirectory).ToList();
            if (files.Count == 0)
            {
                return string.Empty;
            }

            if (files.Any(e => CoreDbfFileNames.Contains(Path.GetFileName(e.NormalizedName))
                && e.NormalizedName.IndexOf('/') < 0))
            {
                return string.Empty; // core DBF at the archive root: no wrapper
            }

            HashSet<string> firstSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ValidatedEntry file in files)
            {
                int slash = file.NormalizedName.IndexOf('/');
                if (slash <= 0)
                {
                    return string.Empty; // a root file alongside the wrapper: no clean strip
                }

                firstSegments.Add(file.NormalizedName.Substring(0, slash));
            }

            if (firstSegments.Count != 1)
            {
                return string.Empty;
            }

            string prefix = firstSegments.First() + "/";
            bool coreAfterStrip = files.Any(e => e.NormalizedName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && CoreDbfFileNames.Contains(Path.GetFileName(e.NormalizedName.Substring(prefix.Length)))
                && e.NormalizedName.Substring(prefix.Length).IndexOf('/') < 0);
            return coreAfterStrip ? prefix : string.Empty;
        }

        private static string EffectiveRelativeName(string normalizedName, string wrapperPrefix)
        {
            if (!string.IsNullOrEmpty(wrapperPrefix)
                && normalizedName.StartsWith(wrapperPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string stripped = normalizedName.Substring(wrapperPrefix.Length);
                if (stripped.Length > 0)
                {
                    return stripped;
                }
            }

            return normalizedName;
        }

        private static bool HasCoreDbfAtRoot(List<ValidatedEntry> entries, string wrapperPrefix)
        {
            foreach (ValidatedEntry entry in entries)
            {
                if (entry.IsDirectory)
                {
                    continue;
                }

                string effective = EffectiveRelativeName(entry.NormalizedName, wrapperPrefix);
                if (effective.IndexOf('/') < 0 && CoreDbfFileNames.Contains(effective))
                {
                    return true;
                }
            }

            return false;
        }

        private static void ValidateEntryName(string rawName, string projectName, string archiveFullPath, out string normalized, out bool isDirectory)
        {
            normalized = null;
            isDirectory = false;
            if (string.IsNullOrEmpty(rawName))
            {
                throw EntryInvalid(projectName, archiveFullPath, rawName, "empty_entry_name");
            }

            foreach (char c in rawName)
            {
                if (c < 32)
                {
                    throw EntryInvalid(projectName, archiveFullPath, rawName, "control_character");
                }
            }

            string replaced = rawName.Replace('\\', '/');
            isDirectory = replaced.EndsWith("/", StringComparison.Ordinal);
            string trimmed = isDirectory ? replaced.Substring(0, replaced.Length - 1) : replaced;

            if (trimmed.Length == 0
                || trimmed.StartsWith("/", StringComparison.Ordinal)
                || (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'))
            {
                throw EntryInvalid(projectName, archiveFullPath, rawName, "rooted_path");
            }

            string[] segments = trimmed.Split('/');
            string[] reserved = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
            foreach (string segment in segments)
            {
                if (segment.Length == 0 || segment == ".." || segment == ".")
                {
                    throw EntryInvalid(projectName, archiveFullPath, rawName, "zip_slip");
                }

                if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
                {
                    throw EntryInvalid(projectName, archiveFullPath, rawName, "invalid_segment");
                }

                foreach (char c in segment)
                {
                    if (Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0)
                    {
                        throw EntryInvalid(projectName, archiveFullPath, rawName, "invalid_character");
                    }
                }

                string stem = segment.Split('.')[0].Trim();
                foreach (string candidate in reserved)
                {
                    if (string.Equals(stem, candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        throw EntryInvalid(projectName, archiveFullPath, rawName, "reserved_name");
                    }
                }
            }

            normalized = trimmed;
        }

        private static ToolException EntryInvalid(string projectName, string archiveFullPath, string entryName, string reason)
        {
            return ArchiveValidation(
                "Project archive entry '" + entryName + "' is unsafe or invalid (" + reason + "); import was refused.",
                "archive_entry_invalid",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "archive_path", archiveFullPath },
                    { "entry", entryName },
                    { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Unsafe archive entry: " + entryName, "archive_path")) }
                });
        }

        /// <summary>
        /// Restamp the imported Project's PROJECT.CIT internal name to
        /// the new Project name (Issue #83). No-op when the archive
        /// carries no PROJECT.CIT or its internal name already matches;
        /// an unreadable/unstampable CIT fails the import validation,
        /// and the caller's rollback removes the created destination.
        /// </summary>
        private static void StampImportedProjectCit(string destination, string projectName, string archiveFullPath)
        {
            string citPath = ProjectCitReader.FindProjectCit(destination);
            if (citPath == null)
            {
                return;
            }

            try
            {
                byte[] original = File.ReadAllBytes(citPath);
                string current = ProjectCitReader.ReadInternalName(original);
                if (string.Equals(current, projectName, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                byte[] stamped = ProjectCitReader.StampInternalName(original, projectName);
                File.WriteAllBytes(citPath, stamped);
                string verified = ProjectCitReader.TryReadInternalName(destination);
                if (!string.Equals(verified, projectName, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ProjectCitFormatException(
                        "PROJECT.CIT internal-name stamp could not be verified after writing (read back '"
                        + (verified ?? "(null)") + "').");
                }
            }
            catch (ProjectCitFormatException ex)
            {
                throw ArchiveValidation(
                    "Imported Project PROJECT.CIT could not be restamped to '" + projectName + "': " + ex.Message,
                    "project_cit_stamp_failed",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "archive_path", archiveFullPath },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(ex.Message, "archive_path")) }
                    });
            }
            catch (IOException ex)
            {
                throw ArchiveValidation(
                    "Imported Project PROJECT.CIT could not be read/written for restamping: " + ex.Message,
                    "project_cit_stamp_failed",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "archive_path", archiveFullPath },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(ex.Message, "archive_path")) }
                    });
            }
        }

        private static ToolException ArchiveValidation(string message, string reason, Dictionary<string, object> details)
        {
            Dictionary<string, object> full = new Dictionary<string, object>(details);
            full["reason"] = reason;
            return new ToolException(ToolErrorCode.ValidationFailed, message, full);
        }

        // ------------------------------------------------------------------
        // Export helpers
        // ------------------------------------------------------------------

        private sealed class ExportFile
        {
            public string FullPath { get; set; }

            public string RelativePath { get; set; }
        }

        private static List<ExportFile> EnumerateProjectFiles(string canonicalSource)
        {
            List<ExportFile> files = new List<ExportFile>();
            foreach (string file in Directory.GetFiles(canonicalSource, "*", SearchOption.AllDirectories))
            {
                string full = CanonicalFullPath(file);
                string relative = full.Substring(canonicalSource.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                relative = relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
                files.Add(new ExportFile { FullPath = full, RelativePath = relative });
            }

            files.Sort(delegate (ExportFile left, ExportFile right)
            {
                int byRelative = string.Compare(left.RelativePath, right.RelativePath, StringComparison.OrdinalIgnoreCase);
                return byRelative != 0 ? byRelative : string.Compare(left.RelativePath, right.RelativePath, StringComparison.Ordinal);
            });
            return files;
        }

        private static bool IsExcludedFromExport(string fullPath)
        {
            // Issue #83 amendment: errlog.dbf deliberately stays in the
            // archive (see class summary) — CtCmp32 requires its
            // presence and otherwise exits hollow with no diagnostics.
            string fileName = Path.GetFileName(fullPath);
            string extension = Path.GetExtension(fileName);
            return extension != null && ExcludedExtensions.Contains(extension);
        }

        private static string ComputeSha256Hex(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                StringBuilder builder = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash)
                {
                    builder.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        private static string BackupIdFromPath(string backupPath)
        {
            if (string.IsNullOrWhiteSpace(backupPath))
            {
                return null;
            }

            string fileName = Path.GetFileName(backupPath);
            return fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
                ? fileName.Substring(0, fileName.Length - ".bak".Length)
                : fileName;
        }

        // ------------------------------------------------------------------
        // Registry loading / description (mirrors ProjectEngineeringService)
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

        private Dictionary<string, object> DescribeRegistryRow(RegistryRow row, RegistrySnapshot registry, string userRoot, bool existsOnDisk)
        {
            SystemProjectClassification hitKind = SystemProjectClassifier.Classify(row.Name);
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
                { "classifier_hit", hitKind == SystemProjectClassification.ShippedName ? "shipped_name" : hitKind == SystemProjectClassification.IncludeSuffix ? "include_suffix" : null },
                { "classifier_reason", hitKind == SystemProjectClassification.UserProject ? "Not classified as a System Project." : hitKind == SystemProjectClassification.ShippedName ? "Name is in the frozen shipped System Project set (case-insensitive)." : "Name ends with _Include (fail-closed suffix rule)." }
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

        private List<string> LoadIncludeNames(string projectDirectory)
        {
            List<string> names = new List<string>();
            try
            {
                string filePath = FindFileCaseInsensitive(projectDirectory, IncludeDbfFileName);
                if (filePath == null)
                {
                    return names;
                }

                DbfTableFile table = DbfTableFile.ReadFromFile(filePath);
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
            }
            catch (Exception)
            {
                // Includes are a best-effort summary on both export and
                // import; an unreadable INCLUDE.DBF reads as empty.
            }

            return names;
        }

        // ------------------------------------------------------------------
        // New-project validation / registry writes (mirrors create_project)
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

            if (string.Equals(name.Trim(), ProjectEngineeringService.RegistryLockKey, StringComparison.OrdinalIgnoreCase))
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
                    "Argument 'project_name' is not a legal Citect Project name; no Project was imported.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "issues", issues }
                    }));
            }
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

        private Dictionary<string, object> BuildNewRegistryRowValues(RegistrySnapshot registry, string projectName, string destination, string title)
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
                { "TITLE", title },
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
                    "One or more registry values exceed their MASTER.DBF width in system ANSI encoding; no Project was imported.",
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
                    "The new registry row failed validation; no Project was imported.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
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
                        "The destination path exceeds the MASTER.DBF PATH field width; no Project was imported.",
                        new Dictionary<string, object>
                        {
                            { "project_name", projectName },
                            { "destination", destination },
                            { "dbf_file", registry.ActualMasterFileName },
                            { "issues", new List<object> { issue } }
                        });
                }

                throw TopologyToolArguments.Validation(
                    "The destination path cannot be encoded in system ANSI for MASTER.DBF; no Project was imported.",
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
                "A Project named '" + projectName + "' already exists (brand-new import refused).",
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
        // Guards and locks (mirrors ProjectEngineeringService)
        // ------------------------------------------------------------------

        private void RequireHost()
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Project archive tools require a host environment, which is not configured.");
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
                    "Project archive write tools require a host environment, which is not configured.");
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
                    "Project archive write tools require a host environment, which is not configured.");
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
            ProjectWriteLock writeLock = ProjectWriteLock.TryAcquire(ResolveLocksDirectory(), ProjectEngineeringService.RegistryLockKey, out owner);
            if (writeLock == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "The CitechMCP project registry (MASTER.DBF) is being written by another CitechMCP process (registry write lock held).",
                    new Dictionary<string, object>
                    {
                        { "reason", "registry_write_lock_held" },
                        { "lock_key", ProjectEngineeringService.RegistryLockKey },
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

        // ------------------------------------------------------------------
        // Backup, atomic write, index invalidation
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
                DeleteFileQuietly(tempPath);
            }
        }

        private void DeleteStaleMasterIndex(string directory, string actualFileName)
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
                LogWarning("Rollback delete of just-imported Project directory failed: " + ex.Message);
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

        private static void DeleteFileQuietly(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception)
            {
                // Best-effort temp cleanup.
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
                    "Project archive tools require a host environment, which is not configured.");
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

        private static string CanonicalFullPath(string path, string field = "path")
        {
            try
            {
                string full = Path.GetFullPath(path);
                return TrimTrailingSeparators(full);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                throw ArchiveValidation(
                    "Argument '" + field + "' is not a valid file path: " + ex.Message,
                    "invalid_path",
                    new Dictionary<string, object>
                    {
                        { field, path },
                        { "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue("Invalid file path: " + ex.Message, field)) }
                    });
            }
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
    }
}
