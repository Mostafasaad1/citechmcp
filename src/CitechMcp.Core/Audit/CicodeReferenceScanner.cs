using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Audit
{
    /// <summary>One identifier occurrence found by <see cref="CicodeReferenceScanner"/>.</summary>
    public sealed class CicodeIdentifierOccurrence
    {
        /// <summary>Identifier as written (may be dot/backslash-qualified).</summary>
        public string Identifier { get; set; }

        /// <summary>File name (leaf) the occurrence came from.</summary>
        public string FileName { get; set; }

        /// <summary>1-based line number.</summary>
        public int Line { get; set; }

        /// <summary>1-based column of the identifier's first character.</summary>
        public int Column { get; set; }

        /// <summary>Trimmed source line containing the occurrence (capped).</summary>
        public string Snippet { get; set; }

        /// <summary>True when the next token is '(' (a call position).</summary>
        public bool IsCall { get; set; }
    }

    /// <summary>
    /// Result of scanning one Cicode source text: every identifier
    /// occurrence plus the names the file itself declares (functions,
    /// parameters and INT/REAL/STRING/OBJECT/QUALITY/TIMESTAMP-style
    /// variables), so callers can exclude locals and Cicode built-ins
    /// from tag-reference candidates.
    /// </summary>
    public sealed class CicodeScanResult
    {
        public CicodeScanResult()
        {
            Occurrences = new List<CicodeIdentifierOccurrence>();
            DeclaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DeclaredFunctions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DeclaredParameters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DeclaredVariables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        public string FileName { get; set; }

        public List<CicodeIdentifierOccurrence> Occurrences { get; private set; }

        /// <summary>Functions + parameters + variables declared in this file.</summary>
        public HashSet<string> DeclaredNames { get; private set; }

        public HashSet<string> DeclaredFunctions { get; private set; }

        public HashSet<string> DeclaredParameters { get; private set; }

        public HashSet<string> DeclaredVariables { get; private set; }
    }

    /// <summary>
    /// Token-aware Cicode scanner (issue #70): lexes a Cicode source text
    /// ignoring <c>//</c> line comments, <c>/* ... */</c> block comments,
    /// <c>!</c> Cicode line comments and <c>"..."</c> string literals
    /// (with <c>^"</c> as the escaped-quote form), then records every
    /// identifier occurrence with file/line/column/snippet and extracts
    /// declared function names, function parameter names and typed local
    /// or module variable declarations. Identifiers may be
    /// dot/backslash-qualified (equipment-style tag references such as
    /// <c>Plant.Area.Pump01_Run</c> or <c>Line1\MMXU1\TotW</c>, optionally
    /// with a leading backslash).
    /// </summary>
    public static class CicodeReferenceScanner
    {
        private static readonly HashSet<string> TypeKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "INT", "REAL", "STRING", "OBJECT", "QUALITY", "TIMESTAMP",
            "LONG", "CHAR", "BYTE", "WORD", "DWORD", "BOOL", "BOOLEAN"
        };

        /// <summary>
        /// Cicode keywords and well-known standard-library built-ins.
        /// Deliberately generous: the audit is conservative and prefers a
        /// missed dangling candidate over a false flag on real Cicode.
        /// Call positions (identifier followed by '(') are excluded by
        /// callers as well, so this set mainly covers bare constants and
        /// keywords.
        /// </summary>
        private static readonly HashSet<string> BuiltinOrKeywordNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Type names.
            "INT", "REAL", "STRING", "OBJECT", "QUALITY", "TIMESTAMP",
            "LONG", "CHAR", "BYTE", "WORD", "DWORD", "BOOL", "BOOLEAN",
            // Keywords.
            "FUNCTION", "END", "ENDIF", "ENDFOR", "IF", "THEN", "ELSE",
            "WHILE", "DO", "FOR", "TO", "STEP", "NEXT", "RETURN", "BREAK",
            "CONTINUE", "GOTO", "AND", "OR", "NOT", "XOR", "MOD",
            "TRUE", "FALSE", "INCLUDE", "LOCAL", "GLOBAL", "CONSTANT",
            // Ticket #75 live-hardening (V4.0 done gate, real SA/Include
            // Cicode): module scope modifiers, SELECT CASE syntax
            // (SELECT CASE .. CASE IS <cond>) and bitwise operators.
            "MODULE", "PRIVATE", "PUBLIC", "SELECT", "CASE", "IS",
            "BITAND", "BITOR", "BITXOR",
            // Alarm / trend / page built-ins named in the issue.
            "SLEEP", "PROMPT", "PAGEDISPLAY", "ALARMACK", "ALARMDISABLE",
            "ALARMENABLE", "TRNGETTABLE", "TAGREAD", "TAGWRITE",
            "STRTOINT", "STRTOREAL", "INTTOSTR", "REALTOINT", "REALOSTR",
            // Common Cicode stdlib functions (conservative suppression).
            "PAGEOPEN", "PAGECLOSE", "PAGEGETANN", "PAGELIST", "TRACE",
            "DEBUG", "RAND", "ABS", "SQRT", "SIN", "COS", "TAN", "ASIN",
            "ACOS", "ATAN", "LOG", "EXP", "POW", "MIN", "MAX", "INT",
            "DATE", "TIME", "DATETIME", "DATEGET", "TIMEGET", "TIMER",
            "STR", "STRCMP", "STRLEN", "SUBSTR", "STRTRIM", "UPPER",
            "LOWER", "STRUPPER", "STRLOWER", "STRCAT", "CHAR", "CHR",
            "ORD", "VAL", "FORMAT", "FILEOPEN", "FILECLOSE", "FILEREAD",
            "FILEWRITE", "FILEEXISTS", "FILEDELETE", "FILENEW", "TRNQUERY",
            "TRNGET", "ALARMGET", "ALARMSUMMARY", "TAGGET", "TAGSET",
            "TAGEXISTS", "EQUIPGET", "EQUIPSET", "KEY", "INPUT", "INPUTBOX",
            "MESSAGEBOX", "POPUP", "TRENDGET", "GETANN", "SETANN",
            "OBJECTGET", "OBJECTSET", "WRITE", "READ", "OPEN", "CLOSE",
            "PRINT", "LOGMESSAGE", "EVENTMESSAGE", "BITTEST", "BITSET",
            "BITCLEAR", "ROUNDTOSTRING", "STRINGTOLONG", "LONGTOSTRING",
            "STRLONG", "STRREAL", "REALSTR", "DECODEQUALITY", "QUALITYOF"
        };

        /// <summary>True when <paramref name="identifier"/> is a Cicode type keyword.</summary>
        public static bool IsTypeKeyword(string identifier)
        {
            return identifier != null && TypeKeywords.Contains(identifier.Trim());
        }

        /// <summary>
        /// True when the identifier (or its first qualifier segment) is a
        /// Cicode keyword or standard-library built-in.
        /// </summary>
        public static bool IsBuiltinOrKeyword(string identifier)
        {
            if (string.IsNullOrWhiteSpace(identifier))
            {
                return false;
            }

            string normalized = Normalize(identifier);
            if (BuiltinOrKeywordNames.Contains(normalized))
            {
                return true;
            }

            int separator = IndexOfSeparator(normalized);
            return separator > 0 && BuiltinOrKeywordNames.Contains(normalized.Substring(0, separator));
        }

        /// <summary>Strips one leading backslash and trims whitespace.</summary>
        public static string Normalize(string identifier)
        {
            string text = (identifier ?? string.Empty).Trim();
            if (text.StartsWith("\\", StringComparison.Ordinal))
            {
                text = text.Substring(1);
            }

            return text.Trim();
        }

        /// <summary>Last dot/backslash-separated segment of a qualified identifier.</summary>
        public static string LastSegment(string identifier)
        {
            string text = Normalize(identifier);
            int cut = -1;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '.' || text[i] == '\\')
                {
                    cut = i;
                }
            }

            return cut >= 0 ? text.Substring(cut + 1) : text;
        }

        /// <summary>First segment of a qualified identifier.</summary>
        public static string FirstSegment(string identifier)
        {
            string text = Normalize(identifier);
            int cut = IndexOfSeparator(text);
            return cut > 0 ? text.Substring(0, cut) : text;
        }

        private static int IndexOfSeparator(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '.' || text[i] == '\\')
                {
                    return i;
                }
            }

            return -1;
        }

        private enum TokenKind
        {
            Identifier,
            Symbol
        }

        private sealed class Token
        {
            public TokenKind Kind;
            public string Text;
            public int Line;
            public int Column;
        }

        /// <summary>Scans one Cicode source text.</summary>
        public static CicodeScanResult Scan(string fileName, string content)
        {
            CicodeScanResult result = new CicodeScanResult
            {
                FileName = fileName ?? string.Empty
            };
            string text = content ?? string.Empty;
            string[] lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
            List<Token> tokens = Lex(text);

            for (int i = 0; i < tokens.Count; i++)
            {
                Token token = tokens[i];
                if (token.Kind != TokenKind.Identifier)
                {
                    continue;
                }

                bool isCall = i + 1 < tokens.Count
                    && tokens[i + 1].Kind == TokenKind.Symbol
                    && tokens[i + 1].Text == "(";
                string snippet = token.Line >= 1 && token.Line <= lines.Length
                    ? TrimSnippet(lines[token.Line - 1])
                    : string.Empty;
                result.Occurrences.Add(new CicodeIdentifierOccurrence
                {
                    Identifier = token.Text,
                    FileName = result.FileName,
                    Line = token.Line,
                    Column = token.Column,
                    Snippet = snippet,
                    IsCall = isCall
                });
            }

            ExtractDeclarations(tokens, result);
            return result;
        }

        private static string TrimSnippet(string line)
        {
            string trimmed = (line ?? string.Empty).Trim();
            return trimmed.Length > 160 ? trimmed.Substring(0, 160) : trimmed;
        }

        private static void ExtractDeclarations(List<Token> tokens, CicodeScanResult result)
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                Token token = tokens[i];
                if (token.Kind != TokenKind.Identifier)
                {
                    continue;
                }

                if (string.Equals(token.Text, "FUNCTION", StringComparison.OrdinalIgnoreCase))
                {
                    string functionName = NextIdentifierText(tokens, i + 1);
                    if (functionName != null && !IsTypeKeyword(functionName))
                    {
                        AddDeclared(result.DeclaredFunctions, functionName);
                        result.DeclaredNames.Add(functionName);
                        result.DeclaredNames.Add(LastSegment(functionName));
                    }

                    continue;
                }

                if (string.Equals(token.Text, "CONSTANT", StringComparison.OrdinalIgnoreCase))
                {
                    // Ticket #75: bare CONSTANT declarations
                    // (`CONSTANT kMaxRetries = 3;`). When a type keyword
                    // follows, the typed-declarator branch below owns the
                    // declaration (and skips this CONSTANT token).
                    string constantName = NextIdentifierText(tokens, i + 1);
                    if (constantName != null && !IsTypeKeyword(constantName))
                    {
                        AddDeclared(result.DeclaredVariables, constantName);
                        result.DeclaredNames.Add(constantName);
                        result.DeclaredNames.Add(LastSegment(constantName));
                    }

                    continue;
                }

                if (IsTypeKeyword(token.Text))
                {
                    ExtractTypedDeclarators(tokens, i, result);
                }
            }
        }

        private static string NextIdentifierText(List<Token> tokens, int index)
        {
            if (index < tokens.Count && tokens[index].Kind == TokenKind.Identifier)
            {
                return tokens[index].Text;
            }

            return null;
        }

        private static void ExtractTypedDeclarators(List<Token> tokens, int typeIndex, CicodeScanResult result)
        {
            int j = typeIndex + 1;
            // Ticket #75: `INT CONSTANT kMaxLive = 10;` — the CONSTANT
            // qualifier sits between the type and the declarator name and
            // must be skipped, or only "CONSTANT" gets declared and the
            // real constant name false-flags as a dangling tag reference.
            if (j < tokens.Count && tokens[j].Kind == TokenKind.Identifier
                && string.Equals(tokens[j].Text, "CONSTANT", StringComparison.OrdinalIgnoreCase))
            {
                j++;
            }

            // A type keyword immediately followed by FUNCTION declares a
            // function through the FUNCTION branch; still walk declarators.
            while (j < tokens.Count)
            {
                Token token = tokens[j];
                if (token.Kind != TokenKind.Identifier)
                {
                    return;
                }

                if (string.Equals(token.Text, "FUNCTION", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                string name = token.Text;
                bool isFunction = j + 1 < tokens.Count
                    && tokens[j + 1].Kind == TokenKind.Symbol
                    && tokens[j + 1].Text == "(";
                if (isFunction)
                {
                    AddDeclared(result.DeclaredFunctions, name);
                }
                else
                {
                    // Identifiers inside a parameter list belong to the
                    // parameter set when this declaration sits in parens;
                    // the paren-depth scan below decides the bucket.
                    if (IsInsideParentheses(tokens, typeIndex))
                    {
                        AddDeclared(result.DeclaredParameters, name);
                    }
                    else
                    {
                        AddDeclared(result.DeclaredVariables, name);
                    }
                }

                result.DeclaredNames.Add(name);
                result.DeclaredNames.Add(LastSegment(name));
                j++;

                // Skip an array-size bracket group after the declarator.
                if (j < tokens.Count && tokens[j].Kind == TokenKind.Symbol && tokens[j].Text == "[")
                {
                    int depth = 0;
                    while (j < tokens.Count)
                    {
                        if (tokens[j].Kind == TokenKind.Symbol && tokens[j].Text == "[")
                        {
                            depth++;
                        }
                        else if (tokens[j].Kind == TokenKind.Symbol && tokens[j].Text == "]")
                        {
                            depth--;
                            j++;
                            if (depth == 0)
                            {
                                break;
                            }

                            continue;
                        }

                        j++;
                    }
                }

                if (j < tokens.Count && tokens[j].Kind == TokenKind.Symbol && tokens[j].Text == ",")
                {
                    j++;
                    continue;
                }

                return;
            }
        }

        private static bool IsInsideParentheses(List<Token> tokens, int tokenIndex)
        {
            int depth = 0;
            for (int i = tokenIndex - 1; i >= 0; i--)
            {
                Token token = tokens[i];
                if (token.Kind != TokenKind.Symbol)
                {
                    continue;
                }

                if (token.Text == ")")
                {
                    depth++;
                }
                else if (token.Text == "(")
                {
                    if (depth == 0)
                    {
                        return true;
                    }

                    depth--;
                }
                else if ((token.Text == ";" || token.Text == "{") && depth == 0)
                {
                    return false;
                }
            }

            return false;
        }

        private static void AddDeclared(HashSet<string> set, string name)
        {
            string normalized = Normalize(name);
            if (normalized.Length == 0)
            {
                return;
            }

            set.Add(normalized);
            set.Add(LastSegment(normalized));
        }

        private static List<Token> Lex(string text)
        {
            List<Token> tokens = new List<Token>();
            int i = 0;
            int line = 1;
            int column = 1;
            int length = text.Length;

            while (i < length)
            {
                char c = text[i];

                if (c == '\r' || c == '\n')
                {
                    if (c == '\r' && i + 1 < length && text[i + 1] == '\n')
                    {
                        i++;
                    }

                    i++;
                    line++;
                    column = 1;
                    continue;
                }

                // Line comments: // and Cicode ! run to end of line.
                if ((c == '/' && i + 1 < length && text[i + 1] == '/') || c == '!')
                {
                    while (i < length && text[i] != '\n' && text[i] != '\r')
                    {
                        i++;
                        column++;
                    }

                    continue;
                }

                // Block comments /* ... */ (may span lines).
                if (c == '/' && i + 1 < length && text[i + 1] == '*')
                {
                    i += 2;
                    column += 2;
                    while (i < length)
                    {
                        if (text[i] == '*' && i + 1 < length && text[i + 1] == '/')
                        {
                            i += 2;
                            column += 2;
                            break;
                        }

                        if (text[i] == '\r' || text[i] == '\n')
                        {
                            if (text[i] == '\r' && i + 1 < length && text[i + 1] == '\n')
                            {
                                i++;
                            }

                            i++;
                            line++;
                            column = 1;
                        }
                        else
                        {
                            i++;
                            column++;
                        }
                    }

                    continue;
                }

                // String literals "..." (and '...' char literals): ^"
                // (or ^') is an escaped quote that does not terminate.
                if (c == '"' || c == '\'')
                {
                    char quote = c;
                    i++;
                    column++;
                    while (i < length && text[i] != '\n' && text[i] != '\r')
                    {
                        if (text[i] == '^' && i + 1 < length && text[i + 1] == quote)
                        {
                            i += 2;
                            column += 2;
                            continue;
                        }

                        if (text[i] == quote)
                        {
                            i++;
                            column++;
                            break;
                        }

                        i++;
                        column++;
                    }

                    continue;
                }

                // Qualified identifier, optionally root-qualified with a
                // leading backslash: segment (('.' | '\') segment)*.
                bool leadingBackslash = c == '\\' && i + 1 < length && IsIdentifierStart(text[i + 1]);
                if (IsIdentifierStart(c) || leadingBackslash)
                {
                    int startLine = line;
                    int startColumn = column;
                    int start = i;
                    if (leadingBackslash)
                    {
                        i++;
                        column++;
                    }

                    while (i < length && IsIdentifierPart(text[i]))
                    {
                        i++;
                        column++;
                    }

                    while (i + 1 < length
                        && (text[i] == '.' || text[i] == '\\')
                        && IsIdentifierStart(text[i + 1]))
                    {
                        i++;
                        column++;
                        while (i < length && IsIdentifierPart(text[i]))
                        {
                            i++;
                            column++;
                        }
                    }

                    tokens.Add(new Token
                    {
                        Kind = TokenKind.Identifier,
                        Text = text.Substring(start, i - start),
                        Line = startLine,
                        Column = startColumn
                    });
                    continue;
                }

                // Ticket #75: numeric literals are single non-identifier
                // tokens (0xFF hex, 1.5 floats, 1e5 exponents). Without
                // this, `0xFF` lexes as symbol '0' + identifier 'xFF'
                // and every hex literal in real SA/Include Cicode
                // false-flagged as a dangling tag reference (live V4.0
                // gate: ~70 x-prefixed symbols). A '.' joins the number
                // only when a digit follows (1.5), never a.b member text.
                if (c >= '0' && c <= '9')
                {
                    int numberStart = i;
                    int numberLine = line;
                    int numberColumn = column;
                    while (i < length)
                    {
                        char n = text[i];
                        if (IsIdentifierPart(n))
                        {
                            i++;
                            column++;
                            continue;
                        }

                        if (n == '.' && i + 1 < length && text[i + 1] >= '0' && text[i + 1] <= '9')
                        {
                            i++;
                            column++;
                            continue;
                        }

                        break;
                    }

                    tokens.Add(new Token
                    {
                        Kind = TokenKind.Symbol,
                        Text = text.Substring(numberStart, i - numberStart),
                        Line = numberLine,
                        Column = numberColumn
                    });
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    column++;
                    continue;
                }

                tokens.Add(new Token
                {
                    Kind = TokenKind.Symbol,
                    Text = c.ToString(),
                    Line = line,
                    Column = column
                });
                i++;
                column++;
            }

            return tokens;
        }

        private static bool IsIdentifierStart(char c)
        {
            return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_';
        }

        private static bool IsIdentifierPart(char c)
        {
            return IsIdentifierStart(c) || (c >= '0' && c <= '9');
        }
    }
}
