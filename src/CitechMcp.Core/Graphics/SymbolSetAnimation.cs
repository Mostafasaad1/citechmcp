using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// One state frame of a <b>Symbol Set</b>: the library <b>Symbol</b>
    /// shown at <see cref="StateIndex"/> (ticket #45, ADR-0020 §1/§3).
    /// <see cref="LibraryName"/> is the normalized library stem
    /// (any <c>.ctl</c>/<c>.ctm</c>/<c>.ctt</c> suffix stripped at parse
    /// time); <see cref="ProjectName"/> carries the library-owning
    /// project reported by <c>PropertiesSymbolSetSymbolGetEx</c> on
    /// inspect read-back and stays null on the write path.
    /// </summary>
    public sealed class SymbolSetFrame
    {
        /// <summary>0-based state/slot index (ADR-0020 §3).</summary>
        public int StateIndex { get; set; }

        /// <summary>Library stem (normalized; no file suffix).</summary>
        public string LibraryName { get; set; }

        /// <summary>Symbol (element) name within the library.</summary>
        public string SymbolName { get; set; }

        /// <summary>Library-owning project (inspect read-back only).</summary>
        public string ProjectName { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            var entry = new Dictionary<string, object>
            {
                { "state_index", StateIndex },
                { "library_name", LibraryName },
                { "symbol_name", SymbolName }
            };
            if (ProjectName != null)
            {
                entry["project_name"] = ProjectName;
                entry["project"] = ProjectName;
            }

            return entry;
        }
    }

    /// <summary>
    /// Typed <b>Symbol Set</b> binding carried on
    /// <see cref="CitechMcp.Core.Seams.GraphicsPageMutation"/> for
    /// <c>place_symbol_set</c> and <c>set_properties.symbol_set</c>
    /// (ticket #45). Mode/type codes and slot bounds are the
    /// spike-locked ADR-0020 §1/§3 tables: type <c>0</c>=on_off
    /// (slots 0..1), <c>1</c>=multistate (0..31), <c>2</c>=array
    /// (0..255), <c>3</c>=animated (0..255).
    /// </summary>
    public sealed class SymbolSetBinding
    {
        public SymbolSetBinding()
        {
            Mode = null;
            Expressions = new List<string>();
            Symbols = new List<SymbolSetFrame>();
        }

        /// <summary>Canonical mode wire name: <c>on_off|multistate|array|animated</c>.</summary>
        public string Mode { get; set; }

        /// <summary>Spike-locked <c>PropertiesSymbolSetPut.nType</c> code (0..3).</summary>
        public int TypeCode
        {
            get { return SymbolSetAnimation.TypeCodeForMode(Mode); }
        }

        /// <summary>Expressions A..E as supplied (1 entry except multistate 1..5).</summary>
        public IReadOnlyList<string> Expressions { get; set; }

        /// <summary>Assigned state frames, in caller order.</summary>
        public IReadOnlyList<SymbolSetFrame> Symbols { get; set; }

        /// <summary>The five <c>PropertiesSymbolSetPut</c> expression arguments (padded with <c>""</c>).</summary>
        public string[] PaddedExpressions()
        {
            var padded = new string[5];
            for (int i = 0; i < padded.Length; i++)
            {
                padded[i] = Expressions != null && i < Expressions.Count
                    ? (Expressions[i] ?? string.Empty)
                    : string.Empty;
            }

            return padded;
        }

        /// <summary>Wire-shaped mirror stored in the mutation Properties bag.</summary>
        public Dictionary<string, object> ToDictionary()
        {
            var entry = new Dictionary<string, object>
            {
                { "mode", Mode },
                { "type", TypeCode },
                {
                    "expressions", Expressions != null
                        ? Expressions.Cast<object>().ToList()
                        : new List<object>()
                },
                {
                    "symbols", Symbols != null
                        ? Symbols.Select(s => (object)s.ToDictionary()).ToList()
                        : new List<object>()
                }
            };
            return entry;
        }
    }

    /// <summary>
    /// <b>Symbol Set</b> read-back from <c>PropertiesSymbolSetGet</c> +
    /// <c>PropertiesSymbolSetSymbolGetEx</c> probes (ticket #45).
    /// Populated by the bridge only on <c>Set</c>-class objects;
    /// <see cref="HasContent"/> gates the additive
    /// <c>inspect_graphics_page</c> <c>symbol_set</c> field so cleared
    /// sets and un-animated objects stay compact.
    /// </summary>
    public sealed class SymbolSetProperties
    {
        public SymbolSetProperties()
        {
            Expressions = new List<string>();
            Symbols = new List<SymbolSetFrame>();
        }

        /// <summary>Raw <c>nType</c> code from <c>PropertiesSymbolSetGet</c>, when read.</summary>
        public int? Type { get; set; }

        /// <summary>Canonical mode for <see cref="Type"/>; null for unknown codes.</summary>
        public string Mode { get; set; }

        /// <summary>The five expression outs (A-E); entries may be null/empty.</summary>
        public IReadOnlyList<string> Expressions { get; set; }

        /// <summary>Assigned frames only (a COM failure on a slot means "no frame").</summary>
        public IReadOnlyList<SymbolSetFrame> Symbols { get; set; }

        /// <summary>True when at least one expression is non-empty or ≥1 frame is assigned.</summary>
        public bool HasContent
        {
            get
            {
                if (Symbols != null && Symbols.Count > 0) return true;
                if (Expressions != null)
                {
                    foreach (string expression in Expressions)
                    {
                        if (!string.IsNullOrWhiteSpace(expression)) return true;
                    }
                }

                return false;
            }
        }
    }

    /// <summary>
    /// One Symbol Set validation finding (ticket #45): a relative field
    /// suffix (for example <c>symbols[0].state_index</c>) the mutation
    /// service prefixes with the operation/property path, plus — for
    /// offline catalog misses — the offending frame coordinates and the
    /// closest ranked catalog suggestions.
    /// </summary>
    public sealed class SymbolSetValidationIssue
    {
        public SymbolSetValidationIssue()
        {
            Suggestions = new List<GraphicsCatalogEntry>();
        }

        /// <summary>Relative field suffix, e.g. <c>mode</c>, <c>expressions</c>, <c>symbols[1].library_name</c>.</summary>
        public string Field { get; set; }

        public string Message { get; set; }

        /// <summary>Offending frame state index (catalog misses); null otherwise.</summary>
        public int? StateIndex { get; set; }

        /// <summary>Offending normalized library stem (catalog misses); null otherwise.</summary>
        public string LibraryName { get; set; }

        /// <summary>Offending symbol name (catalog misses); null otherwise.</summary>
        public string SymbolName { get; set; }

        /// <summary>Closest ranked catalog matches for a catalog miss (empty otherwise).</summary>
        public IReadOnlyList<GraphicsCatalogEntry> Suggestions { get; set; }
    }

    /// <summary>
    /// Symbol Set wire parsing, mode/bounds tables, and offline
    /// catalog pre-validation (ticket #45, ADR-0020 §1/§3, spec 0004).
    /// The parser is pure (no Builder or filesystem contact); catalog
    /// validation runs against the V3 cached
    /// <see cref="GraphicsLibraryCatalog"/> entries (`.ctl` directory
    /// symbols and live <c>SYMBOL.DBF</c> rows, both catalogued as
    /// kind <c>symbol</c>) matched case-insensitively by library stem
    /// + symbol name, with closest ranked suggestions on a miss.
    /// </summary>
    public static class SymbolSetAnimation
    {
        public const string ModeOnOff = "on_off";
        public const string ModeMultistate = "multistate";
        public const string ModeArray = "array";
        public const string ModeAnimated = "animated";

        private const int MaxSuggestions = 5;

        private static readonly string[] LibraryExtensions = { ".ctl", ".ctm", ".ctt" };

        /// <summary>Normalize a mode wire value; null when not a known mode.</summary>
        public static string NormalizeMode(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return null;
            switch (mode.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "on_off":
                case "onoff":
                case "on/off":
                    return ModeOnOff;
                case "multistate":
                case "multi_state":
                case "multi-state":
                    return ModeMultistate;
                case "array":
                    return ModeArray;
                case "animated":
                case "animation":
                    return ModeAnimated;
                default:
                    return null;
            }
        }

        /// <summary>Spike-locked <c>nType</c> code for a mode (ADR-0020 §1); -1 when unknown.</summary>
        public static int TypeCodeForMode(string mode)
        {
            switch (NormalizeMode(mode))
            {
                case ModeOnOff: return 0;
                case ModeMultistate: return 1;
                case ModeArray: return 2;
                case ModeAnimated: return 3;
                default: return -1;
            }
        }

        /// <summary>Mode for a spike <c>nType</c> code; null for unknown codes.</summary>
        public static string ModeForTypeCode(int typeCode)
        {
            switch (typeCode)
            {
                case 0: return ModeOnOff;
                case 1: return ModeMultistate;
                case 2: return ModeArray;
                case 3: return ModeAnimated;
                default: return null;
            }
        }

        /// <summary>Maximum valid 0-based state index for a mode (ADR-0020 §3); -1 when unknown.</summary>
        public static int MaxStateIndexForMode(string mode)
        {
            switch (NormalizeMode(mode))
            {
                case ModeOnOff: return 1;
                case ModeMultistate: return 31;
                case ModeArray:
                case ModeAnimated: return 255;
                default: return -1;
            }
        }

        /// <summary>Maximum valid 0-based state index for a type code; -1 when unknown.</summary>
        public static int MaxStateIndexForTypeCode(int typeCode)
        {
            string mode = ModeForTypeCode(typeCode);
            return mode != null ? MaxStateIndexForMode(mode) : -1;
        }

        /// <summary>
        /// Normalize a library reference to its stem: trims whitespace
        /// and strips a trailing <c>.ctl</c>/<c>.ctm</c>/<c>.ctt</c>
        /// suffix (case-insensitive). Empty/null input yields <c>""</c>.
        /// </summary>
        public static string NormalizeLibraryStem(string libraryName)
        {
            string name = (libraryName ?? string.Empty).Trim();
            foreach (string extension in LibraryExtensions)
            {
                if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                {
                    return name.Substring(0, name.Length - extension.Length).Trim();
                }
            }

            return name;
        }

        // ------------------------------------------------------------------
        // Wire parsing: { mode, expressions, symbols[] }
        // ------------------------------------------------------------------

        /// <summary>
        /// Parse one Symbol Set block (the <c>place_symbol_set</c>
        /// operation fields or a <c>set_properties.symbol_set</c>
        /// object). Collects every finding into <paramref name="issues"/>
        /// with relative field suffixes; returns false (and a null
        /// binding) when any finding was recorded. Zero Builder calls.
        /// </summary>
        public static bool TryParseBlock(
            object rawValue,
            string fieldPrefix,
            out SymbolSetBinding binding,
            List<SymbolSetValidationIssue> issues)
        {
            binding = null;
            if (issues == null) issues = new List<SymbolSetValidationIssue>();
            string prefix = string.IsNullOrWhiteSpace(fieldPrefix) ? "symbol_set" : fieldPrefix.Trim();

            Dictionary<string, object> block = TopologyToolArguments.AsDictionary(rawValue);
            if (block == null)
            {
                issues.Add(Issue("symbols", prefix + " must be an object with 'mode', 'expressions', and 'symbols' fields."));
                return false;
            }

            int issueCountBefore = issues.Count;

            foreach (string rawKey in block.Keys)
            {
                string trimmed = (rawKey ?? string.Empty).Trim();
                if (!string.Equals(trimmed, "mode", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(trimmed, "expressions", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(trimmed, "symbols", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(Issue(trimmed,
                        prefix + " contains unknown key '" + rawKey + "'; allowed keys are: mode, expressions, symbols."));
                }
            }

            // mode ------------------------------------------------------
            string mode = null;
            object modeValue;
            if (!TryGet(block, "mode", out modeValue) || modeValue == null)
            {
                issues.Add(Issue("mode", prefix + ".mode is required ('on_off', 'multistate', 'array', or 'animated')."));
            }
            else
            {
                string modeText = modeValue as string;
                mode = modeText != null ? NormalizeMode(modeText) : null;
                if (mode == null)
                {
                    issues.Add(Issue("mode",
                        prefix + ".mode '" + modeValue + "' is not a valid Symbol Set mode; allowed modes are: on_off, multistate, array, animated."));
                }
            }

            // expressions ----------------------------------------------
            List<string> expressions = ParseExpressions(block, prefix, mode, issues);

            // symbols ----------------------------------------------------
            List<SymbolSetFrame> symbols = ParseSymbols(block, prefix, mode, issues);

            if (issues.Count != issueCountBefore)
            {
                return false;
            }

            binding = new SymbolSetBinding
            {
                Mode = mode,
                Expressions = expressions,
                Symbols = symbols
            };
            return true;
        }

        private static List<string> ParseExpressions(
            Dictionary<string, object> block, string prefix, string mode, List<SymbolSetValidationIssue> issues)
        {
            var expressions = new List<string>();
            object rawValue;
            if (!TryGet(block, "expressions", out rawValue) || rawValue == null)
            {
                issues.Add(Issue("expressions", prefix + ".expressions is required and must be a non-empty array of expression strings."));
                return expressions;
            }

            if (rawValue is string || rawValue is IDictionary)
            {
                issues.Add(Issue("expressions", prefix + ".expressions must be an array of expression strings."));
                return expressions;
            }

            IEnumerable enumerable = rawValue as IEnumerable;
            if (enumerable == null)
            {
                issues.Add(Issue("expressions", prefix + ".expressions must be an array of expression strings."));
                return expressions;
            }

            int position = 0;
            bool anyNonEmpty = false;
            foreach (object item in enumerable)
            {
                string text = item as string;
                if (text == null)
                {
                    issues.Add(Issue("expressions[" + position + "]",
                        prefix + ".expressions[" + position + "] must be an expression string."));
                }
                else
                {
                    expressions.Add(text);
                    if (!string.IsNullOrWhiteSpace(text)) anyNonEmpty = true;
                }

                position++;
            }

            if (expressions.Count == 0 && !issues.Any(i => i.Field.StartsWith("expressions", StringComparison.Ordinal)))
            {
                issues.Add(Issue("expressions", prefix + ".expressions must be a non-empty array of expression strings."));
            }
            else if (!anyNonEmpty && expressions.Count > 0)
            {
                issues.Add(Issue("expressions",
                    prefix + ".expressions must contain at least one non-empty expression."));
            }

            if (mode != null)
            {
                if (string.Equals(mode, ModeMultistate, StringComparison.Ordinal))
                {
                    if (expressions.Count < 1 || expressions.Count > 5)
                    {
                        issues.Add(Issue("expressions",
                            prefix + ".expressions for mode 'multistate' must contain 1..5 expressions (conditions A-E); got " + expressions.Count + "."));
                    }
                }
                else if (expressions.Count != 1)
                {
                    issues.Add(Issue("expressions",
                        prefix + ".expressions for mode '" + mode + "' must contain exactly 1 expression; got " + expressions.Count + "."));
                }
            }

            return expressions;
        }

        private static List<SymbolSetFrame> ParseSymbols(
            Dictionary<string, object> block, string prefix, string mode, List<SymbolSetValidationIssue> issues)
        {
            var symbols = new List<SymbolSetFrame>();
            object rawValue;
            if (!TryGet(block, "symbols", out rawValue) || rawValue == null)
            {
                issues.Add(Issue("symbols", prefix + ".symbols is required and must be a non-empty array of {state_index, library_name, symbol_name} frames."));
                return symbols;
            }

            if (rawValue is string || rawValue is IDictionary)
            {
                issues.Add(Issue("symbols", prefix + ".symbols must be an array of {state_index, library_name, symbol_name} frames."));
                return symbols;
            }

            IEnumerable enumerable = rawValue as IEnumerable;
            if (enumerable == null)
            {
                issues.Add(Issue("symbols", prefix + ".symbols must be an array of {state_index, library_name, symbol_name} frames."));
                return symbols;
            }

            int maxIndex = mode != null ? MaxStateIndexForMode(mode) : -1;
            var seenIndexes = new HashSet<int>();
            int position = 0;
            foreach (object item in enumerable)
            {
                Dictionary<string, object> frame = TopologyToolArguments.AsDictionary(item);
                if (frame == null)
                {
                    issues.Add(Issue("symbols[" + position + "]",
                        prefix + ".symbols[" + position + "] must be an object with 'state_index', 'library_name', and 'symbol_name'."));
                    position++;
                    continue;
                }

                string framePrefix = "symbols[" + position + "]";
                bool frameOk = true;

                foreach (string rawKey in frame.Keys)
                {
                    string trimmed = (rawKey ?? string.Empty).Trim();
                    if (!string.Equals(trimmed, "state_index", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(trimmed, "library_name", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(trimmed, "symbol_name", StringComparison.OrdinalIgnoreCase))
                    {
                        issues.Add(Issue(framePrefix + "." + trimmed,
                            prefix + "." + framePrefix + " contains unknown key '" + rawKey + "'; allowed keys are: state_index, library_name, symbol_name."));
                        frameOk = false;
                    }
                }

                // state_index
                int? stateIndex = null;
                object indexValue;
                int parsedIndex;
                if (!TryGet(frame, "state_index", out indexValue) || indexValue == null
                    || !TopologyToolArguments.TryToInt(indexValue, out parsedIndex))
                {
                    issues.Add(Issue(framePrefix + ".state_index",
                        prefix + "." + framePrefix + ".state_index must be an integer."));
                    frameOk = false;
                }
                else if (mode != null && (parsedIndex < 0 || parsedIndex > maxIndex))
                {
                    issues.Add(Issue(framePrefix + ".state_index",
                        prefix + "." + framePrefix + ".state_index " + parsedIndex
                        + " is out of range for mode '" + mode + "' (allowed 0.." + maxIndex + ", ADR-0020 §3)."));
                    frameOk = false;
                }
                else if (parsedIndex < 0)
                {
                    issues.Add(Issue(framePrefix + ".state_index",
                        prefix + "." + framePrefix + ".state_index must not be negative."));
                    frameOk = false;
                }
                else
                {
                    stateIndex = parsedIndex;
                    if (!seenIndexes.Add(parsedIndex))
                    {
                        issues.Add(Issue(framePrefix + ".state_index",
                            prefix + "." + framePrefix + ".state_index " + parsedIndex + " is supplied more than once; each state_index may appear only once."));
                        frameOk = false;
                    }
                }

                // library_name (stem-normalized)
                string libraryStem = null;
                object libraryValue;
                string libraryText = TryGet(frame, "library_name", out libraryValue) && libraryValue != null
                    ? libraryValue as string
                    : null;
                if (libraryText == null || string.IsNullOrWhiteSpace(libraryText))
                {
                    issues.Add(Issue(framePrefix + ".library_name",
                        prefix + "." + framePrefix + ".library_name must be a non-empty string."));
                    frameOk = false;
                }
                else
                {
                    libraryStem = NormalizeLibraryStem(libraryText);
                    if (libraryStem.Length == 0)
                    {
                        issues.Add(Issue(framePrefix + ".library_name",
                            prefix + "." + framePrefix + ".library_name must name a library (a non-empty stem; '.ctl' alone is not a library)."));
                        frameOk = false;
                    }
                    else if (!CitectHostEnvironment.IsSinglePathSegment(libraryStem))
                    {
                        issues.Add(Issue(framePrefix + ".library_name",
                            prefix + "." + framePrefix + ".library_name must be a single library name/stem without path separators."));
                        frameOk = false;
                    }
                }

                // symbol_name
                string symbolName = null;
                object symbolValue;
                string symbolText = TryGet(frame, "symbol_name", out symbolValue) && symbolValue != null
                    ? symbolValue as string
                    : null;
                if (symbolText == null || string.IsNullOrWhiteSpace(symbolText))
                {
                    issues.Add(Issue(framePrefix + ".symbol_name",
                        prefix + "." + framePrefix + ".symbol_name must be a non-empty string."));
                    frameOk = false;
                }
                else
                {
                    symbolName = symbolText.Trim();
                }

                if (frameOk && stateIndex.HasValue && libraryStem != null && symbolName != null)
                {
                    symbols.Add(new SymbolSetFrame
                    {
                        StateIndex = stateIndex.Value,
                        LibraryName = libraryStem,
                        SymbolName = symbolName
                    });
                }

                position++;
            }

            if (symbols.Count == 0 && position == 0)
            {
                issues.Add(Issue("symbols", prefix + ".symbols must be a non-empty array of {state_index, library_name, symbol_name} frames."));
            }

            return symbols;
        }

        // ------------------------------------------------------------------
        // Offline catalog pre-validation (ADR-0020 §3 / spec 0004)
        // ------------------------------------------------------------------

        /// <summary>
        /// Case-insensitive exact match of one {library, symbol} pair
        /// against the catalog's <c>symbol</c> entries (.ctl directory
        /// symbols and live SYMBOL.DBF rows; the library is stem-
        /// normalized first). Returns null on a miss.
        /// </summary>
        public static GraphicsCatalogEntry FindCatalogMatch(
            IEnumerable<GraphicsCatalogEntry> catalog, string libraryName, string symbolName)
        {
            string stem = NormalizeLibraryStem(libraryName);
            if (stem.Length == 0 || string.IsNullOrWhiteSpace(symbolName) || catalog == null)
            {
                return null;
            }

            string wantedSymbol = symbolName.Trim();
            foreach (GraphicsCatalogEntry entry in catalog)
            {
                if (entry == null || !IsSymbolEntry(entry)) continue;
                if (string.Equals(NormalizeLibraryStem(entry.Library), stem, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(entry.Name, wantedSymbol, StringComparison.OrdinalIgnoreCase))
                {
                    return entry;
                }
            }

            return null;
        }

        /// <summary>
        /// Closest ranked symbol suggestions for a missed
        /// {library, symbol} pair: unfair-library exact symbol matches
        /// first, then same-library near spellings (edit distance,
        /// containment), then the rest by distance. At most 5.
        /// </summary>
        public static List<GraphicsCatalogEntry> RankSuggestions(
            IEnumerable<GraphicsCatalogEntry> catalog, string libraryName, string symbolName)
        {
            var ranked = new List<GraphicsCatalogEntry>();
            if (catalog == null) return ranked;

            string stem = NormalizeLibraryStem(libraryName);
            string wanted = (symbolName ?? string.Empty).Trim();
            var scored = new List<KeyValuePair<int, GraphicsCatalogEntry>>();
            foreach (GraphicsCatalogEntry entry in catalog)
            {
                if (entry == null || !IsSymbolEntry(entry)) continue;
                scored.Add(new KeyValuePair<int, GraphicsCatalogEntry>(
                    SuggestionScore(entry, stem, wanted), entry));
            }

            scored.Sort(delegate(KeyValuePair<int, GraphicsCatalogEntry> left, KeyValuePair<int, GraphicsCatalogEntry> right)
            {
                int byScore = left.Key.CompareTo(right.Key);
                if (byScore != 0) return byScore;
                int byLibrary = string.Compare(left.Value.Library, right.Value.Library, StringComparison.OrdinalIgnoreCase);
                if (byLibrary != 0) return byLibrary;
                int byName = string.Compare(left.Value.Name, right.Value.Name, StringComparison.OrdinalIgnoreCase);
                return byName != 0 ? byName : string.Compare(left.Value.Name, right.Value.Name, StringComparison.Ordinal);
            });

            foreach (KeyValuePair<int, GraphicsCatalogEntry> pair in scored)
            {
                if (ranked.Count >= MaxSuggestions) break;
                ranked.Add(pair.Value);
            }

            return ranked;
        }

        private static int SuggestionScore(GraphicsCatalogEntry entry, string libraryStem, string symbolName)
        {
            bool sameLibrary = string.Equals(NormalizeLibraryStem(entry.Library), libraryStem, StringComparison.OrdinalIgnoreCase);
            bool exactSymbol = string.Equals(entry.Name, symbolName, StringComparison.OrdinalIgnoreCase);
            if (exactSymbol && !sameLibrary) return 0;
            if (exactSymbol) return 1;

            int distance = Levenshtein(entry.Name ?? string.Empty, symbolName ?? string.Empty);
            bool contains = (entry.Name != null && symbolName != null && symbolName.Length > 0
                && (entry.Name.IndexOf(symbolName, StringComparison.OrdinalIgnoreCase) >= 0
                    || symbolName.IndexOf(entry.Name, StringComparison.OrdinalIgnoreCase) >= 0));
            int baseScore = contains ? 100 : 200;
            return baseScore + (sameLibrary ? 0 : 50) + distance * 10;
        }

        /// <summary>Classic case-insensitive Levenshtein distance (helper for suggestion ranking).</summary>
        public static int LevenshteinDistance(string left, string right)
        {
            return Levenshtein(left, right);
        }

        private static int Levenshtein(string left, string right)
        {
            left = (left ?? string.Empty).ToLowerInvariant();
            right = (right ?? string.Empty).ToLowerInvariant();
            if (left.Length == 0) return right.Length;
            if (right.Length == 0) return left.Length;

            var previous = new int[right.Length + 1];
            var current = new int[right.Length + 1];
            for (int j = 0; j <= right.Length; j++) previous[j] = j;

            for (int i = 1; i <= left.Length; i++)
            {
                current[0] = i;
                for (int j = 1; j <= right.Length; j++)
                {
                    int cost = left[i - 1] == right[j - 1] ? 0 : 1;
                    current[j] = Math.Min(
                        Math.Min(current[j - 1] + 1, previous[j] + 1),
                        previous[j - 1] + cost);
                }

                int[] swap = previous;
                previous = current;
                current = swap;
            }

            return previous[right.Length];
        }

        /// <summary>
        /// Validate every frame of <paramref name="binding"/> against
        /// the offline catalog. Each miss appends one issue carrying
        /// the frame coordinates and ranked suggestions; returns false
        /// when any frame missed. Runs before any Graphics Builder
        /// contact (ADR-0020 §3).
        /// </summary>
        public static bool ValidateAgainstCatalog(
            SymbolSetBinding binding,
            IEnumerable<GraphicsCatalogEntry> catalog,
            string fieldPrefix,
            List<SymbolSetValidationIssue> issues)
        {
            if (issues == null) throw new ArgumentNullException("issues");
            if (binding == null || binding.Symbols == null || binding.Symbols.Count == 0)
            {
                return binding != null;
            }

            string prefix = string.IsNullOrWhiteSpace(fieldPrefix) ? "symbol_set" : fieldPrefix.Trim();
            int issueCountBefore = issues.Count;
            for (int position = 0; position < binding.Symbols.Count; position++)
            {
                SymbolSetFrame frame = binding.Symbols[position];
                if (frame == null) continue;
                GraphicsCatalogEntry match = FindCatalogMatch(catalog, frame.LibraryName, frame.SymbolName);
                if (match != null) continue;

                var suggestions = RankSuggestions(catalog, frame.LibraryName, frame.SymbolName);
                string suggestionText = suggestions.Count > 0
                    ? " Closest matches: " + string.Join(", ",
                        suggestions.Select(s => "'" + s.Library + "/" + s.Name + "' (source Project '" + s.SourceProject + "')"))
                    + "."
                    : " No symbols are catalogued for this Project/Include chain.";
                issues.Add(new SymbolSetValidationIssue
                {
                    Field = "symbols[" + position + "]",
                    Message = prefix + ".symbols[" + position + "] (state_index " + frame.StateIndex
                        + ") references Symbol '" + frame.SymbolName + "' in library '" + frame.LibraryName
                        + "', which was not found in the Project's active Include chain catalog (.ctl/SYMBOL.DBF)."
                        + suggestionText,
                    StateIndex = frame.StateIndex,
                    LibraryName = frame.LibraryName,
                    SymbolName = frame.SymbolName,
                    Suggestions = suggestions
                });
            }

            return issues.Count == issueCountBefore;
        }

        private static bool IsSymbolEntry(GraphicsCatalogEntry entry)
        {
            return string.Equals(entry.Kind, "symbol", StringComparison.OrdinalIgnoreCase);
        }

        private static SymbolSetValidationIssue Issue(string field, string message)
        {
            return new SymbolSetValidationIssue { Field = field, Message = message };
        }

        private static bool TryGet(Dictionary<string, object> row, string key, out object value)
        {
            value = null;
            if (row == null) return false;
            foreach (KeyValuePair<string, object> pair in row)
            {
                if (string.Equals((pair.Key ?? string.Empty).Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    value = pair.Value;
                    return true;
                }
            }

            return false;
        }
    }
}
