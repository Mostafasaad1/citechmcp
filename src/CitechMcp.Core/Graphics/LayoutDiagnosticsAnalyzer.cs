using System;
using System.Collections.Generic;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Pure deterministic layout diagnostics for
    /// <c>inspect_graphics_page</c> (ticket #59, ADR-0022): consumes
    /// already-read object geometry and page appearance, performs zero
    /// COM calls and zero I/O. Always reports object count, content
    /// bounds, and text overlaps; canvas-relative fields are emitted
    /// only when the page appearance carries positive dimensions.
    /// Text overlap detection targets only Text-vs-Text collisions and
    /// Text-vs-Button collisions where the Text is not deliberately
    /// centered inside a larger Button; Text inside SquareV3/CircleV2
    /// cards is deliberate layering and is never reported.
    /// </summary>
    public static class LayoutDiagnosticsAnalyzer
    {
        public const int MaxTextOverlaps = 50;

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

            if (pageAppearance != null
                && pageAppearance.Width.HasValue && pageAppearance.Width.Value > 0
                && pageAppearance.Height.HasValue && pageAppearance.Height.Value > 0)
            {
                int canvasWidth = pageAppearance.Width.Value;
                int canvasHeight = pageAppearance.Height.Value;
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
            }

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

                    int overlapWidth = Math.Min(a.X.Value + a.Width.Value, b.X.Value + b.Width.Value)
                        - Math.Max(a.X.Value, b.X.Value);
                    int overlapHeight = Math.Min(a.Y.Value + a.Height.Value, b.Y.Value + b.Height.Value)
                        - Math.Max(a.Y.Value, b.Y.Value);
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
