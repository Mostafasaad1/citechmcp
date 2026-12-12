using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Build
{
    /// <summary>
    /// Reads Citect SCADA 2018 compiler diagnostics from <c>Errlog.dbf</c>
    /// in the target Project directory using <see cref="DbfTableFile"/>.
    ///
    /// Why this exists (ADR 0010): Graphics Builder's <c>ProjectCompile()</c>
    /// COM call returns <c>S_OK</c> as soon as compilation is dispatched,
    /// even when the project contains compile errors, and in Citect SCADA
    /// 2018 R2 compile messages are rendered inside Citect Studio (WPF)
    /// rather than a Win32 window owned by <c>CtDraw32.exe</c>. The Citect
    /// compiler (<c>CtCmp32.exe</c>) persists structured compile messages
    /// into <c>Errlog.dbf</c>.
    /// </summary>
    public static class ErrlogDbfReader
    {
        // Citect SCADA 2018 R2 verified columns (live probe 2026-12-11):
        // E_TYPE, E_REC, E_PAGE, E_FIELD, E_TABLE, E_ERROR, E_CONTEXT, E_TAG.
        private static readonly string[] TypeColumns = { "E_TYPE", "TYPE", "SEVERITY", "ERR_TYPE", "LEVEL" };
        private static readonly string[] CodeColumns = { "CODE", "ERR_CODE", "ERROR_CODE", "ERRNO", "NUMBER" };
        private static readonly string[] TableColumns = { "E_TABLE", "TABLE", "FILE", "DBF", "SOURCE" };
        private static readonly string[] RecordColumns = { "E_TAG", "E_REC", "NAME", "RECORD", "TAG", "OBJECT", "REC" };
        private static readonly string[] FieldColumns = { "E_FIELD", "FIELD", "COLUMN" };
        private static readonly string[] MessageColumns = { "E_ERROR", "ERROR", "MESSAGE", "ERR_MSG", "DESC", "DESCRIPTION", "TEXT" };
        private static readonly string[] ContextColumns = { "E_CONTEXT", "CONTEXT", "LINE", "DETAIL", "DETAILS" };
        private static readonly string[] PageColumns = { "E_PAGE", "PAGE" };

        private static readonly Regex CodePattern =
            new Regex(@"\b([EWF]\d{2,5})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CiLinePattern =
            new Regex(@"Line\[(\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Locates <c>Errlog.dbf</c> (case-insensitive) inside
        /// <paramref name="projectDirectory"/>, or returns null if absent.
        /// </summary>
        public static string FindErrlogPath(string projectDirectory)
        {
            if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
            {
                return null;
            }

            foreach (string file in Directory.GetFiles(projectDirectory))
            {
                if (string.Equals(Path.GetFileName(file), "errlog.dbf", StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        /// <summary>
        /// Returns the UTC last-write timestamp of <c>Errlog.dbf</c> if
        /// present, or null when absent.
        /// </summary>
        public static DateTime? TryGetLastWriteUtc(string projectDirectory)
        {
            string path = FindErrlogPath(projectDirectory);
            if (path == null)
            {
                return null;
            }

            try
            {
                return File.GetLastWriteTimeUtc(path);
            }
            catch (IOException)
            {
                return null;
            }
        }

        /// <summary>
        /// Reads live (non-deleted) compile diagnostics from
        /// <c>Errlog.dbf</c> when present. If
        /// <paramref name="preCompileWriteUtc"/> is supplied and the file's
        /// last-write timestamp did not advance (and is older), returns an
        /// empty list so stale diagnostics from an earlier run are not
        /// re-reported as fresh compile errors.
        /// </summary>
        public static List<CompileDiagnostic> ReadDiagnostics(
            string projectDirectory,
            DateTime? preCompileWriteUtc,
            out string rawSummary)
        {
            rawSummary = string.Empty;
            var diagnostics = new List<CompileDiagnostic>();

            string path = FindErrlogPath(projectDirectory);
            if (path == null)
            {
                return diagnostics;
            }

            if (preCompileWriteUtc.HasValue)
            {
                try
                {
                    DateTime currentWriteUtc = File.GetLastWriteTimeUtc(path);
                    if (currentWriteUtc <= preCompileWriteUtc.Value)
                    {
                        return diagnostics;
                    }
                }
                catch (IOException)
                {
                    return diagnostics;
                }
            }

            DbfTableFile table;
            try
            {
                table = DbfTableFile.ReadFromFile(path);
            }
            catch (Exception)
            {
                return diagnostics;
            }

            var rawLines = new List<string>();
            foreach (DbfRecord record in table.Records)
            {
                if (record == null || record.IsDeleted || record.Values == null)
                {
                    continue;
                }

                CompileDiagnostic diagnostic = MapRecord(record.Values);
                if (diagnostic == null)
                {
                    continue;
                }

                diagnostics.Add(diagnostic);
                rawLines.Add(FormatRawLine(diagnostic));
            }

            rawSummary = string.Join(global::System.Environment.NewLine, rawLines.ToArray());
            return diagnostics;
        }

        /// <summary>
        /// True when at least one diagnostic represents a compile-blocking
        /// error or fatal failure (warnings alone do not fail compilation).
        /// </summary>
        public static bool HasBlockingErrors(IReadOnlyList<CompileDiagnostic> diagnostics)
        {
            if (diagnostics == null || diagnostics.Count == 0)
            {
                return false;
            }

            foreach (CompileDiagnostic diagnostic in diagnostics)
            {
                if (diagnostic == null)
                {
                    continue;
                }

                string severity = (diagnostic.Severity ?? string.Empty).Trim();
                if (string.Equals(severity, "WARNING", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(severity, "WARN", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(severity, "INFO", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (string.Equals(severity, "ERROR", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(severity, "FATAL", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                // Unknown/empty severity: treat E*/F* codes or non-warning messages as errors.
                string code = (diagnostic.Code ?? string.Empty).Trim();
                if (code.StartsWith("W", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(diagnostic.Message))
                {
                    return true;
                }
            }

            return false;
        }

        private static CompileDiagnostic MapRecord(Dictionary<string, object> values)
        {
            string severity = NormalizeSeverity(FirstNonEmpty(values, TypeColumns));
            string code = FirstNonEmpty(values, CodeColumns);
            string table = FirstNonEmpty(values, TableColumns);
            string record = FirstNonEmpty(values, RecordColumns);
            string field = FirstNonEmpty(values, FieldColumns);
            string message = FirstNonEmpty(values, MessageColumns);
            string context = FirstNonEmpty(values, ContextColumns);

            // Cicode compile diagnostics (ticket #23, live shape proven in
            // ticket #24 Lane E / ADR 0015): E_TABLE carries the full .ci
            // path, E_PAGE the file stem, E_REC is always '0', and the line
            // number lives inside E_CONTEXT as "Line[<n>]: ...". Surface the
            // .ci filename as the diagnostic table and parse the line from
            // E_CONTEXT; E_REC is only a fallback (and a literal "0" is the
            // no-line sentinel, never a record). The FATAL "Cannot compile
            // all functions (F4028)" row has an empty E_TABLE with the stem
            // in E_PAGE — recover "<stem>.ci" for that shape only.
            string eTable = FirstNonEmpty(values, new[] { "E_TABLE" });
            string ePage = FirstNonEmpty(values, PageColumns);
            string eRec = FirstNonEmpty(values, new[] { "E_REC" });
            string cicodeFile = null;
            bool cicodeFromPage = false;
            if (EndsWithCi(eTable))
            {
                cicodeFile = eTable;
            }
            else if (EndsWithCi(ePage))
            {
                cicodeFile = ePage;
                cicodeFromPage = true;
            }
            else if (string.IsNullOrWhiteSpace(table)
                && !string.IsNullOrWhiteSpace(ePage)
                && message != null
                && message.IndexOf("F4028", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                cicodeFile = ePage + ".ci";
                cicodeFromPage = true;
            }

            if (cicodeFile != null)
            {
                table = cicodeFile;
                string lineFromContext = null;
                if (!string.IsNullOrWhiteSpace(context))
                {
                    Match lineMatch = CiLinePattern.Match(context);
                    if (lineMatch.Success)
                    {
                        lineFromContext = lineMatch.Groups[1].Value;
                    }
                }

                if (lineFromContext != null)
                {
                    record = lineFromContext;
                }
                else if (!string.IsNullOrWhiteSpace(eRec) && !string.Equals(eRec, "0", StringComparison.Ordinal))
                {
                    record = eRec;
                }
            }

            if (string.IsNullOrWhiteSpace(context))
            {
                // When E_PAGE was consumed as the .ci table, do not repeat
                // it as the context fallback.
                context = cicodeFromPage ? null : FirstNonEmpty(values, PageColumns);
            }

            // Fallback when Errlog.dbf uses unexpected column names: preserve every non-empty cell.
            if (string.IsNullOrWhiteSpace(message))
            {
                var nonEmptyCells = new List<string>();
                foreach (KeyValuePair<string, object> pair in values)
                {
                    string cell = ConvertToTrimmedString(pair.Value);
                    if (!string.IsNullOrEmpty(cell))
                    {
                        nonEmptyCells.Add(pair.Key + "=" + cell);
                    }
                }

                if (nonEmptyCells.Count == 0)
                {
                    return null;
                }

                message = string.Join(" | ", nonEmptyCells.ToArray());
            }

            if (string.IsNullOrWhiteSpace(code) && !string.IsNullOrWhiteSpace(message))
            {
                Match match = CodePattern.Match(message);
                if (match.Success)
                {
                    code = match.Groups[1].Value.ToUpperInvariant();
                }
            }

            if (string.IsNullOrWhiteSpace(severity) && !string.IsNullOrWhiteSpace(code))
            {
                if (code.StartsWith("F", StringComparison.OrdinalIgnoreCase)) severity = "FATAL";
                else if (code.StartsWith("W", StringComparison.OrdinalIgnoreCase)) severity = "WARNING";
                else if (code.StartsWith("E", StringComparison.OrdinalIgnoreCase)) severity = "ERROR";
            }

            return new CompileDiagnostic
            {
                Severity = severity,
                Code = string.IsNullOrWhiteSpace(code) ? null : code.ToUpperInvariant(),
                Table = table,
                Record = record,
                Field = field,
                Message = message,
                Context = context
            };
        }

        private static bool EndsWithCi(string value)
        {
            return !string.IsNullOrWhiteSpace(value)
                && value.Trim().EndsWith(".ci", StringComparison.OrdinalIgnoreCase);
        }

        private static string FirstNonEmpty(Dictionary<string, object> values, string[] candidates)
        {
            foreach (string candidate in candidates)
            {
                foreach (KeyValuePair<string, object> pair in values)
                {
                    if (string.Equals(pair.Key, candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        string text = ConvertToTrimmedString(pair.Value);
                        if (!string.IsNullOrEmpty(text))
                        {
                            return text;
                        }
                    }
                }
            }

            return null;
        }

        private static string ConvertToTrimmedString(object value)
        {
            if (value == null)
            {
                return null;
            }

            string text = Convert.ToString(value);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        private static string NormalizeSeverity(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            string upper = raw.Trim().ToUpperInvariant();
            if (upper == "W" || upper == "WARN" || upper == "WARNING") return "WARNING";
            if (upper == "F" || upper == "FATAL") return "FATAL";
            if (upper == "E" || upper == "ERR" || upper == "ERROR") return "ERROR";
            return upper;
        }

        private static string FormatRawLine(CompileDiagnostic d)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(d.Severity)) sb.Append(d.Severity).Append('|');
            sb.Append(d.Record ?? string.Empty).Append('|');
            sb.Append(d.Field ?? string.Empty).Append('|');
            sb.Append(d.Table ?? string.Empty).Append('|');
            if (!string.IsNullOrWhiteSpace(d.Code)) sb.Append(d.Code).Append(' ');
            sb.Append(d.Message ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(d.Context)) sb.Append(" {").Append(d.Context).Append('}');
            return sb.ToString();
        }
    }
}
