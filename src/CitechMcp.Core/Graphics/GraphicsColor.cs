using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Shared static/animation colour value (ticket #44, ADR-0020
    /// Addendum §2). Two kinds exist:
    /// <list type="bullet">
    /// <item><b>Legacy palette</b>: an index <c>0..255</c> written through
    /// the <c>I2</c> <c>Attribute*Colour</c> members. <see cref="PaletteIndex"/>
    /// carries the index; the RGB fields are meaningless.</item>
    /// <item><b>TrueColor</b>: direct RGB packed <c>0x00RRGGBB</c> (NOT
    /// Win32 COLORREF BGR) written through the <c>I4</c>
    /// <c>Attribute*OnColourEx</c>/<c>OffColourEx</c> members.
    /// <see cref="OnRgb"/> == <see cref="OffRgb"/> means non-flashing;
    /// <c>OffRgb != OnRgb</c> is native Citect flashing.</item>
    /// </list>
    /// The unassigned animation-slot sentinel <c>0xFF000000</c>
    /// (<see cref="UnassignedRgb"/>) and the legacy palette read-back
    /// sentinel <c>-1</c> ("TrueColor, no palette equivalent") are
    /// never surfaced as colours.
    /// </summary>
    public sealed class GraphicsColorValue : IEquatable<GraphicsColorValue>
    {
        /// <summary>Unassigned-slot sentinel read by animation getters (0xFF000000 / -16777216).</summary>
        public const int UnassignedRgb = unchecked((int)0xFF000000);

        private GraphicsColorValue(bool isPalette, int? paletteIndex, int onRgb, int offRgb)
        {
            IsPalette = isPalette;
            PaletteIndex = paletteIndex;
            OnRgb = onRgb & 0x00FFFFFF;
            OffRgb = offRgb & 0x00FFFFFF;
        }

        /// <summary>True for a legacy palette colour; false for TrueColor.</summary>
        public bool IsPalette { get; }

        /// <summary>Palette index 0..255, or null for TrueColor values.</summary>
        public int? PaletteIndex { get; }

        /// <summary>Direct-RGB on colour (0x00RRGGBB); 0 for palette values.</summary>
        public int OnRgb { get; }

        /// <summary>Direct-RGB off (flash) colour; equals <see cref="OnRgb"/> when non-flashing.</summary>
        public int OffRgb { get; }

        /// <summary>Exact class/kind discriminator used by callers: true when this is a palette colour.</summary>
        public bool IsPaletteColour
        {
            get { return IsPalette; }
        }

        /// <summary>True when this is a flashing TrueColor (Off != On).</summary>
        public bool IsFlashing
        {
            get { return !IsPalette && OffRgb != OnRgb; }
        }

        /// <summary>Normalized uppercase "#RRGGBB" on colour, or null for palette values.</summary>
        public string Hex
        {
            get { return IsPalette ? null : ToHex(OnRgb); }
        }

        /// <summary>Normalized uppercase "#RRGGBB" flash colour, or null when non-flashing/palette.</summary>
        public string FlashHex
        {
            get { return IsFlashing ? ToHex(OffRgb) : null; }
        }

        /// <summary>Create a legacy palette colour. Throws outside 0..255.</summary>
        public static GraphicsColorValue FromPalette(int paletteIndex)
        {
            if (paletteIndex < 0 || paletteIndex > 255)
            {
                throw new ArgumentOutOfRangeException("paletteIndex", paletteIndex,
                    "Palette colour index must be between 0 and 255.");
            }

            return new GraphicsColorValue(true, paletteIndex, 0, 0);
        }

        /// <summary>
        /// Palette colour for a legacy read-back value, or null when the
        /// value is the "-1 no palette equivalent" sentinel (or otherwise
        /// out of range) — legacy -1 is never a bogus palette colour.
        /// </summary>
        public static GraphicsColorValue FromPaletteOrNull(int legacyValue)
        {
            return legacyValue >= 0 && legacyValue <= 255 ? FromPalette(legacyValue) : null;
        }

        /// <summary>Create a non-flashing TrueColor from "#RRGGBB" (case-insensitive).</summary>
        public static GraphicsColorValue FromHex(string hex)
        {
            return FromHex(hex, null);
        }

        /// <summary>Create a TrueColor from "#RRGGBB" plus an optional flash "#RRGGBB".</summary>
        public static GraphicsColorValue FromHex(string hex, string flashHex)
        {
            int onRgb;
            if (!TryParseHex(hex, out onRgb))
            {
                throw new FormatException("TrueColor value '" + (hex ?? "(null)")
                    + "' must be a #RRGGBB hex string (6 hex digits).");
            }

            int offRgb = onRgb;
            if (!string.IsNullOrEmpty(flashHex) && !TryParseHex(flashHex, out offRgb))
            {
                throw new FormatException("Flash colour '" + flashHex
                    + "' must be a #RRGGBB hex string (6 hex digits).");
            }

            return new GraphicsColorValue(false, null, onRgb, offRgb);
        }

        /// <summary>Create a TrueColor from direct-RGB on/off integers (0x00RRGGBB).</summary>
        public static GraphicsColorValue FromRgb(int onRgb, int offRgb)
        {
            return new GraphicsColorValue(false, null, onRgb, offRgb);
        }

        /// <summary>
        /// Decode an <c>Attribute*OnColourEx</c>/<c>OffColourEx</c> pair.
        /// Returns null when the on colour is the unassigned sentinel
        /// <see cref="UnassignedRgb"/>; an off sentinel falls back to the
        /// on colour (non-flashing).
        /// </summary>
        public static GraphicsColorValue Decode(int onColour, int offColour)
        {
            if (onColour == UnassignedRgb)
            {
                return null;
            }

            int off = offColour == UnassignedRgb ? onColour : offColour;
            return new GraphicsColorValue(false, null, onColour, off);
        }

        /// <summary>Nullable-pair overload of <see cref="Decode(int,int)"/> for read-back code.</summary>
        public static GraphicsColorValue DecodeOnOff(int? onColour, int? offColour)
        {
            if (!onColour.HasValue)
            {
                return null;
            }

            return Decode(onColour.Value, offColour ?? onColour.Value);
        }

        /// <summary>Parse "#RRGGBB" (case-insensitive) into direct RGB 0x00RRGGBB.</summary>
        public static bool TryParseHex(string text, out int rgb)
        {
            rgb = 0;
            if (text == null)
            {
                return false;
            }

            string trimmed = text.Trim();
            if (trimmed.Length != 7 || trimmed[0] != '#')
            {
                return false;
            }

            int value = 0;
            for (int i = 1; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                int digit;
                if (c >= '0' && c <= '9') digit = c - '0';
                else if (c >= 'a' && c <= 'f') digit = c - 'a' + 10;
                else if (c >= 'A' && c <= 'F') digit = c - 'A' + 10;
                else return false;
                value = (value << 4) | digit;
            }

            rgb = value;
            return true;
        }

        /// <summary>Format direct RGB as normalized uppercase "#RRGGBB".</summary>
        public static string ToHex(int rgb)
        {
            return "#" + (rgb & 0x00FFFFFF).ToString("X6", CultureInfo.InvariantCulture);
        }

        public bool Equals(GraphicsColorValue other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (IsPalette != other.IsPalette) return false;
            return IsPalette
                ? PaletteIndex == other.PaletteIndex
                : OnRgb == other.OnRgb && OffRgb == other.OffRgb;
        }

        public override bool Equals(object obj)
        {
            return Equals(obj as GraphicsColorValue);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = IsPalette ? 17 : 23;
                hash = (hash * 31) + (PaletteIndex ?? 0);
                hash = (hash * 31) + OnRgb;
                hash = (hash * 31) + OffRgb;
                return hash;
            }
        }

        public override string ToString()
        {
            return IsPalette
                ? "palette:" + PaletteIndex.Value.ToString(CultureInfo.InvariantCulture)
                : (IsFlashing ? Hex + "->" + FlashHex : Hex);
        }
    }

    /// <summary>
    /// Wire codec for static colour values (ticket #44). Accepted
    /// shapes, all backwards-compatible with the V1–V3 integer form:
    /// legacy integer <c>0..255</c> (palette); string <c>"#RRGGBB"</c>
    /// (TrueColor, case-insensitive); object
    /// <c>{ "color": "#RRGGBB", "flash_color": "#RRGGBB" }</c> with
    /// <c>"off_color"</c> accepted as an alias for <c>"flash_color"</c>
    /// (both present with conflicting values fails; equal values are
    /// non-flashing). Anything else fails fast with a validation
    /// message before Graphics Builder is touched.
    /// </summary>
    public static class GraphicsColorCodec
    {
        public static bool TryParse(object value, out GraphicsColorValue color, out string error)
        {
            color = null;
            error = null;

            if (value == null)
            {
                error = "Colour value must not be null.";
                return false;
            }

            // Legacy palette integer (integral JSON numbers arrive as
            // int/long/double depending on the dispatch layer).
            int paletteIndex;
            if (TryToPaletteIndex(value, out paletteIndex))
            {
                if (paletteIndex < 0 || paletteIndex > 255)
                {
                    error = "Palette colour index " + paletteIndex.ToString(CultureInfo.InvariantCulture)
                        + " is out of range; legacy palette colours must be integers between 0 and 255.";
                    return false;
                }

                color = GraphicsColorValue.FromPalette(paletteIndex);
                return true;
            }

            string text = value as string;
            if (text != null)
            {
                int rgb;
                if (GraphicsColorValue.TryParseHex(text, out rgb))
                {
                    color = GraphicsColorValue.FromRgb(rgb, rgb);
                    return true;
                }

                error = "Colour string '" + text + "' must be a #RRGGBB TrueColor hex string "
                    + "(e.g. \"#FF8000\") or a legacy palette integer between 0 and 255.";
                return false;
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary != null)
            {
                return TryParseObjectForm(dictionary, out color, out error);
            }

            error = "Colour value of type " + value.GetType().Name
                + " is not accepted; use a legacy palette integer (0-255), a \"#RRGGBB\" string, "
                + "or a { color, flash_color } object.";
            return false;
        }

        public static GraphicsColorValue Parse(object value)
        {
            GraphicsColorValue color;
            string error;
            if (!TryParse(value, out color, out error))
            {
                throw new FormatException(error);
            }

            return color;
        }

        private static bool TryParseObjectForm(IDictionary dictionary, out GraphicsColorValue color, out string error)
        {
            color = null;
            error = null;

            string colorHex = null;
            string flashHex = null;
            string offHex = null;
            bool hasFlash = false;
            bool hasOff = false;

            foreach (DictionaryEntry entry in dictionary)
            {
                string key = (Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty).Trim();
                if (string.Equals(key, "color", StringComparison.OrdinalIgnoreCase))
                {
                    colorHex = entry.Value as string;
                    if (colorHex == null)
                    {
                        error = "Colour object 'color' must be a \"#RRGGBB\" string.";
                        return false;
                    }
                }
                else if (string.Equals(key, "flash_color", StringComparison.OrdinalIgnoreCase))
                {
                    flashHex = entry.Value as string;
                    hasFlash = true;
                    if (flashHex == null)
                    {
                        error = "Colour object 'flash_color' must be a \"#RRGGBB\" string.";
                        return false;
                    }
                }
                else if (string.Equals(key, "off_color", StringComparison.OrdinalIgnoreCase))
                {
                    offHex = entry.Value as string;
                    hasOff = true;
                    if (offHex == null)
                    {
                        error = "Colour object 'off_color' must be a \"#RRGGBB\" string.";
                        return false;
                    }
                }
                else
                {
                    error = "Colour object contains unknown property '" + entry.Key
                        + "'; allowed properties are: color, flash_color, off_color.";
                    return false;
                }
            }

            if (colorHex == null)
            {
                error = "Colour object requires a 'color' \"#RRGGBB\" string.";
                return false;
            }

            int onRgb;
            if (!GraphicsColorValue.TryParseHex(colorHex, out onRgb))
            {
                error = "Colour object 'color' value '" + colorHex
                    + "' must be a #RRGGBB hex string (6 hex digits).";
                return false;
            }

            string effectiveFlashHex = null;
            if (hasFlash && hasOff)
            {
                int flashRgb;
                int aliasOffRgb;
                if (!GraphicsColorValue.TryParseHex(flashHex, out flashRgb)
                    || !GraphicsColorValue.TryParseHex(offHex, out aliasOffRgb))
                {
                    error = "Colour object 'flash_color'/'off_color' values must be #RRGGBB hex strings.";
                    return false;
                }

                if (flashRgb != aliasOffRgb)
                {
                    error = "Colour object supplies conflicting 'flash_color' ('" + flashHex
                        + "') and 'off_color' ('" + offHex + "') values; pass only one flashing colour.";
                    return false;
                }

                effectiveFlashHex = flashHex;
            }
            else if (hasFlash)
            {
                effectiveFlashHex = flashHex;
            }
            else if (hasOff)
            {
                effectiveFlashHex = offHex;
            }

            int offRgb = onRgb;
            if (effectiveFlashHex != null && !GraphicsColorValue.TryParseHex(effectiveFlashHex, out offRgb))
            {
                error = "Colour object flashing value '" + effectiveFlashHex
                    + "' must be a #RRGGBB hex string (6 hex digits).";
                return false;
            }

            color = GraphicsColorValue.FromRgb(onRgb, offRgb);
            return true;
        }

        private static bool TryToPaletteIndex(object value, out int result)
        {
            result = 0;
            if (value is int) { result = (int)value; return true; }
            if (value is short) { result = (short)value; return true; }
            if (value is byte) { result = (byte)value; return true; }
            if (value is long)
            {
                long l = (long)value;
                if (l < int.MinValue || l > int.MaxValue) return false;
                result = (int)l;
                return true;
            }

            if (value is double)
            {
                double d = (double)value;
                if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Truncate(d)
                    || d < int.MinValue || d > int.MaxValue)
                {
                    return false;
                }

                result = (int)d;
                return true;
            }

            if (value is float)
            {
                float f = (float)value;
                if (float.IsNaN(f) || float.IsInfinity(f) || f != Math.Truncate(f)) return false;
                result = (int)f;
                return true;
            }

            if (value is uint)
            {
                uint u = (uint)value;
                if (u > int.MaxValue) return false;
                result = (int)u;
                return true;
            }

            return false;
        }
    }
}
