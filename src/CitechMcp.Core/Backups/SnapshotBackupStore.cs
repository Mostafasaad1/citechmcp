using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace CitechMcp.Core.Backups
{
    /// <summary>One parsed <b>Snapshot Backup</b> file found by scanning a backup scope.</summary>
    internal sealed class SnapshotBackupEntry
    {
        public SnapshotBackupEntry(
            string backupId,
            string operationId,
            string kind,
            string sourceName,
            DateTime timestamp,
            long sizeBytes,
            string fileName,
            string filePath,
            bool inPagesDirectory)
        {
            BackupId = backupId;
            OperationId = operationId;
            Kind = kind;
            SourceName = sourceName;
            Timestamp = timestamp;
            SizeBytes = sizeBytes;
            FileName = fileName;
            FilePath = filePath;
            InPagesDirectory = inPagesDirectory;
        }

        /// <summary>Filename without the trailing <c>.bak</c>; the restore handle.</summary>
        public string BackupId { get; }

        /// <summary>
        /// Operation token recoverable from disk: the 8-character token segment
        /// of the #5 naming scheme. The full operation GUID only ever existed
        /// in the write call's result, never in a filename.
        /// </summary>
        public string OperationId { get; }

        /// <summary><c>table</c> or <c>page</c>.</summary>
        public string Kind { get; }

        /// <summary>Original source filename (for example <c>cluster.DBF</c> or <c>Home.ctg</c>).</summary>
        public string SourceName { get; }

        /// <summary>Timestamp parsed from the filename (local time encoded by the writer).</summary>
        public DateTime Timestamp { get; }

        public long SizeBytes { get; }

        public string FileName { get; }

        public string FilePath { get; }

        public bool InPagesDirectory { get; }
    }

    /// <summary>
    /// Shared <b>Snapshot Backup</b> naming, scanning, retention, and copying
    /// rules (ticket #13): the #5 scheme
    /// <c>&lt;sourceFile&gt;.yyyyMMdd-HHmmssfff.&lt;operationId8&gt;[-N].bak</c>
    /// under <c>backups\&lt;projectKey&gt;\</c> for tables and
    /// <c>backups\&lt;projectKey&gt;\pages\</c> for <b>Graphics Pages</b>
    /// (<c>&lt;pageStem&gt;.ctg.&lt;timestamp&gt;.&lt;operationId8&gt;[-N].bak</c>),
    /// keeping the newest 20 snapshots per source file per folder.
    /// </summary>
    internal static class SnapshotBackupStore
    {
        public const string PagesDirectoryName = "pages";
        public const string TableKind = "table";
        public const string PageKind = "page";
        public const int RetentionPerSourceFile = 20;

        private const string TimestampFormat = "yyyyMMdd-HHmmssfff";

        /// <summary>Copies one source file into a backup directory under the #5 naming scheme, resolving collisions with <c>-N</c> suffixes.</summary>
        public static string CopySnapshot(string sourceFilePath, string backupDirectory, string actualFileName, string operationId, string operationTimestamp)
        {
            Directory.CreateDirectory(backupDirectory);
            string operationToken = operationId.Length >= 8 ? operationId.Substring(0, 8) : operationId;
            string destination = Path.Combine(
                backupDirectory,
                actualFileName + "." + operationTimestamp + "." + operationToken + ".bak");
            int suffix = 2;
            string candidate = destination;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(
                    backupDirectory,
                    actualFileName + "." + operationTimestamp + "." + operationToken + "-" + suffix + ".bak");
                suffix++;
            }

            File.Copy(sourceFilePath, candidate);
            return candidate;
        }

        /// <summary>
        /// Scans one backup scope: the top level of
        /// <c>backups\&lt;projectKey&gt;\</c> plus <c>pages\</c> recursively.
        /// Unparseable files are ignored. Entries come back newest first
        /// (parsed timestamp descending, then filename descending).
        /// </summary>
        public static List<SnapshotBackupEntry> Scan(string backupsRoot, string projectKey)
        {
            var entries = new List<SnapshotBackupEntry>();
            if (string.IsNullOrWhiteSpace(backupsRoot) || string.IsNullOrWhiteSpace(projectKey))
            {
                return entries;
            }

            string scopeDirectory = Path.Combine(backupsRoot, projectKey.Trim());
            AddScannedFiles(entries, scopeDirectory, inPagesDirectory: false, recursive: false);
            AddScannedFiles(entries, Path.Combine(scopeDirectory, PagesDirectoryName), inPagesDirectory: true, recursive: true);

            entries.Sort(delegate (SnapshotBackupEntry left, SnapshotBackupEntry right)
            {
                int byTimestamp = right.Timestamp.CompareTo(left.Timestamp);
                if (byTimestamp != 0)
                {
                    return byTimestamp;
                }

                int byName = string.Compare(right.FileName, left.FileName, StringComparison.OrdinalIgnoreCase);
                if (byName != 0)
                {
                    return byName;
                }

                return string.Compare(right.FileName, left.FileName, StringComparison.Ordinal);
            });
            return entries;
        }

        /// <summary>
        /// Keeps only the newest <see cref="RetentionPerSourceFile"/> snapshots
        /// of one source file in one backup folder (parsed timestamp descending,
        /// then filename descending). Best-effort: a file that cannot be deleted
        /// is left in place rather than failing the write that took the snapshot.
        /// </summary>
        public static void PruneSource(string backupDirectory, string sourceName)
        {
            if (string.IsNullOrWhiteSpace(backupDirectory) || string.IsNullOrWhiteSpace(sourceName))
            {
                return;
            }

            try
            {
                if (!Directory.Exists(backupDirectory))
                {
                    return;
                }

                bool inPages = string.Equals(
                    Path.GetFileName(backupDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                    PagesDirectoryName,
                    StringComparison.OrdinalIgnoreCase);

                var group = new List<SnapshotBackupEntry>();
                foreach (string file in Directory.GetFiles(backupDirectory))
                {
                    SnapshotBackupEntry entry = ParseFile(file, inPages);
                    if (entry != null && string.Equals(entry.SourceName, sourceName, StringComparison.OrdinalIgnoreCase))
                    {
                        group.Add(entry);
                    }
                }

                group.Sort(delegate (SnapshotBackupEntry left, SnapshotBackupEntry right)
                {
                    int byTimestamp = right.Timestamp.CompareTo(left.Timestamp);
                    if (byTimestamp != 0)
                    {
                        return byTimestamp;
                    }

                    int byName = string.Compare(right.FileName, left.FileName, StringComparison.OrdinalIgnoreCase);
                    if (byName != 0)
                    {
                        return byName;
                    }

                    return string.Compare(right.FileName, left.FileName, StringComparison.Ordinal);
                });

                for (int i = RetentionPerSourceFile; i < group.Count; i++)
                {
                    try
                    {
                        File.Delete(group[i].FilePath);
                    }
                    catch (Exception)
                    {
                        // Best-effort retention; the newest 20 are unaffected.
                    }
                }
            }
            catch (Exception)
            {
                // Retention must never fail the mutating call that took the snapshot.
            }
        }

        /// <summary>Prunes every named source file in one backup folder (distinct, case-insensitive).</summary>
        public static void PruneSources(string backupDirectory, IEnumerable<string> sourceNames)
        {
            if (sourceNames == null)
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string sourceName in sourceNames)
            {
                if (!string.IsNullOrWhiteSpace(sourceName) && seen.Add(sourceName))
                {
                    PruneSource(backupDirectory, sourceName);
                }
            }
        }

        /// <summary>ISO-8601-ish rendering of a filename timestamp (<c>yyyy-MM-ddTHH:mm:ss.fff</c>, no offset: the writer encodes local time).</summary>
        public static string FormatTimestamp(DateTime timestamp)
        {
            return timestamp.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture);
        }

        private static void AddScannedFiles(List<SnapshotBackupEntry> entries, string directory, bool inPagesDirectory, bool recursive)
        {
            try
            {
                if (!Directory.Exists(directory))
                {
                    return;
                }

                IEnumerable<string> files = recursive
                    ? Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                    : Directory.GetFiles(directory);
                foreach (string file in files)
                {
                    SnapshotBackupEntry entry = ParseFile(file, inPagesDirectory);
                    if (entry != null)
                    {
                        entries.Add(entry);
                    }
                }
            }
            catch (Exception)
            {
                // An unreadable scope/folder contributes no entries rather than failing a listing.
            }
        }

        private static SnapshotBackupEntry ParseFile(string filePath, bool inPagesDirectory)
        {
            string fileName = Path.GetFileName(filePath);
            string sourceName;
            string operationToken;
            DateTime timestamp;
            if (!TryParseFileName(fileName, out sourceName, out operationToken, out timestamp))
            {
                return null;
            }

            string kind = inPagesDirectory || string.Equals(Path.GetExtension(sourceName), ".ctg", StringComparison.OrdinalIgnoreCase)
                ? PageKind
                : TableKind;

            long size = 0;
            try
            {
                size = new FileInfo(filePath).Length;
            }
            catch (Exception)
            {
                size = 0;
            }

            return new SnapshotBackupEntry(
                fileName.Substring(0, fileName.Length - ".bak".Length),
                operationToken,
                kind,
                sourceName,
                timestamp,
                size,
                fileName,
                filePath,
                inPagesDirectory);
        }

        /// <summary>
        /// Parses the #5 naming scheme from the right:
        /// <c>&lt;source&gt;.&lt;yyyyMMdd-HHmmssfff&gt;.&lt;operation8&gt;[-N].bak</c>.
        /// Returns false for anything that does not match exactly.
        /// </summary>
        private static bool TryParseFileName(string fileName, out string sourceName, out string operationToken, out DateTime timestamp)
        {
            sourceName = null;
            operationToken = null;
            timestamp = default(DateTime);

            if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string stem = fileName.Substring(0, fileName.Length - ".bak".Length);
            int operationDot = stem.LastIndexOf('.');
            if (operationDot <= 0)
            {
                return false;
            }

            string operationSegment = stem.Substring(operationDot + 1);
            if (!TryParseOperationSegment(operationSegment, out operationToken))
            {
                return false;
            }

            string prefix = stem.Substring(0, operationDot);
            int timestampDot = prefix.LastIndexOf('.');
            if (timestampDot <= 0)
            {
                return false;
            }

            string timestampSegment = prefix.Substring(timestampDot + 1);
            if (!DateTime.TryParseExact(timestampSegment, TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp))
            {
                return false;
            }

            sourceName = prefix.Substring(0, timestampDot);
            if (string.IsNullOrWhiteSpace(sourceName)
                || sourceName.EndsWith(".", StringComparison.Ordinal)
                || sourceName == "."
                || sourceName == ".."
                || sourceName.IndexOf('\\') >= 0
                || sourceName.IndexOf('/') >= 0
                || sourceName.IndexOf(':') >= 0)
            {
                return false;
            }

            string extension = Path.GetExtension(sourceName);
            return !string.IsNullOrEmpty(extension) && extension.Length > 1;
        }

        private static bool TryParseOperationSegment(string segment, out string operationToken)
        {
            operationToken = null;
            if (string.IsNullOrEmpty(segment))
            {
                return false;
            }

            string tokenPart = segment;
            int dash = segment.IndexOf('-');
            if (dash >= 0)
            {
                tokenPart = segment.Substring(0, dash);
                string suffix = segment.Substring(dash + 1);
                if (suffix.Length == 0 || suffix.IndexOf('-') >= 0)
                {
                    return false;
                }

                foreach (char c in suffix)
                {
                    if (!char.IsDigit(c))
                    {
                        return false;
                    }
                }
            }

            if (tokenPart.Length != 8)
            {
                return false;
            }

            foreach (char c in tokenPart)
            {
                if (!char.IsLetterOrDigit(c))
                {
                    return false;
                }
            }

            operationToken = tokenPart;
            return true;
        }
    }
}
