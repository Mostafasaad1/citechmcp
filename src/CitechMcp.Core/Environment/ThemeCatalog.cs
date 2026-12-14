using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using CitechMcp.Core.Graphics;

namespace CitechMcp.Core.Environment
{
    /// <summary>
    /// One named theme palette from the embedded machine-readable
    /// <c>theme.json</c> (issue #64, ADR-0023): flat token-name to
    /// normalised "#RRGGBB" map (surfaces/text/equipment/alarms/pens
    /// groups flattened), the distinct hex set, and canvas/card
    /// conveniences used by <c>LayoutDiagnosticsAnalyzer</c> v2.
    /// </summary>
    public sealed class ThemeDefinition
    {
        private readonly Dictionary<string, string> _tokens;
        private readonly HashSet<string> _hexColors;

        internal ThemeDefinition(string name, Dictionary<string, string> tokens)
        {
            Name = name;
            _tokens = tokens ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _hexColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string hex in _tokens.Values)
            {
                if (hex != null) _hexColors.Add(hex);
            }
        }

        public string Name { get; private set; }

        /// <summary>Flat token-name to "#RRGGBB" map (case-insensitive keys).</summary>
        public IReadOnlyDictionary<string, string> Tokens
        {
            get { return _tokens; }
        }

        /// <summary>Distinct normalised "#RRGGBB" values used by this theme.</summary>
        public IReadOnlyCollection<string> AllHexColors
        {
            get { return _hexColors; }
        }

        public string CanvasHex
        {
            get { return TokenOrNull("canvas"); }
        }

        public string CardHex
        {
            get { return TokenOrNull("card"); }
        }

        public string TokenOrNull(string token)
        {
            string hex;
            return token != null && _tokens.TryGetValue(token, out hex) ? hex : null;
        }

        /// <summary>True when the colour (any case, optional '#') is in this palette.</summary>
        public bool ContainsColor(string hex)
        {
            string normalized = ThemeCatalog.NormalizeHex(hex);
            return normalized != null && _hexColors.Contains(normalized);
        }
    }

    /// <summary>
    /// Machine-readable theme palettes (issue #64, ADR-0023): loads and
    /// parses the embedded <c>theme.json</c> (served as
    /// <c>citech://guides/theme.json</c>) exactly once, infers the
    /// active theme from a page background colour, answers palette
    /// membership, and computes exact WCAG 2.1 contrast ratios.
    /// Core references no JSON package, so parsing uses the framework
    /// <see cref="JavaScriptSerializer"/> (System.Web.Extensions, net48).
    /// Pure Core logic — zero COM calls, zero file I/O beyond the
    /// embedded resource stream.
    /// </summary>
    public static class ThemeCatalog
    {
        /// <summary>Embedded resource carrying theme.json (csproj LogicalName).</summary>
        public const string EmbeddedResourceName = "CitechMcp.Core.Guides.theme.json";

        public const string DarkThemeName = "isa101_dark";
        public const string LightThemeName = "isa101_light";
        public const string VividThemeName = "vivid_dark";

        private static readonly string[] PreferredOrder = { DarkThemeName, LightThemeName, VividThemeName };

        private sealed class ThemeData
        {
            public string Version;
            public string DefaultThemeName;
            public double MinTextContrast;
            public double MinGraphicsContrast;
            public List<ThemeDefinition> Themes;
            public Dictionary<string, ThemeDefinition> ByName;
        }

        private static readonly Lazy<ThemeData> Data = new Lazy<ThemeData>(Load);

        public static string Version
        {
            get { return Data.Value.Version; }
        }

        public static string DefaultThemeName
        {
            get { return Data.Value.DefaultThemeName; }
        }

        public static double MinTextContrast
        {
            get { return Data.Value.MinTextContrast; }
        }

        public static double MinGraphicsContrast
        {
            get { return Data.Value.MinGraphicsContrast; }
        }

        public static IReadOnlyList<ThemeDefinition> AllThemes
        {
            get { return Data.Value.Themes; }
        }

        public static bool TryGetTheme(string name, out ThemeDefinition theme)
        {
            theme = null;
            if (string.IsNullOrWhiteSpace(name)) return false;

            return Data.Value.ByName.TryGetValue(name.Trim(), out theme);
        }

        /// <summary>
        /// Infers the active theme from a page background hex: the light
        /// theme's canvas/card colours, or any background whose WCAG
        /// relative luminance exceeds 0.5, map to <c>isa101_light</c>;
        /// everything else (including null/unknown) maps to the dark
        /// default <c>isa101_dark</c>.
        /// </summary>
        public static string InferThemeFromBackground(string backgroundHex)
        {
            string normalized = NormalizeHex(backgroundHex);
            if (normalized == null) return Data.Value.DefaultThemeName;

            ThemeDefinition light;
            if (TryGetTheme(LightThemeName, out light)
                && (string.Equals(normalized, light.CanvasHex, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(normalized, light.CardHex, StringComparison.OrdinalIgnoreCase)))
            {
                return LightThemeName;
            }

            return ComputeRelativeLuminance(normalized) > 0.5 ? LightThemeName : DarkThemeName;
        }

        public static bool IsColorInAnyTheme(string hex)
        {
            string themeName;
            return TryFindThemeContaining(hex, out themeName);
        }

        public static bool IsColorInTheme(string themeName, string hex)
        {
            ThemeDefinition theme;
            return TryGetTheme(themeName, out theme) && theme.ContainsColor(hex);
        }

        /// <summary>
        /// First theme (canonical order) whose palette contains the
        /// colour; false with a null name when no theme contains it.
        /// </summary>
        public static bool TryFindThemeContaining(string hex, out string themeName)
        {
            themeName = null;
            string normalized = NormalizeHex(hex);
            if (normalized == null) return false;

            foreach (ThemeDefinition theme in Data.Value.Themes)
            {
                if (theme.ContainsColor(normalized))
                {
                    themeName = theme.Name;
                    return true;
                }
            }

            return false;
        }

        /// <summary>All theme names (canonical order) whose palette contains the colour.</summary>
        public static IReadOnlyList<string> ThemeNamesContaining(string hex)
        {
            var names = new List<string>();
            string normalized = NormalizeHex(hex);
            if (normalized == null) return names;

            foreach (ThemeDefinition theme in Data.Value.Themes)
            {
                if (theme.ContainsColor(normalized)) names.Add(theme.Name);
            }

            return names;
        }

        /// <summary>
        /// Normalises "#RRGGBB"/"RRGGBB" (any case) to uppercase
        /// "#RRGGBB"; null when the value is not a 6-digit hex colour.
        /// </summary>
        public static string NormalizeHex(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return null;

            string trimmed = hex.Trim();
            if (!trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                trimmed = "#" + trimmed;
            }

            int rgb;
            return GraphicsColorValue.TryParseHex(trimmed, out rgb)
                ? GraphicsColorValue.ToHex(rgb)
                : null;
        }

        /// <summary>
        /// WCAG 2.1 relative luminance: sRGB channels linearized with
        /// the 0.04045 threshold, combined as
        /// 0.2126R + 0.7152G + 0.0722B.
        /// </summary>
        public static double ComputeRelativeLuminance(string hex)
        {
            int rgb;
            if (!TryParseHexOrThrow(hex, out rgb)) return 0.0;

            double r = Linearize((rgb >> 16) & 0xFF);
            double g = Linearize((rgb >> 8) & 0xFF);
            double b = Linearize(rgb & 0xFF);
            return 0.2126 * r + 0.7152 * g + 0.0722 * b;
        }

        /// <summary>
        /// Exact WCAG 2.1 contrast ratio (Llight + 0.05) / (Ldark + 0.05),
        /// in 1.0..21.0. Throws <see cref="FormatException"/> on a
        /// malformed hex (callers pass validated GraphicsColorValue hexes).
        /// </summary>
        public static double ComputeContrastRatio(string hexA, string hexB)
        {
            double luminanceA = ComputeRelativeLuminanceChecked(hexA);
            double luminanceB = ComputeRelativeLuminanceChecked(hexB);
            double lighter = Math.Max(luminanceA, luminanceB);
            double darker = Math.Min(luminanceA, luminanceB);
            return (lighter + 0.05) / (darker + 0.05);
        }

        private static double ComputeRelativeLuminanceChecked(string hex)
        {
            string normalized = NormalizeHex(hex);
            if (normalized == null)
            {
                throw new FormatException("Colour '" + (hex ?? "(null)")
                    + "' must be a #RRGGBB hex string (6 hex digits).");
            }

            return ComputeRelativeLuminance(normalized);
        }

        private static bool TryParseHexOrThrow(string hex, out int rgb)
        {
            string normalized = NormalizeHex(hex);
            if (normalized == null)
            {
                rgb = 0;
                return false;
            }

            return GraphicsColorValue.TryParseHex(normalized, out rgb);
        }

        private static double Linearize(int channel)
        {
            double c = channel / 255.0;
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        private static ThemeData Load()
        {
            string json;
            using (Stream stream = typeof(ThemeCatalog).Assembly.GetManifestResourceStream(EmbeddedResourceName))
            {
                if (stream == null)
                {
                    throw new InvalidOperationException(
                        "Built-in theme.json embedded resource '" + EmbeddedResourceName + "' is unavailable.");
                }

                using (var reader = new StreamReader(stream, Encoding.UTF8))
                {
                    json = reader.ReadToEnd();
                }
            }

            var serializer = new JavaScriptSerializer();
            object parsed = serializer.DeserializeObject(json);
            var root = parsed as Dictionary<string, object>;
            if (root == null)
            {
                throw new InvalidOperationException("Built-in theme.json is not a JSON object.");
            }

            var data = new ThemeData
            {
                Version = StringValue(root, "version") ?? string.Empty,
                DefaultThemeName = StringValue(root, "default_theme") ?? DarkThemeName,
                MinTextContrast = 4.5,
                MinGraphicsContrast = 3.0,
                Themes = new List<ThemeDefinition>(),
                ByName = new Dictionary<string, ThemeDefinition>(StringComparer.OrdinalIgnoreCase)
            };

            object wcagValue;
            var wcag = root.TryGetValue("wcag", out wcagValue) ? wcagValue as Dictionary<string, object> : null;
            if (wcag != null)
            {
                data.MinTextContrast = DoubleValue(wcag, "min_text_contrast", data.MinTextContrast);
                data.MinGraphicsContrast = DoubleValue(wcag, "min_graphics_contrast", data.MinGraphicsContrast);
            }

            object themesValue;
            var themesObject = root.TryGetValue("themes", out themesValue)
                ? themesValue as Dictionary<string, object>
                : null;
            if (themesObject != null)
            {
                foreach (KeyValuePair<string, object> entry in themesObject)
                {
                    var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    CollectHexTokens(entry.Value, tokens);
                    var definition = new ThemeDefinition(entry.Key, tokens);
                    data.Themes.Add(definition);
                    data.ByName[entry.Key] = definition;
                }
            }

            data.Themes.Sort(CompareThemeOrder);
            return data;
        }

        private static int CompareThemeOrder(ThemeDefinition left, ThemeDefinition right)
        {
            int rankLeft = Array.IndexOf(PreferredOrder, left.Name);
            int rankRight = Array.IndexOf(PreferredOrder, right.Name);
            if (rankLeft < 0) rankLeft = PreferredOrder.Length;
            if (rankRight < 0) rankRight = PreferredOrder.Length;
            int byRank = rankLeft.CompareTo(rankRight);
            return byRank != 0 ? byRank : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Recursively flatten a theme object: every string leaf that
        /// parses as a hex colour becomes a token keyed by its leaf name
        /// (non-hex leaves such as name/description are ignored).
        /// </summary>
        private static void CollectHexTokens(object node, Dictionary<string, string> tokens)
        {
            var dictionary = node as IDictionary;
            if (dictionary == null) return;

            foreach (DictionaryEntry entry in dictionary)
            {
                string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
                string text = entry.Value as string;
                if (text != null)
                {
                    string normalized = NormalizeHex(text);
                    if (normalized != null && !string.IsNullOrEmpty(key))
                    {
                        tokens[key] = normalized;
                    }
                }
                else if (entry.Value is IDictionary)
                {
                    CollectHexTokens(entry.Value, tokens);
                }
            }
        }

        private static string StringValue(Dictionary<string, object> values, string key)
        {
            object value;
            if (values == null || !values.TryGetValue(key, out value) || value == null) return null;
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        private static double DoubleValue(Dictionary<string, object> values, string key, double fallback)
        {
            object value;
            if (values == null || !values.TryGetValue(key, out value) || value == null) return fallback;

            try
            {
                return Convert.ToDouble(value, CultureInfo.InvariantCulture);
            }
            catch (FormatException)
            {
                return fallback;
            }
            catch (InvalidCastException)
            {
                return fallback;
            }
        }
    }
}
