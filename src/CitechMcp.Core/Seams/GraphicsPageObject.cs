using System.Collections.Generic;
using CitechMcp.Core.Graphics;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// A single object placed on a <b>Graphics Page</b>, addressed by its
    /// stateless <b>AN (Animation Number)</b> handle. The rich read-back
    /// fields (ticket #27, ADR 0015 Lane C) are nullable/optional: the
    /// bridge leaves a field null when the corresponding COM read was
    /// not attempted for the object's class or failed with a
    /// <c>DISP_E_EXCEPTION</c>-class error, and the inspect mapping
    /// emits only fields that are present.
    /// </summary>
    public sealed class GraphicsPageObject
    {
        public string ProjectName { get; set; }

        public string PageName { get; set; }

        /// <summary>The stable <b>AN</b> assigned by Graphics Builder to this object.</summary>
        public int AnimationNumber { get; set; }

        /// <summary>Object kind as reported by Graphics Builder (for example a <b>Genie</b>, <b>Symbol</b>, or <b>Primitive</b>).</summary>
        public string ObjectType { get; set; }

        // Rich read-back (ticket #27). Geometry is read on every class;
        // Width/Height are derived in the bridge (ExtentX - X,
        // ExtentY - Y) and only set when both corners were read.

        public int? X { get; set; }

        public int? Y { get; set; }

        public int? Width { get; set; }

        public int? Height { get; set; }

        public int? FillColor { get; set; }

        public int? LineColor { get; set; }

        /// <summary>Gradient on colour; only read on SquareV3/CircleV2 objects.</summary>
        public int? FillOnColorEx { get; set; }

        /// <summary>Gradient off colour; only read on SquareV3/CircleV2 objects.</summary>
        public int? FillOffColorEx { get; set; }

        /// <summary>Line TrueColor on colour; only read on SquareV3/CircleV2 objects (ticket #44).</summary>
        public int? LineOnColorEx { get; set; }

        /// <summary>Line TrueColor off (flash) colour; only read on SquareV3/CircleV2 objects.</summary>
        public int? LineOffColorEx { get; set; }

        /// <summary>
        /// Structured static fill colour decoded from the Ex pair (or the
        /// legacy palette read). Null when neither read produced a real
        /// colour — the legacy -1 sentinel and the 0xFF000000 unassigned
        /// sentinel never surface here (ticket #44, ADR-0020 §2).
        /// </summary>
        public GraphicsColorValue FillColorValue { get; set; }

        /// <summary>Structured static line colour; see <see cref="FillColorValue"/>.</summary>
        public GraphicsColorValue LineColorValue { get; set; }

        /// <summary>Structured static text colour; see <see cref="FillColorValue"/>.</summary>
        public GraphicsColorValue TextColorValue { get; set; }

        /// <summary><c>PropertyVisibility</c> expression; not read on <b>Genie</b> objects (live-proven failure there).</summary>
        public string Visibility { get; set; }

        /// <summary>Alarm indicator read-back; null on <b>Genie</b> objects and when no alarm read succeeded.</summary>
        public AlarmIndicatorProperties AlarmIndicator { get; set; }

        // Text family. HARD GATE (ADR 0015 Lane C): these are read only
        // when the class string is exactly "Text" - AttributeText
        // property-get crashes CtDraw32 on SquareV3/CircleV2/Button.

        public string Text { get; set; }

        public int? TextColor { get; set; }

        public string TextFont { get; set; }

        public int? TextFontSize { get; set; }

        public int? TextOnColorEx { get; set; }

        public int? TextOffColorEx { get; set; }

        /// <summary><c>PropertiesDisplayValueGet</c> read-back; Text-class objects only.</summary>
        public DisplayValueProperties DisplayValue { get; set; }

        /// <summary><c>PropertiesButtonGet</c>/<c>PropertiesButtonGetEx</c> read-back; Button-class objects only.</summary>
        public ButtonProperties Button { get; set; }

        /// <summary>Dynamic fill colour read-back (#46); null when un-animated (all expressions empty).</summary>
        public FillColorAnimationProperties FillColorAnimation { get; set; }

        /// <summary>Fill-level read-back (#46); null when un-animated or the class rejects <c>fill_level</c>.</summary>
        public FillLevelProperties FillLevel { get; set; }

        /// <summary>Display-state text read-back (#46); Text-class only, null unless type 0/1 with a non-empty expression.</summary>
        public DisplayStatesProperties DisplayStates { get; set; }

        /// <summary><c>PropertiesInputTouchGet</c> (Down action) read-back; non-<b>Genie</b> objects only.</summary>
        public TouchProperties Touch { get; set; }

        /// <summary><c>PropertiesAccessGeneralGet</c> read-back; non-<b>Genie</b> objects only.</summary>
        public AccessGeneralProperties AccessGeneral { get; set; }

        /// <summary><c>PropertiesTransformationGet</c> read-back for actions 0/1 (ticket #47); null when neither axis has a non-empty expression.</summary>
        public MovementAnimationSpec Movement { get; set; }

        /// <summary><c>PropertiesTransformationGet</c> read-back for actions 3/4 (ticket #47); null when neither axis has a non-empty expression.</summary>
        public ScalingAnimationSpec Scaling { get; set; }

        /// <summary><c>PropertiesTransformationGet</c> read-back for action 2 (ticket #47); null when its expression is empty.</summary>
        public TransformationAxisSpec Rotation { get; set; }

        /// <summary><c>PropertiesTransformationGet</c> read-back for actions 5/6/7 (ticket #47); null when no axis has a non-empty expression.</summary>
        public SliderAnimationSpec Slider { get; set; }

        /// <summary>
        /// Multi-action <c>PropertiesInputTouchGet</c> read-back (actions
        /// Up=0/Down=1/Repeat=2, ticket #47); null when no action has a
        /// non-empty expression. <see cref="Touch"/> keeps the legacy
        /// single-action (Down) read-back shape.
        /// </summary>
        public MultiTouchSpec TouchActions { get; set; }

        /// <summary>
        /// <c>PropertiesAccessGeneralGetEx</c> + <c>PropertiesAccessDisableGet</c>
        /// read-back (ticket #47); null when all general fields are
        /// default-empty and no disable expression is set.
        /// </summary>
        public AccessSpec Access { get; set; }

        // Placed-library identity, read only on Genie-class objects
        // (LibraryObjectName, ADR 0015 Lane C).

        public string GenieLibrary { get; set; }

        public string GenieName { get; set; }

        public int? GenieKind { get; set; }

        /// <summary>
        /// <b>Symbol Set</b> read-back (ticket #45); populated by the
        /// bridge only on <c>Set</c>-class objects
        /// (<c>PropertiesSymbolSetGet</c> + <c>SymbolGetEx</c> probes).
        /// Null on every other class and when the read failed.
        /// </summary>
        public SymbolSetProperties SymbolSet { get; set; }

        /// <summary>
        /// Multi-vertex geometry read-back (ticket #53, ADR-0021 §6):
        /// populated only on <c>Pipe</c> / <c>PolyLineV2</c> objects via
        /// <c>AttributeNodeCoordinatesFirst</c>/<c>Next</c>; null elsewhere.
        /// </summary>
        public IReadOnlyList<PidPoint> Points { get; set; }

        /// <summary>
        /// Polygon closure read-back (ticket #53): populated only on
        /// <c>PolyLineV2</c> objects from <c>AttributePolygonOpen</c>
        /// (0 = closed/true, non-zero = open/false); null elsewhere or
        /// when the read failed.
        /// </summary>
        public bool? Closed { get; set; }

        /// <summary>
        /// Live <b>Trend Object</b> read-back (ticket #53): populated
        /// only on <c>Trend</c>-class objects via the 26-out
        /// <c>PropertiesTrendGetEx</c>; null elsewhere.
        /// </summary>
        public TrendProperties Trend { get; set; }

        // Ticket #52 visual design read-back (ADR-0021 §§1–5). Bridge
        // populates inside !isGenie with class gates (corner_radius /
        // rectangle_style SquareV3-only, gradient SquareV3/CircleV2,
        // ellipse CircleV2, text_style/text_align Text); the inspect
        // mapping omits defaults so un-styled objects stay compact.

        /// <summary><c>AttributeTextStyle</c> bitmask read-back; Text-class only, null when unread.</summary>
        public int? TextStyle { get; set; }

        private int? _textJustification;

        /// <summary><c>AttributeTextJustification</c> code (0=left/1=right/2=center); Text-class only.</summary>
        public int? TextJustification
        {
            get { return _textJustification; }
            set { _textJustification = value; }
        }

        /// <summary><c>text_align</c> wire name synced with <see cref="TextJustification"/>.</summary>
        public string TextAlign
        {
            get { return _textJustification.HasValue ? VisualDesignStyling.TextAlignName(_textJustification.Value) : null; }
            set
            {
                int code;
                string ignored;
                _textJustification = value != null && VisualDesignStyling.TryParseTextAlign(value, out code, out ignored)
                    ? (int?)code
                    : null;
            }
        }

        /// <summary>Alias for <see cref="TextJustification"/>.</summary>
        public int? TextAlignCode
        {
            get { return _textJustification; }
            set { _textJustification = value; }
        }

        /// <summary>Numeric display format read-back (slot 0, numeric display type only); Text-class only.</summary>
        public string DisplayFormat { get; set; }

        /// <summary><c>AttributeLineWidth</c> read-back; non-Genie only.</summary>
        public int? LineWidth { get; set; }

        private string _lineStyle;
        private int? _lineStyleCode;

        public string LineStyle
        {
            get { return _lineStyle; }
            set
            {
                _lineStyle = value == null ? null : value.Trim().ToLowerInvariant().Replace("-", "_");
                int code;
                string ignored;
                if (_lineStyle != null && VisualDesignStyling.TryParseLineStyle(_lineStyle, out code, out ignored))
                {
                    _lineStyleCode = code;
                }
            }
        }

        public int? LineStyleCode
        {
            get { return _lineStyleCode; }
            set
            {
                _lineStyleCode = value;
                _lineStyle = value.HasValue ? VisualDesignStyling.LineStyleName(value.Value) : null;
            }
        }

        private string _rectangleStyle;
        private int? _rectangleStyleCode;

        public string RectangleStyle
        {
            get { return _rectangleStyle; }
            set
            {
                _rectangleStyle = value == null ? null : value.Trim().ToLowerInvariant().Replace("-", "_");
                int code;
                string ignored;
                if (_rectangleStyle != null && VisualDesignStyling.TryParseRectangleStyle(_rectangleStyle, out code, out ignored))
                {
                    _rectangleStyleCode = code;
                }
            }
        }

        public int? RectangleStyleCode
        {
            get { return _rectangleStyleCode; }
            set
            {
                _rectangleStyleCode = value;
                _rectangleStyle = value.HasValue ? VisualDesignStyling.RectangleStyleName(value.Value) : null;
            }
        }

        private bool? _filled;

        /// <summary><c>AttributeSetFill</c> read-back as a boolean; non-Genie only.</summary>
        public bool? Filled
        {
            get { return _filled; }
            set { _filled = value; }
        }

        /// <summary>Alias for <see cref="Filled"/> (COM member naming).</summary>
        public bool? SetFill
        {
            get { return _filled; }
            set { _filled = value; }
        }

        /// <summary><c>AttributeCornerRadius</c> read-back; SquareV3 only.</summary>
        public int? CornerRadius { get; set; }

        private GradientStyleSpec _gradient;

        /// <summary>Gradient read-back; SquareV3/CircleV2 only, null when unread/off.</summary>
        public GradientStyleSpec Gradient
        {
            get { return _gradient; }
            set { _gradient = value; }
        }

        /// <summary>Gradient mode code synced with <see cref="Gradient"/>.</summary>
        public int? GradientModeCode
        {
            get { return _gradient != null ? (int?)_gradient.ModeCode : null; }
            set
            {
                if (!value.HasValue)
                {
                    _gradient = null;
                    return;
                }

                if (_gradient == null) _gradient = new GradientStyleSpec();
                _gradient.ModeCode = value.Value;
            }
        }

        /// <summary>Gradient mode wire name synced with <see cref="Gradient"/>.</summary>
        public string GradientMode
        {
            get { return _gradient != null ? _gradient.Mode : null; }
            set
            {
                if (value == null) return;
                if (_gradient == null) _gradient = new GradientStyleSpec();
                _gradient.Mode = value;
            }
        }

        private Effect3dSpec _effect3d;

        /// <summary>3D-effect read-back; non-Genie only, null when unread/none.</summary>
        public Effect3dSpec Effect3d
        {
            get { return _effect3d; }
            set { _effect3d = value; }
        }

        /// <summary>Effect style code synced with <see cref="Effect3d"/>.</summary>
        public int? Effect3dStyleCode
        {
            get { return _effect3d != null ? (int?)_effect3d.StyleCode : null; }
            set
            {
                if (!value.HasValue)
                {
                    _effect3d = null;
                    return;
                }

                if (_effect3d == null) _effect3d = new Effect3dSpec();
                _effect3d.StyleCode = value.Value;
            }
        }

        private string _ellipseStyle;
        private int? _ellipseStyleCode;

        public string EllipseStyle
        {
            get { return _ellipseStyle; }
            set
            {
                _ellipseStyle = value == null ? null : value.Trim().ToLowerInvariant().Replace("-", "_");
                int code;
                string ignored;
                if (_ellipseStyle != null && VisualDesignStyling.TryParseEllipseStyle(_ellipseStyle, out code, out ignored))
                {
                    _ellipseStyleCode = code;
                }
            }
        }

        public int? EllipseStyleCode
        {
            get { return _ellipseStyleCode; }
            set
            {
                _ellipseStyleCode = value;
                _ellipseStyle = value.HasValue ? VisualDesignStyling.EllipseStyleName(value.Value) : null;
            }
        }

        /// <summary><c>AttributeStartAngle</c> read-back; CircleV2 only.</summary>
        public int? StartAngle { get; set; }

        /// <summary><c>AttributeEndAngle</c> read-back; CircleV2 only.</summary>
        public int? EndAngle { get; set; }
    }

    /// <summary>Alarm indicator read-back (<c>AlarmIndicatorGet*</c> property-gets, ADR 0015 Lane C).</summary>
    public sealed class AlarmIndicatorProperties
    {
        public bool? Enabled { get; set; }

        public string Expr { get; set; }

        public int? FrameColor { get; set; }

        public int? BorderWidth { get; set; }

        public int? BorderPadding { get; set; }

        public bool? BorderIsInside { get; set; }

        public bool? FlagEnabled { get; set; }

        public int? FlagLocation { get; set; }

        public int? EquipHierarchy { get; set; }

        public bool? Include { get; set; }

        /// <summary>Flag-location wire name for <see cref="FlagLocation"/> (ticket #52); null for unknown codes.</summary>
        public string FlagLocationName
        {
            get { return FlagLocation.HasValue ? VisualDesignStyling.AlarmFlagLocationName(FlagLocation.Value) : null; }
        }

        /// <summary>Equip-hierarchy wire name for <see cref="EquipHierarchy"/> (ticket #52); null for unknown codes.</summary>
        public string EquipHierarchyName
        {
            get { return EquipHierarchy.HasValue ? VisualDesignStyling.AlarmEquipHierarchyName(EquipHierarchy.Value) : null; }
        }
    }

    /// <summary>
    /// Display-value read-back (<c>PropertiesDisplayValueGet</c>: I2 out
    /// type plus five BSTR outs); Text-class objects only.
    /// </summary>
    public sealed class DisplayValueProperties
    {
        /// <summary>Symbol-set type code (0 On/Off, 1 Multi-state, 2 Array, 3 Numeric, 4 String).</summary>
        public int? Type { get; set; }

        /// <summary>The five expression outs (A-E) in declared order; entries may be null.</summary>
        public IReadOnlyList<string> Values { get; set; }
    }

    /// <summary>
    /// Button read-back merged from <c>PropertiesButtonGet</c> and the
    /// IG2 shape of <c>PropertiesButtonGetEx</c> (five outs plus a Bool
    /// custom-fill out; ADR 0015 Lane C); Button-class objects only.
    /// </summary>
    public sealed class ButtonProperties
    {
        public int? Type { get; set; }

        public string Text { get; set; }

        public string TextFont { get; set; }

        public string Library { get; set; }

        public string SymbolName { get; set; }

        /// <summary>Custom-fill flag from <c>PropertiesButtonGetEx</c> (IG2 Bool out).</summary>
        public bool? CustomFillColor { get; set; }
    }

    /// <summary>Touch input read-back (<c>PropertiesInputTouchGet</c> for the Down action).</summary>
    public sealed class TouchProperties
    {
        /// <summary>Action code read (1 = Down).</summary>
        public int? Action { get; set; }

        public string Expression { get; set; }

        public string LogMessage { get; set; }

        public int? RepeatRate { get; set; }
    }

    /// <summary>Access/General read-back (<c>PropertiesAccessGeneralGet</c> outs).</summary>
    public sealed class AccessGeneralProperties
    {
        public string Name { get; set; }

        public string Description { get; set; }

        public string Tooltip { get; set; }

        public int? Area { get; set; }

        public int? Privilege { get; set; }

        public string LogDevice { get; set; }
    }
}
