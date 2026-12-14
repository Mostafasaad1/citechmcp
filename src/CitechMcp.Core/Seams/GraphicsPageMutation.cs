using System.Collections.Generic;
using CitechMcp.Core.Graphics;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// One fail-fast mutation applied to a <b>Graphics Page</b> (ticket
    /// #15, ADR 0008). The closed V1 allow-list lives in the Core
    /// mutation service (kinds <c>place_genie</c>, <c>place_symbol</c>,
    /// <c>place_primitive</c>, <c>set_properties</c>, <c>delete_objects</c>),
    /// which pre-validates every operation before any bridge call and
    /// fills this DTO. Typed fields are the bridge contract; the legacy
    /// <see cref="Properties"/> bag mirrors the wire shape (operation
    /// name, target <b>AN</b>, allow-listed property values) for fakes
    /// and diagnostics. Evidence for every COM member the bridge maps
    /// these fields onto is recorded in ADR 0008.
    /// </summary>
    public sealed class GraphicsPageMutation
    {
        public GraphicsPageMutation()
        {
            Properties = new Dictionary<string, object>();
            Substitutions = new Dictionary<string, string>();
            TargetAnimationNumbers = new List<int>();
            TargetRefs = new List<object>();
            Points = new List<PidPoint>();
            // Polygon default (ticket #53, ADR-0021 §6): closed unless
            // the caller explicitly sets Closed = false (open polyline).
            Closed = true;
            InlineProperties = new Dictionary<string, object>(System.StringComparer.OrdinalIgnoreCase);
            InlineClearedProperties = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            ClearedProperties = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Operation kind: <c>place_genie</c>, <c>place_symbol</c>, <c>place_primitive</c>, <c>set_properties</c>, or <c>delete_objects</c>.</summary>
        public string Operation { get; set; }

        /// <summary>Target <b>AN</b> for edits to an existing object (<c>set_properties</c>); null when creating/deleting.</summary>
        public int? AnimationNumber { get; set; }

        /// <summary>Every <b>AN</b> a <c>delete_objects</c> operation removes, in caller order.</summary>
        public IReadOnlyList<int> TargetAnimationNumbers { get; set; }

        /// <summary>
        /// Intra-batch symbolic handle defined by a placement operation
        /// (ticket #51, ADR-0021): a name matching
        /// <c>^[A-Za-z_][A-Za-z0-9_-]{0,63}$</c> (without the leading
        /// <c>$</c>). Later operations in the same batch reference it as
        /// <c>"$name"</c>; the resolved <b>AN</b> comes back on
        /// <see cref="GraphicsMutationBatchResult.ResolvedRefs"/>.
        /// </summary>
        public string Ref { get; set; }

        /// <summary>
        /// Symbolic handle targeted by a single-**AN** operation such as
        /// <c>set_properties</c> (ticket #51): the ref name without the
        /// leading <c>$</c>, resolved against <see cref="Ref"/> definitions
        /// from earlier operations in the same batch. Null when the
        /// operation targets a numeric <see cref="AnimationNumber"/>.
        /// </summary>
        public string TargetRef { get; set; }

        /// <summary>
        /// Ordered mixed targets for multi-**AN** operations such as
        /// <c>delete_objects</c> (ticket #51): each entry is either a
        /// boxed <see cref="int"/> **AN** or a <see cref="string"/> ref
        /// name (without the leading <c>$</c>), in caller order. Empty
        /// when the operation carries no symbolic/mixed targets (numeric
        /// ANs then ride on <see cref="TargetAnimationNumbers"/> alone).
        /// Future V3.2 ops (<c>arrange_objects</c>, <c>group_objects</c>)
        /// reuse this same list shape.
        /// </summary>
        public IReadOnlyList<object> TargetRefs { get; set; }

        /// <summary>
        /// True when a placement operation carries inline
        /// <c>properties</c> (ticket #51) to apply to the newly placed
        /// object immediately after placement, through the same property
        /// path as <c>set_properties</c>.
        /// </summary>
        public bool HasInlineProperties { get; set; }

        /// <summary>
        /// Inline <c>properties</c> supplied on a placement operation
        /// (ticket #51), keyed by the exact <c>set_properties</c>
        /// allow-list names. Typed colour/animation values ride on the
        /// typed fields of this DTO; this bag mirrors the wire shape.
        /// </summary>
        public IReadOnlyDictionary<string, object> InlineProperties { get; set; }

        /// <summary>
        /// Inline animation keys supplied explicitly as JSON <c>null</c>
        /// on a placement (ticket #51): cleared on the newly placed
        /// object exactly like a <c>set_properties</c> clear.
        /// </summary>
        public IReadOnlyCollection<string> InlineClearedProperties { get; set; }

        /// <summary><b>Project</b> containing the source library (resolved for Genies via the probed schema; the target **Project** for Symbols).</summary>
        public string LibraryProjectName { get; set; }

        /// <summary>Library stem (for example the <c>.ctl</c> stem) for <c>place_genie</c>/<c>place_symbol</c>.</summary>
        public string LibraryName { get; set; }

        /// <summary><b>Genie</b> name (<c>place_genie</c>) or **Symbol** name (<c>place_symbol</c>).</summary>
        public string ItemName { get; set; }

        /// <summary><b>Primitive</b> kind for <c>place_primitive</c>: <c>line_pipe|rectangle|ellipse|text|button|number_display</c>.</summary>
        public string PrimitiveType { get; set; }

        /// <summary>Absolute X position in pixels (placement origin).</summary>
        public int? X { get; set; }

        /// <summary>Absolute Y position in pixels (placement origin).</summary>
        public int? Y { get; set; }

        /// <summary>Width in pixels; constructor extent for <c>Draw*</c> primitives only (no evidenced resize member for placed objects, ADR 0008).</summary>
        public int? Width { get; set; }

        /// <summary>Height in pixels; constructor extent for <c>Draw*</c> primitives only (see <see cref="Width"/>).</summary>
        public int? Height { get; set; }

        /// <summary>Literal text for text/button primitives; display expression for <c>number_display</c> (ADR 0008).</summary>
        public string Text { get; set; }

        /// <summary><b>Genie</b> substitution values by probed parameter name (<c>place_genie</c> only).</summary>
        public IReadOnlyDictionary<string, string> Substitutions { get; set; }

        /// <summary>
        /// Wire-shaped mirror of the operation (kind-specific keys use
        /// the tool's snake_case field names). The production bridge
        /// reads the typed fields above and falls back to this bag for
        /// <c>set_properties</c> values.
        /// </summary>
        public IReadOnlyDictionary<string, object> Properties { get; set; }

        /// <summary>
        /// Canonical <c>set_properties</c> keys supplied explicitly as
        /// JSON <c>null</c> (ticket #44): an explicit null clears/disables
        /// that animation, whereas an omitted key preserves any existing
        /// binding. Cleared keys never appear in <see cref="Properties"/>.
        /// </summary>
        public IReadOnlyCollection<string> ClearedProperties { get; set; }

        /// <summary>Typed static fill colour (legacy palette or TrueColor), when set via the service.</summary>
        public GraphicsColorValue FillColorValue { get; set; }

        /// <summary>Typed static line colour (legacy palette or TrueColor), when set via the service.</summary>
        public GraphicsColorValue LineColorValue { get; set; }

        /// <summary>Typed static text colour (legacy palette or TrueColor), when set via the service.</summary>
        public GraphicsColorValue TextColorValue { get; set; }

        /// <summary>
        /// Typed <b>Symbol Set</b> binding (ticket #45) for
        /// <c>place_symbol_set</c> and <c>set_properties.symbol_set</c>;
        /// null when the operation carries no Symbol Set (an explicit
        /// <c>symbol_set: null</c> clear rides on
        /// <see cref="ClearedProperties"/> instead).
        /// </summary>
        public SymbolSetBinding SymbolSet { get; set; }

        /// <summary>Typed dynamic fill colour animation (#46), when set via the service or a direct DTO caller.</summary>
        public FillColorAnimationProperties FillColorAnimation { get; set; }

        /// <summary>Typed proportional fill level (#46), when set via the service or a direct DTO caller.</summary>
        public FillLevelProperties FillLevel { get; set; }

        /// <summary>Typed multi-state display text (#46), when set via the service or a direct DTO caller.</summary>
        public DisplayStatesProperties DisplayStates { get; set; }

        /// <summary>Typed <c>movement</c> block (ticket #47; actions 0/1), when set via the service.</summary>
        public MovementAnimationSpec Movement { get; set; }

        /// <summary>Typed <c>scaling</c> block (ticket #47; actions 3/4), when set via the service.</summary>
        public ScalingAnimationSpec Scaling { get; set; }

        /// <summary>Typed <c>rotation</c> axis (ticket #47; action 2, centre-capable), when set via the service.</summary>
        public TransformationAxisSpec Rotation { get; set; }

        /// <summary>Typed <c>slider</c> block (ticket #47; actions 5/6/7), when set via the service.</summary>
        public SliderAnimationSpec Slider { get; set; }

        /// <summary>Typed multi-action <c>touch</c> block (ticket #47); legacy <c>touch_cicode</c> stays the shorthand for Down.</summary>
        public MultiTouchSpec Touch { get; set; }

        /// <summary>Typed <c>access</c> block (ticket #47): general metadata plus conditional disable.</summary>
        public AccessSpec Access { get; set; }

        /// <summary>
        /// Multi-vertex geometry for <c>place_pipe</c> / <c>place_polygon</c>
        /// (ticket #53, ADR-0021 §6): ordered Int16 vertices. Empty for
        /// every other operation kind.
        /// </summary>
        public IReadOnlyList<PidPoint> Points { get; set; }

        /// <summary>
        /// Polygon closure for <c>place_polygon</c> (ticket #53): true
        /// (the default) writes <c>AttributePolygonOpen</c> 0 (closed);
        /// false writes 1 (open polyline).
        /// </summary>
        public bool Closed { get; set; }

        /// <summary>
        /// Typed live <b>Trend Object</b> configuration (ticket #53) for
        /// <c>place_trend</c> placements and <c>set_properties.trend</c>;
        /// null when the operation carries no trend block (an explicit
        /// <c>trend: null</c> clear rides on <see cref="ClearedProperties"/>).
        /// </summary>
        /// <summary>Symbol placement anchor (ticket #65, ADR-0023): "top_left"
        /// (default) or "bottom_left"; null means the default. Only
        /// meaningful on place_symbol / place_symbol_set.</summary>
        public string Anchor { get; set; }

        /// <summary>place_trend box-width auto-fit (ticket #65): when true,
        /// samples/pixels-per-sample are derived so the rendered Trend Object
        /// fills the requested width. Null = legacy defaults unless the
        /// service resolved the effective value during parsing.</summary>
        public bool? FitWidth { get; set; }

        public TrendProperties Trend { get; set; }

        /// <summary>
        /// Rooted absolute image path for <c>import_image</c> (ticket #53,
        /// ADR-0021 §6); null for every other operation kind.
        /// </summary>
        public string FilePath { get; set; }

        /// <summary>Typed <c>arrange_objects</c> action block (ticket #54, ADR-0021 §7), when set via the service.</summary>
        public ArrangeObjectsSpec Arrange { get; set; }

        /// <summary>Typed anchor-preserving affine request (ticket #54, ADR-0021 §8) from <c>scale_x</c>/<c>scale_y</c>/<c>rotate_deg</c>.</summary>
        public AffineScaleProperties AffineScale { get; set; }

        /// <summary>Typed merge-safe <c>set_page_properties</c> spec (ticket #54, ADR-0021 §9).</summary>
        public PagePropertiesSpec PageProperties { get; set; }

        /// <summary>Alias of <see cref="Arrange"/>.</summary>
        public ArrangeObjectsSpec ArrangeObjects
        {
            get { return Arrange; }
            set { Arrange = value; }
        }

        /// <summary>Convenience alias delegating to <see cref="Arrange"/> (created on set).</summary>
        public string ZOrder
        {
            get { return Arrange != null ? Arrange.ZOrder : null; }
            set { EnsureArrange().ZOrder = value; }
        }

        /// <summary>Convenience alias delegating to <see cref="Arrange"/> (created on set).</summary>
        public int? Rotate90
        {
            get { return Arrange != null ? Arrange.Rotate90 : (int?)null; }
            set { EnsureArrange().Rotate90 = value; }
        }

        /// <summary>Convenience alias delegating to <see cref="Arrange"/> (created on set).</summary>
        public bool? MirrorHorizontal
        {
            get { return Arrange != null ? Arrange.MirrorHorizontal : (bool?)null; }
            set { EnsureArrange().MirrorHorizontal = value; }
        }

        /// <summary>Convenience alias delegating to <see cref="Arrange"/> (created on set).</summary>
        public bool? MirrorVertical
        {
            get { return Arrange != null ? Arrange.MirrorVertical : (bool?)null; }
            set { EnsureArrange().MirrorVertical = value; }
        }

        /// <summary>Convenience alias delegating to <see cref="Arrange"/> (created on set); COM LockObject is one-way (#54).</summary>
        public bool? Lock
        {
            get { return Arrange != null ? Arrange.Lock : (bool?)null; }
            set { EnsureArrange().Lock = value; }
        }

        /// <summary>Alias of <see cref="Lock"/> named after the COM member.</summary>
        public bool? LockObject
        {
            get { return Lock; }
            set { Lock = value; }
        }

        /// <summary>Convenience alias delegating to <see cref="AffineScale"/> (created on set).</summary>
        public double? ScaleX
        {
            get { return AffineScale != null ? AffineScale.ScaleX : (double?)null; }
            set { EnsureAffineScale().ScaleX = value; }
        }

        /// <summary>Convenience alias delegating to <see cref="AffineScale"/> (created on set).</summary>
        public double? ScaleY
        {
            get { return AffineScale != null ? AffineScale.ScaleY : (double?)null; }
            set { EnsureAffineScale().ScaleY = value; }
        }

        /// <summary>Convenience alias delegating to <see cref="AffineScale"/> (created on set).</summary>
        public double? RotateDeg
        {
            get { return AffineScale != null ? AffineScale.RotateDeg : (double?)null; }
            set { EnsureAffineScale().RotateDeg = value; }
        }

        private ArrangeObjectsSpec EnsureArrange()
        {
            if (Arrange == null) Arrange = new ArrangeObjectsSpec();
            return Arrange;
        }

        private AffineScaleProperties EnsureAffineScale()
        {
            if (AffineScale == null) AffineScale = new AffineScaleProperties();
            return AffineScale;
        }

        // ------------------------------------------------------------------
        // Ticket #52 visual design styling (ADR-0021 §§1–5). Scalar fields
        // are nullable ("not supplied"); enum name/code pairs stay in sync
        // exactly like the #46 DTOs (setting either side updates both).
        // ------------------------------------------------------------------

        /// <summary><c>font</c> (non-empty string) → <c>AttributeTextFont</c>; Text-class only.</summary>
        public string Font { get; set; }

        /// <summary><c>font_size</c> 1..255 → <c>AttributeTextFontSize</c> (I2); Text-class only.</summary>
        public int? FontSize { get; set; }

        /// <summary><c>text_style</c> bitmask 0..15 → <c>AttributeTextStyle</c> (I2); Text-class only.</summary>
        public int? TextStyle { get; set; }

        private int? _textAlignCode;

        /// <summary><c>text_align</c> code 0=left/1=right/2=center → <c>AttributeTextJustification</c>; Text-class only.</summary>
        public int? TextAlignCode
        {
            get { return _textAlignCode; }
            set { _textAlignCode = value; }
        }

        /// <summary><c>text_align</c> wire name (left/right/center), synced with <see cref="TextAlignCode"/>.</summary>
        public string TextAlign
        {
            get { return _textAlignCode.HasValue ? VisualDesignStyling.TextAlignName(_textAlignCode.Value) : null; }
            set
            {
                int code;
                string ignored;
                _textAlignCode = value != null && VisualDesignStyling.TryParseTextAlign(value, out code, out ignored)
                    ? (int?)code
                    : null;
            }
        }

        /// <summary>Alias for <see cref="TextAlignCode"/> (COM <c>AttributeTextJustification</c> naming).</summary>
        public int? TextJustification
        {
            get { return _textAlignCode; }
            set { _textAlignCode = value; }
        }

        /// <summary><c>display_format</c> → <c>PropertiesDisplayValueTextPut(0, format)</c>; Text-class only.</summary>
        public string DisplayFormat { get; set; }

        /// <summary>Typed <c>button</c> block (ticket #52); Button-class only.</summary>
        public ButtonStyleSpec Button { get; set; }

        /// <summary><c>line_width</c> 1..32 → <c>AttributeLineWidth</c> (I2; 0 is rejected offline).</summary>
        public int? LineWidth { get; set; }

        private string _lineStyle;
        private int? _lineStyleCode;

        /// <summary><c>line_style</c> wire name (solid/dashed/dot/dash_dot/dash_dot_dot).</summary>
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

        /// <summary><c>line_style</c> code 0..4 → <c>AttributeLineStyle</c> (I2).</summary>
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

        /// <summary><c>rectangle_style</c> wire name (none/border/extra_line/border_extra_line); SquareV3 only.</summary>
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

        /// <summary><c>rectangle_style</c> code 0..3 → <c>AttributeRectangleStyle</c> (I2); SquareV3 only.</summary>
        public int? RectangleStyleCode
        {
            get { return _rectangleStyleCode; }
            set
            {
                _rectangleStyleCode = value;
                _rectangleStyle = value.HasValue ? VisualDesignStyling.RectangleStyleName(value.Value) : null;
            }
        }

        /// <summary><c>borderless</c> shorthand: true → <c>AttributeRectangleStyle</c> 0 (none), false → 1 (border); SquareV3 only, mutually exclusive with <c>rectangle_style</c>.</summary>
        public bool? Borderless { get; set; }

        /// <summary><c>filled</c> → <c>AttributeSetFill</c> ((short)(filled ? 1 : 0)).</summary>
        public bool? Filled { get; set; }

        /// <summary><c>corner_radius</c> 0..32 → <c>AttributeCornerRadius</c> (I2); SquareV3 only.</summary>
        public int? CornerRadius { get; set; }

        /// <summary>Typed <c>gradient</c> block (ticket #52); SquareV3/CircleV2 only. Explicit-null clear rides on <see cref="ClearedProperties"/>.</summary>
        public GradientStyleSpec Gradient { get; set; }

        /// <summary>Typed <c>effect_3d</c> block (ticket #52). Explicit-null clear rides on <see cref="ClearedProperties"/>.</summary>
        public Effect3dSpec Effect3d { get; set; }

        private string _ellipseStyle;
        private int? _ellipseStyleCode;

        /// <summary><c>ellipse_style</c> wire name (normal/pie/arc); CircleV2 only.</summary>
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

        /// <summary><c>ellipse_style</c> code 0..2 → <c>AttributeEllipseStyle</c> (I2); CircleV2 only.</summary>
        public int? EllipseStyleCode
        {
            get { return _ellipseStyleCode; }
            set
            {
                _ellipseStyleCode = value;
                _ellipseStyle = value.HasValue ? VisualDesignStyling.EllipseStyleName(value.Value) : null;
            }
        }

        /// <summary><c>start_angle</c> 0..360 → <c>AttributeStartAngle</c> (I2); CircleV2 only (negatives rejected offline — COM stores -1 verbatim).</summary>
        public int? StartAngle { get; set; }

        /// <summary><c>end_angle</c> 0..360 → <c>AttributeEndAngle</c> (I2); CircleV2 only.</summary>
        public int? EndAngle { get; set; }

        /// <summary>Typed <c>alarm_indicator_style</c> block (ticket #52); legacy <c>alarm_indicator</c>/<c>alarm_indicator_enabled</c> stay backwards-compatible.</summary>
        public AlarmIndicatorStyleSpec AlarmIndicatorStyle { get; set; }
    }

    /// <summary>Outcome of one applied operation in a mutation batch.</summary>
    public sealed class GraphicsMutationResult
    {
        public GraphicsMutationResult()
        {
            AnimationNumbers = new List<int>();
            Warnings = new List<string>();
        }

        /// <summary>Zero-based index of the operation in the batch.</summary>
        public int OperationIndex { get; set; }

        /// <summary>Operation kind that was applied.</summary>
        public string Operation { get; set; }

        /// <summary>
        /// **AN** handles affected: the new object's AN for placements,
        /// the target AN for <c>set_properties</c>, every deleted AN for
        /// <c>delete_objects</c>.
        /// </summary>
        public IReadOnlyList<int> AnimationNumbers { get; set; }

        /// <summary>First affected AN, or null when the operation affected none.</summary>
        public int? AnimationNumber
        {
            get { return AnimationNumbers != null && AnimationNumbers.Count > 0 ? AnimationNumbers[0] : (int?)null; }
        }

        /// <summary>Object class/kind reported by Graphics Builder when known (for example a <b>Genie</b> placement).</summary>
        public string ObjectType { get; set; }

        /// <summary>
        /// Non-blocking per-operation warnings (ticket #54: the
        /// <c>LockObject</c> one-way caveat of ADR-0021 §7). The mutation
        /// service surfaces these in the tool result warnings.
        /// </summary>
        public IReadOnlyList<string> Warnings { get; set; }

        /// <summary>
        /// Actual rendered bounds read back from Graphics Builder after a
        /// placement (ticket #65, ADR-0023); null when unreadable or for
        /// non-placement operations.
        /// </summary>
        public GraphicsObjectBounds Bounds { get; set; }
    }

    /// <summary>Rendered on-page bounds of a placed object (ticket #65, ADR-0023).</summary>
    public sealed class GraphicsObjectBounds
    {
        public int X { get; set; }

        public int Y { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public Dictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object>
            {
                { "x", X },
                { "y", Y },
                { "width", Width },
                { "height", Height }
            };
        }
    }

    /// <summary>Result of a fully applied, saved, and verified mutation batch.</summary>
    public sealed class GraphicsMutationBatchResult
    {
        public GraphicsMutationBatchResult()
        {
            Results = new List<GraphicsMutationResult>();
            ResolvedRefs = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Per-operation results in batch order.</summary>
        public IReadOnlyList<GraphicsMutationResult> Results { get; set; }

        /// <summary>
        /// Symbolic <c>ref</c> handles defined by placements in this
        /// batch mapped to their newly placed **AN** (ticket #51,
        /// ADR-0021); keys preserve the defining case, matching is
        /// case-insensitive. Empty when no placement defined a ref.
        /// </summary>
        public IReadOnlyDictionary<string, int> ResolvedRefs { get; set; }

        /// <summary>True when the page was persisted with <c>PageSave</c> after the last operation.</summary>
        public bool Saved { get; set; }
    }
}
