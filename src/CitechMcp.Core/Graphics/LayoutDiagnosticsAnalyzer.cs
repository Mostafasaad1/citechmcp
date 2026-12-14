using System;
using System.Collections.Generic;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Pure deterministic layout diagnostics for
    /// <c>inspect_graphics_page</c> (ticket #59, ADR-0022; honest v2
    /// upgrades in issue #64, ADR-0023): consumes already-read object
    /// geometry and page appearance, performs zero COM calls and zero
    /// I/O. Always reports object count, content bounds, and text
    /// overlaps; canvas-relative fields are emitted only when the page
    /// appearance carries positive dimensions.
    ///
    /// V3.3 behaviour is preserved verbatim (builder bounds drive
    /// content bounds, out-of-bounds and clipped detection; text
    /// overlaps cover Text-vs-Text and non-centered Text-vs-Button with
    /// a &gt;1px tolerance, capped at 50 entries). V2 adds, all as pure
    /// math over the same DTOs:
    /// <list type="bullet">
    /// <item><b>Glyph-aware text bounds</b> for text-overlap checks when
    /// font size and text are known, so inflated Builder boxes do not
    /// false-flag tight 4–8px label→unit gaps.</item>
    /// <item><b>object_overlaps</b>: Text colliding with foreground
    /// equipment (Set/Symbol/Genie/Pipe/PolyLineV2/Trend/Bitmap/Group,
    /// unfilled or arc CircleV2), excluding deliberate containment
    /// inside cards and flat buttons.</item>
    /// <item><b>32px occupancy grid</b> coverage plus per-card
    /// <b>card_emptiness</b> on a 16px interior grid.</item>
    /// <item><b>pipe_endpoints_unattached</b> beyond a 16px tolerance
    /// from equipment, vessels, symbols or other pipes.</item>
    /// <item><b>off_palette_colors</b> against the inferred active
    /// theme from <c>citech://guides/theme.json</c>, and WCAG
    /// <b>contrast_issues</b> below 4.5:1 (including flashing fills).</item>
    /// </list>
    /// </summary>
    public static class LayoutDiagnosticsAnalyzer
    {
        public const int MaxTextOverlaps = 50;

        /// <summary>Cap on emitted object-overlap entries (count stays total).</summary>
        public const int MaxObjectOverlaps = 50;

        /// <summary>Max pipe-endpoint distance (px) that still counts as attached.</summary>
        public const int PipeAttachTolerancePx = 16;

        /// <summary>Occupancy grid cell size (px).</summary>
        public const int OccupancyCellPx = 32;

        /// <summary>Per-card emptiness grid cell size (px).</summary>
        public const int CardGridPx = 16;

        /// <summary>Large SquareV3 container-card thresholds (px).</summary>
        public const int CardMinWidth = 200;
        public const int CardMinHeight = 120;

        private struct IntRect
        {
            public readonly int X;
            public readonly int Y;
            public readonly int Width;
            public readonly int Height;

            public IntRect(int x, int y, int width, int height)
            {
                X = x;
                Y = y;
                Width = width;
                Height = height;
            }

            public int Right
            {
                get { return X + Width; }
            }

            public int Bottom
            {
                get { return Y + Height; }
            }

            public long Area
            {
                get { return (long)Width * Height; }
            }
        }

        public static Dictionary<string, object> Analyze(
            IReadOnlyList<GraphicsPageObject> objects,
            PageAppearanceInfo pageAppearance)
        {
            var diagnostics = new Dictionary<string, object>();
            var source = objects ?? new List<GraphicsPageObject>();

            var geometry = new List<GraphicsPageObject>();
            foreach (GraphicsPageObject obj in source)
            {
                if (obj != null && obj.X.HasValue && obj.Y.HasValue
                    && obj.Width.HasValue && obj.Height.HasValue)
                {
                    geometry.Add(obj);
                }
            }

            diagnostics["object_count"] = geometry.Count;

            int? minX = null;
            int? minY = null;
            int? maxX = null;
            int? maxY = null;
            if (geometry.Count > 0)
            {
                minX = geometry[0].X.Value;
                minY = geometry[0].Y.Value;
                maxX = geometry[0].X.Value + geometry[0].Width.Value;
                maxY = geometry[0].Y.Value + geometry[0].Height.Value;
                foreach (GraphicsPageObject obj in geometry)
                {
                    int x = obj.X.Value;
                    int y = obj.Y.Value;
                    int right = x + obj.Width.Value;
                    int bottom = y + obj.Height.Value;
                    if (x < minX.Value) minX = x;
                    if (y < minY.Value) minY = y;
                    if (right > maxX.Value) maxX = right;
                    if (bottom > maxY.Value) maxY = bottom;
                }

                diagnostics["content_bounds"] = new Dictionary<string, object>
                {
                    { "min_x", minX.Value },
                    { "min_y", minY.Value },
                    { "max_x", maxX.Value },
                    { "max_y", maxY.Value }
                };
            }

            List<object> overlaps;
            int overlapCount;
            ComputeTextOverlaps(source, out overlaps, out overlapCount);
            diagnostics["text_overlaps"] = overlaps;
            diagnostics["text_overlap_count"] = overlapCount;

            List<object> objectOverlaps;
            int objectOverlapCount;
            ComputeObjectOverlaps(source, out objectOverlaps, out objectOverlapCount);
            diagnostics["object_overlaps"] = objectOverlaps;
            diagnostics["object_overlap_count"] = objectOverlapCount;

            bool hasCanvas = pageAppearance != null
                && pageAppearance.Width.HasValue && pageAppearance.Width.Value > 0
                && pageAppearance.Height.HasValue && pageAppearance.Height.Value > 0;
            int canvasWidth = hasCanvas ? pageAppearance.Width.Value : 0;
            int canvasHeight = hasCanvas ? pageAppearance.Height.Value : 0;

            if (hasCanvas)
            {
                diagnostics["canvas_width"] = canvasWidth;
                diagnostics["canvas_height"] = canvasHeight;
                diagnostics["canvas_coverage_pct"] = ComputeCoverage(
                    minX, minY, maxX, maxY, canvasWidth, canvasHeight);

                var outOfBounds = new List<object>();
                var clipped = new List<object>();
                foreach (GraphicsPageObject obj in geometry)
                {
                    int x = obj.X.Value;
                    int y = obj.Y.Value;
                    int w = obj.Width.Value;
                    int h = obj.Height.Value;
                    int right = x + w;
                    int bottom = y + h;

                    bool completelyOutside = x >= canvasWidth || y >= canvasHeight
                        || right <= 0 || bottom <= 0;
                    bool negative = x < 0 || y < 0;
                    if (completelyOutside || negative)
                    {
                        outOfBounds.Add(new Dictionary<string, object>
                        {
                            { "an", obj.AnimationNumber },
                            { "object_type", obj.ObjectType },
                            { "x", x },
                            { "y", y },
                            { "width", w },
                            { "height", h },
                            { "reason", completelyOutside ? "completely_outside_canvas" : "negative_position" }
                        });
                    }

                    if (x >= 0 && y >= 0 && x < canvasWidth && y < canvasHeight
                        && (right > canvasWidth || bottom > canvasHeight))
                    {
                        clipped.Add(new Dictionary<string, object>
                        {
                            { "an", obj.AnimationNumber },
                            { "object_type", obj.ObjectType },
                            { "x", x },
                            { "y", y },
                            { "width", w },
                            { "height", h },
                            { "right", right },
                            { "bottom", bottom }
                        });
                    }
                }

                diagnostics["out_of_bounds"] = outOfBounds;
                diagnostics["clipped_objects"] = clipped;
                diagnostics["occupancy_coverage_pct"] = ComputeOccupancyCoverage(
                    geometry, canvasWidth, canvasHeight);
            }

            diagnostics["card_emptiness"] = ComputeCardEmptiness(
                geometry, hasCanvas ? (int?)canvasWidth : null, hasCanvas ? (int?)canvasHeight : null);
            diagnostics["pipe_endpoints_unattached"] = ComputePipeEndpoints(source);

            string activeTheme;
            diagnostics["off_palette_colors"] = ComputeOffPaletteColors(source, pageAppearance, out activeTheme);
            diagnostics["active_theme"] = activeTheme;
            diagnostics["contrast_issues"] = ComputeContrastIssues(source, pageAppearance);

            return diagnostics;
        }

        private static double ComputeCoverage(
            int? minX, int? minY, int? maxX, int? maxY, int canvasWidth, int canvasHeight)
        {
            if (!minX.HasValue || !minY.HasValue || !maxX.HasValue || !maxY.HasValue)
            {
                return 0.0;
            }

            int clampedMinX = Math.Max(minX.Value, 0);
            int clampedMinY = Math.Max(minY.Value, 0);
            int clampedMaxX = Math.Min(maxX.Value, canvasWidth);
            int clampedMaxY = Math.Min(maxY.Value, canvasHeight);
            if (clampedMaxX <= clampedMinX || clampedMaxY <= clampedMinY)
            {
                return 0.0;
            }

            double spanArea = (double)(clampedMaxX - clampedMinX) * (clampedMaxY - clampedMinY);
            double canvasArea = (double)canvasWidth * canvasHeight;
            if (canvasArea <= 0)
            {
                return 0.0;
            }

            return Math.Round(100.0 * spanArea / canvasArea, 1);
        }

        // ------------------------------------------------------------------
        // Text overlaps (V3.3 keys, glyph-aware rects)
        // ------------------------------------------------------------------

        private static void ComputeTextOverlaps(
            IReadOnlyList<GraphicsPageObject> objects,
            out List<object> overlaps,
            out int overlapCount)
        {
            overlaps = new List<object>();
            overlapCount = 0;

            var candidates = new List<GraphicsPageObject>();
            foreach (GraphicsPageObject obj in objects)
            {
                if (obj == null) continue;
                if (!obj.X.HasValue || !obj.Y.HasValue || !obj.Width.HasValue || !obj.Height.HasValue) continue;
                if (obj.Width.Value <= 0 || obj.Height.Value <= 0) continue;
                string normalized = GraphicsAnimationCompatibility.NormalizeClass(obj.ObjectType);
                if (!string.Equals(normalized, GraphicsAnimationCompatibility.ClassText, StringComparison.Ordinal)
                    && !string.Equals(normalized, GraphicsAnimationCompatibility.ClassButton, StringComparison.Ordinal))
                {
                    continue;
                }

                candidates.Add(obj);
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                for (int j = i + 1; j < candidates.Count; j++)
                {
                    GraphicsPageObject a = candidates[i];
                    GraphicsPageObject b = candidates[j];
                    string classA = GraphicsAnimationCompatibility.NormalizeClass(a.ObjectType);
                    string classB = GraphicsAnimationCompatibility.NormalizeClass(b.ObjectType);
                    bool isTextA = string.Equals(classA, GraphicsAnimationCompatibility.ClassText, StringComparison.Ordinal);
                    bool isTextB = string.Equals(classB, GraphicsAnimationCompatibility.ClassText, StringComparison.Ordinal);
                    bool isButtonA = string.Equals(classA, GraphicsAnimationCompatibility.ClassButton, StringComparison.Ordinal);
                    bool isButtonB = string.Equals(classB, GraphicsAnimationCompatibility.ClassButton, StringComparison.Ordinal);

                    GraphicsPageObject textObj = null;
                    GraphicsPageObject buttonObj = null;
                    if (isTextA && isTextB)
                    {
                        // Text-vs-Text: always a candidate collision.
                    }
                    else if (isTextA && isButtonB)
                    {
                        textObj = a;
                        buttonObj = b;
                    }
                    else if (isTextB && isButtonA)
                    {
                        textObj = b;
                        buttonObj = a;
                    }
                    else
                    {
                        continue;
                    }

                    // Glyph-aware bounds for Text sides (exact Builder
                    // bounds when no font size / text is known, keeping
                    // every V3.3 result byte-identical).
                    IntRect rectA = EffectiveBounds(a);
                    IntRect rectB = EffectiveBounds(b);
                    int overlapWidth = Math.Min(rectA.Right, rectB.Right) - Math.Max(rectA.X, rectB.X);
                    int overlapHeight = Math.Min(rectA.Bottom, rectB.Bottom) - Math.Max(rectA.Y, rectB.Y);
                    if (overlapWidth <= 1 || overlapHeight <= 1)
                    {
                        continue;
                    }

                    if (textObj != null && IsDeliberatelyCenteredInside(textObj, buttonObj))
                    {
                        continue;
                    }

                    overlapCount++;
                    if (overlaps.Count >= MaxTextOverlaps)
                    {
                        continue;
                    }

                    var entry = new Dictionary<string, object>
                    {
                        { "an_a", a.AnimationNumber },
                        { "an_b", b.AnimationNumber },
                        { "overlap_width", overlapWidth },
                        { "overlap_height", overlapHeight }
                    };
                    string textA = DisplayTextOf(a);
                    if (textA != null) entry["text_a"] = textA;
                    string textB = DisplayTextOf(b);
                    if (textB != null) entry["text_b"] = textB;
                    overlaps.Add(entry);
                }
            }
        }

        // ------------------------------------------------------------------
        // Object overlaps (Text vs foreground equipment)
        // ------------------------------------------------------------------

        private static void ComputeObjectOverlaps(
            IReadOnlyList<GraphicsPageObject> objects,
            out List<object> overlaps,
            out int overlapCount)
        {
            overlaps = new List<object>();
            overlapCount = 0;

            var texts = new List<GraphicsPageObject>();
            var foreground = new List<GraphicsPageObject>();
            foreach (GraphicsPageObject obj in objects)
            {
                if (obj == null) continue;
                if (!obj.X.HasValue || !obj.Y.HasValue || !obj.Width.HasValue || !obj.Height.HasValue) continue;
                if (obj.Width.Value <= 0 || obj.Height.Value <= 0) continue;

                string normalized = GraphicsAnimationCompatibility.NormalizeClass(obj.ObjectType);
                if (string.Equals(normalized, GraphicsAnimationCompatibility.ClassText, StringComparison.Ordinal))
                {
                    texts.Add(obj);
                }
                else if (IsObjectOverlapForeground(obj, normalized))
                {
                    foreground.Add(obj);
                }
            }

            if (texts.Count == 0 || foreground.Count == 0) return;

            foreach (GraphicsPageObject text in texts)
            {
                IntRect textRect = EffectiveBounds(text);
                foreach (GraphicsPageObject other in foreground)
                {
                    if (ReferenceEquals(text, other)) continue;

                    IntRect otherRect = BuilderBounds(other);
                    int overlapWidth = Math.Min(textRect.Right, otherRect.Right)
                        - Math.Max(textRect.X, otherRect.X);
                    int overlapHeight = Math.Min(textRect.Bottom, otherRect.Bottom)
                        - Math.Max(textRect.Y, otherRect.Y);
                    if (overlapWidth <= 1 || overlapHeight <= 1)
                    {
                        continue;
                    }

                    overlapCount++;
                    if (overlaps.Count >= MaxObjectOverlaps)
                    {
                        continue;
                    }

                    string normalizedOther = GraphicsAnimationCompatibility.NormalizeClass(other.ObjectType);
                    var entry = new Dictionary<string, object>
                    {
                        { "an_text", text.AnimationNumber },
                        { "an_other", other.AnimationNumber },
                        { "other_type", normalizedOther ?? other.ObjectType },
                        { "overlap_width", overlapWidth },
                        { "overlap_height", overlapHeight }
                    };
                    string displayText = DisplayTextOf(text);
                    if (displayText != null) entry["text"] = displayText;
                    overlaps.Add(entry);
                }
            }
        }

        /// <summary>
        /// Foreground equipment for object-overlap checks: library
        /// symbols/sets/genies, pipes, polylines, trends, bitmaps,
        /// groups, and unfilled/arc/pie CircleV2. Containers (SquareV3
        /// cards and flat buttons, filled CircleV2 faces) are excluded,
        /// which is exactly the deliberate-containment exclusion.
        /// </summary>
        private static bool IsObjectOverlapForeground(GraphicsPageObject obj, string normalized)
        {
            if (normalized == null) return false;

            if (string.Equals(normalized, GraphicsAnimationCompatibility.ClassSet, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassSymbol, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassGenie, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassPipe, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassPolyLineV2, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassTrend, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassBitmap, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassGroup, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(normalized, GraphicsAnimationCompatibility.ClassCircleV2, StringComparison.Ordinal))
            {
                if (obj.EllipseStyleCode.HasValue
                    && (obj.EllipseStyleCode.Value == 1 || obj.EllipseStyleCode.Value == 2))
                {
                    return true;
                }

                if (string.Equals(obj.EllipseStyle, "pie", StringComparison.Ordinal)
                    || string.Equals(obj.EllipseStyle, "arc", StringComparison.Ordinal))
                {
                    return true;
                }

                return obj.Filled.HasValue && !obj.Filled.Value;
            }

            return false;
        }

        // ------------------------------------------------------------------
        // Occupancy grid + per-card emptiness
        // ------------------------------------------------------------------

        private static double ComputeOccupancyCoverage(
            List<GraphicsPageObject> geometry, int canvasWidth, int canvasHeight)
        {
            int cols = (canvasWidth + OccupancyCellPx - 1) / OccupancyCellPx;
            int rows = (canvasHeight + OccupancyCellPx - 1) / OccupancyCellPx;
            int total = cols * rows;
            if (total <= 0) return 0.0;

            var covered = new bool[total];
            int coveredCount = 0;

            foreach (GraphicsPageObject obj in geometry)
            {
                IntRect rect = BuilderBounds(obj);
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                if (IsFullCanvasRect(rect, canvasWidth, canvasHeight)) continue;

                string normalized = GraphicsAnimationCompatibility.NormalizeClass(obj.ObjectType);
                // Large container cards are background, never foreground
                // occupancy (a cards-only page reports 0.0); vessel
                // SquareV3 rectangles with a fill level are equipment.
                if (IsLargeCard(normalized, rect) && obj.FillLevel == null) continue;

                int left = Math.Max(rect.X, 0);
                int top = Math.Max(rect.Y, 0);
                int right = Math.Min(rect.Right, canvasWidth);
                int bottom = Math.Min(rect.Bottom, canvasHeight);
                if (right <= left || bottom <= top) continue;

                int colStart = left / OccupancyCellPx;
                int colEnd = (right - 1) / OccupancyCellPx;
                int rowStart = top / OccupancyCellPx;
                int rowEnd = (bottom - 1) / OccupancyCellPx;
                for (int row = rowStart; row <= rowEnd; row++)
                {
                    for (int col = colStart; col <= colEnd; col++)
                    {
                        int index = row * cols + col;
                        if (!covered[index])
                        {
                            covered[index] = true;
                            coveredCount++;
                        }
                    }
                }
            }

            return Math.Round(100.0 * coveredCount / total, 1);
        }

        private static List<object> ComputeCardEmptiness(
            List<GraphicsPageObject> geometry, int? canvasWidth, int? canvasHeight)
        {
            var cards = new List<object>();

            foreach (GraphicsPageObject card in geometry)
            {
                string normalized = GraphicsAnimationCompatibility.NormalizeClass(card.ObjectType);
                IntRect cardRect = BuilderBounds(card);
                if (!IsLargeCard(normalized, cardRect)) continue;
                if (canvasWidth.HasValue && canvasHeight.HasValue
                    && IsFullCanvasRect(cardRect, canvasWidth.Value, canvasHeight.Value))
                {
                    continue;
                }

                int cols = (cardRect.Width + CardGridPx - 1) / CardGridPx;
                int rows = (cardRect.Height + CardGridPx - 1) / CardGridPx;
                int total = cols * rows;
                if (total <= 0) continue;

                var covered = new bool[total];
                int coveredCount = 0;
                foreach (GraphicsPageObject other in geometry)
                {
                    if (ReferenceEquals(other, card)) continue;

                    IntRect rect = BuilderBounds(other);
                    if (canvasWidth.HasValue && canvasHeight.HasValue
                        && IsFullCanvasRect(rect, canvasWidth.Value, canvasHeight.Value))
                    {
                        continue;
                    }

                    string otherNormalized = GraphicsAnimationCompatibility.NormalizeClass(other.ObjectType);
                    if (IsLargeCard(otherNormalized, rect) && other.FillLevel == null
                        && rect.Area > cardRect.Area
                        && rect.X <= cardRect.X && rect.Y <= cardRect.Y
                        && rect.Right >= cardRect.Right && rect.Bottom >= cardRect.Bottom)
                    {
                        continue;
                    }

                    int left = Math.Max(rect.X, cardRect.X);
                    int top = Math.Max(rect.Y, cardRect.Y);
                    int right = Math.Min(rect.Right, cardRect.Right);
                    int bottom = Math.Min(rect.Bottom, cardRect.Bottom);
                    if (right <= left || bottom <= top) continue;

                    int colStart = (left - cardRect.X) / CardGridPx;
                    int colEnd = (right - 1 - cardRect.X) / CardGridPx;
                    int rowStart = (top - cardRect.Y) / CardGridPx;
                    int rowEnd = (bottom - 1 - cardRect.Y) / CardGridPx;
                    for (int row = rowStart; row <= rowEnd; row++)
                    {
                        for (int col = colStart; col <= colEnd; col++)
                        {
                            int index = row * cols + col;
                            if (!covered[index])
                            {
                                covered[index] = true;
                                coveredCount++;
                            }
                        }
                    }
                }

                double emptyPct = Math.Round(100.0 * (total - coveredCount) / total, 1);
                cards.Add(new Dictionary<string, object>
                {
                    { "an", card.AnimationNumber },
                    { "x", cardRect.X },
                    { "y", cardRect.Y },
                    { "width", cardRect.Width },
                    { "height", cardRect.Height },
                    { "empty_area_pct", emptyPct }
                });
            }

            return cards;
        }

        private static bool IsLargeCard(string normalized, IntRect rect)
        {
            return string.Equals(normalized, GraphicsAnimationCompatibility.ClassSquareV3, StringComparison.Ordinal)
                && rect.Width >= CardMinWidth && rect.Height >= CardMinHeight;
        }

        private static bool IsFullCanvasRect(IntRect rect, int canvasWidth, int canvasHeight)
        {
            return rect.X <= 0 && rect.Y <= 0
                && rect.Right >= canvasWidth && rect.Bottom >= canvasHeight;
        }

        // ------------------------------------------------------------------
        // Pipe connectivity
        // ------------------------------------------------------------------

        private static List<object> ComputePipeEndpoints(IReadOnlyList<GraphicsPageObject> objects)
        {
            var unattached = new List<object>();

            foreach (GraphicsPageObject pipe in objects)
            {
                if (pipe == null || pipe.Points == null || pipe.Points.Count < 2) continue;
                string normalized = GraphicsAnimationCompatibility.NormalizeClass(pipe.ObjectType);
                if (!string.Equals(normalized, GraphicsAnimationCompatibility.ClassPipe, StringComparison.Ordinal))
                {
                    continue;
                }

                PidPoint start = pipe.Points[0];
                PidPoint end = pipe.Points[pipe.Points.Count - 1];
                if (start == null || end == null) continue;

                AddUnattachedIfNeeded(unattached, pipe, "start", start, objects);
                AddUnattachedIfNeeded(unattached, pipe, "end", end, objects);
            }

            return unattached;
        }

        private static void AddUnattachedIfNeeded(
            List<object> unattached,
            GraphicsPageObject pipe,
            string endpoint,
            PidPoint point,
            IReadOnlyList<GraphicsPageObject> objects)
        {
            double nearest;
            bool found = TryNearestAttachmentDistance(point.X, point.Y, pipe, objects, out nearest);
            if (found && nearest <= PipeAttachTolerancePx) return;

            var entry = new Dictionary<string, object>
            {
                { "an", pipe.AnimationNumber },
                { "endpoint", endpoint },
                { "x", point.X },
                { "y", point.Y }
            };
            if (found)
            {
                entry["nearest_distance_px"] = Math.Round(nearest, 1);
            }

            unattached.Add(entry);
        }

        private static bool TryNearestAttachmentDistance(
            int px,
            int py,
            GraphicsPageObject self,
            IReadOnlyList<GraphicsPageObject> objects,
            out double nearest)
        {
            nearest = double.MaxValue;
            bool found = false;

            foreach (GraphicsPageObject other in objects)
            {
                if (other == null || ReferenceEquals(other, self)) continue;

                string normalized = GraphicsAnimationCompatibility.NormalizeClass(other.ObjectType);
                if (!IsPipeAttachmentTarget(other, normalized)) continue;

                if (other.X.HasValue && other.Y.HasValue && other.Width.HasValue && other.Height.HasValue)
                {
                    double distance = DistanceToRect(px, py, BuilderBounds(other));
                    if (distance < nearest)
                    {
                        nearest = distance;
                        found = true;
                    }
                }

                if (string.Equals(normalized, GraphicsAnimationCompatibility.ClassPipe, StringComparison.Ordinal)
                    && other.Points != null && other.Points.Count >= 2)
                {
                    for (int i = 0; i + 1 < other.Points.Count; i++)
                    {
                        PidPoint a = other.Points[i];
                        PidPoint b = other.Points[i + 1];
                        if (a == null || b == null) continue;

                        double distance = DistanceToSegment(px, py, a.X, a.Y, b.X, b.Y);
                        if (distance < nearest)
                        {
                            nearest = distance;
                            found = true;
                        }
                    }
                }
            }

            return found;
        }

        /// <summary>
        /// Pipe-attachment targets: sets, symbols, genies, polylines,
        /// circles, other pipes, and vessel/small SquareV3 equipment —
        /// never large container cards (which would attach everything).
        /// </summary>
        private static bool IsPipeAttachmentTarget(GraphicsPageObject obj, string normalized)
        {
            if (normalized == null) return false;

            if (string.Equals(normalized, GraphicsAnimationCompatibility.ClassSet, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassSymbol, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassGenie, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassPolyLineV2, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassCircleV2, StringComparison.Ordinal)
                || string.Equals(normalized, GraphicsAnimationCompatibility.ClassPipe, StringComparison.Ordinal))
            {
                return true;
            }

            if (string.Equals(normalized, GraphicsAnimationCompatibility.ClassSquareV3, StringComparison.Ordinal))
            {
                if (obj.FillLevel != null) return true;
                if (!obj.Width.HasValue || !obj.Height.HasValue) return true;
                return !(obj.Width.Value >= CardMinWidth && obj.Height.Value >= CardMinHeight);
            }

            return false;
        }

        private static double DistanceToRect(int px, int py, IntRect rect)
        {
            int clampedX = Math.Max(rect.X, Math.Min(px, rect.Right));
            int clampedY = Math.Max(rect.Y, Math.Min(py, rect.Bottom));
            double dx = px - clampedX;
            double dy = py - clampedY;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static double DistanceToSegment(int px, int py, int ax, int ay, int bx, int by)
        {
            double segmentX = bx - ax;
            double segmentY = by - ay;
            double lengthSquared = segmentX * segmentX + segmentY * segmentY;
            double t = 0.0;
            if (lengthSquared > 0)
            {
                t = ((px - ax) * segmentX + (py - ay) * segmentY) / lengthSquared;
                t = Math.Max(0.0, Math.Min(1.0, t));
            }

            double nearestX = ax + t * segmentX;
            double nearestY = ay + t * segmentY;
            double dx = px - nearestX;
            double dy = py - nearestY;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        // ------------------------------------------------------------------
        // Off-palette colours
        // ------------------------------------------------------------------

        private static List<object> ComputeOffPaletteColors(
            IReadOnlyList<GraphicsPageObject> objects,
            PageAppearanceInfo pageAppearance,
            out string activeTheme)
        {
            string backgroundHex = pageAppearance != null
                && pageAppearance.BackgroundColor != null
                && !pageAppearance.BackgroundColor.IsPalette
                ? pageAppearance.BackgroundColor.Hex
                : null;
            activeTheme = ThemeCatalog.InferThemeFromBackground(backgroundHex);

            ThemeDefinition active;
            ThemeCatalog.TryGetTheme(activeTheme, out active);

            var usageByHex = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
            foreach (GraphicsPageObject obj in objects)
            {
                if (obj == null) continue;

                RecordColorUsage(usageByHex, obj.FillColorValue, obj.AnimationNumber);
                RecordColorUsage(usageByHex, obj.LineColorValue, obj.AnimationNumber);
                RecordColorUsage(usageByHex, obj.TextColorValue, obj.AnimationNumber);
                if (obj.FillLevel != null)
                {
                    RecordColorUsage(usageByHex, obj.FillLevel.BackgroundColor, obj.AnimationNumber);
                }

                if (obj.Trend != null && obj.Trend.Pens != null)
                {
                    foreach (TrendPen pen in obj.Trend.Pens)
                    {
                        if (pen != null) RecordColorUsage(usageByHex, pen.Color, obj.AnimationNumber);
                    }
                }
            }

            var hexes = new List<string>(usageByHex.Keys);
            hexes.Sort(StringComparer.Ordinal);

            var offPalette = new List<object>();
            foreach (string hex in hexes)
            {
                if (active != null && active.ContainsColor(hex)) continue;

                string inOtherTheme = null;
                foreach (string candidate in ThemeCatalog.ThemeNamesContaining(hex))
                {
                    if (!string.Equals(candidate, activeTheme, StringComparison.OrdinalIgnoreCase))
                    {
                        inOtherTheme = candidate;
                        break;
                    }
                }

                var animationNumbers = new List<object>();
                foreach (int an in usageByHex[hex]) animationNumbers.Add(an);

                offPalette.Add(new Dictionary<string, object>
                {
                    { "hex", hex },
                    { "in_other_theme", inOtherTheme },
                    { "animation_numbers", animationNumbers }
                });
            }

            return offPalette;
        }

        private static void RecordColorUsage(
            Dictionary<string, SortedSet<int>> usageByHex, GraphicsColorValue color, int animationNumber)
        {
            if (color == null || color.IsPalette) return;

            RecordHexUsage(usageByHex, color.Hex, animationNumber);
            if (color.IsFlashing) RecordHexUsage(usageByHex, color.FlashHex, animationNumber);
        }

        private static void RecordHexUsage(
            Dictionary<string, SortedSet<int>> usageByHex, string hex, int animationNumber)
        {
            if (hex == null) return;

            SortedSet<int> numbers;
            if (!usageByHex.TryGetValue(hex, out numbers))
            {
                numbers = new SortedSet<int>();
                usageByHex[hex] = numbers;
            }

            numbers.Add(animationNumber);
        }

        // ------------------------------------------------------------------
        // WCAG contrast
        // ------------------------------------------------------------------

        private static List<object> ComputeContrastIssues(
            IReadOnlyList<GraphicsPageObject> objects, PageAppearanceInfo pageAppearance)
        {
            var issues = new List<object>();
            double minRequired = ThemeCatalog.MinTextContrast;

            foreach (GraphicsPageObject obj in objects)
            {
                if (obj == null) continue;
                string normalized = GraphicsAnimationCompatibility.NormalizeClass(obj.ObjectType);
                if (!string.Equals(normalized, GraphicsAnimationCompatibility.ClassText, StringComparison.Ordinal)) continue;
                if (!obj.X.HasValue || !obj.Y.HasValue || !obj.Width.HasValue || !obj.Height.HasValue) continue;
                if (obj.TextColorValue == null || obj.TextColorValue.IsPalette || obj.TextColorValue.Hex == null) continue;

                IntRect rect = EffectiveBounds(obj);
                double centerX = rect.X + rect.Width / 2.0;
                double centerY = rect.Y + rect.Height / 2.0;

                GraphicsColorValue background = FindEffectiveBackground(objects, obj, centerX, centerY);
                if (background == null && pageAppearance != null)
                {
                    background = pageAppearance.BackgroundColor;
                }

                if (background == null || background.IsPalette || background.Hex == null) continue;

                string textHex = obj.TextColorValue.Hex;
                AddContrastIssueIfNeeded(issues, obj, textHex, background.Hex, false, minRequired);
                if (background.IsFlashing && background.FlashHex != null)
                {
                    AddContrastIssueIfNeeded(issues, obj, textHex, background.FlashHex, true, minRequired);
                }
            }

            return issues;
        }

        private static void AddContrastIssueIfNeeded(
            List<object> issues,
            GraphicsPageObject textObj,
            string textHex,
            string backgroundHex,
            bool isFlash,
            double minRequired)
        {
            double ratio = ThemeCatalog.ComputeContrastRatio(textHex, backgroundHex);
            if (ratio >= minRequired) return;

            var entry = new Dictionary<string, object>
            {
                { "an", textObj.AnimationNumber },
                { "text_color", textHex },
                { "background_color", backgroundHex },
                { "contrast_ratio", Math.Round(ratio, 2) },
                { "min_required", minRequired }
            };
            string text = DisplayTextOf(textObj);
            if (text != null) entry["text"] = text;
            if (isFlash) entry["flash"] = true;
            issues.Add(entry);
        }

        /// <summary>
        /// Effective background colour for a point: the smallest filled
        /// SquareV3/CircleV2 with a TrueColor fill enclosing it.
        /// </summary>
        private static GraphicsColorValue FindEffectiveBackground(
            IReadOnlyList<GraphicsPageObject> objects,
            GraphicsPageObject self,
            double centerX,
            double centerY)
        {
            GraphicsColorValue best = null;
            long bestArea = long.MaxValue;

            foreach (GraphicsPageObject candidate in objects)
            {
                if (candidate == null || ReferenceEquals(candidate, self)) continue;

                string normalized = GraphicsAnimationCompatibility.NormalizeClass(candidate.ObjectType);
                if (!string.Equals(normalized, GraphicsAnimationCompatibility.ClassSquareV3, StringComparison.Ordinal)
                    && !string.Equals(normalized, GraphicsAnimationCompatibility.ClassCircleV2, StringComparison.Ordinal))
                {
                    continue;
                }

                if (candidate.FillColorValue == null || candidate.FillColorValue.IsPalette
                    || candidate.FillColorValue.Hex == null)
                {
                    continue;
                }

                if (candidate.Filled.HasValue && !candidate.Filled.Value) continue;
                if (!candidate.X.HasValue || !candidate.Y.HasValue
                    || !candidate.Width.HasValue || !candidate.Height.HasValue)
                {
                    continue;
                }

                IntRect rect = BuilderBounds(candidate);
                if (rect.Width <= 0 || rect.Height <= 0) continue;
                if (centerX < rect.X || centerX > rect.Right || centerY < rect.Y || centerY > rect.Bottom) continue;
                if (rect.Area >= bestArea) continue;

                bestArea = rect.Area;
                best = candidate.FillColorValue;
            }

            return best;
        }

        // ------------------------------------------------------------------
        // Bounds helpers
        // ------------------------------------------------------------------

        private static IntRect BuilderBounds(GraphicsPageObject obj)
        {
            return new IntRect(obj.X.Value, obj.Y.Value, obj.Width.Value, obj.Height.Value);
        }

        /// <summary>
        /// Glyph-aware bounds for Text objects with a known font size
        /// and non-empty text: height ceil(fontSize*1.35) min 12, width
        /// ceil(chars*fontSize*0.62) min 16, never exceeding the Builder
        /// box, offset for center/right justification. Everything else
        /// (including font-less V3.3 read-backs) keeps exact Builder
        /// bounds. Used only for overlap checks; out-of-bounds/clipped
        /// detection always uses <see cref="BuilderBounds"/>.
        /// </summary>
        private static IntRect EffectiveBounds(GraphicsPageObject obj)
        {
            IntRect builder = BuilderBounds(obj);

            string normalized = GraphicsAnimationCompatibility.NormalizeClass(obj.ObjectType);
            if (!string.Equals(normalized, GraphicsAnimationCompatibility.ClassText, StringComparison.Ordinal))
            {
                return builder;
            }

            if (!obj.TextFontSize.HasValue || obj.TextFontSize.Value <= 0) return builder;

            string glyphText = GlyphTextOf(obj);
            if (string.IsNullOrEmpty(glyphText)) return builder;

            int fontSize = obj.TextFontSize.Value;
            int glyphHeight = Math.Max(12, (int)Math.Ceiling(fontSize * 1.35));
            int glyphWidth = Math.Max(16, (int)Math.Ceiling(glyphText.Length * fontSize * 0.62));
            int effectiveWidth = Math.Min(glyphWidth, builder.Width);
            int effectiveHeight = Math.Min(glyphHeight, builder.Height);

            int x = builder.X;
            int justification = obj.TextJustification ?? 0;
            if (effectiveWidth < builder.Width)
            {
                if (justification == 2)
                {
                    x += (builder.Width - effectiveWidth) / 2;
                }
                else if (justification == 1)
                {
                    x += builder.Width - effectiveWidth;
                }
            }

            return new IntRect(x, builder.Y, effectiveWidth, effectiveHeight);
        }

        private static string GlyphTextOf(GraphicsPageObject obj)
        {
            if (!string.IsNullOrEmpty(obj.Text)) return obj.Text;

            if (obj.DisplayValue != null && obj.DisplayValue.Values != null)
            {
                foreach (string value in obj.DisplayValue.Values)
                {
                    if (!string.IsNullOrEmpty(value)) return value;
                }
            }

            if (obj.DisplayStates != null && obj.DisplayStates.States != null)
            {
                foreach (DisplayStateEntry state in obj.DisplayStates.States)
                {
                    if (state != null && !string.IsNullOrEmpty(state.Text)) return state.Text;
                }
            }

            return obj.DisplayFormat;
        }

        private static bool IsDeliberatelyCenteredInside(GraphicsPageObject text, GraphicsPageObject button)
        {
            int tx = text.X.Value;
            int ty = text.Y.Value;
            int tw = text.Width.Value;
            int th = text.Height.Value;
            int bx = button.X.Value;
            int by = button.Y.Value;
            int bw = button.Width.Value;
            int bh = button.Height.Value;

            bool fullyInside = tx >= bx && ty >= by
                && tx + tw <= bx + bw && ty + th <= by + bh;
            bool largerButton = bw >= tw && bh >= th && (bw > tw || bh > th);
            if (!fullyInside || !largerButton)
            {
                return false;
            }

            double textCenterX = tx + tw / 2.0;
            double textCenterY = ty + th / 2.0;
            double buttonCenterX = bx + bw / 2.0;
            double buttonCenterY = by + bh / 2.0;
            double toleranceX = Math.Max(2.0, bw * 0.25);
            double toleranceY = Math.Max(2.0, bh * 0.25);
            return Math.Abs(textCenterX - buttonCenterX) <= toleranceX
                && Math.Abs(textCenterY - buttonCenterY) <= toleranceY;
        }

        private static string DisplayTextOf(GraphicsPageObject obj)
        {
            if (obj.Button != null && obj.Button.Text != null)
            {
                return obj.Button.Text;
            }

            return obj.Text;
        }
    }
}
