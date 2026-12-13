using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using CitechMcp.Core.Environment;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Gradient fill styling (ticket #52, ADR-0021 §2): spike-locked
    /// <c>AttributeGradientMode</c> codes 0=off, 1=left_to_right,
    /// 2=right_to_left, 3=top_to_bottom, 4=bottom_to_top,
    /// 5=horizontal_edge_to_middle, 6=middle_to_horizontal_edge,
    /// 7=vertical_edge_to_middle, 8=middle_to_vertical_edge.
    /// <see cref="Color"/> is the on colour; <see cref="OffColor"/> is an
    /// optional explicit off/flash colour (null means Off == On, or the
    /// flashing pair carried by a flashing <see cref="Color"/>).
    /// </summary>
    public sealed class GradientStyleSpec
    {
        private string _mode;
        private int _modeCode;

        public GradientStyleSpec()
        {
            _mode = "off";
            _modeCode = 0;
        }

        public string Mode
        {
            get { return _mode; }
            set
            {
                _mode = value == null ? null : value.Trim().ToLowerInvariant().Replace("-", "_");
                int code;
                string ignored;
                if (_mode != null && VisualDesignStyling.TryParseGradientMode(_mode, out code, out ignored))
                {
                    _modeCode = code;
                }
            }
        }

        public int ModeCode
        {
            get { return _modeCode; }
            set
            {
                _modeCode = value;
                _mode = VisualDesignStyling.GradientModeName(value);
            }
        }

        /// <summary>Alias for <see cref="ModeCode"/>.</summary>
        public int TypeCode
        {
            get { return ModeCode; }
            set { ModeCode = value; }
        }

        /// <summary>On (start) colour, or null when no colour was supplied.</summary>
        public GraphicsColorValue Color { get; set; }

        /// <summary>British-spelling alias for <see cref="Color"/>.</summary>
        public GraphicsColorValue Colour
        {
            get { return Color; }
            set { Color = value; }
        }

        /// <summary>Explicit off/flash colour; null when Off follows <see cref="Color"/>.</summary>
        public GraphicsColorValue OffColor { get; set; }

        /// <summary>Effective direct-RGB on colour (0 when omitted).</summary>
        public int OnRgb
        {
            get { return Color != null ? Color.OnRgb : 0; }
        }

        /// <summary>Effective direct-RGB off colour (OffColor wins, then a flashing Color, else On).</summary>
        public int OffRgb
        {
            get
            {
                if (OffColor != null) return OffColor.OnRgb;
                return Color != null ? Color.OffRgb : 0;
            }
        }

        public Dictionary<string, object> ToDictionary()
        {
            var entry = new Dictionary<string, object>
            {
                { "mode", Mode },
                { "mode_code", ModeCode }
            };
            if (Color != null) entry["color"] = FillAndDisplayAnimationWire.ColorValue(Color);
            if (OffColor != null) entry["flash_color"] = FillAndDisplayAnimationWire.ColorValue(OffColor);
            return entry;
        }
    }

    /// <summary>
    /// 3D effect styling (ticket #52, ADR-0021 §2): spike-locked
    /// <c>Attribute3dEffects</c> codes 0=none, 1=raised, 2=lowered,
    /// 3=shadowed, 4=embossed, plus <c>Attribute3dEffectDepth</c>
    /// 1..32 and the six direct-RGB shadow/highlight/lowlight colours.
    /// </summary>
    public sealed class Effect3dSpec
    {
        private string _style;
        private int _styleCode;

        public Effect3dSpec()
        {
            _style = "none";
            _styleCode = 0;
        }

        public string Style
        {
            get { return _style; }
            set
            {
                _style = value == null ? null : value.Trim().ToLowerInvariant().Replace("-", "_");
                int code;
                string ignored;
                if (_style != null && VisualDesignStyling.TryParseEffectStyle(_style, out code, out ignored))
                {
                    _styleCode = code;
                }
            }
        }

        public int StyleCode
        {
            get { return _styleCode; }
            set
            {
                _styleCode = value;
                _style = VisualDesignStyling.EffectStyleName(value);
            }
        }

        /// <summary>Alias for <see cref="StyleCode"/>.</summary>
        public int ModeCode
        {
            get { return StyleCode; }
            set { StyleCode = value; }
        }

        /// <summary><c>Attribute3dEffectDepth</c> 1..32, or null when omitted.</summary>
        public int? Depth { get; set; }

        public GraphicsColorValue ShadowColor { get; set; }

        public GraphicsColorValue HighlightColor { get; set; }

        public GraphicsColorValue LowlightColor { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            var entry = new Dictionary<string, object>
            {
                { "style", Style },
                { "style_code", StyleCode }
            };
            if (Depth.HasValue) entry["depth"] = Depth.Value;
            if (ShadowColor != null) entry["shadow_color"] = FillAndDisplayAnimationWire.ColorValue(ShadowColor);
            if (HighlightColor != null) entry["highlight_color"] = FillAndDisplayAnimationWire.ColorValue(HighlightColor);
            if (LowlightColor != null) entry["lowlight_color"] = FillAndDisplayAnimationWire.ColorValue(LowlightColor);
            return entry;
        }
    }

    /// <summary>
    /// Styled button binding (ticket #52, ADR-0021 §5):
    /// <c>PropertiesButtonPutEx(nType, text, font, library, element,
    /// fillUp, fillDown)</c> with spike-locked type codes 0=text,
    /// 1=border_3d_target, 2=border_target, 3=target, 4=symbol,
    /// 5=xp_text, 6=xp_symbol. Fill colours are write-only in practice
    /// (inspect reads only the 6-out BOOL shape — never promised here).
    /// </summary>
    public sealed class ButtonStyleSpec
    {
        private string _type;
        private int _typeCode;

        public ButtonStyleSpec()
        {
            _type = "text";
            _typeCode = 0;
        }

        public string Type
        {
            get { return _type; }
            set
            {
                _type = value == null ? null : value.Trim().ToLowerInvariant().Replace("-", "_");
                int code;
                string ignored;
                if (_type != null && VisualDesignStyling.TryParseButtonType(_type, out code, out ignored))
                {
                    _typeCode = code;
                }
            }
        }

        public int TypeCode
        {
            get { return _typeCode; }
            set
            {
                _typeCode = value;
                _type = VisualDesignStyling.ButtonTypeName(value);
            }
        }

        /// <summary>Lonely alias kept for callers using the COM <c>nType</c> name.</summary>
        public int ModeCode
        {
            get { return TypeCode; }
            set { TypeCode = value; }
        }

        public string Text { get; set; }

        public string Font { get; set; }

        /// <summary>Library stem (normalized; `.ctl` suffix stripped at parse time).</summary>
        public string LibraryName { get; set; }

        public string SymbolName { get; set; }

        public GraphicsColorValue FillColorUp { get; set; }

        public GraphicsColorValue FillColorDown { get; set; }

        /// <summary>True when a library and/or symbol was supplied (offline pre-validation applies).</summary>
        public bool HasLibraryOrSymbol
        {
            get
            {
                return !string.IsNullOrWhiteSpace(LibraryName)
                    || !string.IsNullOrWhiteSpace(SymbolName);
            }
        }

        public bool HasLibrarySymbol
        {
            get { return HasLibraryOrSymbol; }
        }

        /// <summary>Direct-RGB fill-up (0 when omitted).</summary>
        public int FillUpRgb
        {
            get { return FillColorUp != null ? FillColorUp.OnRgb : 0; }
        }

        /// <summary>Direct-RGB fill-down (0 when omitted).</summary>
        public int FillDownRgb
        {
            get { return FillColorDown != null ? FillColorDown.OnRgb : 0; }
        }

        public Dictionary<string, object> ToDictionary()
        {
            var entry = new Dictionary<string, object>
            {
                { "type", Type },
                { "type_code", TypeCode }
            };
            if (Text != null) entry["text"] = Text;
            if (Font != null) entry["font"] = Font;
            if (LibraryName != null) entry["library_name"] = LibraryName;
            if (SymbolName != null) entry["symbol_name"] = SymbolName;
            if (FillColorUp != null) entry["fill_color_up"] = FillAndDisplayAnimationWire.ColorValue(FillColorUp);
            if (FillColorDown != null) entry["fill_color_down"] = FillAndDisplayAnimationWire.ColorValue(FillColorDown);
            return entry;
        }
    }

    /// <summary>
    /// Full alarm-indicator styling (ticket #52, ADR-0021 §4). All
    /// members are optional (null = not supplied / preserve); ranges are
    /// spike-locked live bounds validated offline (BorderWidth 1..20 —
    /// 0 fails live; BorderPadding 0..100; FlagLocation 0..7;
    /// EquipHierarchy 0..2).
    /// </summary>
    public sealed class AlarmIndicatorStyleSpec
    {
        private int? _flagLocation;
        private int? _equipHierarchy;

        /// <summary>Direct-RGB frame colour (<c>AlarmIndicatorSetFrameColor</c>, US spelling).</summary>
        public GraphicsColorValue FrameColor { get; set; }

        public int? BorderWidth { get; set; }

        public int? BorderPadding { get; set; }

        public bool? BorderIsInside { get; set; }

        public bool? FlagEnabled { get; set; }

        public int? FlagLocation
        {
            get { return _flagLocation; }
            set { _flagLocation = value; }
        }

        public string FlagLocationName
        {
            get { return _flagLocation.HasValue ? VisualDesignStyling.AlarmFlagLocationName(_flagLocation.Value) : null; }
            set
            {
                int code;
                string ignored;
                _flagLocation = value != null && VisualDesignStyling.TryParseAlarmFlagLocation(value, out code, out ignored)
                    ? (int?)code
                    : null;
            }
        }

        public int? EquipHierarchy
        {
            get { return _equipHierarchy; }
            set { _equipHierarchy = value; }
        }

        public string EquipHierarchyName
        {
            get { return _equipHierarchy.HasValue ? VisualDesignStyling.AlarmEquipHierarchyName(_equipHierarchy.Value) : null; }
            set
            {
                int code;
                string ignored;
                _equipHierarchy = value != null && VisualDesignStyling.TryParseAlarmEquipHierarchy(value, out code, out ignored)
                    ? (int?)code
                    : null;
            }
        }

        public bool? Include { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            var entry = new Dictionary<string, object>();
            if (FrameColor != null) entry["frame_color"] = FillAndDisplayAnimationWire.ColorValue(FrameColor);
            if (BorderWidth.HasValue) entry["border_width"] = BorderWidth.Value;
            if (BorderPadding.HasValue) entry["border_padding"] = BorderPadding.Value;
            if (BorderIsInside.HasValue) entry["border_is_inside"] = BorderIsInside.Value;
            if (FlagEnabled.HasValue) entry["flag_enabled"] = FlagEnabled.Value;
            if (_flagLocation.HasValue)
            {
                entry["flag_location"] = _flagLocation.Value;
                entry["flag_location_name"] = FlagLocationName;
            }

            if (_equipHierarchy.HasValue)
            {
                entry["equip_hierarchy"] = _equipHierarchy.Value;
                entry["equip_hierarchy_name"] = EquipHierarchyName;
            }

            if (Include.HasValue) entry["include"] = Include.Value;
            return entry;
        }
    }

    /// <summary>
    /// Pure offline parsers, spike-locked enum tables, TrueColor-only
    /// colour parsing, button-symbol catalog pre-validation, and class
    /// gates for ticket #52 visual design styling (ADR-0021 Phase-0
    /// Spike Addendum §§1–5). No Graphics Builder or filesystem contact:
    /// catalog validation runs against the V3 cached directory catalog
    /// exactly like <see cref="SymbolSetAnimation"/>.
    /// </summary>
    public static class VisualDesignStyling
    {
        // ------------------------------------------------------------------
        // Enum tables (spike-locked)
        // ------------------------------------------------------------------

        public static string TextAlignName(int code)
        {
            switch (code)
            {
                case 0: return "left";
                case 1: return "right";
                case 2: return "center";
                default: return null;
            }
        }

        public static bool TryParseTextAlign(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text == null)
            {
                error = "'text_align' must be one of: left, right, center.";
                return false;
            }

            switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "left": code = 0; return true;
                case "right": code = 1; return true;
                case "center": code = 2; return true;
                default:
                    error = "'text_align' '" + text + "' is not supported; must be one of: left, right, center.";
                    return false;
            }
        }

        /// <summary>String overload used by DTO sync setters.</summary>
        public static bool TryParseTextAlign(string value, out int code, out string error)
        {
            return TryParseTextAlign((object)value, out code, out error);
        }

        /// <summary>
        /// <c>text_style</c> bitmask: int 0..15 or an array of
        /// bold(1)/italic(2)/underline(4)/strikeout(8) names.
        /// </summary>
        public static bool TryParseTextStyle(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            if (value == null)
            {
                error = "'text_style' must be an integer bitmask (0-15) or an array of style names (bold, italic, underline, strikeout).";
                return false;
            }

            if (value is string || value is IDictionary)
            {
                error = "'text_style' must be an integer bitmask (0-15) or an array of style names (bold, italic, underline, strikeout); a single style name string is not accepted.";
                return false;
            }

            IEnumerable enumerable = value as IEnumerable;
            if (enumerable != null)
            {
                int mask = 0;
                foreach (object item in enumerable)
                {
                    string text = item as string;
                    if (text == null)
                    {
                        error = "'text_style' entries must be style name strings (bold, italic, underline, strikeout).";
                        return false;
                    }

                    int bit;
                    switch (text.Trim().ToLowerInvariant())
                    {
                        case "bold": bit = 1; break;
                        case "italic": bit = 2; break;
                        case "underline": bit = 4; break;
                        case "strikeout": bit = 8; break;
                        default:
                            error = "'text_style' entry '" + text + "' is not supported; allowed names are: bold, italic, underline, strikeout.";
                            return false;
                    }

                    mask |= bit;
                }

                code = mask;
                return true;
            }

            int parsed;
            if (!FillAndDisplayAnimationParser.TryParseInt(value, out parsed))
            {
                error = "'text_style' must be an integer bitmask (0-15) or an array of style names (bold, italic, underline, strikeout).";
                return false;
            }

            if (parsed < 0 || parsed > 15)
            {
                error = "'text_style' " + parsed + " is out of range; the AttributeTextStyle bitmask accepts 0..15 (1=bold, 2=italic, 4=underline, 8=strikeout; ADR-0021 §1).";
                return false;
            }

            code = parsed;
            return true;
        }

        public static string LineStyleName(int code)
        {
            switch (code)
            {
                case 0: return "solid";
                case 1: return "dashed";
                case 2: return "dot";
                case 3: return "dash_dot";
                case 4: return "dash_dot_dot";
                default: return null;
            }
        }

        public static bool TryParseLineStyle(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text == null)
            {
                error = "'line_style' must be one of: solid, dashed, dot, dash_dot, dash_dot_dot (there is no 'none' line style; borderless cards use rectangle_style 'none' on SquareV3, ADR-0021 §2).";
                return false;
            }

            switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "solid": code = 0; return true;
                case "dashed": code = 1; return true;
                case "dot": code = 2; return true;
                case "dash_dot": code = 3; return true;
                case "dash_dot_dot": code = 4; return true;
                default:
                    error = "'line_style' '" + text + "' is not supported; must be one of: solid, dashed, dot, dash_dot, dash_dot_dot (no 'none' value exists, ADR-0021 §2).";
                    return false;
            }
        }

        public static bool TryParseLineStyle(string value, out int code, out string error)
        {
            return TryParseLineStyle((object)value, out code, out error);
        }

        public static string RectangleStyleName(int code)
        {
            switch (code)
            {
                case 0: return "none";
                case 1: return "border";
                case 2: return "extra_line";
                case 3: return "border_extra_line";
                default: return null;
            }
        }

        public static bool TryParseRectangleStyle(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text == null)
            {
                error = "'rectangle_style' must be one of: none, border, extra_line, border_extra_line.";
                return false;
            }

            switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "none": code = 0; return true;
                case "border": code = 1; return true;
                case "extra_line": code = 2; return true;
                case "border_extra_line": code = 3; return true;
                default:
                    error = "'rectangle_style' '" + text + "' is not supported; must be one of: none, border, extra_line, border_extra_line.";
                    return false;
            }
        }

        public static bool TryParseRectangleStyle(string value, out int code, out string error)
        {
            return TryParseRectangleStyle((object)value, out code, out error);
        }

        public static string EllipseStyleName(int code)
        {
            switch (code)
            {
                case 0: return "normal";
                case 1: return "pie";
                case 2: return "arc";
                default: return null;
            }
        }

        public static bool TryParseEllipseStyle(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text == null)
            {
                error = "'ellipse_style' must be one of: normal, pie, arc.";
                return false;
            }

            switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "normal": code = 0; return true;
                case "pie": code = 1; return true;
                case "arc": code = 2; return true;
                default:
                    error = "'ellipse_style' '" + text + "' is not supported; must be one of: normal, pie, arc.";
                    return false;
            }
        }

        public static bool TryParseEllipseStyle(string value, out int code, out string error)
        {
            return TryParseEllipseStyle((object)value, out code, out error);
        }

        public static string GradientModeName(int code)
        {
            switch (code)
            {
                case 0: return "off";
                case 1: return "left_to_right";
                case 2: return "right_to_left";
                case 3: return "top_to_bottom";
                case 4: return "bottom_to_top";
                case 5: return "horizontal_edge_to_middle";
                case 6: return "middle_to_horizontal_edge";
                case 7: return "vertical_edge_to_middle";
                case 8: return "middle_to_vertical_edge";
                default: return null;
            }
        }

        public static bool TryParseGradientMode(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text == null)
            {
                error = "'gradient.mode' must be one of: off, left_to_right, right_to_left, top_to_bottom, bottom_to_top, horizontal_edge_to_middle, middle_to_horizontal_edge, vertical_edge_to_middle, middle_to_vertical_edge.";
                return false;
            }

            switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "off": code = 0; return true;
                case "left_to_right": code = 1; return true;
                case "right_to_left": code = 2; return true;
                case "top_to_bottom": code = 3; return true;
                case "bottom_to_top": code = 4; return true;
                case "horizontal_edge_to_middle": code = 5; return true;
                case "middle_to_horizontal_edge": code = 6; return true;
                case "vertical_edge_to_middle": code = 7; return true;
                case "middle_to_vertical_edge": code = 8; return true;
                default:
                    error = "'gradient.mode' '" + text + "' is not supported; must be one of: off, left_to_right, right_to_left, top_to_bottom, bottom_to_top, horizontal_edge_to_middle, middle_to_horizontal_edge, vertical_edge_to_middle, middle_to_vertical_edge.";
                    return false;
            }
        }

        public static bool TryParseGradientMode(string value, out int code, out string error)
        {
            return TryParseGradientMode((object)value, out code, out error);
        }

        public static string EffectStyleName(int code)
        {
            switch (code)
            {
                case 0: return "none";
                case 1: return "raised";
                case 2: return "lowered";
                case 3: return "shadowed";
                case 4: return "embossed";
                default: return null;
            }
        }

        public static bool TryParseEffectStyle(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text == null)
            {
                error = "'effect_3d.style' must be one of: none, raised, lowered, shadowed, embossed.";
                return false;
            }

            switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
            {
                case "none": code = 0; return true;
                case "raised": code = 1; return true;
                case "lowered": code = 2; return true;
                case "shadowed": code = 3; return true;
                case "embossed": code = 4; return true;
                default:
                    error = "'effect_3d.style' '" + text + "' is not supported; must be one of: none, raised, lowered, shadowed, embossed.";
                    return false;
            }
        }

        public static bool TryParseEffectStyle(string value, out int code, out string error)
        {
            return TryParseEffectStyle((object)value, out code, out error);
        }

        public static string ButtonTypeName(int code)
        {
            switch (code)
            {
                case 0: return "text";
                case 1: return "border_3d_target";
                case 2: return "border_target";
                case 3: return "target";
                case 4: return "symbol";
                case 5: return "xp_text";
                case 6: return "xp_symbol";
                default: return null;
            }
        }

        public static bool TryParseButtonType(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text != null)
            {
                switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
                {
                    case "text": code = 0; return true;
                    case "border_3d_target": code = 1; return true;
                    case "border_target": code = 2; return true;
                    case "target": code = 3; return true;
                    case "symbol": code = 4; return true;
                    case "xp_text": code = 5; return true;
                    case "xp_symbol": code = 6; return true;
                    default:
                        error = "'button.type' '" + text + "' is not supported; must be one of: text, border_3d_target, border_target, target, symbol, xp_text, xp_symbol (codes 0-6).";
                        return false;
                }
            }

            int parsed;
            if (!FillAndDisplayAnimationParser.TryParseInt(value, out parsed))
            {
                error = "'button.type' must be one of: text, border_3d_target, border_target, target, symbol, xp_text, xp_symbol (codes 0-6).";
                return false;
            }

            if (parsed < 0 || parsed > 6)
            {
                error = "'button.type' code " + parsed + " is out of range; PropertiesButtonPutEx accepts types 0..6 (ADR-0021 §5).";
                return false;
            }

            code = parsed;
            return true;
        }

        public static bool TryParseButtonType(string value, out int code, out string error)
        {
            return TryParseButtonType((object)value, out code, out error);
        }

        public static string AlarmFlagLocationName(int code)
        {
            switch (code)
            {
                case 0: return "top_left";
                case 1: return "center_left";
                case 2: return "bottom_left";
                case 3: return "top_center";
                case 4: return "bottom_center";
                case 5: return "top_right";
                case 6: return "center_right";
                case 7: return "bottom_right";
                default: return null;
            }
        }

        public static bool TryParseAlarmFlagLocation(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text != null)
            {
                switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
                {
                    case "top_left": code = 0; return true;
                    case "center_left": code = 1; return true;
                    case "bottom_left": code = 2; return true;
                    case "top_center": code = 3; return true;
                    case "bottom_center": code = 4; return true;
                    case "top_right": code = 5; return true;
                    case "center_right": code = 6; return true;
                    case "bottom_right": code = 7; return true;
                    default:
                        error = "'alarm_indicator_style.flag_location' '" + text + "' is not supported; must be a code 0-7 or one of: top_left, center_left, bottom_left, top_center, bottom_center, top_right, center_right, bottom_right.";
                        return false;
                }
            }

            int parsed;
            if (!FillAndDisplayAnimationParser.TryParseInt(value, out parsed))
            {
                error = "'alarm_indicator_style.flag_location' must be a code 0-7 or a location name (top_left, center_left, bottom_left, top_center, bottom_center, top_right, center_right, bottom_right).";
                return false;
            }

            if (parsed < 0 || parsed > 7)
            {
                error = "'alarm_indicator_style.flag_location' code " + parsed + " is out of range; AlarmIndicatorSetFlagLocation accepts 0..7 (ADR-0021 §4).";
                return false;
            }

            code = parsed;
            return true;
        }

        public static bool TryParseAlarmFlagLocation(string value, out int code, out string error)
        {
            return TryParseAlarmFlagLocation((object)value, out code, out error);
        }

        public static string AlarmEquipHierarchyName(int code)
        {
            switch (code)
            {
                case 0: return "equipment_and_children";
                case 1: return "equipment_only";
                case 2: return "children_only";
                default: return null;
            }
        }

        public static bool TryParseAlarmEquipHierarchy(object value, out int code, out string error)
        {
            code = -1;
            error = null;
            string text = value as string;
            if (text != null)
            {
                switch (text.Trim().ToLowerInvariant().Replace("-", "_"))
                {
                    case "equipment_and_children": code = 0; return true;
                    case "equipment_only": code = 1; return true;
                    case "children_only": code = 2; return true;
                    default:
                        error = "'alarm_indicator_style.equip_hierarchy' '" + text + "' is not supported; must be a code 0-2 or one of: equipment_and_children, equipment_only, children_only.";
                        return false;
                }
            }

            int parsed;
            if (!FillAndDisplayAnimationParser.TryParseInt(value, out parsed))
            {
                error = "'alarm_indicator_style.equip_hierarchy' must be a code 0-2 or a hierarchy name (equipment_and_children, equipment_only, children_only).";
                return false;
            }

            if (parsed < 0 || parsed > 2)
            {
                error = "'alarm_indicator_style.equip_hierarchy' code " + parsed + " is out of range; AlarmIndicatorSetEquipHierarchy accepts 0..2 (ADR-0021 §4).";
                return false;
            }

            code = parsed;
            return true;
        }

        public static bool TryParseAlarmEquipHierarchy(string value, out int code, out string error)
        {
            return TryParseAlarmEquipHierarchy((object)value, out code, out error);
        }

        // ------------------------------------------------------------------
        // TrueColor-only colours (gradient/effect/button/alarm frame)
        // ------------------------------------------------------------------

        /// <summary>
        /// Parse a colour that can only be written as direct RGB
        /// 0x00RRGGBB through an I4 member (no legacy palette lane):
        /// "#RRGGBB" strings, {color, flash_color} objects, typed
        /// TrueColor values, and integral direct-RGB values above the
        /// palette range are accepted; legacy palette indices (0..255)
        /// are rejected offline.
        /// </summary>
        public static bool TryParseTrueColor(object value, string field, out GraphicsColorValue color, out string error)
        {
            color = null;
            error = null;
            string fieldName = string.IsNullOrWhiteSpace(field) ? "color" : field.Trim();

            GraphicsColorValue typed = value as GraphicsColorValue;
            if (typed != null)
            {
                if (typed.IsPalette)
                {
                    error = "'" + fieldName + "' must be a TrueColor \"#RRGGBB\" value; legacy palette colours cannot be written through the direct-RGB member.";
                    return false;
                }

                color = typed;
                return true;
            }

            if (IsIntegralNumber(value))
            {
                int parsed;
                if (!FillAndDisplayAnimationParser.TryParseInt(value, out parsed))
                {
                    error = "'" + fieldName + "' must be a TrueColor \"#RRGGBB\" value.";
                    return false;
                }

                if (parsed < 0 || parsed > 0x00FFFFFF)
                {
                    error = "'" + fieldName + "' direct-RGB value " + parsed + " is out of range (0x00RRGGBB).";
                    return false;
                }

                if (parsed <= 255)
                {
                    error = "'" + fieldName + "' must be a TrueColor \"#RRGGBB\" value; legacy palette index " + parsed
                        + " cannot be written through the direct-RGB member.";
                    return false;
                }

                color = GraphicsColorValue.FromRgb(parsed, parsed);
                return true;
            }

            string codecError;
            GraphicsColorValue parsedColor;
            if (!GraphicsColorCodec.TryParse(value, out parsedColor, out codecError))
            {
                error = "'" + fieldName + "' " + codecError;
                return false;
            }

            if (parsedColor.IsPalette)
            {
                error = "'" + fieldName + "' must be a TrueColor \"#RRGGBB\" value; legacy palette index "
                    + parsedColor.PaletteIndex.Value + " cannot be written through the direct-RGB member.";
                return false;
            }

            color = parsedColor;
            return true;
        }

        private static bool IsIntegralNumber(object value)
        {
            return value is int || value is short || value is byte || value is long
                || value is uint || value is double || value is float || value is decimal;
        }

        // ------------------------------------------------------------------
        // Block parsers: gradient / effect_3d / button / alarm_indicator_style
        // ------------------------------------------------------------------

        public static bool TryParseGradient(object value, out GradientStyleSpec result, out string error)
        {
            result = null;
            error = null;
            GradientStyleSpec typed = value as GradientStyleSpec;
            if (typed != null)
            {
                return ValidateGradient(typed, out result, out error);
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary == null)
            {
                error = "'gradient' must be an object with a mode (and optional color); pass explicit null to reset AttributeGradientMode to 0.";
                return false;
            }

            string unknown;
            if (RejectUnknownKeys(dictionary,
                new[] { "mode", "mode_code", "color", "colour", "flash_color", "off_color", "off_colour" },
                "gradient", out unknown))
            {
                error = unknown;
                return false;
            }

            int modeCode;
            object fieldValue;
            if (TryGet(dictionary, "mode", out fieldValue) && fieldValue != null)
            {
                if (!TryParseGradientMode(fieldValue, out modeCode, out error)) return false;
            }
            else if (TryGet(dictionary, "mode_code", out fieldValue) && fieldValue != null)
            {
                int parsed;
                if (!FillAndDisplayAnimationParser.TryParseInt(fieldValue, out parsed) || parsed < 0 || parsed > 8)
                {
                    error = "'gradient.mode_code' must be an integer between 0 and 8.";
                    return false;
                }

                modeCode = parsed;
            }
            else
            {
                error = "'gradient.mode' is required and must be one of: off, left_to_right, right_to_left, top_to_bottom, bottom_to_top, horizontal_edge_to_middle, middle_to_horizontal_edge, vertical_edge_to_middle, middle_to_vertical_edge.";
                return false;
            }

            GraphicsColorValue color = null;
            if (TryGet(dictionary, "color", out fieldValue) || TryGet(dictionary, "colour", out fieldValue))
            {
                if (!TryParseTrueColor(fieldValue, "gradient.color", out color, out error)) return false;
            }

            GraphicsColorValue offColor = null;
            bool hasFlash = TryGet(dictionary, "flash_color", out fieldValue) && fieldValue != null;
            GraphicsColorValue flashColor = null;
            if (hasFlash && !TryParseTrueColor(fieldValue, "gradient.flash_color", out flashColor, out error))
            {
                return false;
            }

            bool hasOff = TryGet(dictionary, "off_color", out fieldValue) || TryGet(dictionary, "off_colour", out fieldValue);
            if (hasOff && fieldValue != null)
            {
                GraphicsColorValue parsedOff;
                if (!TryParseTrueColor(fieldValue, "gradient.off_color", out parsedOff, out error)) return false;
                if (hasFlash && flashColor != null && parsedOff.OnRgb != flashColor.OnRgb)
                {
                    error = "'gradient' supplies conflicting 'flash_color' and 'off_color' values; pass only one off colour.";
                    return false;
                }

                offColor = parsedOff;
            }

            if (offColor == null) offColor = flashColor;

            var dto = new GradientStyleSpec
            {
                ModeCode = modeCode,
                Color = color,
                OffColor = offColor
            };
            return ValidateGradient(dto, out result, out error);
        }

        public static bool ValidateGradient(GradientStyleSpec dto, out GradientStyleSpec result, out string error)
        {
            result = null;
            error = null;
            if (dto == null)
            {
                error = "'gradient' must not be null.";
                return false;
            }

            if (!string.IsNullOrEmpty(dto.Mode))
            {
                int code;
                if (!TryParseGradientMode(dto.Mode, out code, out error))
                {
                    error = error.Replace("'gradient.mode'", "'gradient.mode'");
                    return false;
                }
            }
            else if (dto.ModeCode < 0 || dto.ModeCode > 8)
            {
                error = "'gradient.mode' code is out of range (0..8).";
                return false;
            }

            if (dto.Color != null && dto.Color.IsPalette)
            {
                error = "'gradient.color' must be a TrueColor \"#RRGGBB\" value.";
                return false;
            }

            if (dto.OffColor != null && dto.OffColor.IsPalette)
            {
                error = "'gradient.flash_color' must be a TrueColor \"#RRGGBB\" value.";
                return false;
            }

            result = dto;
            return true;
        }

        public static bool TryParseEffect3d(object value, out Effect3dSpec result, out string error)
        {
            result = null;
            error = null;
            Effect3dSpec typed = value as Effect3dSpec;
            if (typed != null)
            {
                return ValidateEffect3d(typed, out result, out error);
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary == null)
            {
                error = "'effect_3d' must be an object with a style (and optional depth/colours); pass explicit null to reset Attribute3dEffects to 0.";
                return false;
            }

            string unknown;
            if (RejectUnknownKeys(dictionary,
                new[]
                {
                    "style", "style_code", "depth",
                    "shadow_color", "shadow_colour", "highlight_color", "highlight_colour",
                    "lowlight_color", "lowlight_colour"
                },
                "effect_3d", out unknown))
            {
                error = unknown;
                return false;
            }

            int styleCode;
            object fieldValue;
            if (TryGet(dictionary, "style", out fieldValue) && fieldValue != null)
            {
                if (!TryParseEffectStyle(fieldValue, out styleCode, out error)) return false;
            }
            else if (TryGet(dictionary, "style_code", out fieldValue) && fieldValue != null)
            {
                int parsed;
                if (!FillAndDisplayAnimationParser.TryParseInt(fieldValue, out parsed) || parsed < 0 || parsed > 4)
                {
                    error = "'effect_3d.style_code' must be an integer between 0 and 4.";
                    return false;
                }

                styleCode = parsed;
            }
            else
            {
                error = "'effect_3d.style' is required and must be one of: none, raised, lowered, shadowed, embossed.";
                return false;
            }

            int? depth = null;
            if (TryGet(dictionary, "depth", out fieldValue) && fieldValue != null)
            {
                int parsed;
                if (!FillAndDisplayAnimationParser.TryParseInt(fieldValue, out parsed))
                {
                    error = "'effect_3d.depth' must be an integer between 1 and 32.";
                    return false;
                }

                if (parsed < 1 || parsed > 32)
                {
                    error = "'effect_3d.depth' " + parsed + " is out of range; Attribute3dEffectDepth accepts 1..32 live (0 fails despite the help text, ADR-0021 §2).";
                    return false;
                }

                depth = parsed;
            }

            GraphicsColorValue shadow = null;
            GraphicsColorValue highlight = null;
            GraphicsColorValue lowlight = null;
            if ((TryGet(dictionary, "shadow_color", out fieldValue) || TryGet(dictionary, "shadow_colour", out fieldValue)) && fieldValue != null)
            {
                if (!TryParseTrueColor(fieldValue, "effect_3d.shadow_color", out shadow, out error)) return false;
            }

            if ((TryGet(dictionary, "highlight_color", out fieldValue) || TryGet(dictionary, "highlight_colour", out fieldValue)) && fieldValue != null)
            {
                if (!TryParseTrueColor(fieldValue, "effect_3d.highlight_color", out highlight, out error)) return false;
            }

            if ((TryGet(dictionary, "lowlight_color", out fieldValue) || TryGet(dictionary, "lowlight_colour", out fieldValue)) && fieldValue != null)
            {
                if (!TryParseTrueColor(fieldValue, "effect_3d.lowlight_color", out lowlight, out error)) return false;
            }

            var dto = new Effect3dSpec
            {
                StyleCode = styleCode,
                Depth = depth,
                ShadowColor = shadow,
                HighlightColor = highlight,
                LowlightColor = lowlight
            };
            return ValidateEffect3d(dto, out result, out error);
        }

        public static bool ValidateEffect3d(Effect3dSpec dto, out Effect3dSpec result, out string error)
        {
            result = null;
            error = null;
            if (dto == null)
            {
                error = "'effect_3d' must not be null.";
                return false;
            }

            if (!string.IsNullOrEmpty(dto.Style))
            {
                int code;
                if (!TryParseEffectStyle(dto.Style, out code, out error)) return false;
            }
            else if (dto.StyleCode < 0 || dto.StyleCode > 4)
            {
                error = "'effect_3d.style' code is out of range (0..4).";
                return false;
            }

            if (dto.Depth.HasValue && (dto.Depth.Value < 1 || dto.Depth.Value > 32))
            {
                error = "'effect_3d.depth' " + dto.Depth.Value + " is out of range; Attribute3dEffectDepth accepts 1..32 live (ADR-0021 §2).";
                return false;
            }

            if ((dto.ShadowColor != null && dto.ShadowColor.IsPalette)
                || (dto.HighlightColor != null && dto.HighlightColor.IsPalette)
                || (dto.LowlightColor != null && dto.LowlightColor.IsPalette))
            {
                error = "'effect_3d' shadow/highlight/lowlight colours must be TrueColor \"#RRGGBB\" values.";
                return false;
            }

            result = dto;
            return true;
        }

        public static bool TryParseButton(object value, out ButtonStyleSpec result, out string error)
        {
            result = null;
            error = null;
            ButtonStyleSpec typed = value as ButtonStyleSpec;
            if (typed != null)
            {
                return ValidateButton(typed, out result, out error);
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary == null)
            {
                error = "'button' must be an object with optional type, text, font, library_name, symbol_name, fill_color_up and fill_color_down.";
                return false;
            }

            string unknown;
            if (RejectUnknownKeys(dictionary,
                new[] { "type", "type_code", "text", "font", "library_name", "symbol_name", "fill_color_up", "fill_color_down" },
                "button", out unknown))
            {
                error = unknown;
                return false;
            }

            object fieldValue;
            string text = null;
            if (TryGet(dictionary, "text", out fieldValue) && fieldValue != null)
            {
                text = fieldValue as string;
                if (text == null)
                {
                    error = "'button.text' must be a string.";
                    return false;
                }
            }

            string font = null;
            if (TryGet(dictionary, "font", out fieldValue) && fieldValue != null)
            {
                font = fieldValue as string;
                if (font == null)
                {
                    error = "'button.font' must be a string.";
                    return false;
                }
            }

            string libraryName = null;
            bool hasLibrary = TryGet(dictionary, "library_name", out fieldValue) && fieldValue != null;
            if (hasLibrary)
            {
                string libraryText = fieldValue as string;
                if (libraryText == null || string.IsNullOrWhiteSpace(libraryText))
                {
                    error = "'button.library_name' must be a non-empty string when supplied.";
                    return false;
                }

                libraryName = SymbolSetAnimation.NormalizeLibraryStem(libraryText);
                if (libraryName.Length == 0 || !CitectHostEnvironment.IsSinglePathSegment(libraryName))
                {
                    error = "'button.library_name' must be a single library name/stem without path separators.";
                    return false;
                }
            }

            string symbolName = null;
            bool hasSymbol = TryGet(dictionary, "symbol_name", out fieldValue) && fieldValue != null;
            if (hasSymbol)
            {
                string symbolText = fieldValue as string;
                if (symbolText == null || string.IsNullOrWhiteSpace(symbolText))
                {
                    error = "'button.symbol_name' must be a non-empty string when supplied.";
                    return false;
                }

                symbolName = symbolText.Trim();
            }

            int typeCode;
            if (TryGet(dictionary, "type", out fieldValue) && fieldValue != null)
            {
                if (!TryParseButtonType(fieldValue, out typeCode, out error)) return false;
            }
            else if (TryGet(dictionary, "type_code", out fieldValue) && fieldValue != null)
            {
                int parsed;
                if (!FillAndDisplayAnimationParser.TryParseInt(fieldValue, out parsed) || parsed < 0 || parsed > 6)
                {
                    error = "'button.type_code' must be an integer between 0 and 6.";
                    return false;
                }

                typeCode = parsed;
            }
            else
            {
                // Default: symbol (4) when a library symbol is supplied, otherwise text (0).
                typeCode = libraryName != null || symbolName != null ? 4 : 0;
            }

            GraphicsColorValue fillUp = null;
            GraphicsColorValue fillDown = null;
            if (TryGet(dictionary, "fill_color_up", out fieldValue) && fieldValue != null)
            {
                if (!TryParseTrueColor(fieldValue, "button.fill_color_up", out fillUp, out error)) return false;
            }

            if (TryGet(dictionary, "fill_color_down", out fieldValue) && fieldValue != null)
            {
                if (!TryParseTrueColor(fieldValue, "button.fill_color_down", out fillDown, out error)) return false;
            }

            var dto = new ButtonStyleSpec
            {
                TypeCode = typeCode,
                Text = text,
                Font = font,
                LibraryName = libraryName,
                SymbolName = symbolName,
                FillColorUp = fillUp,
                FillColorDown = fillDown
            };
            return ValidateButton(dto, out result, out error);
        }

        public static bool ValidateButton(ButtonStyleSpec dto, out ButtonStyleSpec result, out string error)
        {
            result = null;
            error = null;
            if (dto == null)
            {
                error = "'button' must not be null.";
                return false;
            }

            if (!string.IsNullOrEmpty(dto.Type))
            {
                int code;
                if (!TryParseButtonType(dto.Type, out code, out error)) return false;
            }
            else if (dto.TypeCode < 0 || dto.TypeCode > 6)
            {
                error = "'button.type' code is out of range (0..6).";
                return false;
            }

            if (dto.LibraryName != null)
            {
                string stem = SymbolSetAnimation.NormalizeLibraryStem(dto.LibraryName);
                if (stem.Length == 0 || !CitectHostEnvironment.IsSinglePathSegment(stem))
                {
                    error = "'button.library_name' must be a single library name/stem without path separators.";
                    return false;
                }

                dto.LibraryName = stem;
            }

            if (dto.FillColorUp != null && dto.FillColorUp.IsPalette)
            {
                error = "'button.fill_color_up' must be a TrueColor \"#RRGGBB\" value.";
                return false;
            }

            if (dto.FillColorDown != null && dto.FillColorDown.IsPalette)
            {
                error = "'button.fill_color_down' must be a TrueColor \"#RRGGBB\" value.";
                return false;
            }

            result = dto;
            return true;
        }

        public static bool TryParseAlarmIndicatorStyle(object value, out AlarmIndicatorStyleSpec result, out string error)
        {
            result = null;
            error = null;
            AlarmIndicatorStyleSpec typed = value as AlarmIndicatorStyleSpec;
            if (typed != null)
            {
                return ValidateAlarmIndicatorStyle(typed, out result, out error);
            }

            IDictionary dictionary = value as IDictionary;
            if (dictionary == null)
            {
                error = "'alarm_indicator_style' must be an object with optional frame_color, border_width, border_padding, border_is_inside, flag_enabled, flag_location, equip_hierarchy and include fields.";
                return false;
            }

            string unknown;
            if (RejectUnknownKeys(dictionary,
                new[]
                {
                    "frame_color", "frame_colour", "border_width", "border_padding",
                    "border_is_inside", "flag_enabled", "flag_location", "flag_location_name",
                    "equip_hierarchy", "equip_hierarchy_name", "include"
                },
                "alarm_indicator_style", out unknown))
            {
                error = unknown;
                return false;
            }

            var dto = new AlarmIndicatorStyleSpec();
            object fieldValue;

            if ((TryGet(dictionary, "frame_color", out fieldValue) || TryGet(dictionary, "frame_colour", out fieldValue)) && fieldValue != null)
            {
                GraphicsColorValue frame;
                if (!TryParseTrueColor(fieldValue, "alarm_indicator_style.frame_color", out frame, out error)) return false;
                dto.FrameColor = frame;
            }

            if (TryGet(dictionary, "border_width", out fieldValue) && fieldValue != null)
            {
                int parsed;
                if (!FillAndDisplayAnimationParser.TryParseInt(fieldValue, out parsed))
                {
                    error = "'alarm_indicator_style.border_width' must be an integer between 1 and 20.";
                    return false;
                }

                if (parsed < 1 || parsed > 20)
                {
                    error = "'alarm_indicator_style.border_width' " + parsed + " is out of range; AlarmIndicatorSetBorderWidth accepts 1..20 live (0 fails, ADR-0021 §4).";
                    return false;
                }

                dto.BorderWidth = parsed;
            }

            if (TryGet(dictionary, "border_padding", out fieldValue) && fieldValue != null)
            {
                int parsed;
                if (!FillAndDisplayAnimationParser.TryParseInt(fieldValue, out parsed))
                {
                    error = "'alarm_indicator_style.border_padding' must be an integer between 0 and 100.";
                    return false;
                }

                if (parsed < 0 || parsed > 100)
                {
                    error = "'alarm_indicator_style.border_padding' " + parsed + " is out of range; AlarmIndicatorSetBorderPadding accepts 0..100 (ADR-0021 §4).";
                    return false;
                }

                dto.BorderPadding = parsed;
            }

            bool parsedBool;
            if (TryGet(dictionary, "border_is_inside", out fieldValue) && fieldValue != null)
            {
                if (!TryParseBool(fieldValue, out parsedBool))
                {
                    error = "'alarm_indicator_style.border_is_inside' must be a boolean.";
                    return false;
                }

                dto.BorderIsInside = parsedBool;
            }

            if (TryGet(dictionary, "flag_enabled", out fieldValue) && fieldValue != null)
            {
                if (!TryParseBool(fieldValue, out parsedBool))
                {
                    error = "'alarm_indicator_style.flag_enabled' must be a boolean.";
                    return false;
                }

                dto.FlagEnabled = parsedBool;
            }

            int code;
            if (TryGet(dictionary, "flag_location", out fieldValue) && fieldValue != null)
            {
                if (!TryParseAlarmFlagLocation(fieldValue, out code, out error)) return false;
                dto.FlagLocation = code;
            }
            else if (TryGet(dictionary, "flag_location_name", out fieldValue) && fieldValue != null)
            {
                if (!TryParseAlarmFlagLocation(fieldValue, out code, out error)) return false;
                dto.FlagLocation = code;
            }

            if (TryGet(dictionary, "equip_hierarchy", out fieldValue) && fieldValue != null)
            {
                if (!TryParseAlarmEquipHierarchy(fieldValue, out code, out error)) return false;
                dto.EquipHierarchy = code;
            }
            else if (TryGet(dictionary, "equip_hierarchy_name", out fieldValue) && fieldValue != null)
            {
                if (!TryParseAlarmEquipHierarchy(fieldValue, out code, out error)) return false;
                dto.EquipHierarchy = code;
            }

            if (TryGet(dictionary, "include", out fieldValue) && fieldValue != null)
            {
                if (!TryParseBool(fieldValue, out parsedBool))
                {
                    error = "'alarm_indicator_style.include' must be a boolean.";
                    return false;
                }

                dto.Include = parsedBool;
            }

            return ValidateAlarmIndicatorStyle(dto, out result, out error);
        }

        public static bool ValidateAlarmIndicatorStyle(AlarmIndicatorStyleSpec dto, out AlarmIndicatorStyleSpec result, out string error)
        {
            result = null;
            error = null;
            if (dto == null)
            {
                error = "'alarm_indicator_style' must not be null.";
                return false;
            }

            if (dto.FrameColor != null && dto.FrameColor.IsPalette)
            {
                error = "'alarm_indicator_style.frame_color' must be a TrueColor \"#RRGGBB\" value.";
                return false;
            }

            if (dto.BorderWidth.HasValue && (dto.BorderWidth.Value < 1 || dto.BorderWidth.Value > 20))
            {
                error = "'alarm_indicator_style.border_width' is out of range; accepts 1..20 (ADR-0021 §4).";
                return false;
            }

            if (dto.BorderPadding.HasValue && (dto.BorderPadding.Value < 0 || dto.BorderPadding.Value > 100))
            {
                error = "'alarm_indicator_style.border_padding' is out of range; accepts 0..100 (ADR-0021 §4).";
                return false;
            }

            if (dto.FlagLocation.HasValue && (dto.FlagLocation.Value < 0 || dto.FlagLocation.Value > 7))
            {
                error = "'alarm_indicator_style.flag_location' is out of range; accepts 0..7 (ADR-0021 §4).";
                return false;
            }

            if (dto.EquipHierarchy.HasValue && (dto.EquipHierarchy.Value < 0 || dto.EquipHierarchy.Value > 2))
            {
                error = "'alarm_indicator_style.equip_hierarchy' is out of range; accepts 0..2 (ADR-0021 §4).";
                return false;
            }

            result = dto;
            return true;
        }

        // ------------------------------------------------------------------
        // Offline button-symbol catalog pre-validation (ADR-0021 §5)
        // ------------------------------------------------------------------

        /// <summary>
        /// Validate a button symbol ({library_name, symbol_name}) against
        /// the offline catalog (same pattern as Symbol Set, ticket #45):
        /// a miss appends one issue carrying ranked suggestions. No-op
        /// when the button carries neither library nor symbol.
        /// </summary>
        public static bool ValidateButtonAgainstCatalog(
            ButtonStyleSpec button,
            IEnumerable<GraphicsCatalogEntry> catalog,
            string fieldPrefix,
            List<SymbolSetValidationIssue> issues)
        {
            if (issues == null) throw new ArgumentNullException("issues");
            if (button == null || !button.HasLibraryOrSymbol)
            {
                return true;
            }

            string prefix = string.IsNullOrWhiteSpace(fieldPrefix) ? "button" : fieldPrefix.Trim();
            int issueCountBefore = issues.Count;

            if (string.IsNullOrWhiteSpace(button.LibraryName) || string.IsNullOrWhiteSpace(button.SymbolName))
            {
                issues.Add(new SymbolSetValidationIssue
                {
                    Field = string.IsNullOrWhiteSpace(button.LibraryName) ? "library_name" : "symbol_name",
                    LibraryName = button.LibraryName,
                    SymbolName = button.SymbolName,
                    Message = prefix + " supplies only one of 'library_name'/'symbol_name'; a symbol button requires both so the Symbol can be pre-validated against the Project's Include-chain catalog."
                });
                return false;
            }

            GraphicsCatalogEntry match = SymbolSetAnimation.FindCatalogMatch(catalog, button.LibraryName, button.SymbolName);
            if (match != null) return true;

            List<GraphicsCatalogEntry> suggestions =
                SymbolSetAnimation.RankSuggestions(catalog, button.LibraryName, button.SymbolName);
            string suggestionText = suggestions.Count > 0
                ? " Closest matches: " + string.Join(", ",
                    new List<string>(suggestions.ConvertAll(s => "'" + s.Library + "/" + s.Name + "' (source Project '" + s.SourceProject + "')")))
                + "."
                : " No symbols are catalogued for this Project/Include chain.";
            issues.Add(new SymbolSetValidationIssue
            {
                Field = "symbol_name",
                LibraryName = SymbolSetAnimation.NormalizeLibraryStem(button.LibraryName),
                SymbolName = button.SymbolName,
                Message = prefix + " references Symbol '" + button.SymbolName + "' in library '" + button.LibraryName
                    + "', which was not found in the Project's active Include chain catalog (.ctl/SYMBOL.DBF)."
                    + suggestionText,
                Suggestions = suggestions
            });
            return issues.Count == issueCountBefore;
        }

        // ------------------------------------------------------------------
        // Class gates (bridge write-time; spike-locked restrictions)
        // ------------------------------------------------------------------

        private static readonly string[] KnownClasses =
        {
            "Set", "Symbol", "SquareV3", "CircleV2", "Line", "Pipe", "Text", "Button",
            "Genie", "Group", "PolyLineV2", "Trend", "Bitmap"
        };

        /// <summary>
        /// Validation message when a spike-locked class restriction is
        /// violated, or null when the write is allowed. Unknown/unprobed
        /// classes (and unreadable classes) stay permissive — the COM
        /// put itself then decides — matching the animation matrix
        /// philosophy; every probed class outside
        /// <paramref name="allowedNormalizedClasses"/> is rejected.
        /// </summary>
        public static string ClassGateError(int animationNumber, string objectClass, string propertyName, params string[] allowedNormalizedClasses)
        {
            if (string.IsNullOrWhiteSpace(objectClass)) return null;
            string normalized = GraphicsAnimationCompatibility.NormalizeClass(objectClass);
            if (normalized == null) return null;
            if (allowedNormalizedClasses != null)
            {
                foreach (string allowed in allowedNormalizedClasses)
                {
                    if (string.Equals(normalized, allowed, StringComparison.Ordinal)) return null;
                }
            }

            if (!IsKnownClass(normalized, objectClass)) return null;

            string anText = animationNumber > 0
                ? "AN " + animationNumber.ToString(CultureInfo.InvariantCulture) + " "
                : string.Empty;
            string allowedText = allowedNormalizedClasses != null && allowedNormalizedClasses.Length > 0
                ? string.Join("/", allowedNormalizedClasses)
                : "(unrestricted)";
            return "Object " + anText + "(class '" + objectClass.Trim() + "') does not accept '" + propertyName
                + "': this visual styling applies only to " + allowedText + " objects (ADR-0021 Phase-0 Spike).";
        }

        private static bool IsKnownClass(string normalized, string supplied)
        {
            foreach (string known in KnownClasses)
            {
                if (string.Equals(normalized, known, StringComparison.OrdinalIgnoreCase)) return true;
            }

            string lowered = (supplied ?? string.Empty).Trim().ToLowerInvariant().Replace("-", "_");
            return lowered == "polylinev2" || lowered == "polyline";
        }

        // ------------------------------------------------------------------
        // Shared helpers
        // ------------------------------------------------------------------

        public static bool TryParseBool(object value, out bool result)
        {
            result = false;
            if (value is bool)
            {
                result = (bool)value;
                return true;
            }

            string text = value as string;
            return text != null && bool.TryParse(text.Trim(), out result);
        }

        private static bool TryGet(IDictionary dictionary, string key, out object value)
        {
            value = null;
            if (dictionary == null) return false;
            foreach (DictionaryEntry entry in dictionary)
            {
                string entryKey = Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
                if (entryKey != null && string.Equals(entryKey.Trim(), key, StringComparison.OrdinalIgnoreCase))
                {
                    value = entry.Value;
                    return true;
                }
            }

            return false;
        }

        private static bool RejectUnknownKeys(IDictionary dictionary, string[] allowedKeys, string field, out string error)
        {
            error = null;
            var allowed = new HashSet<string>(allowedKeys, StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in dictionary)
            {
                string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture);
                string trimmed = (key ?? string.Empty).Trim();
                if (!allowed.Contains(trimmed))
                {
                    error = "'" + field + "' contains unknown property '" + key
                        + "'; allowed properties are: " + string.Join(", ", allowedKeys) + ".";
                    return true;
                }
            }

            return false;
        }
    }
}
