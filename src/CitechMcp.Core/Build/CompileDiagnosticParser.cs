using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Build
{
    /// <summary>
    /// Tolerant parser from raw compile text into <b>Compile Diagnostic</b>
    /// records. The documented Compile Messages fields (installed Citect
    /// SCADA 2018 help, <c>Compile_Messages.html</c>) are Type
    /// (<c>ERROR</c>/<c>FATAL</c>/<c>WARNING</c>), Name, Field, Table,
    /// Error, and Context (enclosed in braces <c>{...}</c>); the Error text
    /// carries a code such as <c>E2001</c> (<c>Compile_Error_Messages.html</c>),
    /// <c>W1001</c> (<c>Compile_Warning_Messages.html</c>), or <c>F4001</c>
    /// (<c>Compile_Fatal_Messages.html</c>).
    ///
    /// No COM member returns compile text (ADR 0007): raw text arrives
    /// best-effort from <c>EXCEPINFO</c> on failure or the Compile Errors
    /// window, in an unproven exact layout, so the parser is deliberately
    /// tolerant and layered:
    /// <list type="number">
    /// <item>Delimited lines (<c>|</c>, tab, or <c>;</c>) with at least
    /// four fields in the documented order (Type|Name|Field|Table|Error),
    /// the same order without a Type field, or the legacy skeleton order
    /// (Code|Table|Field|Record|Error) when the first field is a code.</item>
    /// <item>Whitespace/tabular lines in documented order
    /// (Type Name Field Table Error...), or Name Field Table Code... when
    /// the fourth token is the code.</item>
    /// <item>Message-only fallback: the whole trimmed line stays the
    /// <see cref="CompileDiagnostic.Message"/> (nothing is dropped; the raw
    /// text is always preserved by callers alongside the diagnostics), with
    /// Severity/Code/Context still extracted opportunistically when
    /// evidenced by a leading Type token, an <c>E</c>/<c>W</c>/<c>F</c> code,
    /// or a braced context segment.</item>
    /// </list>
    /// A leading code token is stripped from a structured Error message
    /// (it is carried separately in <see cref="CompileDiagnostic.Code"/>).
    /// </summary>
    public static class CompileDiagnosticParser
    {
        private static readonly Regex CodePattern =
            new Regex(@"\b([EWF]\d{2,5})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex WholeCodePattern =
            new Regex(@"^[EWF]\d{2,5}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ContextPattern =
            new Regex(@"\{([^{}]+)\}", RegexOptions.Compiled);

        private static readonly Regex LeadingTypePattern =
            new Regex(@"^(ERROR|WARNING|FATAL|WARN)\b[:\s]*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex WhitespacePattern =
            new Regex(@"\s+", RegexOptions.Compiled);

        /// <summary>
        /// Parses raw compile text (any line endings) into diagnostics.
        /// Null/empty/whitespace-only input yields an empty list. Every
        /// non-empty line yields exactly one diagnostic.
        /// </summary>
        public static List<CompileDiagnostic> Parse(string rawOutput)
        {
            var diagnostics = new List<CompileDiagnostic>();
            if (string.IsNullOrWhiteSpace(rawOutput))
            {
                return diagnostics;
            }

            foreach (string rawLine in rawOutput.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
            {
                string line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                diagnostics.Add(ParseLine(line));
            }

            return diagnostics;
        }

        private static CompileDiagnostic ParseLine(string line)
        {
            var diagnostic = new CompileDiagnostic { Message = line };
            string work = line;

            // Context: the last braced {...} segment (documented trailing
            // location); remove it from the working copy only.
            MatchCollection contexts = ContextPattern.Matches(work);
            if (contexts.Count > 0)
            {
                Match last = contexts[contexts.Count - 1];
                string context = last.Groups[1].Value.Trim();
                if (context.Length > 0)
                {
                    diagnostic.Context = context;
                }

                work = (work.Substring(0, last.Index) + " " + work.Substring(last.Index + last.Length)).Trim();
            }

            Match codeMatch = CodePattern.Match(work);
            if (codeMatch.Success)
            {
                diagnostic.Code = codeMatch.Groups[1].Value.ToUpperInvariant();
            }

            Match leadingType = LeadingTypePattern.Match(work);
            if (leadingType.Success)
            {
                diagnostic.Severity = NormalizeType(leadingType.Groups[1].Value);
            }

            if (TryParseDelimited(work, diagnostic, line))
            {
                return Finish(diagnostic);
            }

            if (TryParseTabular(work, diagnostic))
            {
                return Finish(diagnostic);
            }

            // Message-only fallback: Message stays the whole line.
            return Finish(diagnostic);
        }

        private static CompileDiagnostic Finish(CompileDiagnostic diagnostic)
        {
            if (string.IsNullOrWhiteSpace(diagnostic.Severity) && !string.IsNullOrWhiteSpace(diagnostic.Code))
            {
                diagnostic.Severity = DeriveSeverity(diagnostic.Code);
            }

            if (string.IsNullOrWhiteSpace(diagnostic.Message))
            {
                diagnostic.Message = string.Empty;
            }

            return diagnostic;
        }

        private static bool TryParseDelimited(string work, CompileDiagnostic diagnostic, string originalLine)
        {
            string separator = null;
            if (work.IndexOf('|') >= 0)
            {
                separator = "|";
            }
            else if (work.IndexOf('\t') >= 0)
            {
                separator = "\t";
            }
            else if (work.IndexOf(';') >= 0)
            {
                separator = ";";
            }

            if (separator == null)
            {
                return false;
            }

            string[] rawParts = work.Split(new[] { separator }, StringSplitOptions.None);
            var parts = new List<string>();
            foreach (string rawPart in rawParts)
            {
                parts.Add(rawPart.Trim());
            }

            while (parts.Count > 0 && parts[parts.Count - 1].Length == 0)
            {
                parts.RemoveAt(parts.Count - 1);
            }

            if (parts.Count < 4)
            {
                return false;
            }

            if (IsTypeToken(parts[0]))
            {
                // Documented order: Type|Name|Field|Table|Error[|Context]
                diagnostic.Severity = NormalizeType(parts[0]);
                diagnostic.Record = NullIfEmpty(parts[1]);
                diagnostic.Field = NullIfEmpty(parts[2]);
                diagnostic.Table = NullIfEmpty(parts[3]);
                diagnostic.Message = StripLeadingCode(JoinFrom(parts, 4, separator));
                if (string.IsNullOrWhiteSpace(diagnostic.Message))
                {
                    diagnostic.Message = originalLine;
                }

                return true;
            }

            if (IsCodeToken(parts[0]))
            {
                // Legacy skeleton order: Code|Table|Field|Record|Error
                diagnostic.Code = parts[0].ToUpperInvariant();
                diagnostic.Table = NullIfEmpty(parts[1]);
                diagnostic.Field = NullIfEmpty(parts[2]);
                diagnostic.Record = NullIfEmpty(parts[3]);
                diagnostic.Message = JoinFrom(parts, 4, separator);
                if (string.IsNullOrWhiteSpace(diagnostic.Message))
                {
                    diagnostic.Message = originalLine;
                }

                return true;
            }

            // Documented order without a Type field: Name|Field|Table|Error
            diagnostic.Record = NullIfEmpty(parts[0]);
            diagnostic.Field = NullIfEmpty(parts[1]);
            diagnostic.Table = NullIfEmpty(parts[2]);
            diagnostic.Message = StripLeadingCode(JoinFrom(parts, 3, separator));
            if (string.IsNullOrWhiteSpace(diagnostic.Message))
            {
                diagnostic.Message = originalLine;
            }

            return true;
        }

        private static bool TryParseTabular(string work, CompileDiagnostic diagnostic)
        {
            string[] tokens = WhitespacePattern.Split(work.Trim());
            if (tokens.Length < 5)
            {
                return false;
            }

            if (IsTypeToken(tokens[0]))
            {
                // Documented order: Type Name Field Table Error...
                diagnostic.Severity = NormalizeType(tokens[0]);
                diagnostic.Record = NullIfEmpty(tokens[1]);
                diagnostic.Field = NullIfEmpty(tokens[2]);
                diagnostic.Table = NullIfEmpty(tokens[3]);
                diagnostic.Message = StripLeadingCode(string.Join(" ", tokens, 4, tokens.Length - 4));
                return true;
            }

            if (IsCodeToken(tokens[3]))
            {
                // Documented order without Type: Name Field Table Code...
                diagnostic.Code = tokens[3].ToUpperInvariant();
                diagnostic.Record = NullIfEmpty(tokens[0]);
                diagnostic.Field = NullIfEmpty(tokens[1]);
                diagnostic.Table = NullIfEmpty(tokens[2]);
                diagnostic.Message = StripLeadingCode(string.Join(" ", tokens, 4, tokens.Length - 4));
                return true;
            }

            return false;
        }

        private static string JoinFrom(List<string> parts, int startIndex, string separator)
        {
            if (startIndex >= parts.Count)
            {
                return string.Empty;
            }

            return string.Join(separator, parts.GetRange(startIndex, parts.Count - startIndex).ToArray()).Trim();
        }

        private static string StripLeadingCode(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return message;
            }

            Match match = CodePattern.Match(message);
            if (match.Success && match.Index == 0)
            {
                string rest = message.Substring(match.Length).TrimStart(' ', '\t', ':', '-');
                return rest.Trim();
            }

            return message.Trim();
        }

        private static string NullIfEmpty(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static bool IsTypeToken(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            string normalized = NormalizeType(token.Trim().TrimEnd(':'));
            return normalized == "ERROR" || normalized == "WARNING" || normalized == "FATAL";
        }

        private static string NormalizeType(string token)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                return null;
            }

            string upper = token.Trim().TrimEnd(':').ToUpperInvariant();
            return upper == "WARN" ? "WARNING" : upper;
        }

        private static bool IsCodeToken(string token)
        {
            return !string.IsNullOrWhiteSpace(token) && WholeCodePattern.IsMatch(token.Trim());
        }

        private static string DeriveSeverity(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                return null;
            }

            switch (char.ToUpperInvariant(code.Trim()[0]))
            {
                case 'E': return "ERROR";
                case 'W': return "WARNING";
                case 'F': return "FATAL";
                default: return null;
            }
        }
    }
}
