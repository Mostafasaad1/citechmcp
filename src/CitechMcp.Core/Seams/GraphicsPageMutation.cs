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
            ClearedProperties = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Operation kind: <c>place_genie</c>, <c>place_symbol</c>, <c>place_primitive</c>, <c>set_properties</c>, or <c>delete_objects</c>.</summary>
        public string Operation { get; set; }

        /// <summary>Target <b>AN</b> for edits to an existing object (<c>set_properties</c>); null when creating/deleting.</summary>
        public int? AnimationNumber { get; set; }

        /// <summary>Every <b>AN</b> a <c>delete_objects</c> operation removes, in caller order.</summary>
        public IReadOnlyList<int> TargetAnimationNumbers { get; set; }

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
    }

    /// <summary>Outcome of one applied operation in a mutation batch.</summary>
    public sealed class GraphicsMutationResult
    {
        public GraphicsMutationResult()
        {
            AnimationNumbers = new List<int>();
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
    }

    /// <summary>Result of a fully applied, saved, and verified mutation batch.</summary>
    public sealed class GraphicsMutationBatchResult
    {
        public GraphicsMutationBatchResult()
        {
            Results = new List<GraphicsMutationResult>();
        }

        /// <summary>Per-operation results in batch order.</summary>
        public IReadOnlyList<GraphicsMutationResult> Results { get; set; }

        /// <summary>True when the page was persisted with <c>PageSave</c> after the last operation.</summary>
        public bool Saved { get; set; }
    }
}
