using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using CitechMcp.Core.Backups;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tags;
using CitechMcp.Core.Tools;
using CitechMcp.Core.Topology;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Service behind <c>mutate_graphics_page</c> (ticket #15, stories
    /// 29/30, ADR 0004 + ADR 0008): fail-fast batch mutation of one
    /// <b>Graphics Page</b> against a closed allow-list.
    ///
    /// Pipeline: System Project block, pure structural pre-validation
    /// (unknown kinds/primitives/properties, missing/out-of-range
    /// fields — zero Builder calls), per-**Project** write lock,
    /// own-Project page existence, <b>Genie</b> substitution validation
    /// against the probed schema (cache/inspect route, ADR 0007),
    /// wiring-reference warnings (ADR 0004, non-blocking), pre-batch
    /// <b>Snapshot Backup</b> of the <c>.ctg</c> (pages contract, one
    /// operation id), bridge batch execution (attach, sequential ops,
    /// <c>PageSave</c>, re-enumeration verify). Any batch failure rolls
    /// the page back by restoring the snapshot bytes and reloading via
    /// the bridge; a rollback failure surfaces as <c>internal_error</c>
    /// with <c>rollback_failed</c> details and the backup id for manual
    /// <c>restore_backup</c>. No Studio Lockout (Builder-session
    /// operation); no DBF writes (snapshot of the `.ctg` only).
    /// </summary>
    public sealed class GraphicsMutationService
    {
        private const int MaxCoordinate = 32767;
        private const int MaxAnimationNumber = 32767;
        private const int MaxColorIndex = 255;
        private const int ReferencePageLimit = 5000;

        private static readonly HashSet<string> OperationKinds =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "place_genie", "place_symbol", "place_symbol_set", "place_primitive",
                "place_pipe", "place_polygon", "place_trend", "import_image",
                "set_properties", "delete_objects",
                "arrange_objects", "group_objects", "ungroup_object", "set_page_properties"
            };

        private static readonly Dictionary<string, PrimitiveDefaults> PrimitiveKinds =
            new Dictionary<string, PrimitiveDefaults>(StringComparer.OrdinalIgnoreCase)
            {
                { "line_pipe", new PrimitiveDefaults(100, 0) },
                { "rectangle", new PrimitiveDefaults(100, 50) },
                { "ellipse", new PrimitiveDefaults(100, 50) },
                { "text", new PrimitiveDefaults(0, 0) },
                { "button", new PrimitiveDefaults(100, 30) },
                { "number_display", new PrimitiveDefaults(0, 0) }
            };

        /// <summary>
        /// Closed <c>set_properties</c> allow-list (wire name to value
        /// kind). Every entry maps onto an evidenced COM member
        /// (ADR 0008); anything else is rejected pre-validation.
        /// </summary>
        private static readonly Dictionary<string, string> PropertyKinds =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "x", "int" },
                { "y", "int" },
                { "fill_color", "color" },
                { "line_color", "color" },
                { "text_color", "color" },
                { "text", "string" },
                { "visibility", "expression" },
                { "display_value", "expression" },
                { "display_value_type", "display_type" },
                { "touch_cicode", "expression" },
                { "alarm_indicator", "expression" },
                { "alarm_indicator_enabled", "bool" },
                { "scale_x", "scale" },
                { "scale_y", "scale" },
                { "rotate_deg", "rotate_deg" },
                // Ticket #52 visual design scalars (ADR-0021 §§1–3); the
                // block keys button/gradient/effect_3d/alarm_indicator_style
                // are intercepted in ParsePropertyEntries like the #46/#47
                // animation blocks.
                { "font", "font" },
                { "font_size", "font_size" },
                { "text_style", "text_style" },
                { "text_align", "text_align" },
                { "display_format", "display_format" },
                { "line_width", "line_width" },
                { "line_style", "line_style" },
                { "rectangle_style", "rectangle_style" },
                { "borderless", "bool" },
                { "filled", "bool" },
                { "corner_radius", "corner_radius" },
                { "ellipse_style", "ellipse_style" },
                { "start_angle", "angle" },
                { "end_angle", "angle" },
                // Block keys are intercepted in ParsePropertyEntries before
                // this table is consulted; listing them keeps the
                // unknown-property message complete.
                { "button", "visual_block" },
                { "gradient", "visual_block" },
                { "effect_3d", "visual_block" },
                { "alarm_indicator_style", "visual_block" }
            };

        private static readonly HashSet<string> DisplayValueTypes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "on_off", "multistate", "array", "numeric", "string"
            };

        /// <summary>
        /// Evidenced Cicode keywords skipped by the wiring scan
        /// (operators/literals appearing in help examples: Visibility
        /// "Hidden when" and alarm-indicator pages).
        /// </summary>
        private static readonly HashSet<string> CicodeKeywords =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "AND", "OR", "NOT", "TRUE", "FALSE"
            };

        private readonly ToolContext _context;

        public GraphicsMutationService(ToolContext context)
        {
            _context = context;
        }

        private sealed class PrimitiveDefaults
        {
            public PrimitiveDefaults(int width, int height)
            {
                Width = width;
                Height = height;
            }

            public int Width { get; }
            public int Height { get; }
        }

        private sealed class ParsedOperation
        {
            public int Index;
            public string Kind;
            public string LibraryName;
            public string LibraryProjectName;
            public bool ExplicitLibraryProject;
            public string ItemName;
            public string PrimitiveType;
            public int? X;
            public int? Y;
            public int? Width;
            public int? Height;
            public string Text;
            public Dictionary<string, string> Substitutions;
            public int? AnimationNumber;
            public List<int> AnimationNumbers;
            public string Ref;
            public string TargetRef;
            public List<object> TargetRefs;
            public bool HasInlineProperties;
            public Dictionary<string, object> InlineProperties;
            public HashSet<string> InlineClearedProperties;
            public Dictionary<string, object> Properties;
            public HashSet<string> ClearedProperties;
            public GraphicsColorValue FillColorValue;
            public GraphicsColorValue LineColorValue;
            public GraphicsColorValue TextColorValue;
            public SymbolSetBinding SymbolSet;
            public FillColorAnimationProperties FillColorAnimation;
            public FillLevelProperties FillLevel;
            public DisplayStatesProperties DisplayStates;
            public MovementAnimationSpec Movement;
            public ScalingAnimationSpec Scaling;
            public TransformationAxisSpec Rotation;
            public SliderAnimationSpec Slider;
            public MultiTouchSpec Touch;
            public AccessSpec Access;
            public List<PidPoint> Points;
            public bool Closed;
            public string Anchor;
            public bool? FitWidth;
            public TrendProperties Trend;
            public string FilePath;
            public ArrangeObjectsSpec Arrange;
            public AffineScaleProperties AffineScale;
            public PagePropertiesSpec PageProperties;
            // Ticket #52 visual design styling (ADR-0021 §§1–4).
            public string Font;
            public int? FontSize;
            public int? TextStyle;
            public int? TextAlignCode;
            public string DisplayFormat;
            public ButtonStyleSpec Button;
            public int? LineWidth;
            public int? LineStyleCode;
            public int? RectangleStyleCode;
            public bool? Borderless;
            public bool? Filled;
            public int? CornerRadius;
            public GradientStyleSpec Gradient;
            public Effect3dSpec Effect3d;
            public int? EllipseStyleCode;
            public int? StartAngle;
            public int? EndAngle;
            public AlarmIndicatorStyleSpec AlarmIndicatorStyle;

            public GraphicsPageMutation ToDto()
            {
                var dto = new GraphicsPageMutation
                {
                    Operation = Kind,
                    AnimationNumber = AnimationNumber,
                    Ref = Ref,
                    TargetRef = TargetRef,
                    TargetRefs = TargetRefs != null
                        ? (IReadOnlyList<object>)new List<object>(TargetRefs)
                        : new List<object>(),
                    HasInlineProperties = HasInlineProperties,
                    InlineProperties = InlineProperties != null
                        ? (IReadOnlyDictionary<string, object>)new Dictionary<string, object>(InlineProperties, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                    InlineClearedProperties = InlineClearedProperties != null
                        ? (IReadOnlyCollection<string>)new HashSet<string>(InlineClearedProperties, StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    TargetAnimationNumbers = AnimationNumbers != null
                        ? (IReadOnlyList<int>)new List<int>(AnimationNumbers)
                        : new List<int>(),
                    LibraryProjectName = LibraryProjectName,
                    LibraryName = LibraryName,
                    ItemName = ItemName,
                    PrimitiveType = PrimitiveType,
                    X = X,
                    Y = Y,
                    Width = Width,
                    Height = Height,
                    Text = Text,
                    Substitutions = Substitutions != null
                        ? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(Substitutions, StringComparer.Ordinal)
                        : new Dictionary<string, string>(),
                    Properties = Properties != null
                        ? (IReadOnlyDictionary<string, object>)new Dictionary<string, object>(Properties, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, object>(),
                    ClearedProperties = ClearedProperties != null
                        ? (IReadOnlyCollection<string>)new HashSet<string>(ClearedProperties, StringComparer.OrdinalIgnoreCase)
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    FillColorValue = FillColorValue,
                    LineColorValue = LineColorValue,
                    TextColorValue = TextColorValue,
                    SymbolSet = SymbolSet,
                    FillColorAnimation = FillColorAnimation,
                    FillLevel = FillLevel,
                    DisplayStates = DisplayStates,
                    Movement = Movement,
                    Scaling = Scaling,
                    Rotation = Rotation,
                    Slider = Slider,
                    Touch = Touch,
                    Access = Access,
                    Points = Points != null
                        ? (IReadOnlyList<PidPoint>)new List<PidPoint>(Points)
                        : new List<PidPoint>(),
                    Closed = Closed,
                    Anchor = Anchor,
                    FitWidth = FitWidth,
                    Trend = Trend,
                    FilePath = FilePath,
                    Arrange = Arrange,
                    AffineScale = AffineScale,
                    PageProperties = PageProperties,
                    Font = Font,
                    FontSize = FontSize,
                    TextStyle = TextStyle,
                    TextAlignCode = TextAlignCode,
                    DisplayFormat = DisplayFormat,
                    Button = Button,
                    LineWidth = LineWidth,
                    LineStyleCode = LineStyleCode,
                    RectangleStyleCode = RectangleStyleCode,
                    Borderless = Borderless,
                    Filled = Filled,
                    CornerRadius = CornerRadius,
                    Gradient = Gradient,
                    Effect3d = Effect3d,
                    EllipseStyleCode = EllipseStyleCode,
                    StartAngle = StartAngle,
                    EndAngle = EndAngle,
                    AlarmIndicatorStyle = AlarmIndicatorStyle
                };
                return dto;
            }
        }

        // ------------------------------------------------------------------
        // mutate_graphics_page
        // ------------------------------------------------------------------

        public ToolResult MutateGraphicsPage(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            ValidateSingleSegmentProjectName(projectName);
            string pageName = TopologyToolArguments.RequireString(arguments, "page_name");
            ValidatePageName(projectName, pageName);
            List<object> rawOperations = RequireOperationsArray(arguments, "operations");

            ThrowIfSystemProject(projectName);

            // Pure structural pre-validation: runs before the lock and
            // before any bridge traffic, so allow-list failures make
            // zero Builder calls (asserted by fake counters in tests).
            var parseIssues = new List<object>();
            List<ParsedOperation> operations = ParseOperations(rawOperations, parseIssues);
            if (parseIssues.Count > 0)
            {
                throw ValidationFailed(projectName, pageName, parseIssues,
                    "Graphics mutation batch failed pre-validation (closed allow-list); no Builder calls were made.");
            }

            using (ProjectWriteLock writeLock = AcquireWriteLockOrThrow(projectName))
            {
                string ownDirectory = ResolveOwnProjectDirectoryOrThrow(projectName);
                string displayProject = DirectoryLeafName(ownDirectory, projectName);
                string pageFilePath;
                string actualPageFileName;
                if (!TryFindPageFile(ownDirectory, pageName, out pageFilePath, out actualPageFileName))
                {
                    throw new ToolException(
                        ToolErrorCode.NotFound,
                        "Graphics Page '" + pageName + "' was not found (no .ctg file) in Project '" + displayProject + "'.",
                        new Dictionary<string, object>
                        {
                            { "project_name", displayProject },
                            { "page_name", pageName },
                            { "reason", "page_not_found" }
                        });
                }

                string canonicalPageName = Path.GetFileNameWithoutExtension(actualPageFileName);

                // Symbol Set offline pre-validation (ticket #45,
                // ADR-0020 §3): run BEFORE Genie substitution probing so
                // mixed place_genie + place_symbol_set batches with a
                // missing Symbol still fail with zero Builder calls.
                var symbolSetIssues = new List<object>();
                ValidateSymbolSetsOffline(displayProject, operations, symbolSetIssues);
                if (symbolSetIssues.Count > 0)
                {
                    throw ValidationFailed(displayProject, canonicalPageName, symbolSetIssues,
                        "Graphics mutation batch failed Symbol Set offline Symbol validation; no mutation was applied and no Builder calls were made.");
                }

                // Button-symbol offline pre-validation (ticket #52,
                // ADR-0021 §5): same cached-catalog pattern as Symbol
                // Sets — a symbol button's {library_name, symbol_name}
                // must exist in the active Include chain before any
                // Snapshot Backup or Builder contact.
                var buttonIssues = new List<object>();
                ValidateButtonsOffline(displayProject, operations, buttonIssues);
                if (buttonIssues.Count > 0)
                {
                    throw ValidationFailed(displayProject, canonicalPageName, buttonIssues,
                        "Graphics mutation batch failed button Symbol offline validation; no mutation was applied and no Builder calls were made.");
                }

                // Genie substitution validation against the probed
                // schema (cache/inspect). Structural and offline Symbol
                // Set failures above never reach here; this read-only
                // probe is the only possible pre-batch bridge traffic.
                var schemaIssues = new List<object>();
                ValidateGenieSubstitutions(displayProject, operations, schemaIssues);
                if (schemaIssues.Count > 0)
                {
                    throw ValidationFailed(displayProject, canonicalPageName, schemaIssues,
                        "Graphics mutation batch failed Genie substitution validation; no mutation was applied.");
                }

                // Wiring warnings (ADR 0004): live tag + equipment
                // name sets across the Include chain, loaded once.
                // Ticket #59 (ADR-0022): trend pens additionally resolve
                // against TREND.DBF Trend Tags (not Variable Tags).
                var envelopeWarnings = new List<string>();
                HashSet<string> tagNames = LoadLiveVariableTagNames(displayProject, envelopeWarnings);
                HashSet<string> equipmentNames = LoadLiveEquipmentNames(displayProject, envelopeWarnings);
                TrendPenContext trendContext = BuildTrendPenContext(
                    displayProject, ownDirectory, operations, tagNames, envelopeWarnings);
                List<object> wiringWarnings = ComputeWiringWarnings(operations, tagNames, equipmentNames, trendContext);
                // Ticket #65 (ADR-0023 Probe 2): non-blocking ADR-0004
                // design warnings for static Pipe colours and dark-theme
                // effect_3d, surfaced in data["warnings"] and the envelope.
                List<object> designWarnings = ComputeDesignWarnings(operations);
                wiringWarnings.AddRange(designWarnings);
                var designSeen = new HashSet<string>(envelopeWarnings, StringComparer.Ordinal);
                foreach (object designWarning in designWarnings)
                {
                    var row = designWarning as Dictionary<string, object>;
                    object messageValue;
                    if (row != null && row.TryGetValue("message", out messageValue) && messageValue is string
                        && designSeen.Add((string)messageValue))
                    {
                        envelopeWarnings.Add((string)messageValue);
                    }
                }

                // Pre-batch Snapshot Backup of the .ctg (pages contract).
                string operationId = Guid.NewGuid().ToString("N");
                string operationTimestamp = DateTime.Now.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
                var backups = new List<string>();
                string backupPath = BackupPageFile(ownDirectory, pageFilePath, actualPageFileName, displayProject, operationId, operationTimestamp);
                if (backupPath != null)
                {
                    backups.Add(backupPath);
                }

                string backupId = backupPath != null ? Path.GetFileNameWithoutExtension(backupPath) : null;

                IGraphicsBuilderBridge bridge = RequireBridge();
                List<GraphicsPageMutation> dtos = operations.Select(o => o.ToDto()).ToList();
                GraphicsMutationBatchResult batchResult;
                try
                {
                    batchResult = bridge.ApplyMutationBatch(displayProject, canonicalPageName, dtos);
                }
                catch (GraphicsMutationBatchException bex)
                {
                    throw RollbackAfterBatchFailure(
                        bridge, displayProject, canonicalPageName, ownDirectory, pageFilePath,
                        backupPath, operationId, backups,
                        bex.AppliedOperationIndexes, bex.FailedOperationIndex, bex.Phase,
                        bex.FailureCode, bex.FailureMessage, bex.FailureDetails);
                }
                catch (ToolException)
                {
                    // Attach/mismatch/modal-stage failure before any
                    // operation was applied: propagate the frozen code;
                    // the snapshot on disk is untouched and listable.
                    throw;
                }
                catch (Exception ex)
                {
                    throw RollbackAfterBatchFailure(
                        bridge, displayProject, canonicalPageName, ownDirectory, pageFilePath,
                        backupPath, operationId, backups,
                        new List<int>(), null, "operations",
                        ToolErrorCode.InternalError, ex.Message,
                        new Dictionary<string, object>
                        {
                            { "exception_type", ex.GetType().Name },
                            { "exception_message", ex.Message }
                        });
                }

                if (batchResult == null || batchResult.Results == null || batchResult.Results.Count != operations.Count)
                {
                    throw RollbackAfterBatchFailure(
                        bridge, displayProject, canonicalPageName, ownDirectory, pageFilePath,
                        backupPath, operationId, backups,
                        operations.Select(o => o.Index).ToList(), null, "verify",
                        ToolErrorCode.InternalError,
                        "Graphics Builder batch returned an unexpected result count; the page was rolled back.",
                        new Dictionary<string, object>
                        {
                            { "expected_results", operations.Count },
                            { "actual_results", batchResult != null && batchResult.Results != null ? batchResult.Results.Count : -1 }
                        });
                }

                var applied = new List<object>();
                foreach (GraphicsMutationResult result in batchResult.Results)
                {
                    ParsedOperation parsed = operations.FirstOrDefault(o => o.Index == result.OperationIndex);
                    var entry = new Dictionary<string, object>
                    {
                        { "operation_index", result.OperationIndex },
                        { "kind", parsed != null ? parsed.Kind : result.Operation },
                        { "operation", result.Operation },
                        { "an", result.AnimationNumber.HasValue ? (object)result.AnimationNumber.Value : null },
                        { "animation_number", result.AnimationNumber.HasValue ? (object)result.AnimationNumber.Value : null },
                        { "ans", result.AnimationNumbers != null ? result.AnimationNumbers.Cast<object>().ToList() : new List<object>() },
                        { "object_type", result.ObjectType }
                    };
                    if (parsed != null && parsed.Ref != null)
                    {
                        entry["ref"] = parsed.Ref;
                    }

                    if (result.Bounds != null)
                    {
                        entry["bounds"] = result.Bounds.ToDictionary();
                    }

                    applied.Add(entry);
                }

                var data = new Dictionary<string, object>
                {
                    { "project_name", displayProject },
                    { "page_name", canonicalPageName },
                    { "operation_id", operationId },
                    { "backup_id", backupId },
                    { "backups", backups.Cast<object>().ToList() },
                    { "applied", applied },
                    { "applied_count", applied.Count },
                    { "saved", batchResult.Saved },
                    { "warnings", wiringWarnings }
                };
                Dictionary<string, object> refsEnvelope = BuildRefsEnvelope(batchResult, operations);
                if (refsEnvelope.Count > 0)
                {
                    data["refs"] = refsEnvelope;
                }

                // Ticket #54: bridge per-operation warnings (e.g. the
                // LockObject one-way caveat) plus the service-detected lock
                // warning surface as non-blocking envelope warnings.
                var seenEnvelopeWarnings = new HashSet<string>(envelopeWarnings, StringComparer.Ordinal);
                foreach (GraphicsMutationResult opResult in batchResult.Results)
                {
                    if (opResult.Warnings == null) continue;
                    foreach (string warning in opResult.Warnings)
                    {
                        if (warning != null && seenEnvelopeWarnings.Add(warning)) envelopeWarnings.Add(warning);
                    }
                }

                foreach (ParsedOperation parsed in operations)
                {
                    if (parsed.Arrange != null && parsed.Arrange.Lock == true
                        && seenEnvelopeWarnings.Add(LayoutWarningMessages.LockObjectOneWay))
                    {
                        envelopeWarnings.Add(LayoutWarningMessages.LockObjectOneWay);
                    }
                }

                return ToolResult.Success(data, envelopeWarnings);
            }
        }

        /// <summary>
        /// Build the <c>refs</c> envelope map (ticket #51): defined ref
        /// names (definition order, defining case preserved) to placed
        /// **AN**s. Bridge <see cref="GraphicsMutationBatchResult.ResolvedRefs"/>
        /// wins; a per-operation result AN is the fallback for bridges
        /// that predate the field.
        /// </summary>
        private static Dictionary<string, object> BuildRefsEnvelope(
            GraphicsMutationBatchResult batchResult, List<ParsedOperation> operations)
        {
            var refs = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (ParsedOperation parsed in operations)
            {
                if (parsed.Ref == null) continue;
                int an;
                if (batchResult.ResolvedRefs != null
                    && batchResult.ResolvedRefs.TryGetValue(parsed.Ref, out an))
                {
                    refs[parsed.Ref] = an;
                    continue;
                }

                GraphicsMutationResult result = null;
                foreach (GraphicsMutationResult candidate in batchResult.Results)
                {
                    if (candidate.OperationIndex == parsed.Index) { result = candidate; break; }
                }

                if (result != null && result.AnimationNumber.HasValue)
                {
                    refs[parsed.Ref] = result.AnimationNumber.Value;
                }
            }

            if (batchResult.ResolvedRefs != null)
            {
                foreach (KeyValuePair<string, int> pair in batchResult.ResolvedRefs)
                {
                    if (!refs.ContainsKey(pair.Key)) refs[pair.Key] = pair.Value;
                }
            }

            return refs;
        }

        // ------------------------------------------------------------------
        // Structural parsing / allow-list validation (no bridge calls)
        // ------------------------------------------------------------------

        private static List<ParsedOperation> ParseOperations(List<object> rawOperations, List<object> issues)
        {
            var operations = new List<ParsedOperation>();
            for (int i = 0; i < rawOperations.Count; i++)
            {
                Dictionary<string, object> raw = TopologyToolArguments.AsDictionary(rawOperations[i]);
                if (raw == null)
                {
                    issues.Add(OpIssue(i, "operations", "operations[" + i + "] must be an object with a 'kind' field."));
                    continue;
                }

                string kind;
                if (!TryGetCaseInsensitive(raw, "kind", out kind) || string.IsNullOrWhiteSpace(kind))
                {
                    issues.Add(OpIssue(i, "kind", "operations[" + i + "] is missing the required string field 'kind'."));
                    continue;
                }

                kind = kind.Trim();
                if (string.Equals(kind, "super_genie", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kind, "place_super_genie", StringComparison.OrdinalIgnoreCase))
                {
                    issues.Add(OpIssue(i, "kind",
                        "Super Genie placement is out of V1 (ADR 0007 verdict): kind '" + kind + "' is rejected at validation."));
                    continue;
                }

                if (!OperationKinds.Contains(kind))
                {
                    issues.Add(OpIssue(i, "kind",
                        "Unknown operation kind '" + kind + "'; allowed kinds are: place_genie, place_symbol, place_symbol_set, place_primitive, place_pipe, place_polygon, place_trend, import_image, set_properties, delete_objects, arrange_objects, group_objects, ungroup_object, set_page_properties."));
                    continue;
                }

                var parsed = new ParsedOperation
                {
                    Index = i,
                    Kind = kind.ToLowerInvariant(),
                    Substitutions = new Dictionary<string, string>(StringComparer.Ordinal),
                    AnimationNumbers = new List<int>(),
                    TargetRefs = new List<object>(),
                    InlineProperties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                    InlineClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Properties = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                    ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                    Points = new List<PidPoint>(),
                    Closed = true
                };
                operations.Add(parsed);

                switch (parsed.Kind)
                {
                    case "place_genie":
                        ParsePlacedLibraryItem(parsed, raw, issues, isGenie: true);
                        break;
                    case "place_symbol":
                        ParsePlacedLibraryItem(parsed, raw, issues, isGenie: false);
                        break;
                    case "place_symbol_set":
                        ParsePlaceSymbolSet(parsed, raw, issues);
                        break;
                    case "place_primitive":
                        ParsePrimitive(parsed, raw, issues);
                        break;
                    case "place_pipe":
                        ParsePlacePipe(parsed, raw, issues);
                        break;
                    case "place_polygon":
                        ParsePlacePolygon(parsed, raw, issues);
                        break;
                    case "place_trend":
                        ParsePlaceTrend(parsed, raw, issues);
                        break;
                    case "import_image":
                        ParseImportImage(parsed, raw, issues);
                        break;
                    case "set_properties":
                        ParseSetProperties(parsed, raw, issues);
                        break;
                    case "delete_objects":
                        ParseDeleteObjects(parsed, raw, issues);
                        break;
                    case "arrange_objects":
                        ParseArrangeObjects(parsed, raw, issues);
                        break;
                    case "group_objects":
                        ParseGroupObjects(parsed, raw, issues);
                        break;
                    case "ungroup_object":
                        ParseUngroupObject(parsed, raw, issues);
                        break;
                    case "set_page_properties":
                        ParseSetPageProperties(parsed, raw, issues);
                        break;
                }
            }

            ValidateRefHandles(operations, issues);
            return operations;
        }

        private static bool IsPlacementKind(string kind)
        {
            return string.Equals(kind, "place_genie", StringComparison.Ordinal)
                || string.Equals(kind, "place_symbol", StringComparison.Ordinal)
                || string.Equals(kind, "place_symbol_set", StringComparison.Ordinal)
                || string.Equals(kind, "place_primitive", StringComparison.Ordinal)
                || string.Equals(kind, "place_pipe", StringComparison.Ordinal)
                || string.Equals(kind, "place_polygon", StringComparison.Ordinal)
                || string.Equals(kind, "place_trend", StringComparison.Ordinal)
                || string.Equals(kind, "import_image", StringComparison.Ordinal);
        }

        /// <summary>
        /// Ref-name syntax (ticket #51, ADR-0021):
        /// <c>^[A-Za-z_][A-Za-z0-9_-]{0,63}$</c> — 1..64 chars, never a
        /// leading <c>$</c>. Input must already be trimmed by the caller
        /// for definitions; target remainders are checked untrimmed so a
        /// space inside <c>"$ card"</c> fails.
        /// </summary>
        private static bool IsValidRefName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 64) return false;
            char first = name[0];
            if (!char.IsLetter(first) && first != '_') return false;
            for (int i = 1; i < name.Length; i++)
            {
                char c = name[i];
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-') return false;
            }

            return true;
        }

        /// <summary>
        /// Optional symbol <c>anchor</c> (ticket #65, ADR-0023):
        /// <c>"top_left"</c> (default) or <c>"bottom_left"</c>; any other
        /// value fails validation before any Builder call. Omitted leaves
        /// <see cref="ParsedOperation.Anchor"/> null (= default).
        /// </summary>
        private static void ParseAnchorField(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            object value;
            if (!TryGetCaseInsensitiveValue(raw, "anchor", out value) || value == null) return;
            string text = value as string;
            string normalized = text != null
                ? text.Trim().ToLowerInvariant().Replace("-", "_")
                : null;
            if (normalized == "top_left" || normalized == "bottom_left")
            {
                parsed.Anchor = normalized;
                return;
            }

            issues.Add(OpIssue(parsed.Index, "anchor",
                "operations[" + parsed.Index + "].anchor must be \"top_left\" (default) or \"bottom_left\"; got '"
                + (value != null ? Convert.ToString(value, CultureInfo.InvariantCulture) : "(null)") + "'."));
        }

        private static void ParseRefField(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            object value;
            if (!TryGetCaseInsensitiveValue(raw, "ref", out value)) return;
            string text = value as string;
            string trimmed = text != null ? text.Trim() : null;
            if (trimmed == null || !IsValidRefName(trimmed))
            {
                issues.Add(OpIssue(parsed.Index, "ref",
                    "operations[" + parsed.Index + "].ref must be a string matching ^[A-Za-z_][A-Za-z0-9_-]{0,63}$ "
                    + "(1-64 chars, starting with a letter or underscore, no leading '$'); got '"
                    + (value != null ? Convert.ToString(value, CultureInfo.InvariantCulture) : "(null)") + "'."));
                return;
            }

            parsed.Ref = trimmed;
        }

        /// <summary>
        /// Cross-operation $ref validation (ticket #51): definitions
        /// must be unique (case-insensitive) and every target must name
        /// a ref defined by an earlier operation in the same batch.
        /// Duplicate, forward, self, and unknown references fail here
        /// with zero Builder calls.
        /// </summary>
        private static void ValidateRefHandles(List<ParsedOperation> operations, List<object> issues)
        {
            var definitions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (ParsedOperation parsed in operations)
            {
                if (parsed.Ref == null) continue;
                int firstIndex;
                if (definitions.TryGetValue(parsed.Ref, out firstIndex))
                {
                    issues.Add(OpIssue(parsed.Index, "ref",
                        "operations[" + parsed.Index + "].ref '" + parsed.Ref
                        + "' duplicates the ref already defined at operations[" + firstIndex
                        + "] (ref names are unique case-insensitively within a batch)."));
                }
                else
                {
                    definitions[parsed.Ref] = parsed.Index;
                }
            }

            foreach (ParsedOperation parsed in operations)
            {
                if (parsed.TargetRef != null)
                {
                    ValidateTargetRef(parsed, parsed.TargetRef, "an", definitions, issues);
                }

                if (parsed.TargetRefs != null)
                {
                    foreach (object entry in parsed.TargetRefs)
                    {
                        string refName = entry as string;
                        if (refName != null)
                        {
                            ValidateTargetRef(parsed, refName, "ans", definitions, issues);
                        }
                    }
                }
            }
        }

        private static void ValidateTargetRef(
            ParsedOperation parsed, string refName, string field,
            Dictionary<string, int> definitions, List<object> issues)
        {
            int definedAt;
            if (!definitions.TryGetValue(refName, out definedAt))
            {
                issues.Add(OpIssue(parsed.Index, field,
                    "operations[" + parsed.Index + "]." + field + " references '$" + refName
                    + "', which no earlier operation in this batch defines with 'ref'; define it on a placement before use."));
                return;
            }

            if (definedAt >= parsed.Index)
            {
                string relation = definedAt == parsed.Index
                    ? "refers to its own 'ref'"
                    : "is defined later at operations[" + definedAt + "]";
                issues.Add(OpIssue(parsed.Index, field,
                    "operations[" + parsed.Index + "]." + field + " references '$" + refName + "', which " + relation
                    + "; $ref targets must be defined by an earlier operation in the same batch (forward/self references are rejected)."));
            }
        }

        /// <summary>
        /// Parse the <c>an</c> target of a <c>set_properties</c> operation:
        /// a numeric AN (legacy shape, numeric strings tolerated exactly
        /// as before) or a <c>"$ref_name"</c> symbolic target (ticket #51).
        /// </summary>
        private static void ParseSingleTargetAn(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            object value;
            if (!TryGetCaseInsensitiveValue(raw, "an", out value) || value == null)
            {
                issues.Add(OpIssue(i, "an",
                    "operations[" + i + "].an must be an integer between 1 and " + MaxAnimationNumber + "."));
                return;
            }

            string text = value as string;
            if (text != null)
            {
                string trimmed = text.Trim();
                if (trimmed.StartsWith("$", StringComparison.Ordinal))
                {
                    string refName = trimmed.Substring(1);
                    if (!IsValidRefName(refName))
                    {
                        issues.Add(OpIssue(i, "an",
                            "operations[" + i + "].an '" + text + "' is a malformed $ref target; expected '$' followed by a ref name matching ^[A-Za-z_][A-Za-z0-9_-]{0,63}$."));
                        return;
                    }

                    parsed.TargetRef = refName;
                    return;
                }
            }

            int parsedInt;
            if (!TopologyToolArguments.TryToInt(value, out parsedInt) || parsedInt < 1 || parsedInt > MaxAnimationNumber)
            {
                issues.Add(OpIssue(i, "an",
                    "operations[" + i + "].an must be an integer between 1 and " + MaxAnimationNumber + "."));
                return;
            }

            parsed.AnimationNumber = parsedInt;
        }

        private static void ParsePlacedLibraryItem(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, bool isGenie)
        {
            int i = parsed.Index;
            string itemField = isGenie ? "genie_name" : "symbol_name";
            RejectUnknownKeys(parsed, raw, issues, isGenie
                ? new[] { "kind", "library_name", itemField, "x", "y", "width", "height", "substitutions", "library_project_name", "ref", "properties" }
                : new[] { "kind", "library_name", itemField, "x", "y", "width", "height", "substitutions", "library_project_name", "ref", "properties", "anchor" });
            parsed.LibraryName = RequiredSingleSegmentString(parsed, raw, issues, "library_name");
            parsed.ItemName = RequiredSingleSegmentString(parsed, raw, issues, itemField);
            parsed.LibraryProjectName = null; // Genies: resolved from the probed schema; Symbols: bridge falls back to the target Project.
            parsed.ExplicitLibraryProject = false;
            object libraryProjectValue;
            if (TryGetCaseInsensitiveValue(raw, "library_project_name", out libraryProjectValue) && libraryProjectValue != null)
            {
                string sourceProject = (libraryProjectValue as string)?.Trim();
                if (string.IsNullOrEmpty(sourceProject)
                    || !CitechMcp.Core.Environment.CitectHostEnvironment.IsSinglePathSegment(sourceProject))
                {
                    issues.Add(OpIssue(i, "library_project_name",
                        "operations[" + i + "].library_project_name must be a single project name without path separators."));
                }
                else
                {
                    parsed.LibraryProjectName = sourceProject;
                    parsed.ExplicitLibraryProject = true;
                }
            }
            parsed.X = RequiredCoordinate(parsed, raw, issues, "x");
            parsed.Y = RequiredCoordinate(parsed, raw, issues, "y");
            RejectResizeFields(parsed, raw, issues);
            if (!isGenie)
            {
                ParseAnchorField(parsed, raw, issues);
            }

            if (isGenie)
            {
                object subsValue;
                if (TryGetCaseInsensitiveValue(raw, "substitutions", out subsValue) && subsValue != null)
                {
                    Dictionary<string, object> subs = TopologyToolArguments.AsDictionary(subsValue);
                    if (subs == null)
                    {
                        issues.Add(OpIssue(i, "substitutions", "operations[" + i + "].substitutions must be an object mapping parameter names to string values."));
                    }
                    else
                    {
                        foreach (KeyValuePair<string, object> pair in subs)
                        {
                            string param = (pair.Key ?? string.Empty).Trim();
                            string text = pair.Value as string;
                            if (param.Length == 0)
                            {
                                issues.Add(OpIssue(i, "substitutions", "operations[" + i + "].substitutions contains an empty parameter name."));
                            }
                            else if (text == null)
                            {
                                issues.Add(OpIssue(i, "substitutions." + param,
                                    "operations[" + i + "].substitutions['" + param + "'] must be a string value."));
                            }
                            else if (parsed.Substitutions.ContainsKey(param))
                            {
                                issues.Add(OpIssue(i, "substitutions." + param,
                                    "operations[" + i + "].substitutions supplies parameter '" + param + "' more than once."));
                            }
                            else
                            {
                                parsed.Substitutions[param] = text;
                            }
                        }
                    }
                }
            }
            else
            {
                object subsValue;
                if (TryGetCaseInsensitiveValue(raw, "substitutions", out subsValue) && subsValue != null)
                {
                    issues.Add(OpIssue(i, "substitutions",
                        "Symbols take no substitution parameters (Glossary: Symbol); remove 'substitutions' from this place_symbol operation."));
                }
            }

            parsed.Properties["library_name"] = parsed.LibraryName;
            if (parsed.ExplicitLibraryProject)
            {
                parsed.Properties["library_project_name"] = parsed.LibraryProjectName;
            }

            parsed.Properties[itemField] = parsed.ItemName;
            if (parsed.X.HasValue) parsed.Properties["x"] = parsed.X.Value;
            if (parsed.Y.HasValue) parsed.Properties["y"] = parsed.Y.Value;
            if (parsed.Substitutions.Count > 0)
            {
                parsed.Properties["substitutions"] =
                    parsed.Substitutions.Cast<KeyValuePair<string, string>>().ToDictionary(p => (object)p.Key, p => (object)p.Value);
            }

            if (parsed.Anchor != null)
            {
                parsed.Properties["anchor"] = parsed.Anchor;
            }

            ParseRefField(parsed, raw, issues);
            ParseInlineProperties(parsed, raw, issues, rejectSymbolSet: false);
        }

        /// <summary>
        /// <c>place_symbol_set</c> (ticket #45): x/y plus the shared
        /// Symbol Set block {mode, expressions, symbols}. Structural
        /// findings (mode/index bounds, duplicates, empty names) are
        /// collected here with zero Builder calls; the offline catalog
        /// existence check runs later in <see cref="ValidateSymbolSetsOffline"/>.
        /// </summary>
        private static void ParsePlaceSymbolSet(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "x", "y", "mode", "expressions", "symbols", "ref", "properties", "anchor" });
            parsed.X = RequiredCoordinate(parsed, raw, issues, "x");
            parsed.Y = RequiredCoordinate(parsed, raw, issues, "y");
            ParseAnchorField(parsed, raw, issues);

            var block = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            object value;
            if (TryGetCaseInsensitiveValue(raw, "mode", out value)) block["mode"] = value;
            if (TryGetCaseInsensitiveValue(raw, "expressions", out value)) block["expressions"] = value;
            if (TryGetCaseInsensitiveValue(raw, "symbols", out value)) block["symbols"] = value;

            var symbolIssues = new List<SymbolSetValidationIssue>();
            SymbolSetBinding binding;
            if (SymbolSetAnimation.TryParseBlock(block, "operations[" + parsed.Index + "]", out binding, symbolIssues))
            {
                parsed.SymbolSet = binding;
                parsed.Properties["symbol_set"] = binding.ToDictionary();
                if (binding.Expressions != null)
                {
                    parsed.Properties["expressions"] = binding.Expressions.Cast<object>().ToList();
                }
            }
            else
            {
                foreach (SymbolSetValidationIssue issue in symbolIssues)
                {
                    issues.Add(OpIssue(parsed.Index, issue.Field, issue.Message));
                }
            }

            MirrorCommonProperties(parsed);
            if (parsed.Anchor != null)
            {
                parsed.Properties["anchor"] = parsed.Anchor;
            }

            ParseRefField(parsed, raw, issues);
            ParseInlineProperties(parsed, raw, issues, rejectSymbolSet: true);
        }

        private static void ParsePrimitive(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "primitive_type", "x", "y", "width", "height", "text", "ref", "properties" });
            string type = RequiredWireString(parsed, raw, issues, "primitive_type");
            PrimitiveDefaults defaults = new PrimitiveDefaults(100, 50);
            bool knownType = type != null && PrimitiveKinds.TryGetValue(type, out defaults);
            if (type != null && !knownType)
            {
                issues.Add(OpIssue(i, "primitive_type",
                    "Unknown primitive_type '" + type + "'; allowed primitive types are: line_pipe, rectangle, ellipse, text, button, number_display."));
                defaults = new PrimitiveDefaults(100, 50);
            }

            parsed.PrimitiveType = knownType ? type.ToLowerInvariant() : type;
            parsed.X = RequiredCoordinate(parsed, raw, issues, "x");
            parsed.Y = RequiredCoordinate(parsed, raw, issues, "y");
            parsed.Width = OptionalCoordinate(parsed, raw, issues, "width", defaults.Width, allowZero: false);
            // Ticket #17 Phase M: a horizontal line_pipe legitimately has
            // height 0 (its PrimitiveDefaults height is 0, valid when the
            // field is omitted); explicit height=0 must validate too.
            bool allowZeroHeight = knownType
                && string.Equals(parsed.PrimitiveType, "line_pipe", StringComparison.Ordinal);
            parsed.Height = OptionalCoordinate(parsed, raw, issues, "height", defaults.Height, allowZeroHeight);

            string text = null;
            object textValue;
            bool hasText = TryGetCaseInsensitiveValue(raw, "text", out textValue) && textValue != null;
            if (hasText)
            {
                text = textValue as string;
                if (text == null)
                {
                    issues.Add(OpIssue(i, "text", "operations[" + i + "].text must be a string."));
                    hasText = false;
                }
            }

            if (knownType)
            {
                if (string.Equals(parsed.PrimitiveType, "text", StringComparison.Ordinal)
                    && (!hasText || string.IsNullOrWhiteSpace(text)))
                {
                    issues.Add(OpIssue(i, "text", "operations[" + i + "] of primitive_type 'text' requires a non-empty 'text' field."));
                }
                else if ((string.Equals(parsed.PrimitiveType, "line_pipe", StringComparison.Ordinal)
                    || string.Equals(parsed.PrimitiveType, "rectangle", StringComparison.Ordinal)
                    || string.Equals(parsed.PrimitiveType, "ellipse", StringComparison.Ordinal)) && hasText)
                {
                    issues.Add(OpIssue(i, "text",
                        "operations[" + i + "].text is only allowed for primitive_type text, button, or number_display (ADR 0008 evidence)."));
                }
            }

            parsed.Text = hasText ? text : null;
            ValidateExtent(parsed, raw, issues);
            MirrorCommonProperties(parsed);
            if (parsed.Text != null) parsed.Properties["text"] = parsed.Text;
            parsed.Properties["primitive_type"] = parsed.PrimitiveType;
            ParseRefField(parsed, raw, issues);
            ParseInlineProperties(parsed, raw, issues, rejectSymbolSet: false);
        }

        // ------------------------------------------------------------------
        // Ticket #53 placements (ADR-0021 §6): place_pipe / place_polygon /
        // place_trend / import_image. All guards run offline with zero
        // Builder calls; ref + inline properties reuse the #51 lanes.
        // ------------------------------------------------------------------

        private static void ParsePlacePipe(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "points", "ref", "properties" });
            parsed.Points = RequiredPoints(parsed, raw, issues, minimumCount: 2);
            if (parsed.Points != null)
            {
                parsed.Properties["points"] = PidGeometryAndTrendWire.PointsToObjects(parsed.Points);
            }

            ParseRefField(parsed, raw, issues);
            ParseInlineProperties(parsed, raw, issues, rejectSymbolSet: false);
        }

        private static void ParsePlacePolygon(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "points", "closed", "ref", "properties" });

            object closedValue;
            bool closed = true;
            if (TryGetCaseInsensitiveValue(raw, "closed", out closedValue) && closedValue != null)
            {
                bool parsedClosed;
                if (!TryToBoolValue(closedValue, out parsedClosed))
                {
                    issues.Add(OpIssue(i, "closed",
                        "operations[" + i + "].closed must be a boolean (true = closed polygon, false = open polyline)."));
                }
                else
                {
                    closed = parsedClosed;
                }
            }

            parsed.Closed = closed;
            parsed.Points = RequiredPoints(parsed, raw, issues, minimumCount: closed ? 3 : 2);
            if (parsed.Points != null)
            {
                parsed.Properties["points"] = PidGeometryAndTrendWire.PointsToObjects(parsed.Points);
                parsed.Properties["closed"] = closed;
            }

            ParseRefField(parsed, raw, issues);
            ParseInlineProperties(parsed, raw, issues, rejectSymbolSet: false);
        }

        private static void ParsePlaceTrend(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            RejectUnknownKeys(parsed, raw, issues,
                new[] { "kind", "x", "y", "width", "height", "samples", "pixels_per_sample", "fit_width", "pens", "ref", "properties" });
            parsed.X = RequiredCoordinate(parsed, raw, issues, "x");
            parsed.Y = RequiredCoordinate(parsed, raw, issues, "y");
            object widthValue;
            bool widthSupplied = TryGetCaseInsensitiveValue(raw, "width", out widthValue) && widthValue != null;
            parsed.Width = OptionalCoordinate(parsed, raw, issues, "width", 300, allowZero: false);
            parsed.Height = OptionalCoordinate(parsed, raw, issues, "height", 150, allowZero: false);
            ValidateExtent(parsed, raw, issues);

            var trend = new TrendProperties();

            // Ticket #65 (ADR-0023): fit_width defaults to true only when
            // the caller supplied an explicit width AND neither samples nor
            // pixels_per_sample; an explicit fit_width always wins. Legacy
            // defaults (samples = width, pixels = 1) apply otherwise,
            // preserving every pre-#65 explicit-samples/pixels batch.
            bool? fitWidth = null;
            object value;
            if (TryGetCaseInsensitiveValue(raw, "fit_width", out value) && value != null)
            {
                bool parsedFit;
                if (!TryToBoolValue(value, out parsedFit))
                {
                    issues.Add(OpIssue(i, "fit_width",
                        "operations[" + i + "].fit_width must be a boolean (true = auto-size samples/pixels_per_sample to fill the requested width)."));
                }
                else
                {
                    fitWidth = parsedFit;
                }
            }

            int? explicitSamples = null;
            if (TryGetCaseInsensitiveValue(raw, "samples", out value) && value != null)
            {
                int samples;
                string samplesError;
                if (!PidGeometryAndTrendParser.TryParseSamples(value, out samples, out samplesError))
                {
                    issues.Add(OpIssue(i, "samples", "operations[" + i + "] " + samplesError));
                }
                else
                {
                    explicitSamples = samples;
                }
            }

            int? explicitPps = null;
            if (TryGetCaseInsensitiveValue(raw, "pixels_per_sample", out value) && value != null)
            {
                int px;
                string pxError;
                if (!PidGeometryAndTrendParser.TryParsePixelsPerSample(value, out px, out pxError))
                {
                    issues.Add(OpIssue(i, "pixels_per_sample", "operations[" + i + "] " + pxError));
                }
                else
                {
                    explicitPps = px;
                }
            }

            int requestedWidth = parsed.Width ?? 300;
            bool effectiveFit = fitWidth ?? (widthSupplied && !explicitSamples.HasValue && !explicitPps.HasValue);
            parsed.FitWidth = effectiveFit;
            if (effectiveFit)
            {
                int fittedSamples;
                int fittedPps;
                PidGeometryAndTrendParser.ComputeAutoFitTrendSizing(
                    requestedWidth, explicitSamples, explicitPps, out fittedSamples, out fittedPps);
                trend.Samples = fittedSamples;
                trend.PixelsPerSample = fittedPps;
            }
            else
            {
                // ADR-0021 §6 fresh-trend defaults: samples = object width
                // in px, clamped to the validated 1..32767 range; pixels = 1.
                trend.Samples = explicitSamples ?? PidGeometryAndTrendParser.ResolveDefaultSamples(requestedWidth);
                trend.PixelsPerSample = explicitPps ?? 1;
            }

            if (TryGetCaseInsensitiveValue(raw, "pens", out value) && value != null)
            {
                List<TrendPen> pens;
                string pensError;
                if (!PidGeometryAndTrendParser.TryParseTrendPens(value, "pens", out pens, out pensError))
                {
                    issues.Add(OpIssue(i, "pens", "operations[" + i + "] " + pensError));
                }
                else
                {
                    trend.Pens = pens;
                }
            }

            parsed.Trend = trend;
            MirrorCommonProperties(parsed);
            parsed.Properties["fit_width"] = parsed.FitWidth ?? false;
            parsed.Properties["trend"] = PidGeometryAndTrendWire.TrendToDictionary(trend);
            ParseRefField(parsed, raw, issues);
            ParseInlineProperties(parsed, raw, issues, rejectSymbolSet: false);
        }

        private static void ParseImportImage(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "file_path", "x", "y", "ref", "properties" });

            string filePath = RequiredWireString(parsed, raw, issues, "file_path");
            if (filePath != null)
            {
                string pathError;
                if (!PidGeometryAndTrendParser.ValidateImportImagePath(filePath, out pathError))
                {
                    issues.Add(OpIssue(i, "file_path", "operations[" + i + "] " + pathError));
                }
                else
                {
                    parsed.FilePath = filePath;
                    parsed.Properties["file_path"] = filePath;
                }
            }

            parsed.X = OptionalInt16Coordinate(parsed, raw, issues, "x");
            parsed.Y = OptionalInt16Coordinate(parsed, raw, issues, "y");
            if (parsed.X.HasValue) parsed.Properties["x"] = parsed.X.Value;
            if (parsed.Y.HasValue) parsed.Properties["y"] = parsed.Y.Value;

            ParseRefField(parsed, raw, issues);
            ParseInlineProperties(parsed, raw, issues, rejectSymbolSet: false);
        }

        private static List<PidPoint> RequiredPoints(
            ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, int minimumCount)
        {
            int i = parsed.Index;
            object value;
            if (!TryGetCaseInsensitiveValue(raw, "points", out value) || value == null)
            {
                issues.Add(OpIssue(i, "points",
                    "operations[" + i + "] requires a 'points' array of {x, y} vertices (at least " + minimumCount + ")."));
                return null;
            }

            List<PidPoint> points;
            string error;
            if (!PidGeometryAndTrendParser.TryParsePoints(value, "points", minimumCount, out points, out error))
            {
                issues.Add(OpIssue(i, "points", "operations[" + i + "] " + error));
                return null;
            }

            return points;
        }

        private static int? OptionalInt16Coordinate(
            ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, string field)
        {
            object value;
            if (!TryGetCaseInsensitiveValue(raw, field, out value) || value == null)
            {
                return null;
            }

            int parsedInt;
            if (!TopologyToolArguments.TryToInt(value, out parsedInt)
                || parsedInt < short.MinValue || parsedInt > short.MaxValue)
            {
                issues.Add(OpIssue(parsed.Index, field,
                    "operations[" + parsed.Index + "]." + field + " must be an integer between -32768 and 32767 (Int16)."));
                return null;
            }

            return parsedInt;
        }

        private static void ParseSetProperties(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "an", "properties" });
            ParseSingleTargetAn(parsed, raw, issues);

            object propsValue;
            if (!TryGetCaseInsensitiveValue(raw, "properties", out propsValue) || propsValue == null)
            {
                issues.Add(OpIssue(i, "properties", "operations[" + i + "] requires a non-empty 'properties' object."));
                return;
            }

            Dictionary<string, object> props = TopologyToolArguments.AsDictionary(propsValue);
            if (props == null || props.Count == 0)
            {
                issues.Add(OpIssue(i, "properties", "operations[" + i + "].properties must be a non-empty object."));
                return;
            }

            ParsePropertyEntries(parsed, props, issues, parsed.Properties, parsed.ClearedProperties,
                isInline: false, rejectSymbolSetInline: false);
        }

        /// <summary>
        /// Inline <c>properties</c> on a placement operation (ticket #51):
        /// the exact <c>set_properties</c> parser/allow-list/colour codec/
        /// animation parsers/mutual exclusions, minus duplicate
        /// coordinates (<c>x</c>/<c>y</c> are already the top-level
        /// placement fields) and, for <c>place_symbol_set</c>, minus
        /// <c>symbol_set</c> (already the top-level mode/expressions/
        /// symbols block). Parsed entries land on the inline bags and
        /// mirror into the main Properties/ClearedProperties bags; typed
        /// colour/animation values ride on the shared DTO fields.
        /// </summary>
        private static void ParseInlineProperties(
            ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, bool rejectSymbolSet)
        {
            int i = parsed.Index;
            object propsValue;
            if (!TryGetCaseInsensitiveValue(raw, "properties", out propsValue)) return;

            parsed.HasInlineProperties = true;
            Dictionary<string, object> props = propsValue != null
                ? TopologyToolArguments.AsDictionary(propsValue)
                : null;
            if (props == null || props.Count == 0)
            {
                issues.Add(OpIssue(i, "properties",
                    "operations[" + i + "].properties must be a non-empty object using the set_properties allow-list."));
                return;
            }

            ParsePropertyEntries(parsed, props, issues, parsed.InlineProperties, parsed.InlineClearedProperties,
                isInline: true, rejectSymbolSetInline: rejectSymbolSet);

            foreach (KeyValuePair<string, object> pair in parsed.InlineProperties)
            {
                parsed.Properties[pair.Key] = pair.Value;
            }

            foreach (string cleared in parsed.InlineClearedProperties)
            {
                parsed.ClearedProperties.Add(cleared);
            }
        }

        private static void ParsePropertyEntries(
            ParsedOperation parsed, Dictionary<string, object> props, List<object> issues,
            Dictionary<string, object> targetProperties, HashSet<string> targetCleared,
            bool isInline, bool rejectSymbolSetInline)
        {
            int i = parsed.Index;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, object> pair in props)
            {
                string supplied = (pair.Key ?? string.Empty).Trim();

                // Ticket #53 (ADR-0021 §6): the live Trend Object block.
                // Not an animation category — gated to Trend-class objects
                // by GraphicsAnimationCompatibility at apply time. Explicit
                // null clears the pens; on place_trend the trend block is
                // already the top-level placement fields, so inline
                // 'trend' is rejected (mirrors the symbol_set precedent).
                if (string.Equals(supplied, GraphicsAnimationCompatibility.CategoryTrend, StringComparison.OrdinalIgnoreCase))
                {
                    if (!seen.Add(GraphicsAnimationCompatibility.CategoryTrend))
                    {
                        issues.Add(OpIssue(i, "properties.trend",
                            "operations[" + i + "].properties supplies 'trend' more than once (case-insensitively)."));
                        continue;
                    }

                    if (isInline && string.Equals(parsed.Kind, "place_trend", StringComparison.Ordinal))
                    {
                        issues.Add(OpIssue(i, "properties.trend",
                            "operations[" + i + "].properties must not contain 'trend' on a place_trend operation; "
                            + "the Trend configuration is already supplied by the top-level samples/pixels_per_sample/pens fields."));
                        continue;
                    }

                    if (pair.Value == null)
                    {
                        targetCleared.Add(GraphicsAnimationCompatibility.CategoryTrend);
                        continue;
                    }

                    TrendProperties trendDto;
                    string trendError;
                    if (!PidGeometryAndTrendParser.TryParseTrendBlock(pair.Value, out trendDto, out trendError))
                    {
                        issues.Add(OpIssue(i, "properties.trend",
                            "operations[" + i + "].properties['trend'] " + trendError));
                        continue;
                    }

                    parsed.Trend = trendDto;
                    targetProperties[GraphicsAnimationCompatibility.CategoryTrend] =
                        PidGeometryAndTrendWire.TrendToDictionary(trendDto);
                    continue;
                }

                // Tickets #44–#47: all 10 structured V3.1 animation keys
                // track explicit-null clearing (ClearedProperties) and
                // parse non-null payloads offline into typed DTOs.
                // Omitting a key preserves existing bindings.
                if (GraphicsAnimationCompatibility.IsAnimationCategory(supplied))
                {
                    string animationKey = GraphicsAnimationCompatibility.NormalizeCategory(supplied);
                    if (!seen.Add(animationKey))
                    {
                        issues.Add(OpIssue(i, "properties." + animationKey,
                            "operations[" + i + "].properties supplies '" + animationKey + "' more than once (case-insensitively)."));
                        continue;
                    }

                    if (isInline && rejectSymbolSetInline
                        && string.Equals(animationKey, GraphicsAnimationCompatibility.CategorySymbolSet, StringComparison.Ordinal))
                    {
                        issues.Add(OpIssue(i, "properties.symbol_set",
                            "operations[" + i + "].properties must not contain 'symbol_set' on a place_symbol_set operation; the Symbol Set binding is already supplied by the top-level mode/expressions/symbols fields."));
                        continue;
                    }

                    if (pair.Value == null)
                    {
                        targetCleared.Add(animationKey);
                        continue;
                    }

                    if (string.Equals(animationKey, GraphicsAnimationCompatibility.CategorySymbolSet, StringComparison.Ordinal))
                    {
                        var symbolIssues = new List<SymbolSetValidationIssue>();
                        SymbolSetBinding binding;
                        if (SymbolSetAnimation.TryParseBlock(pair.Value, "properties.symbol_set", out binding, symbolIssues))
                        {
                            parsed.SymbolSet = binding;
                            targetProperties[animationKey] = binding.ToDictionary();
                        }
                        else
                        {
                            foreach (SymbolSetValidationIssue issue in symbolIssues)
                            {
                                issues.Add(OpIssue(i, "properties.symbol_set." + issue.Field, issue.Message));
                            }
                        }

                        continue;
                    }

                    if (IsTransformTouchAccessCategory(animationKey))
                    {
                        string parseError;
                        if (!TryParseTransformTouchAccess(parsed, animationKey, pair.Value, targetProperties, out parseError))
                        {
                            issues.Add(OpIssue(i, "properties." + animationKey,
                                "operations[" + i + "].properties['" + animationKey + "'] " + parseError));
                        }

                        continue;
                    }

                    if (!TryParseAnimationProperty(parsed, issues, animationKey, pair.Value, targetProperties))
                    {
                        continue;
                    }
                    continue;
                }

                // Ticket #52 visual blocks (ADR-0021 §§2–5): button,
                // gradient, effect_3d and alarm_indicator_style parse
                // offline into typed DTOs exactly like the V3.1 animation
                // blocks. Explicit null clears gradient/effect_3d only
                // (spike-locked resets); button/alarm blocks reject null.
                string visualBlock = NormalizeVisualBlockKey(supplied);
                if (visualBlock != null)
                {
                    if (!seen.Add(visualBlock))
                    {
                        issues.Add(OpIssue(i, "properties." + visualBlock,
                            "operations[" + i + "].properties supplies '" + visualBlock + "' more than once (case-insensitively)."));
                        continue;
                    }

                    if (pair.Value == null)
                    {
                        if (string.Equals(visualBlock, "gradient", StringComparison.Ordinal)
                            || string.Equals(visualBlock, "effect_3d", StringComparison.Ordinal))
                        {
                            targetCleared.Add(visualBlock);
                            continue;
                        }

                        issues.Add(OpIssue(i, "properties." + visualBlock,
                            "operations[" + i + "].properties['" + visualBlock + "'] must not be null."));
                        continue;
                    }

                    string visualError;
                    if (string.Equals(visualBlock, "gradient", StringComparison.Ordinal))
                    {
                        GradientStyleSpec gradient;
                        if (!VisualDesignStyling.TryParseGradient(pair.Value, out gradient, out visualError))
                        {
                            issues.Add(OpIssue(i, "properties.gradient",
                                "operations[" + i + "].properties['gradient'] " + visualError));
                        }
                        else
                        {
                            parsed.Gradient = gradient;
                            targetProperties["gradient"] = gradient.ToDictionary();
                        }
                    }
                    else if (string.Equals(visualBlock, "effect_3d", StringComparison.Ordinal))
                    {
                        Effect3dSpec effect;
                        if (!VisualDesignStyling.TryParseEffect3d(pair.Value, out effect, out visualError))
                        {
                            issues.Add(OpIssue(i, "properties.effect_3d",
                                "operations[" + i + "].properties['effect_3d'] " + visualError));
                        }
                        else
                        {
                            parsed.Effect3d = effect;
                            targetProperties["effect_3d"] = effect.ToDictionary();
                        }
                    }
                    else if (string.Equals(visualBlock, "button", StringComparison.Ordinal))
                    {
                        ButtonStyleSpec button;
                        if (!VisualDesignStyling.TryParseButton(pair.Value, out button, out visualError))
                        {
                            issues.Add(OpIssue(i, "properties.button",
                                "operations[" + i + "].properties['button'] " + visualError));
                        }
                        else
                        {
                            parsed.Button = button;
                            targetProperties["button"] = button.ToDictionary();
                        }
                    }
                    else
                    {
                        AlarmIndicatorStyleSpec alarmStyle;
                        if (!VisualDesignStyling.TryParseAlarmIndicatorStyle(pair.Value, out alarmStyle, out visualError))
                        {
                            issues.Add(OpIssue(i, "properties.alarm_indicator_style",
                                "operations[" + i + "].properties['alarm_indicator_style'] " + visualError));
                        }
                        else
                        {
                            parsed.AlarmIndicatorStyle = alarmStyle;
                            targetProperties["alarm_indicator_style"] = alarmStyle.ToDictionary();
                        }
                    }

                    continue;
                }

                string canonical;
                if (!PropertyKinds.TryGetValue(supplied, out canonical))
                {
                    issues.Add(OpIssue(i, "properties." + supplied,
                        "Unknown set_properties property '" + pair.Key + "'; allowed properties are: "
                        + string.Join(", ", PropertyKinds.Keys) + "."));
                    continue;
                }

                // Canonical wire names are the allow-list keys (lowercase).
                canonical = supplied.ToLowerInvariant();
                if (!seen.Add(canonical))
                {
                    issues.Add(OpIssue(i, "properties." + canonical,
                        "operations[" + i + "].properties supplies '" + canonical + "' more than once (case-insensitively)."));
                    continue;
                }

                if (isInline
                    && (string.Equals(canonical, "x", StringComparison.Ordinal)
                        || string.Equals(canonical, "y", StringComparison.Ordinal)))
                {
                    issues.Add(OpIssue(i, "properties." + canonical,
                        "operations[" + i + "].properties must not contain '" + canonical
                        + "' inside inline placement properties: coordinates are already supplied as the top-level placement fields to avoid ambiguity."));
                    continue;
                }

                if (!ValidatePropertyValue(parsed, issues, canonical, pair.Value))
                {
                    continue;
                }

                if (string.Equals(PropertyKinds[canonical], "color", StringComparison.Ordinal))
                {
                    // Normalized wire mirror: palette stays the legacy
                    // integer; TrueColor becomes "#RRGGBB" (or the
                    // {color, flash_color} object when flashing). The
                    // typed GraphicsColorValue rides on the DTO as well.
                    targetProperties[canonical] = ColorWireValue(ColorValueFor(parsed, canonical));
                }
                else
                {
                    targetProperties[canonical] = VisualWireValue(parsed, canonical, pair.Value);
                }
            }

            // Ticket #47 mutual exclusion (ADR-0020): legacy touch_cicode
            // is shorthand for touch.down, so supplying both in one
            // set_properties operation (touch:null counts as supplied)
            // fails fast with zero Builder calls.
            if (seen.Contains("touch") && seen.Contains("touch_cicode"))
            {
                issues.Add(OpIssue(i, "properties.touch",
                    "operations[" + i + "].properties supplies both 'touch_cicode' and 'touch'; they are mutually exclusive — pass only one (legacy 'touch_cicode' remains supported as touch.down)."));
            }

            // Ticket #52: borderless is shorthand for rectangle_style, so
            // supplying both in one operation is ambiguous and fails fast.
            if (seen.Contains("borderless") && seen.Contains("rectangle_style"))
            {
                issues.Add(OpIssue(i, "properties.borderless",
                    "operations[" + i + "].properties supplies both 'borderless' and 'rectangle_style'; they are mutually exclusive — 'borderless: true' is shorthand for rectangle_style 'none' and 'borderless: false' for 'border'."));
            }

            if (parsed.DisplayStates != null && targetProperties.ContainsKey("display_value"))
            {
                issues.Add(OpIssue(i, "properties.display_states",
                    "operations[" + i + "].properties supplies both 'display_value' and 'display_states'; pass only one display binding per operation."));
            }

            if (targetProperties.ContainsKey("display_value_type") && !targetProperties.ContainsKey("display_value"))
            {
                issues.Add(OpIssue(i, "properties.display_value_type",
                    "operations[" + i + "].properties.display_value_type requires 'display_value' in the same operation."));
            }
        }

        private static bool ValidatePropertyValue(ParsedOperation parsed, List<object> issues, string canonical, object value)
        {
            int i = parsed.Index;
            string kind = PropertyKinds[canonical];
            if (value == null)
            {
                issues.Add(OpIssue(i, "properties." + canonical,
                    "operations[" + i + "].properties['" + canonical + "'] must not be null."));
                return false;
            }

            int parsedInt;
            switch (kind)
            {
                case "int":
                    if (!TopologyToolArguments.TryToInt(value, out parsedInt) || parsedInt < 0 || parsedInt > MaxCoordinate)
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] must be an integer between 0 and " + MaxCoordinate + "."));
                        return false;
                    }

                    return true;

                case "color":
                    GraphicsColorValue parsedColor;
                    string colorError;
                    if (!GraphicsColorCodec.TryParse(value, out parsedColor, out colorError))
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] " + colorError));
                        return false;
                    }

                    AssignColorValue(parsed, canonical, parsedColor);
                    return true;

                case "string":
                    if (!(value is string))
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] must be a string."));
                        return false;
                    }

                    return true;

                case "expression":
                    if (!(value is string) || string.IsNullOrWhiteSpace((string)value))
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] must be a non-empty expression string."));
                        return false;
                    }

                    return true;

                case "display_type":
                    string text = value as string;
                    if (text == null || !DisplayValueTypes.Contains(text.Trim()))
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] must be one of: on_off, multistate, array, numeric, string."));
                        return false;
                    }

                    return true;

                case "bool":
                    bool ignored;
                    if (!TryToBoolValue(value, out ignored))
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] must be a boolean."));
                        return false;
                    }

                    if (string.Equals(canonical, "filled", StringComparison.Ordinal))
                    {
                        parsed.Filled = ignored;
                    }
                    else if (string.Equals(canonical, "borderless", StringComparison.Ordinal))
                    {
                        parsed.Borderless = ignored;
                        // Shorthand derivation (ADR-0021 §2): SquareV3-only
                        // rectangle style none/border. Class gating happens
                        // in the bridge on the live object class.
                        parsed.RectangleStyleCode = ignored ? 0 : 1;
                    }

                    return true;

                // Ticket #52 visual scalars (ADR-0021 §§1–3): every range
                // below is spike-locked and validated offline so invalid
                // values never reach Graphics Builder.
                case "font":
                    {
                        string fontText = value as string;
                        if (fontText == null || string.IsNullOrWhiteSpace(fontText))
                        {
                            issues.Add(OpIssue(i, "properties." + canonical,
                                "operations[" + i + "].properties['font'] must be a non-empty string."));
                            return false;
                        }

                        parsed.Font = fontText.Trim();
                        return true;
                    }

                case "font_size":
                    if (!TopologyToolArguments.TryToInt(value, out parsedInt) || parsedInt < 1 || parsedInt > 255)
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['font_size'] must be an integer between 1 and 255 (values above 255 truncate to 255 on save, ADR-0021 §1)."));
                        return false;
                    }

                    parsed.FontSize = parsedInt;
                    return true;

                case "text_style":
                    {
                        int styleCode;
                        string styleError;
                        if (!VisualDesignStyling.TryParseTextStyle(value, out styleCode, out styleError))
                        {
                            issues.Add(OpIssue(i, "properties." + canonical,
                                "operations[" + i + "].properties['text_style'] " + styleError));
                            return false;
                        }

                        parsed.TextStyle = styleCode;
                        return true;
                    }

                case "text_align":
                    {
                        int alignCode;
                        string alignError;
                        if (!VisualDesignStyling.TryParseTextAlign(value, out alignCode, out alignError))
                        {
                            issues.Add(OpIssue(i, "properties." + canonical,
                                "operations[" + i + "].properties['text_align'] " + alignError));
                            return false;
                        }

                        parsed.TextAlignCode = alignCode;
                        return true;
                    }

                case "display_format":
                    {
                        string formatText = value as string;
                        if (formatText == null)
                        {
                            issues.Add(OpIssue(i, "properties." + canonical,
                                "operations[" + i + "].properties['display_format'] must be a string."));
                            return false;
                        }

                        parsed.DisplayFormat = formatText;
                        return true;
                    }

                case "line_width":
                    if (!TopologyToolArguments.TryToInt(value, out parsedInt) || parsedInt < 1 || parsedInt > 32)
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['line_width'] must be an integer between 1 and 32 (0 fails live; there is no width-0 borderless path, ADR-0021 §2)."));
                        return false;
                    }

                    parsed.LineWidth = parsedInt;
                    return true;

                case "line_style":
                    {
                        int code;
                        string enumError;
                        if (!VisualDesignStyling.TryParseLineStyle(value, out code, out enumError))
                        {
                            issues.Add(OpIssue(i, "properties." + canonical,
                                "operations[" + i + "].properties['line_style'] " + enumError));
                            return false;
                        }

                        parsed.LineStyleCode = code;
                        return true;
                    }

                case "rectangle_style":
                    {
                        int code;
                        string enumError;
                        if (!VisualDesignStyling.TryParseRectangleStyle(value, out code, out enumError))
                        {
                            issues.Add(OpIssue(i, "properties." + canonical,
                                "operations[" + i + "].properties['rectangle_style'] " + enumError));
                            return false;
                        }

                        parsed.RectangleStyleCode = code;
                        return true;
                    }

                case "ellipse_style":
                    {
                        int code;
                        string enumError;
                        if (!VisualDesignStyling.TryParseEllipseStyle(value, out code, out enumError))
                        {
                            issues.Add(OpIssue(i, "properties." + canonical,
                                "operations[" + i + "].properties['ellipse_style'] " + enumError));
                            return false;
                        }

                        parsed.EllipseStyleCode = code;
                        return true;
                    }

                case "corner_radius":
                    if (!TopologyToolArguments.TryToInt(value, out parsedInt) || parsedInt < 0 || parsedInt > 32)
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['corner_radius'] must be an integer between 0 and 32 (SquareV3 only, ADR-0021 §2)."));
                        return false;
                    }

                    parsed.CornerRadius = parsedInt;
                    return true;

                case "angle":
                    if (!TopologyToolArguments.TryToInt(value, out parsedInt) || parsedInt < 0 || parsedInt > 360)
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] must be an integer between 0 and 360 (negative angles are stored verbatim by COM and must be rejected offline, ADR-0021 §3)."));
                        return false;
                    }

                    if (string.Equals(canonical, "start_angle", StringComparison.Ordinal))
                    {
                        parsed.StartAngle = parsedInt;
                    }
                    else
                    {
                        parsed.EndAngle = parsedInt;
                    }

                    return true;

                case "scale":
                    double scaleValue;
                    string scaleError;
                    if (!AffineTransformMath.TryParseScaleValue(value, out scaleValue, out scaleError))
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] " + scaleError));
                        return false;
                    }

                    AssignAffineScaleValue(parsed, canonical, scaleValue);
                    return true;

                case "rotate_deg":
                    double rotateValue;
                    string rotateError;
                    if (!AffineTransformMath.TryParseRotateValue(value, out rotateValue, out rotateError))
                    {
                        issues.Add(OpIssue(i, "properties." + canonical,
                            "operations[" + i + "].properties['" + canonical + "'] " + rotateError));
                        return false;
                    }

                    AssignAffineScaleValue(parsed, canonical, rotateValue);
                    return true;
            }

            return false;
        }

        private static bool IsTransformTouchAccessCategory(string animationKey)
        {
            return string.Equals(animationKey, GraphicsAnimationCompatibility.CategoryMovement, StringComparison.Ordinal)
                || string.Equals(animationKey, GraphicsAnimationCompatibility.CategoryScaling, StringComparison.Ordinal)
                || string.Equals(animationKey, GraphicsAnimationCompatibility.CategoryRotation, StringComparison.Ordinal)
                || string.Equals(animationKey, GraphicsAnimationCompatibility.CategorySlider, StringComparison.Ordinal)
                || string.Equals(animationKey, GraphicsAnimationCompatibility.CategoryTouch, StringComparison.Ordinal)
                || string.Equals(animationKey, GraphicsAnimationCompatibility.CategoryAccess, StringComparison.Ordinal);
        }

        /// <summary>
        /// Parse one #47 animation block into its typed DTO field plus a
        /// normalized wire mirror in the Properties bag (ticket #47).
        /// Returns false with a validation message on any parse failure.
        /// </summary>
        private static bool TryParseTransformTouchAccess(
            ParsedOperation parsed, string animationKey, object value,
            Dictionary<string, object> targetProperties, out string error)
        {
            error = null;
            switch (animationKey)
            {
                case GraphicsAnimationCompatibility.CategoryMovement:
                    MovementAnimationSpec movement;
                    if (!TransformTouchAccessParser.TryParseMovement(value, out movement, out error)) return false;
                    parsed.Movement = movement;
                    targetProperties["movement"] = TransformTouchAccessParser.MovementToWire(movement);
                    return true;

                case GraphicsAnimationCompatibility.CategoryScaling:
                    ScalingAnimationSpec scaling;
                    if (!TransformTouchAccessParser.TryParseScaling(value, out scaling, out error)) return false;
                    parsed.Scaling = scaling;
                    targetProperties["scaling"] = TransformTouchAccessParser.ScalingToWire(scaling);
                    return true;

                case GraphicsAnimationCompatibility.CategoryRotation:
                    TransformationAxisSpec rotation;
                    if (!TransformTouchAccessParser.TryParseRotation(value, out rotation, out error)) return false;
                    parsed.Rotation = rotation;
                    targetProperties["rotation"] = TransformTouchAccessParser.RotationToWire(rotation);
                    return true;

                case GraphicsAnimationCompatibility.CategorySlider:
                    SliderAnimationSpec slider;
                    if (!TransformTouchAccessParser.TryParseSlider(value, out slider, out error)) return false;
                    parsed.Slider = slider;
                    targetProperties["slider"] = TransformTouchAccessParser.SliderToWire(slider);
                    return true;

                case GraphicsAnimationCompatibility.CategoryTouch:
                    MultiTouchSpec touch;
                    if (!TransformTouchAccessParser.TryParseTouch(value, out touch, out error)) return false;
                    parsed.Touch = touch;
                    targetProperties["touch"] = TransformTouchAccessParser.TouchToWire(touch);
                    return true;

                case GraphicsAnimationCompatibility.CategoryAccess:
                    AccessSpec access;
                    if (!TransformTouchAccessParser.TryParseAccess(value, out access, out error)) return false;
                    parsed.Access = access;
                    targetProperties["access"] = TransformTouchAccessParser.AccessToWire(access);
                    return true;

                default:
                    error = "animation authoring is not yet supported in this build.";
                    return false;
            }
        }

        /// <summary>
        /// Parse one structured #46 animation block offline into its
        /// typed DTO (ticket #46, ADR-0020 §1/§3).
        /// </summary>
        private static bool TryParseAnimationProperty(
            ParsedOperation parsed, List<object> issues, string animationKey, object value,
            Dictionary<string, object> targetProperties)
        {
            int i = parsed.Index;
            string error;
            if (string.Equals(animationKey, GraphicsAnimationCompatibility.CategoryFillColorAnimation, StringComparison.Ordinal))
            {
                FillColorAnimationProperties dto;
                if (!FillAndDisplayAnimationParser.TryParseFillColorAnimation(value, out dto, out error))
                {
                    issues.Add(OpIssue(i, "properties." + animationKey,
                        "operations[" + i + "].properties['" + animationKey + "'] " + error));
                    return false;
                }

                parsed.FillColorAnimation = dto;
                targetProperties[animationKey] = dto;
                return true;
            }

            if (string.Equals(animationKey, GraphicsAnimationCompatibility.CategoryFillLevel, StringComparison.Ordinal))
            {
                FillLevelProperties dto;
                if (!FillAndDisplayAnimationParser.TryParseFillLevel(value, out dto, out error))
                {
                    issues.Add(OpIssue(i, "properties." + animationKey,
                        "operations[" + i + "].properties['" + animationKey + "'] " + error));
                    return false;
                }

                parsed.FillLevel = dto;
                targetProperties[animationKey] = dto;
                return true;
            }

            if (string.Equals(animationKey, GraphicsAnimationCompatibility.CategoryDisplayStates, StringComparison.Ordinal))
            {
                DisplayStatesProperties dto;
                if (!FillAndDisplayAnimationParser.TryParseDisplayStates(value, out dto, out error))
                {
                    issues.Add(OpIssue(i, "properties." + animationKey,
                        "operations[" + i + "].properties['" + animationKey + "'] " + error));
                    return false;
                }

                parsed.DisplayStates = dto;
                targetProperties[animationKey] = dto;
                return true;
            }

            issues.Add(OpIssue(i, "properties." + animationKey,
                "operations[" + i + "].properties['" + animationKey + "'] animation authoring is not yet supported in this build; "
                + "pass explicit null to clear the animation or omit the key to preserve the existing binding."));
            return false;
        }

        /// <summary>Record one validated affine value on the shared typed spec (ticket #54, ADR-0021 §8).</summary>
        private static void AssignAffineScaleValue(ParsedOperation parsed, string canonical, double value)
        {
            if (parsed.AffineScale == null) parsed.AffineScale = new AffineScaleProperties();
            if (string.Equals(canonical, "scale_x", StringComparison.OrdinalIgnoreCase))
            {
                parsed.AffineScale.ScaleX = value;
            }
            else if (string.Equals(canonical, "scale_y", StringComparison.OrdinalIgnoreCase))
            {
                parsed.AffineScale.ScaleY = value;
            }
            else if (string.Equals(canonical, "rotate_deg", StringComparison.OrdinalIgnoreCase))
            {
                parsed.AffineScale.RotateDeg = value;
            }
        }

        private static void AssignColorValue(ParsedOperation parsed, string canonical, GraphicsColorValue color)
        {
            if (string.Equals(canonical, "fill_color", StringComparison.OrdinalIgnoreCase))
            {
                parsed.FillColorValue = color;
            }
            else if (string.Equals(canonical, "line_color", StringComparison.OrdinalIgnoreCase))
            {
                parsed.LineColorValue = color;
            }
            else if (string.Equals(canonical, "text_color", StringComparison.OrdinalIgnoreCase))
            {
                parsed.TextColorValue = color;
            }
        }

        private static GraphicsColorValue ColorValueFor(ParsedOperation parsed, string canonical)
        {
            if (string.Equals(canonical, "fill_color", StringComparison.OrdinalIgnoreCase)) return parsed.FillColorValue;
            if (string.Equals(canonical, "line_color", StringComparison.OrdinalIgnoreCase)) return parsed.LineColorValue;
            if (string.Equals(canonical, "text_color", StringComparison.OrdinalIgnoreCase)) return parsed.TextColorValue;
            return null;
        }

        /// <summary>
        /// Normalized wire mirror stored in the Properties bag for a
        /// colour: legacy palette integer (unchanged V1–V3 shape),
        /// "#RRGGBB" string for non-flashing TrueColor, or a
        /// { color, flash_color } object for flashing TrueColor.
        /// </summary>
        /// <summary>Canonical ticket #52 visual block key, or null when the key is not one.</summary>
        private static string NormalizeVisualBlockKey(string supplied)
        {
            string normalized = (supplied ?? string.Empty).Trim().ToLowerInvariant().Replace("-", "_");
            switch (normalized)
            {
                case "button":
                case "gradient":
                case "effect_3d":
                case "alarm_indicator_style":
                    return normalized;
                default:
                    return null;
            }
        }

        /// <summary>
        /// Normalized wire mirror for ticket #52 scalars: enum names and
        /// the text-style bitmask are stored in their canonical wire
        /// forms; every other scalar keeps its caller-supplied value.
        /// </summary>
        private static object VisualWireValue(ParsedOperation parsed, string canonical, object rawValue)
        {
            switch (canonical)
            {
                case "font":
                    return parsed.Font;
                case "font_size":
                    return parsed.FontSize;
                case "text_style":
                    return parsed.TextStyle;
                case "text_align":
                    return VisualDesignStyling.TextAlignName(parsed.TextAlignCode ?? -1);
                case "display_format":
                    return parsed.DisplayFormat;
                case "line_width":
                    return parsed.LineWidth;
                case "line_style":
                    return VisualDesignStyling.LineStyleName(parsed.LineStyleCode ?? -1);
                case "rectangle_style":
                    return VisualDesignStyling.RectangleStyleName(parsed.RectangleStyleCode ?? -1);
                case "borderless":
                    return parsed.Borderless;
                case "filled":
                    return parsed.Filled;
                case "corner_radius":
                    return parsed.CornerRadius;
                case "ellipse_style":
                    return VisualDesignStyling.EllipseStyleName(parsed.EllipseStyleCode ?? -1);
                case "start_angle":
                    return parsed.StartAngle;
                case "end_angle":
                    return parsed.EndAngle;
                default:
                    return rawValue;
            }
        }

        private static object ColorWireValue(GraphicsColorValue color)
        {
            if (color == null) return null;
            if (color.IsPalette) return color.PaletteIndex.Value;
            if (!color.IsFlashing) return color.Hex;
            return new Dictionary<string, object>
            {
                { "color", color.Hex },
                { "flash_color", color.FlashHex }
            };
        }

        private static void ParseDeleteObjects(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "ans" });
            object ansValue;
            if (!TryGetCaseInsensitiveValue(raw, "ans", out ansValue) || ansValue == null)
            {
                issues.Add(OpIssue(i, "ans",
                    "operations[" + i + "] requires a non-empty 'ans' array of AN handles (delete_objects shape: {ans:[...]})."));
                return;
            }

            if (ansValue is string || ansValue is IDictionary)
            {
                issues.Add(OpIssue(i, "ans", "operations[" + i + "].ans must be an array of integers."));
                return;
            }

            IEnumerable enumerable = ansValue as IEnumerable;
            if (enumerable == null)
            {
                issues.Add(OpIssue(i, "ans", "operations[" + i + "].ans must be an array of integers."));
                return;
            }

            var seen = new HashSet<int>();
            var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int position = 0;
            foreach (object item in enumerable)
            {
                string text = item as string;
                string trimmed = text != null ? text.Trim() : null;
                if (trimmed != null && trimmed.StartsWith("$", StringComparison.Ordinal))
                {
                    string refName = trimmed.Substring(1);
                    if (!IsValidRefName(refName))
                    {
                        issues.Add(OpIssue(i, "ans",
                            "operations[" + i + "].ans[" + position + "] '" + text + "' is a malformed $ref target; expected '$' followed by a ref name matching ^[A-Za-z_][A-Za-z0-9_-]{0,63}$."));
                    }
                    else if (!seenRefs.Add(refName))
                    {
                        issues.Add(OpIssue(i, "ans",
                            "operations[" + i + "].ans contains $ref '" + refName + "' more than once."));
                    }
                    else
                    {
                        parsed.TargetRefs.Add(refName);
                    }

                    position++;
                    continue;
                }

                int an;
                if (!TopologyToolArguments.TryToInt(item, out an) || an < 1 || an > MaxAnimationNumber)
                {
                    issues.Add(OpIssue(i, "ans",
                        "operations[" + i + "].ans[" + position + "] must be an AN integer between 1 and " + MaxAnimationNumber + "."));
                }
                else if (!seen.Add(an))
                {
                    issues.Add(OpIssue(i, "ans",
                        "operations[" + i + "].ans contains AN " + an + " more than once."));
                }
                else
                {
                    parsed.AnimationNumbers.Add(an);
                    parsed.TargetRefs.Add(an);
                }

                position++;
            }

            if (parsed.TargetRefs.Count == 0 && issues.Count == 0)
            {
                issues.Add(OpIssue(i, "ans", "operations[" + i + "].ans must be a non-empty array."));
            }

            parsed.Properties["ans"] = parsed.TargetRefs
                .Select(entry => entry is string ? (object)("$" + entry) : entry)
                .ToList();
        }

        /// <summary>
        /// Shared <c>ans</c> array parser for <c>arrange_objects</c> /
        /// <c>group_objects</c> (ticket #54): numeric ANs and <c>$ref</c>
        /// strings in caller order, distinct entries, with the same
        /// malformed-$ref and duplicate messages as <c>delete_objects</c>.
        /// </summary>
        private static void ParseAnsArrayField(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, int minimumCount)
        {
            int i = parsed.Index;
            object ansValue;
            if (!TryGetCaseInsensitiveValue(raw, "ans", out ansValue) || ansValue == null)
            {
                issues.Add(OpIssue(i, "ans",
                    "operations[" + i + "] requires an 'ans' array of AN handles" + (minimumCount > 1 ? " with at least " + minimumCount + " distinct entries." : ".")));
                return;
            }

            if (ansValue is string || ansValue is IDictionary)
            {
                issues.Add(OpIssue(i, "ans", "operations[" + i + "].ans must be an array of integers."));
                return;
            }

            IEnumerable enumerable = ansValue as IEnumerable;
            if (enumerable == null)
            {
                issues.Add(OpIssue(i, "ans", "operations[" + i + "].ans must be an array of integers."));
                return;
            }

            int issuesBefore = issues.Count;
            var seen = new HashSet<int>();
            var seenRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int position = 0;
            foreach (object item in enumerable)
            {
                string text = item as string;
                string trimmed = text != null ? text.Trim() : null;
                if (trimmed != null && trimmed.StartsWith("$", StringComparison.Ordinal))
                {
                    string refName = trimmed.Substring(1);
                    if (!IsValidRefName(refName))
                    {
                        issues.Add(OpIssue(i, "ans",
                            "operations[" + i + "].ans[" + position + "] '" + text + "' is a malformed $ref target; expected '$' followed by a ref name matching ^[A-Za-z_][A-Za-z0-9_-]{0,63}$."));
                    }
                    else if (!seenRefs.Add(refName))
                    {
                        issues.Add(OpIssue(i, "ans",
                            "operations[" + i + "].ans contains $ref '" + refName + "' more than once."));
                    }
                    else
                    {
                        parsed.TargetRefs.Add(refName);
                    }

                    position++;
                    continue;
                }

                int an;
                if (!TopologyToolArguments.TryToInt(item, out an) || an < 1 || an > MaxAnimationNumber)
                {
                    issues.Add(OpIssue(i, "ans",
                        "operations[" + i + "].ans[" + position + "] must be an AN integer between 1 and " + MaxAnimationNumber + "."));
                }
                else if (!seen.Add(an))
                {
                    issues.Add(OpIssue(i, "ans",
                        "operations[" + i + "].ans contains AN " + an + " more than once."));
                }
                else
                {
                    parsed.AnimationNumbers.Add(an);
                    parsed.TargetRefs.Add(an);
                }

                position++;
            }

            if (parsed.TargetRefs.Count < minimumCount && issues.Count == issuesBefore)
            {
                issues.Add(OpIssue(i, "ans",
                    minimumCount > 1
                        ? "operations[" + i + "].ans requires at least " + minimumCount + " distinct entries."
                        : "operations[" + i + "].ans must be a non-empty array."));
            }
        }

        private static List<object> AnsWireMirror(ParsedOperation parsed)
        {
            return parsed.TargetRefs
                .Select(entry => entry is string ? (object)("$" + entry) : entry)
                .ToList();
        }

        /// <summary><c>arrange_objects</c> (ticket #54, ADR-0021 §7): an XOR ans plus at least one action.</summary>
        private static void ParseArrangeObjects(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "an", "ans", "z_order", "rotate_90", "mirror_horizontal", "mirror_vertical", "lock" });

            object anValue, ansValue;
            bool hasAn = TryGetCaseInsensitiveValue(raw, "an", out anValue) && anValue != null;
            bool hasAns = TryGetCaseInsensitiveValue(raw, "ans", out ansValue) && ansValue != null;
            if (hasAn && hasAns)
            {
                issues.Add(OpIssue(i, "ans",
                    "operations[" + i + "] supplies both 'an' and 'ans'; they are mutually exclusive — pass either a single 'an' or an 'ans' array."));
            }
            else if (!hasAn && !hasAns)
            {
                issues.Add(OpIssue(i, "an",
                    "operations[" + i + "] requires either an 'an' target or a non-empty 'ans' array."));
            }
            else if (hasAn)
            {
                ParseSingleTargetAn(parsed, raw, issues);
            }
            else
            {
                ParseAnsArrayField(parsed, raw, issues, 1);
            }

            var spec = new ArrangeObjectsSpec();
            parsed.Arrange = spec;
            bool anyAction = false;
            object value;
            if (TryGetCaseInsensitiveValue(raw, "z_order", out value))
            {
                anyAction = true;
                string normalized;
                string text = value as string;
                if (text == null || !ArrangeObjectsSpec.TryNormalizeZOrder(text, out normalized))
                {
                    issues.Add(OpIssue(i, "z_order",
                        "operations[" + i + "].z_order must be one of: front, back, forward, backward."));
                }
                else
                {
                    spec.ZOrder = normalized;
                    parsed.Properties["z_order"] = normalized;
                }
            }

            int intValue;
            if (TryGetCaseInsensitiveValue(raw, "rotate_90", out value))
            {
                anyAction = true;
                if (!TopologyToolArguments.TryToInt(value, out intValue) || intValue < 1 || intValue > 3)
                {
                    issues.Add(OpIssue(i, "rotate_90",
                        "operations[" + i + "].rotate_90 must be an integer between 1 and 3 (90° clockwise per step)."));
                }
                else
                {
                    spec.Rotate90 = intValue;
                    parsed.Properties["rotate_90"] = intValue;
                }
            }

            bool boolValue;
            if (TryGetCaseInsensitiveValue(raw, "mirror_horizontal", out value))
            {
                anyAction = true;
                if (!TryToBoolValue(value, out boolValue))
                {
                    issues.Add(OpIssue(i, "mirror_horizontal",
                        "operations[" + i + "].mirror_horizontal must be a boolean."));
                }
                else
                {
                    spec.MirrorHorizontal = boolValue;
                    parsed.Properties["mirror_horizontal"] = boolValue;
                }
            }

            if (TryGetCaseInsensitiveValue(raw, "mirror_vertical", out value))
            {
                anyAction = true;
                if (!TryToBoolValue(value, out boolValue))
                {
                    issues.Add(OpIssue(i, "mirror_vertical",
                        "operations[" + i + "].mirror_vertical must be a boolean."));
                }
                else
                {
                    spec.MirrorVertical = boolValue;
                    parsed.Properties["mirror_vertical"] = boolValue;
                }
            }

            if (TryGetCaseInsensitiveValue(raw, "lock", out value))
            {
                anyAction = true;
                if (!TryToBoolValue(value, out boolValue))
                {
                    issues.Add(OpIssue(i, "lock",
                        "operations[" + i + "].lock must be a boolean."));
                }
                else if (!boolValue)
                {
                    issues.Add(OpIssue(i, "lock",
                        "operations[" + i + "]." + LayoutWarningMessages.LockFalseUnsupported));
                }
                else
                {
                    spec.Lock = true;
                    parsed.Properties["lock"] = true;
                }
            }

            if (!anyAction)
            {
                issues.Add(OpIssue(i, "z_order",
                    "operations[" + i + "] requires at least one action field (z_order, rotate_90, mirror_horizontal, mirror_vertical, lock)."));
            }

            if (hasAn && !hasAns)
            {
                if (parsed.AnimationNumber.HasValue) parsed.Properties["an"] = parsed.AnimationNumber.Value;
                else if (parsed.TargetRef != null) parsed.Properties["an"] = "$" + parsed.TargetRef;
            }
            else if (hasAns && !hasAn)
            {
                parsed.Properties["ans"] = AnsWireMirror(parsed);
            }
        }

        /// <summary><c>group_objects</c> (ticket #54, ADR-0021 §7): 2+ distinct ans, optional ref + inline properties.</summary>
        private static void ParseGroupObjects(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "ans", "ref", "properties" });
            ParseAnsArrayField(parsed, raw, issues, 2);
            ParseRefField(parsed, raw, issues);
            ParseInlineProperties(parsed, raw, issues, rejectSymbolSet: false);
            parsed.Properties["ans"] = AnsWireMirror(parsed);
        }

        /// <summary><c>ungroup_object</c> (ticket #54, ADR-0021 §7): single an target (int or $ref).</summary>
        private static void ParseUngroupObject(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            RejectUnknownKeys(parsed, raw, issues, new[] { "kind", "an" });
            ParseSingleTargetAn(parsed, raw, issues);
            if (parsed.AnimationNumber.HasValue) parsed.Properties["an"] = parsed.AnimationNumber.Value;
            else if (parsed.TargetRef != null) parsed.Properties["an"] = "$" + parsed.TargetRef;
        }

        /// <summary><c>set_page_properties</c> (ticket #54, ADR-0021 §9): merge-safe page fields via the shared parser.</summary>
        private static void ParseSetPageProperties(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            int i = parsed.Index;
            RejectUnknownKeys(parsed, raw, issues, new[]
            {
                "kind", "background_color", "width", "height", "titlebar", "resolution", "title",
                "description", "area", "scan_time", "log_device", "previous_page", "next_page",
                "cluster", "cluster_inherit", "page_events"
            });

            var layoutIssues = new List<LayoutValidationIssue>();
            PagePropertiesSpec spec;
            PagePropertiesParser.TryParse(raw, "operations[" + i + "]", out spec, layoutIssues);
            foreach (LayoutValidationIssue issue in layoutIssues)
            {
                issues.Add(OpIssue(i, issue.Field, issue.Message));
            }

            parsed.PageProperties = spec;
            if (spec == null) return;

            if (spec.HasBackgroundColor) parsed.Properties["background_color"] = ColorWireValue(spec.BackgroundColor);
            if (spec.Width.HasValue) parsed.Properties["width"] = spec.Width.Value;
            if (spec.Height.HasValue) parsed.Properties["height"] = spec.Height.Value;
            if (spec.Titlebar.HasValue) parsed.Properties["titlebar"] = spec.Titlebar.Value;
            if (spec.Resolution.HasValue) parsed.Properties["resolution"] = spec.Resolution.Value;
            if (spec.HasTitle) parsed.Properties["title"] = spec.Title;
            if (spec.HasDescription) parsed.Properties["description"] = spec.Description;
            if (spec.HasArea) parsed.Properties["area"] = spec.Area;
            if (spec.HasScanTime) parsed.Properties["scan_time"] = spec.ScanTime;
            if (spec.HasLogDevice) parsed.Properties["log_device"] = spec.LogDevice;
            if (spec.HasPreviousPage) parsed.Properties["previous_page"] = spec.PreviousPage;
            if (spec.HasNextPage) parsed.Properties["next_page"] = spec.NextPage;
            if (spec.HasCluster) parsed.Properties["cluster"] = spec.Cluster;
            if (spec.ClusterInherit.HasValue) parsed.Properties["cluster_inherit"] = spec.ClusterInherit.Value;
            if (spec.PageEvents != null)
            {
                var events = new Dictionary<string, object>();
                if (spec.PageEvents.HasOnEntry) events["on_entry"] = spec.PageEvents.OnEntry;
                if (spec.PageEvents.HasOnExit) events["on_exit"] = spec.PageEvents.OnExit;
                if (spec.PageEvents.HasWhileShown) events["while_shown"] = spec.PageEvents.WhileShown;
                if (spec.PageEvents.HasOnShown) events["on_shown"] = spec.PageEvents.OnShown;
                if (spec.PageEvents.HasOnActivate) events["on_activate"] = spec.PageEvents.OnActivate;
                if (spec.PageEvents.HasOnDeactivate) events["on_deactivate"] = spec.PageEvents.OnDeactivate;
                parsed.Properties["page_events"] = events;
            }
        }

        // ------------------------------------------------------------------
        // Genie substitution validation (probed schema via inspect)
        // ------------------------------------------------------------------

        private void ValidateGenieSubstitutions(string projectName, List<ParsedOperation> operations, List<object> issues)
        {
            var libraryService = new GraphicsLibraryService(_context);
            foreach (ParsedOperation parsed in operations)
            {
                // Explicit library_project_name (Phase I): validate the
                // source project exists BEFORE any probe/bridge traffic.
                if (parsed.ExplicitLibraryProject
                    && !ValidateExplicitLibraryProject(parsed, projectName, issues))
                {
                    continue;
                }

                if (!string.Equals(parsed.Kind, "place_genie", StringComparison.Ordinal)
                    || parsed.Substitutions.Count == 0)
                {
                    // Still resolve the library source for placement
                    // when the Genie itself is well-formed.
                    if (string.Equals(parsed.Kind, "place_genie", StringComparison.Ordinal)
                        && !string.IsNullOrEmpty(parsed.LibraryName) && !string.IsNullOrEmpty(parsed.ItemName))
                    {
                        ResolveGenieLibrary(parsed, projectName, libraryService, issues, requireSubstitutions: false);
                    }

                    continue;
                }

                ResolveGenieLibrary(parsed, projectName, libraryService, issues, requireSubstitutions: true);
            }
        }

        /// <summary>
        /// Ticket #45 offline Symbol pre-validation: when any operation
        /// carries a Symbol Set binding, load the V3 cached catalog for
        /// the target Project once and check every frame against the
        /// active Include chain. Misses fail with
        /// <c>validation_failed</c> issues carrying closest ranked
        /// suggestions — before the Snapshot Backup and before any
        /// Graphics Builder contact.
        /// </summary>
        private void ValidateSymbolSetsOffline(string projectName, List<ParsedOperation> operations, List<object> issues)
        {
            bool anySymbolSet = operations.Any(o => o.SymbolSet != null);
            if (!anySymbolSet) return;

            GraphicsLibraryCatalog catalog = new GraphicsLibraryService(_context).GetLibraryCatalog(projectName);
            foreach (ParsedOperation parsed in operations)
            {
                if (parsed.SymbolSet == null) continue;
                string prefix = string.Equals(parsed.Kind, "place_symbol_set", StringComparison.Ordinal)
                    ? "operations[" + parsed.Index + "]"
                    : "operations[" + parsed.Index + "].properties.symbol_set";
                var symbolIssues = new List<SymbolSetValidationIssue>();
                SymbolSetAnimation.ValidateAgainstCatalog(
                    parsed.SymbolSet, catalog != null ? catalog.Entries : null, prefix, symbolIssues);
                foreach (SymbolSetValidationIssue issue in symbolIssues)
                {
                    Dictionary<string, object> entry = OpIssue(parsed.Index,
                        string.Equals(parsed.Kind, "place_symbol_set", StringComparison.Ordinal)
                            ? issue.Field
                            : "properties.symbol_set." + issue.Field,
                        issue.Message);
                    if (issue.StateIndex.HasValue) entry["state_index"] = issue.StateIndex.Value;
                    if (issue.LibraryName != null) entry["library_name"] = issue.LibraryName;
                    if (issue.SymbolName != null) entry["symbol_name"] = issue.SymbolName;
                    entry["suggestions"] = SuggestionDictionaries(issue.Suggestions);
                    issues.Add(entry);
                }
            }
        }

        /// <summary>
        /// Ticket #52 offline button-symbol pre-validation: when any
        /// operation carries a button with a library/symbol, load the
        /// cached catalog for the target Project once and check the
        /// pair against the active Include chain. Misses fail with
        /// <c>validation_failed</c> issues carrying ranked suggestions
        /// — before the Snapshot Backup and any Builder contact.
        /// </summary>
        private void ValidateButtonsOffline(string projectName, List<ParsedOperation> operations, List<object> issues)
        {
            bool anyButtonSymbol = operations.Any(o => o.Button != null && o.Button.HasLibraryOrSymbol);
            if (!anyButtonSymbol) return;

            GraphicsLibraryCatalog catalog = new GraphicsLibraryService(_context).GetLibraryCatalog(projectName);
            foreach (ParsedOperation parsed in operations)
            {
                if (parsed.Button == null || !parsed.Button.HasLibraryOrSymbol) continue;
                string prefix = "operations[" + parsed.Index + "].properties.button";
                var buttonIssues = new List<SymbolSetValidationIssue>();
                VisualDesignStyling.ValidateButtonAgainstCatalog(
                    parsed.Button, catalog != null ? catalog.Entries : null, prefix, buttonIssues);
                foreach (SymbolSetValidationIssue issue in buttonIssues)
                {
                    Dictionary<string, object> entry = OpIssue(parsed.Index,
                        "properties.button." + issue.Field,
                        issue.Message);
                    if (issue.LibraryName != null) entry["library_name"] = issue.LibraryName;
                    if (issue.SymbolName != null) entry["symbol_name"] = issue.SymbolName;
                    entry["suggestions"] = SuggestionDictionaries(issue.Suggestions);
                    issues.Add(entry);
                }
            }
        }

        private static List<object> SuggestionDictionaries(IReadOnlyList<GraphicsCatalogEntry> suggestions)
        {
            var result = new List<object>();
            if (suggestions == null) return result;
            foreach (GraphicsCatalogEntry suggestion in suggestions)
            {
                if (suggestion == null) continue;
                result.Add(new Dictionary<string, object>
                {
                    { "library_name", suggestion.Library },
                    { "library", suggestion.Library },
                    { "symbol_name", suggestion.Name },
                    { "name", suggestion.Name },
                    { "source_project", suggestion.SourceProject },
                    { "kind", suggestion.Kind }
                });
            }

            return result;
        }

        private bool ValidateExplicitLibraryProject(
            ParsedOperation parsed, string projectName, List<object> issues)
        {
            string source = parsed.LibraryProjectName;
            bool exists = string.Equals(source, projectName, StringComparison.OrdinalIgnoreCase)
                || (_context != null && _context.HostEnvironment != null
                    && _context.HostEnvironment.ResolveProjectDirectory(source) != null);
            if (!exists)
            {
                issues.Add(OpIssue(parsed.Index, "library_project_name",
                    "operations[" + parsed.Index + "].library_project_name '" + source
                    + "' does not name a registered/existing Project; placement refused."));
            }

            return exists;
        }

        private void ResolveGenieLibrary(
            ParsedOperation parsed,
            string projectName,
            GraphicsLibraryService libraryService,
            List<object> issues,
            bool requireSubstitutions)
        {
            // Explicit library_project_name (Phase I): probe in the
            // source project's context via the cross-project read-only
            // seam (the source project need not be selected; the
            // target-project inspect path would attach-mismatch).
            if (parsed.ExplicitLibraryProject)
            {
                GenieSchema schema = null;
                try
                {
                    schema = _context != null && _context.GraphicsBuilder != null
                        ? _context.GraphicsBuilder.ProbeGenieSchemaInSourceProject(
                            parsed.LibraryProjectName, parsed.LibraryName, parsed.ItemName)
                        : null;
                }
                catch (ToolException tex)
                {
                    if (tex.Code == ToolErrorCode.NotFound)
                    {
                        issues.Add(OpIssue(parsed.Index, "genie_name",
                            "Genie '" + parsed.ItemName + "' in library '" + parsed.LibraryName
                            + "' was not found in source Project '" + parsed.LibraryProjectName + "'; placement refused."));
                        return;
                    }

                    throw;
                }

                if (schema == null)
                {
                    issues.Add(OpIssue(parsed.Index, "genie_name",
                        "Genie '" + parsed.ItemName + "' in library '" + parsed.LibraryName
                        + "' was not found in source Project '" + parsed.LibraryProjectName + "'; placement refused."));
                    return;
                }

                if (!string.IsNullOrWhiteSpace(schema.LibraryName))
                {
                    parsed.LibraryName = schema.LibraryName.Trim();
                }

                if (requireSubstitutions)
                {
                    var allowedFromSchema = new List<string>();
                    if (schema.Parameters != null)
                    {
                        foreach (GenieParameter parameter in schema.Parameters)
                        {
                            if (parameter != null && !string.IsNullOrEmpty(parameter.Name))
                            {
                                allowedFromSchema.Add(parameter.Name.Trim());
                            }
                        }
                    }
                    else if (schema.SubstitutionParameters != null)
                    {
                        foreach (string name in schema.SubstitutionParameters)
                        {
                            if (!string.IsNullOrEmpty(name))
                            {
                                allowedFromSchema.Add(name.Trim());
                            }
                        }
                    }

                    ValidateSubstitutionNames(parsed, allowedFromSchema, issues);
                }

                return;
            }

            string probeProject = projectName;
            var arguments = new Dictionary<string, object>
            {
                { "project_name", probeProject },
                { "genie_name", parsed.ItemName },
                { "library_name", parsed.LibraryName }
            };

            ToolResult result;
            try
            {
                result = libraryService.InspectGenie(arguments);
            }
            catch (ToolException tex)
            {
                if (tex.Code == ToolErrorCode.NotFound)
                {
                    issues.Add(OpIssue(parsed.Index, "genie_name",
                        "Genie '" + parsed.ItemName + "' in library '" + parsed.LibraryName
                        + "' was not found in Project '" + probeProject + "' or its Include chain; placement refused."));
                    return;
                }

                throw;
            }

            var data = result.Data as Dictionary<string, object>;
            if (data == null)
            {
                return;
            }

            object sourceProject;
            if (!parsed.ExplicitLibraryProject
                && data.TryGetValue("source_project", out sourceProject) && sourceProject is string)
            {
                parsed.LibraryProjectName = (string)sourceProject;
            }

            object library;
            if (data.TryGetValue("library", out library) && library is string && !string.IsNullOrWhiteSpace((string)library))
            {
                parsed.LibraryName = ((string)library).Trim();
            }

            if (!requireSubstitutions)
            {
                return;
            }

            var allowed = new List<string>();
            object parameters;
            if (data.TryGetValue("parameters", out parameters))
            {
                var rows = parameters as IEnumerable;
                if (rows != null)
                {
                    foreach (object rowValue in rows)
                    {
                        var row = rowValue as Dictionary<string, object>;
                        object nameValue;
                        if (row != null && row.TryGetValue("name", out nameValue) && nameValue is string)
                        {
                            allowed.Add(((string)nameValue).Trim());
                        }
                    }
                }
            }

            ValidateSubstitutionNames(parsed, allowed, issues);
        }

        private static void ValidateSubstitutionNames(
            ParsedOperation parsed, List<string> allowedNames, List<object> issues)
        {
            var allowed = new HashSet<string>(allowedNames, StringComparer.OrdinalIgnoreCase);
            foreach (string param in parsed.Substitutions.Keys)
            {
                if (!allowed.Contains(param))
                {
                    issues.Add(OpIssue(parsed.Index, "substitutions." + param,
                        "Substitution parameter '" + param + "' is not in the probed Genie schema for '" + parsed.ItemName
                        + "'; allowed parameters are: " + string.Join(", ", allowed.OrderBy(a => a, StringComparer.OrdinalIgnoreCase)) + "."));
                }
            }
        }

        // ------------------------------------------------------------------
        // Wiring warnings (ADR 0004)
        // ------------------------------------------------------------------

        private HashSet<string> LoadLiveVariableTagNames(string projectName, List<string> envelopeWarnings)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var service = new VariableTagService(_context);
                int offset = 0;
                while (true)
                {
                    ToolResult result = service.QueryVariableTags(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "limit", ReferencePageLimit },
                        { "offset", offset }
                    });
                    var data = result.Data as Dictionary<string, object>;
                    if (data == null) break;
                    int pageCount = AddRowNames(data, "tags", names);
                    int total = Convert.ToInt32(data["total_count"], CultureInfo.InvariantCulture);
                    offset += pageCount;
                    if (pageCount == 0 || offset >= total) break;
                }
            }
            catch (Exception ex)
            {
                envelopeWarnings.Add("wiring_reference_set_unavailable: Variable Tag names could not be loaded (" + ex.Message
                    + "); unresolved-reference warnings may be inaccurate.");
            }

            return names;
        }

        private HashSet<string> LoadLiveEquipmentNames(string projectName, List<string> envelopeWarnings)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var service = new CitechMcp.Core.Equipment.EquipmentService(_context);
                int offset = 0;
                while (true)
                {
                    ToolResult result = service.QueryEquipment(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "limit", ReferencePageLimit },
                        { "offset", offset }
                    });
                    var data = result.Data as Dictionary<string, object>;
                    if (data == null) break;
                    int pageCount = AddRowNames(data, "equipment", names);
                    int total = Convert.ToInt32(data["total_count"], CultureInfo.InvariantCulture);
                    offset += pageCount;
                    if (pageCount == 0 || offset >= total) break;
                }
            }
            catch (Exception ex)
            {
                envelopeWarnings.Add("wiring_reference_set_unavailable: Equipment names could not be loaded (" + ex.Message
                    + "); unresolved-reference warnings may be inaccurate.");
            }

            return names;
        }

        private static int AddRowNames(Dictionary<string, object> data, string rowsKey, HashSet<string> names)
        {
            object rowsValue;
            var rows = data.TryGetValue(rowsKey, out rowsValue) ? rowsValue as IEnumerable : null;
            if (rows == null) return 0;
            int count = 0;
            foreach (object rowValue in rows)
            {
                var row = rowValue as Dictionary<string, object>;
                object nameValue;
                if (row != null && row.TryGetValue("name", out nameValue) && nameValue is string)
                {
                    string name = ((string)nameValue).Trim();
                    if (name.Length > 0) names.Add(name);
                }

                count++;
            }

            return count;
        }

        // ------------------------------------------------------------------
        // TREND.DBF pen validation (ticket #59, ADR-0022 / ADR-0004)
        // ------------------------------------------------------------------

        private sealed class TrendTagRow
        {
            public string Name;
            public string Expr;
        }

        private sealed class TrendPenContext
        {
            public HashSet<string> TrendNames =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> TrendNameByExpr =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> VariableTagNames =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public string ProjectName;
            public List<string> EnvelopeWarnings;
            public HashSet<string> EnvelopeSeen = new HashSet<string>(StringComparer.Ordinal);
        }

        private TrendPenContext BuildTrendPenContext(
            string displayProject,
            string ownDirectory,
            List<ParsedOperation> operations,
            HashSet<string> tagNames,
            List<string> envelopeWarnings)
        {
            var context = new TrendPenContext
            {
                ProjectName = displayProject,
                VariableTagNames = tagNames ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                EnvelopeWarnings = envelopeWarnings
            };

            if (!HasTrendPens(operations))
            {
                return context;
            }

            foreach (TrendTagRow row in LoadTrendTags(displayProject, ownDirectory))
            {
                if (row == null || string.IsNullOrWhiteSpace(row.Name)) continue;
                string name = row.Name.Trim();
                context.TrendNames.Add(name);
                string expr = row.Expr != null ? row.Expr.Trim() : string.Empty;
                if (expr.Length > 0 && !context.TrendNameByExpr.ContainsKey(expr))
                {
                    context.TrendNameByExpr[expr] = name;
                }
            }

            return context;
        }

        private static bool HasTrendPens(List<ParsedOperation> operations)
        {
            if (operations == null) return false;
            foreach (ParsedOperation parsed in operations)
            {
                if (parsed == null || parsed.Trend == null || parsed.Trend.Pens == null) continue;
                foreach (TrendPen pen in parsed.Trend.Pens)
                {
                    if (pen != null && !string.IsNullOrWhiteSpace(pen.Expression)) return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Loads <c>TREND.DBF</c> (<c>NAME</c>/<c>EXPR</c>) rows across the
        /// Project + recursive <b>Include</b> chain (own Project first,
        /// DFS). Missing or unreadable tables are gracefully skipped as
        /// an empty set per Project; broken Include links are skipped,
        /// never fatal (read-only wiring-warning source).
        /// </summary>
        private List<TrendTagRow> LoadTrendTags(string displayProject, string ownDirectory)
        {
            var rows = new List<TrendTagRow>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            VisitTrendProject(displayProject, ownDirectory, visited, rows);
            return rows;
        }

        private void VisitTrendProject(
            string projectName, string projectDirectory,
            HashSet<string> visited, List<TrendTagRow> rows)
        {
            string key = (projectName ?? string.Empty).Trim();
            if (key.Length == 0 || projectDirectory == null || !visited.Add(key)) return;

            LoadTrendRowsFromDirectory(projectDirectory, rows);
            foreach (string includeName in LoadIncludeNames(projectDirectory))
            {
                string includeDirectory = ResolveChainDirectoryForTrend(includeName);
                if (includeDirectory != null)
                {
                    VisitTrendProject(includeName, includeDirectory, visited, rows);
                }
            }
        }

        private string ResolveChainDirectoryForTrend(string projectName)
        {
            string fromHost = null;
            try
            {
                fromHost = _context != null && _context.HostEnvironment != null
                    ? _context.HostEnvironment.ResolveProjectDirectory(projectName)
                    : null;
            }
            catch (Exception)
            {
                fromHost = null;
            }

            if (!string.IsNullOrWhiteSpace(fromHost) && Directory.Exists(fromHost))
            {
                return fromHost;
            }

            if (!CitectHostEnvironment.IsSinglePathSegment(projectName)) return null;

            try
            {
                string userRoot = ResolveUserRootOrNull();
                if (string.IsNullOrWhiteSpace(userRoot) || !Directory.Exists(userRoot)) return null;

                string candidate = Path.Combine(userRoot, projectName);
                if (Directory.Exists(candidate)) return candidate;

                foreach (string directory in Directory.GetDirectories(userRoot))
                {
                    string leaf = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.Equals(leaf, projectName, StringComparison.OrdinalIgnoreCase))
                    {
                        return directory;
                    }
                }
            }
            catch (Exception)
            {
                return null;
            }

            return null;
        }

        private static void LoadTrendRowsFromDirectory(string projectDirectory, List<TrendTagRow> rows)
        {
            string filePath = FindFileCaseInsensitive(projectDirectory, "TREND.DBF");
            if (filePath == null) return;

            try
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(filePath);
                if (table.FindField("NAME") == null) return;
                bool hasExpr = table.FindField("EXPR") != null;
                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted) continue;
                    string name = TrendFieldString(record.Values, "NAME");
                    if (name.Length == 0) continue;
                    rows.Add(new TrendTagRow
                    {
                        Name = name,
                        Expr = hasExpr ? TrendFieldString(record.Values, "EXPR") : string.Empty
                    });
                }
            }
            catch (Exception)
            {
                // Gracefully an empty set for this Project.
            }
        }

        private static List<string> LoadIncludeNames(string projectDirectory)
        {
            var names = new List<string>();
            string filePath = FindFileCaseInsensitive(projectDirectory, "INCLUDE.DBF");
            if (filePath == null) return names;

            try
            {
                DbfTableFile table = DbfTableFile.ReadFromFile(filePath);
                if (table.FindField("NAME") == null) return names;
                foreach (DbfRecord record in table.Records)
                {
                    if (record.IsDeleted) continue;
                    string name = TrendFieldString(record.Values, "NAME");
                    if (name.Length > 0) names.Add(name);
                }
            }
            catch (Exception)
            {
                // Gracefully no traversable Includes for this Project.
            }

            return names;
        }

        private static string FindFileCaseInsensitive(string directory, string fileName)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return null;
            foreach (string file in Directory.GetFiles(directory))
            {
                if (string.Equals(Path.GetFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }

            return null;
        }

        private static string TrendFieldString(IReadOnlyDictionary<string, object> values, string fieldName)
        {
            object value = null;
            if (values == null || !values.TryGetValue(fieldName, out value))
            {
                if (values != null)
                {
                    foreach (KeyValuePair<string, object> pair in values)
                    {
                        if (string.Equals(pair.Key, fieldName, StringComparison.OrdinalIgnoreCase))
                        {
                            value = pair.Value;
                            break;
                        }
                    }
                }
            }

            return TopologyToolArguments.Stringify(value).Trim();
        }

        private static void ScanTrendPens(
            ParsedOperation parsed,
            TrendPenContext context,
            List<object> warnings,
            HashSet<string> seen)
        {
            if (context == null || parsed.Trend == null || parsed.Trend.Pens == null) return;

            foreach (TrendPen pen in parsed.Trend.Pens)
            {
                if (pen == null || pen.Expression == null) continue;
                string expr = pen.Expression.Trim();
                if (expr.Length == 0) continue;
                if (IsTrendPenFunctionCallOrLiteral(expr)) continue;
                if (context.TrendNames.Contains(expr)) continue;

                string dedupeKey = parsed.Index + "|trend.pens|" + expr.ToUpperInvariant();
                if (!seen.Add(dedupeKey)) continue;

                string message;
                string kind;
                string suggested = null;
                if (context.TrendNameByExpr.TryGetValue(expr, out suggested))
                {
                    kind = "trend_tag_suggestion";
                    message = "Trend pen '" + expr + "' is not a Trend Tag in TREND.DBF (Citect Trend Objects plot Trend Tags, not raw Variable Tags); did you mean Trend Tag '" + suggested + "' (EXPR='" + expr + "')?";
                }
                else if (context.VariableTagNames.Contains(expr))
                {
                    kind = "variable_tag_not_trend_tag";
                    message = "Trend pen '" + expr + "' names a Variable Tag in VARIABLE.DBF rather than a Trend Tag in TREND.DBF; Citect Trend Objects require Trend Tag names from TREND.DBF (create a Trend Tag via bulk_upsert_trends first) or the chart will render blank at Runtime.";
                }
                else
                {
                    kind = "unresolved_trend_tag";
                    message = "Trend pen '" + expr + "' was not found in TREND.DBF across Project '" + context.ProjectName + "' or its Include chain.";
                }

                var entry = new Dictionary<string, object>
                {
                    { "operation_index", parsed.Index },
                    { "field", "trend.pens" },
                    { "reference", expr },
                    { "kind", kind },
                    { "message", message }
                };
                if (suggested != null)
                {
                    entry["trend_tag"] = suggested;
                    entry["suggested_trend_tag"] = suggested;
                }

                warnings.Add(entry);
                if (context.EnvelopeWarnings != null && context.EnvelopeSeen.Add(message))
                {
                    context.EnvelopeWarnings.Add(message);
                }
            }
        }

        /// <summary>
        /// ADR-0004 exempt shapes for trend pens: numeric/quoted literals,
        /// ?-macros, evidenced Cicode keywords, and a leading function-call
        /// identifier (name followed by '(') never resolve as Trend Tags.
        /// </summary>
        private static bool IsTrendPenFunctionCallOrLiteral(string trimmed)
        {
            if (string.IsNullOrEmpty(trimmed)) return true;
            char first = trimmed[0];
            if (char.IsDigit(first) || first == '"' || first == '\'' || first == '?') return true;
            if (CicodeKeywords.Contains(trimmed)) return true;

            int i = 0;
            if (trimmed[i] == '\\') i++;
            if (i >= trimmed.Length) return false;
            if (!char.IsLetter(trimmed[i]) && trimmed[i] != '_') return false;
            while (i < trimmed.Length
                && (char.IsLetterOrDigit(trimmed[i]) || trimmed[i] == '_' || trimmed[i] == '.'))
            {
                i++;
            }

            int probe = i;
            while (probe < trimmed.Length && char.IsWhiteSpace(trimmed[probe])) probe++;
            return probe < trimmed.Length && trimmed[probe] == '(';
        }

        private static readonly HashSet<string> DarkThemeHexes =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "#0F172A", "#1E293B", "#263348", "#334155"
            };

        private static bool IsDarkThemeColor(GraphicsColorValue color)
        {
            return color != null && !color.IsPalette && color.Hex != null && DarkThemeHexes.Contains(color.Hex);
        }

        /// <summary>
        /// Non-blocking ADR-0004 design warnings (ticket #65, ADR-0023
        /// Probe 2): the Citect <c>Pipe</c> renderer ignores static colours
        /// and draws (0,0,0) black in Builder &amp; Runtime, and
        /// <c>effect_3d: raised/lowered</c> adds bright classic Win32
        /// white/grey bevels outside the rect on dark themes.
        /// </summary>
        private static List<object> ComputeDesignWarnings(List<ParsedOperation> operations)
        {
            var warnings = new List<object>();
            bool batchDarkBackground = operations.Any(o =>
                o.PageProperties != null && o.PageProperties.HasBackgroundColor
                && IsDarkThemeColor(o.PageProperties.BackgroundColor));

            foreach (ParsedOperation parsed in operations)
            {
                bool isPipe = string.Equals(parsed.Kind, "place_pipe", StringComparison.Ordinal);
                bool isRectangle = string.Equals(parsed.Kind, "place_primitive", StringComparison.Ordinal)
                    && string.Equals(parsed.PrimitiveType, "rectangle", StringComparison.Ordinal);

                if (isPipe
                    && (parsed.FillColorValue != null || parsed.LineColorValue != null)
                    && parsed.FillColorAnimation == null)
                {
                    warnings.Add(new Dictionary<string, object>
                    {
                        { "operation_index", parsed.Index },
                        { "field", "fill_color" },
                        { "kind", "pipe_static_color_ignored" },
                        {
                            "message",
                            "Static Pipe colours are ignored by the Citect Pipe renderer: this place_pipe sets fill_color/line_color without fill_color_animation and renders (0,0,0) black in Builder & Runtime (ADR-0023 Probe 2). Use place_polygon with closed: false for static colored process runs, or attach fill_color_animation on the Pipe."
                        }
                    });
                }

                if (parsed.Effect3d != null && parsed.Effect3d.StyleCode != 0
                    && (isPipe || (isRectangle && (IsDarkThemeColor(parsed.FillColorValue) || batchDarkBackground))))
                {
                    warnings.Add(new Dictionary<string, object>
                    {
                        { "operation_index", parsed.Index },
                        { "field", "effect_3d" },
                        { "kind", "effect_3d_dark_theme" },
                        {
                            "message",
                            "effect_3d (raised/lowered) adds bright classic Win32 white/grey bevels outside the rectangle and breaks dark themes (ADR-0023 Probe 2): use flat 1px #334155 borders instead of effect_3d on Pipe or dark-theme cards."
                        }
                    });
                }
            }

            return warnings;
        }

        private static List<object> ComputeWiringWarnings(
            List<ParsedOperation> operations,
            HashSet<string> tagNames,
            HashSet<string> equipmentNames,
            TrendPenContext trendContext)
        {
            var warnings = new List<object>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ParsedOperation parsed in operations)
            {
                if (string.Equals(parsed.Kind, "place_genie", StringComparison.Ordinal))
                {
                    foreach (KeyValuePair<string, string> pair in parsed.Substitutions)
                    {
                        ScanExpression(parsed.Index, "substitutions." + pair.Key, pair.Value, tagNames, equipmentNames, warnings, seen);
                    }

                    if (parsed.HasInlineProperties)
                    {
                        ScanInlinePropertyExpressions(parsed, tagNames, equipmentNames, warnings, seen, trendContext);
                    }
                }
                else if (string.Equals(parsed.Kind, "place_symbol_set", StringComparison.Ordinal))
                {
                    ScanSymbolSetExpressions(parsed, "expressions", tagNames, equipmentNames, warnings, seen);
                    if (parsed.HasInlineProperties)
                    {
                        ScanInlinePropertyExpressions(parsed, tagNames, equipmentNames, warnings, seen, trendContext);
                    }
                }
                else if (string.Equals(parsed.Kind, "place_trend", StringComparison.Ordinal))
                {
                    // Ticket #53/#59: trend pens resolve against
                    // TREND.DBF (see ScanTrendPens); inline animations
                    // (if any) scan as usual. The seen-set dedupes.
                    ScanAnimationExpressions(parsed, tagNames, equipmentNames, warnings, seen, trendContext);
                    if (parsed.HasInlineProperties)
                    {
                        ScanInlinePropertyExpressions(parsed, tagNames, equipmentNames, warnings, seen, trendContext);
                    }
                }
                else if (IsPlacementKind(parsed.Kind))
                {
                    if (parsed.HasInlineProperties)
                    {
                        ScanInlinePropertyExpressions(parsed, tagNames, equipmentNames, warnings, seen, trendContext);
                    }
                }
                else if (string.Equals(parsed.Kind, "set_properties", StringComparison.Ordinal))
                {
                    foreach (string field in new[] { "display_value", "touch_cicode", "alarm_indicator" })
                    {
                        object value;
                        if (parsed.Properties.TryGetValue(field, out value))
                        {
                            ScanExpression(parsed.Index, field, value as string ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                        }
                    }

                    if (parsed.SymbolSet != null)
                    {
                        ScanSymbolSetExpressions(parsed, "symbol_set.expressions", tagNames, equipmentNames, warnings, seen);
                    }

                    ScanAnimationExpressions(parsed, tagNames, equipmentNames, warnings, seen, trendContext);
                }
                else if (string.Equals(parsed.Kind, "group_objects", StringComparison.Ordinal))
                {
                    // Ticket #54: group inline properties run the same
                    // ADR-0004 scan as placement inline properties.
                    if (parsed.HasInlineProperties)
                    {
                        ScanInlinePropertyExpressions(parsed, tagNames, equipmentNames, warnings, seen, trendContext);
                    }
                }
                else if (string.Equals(parsed.Kind, "set_page_properties", StringComparison.Ordinal))
                {
                    // Ticket #54: page_events Cicode expressions warn
                    // non-blocking exactly like animation expressions.
                    if (parsed.PageProperties != null && parsed.PageProperties.PageEvents != null)
                    {
                        PageEventsProperties events = parsed.PageProperties.PageEvents;
                        ScanExpression(parsed.Index, "page_events.on_entry", events.OnEntry ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                        ScanExpression(parsed.Index, "page_events.on_exit", events.OnExit ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                        ScanExpression(parsed.Index, "page_events.while_shown", events.WhileShown ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                        ScanExpression(parsed.Index, "page_events.on_shown", events.OnShown ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                        ScanExpression(parsed.Index, "page_events.on_activate", events.OnActivate ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                        ScanExpression(parsed.Index, "page_events.on_deactivate", events.OnDeactivate ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                    }
                }
            }

            return warnings;
        }

        /// <summary>
        /// Inline-placement expression scan (ticket #51): the same
        /// ADR-0004 PlainTokenReference warnings as <c>set_properties</c>,
        /// sourced from the inline bags. A <c>place_symbol_set</c> inline
        /// block never re-scans the placement Symbol Set expressions
        /// (already scanned under <c>"expressions"</c>).
        /// </summary>
        private static void ScanInlinePropertyExpressions(
            ParsedOperation parsed,
            HashSet<string> tagNames,
            HashSet<string> equipmentNames,
            List<object> warnings,
            HashSet<string> seen,
            TrendPenContext trendContext)
        {
            foreach (string field in new[] { "display_value", "touch_cicode", "alarm_indicator" })
            {
                object value;
                if (parsed.InlineProperties != null && parsed.InlineProperties.TryGetValue(field, out value))
                {
                    ScanExpression(parsed.Index, field, value as string ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                }
            }

            if (parsed.SymbolSet != null
                && !string.Equals(parsed.Kind, "place_symbol_set", StringComparison.Ordinal))
            {
                ScanSymbolSetExpressions(parsed, "symbol_set.expressions", tagNames, equipmentNames, warnings, seen);
            }

            ScanAnimationExpressions(parsed, tagNames, equipmentNames, warnings, seen, trendContext);
        }

        /// <summary>All structured-animation expression scans (#46/#47), shared by set_properties and inline placements.</summary>
        private static void ScanAnimationExpressions(
            ParsedOperation parsed,
            HashSet<string> tagNames,
            HashSet<string> equipmentNames,
            List<object> warnings,
            HashSet<string> seen,
            TrendPenContext trendContext)
        {
            // Ticket #46: animation expressions (ADR 0004) warn
            // non-blocking exactly like the legacy fields.
            if (parsed.FillColorAnimation != null && parsed.FillColorAnimation.Expressions != null)
            {
                foreach (string expression in parsed.FillColorAnimation.Expressions)
                {
                    ScanExpression(parsed.Index, "fill_color_animation", expression ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                }
            }

            if (parsed.FillLevel != null)
            {
                ScanExpression(parsed.Index, "fill_level", parsed.FillLevel.Expression ?? string.Empty, tagNames, equipmentNames, warnings, seen);
            }

            if (parsed.DisplayStates != null && parsed.DisplayStates.Expressions != null)
            {
                foreach (string expression in parsed.DisplayStates.Expressions)
                {
                    ScanExpression(parsed.Index, "display_states", expression ?? string.Empty, tagNames, equipmentNames, warnings, seen);
                }
            }

            // Ticket #47: every new animation expression runs through
            // the same ADR-0004 PlainTokenReference scan.
            if (parsed.Movement != null)
            {
                ScanAxis(parsed, "movement.horizontal", parsed.Movement.Horizontal, tagNames, equipmentNames, warnings, seen);
                ScanAxis(parsed, "movement.vertical", parsed.Movement.Vertical, tagNames, equipmentNames, warnings, seen);
            }

            if (parsed.Scaling != null)
            {
                ScanAxis(parsed, "scaling.horizontal", parsed.Scaling.Horizontal, tagNames, equipmentNames, warnings, seen);
                ScanAxis(parsed, "scaling.vertical", parsed.Scaling.Vertical, tagNames, equipmentNames, warnings, seen);
            }

            ScanAxis(parsed, "rotation", parsed.Rotation, tagNames, equipmentNames, warnings, seen);

            if (parsed.Slider != null)
            {
                ScanAxis(parsed, "slider.horizontal", parsed.Slider.Horizontal, tagNames, equipmentNames, warnings, seen);
                ScanAxis(parsed, "slider.vertical", parsed.Slider.Vertical, tagNames, equipmentNames, warnings, seen);
                ScanAxis(parsed, "slider.rotational", parsed.Slider.Rotational, tagNames, equipmentNames, warnings, seen);
            }

            if (parsed.Touch != null)
            {
                ScanTouchAction(parsed, "touch.down", parsed.Touch.Down, tagNames, equipmentNames, warnings, seen);
                ScanTouchAction(parsed, "touch.up", parsed.Touch.Up, tagNames, equipmentNames, warnings, seen);
                ScanTouchAction(parsed, "touch.repeat", parsed.Touch.Repeat, tagNames, equipmentNames, warnings, seen);
            }

            if (parsed.Access != null && parsed.Access.Disable != null)
            {
                ScanExpression(parsed.Index, "access.disable", parsed.Access.Disable.Expression ?? string.Empty, tagNames, equipmentNames, warnings, seen);
            }

            // Ticket #59 (ADR-0022, ADR-0004 aligned): trend pens resolve
            // against TREND.DBF Trend Tags, NOT Variable Tags. A Variable
            // Tag pen previously passed silently and rendered a blank
            // chart at Runtime; it now warns (non-blocking) instead.
            // Covers place_trend pens, set_properties.trend pens, and
            // inline trend blocks alike.
            if (parsed.Trend != null && parsed.Trend.Pens != null)
            {
                ScanTrendPens(parsed, trendContext, warnings, seen);
            }
        }

        private static void ScanAxis(
            ParsedOperation parsed, string field, TransformationAxisSpec axis,
            HashSet<string> tagNames, HashSet<string> equipmentNames,
            List<object> warnings, HashSet<string> seen)
        {
            if (axis == null) return;
            ScanExpression(parsed.Index, field, axis.Expression ?? string.Empty, tagNames, equipmentNames, warnings, seen);
        }

        private static void ScanTouchAction(
            ParsedOperation parsed, string field, TouchActionSpec action,
            HashSet<string> tagNames, HashSet<string> equipmentNames,
            List<object> warnings, HashSet<string> seen)
        {
            if (action == null) return;
            ScanExpression(parsed.Index, field, action.Expression ?? string.Empty, tagNames, equipmentNames, warnings, seen);
        }

        /// <summary>
        /// Ticket #45: run every non-empty Symbol Set expression through
        /// the ADR-0004 plain-token check (non-blocking warnings[]).
        /// </summary>
        private static void ScanSymbolSetExpressions(
            ParsedOperation parsed,
            string field,
            HashSet<string> tagNames,
            HashSet<string> equipmentNames,
            List<object> warnings,
            HashSet<string> seen)
        {
            if (parsed.SymbolSet == null || parsed.SymbolSet.Expressions == null) return;
            foreach (string expression in parsed.SymbolSet.Expressions)
            {
                if (!string.IsNullOrWhiteSpace(expression))
                {
                    ScanExpression(parsed.Index, field, expression, tagNames, equipmentNames, warnings, seen);
                }
            }
        }

        /// <summary>
        /// Scan one expression for bare identifiers unresolved in both
        /// the tag and equipment sets. Skips string literals, numbers,
        /// function-call identifiers (name followed by '('), ?-macros,
        /// and evidenced Cicode keywords (ADR 0004/0008).
        /// </summary>
        private static void ScanExpression(
            int operationIndex,
            string field,
            string expression,
            HashSet<string> tagNames,
            HashSet<string> equipmentNames,
            List<object> warnings,
            HashSet<string> seen)
        {
            if (string.IsNullOrEmpty(expression)) return;
            int i = 0;
            while (i < expression.Length)
            {
                char c = expression[i];
                if (c == '"' || c == '\'')
                {
                    char quote = c;
                    i++;
                    while (i < expression.Length)
                    {
                        if (expression[i] == '\\' && i + 1 < expression.Length)
                        {
                            i += 2;
                            continue;
                        }

                        if (expression[i] == quote)
                        {
                            i++;
                            break;
                        }

                        i++;
                    }

                    continue;
                }

                if (c == '?')
                {
                    int close = expression.IndexOf('?', i + 1);
                    i = close >= 0 ? close + 1 : expression.Length;
                    continue;
                }

                if (char.IsDigit(c))
                {
                    while (i < expression.Length && (char.IsDigit(expression[i]) || expression[i] == '.')) i++;
                    while (i < expression.Length && (char.IsLetterOrDigit(expression[i]) || expression[i] == '_')) i++;
                    continue;
                }

                if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < expression.Length
                        && (char.IsLetterOrDigit(expression[i]) || expression[i] == '_' || expression[i] == '.'))
                    {
                        i++;
                    }

                    string identifier = expression.Substring(start, i - start).TrimEnd('.');
                    if (identifier.Length == 0) continue;

                    int probe = i;
                    while (probe < expression.Length && char.IsWhiteSpace(expression[probe])) probe++;
                    if (probe < expression.Length && expression[probe] == '(')
                    {
                        continue; // function call; arguments are scanned as the loop continues
                    }

                    if (CicodeKeywords.Contains(identifier)) continue;
                    if (tagNames.Contains(identifier) || equipmentNames.Contains(identifier)) continue;

                    string dedupeKey = operationIndex + "|" + field + "|" + identifier.ToUpperInvariant();
                    if (seen.Add(dedupeKey))
                    {
                        warnings.Add(new Dictionary<string, object>
                        {
                            { "operation_index", operationIndex },
                            { "field", field },
                            { "reference", identifier },
                            { "kind", "unresolved_reference" }
                        });
                    }

                    continue;
                }

                i++;
            }
        }

        // ------------------------------------------------------------------
        // Backup + rollback
        // ------------------------------------------------------------------

        private ToolException RollbackAfterBatchFailure(
            IGraphicsBuilderBridge bridge,
            string projectName,
            string pageName,
            string ownDirectory,
            string pageFilePath,
            string backupPath,
            string operationId,
            List<string> backups,
            IReadOnlyList<int> appliedIndexes,
            int? failedIndex,
            string phase,
            ToolErrorCode failureCode,
            string failureMessage,
            object failureDetails)
        {
            List<int> appliedList = appliedIndexes != null ? new List<int>(appliedIndexes) : new List<int>();
            var failure = new Dictionary<string, object>
            {
                { "code", failureCode.ToWireString() },
                { "message", failureMessage },
                { "details", failureDetails },
                { "phase", phase },
                { "operation_index", failedIndex.HasValue ? (object)failedIndex.Value : null }
            };

            bool bytesRestored = false;
            string restoreError = null;
            if (backupPath != null && File.Exists(backupPath))
            {
                try
                {
                    WriteBytesAtomically(ownDirectory, pageFilePath, File.ReadAllBytes(backupPath));
                    bytesRestored = true;
                }
                catch (Exception ex)
                {
                    restoreError = ex.Message;
                }
            }
            else
            {
                restoreError = "Snapshot Backup file is missing.";
            }

            bool reloaded = false;
            string reloadError = null;
            if (bytesRestored)
            {
                try
                {
                    bridge.ReloadGraphicsPage(projectName, pageName);
                    reloaded = true;
                }
                catch (Exception ex)
                {
                    reloadError = ex.Message;
                }
            }

            var details = new Dictionary<string, object>
            {
                { "project_name", projectName },
                { "page_name", pageName },
                { "operation_id", operationId },
                { "backup_id", backupPath != null ? Path.GetFileNameWithoutExtension(backupPath) : null },
                { "backups", backups.Cast<object>().ToList() },
                { "applied_then_rolled_back", appliedList.Cast<object>().ToList() },
                { "failed_operation_index", failedIndex.HasValue ? (object)failedIndex.Value : null },
                { "phase", phase },
                { "failure", failure }
            };

            if (bytesRestored && reloaded)
            {
                details["rolled_back"] = true;
                return new ToolException(
                    failureCode,
                    "Graphics mutation batch failed at "
                    + (failedIndex.HasValue ? "operation " + failedIndex.Value : "phase '" + phase + "'")
                    + " and was rolled back to the pre-batch Snapshot Backup: " + failureMessage,
                    details);
            }

            details["rollback_failed"] = true;
            details["rolled_back"] = false;
            details["bytes_restored"] = bytesRestored;
            details["restore_error"] = restoreError;
            details["reload_error"] = reloadError;
            return new ToolException(
                ToolErrorCode.InternalError,
                "Graphics mutation batch failed and rollback also failed; restore Snapshot Backup '"
                + details["backup_id"] + "' manually with restore_backup. Original failure: " + failureMessage,
                details);
        }

        private string BackupPageFile(string ownDirectory, string pageFilePath, string actualFileName, string displayProject, string operationId, string operationTimestamp)
        {
            string pagesDirectory = Path.Combine(ResolveBackupsRoot(), displayProject.Trim(), SnapshotBackupStore.PagesDirectoryName);
            string candidate = SnapshotBackupStore.CopySnapshot(pageFilePath, pagesDirectory, actualFileName, operationId, operationTimestamp);
            SnapshotBackupStore.PruneSource(pagesDirectory, actualFileName);
            return candidate;
        }

        private static bool TryFindPageFile(string ownDirectory, string pageName, out string filePath, out string actualFileName)
        {
            filePath = null;
            actualFileName = null;
            if (!Directory.Exists(ownDirectory)) return false;
            var matches = new List<string>();
            foreach (string file in Directory.GetFiles(ownDirectory))
            {
                if (string.Equals(Path.GetExtension(file), ".ctg", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Path.GetFileNameWithoutExtension(file), pageName, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(file);
                }
            }

            if (matches.Count == 0) return false;
            matches.Sort(StringComparer.OrdinalIgnoreCase);
            filePath = matches[0];
            actualFileName = Path.GetFileName(filePath);
            return true;
        }

        private static void WriteBytesAtomically(string directory, string targetPath, byte[] bytes)
        {
            string tempPath = Path.Combine(
                directory,
                Path.GetFileName(targetPath) + ".citechmcp-tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                if (File.Exists(targetPath))
                {
                    File.Replace(tempPath, targetPath, null);
                }
                else
                {
                    File.Move(tempPath, targetPath);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup; the swapped target is already durable.
                }
            }
        }

        // ------------------------------------------------------------------
        // Field helpers (collect issues instead of throwing on first)
        // ------------------------------------------------------------------

        private static bool TryGetCaseInsensitiveValue(Dictionary<string, object> row, string key, out object value)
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

        private static bool TryGetCaseInsensitive(Dictionary<string, object> row, string key, out string text)
        {
            object value;
            text = null;
            if (!TryGetCaseInsensitiveValue(row, key, out value) || value == null) return false;
            text = value as string;
            return text != null;
        }

        private static void RejectUnknownKeys(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, string[] allowedKeys)
        {
            var allowed = new HashSet<string>(allowedKeys, StringComparer.OrdinalIgnoreCase);
            foreach (string key in raw.Keys)
            {
                string trimmed = (key ?? string.Empty).Trim();
                if (!allowed.Contains(trimmed))
                {
                    issues.Add(OpIssue(parsed.Index, trimmed,
                        "operations[" + parsed.Index + "] contains unknown field '" + key
                        + "'; allowed fields for kind '" + parsed.Kind + "' are: " + string.Join(", ", allowedKeys) + "."));
                }
            }
        }

        private static void RejectResizeFields(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            foreach (string field in new[] { "width", "height" })
            {
                object value;
                if (TryGetCaseInsensitiveValue(raw, field, out value) && value != null)
                {
                    issues.Add(OpIssue(parsed.Index, field,
                        "operations[" + parsed.Index + "]." + field
                        + " has no evidenced COM resize member for placed objects (ADR 0008: no Resize/Scale setter in CtDraw32.TLB); remove it — width/height apply only to Draw* primitives."));
                }
            }
        }

        private static string RequiredWireString(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, string field)
        {
            object value;
            if (!TryGetCaseInsensitiveValue(raw, field, out value) || value == null)
            {
                issues.Add(OpIssue(parsed.Index, field, "operations[" + parsed.Index + "] requires string field '" + field + "'."));
                return null;
            }

            string text = value as string;
            if (text == null || string.IsNullOrWhiteSpace(text))
            {
                issues.Add(OpIssue(parsed.Index, field, "operations[" + parsed.Index + "]." + field + " must be a non-empty string."));
                return null;
            }

            return text.Trim();
        }

        private static string RequiredSingleSegmentString(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, string field)
        {
            string text = RequiredWireString(parsed, raw, issues, field);
            if (text != null && !CitectHostEnvironment.IsSinglePathSegment(text))
            {
                issues.Add(OpIssue(parsed.Index, field,
                    "operations[" + parsed.Index + "]." + field + " must be a single name without path separators."));
                return null;
            }

            return text;
        }

        private static int? RequiredInt(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, string field, int minimum, int maximum)
        {
            object value;
            int parsedInt;
            if (!TryGetCaseInsensitiveValue(raw, field, out value) || value == null
                || !TopologyToolArguments.TryToInt(value, out parsedInt)
                || parsedInt < minimum || parsedInt > maximum)
            {
                issues.Add(OpIssue(parsed.Index, field,
                    "operations[" + parsed.Index + "]." + field + " must be an integer between " + minimum + " and " + maximum + "."));
                return null;
            }

            return parsedInt;
        }

        private static int? RequiredCoordinate(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, string field)
        {
            return RequiredInt(parsed, raw, issues, field, 0, MaxCoordinate);
        }

        private static int? OptionalCoordinate(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues, string field, int defaultValue, bool allowZero)
        {
            object value;
            if (!TryGetCaseInsensitiveValue(raw, field, out value) || value == null)
            {
                return defaultValue;
            }

            int parsedInt;
            int minimum = allowZero ? 0 : 1;
            if (!TopologyToolArguments.TryToInt(value, out parsedInt) || parsedInt < minimum || parsedInt > MaxCoordinate)
            {
                issues.Add(OpIssue(parsed.Index, field,
                    "operations[" + parsed.Index + "]." + field + " must be an integer between " + minimum + " and " + MaxCoordinate + "."));
                return null;
            }

            return parsedInt;
        }

        private static void ValidateExtent(ParsedOperation parsed, Dictionary<string, object> raw, List<object> issues)
        {
            if (!parsed.X.HasValue || !parsed.Width.HasValue || !parsed.Y.HasValue || !parsed.Height.HasValue)
            {
                return;
            }

            if (parsed.X.Value + parsed.Width.Value > MaxCoordinate)
            {
                issues.Add(OpIssue(parsed.Index, "width",
                    "operations[" + parsed.Index + "] x + width exceeds the I2 coordinate limit (" + MaxCoordinate + ")."));
            }

            if (parsed.Y.Value + parsed.Height.Value > MaxCoordinate)
            {
                issues.Add(OpIssue(parsed.Index, "height",
                    "operations[" + parsed.Index + "] y + height exceeds the I2 coordinate limit (" + MaxCoordinate + ")."));
            }
        }

        private static void MirrorCommonProperties(ParsedOperation parsed)
        {
            if (parsed.X.HasValue) parsed.Properties["x"] = parsed.X.Value;
            if (parsed.Y.HasValue) parsed.Properties["y"] = parsed.Y.Value;
            if (parsed.Width.HasValue) parsed.Properties["width"] = parsed.Width.Value;
            if (parsed.Height.HasValue) parsed.Properties["height"] = parsed.Height.Value;
        }

        private static bool TryToBoolValue(object value, out bool result)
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

        private static Dictionary<string, object> OpIssue(int operationIndex, string field, string message)
        {
            return new Dictionary<string, object>
            {
                { "operation_index", operationIndex },
                { "field", field },
                { "path", "operations[" + operationIndex + "]." + field },
                { "message", message }
            };
        }

        private static ToolException ValidationFailed(string projectName, string pageName, List<object> issues, string message)
        {
            return new ToolException(
                ToolErrorCode.ValidationFailed,
                message,
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "page_name", pageName },
                    { "issues", issues }
                });
        }

        private static List<object> RequireOperationsArray(IReadOnlyDictionary<string, object> arguments, string name)
        {
            object value;
            List<object> issues = new List<object>
            {
                new Dictionary<string, object>
                {
                    { "field", name },
                    { "message", "Argument '" + name + "' is required and must be a non-empty array of operations." }
                }
            };
            if (!arguments.TryGetValue(name, out value) || value == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' is required and must be a non-empty array of operations.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object> { { "issues", issues } }));
            }

            if (value is string || value is IDictionary)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must be an array of operations.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object> { { "issues", issues } }));
            }

            IEnumerable enumerable = value as IEnumerable;
            if (enumerable == null)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must be an array of operations.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object> { { "issues", issues } }));
            }

            var items = new List<object>();
            foreach (object item in enumerable)
            {
                items.Add(item);
            }

            if (items.Count == 0)
            {
                throw TopologyToolArguments.Validation(
                    "Argument '" + name + "' must contain at least one operation.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object> { { "issues", issues } }));
            }

            return items;
        }

        // ------------------------------------------------------------------
        // Guards, lock, directory resolution (mirrors GraphicsLibraryService)
        // ------------------------------------------------------------------

        private void ThrowIfSystemProject(string projectName)
        {
            if (!SystemProjectClassifier.IsSystemProject(projectName)) return;
            throw new ToolException(
                ToolErrorCode.SystemProjectReadonly,
                "Project '" + projectName + "' is a System Project and is read-only.",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "reason", "system_project" }
                });
        }

        private ProjectWriteLock AcquireWriteLockOrThrow(string projectName)
        {
            ProjectLockOwnerInfo owner;
            ProjectWriteLock writeLock = ProjectWriteLock.TryAcquire(ResolveLocksDirectory(), projectName, out owner);
            if (writeLock == null)
            {
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Project '" + projectName + "' is already being written by another CitechMCP process (write lock held).",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "reason", "project_write_lock_held" },
                        { "lock_file", owner != null ? owner.LockFilePath : null },
                        { "owner_pid", owner != null && owner.OwnerPid.HasValue ? (object)owner.OwnerPid.Value : null },
                        { "owner_timestamp", owner != null ? owner.OwnerTimestamp : null },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "The per-Project write lock is held by another process; retry after it completes.", "project_name"))
                        }
                    });
            }

            return writeLock;
        }

        private IGraphicsBuilderBridge RequireBridge()
        {
            if (_context == null || _context.GraphicsBuilder == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics mutation tools require a Graphics Builder bridge, which is not configured.");
            }

            return _context.GraphicsBuilder;
        }

        private string ResolveOwnProjectDirectoryOrThrow(string projectName)
        {
            string fromHost = null;
            try
            {
                fromHost = _context != null && _context.HostEnvironment != null
                    ? _context.HostEnvironment.ResolveProjectDirectory(projectName)
                    : null;
            }
            catch (Exception)
            {
                fromHost = null;
            }

            if (!string.IsNullOrWhiteSpace(fromHost) && Directory.Exists(fromHost))
            {
                return fromHost;
            }

            string userRoot = ResolveUserRootOrNull();
            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, projectName);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

                foreach (string directory in Directory.GetDirectories(userRoot))
                {
                    string leaf = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.Equals(leaf, projectName, StringComparison.OrdinalIgnoreCase))
                    {
                        return directory;
                    }
                }
            }

            throw new ToolException(
                ToolErrorCode.NotFound,
                "Project '" + projectName + "' was not found.",
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "reason", "project_directory_not_found" }
                });
        }

        private string ResolveUserRootOrNull()
        {
            if (_context == null || _context.HostEnvironment == null) return null;
            try
            {
                ResolvedPath resolved = _context.HostEnvironment.ResolveUserRootPath();
                if (resolved != null && !string.IsNullOrWhiteSpace(resolved.Path))
                {
                    return resolved.Path;
                }
            }
            catch (Exception)
            {
                // Fall through to the plain resolver.
            }

            try
            {
                return _context.HostEnvironment.ResolveUserRoot();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private string ResolveLocksDirectory()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.LocksDirectoryOverride))
            {
                return _context.LocksDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "locks");
        }

        private string ResolveBackupsRoot()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.BackupsDirectoryOverride))
            {
                return _context.BackupsDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "backups");
        }

        private static void ValidateSingleSegmentProjectName(string projectName)
        {
            if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'project_name' must be a single Project name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'project_name' must be a single Project name without path separators.", "project_name"))
                        }
                    }));
            }
        }

        private static void ValidatePageName(string projectName, string pageName)
        {
            if (!CitectHostEnvironment.IsSinglePathSegment(pageName)
                || pageName.EndsWith(".", StringComparison.Ordinal))
            {
                throw TopologyToolArguments.Validation(
                    "Argument 'page_name' must be a single Graphics Page name without path separators.",
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "page_name", pageName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                                "Argument 'page_name' must be a single Graphics Page name without path separators.", "page_name"))
                        }
                    }));
            }
        }

        private static string DirectoryLeafName(string directory, string fallback)
        {
            string trimmed = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(leaf) ? fallback : leaf;
        }
    }
}
