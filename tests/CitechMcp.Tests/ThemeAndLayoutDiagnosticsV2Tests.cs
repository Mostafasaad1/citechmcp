using System;
using System.Collections.Generic;
using System.Linq;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Server;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Issue #64 (V3.4): machine-readable theme.json / ThemeCatalog and
    /// honest LayoutDiagnosticsAnalyzer v2. Strictly offline — pure
    /// Core math over hand-built GraphicsPageObject DTOs, no COM, no I/O
    /// beyond the embedded theme resource. Tool count stays 55.
    /// </summary>
    public sealed class ThemeCatalogTests
    {
        [Fact]
        public void LoadsThreeThemesWithDefaultDarkAndWcagMinimums()
        {
            Assert.Equal(3, ThemeCatalog.AllThemes.Count);
            string[] names = ThemeCatalog.AllThemes.Select(t => t.Name).ToArray();
            Assert.Contains("isa101_dark", names);
            Assert.Contains("isa101_light", names);
            Assert.Contains("vivid_dark", names);
            Assert.Equal("isa101_dark", ThemeCatalog.DefaultThemeName);
            Assert.Equal("3.4", ThemeCatalog.Version);
            Assert.Equal(4.5, ThemeCatalog.MinTextContrast);
            Assert.Equal(3.0, ThemeCatalog.MinGraphicsContrast);

            ThemeDefinition dark;
            Assert.True(ThemeCatalog.TryGetTheme("isa101_dark", out dark));
            Assert.Equal("#0F172A", dark.CanvasHex);
            Assert.Equal("#1E293B", dark.CardHex);
            Assert.Equal(16, dark.AllHexColors.Count);
            Assert.Equal(dark.AllHexColors.Count,
                dark.AllHexColors.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }

        [Fact]
        public void ThemeTokensMatchPrescribedPalettes()
        {
            ThemeDefinition dark;
            Assert.True(ThemeCatalog.TryGetTheme("isa101_dark", out dark));
            Assert.Equal("#0F172A", dark.Tokens["canvas"]);
            Assert.Equal("#1E293B", dark.Tokens["card"]);
            Assert.Equal("#263348", dark.Tokens["card_elevated"]);
            Assert.Equal("#334155", dark.Tokens["border"]);
            Assert.Equal("#475569", dark.Tokens["button_border"]);
            Assert.Equal("#F8FAFC", dark.Tokens["text_primary"]);
            Assert.Equal("#94A3B8", dark.Tokens["text_muted"]);
            Assert.Equal("#0F172A", dark.Tokens["text_on_warning"]);
            Assert.Equal("#F8FAFC", dark.Tokens["text_on_alarm_high"]);
            Assert.Equal("#475569", dark.Tokens["equipment_stopped"]);
            Assert.Equal("#E2E8F0", dark.Tokens["equipment_running"]);
            Assert.Equal("#0E7490", dark.Tokens["fluid_normal"]);
            Assert.Equal("#334155", dark.Tokens["gauge_band_normal"]);
            Assert.Equal("#475569", dark.Tokens["gauge_band_warn"]);
            Assert.Equal("#F59E0B", dark.Tokens["alarm_medium"]);
            Assert.Equal("#38BDF8", dark.Tokens["alarm_low"]);
            Assert.Equal("#FACC15", dark.Tokens["alarm_unack_flash"]);
            Assert.Equal("#C084FC", dark.Tokens["quality_bad"]);
            Assert.Equal("#38BDF8", dark.Tokens["pen_1"]);
            Assert.Equal("#C084FC", dark.Tokens["pen_2"]);
            Assert.Equal("#94A3B8", dark.Tokens["pen_3"]);
            Assert.Equal("#F472B6", dark.Tokens["pen_4"]);

            ThemeDefinition light;
            Assert.True(ThemeCatalog.TryGetTheme("isa101_light", out light));
            Assert.Equal("#D4D8DC", light.CanvasHex);
            Assert.Equal("#E5E9EC", light.CardHex);
            Assert.Equal("#F1F4F6", light.Tokens["card_elevated"]);
            Assert.Equal("#9AA3AB", light.Tokens["border"]);
            Assert.Equal("#7B8794", light.Tokens["button_border"]);
            Assert.Equal("#1E293B", light.Tokens["text_primary"]);
            Assert.Equal("#475569", light.Tokens["text_muted"]);
            Assert.Equal("#0F172A", light.Tokens["text_on_warning"]);
            Assert.Equal("#F8FAFC", light.Tokens["text_on_alarm_high"]);
            Assert.Equal("#64748B", light.Tokens["equipment_stopped"]);
            Assert.Equal("#FFFFFF", light.Tokens["equipment_running"]);
            Assert.Equal("#0E7490", light.Tokens["fluid_normal"]);
            Assert.Equal("#DC2626", light.Tokens["alarm_high"]);
            Assert.Equal("#D97706", light.Tokens["alarm_medium"]);
            Assert.Equal("#0284C7", light.Tokens["alarm_low"]);
            Assert.Equal("#9333EA", light.Tokens["quality_bad"]);
            Assert.Equal("#0284C7", light.Tokens["pen_1"]);
            Assert.Equal("#7C3AED", light.Tokens["pen_2"]);
            Assert.Equal("#DB2777", light.Tokens["pen_4"]);

            ThemeDefinition vivid;
            Assert.True(ThemeCatalog.TryGetTheme("vivid_dark", out vivid));
            Assert.Equal("#0F172A", vivid.CanvasHex);
            Assert.Equal("#1E293B", vivid.CardHex);
            Assert.Equal("#F8FAFC", vivid.Tokens["text_primary"]);
            Assert.Equal("#94A3B8", vivid.Tokens["text_muted"]);
            Assert.Equal("#64748B", vivid.Tokens["equipment_stopped"]);
            Assert.Equal("#22C55E", vivid.Tokens["equipment_running"]);
            Assert.Equal("#06B6D4", vivid.Tokens["fluid_normal"]);
            Assert.Equal("#38BDF8", vivid.Tokens["accent_interactive"]);
            Assert.Equal("#F59E0B", vivid.Tokens["alarm_medium"]);
            Assert.Equal("#06B6D4", vivid.Tokens["pen_1"]);
            Assert.Equal("#F59E0B", vivid.Tokens["pen_2"]);
            Assert.Equal("#A78BFA", vivid.Tokens["pen_3"]);
            Assert.Equal("#38BDF8", vivid.Tokens["pen_4"]);
        }

        [Fact]
        public void EveryThemeTextPairSatisfiesWcag45()
        {
            foreach (ThemeDefinition theme in ThemeCatalog.AllThemes)
            {
                AssertContrastAtLeast(theme, "text_primary", "canvas");
                AssertContrastAtLeast(theme, "text_primary", "card");
                AssertContrastAtLeast(theme, "text_primary", "card_elevated");
                AssertContrastAtLeast(theme, "text_muted", "canvas");
                AssertContrastAtLeast(theme, "text_muted", "card");
                AssertContrastAtLeast(theme, "text_muted", "card_elevated");
                AssertContrastAtLeast(theme, "text_on_warning", "alarm_medium");
                AssertContrastAtLeast(theme, "text_on_warning", "alarm_unack_flash");
                AssertContrastAtLeast(theme, "text_on_alarm_high", "alarm_high");
            }
        }

        private static void AssertContrastAtLeast(ThemeDefinition theme, string textToken, string backgroundToken)
        {
            string textHex = theme.Tokens[textToken];
            string backgroundHex = theme.Tokens[backgroundToken];
            double ratio = ThemeCatalog.ComputeContrastRatio(textHex, backgroundHex);
            Assert.True(ratio >= 4.5,
                theme.Name + ": " + textToken + " " + textHex + " on " + backgroundToken + " " + backgroundHex
                + " is " + Math.Round(ratio, 2) + ":1, below WCAG 4.5:1.");
        }

        [Fact]
        public void ComputeContrastRatioMatchesKnownWcagValues()
        {
            Assert.Equal(21.0, Math.Round(ThemeCatalog.ComputeContrastRatio("#000000", "#FFFFFF"), 2));
            Assert.Equal(1.0, Math.Round(ThemeCatalog.ComputeContrastRatio("#0F172A", "#0F172A"), 2));
            // White on unack-flash yellow is the classic unreadable alarm pill.
            Assert.Equal(1.53, Math.Round(ThemeCatalog.ComputeContrastRatio("#FFFFFF", "#FACC15"), 2));
            Assert.Equal(1.46, Math.Round(ThemeCatalog.ComputeContrastRatio("#F8FAFC", "#FACC15"), 2));
            // Dark navy on the same yellow passes easily.
            Assert.True(ThemeCatalog.ComputeContrastRatio("#0F172A", "#FACC15") >= 4.5);
            // Ratio is symmetric.
            double ab = ThemeCatalog.ComputeContrastRatio("#F8FAFC", "#1E293B");
            double ba = ThemeCatalog.ComputeContrastRatio("#1E293B", "#F8FAFC");
            Assert.Equal(ab, ba, 10);
        }

        [Fact]
        public void InferThemeFromBackgroundCases()
        {
            Assert.Equal("isa101_light", ThemeCatalog.InferThemeFromBackground("#D4D8DC"));
            Assert.Equal("isa101_light", ThemeCatalog.InferThemeFromBackground("#E5E9EC"));
            Assert.Equal("isa101_light", ThemeCatalog.InferThemeFromBackground("#FFFFFF"));
            Assert.Equal("isa101_dark", ThemeCatalog.InferThemeFromBackground("#0F172A"));
            Assert.Equal("isa101_dark", ThemeCatalog.InferThemeFromBackground("#1E293B"));
            Assert.Equal("isa101_dark", ThemeCatalog.InferThemeFromBackground("#000000"));
            Assert.Equal("isa101_dark", ThemeCatalog.InferThemeFromBackground(null));
            Assert.Equal("isa101_dark", ThemeCatalog.InferThemeFromBackground(""));
            Assert.Equal("isa101_dark", ThemeCatalog.InferThemeFromBackground("not-a-colour"));
        }

        [Fact]
        public void ColorMembershipQueries()
        {
            Assert.True(ThemeCatalog.IsColorInAnyTheme("#22C55E"));
            Assert.True(ThemeCatalog.IsColorInAnyTheme("#22c55e"));
            Assert.True(ThemeCatalog.IsColorInTheme("vivid_dark", "#22C55E"));
            Assert.False(ThemeCatalog.IsColorInTheme("isa101_dark", "#22C55E"));
            Assert.True(ThemeCatalog.IsColorInTheme("isa101_dark", "#0F172A"));
            Assert.False(ThemeCatalog.IsColorInAnyTheme("#123456"));
            Assert.False(ThemeCatalog.IsColorInTheme("no_such_theme", "#0F172A"));

            ThemeDefinition theme;
            Assert.True(ThemeCatalog.TryGetTheme("ISA101_DARK", out theme));
            Assert.Equal("isa101_dark", theme.Name);
            Assert.False(ThemeCatalog.TryGetTheme("no_such_theme", out theme));
            Assert.Null(theme);

            string containing;
            Assert.True(ThemeCatalog.TryFindThemeContaining("#22C55E", out containing));
            Assert.Equal("vivid_dark", containing);
            Assert.False(ThemeCatalog.TryFindThemeContaining("#123456", out containing));
            Assert.Null(containing);
        }

        [Fact]
        public void GuideCatalogExposesThemeJsonAsJsonResource()
        {
            Assert.Equal(7, GuideCatalog.All.Count);
            GuideDefinition guide;
            Assert.True(GuideCatalog.TryGetByUri("citech://guides/theme.json", out guide));
            Assert.Equal("theme.json", guide.Slug);
            Assert.Equal("application/json", guide.MimeType);

            string content = guide.GetContent();
            Assert.Contains("isa101_dark", content);
            Assert.Contains("isa101_light", content);
            Assert.Contains("vivid_dark", content);
            Assert.Contains("\"default_theme\"", content);
        }

        [Fact]
        public void ToolCountStays57()
        {
            Assert.Equal(66, ProductionComposition.CreateRegistry().Definitions.Count);
        }
    }

    /// <summary>
    /// Issue #64: honest LayoutDiagnosticsAnalyzer v2 upgrades on top of
    /// the preserved V3.3 keys (covered by V33CoreFeaturesTests).
    /// </summary>
    public sealed class LayoutDiagnosticsAnalyzerV2Tests
    {
        private static GraphicsPageObject Obj(int an, string type, int? x, int? y, int? w, int? h)
        {
            return new GraphicsPageObject
            {
                AnimationNumber = an,
                ObjectType = type,
                X = x,
                Y = y,
                Width = w,
                Height = h
            };
        }

        private static GraphicsPageObject TextObj(int an, int x, int y, int w, int h, string text, int? fontSize = null)
        {
            GraphicsPageObject obj = Obj(an, "Text", x, y, w, h);
            obj.Text = text;
            obj.TextFontSize = fontSize;
            return obj;
        }

        private static PageAppearanceInfo Appearance(int? w, int? h, string backgroundHex = null)
        {
            var appearance = new PageAppearanceInfo { Width = w, Height = h };
            if (backgroundHex != null)
            {
                appearance.BackgroundColor = GraphicsColorValue.FromHex(backgroundHex);
            }

            return appearance;
        }

        private static List<object> Rows(object value)
        {
            return ((List<object>)value).ToList();
        }

        private static List<Dictionary<string, object>> DictRows(object value)
        {
            return Rows(value).Cast<Dictionary<string, object>>().ToList();
        }

        private static GraphicsPageObject FilledSquare(int an, int x, int y, int w, int h, string fillHex)
        {
            GraphicsPageObject obj = Obj(an, "SquareV3", x, y, w, h);
            obj.FillColorValue = GraphicsColorValue.FromHex(fillHex);
            return obj;
        }

        [Fact]
        public void DiagnosticsKeepAllV33KeysAndAddV2Keys()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 0, 0, 1920, 1080),
                TextObj(2, 100, 100, 200, 30, "Title")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#0F172A"));

            Assert.Equal(2, diag["object_count"]);
            Assert.True(diag.ContainsKey("content_bounds"));
            Assert.True(diag.ContainsKey("text_overlaps"));
            Assert.True(diag.ContainsKey("text_overlap_count"));
            Assert.Equal(1920, diag["canvas_width"]);
            Assert.Equal(1080, diag["canvas_height"]);
            Assert.Equal(100.0, diag["canvas_coverage_pct"]);
            Assert.True(diag.ContainsKey("out_of_bounds"));
            Assert.True(diag.ContainsKey("clipped_objects"));

            Assert.True(diag.ContainsKey("object_overlaps"));
            Assert.Equal(0, diag["object_overlap_count"]);
            Assert.True(diag.ContainsKey("occupancy_coverage_pct"));
            Assert.True(diag.ContainsKey("card_emptiness"));
            Assert.True(diag.ContainsKey("pipe_endpoints_unattached"));
            Assert.True(diag.ContainsKey("off_palette_colors"));
            Assert.True(diag.ContainsKey("contrast_issues"));
            Assert.Equal("isa101_dark", diag["active_theme"]);
        }

        [Fact]
        public void PumpSymbolSetOverHeaderTextIsCaughtInObjectOverlaps()
        {
            var objects = new List<GraphicsPageObject>
            {
                FilledSquare(1, 80, 64, 480, 140, "#1E293B"),
                TextObj(2, 100, 100, 220, 30, "Pump P-101"),
                Obj(5, "Set", 150, 80, 180, 90)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);
            List<Dictionary<string, object>> overlaps = DictRows(diag["object_overlaps"]);

            Assert.Equal(0, diag["text_overlap_count"]);
            Assert.Equal(1, diag["object_overlap_count"]);
            Dictionary<string, object> entry = Assert.Single(overlaps);
            Assert.Equal(2, entry["an_text"]);
            Assert.Equal(5, entry["an_other"]);
            Assert.Equal("Set", entry["other_type"]);
            Assert.Equal("Pump P-101", entry["text"]);
            Assert.True((int)entry["overlap_width"] > 1);
            Assert.True((int)entry["overlap_height"] > 1);
        }

        [Fact]
        public void ArcOverLevelLabelIsCaught()
        {
            GraphicsPageObject arc = Obj(3, "CircleV2", 500, 80, 220, 220);
            arc.EllipseStyleCode = 2;
            var objects = new List<GraphicsPageObject>
            {
                arc,
                TextObj(4, 560, 100, 140, 30, "LEVEL")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);
            List<Dictionary<string, object>> overlaps = DictRows(diag["object_overlaps"]);

            Assert.Equal(1, diag["object_overlap_count"]);
            Dictionary<string, object> entry = Assert.Single(overlaps);
            Assert.Equal(4, entry["an_text"]);
            Assert.Equal(3, entry["an_other"]);
            Assert.Equal("CircleV2", entry["other_type"]);
        }

        [Fact]
        public void UnfilledCircleOverTextIsCaught()
        {
            GraphicsPageObject circle = Obj(3, "CircleV2", 500, 80, 220, 220);
            circle.Filled = false;
            var objects = new List<GraphicsPageObject>
            {
                circle,
                TextObj(4, 560, 100, 140, 30, "LEVEL")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);

            Assert.Equal(1, diag["object_overlap_count"]);
        }

        [Fact]
        public void TextInsideCardAndFilledCircleIsNotAnObjectOverlap()
        {
            GraphicsPageObject filledCircle = Obj(2, "CircleV2", 500, 0, 300, 300);
            filledCircle.Filled = true;
            filledCircle.FillColorValue = GraphicsColorValue.FromHex("#1E293B");
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 0, 0, 400, 300),
                filledCircle,
                TextObj(3, 50, 50, 200, 30, "CardLabel"),
                TextObj(4, 550, 50, 200, 30, "GaugeLabel")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Appearance(1920, 1080));

            Assert.Equal(0, diag["object_overlap_count"]);
            Assert.Empty(DictRows(diag["object_overlaps"]));
        }

        [Fact]
        public void TightLabelToUnitGapWithInflatedBuilderBoxIsNotFlagged()
        {
            // "LEVEL" at 14pt is ~44px of glyphs inside an inflated 200px
            // Builder box; the unit starts 6px after the glyph end (150 vs
            // glyph right edge 144) — tight but honest, no overlap.
            var objects = new List<GraphicsPageObject>
            {
                TextObj(1, 100, 100, 200, 30, "LEVEL", 14),
                TextObj(2, 150, 100, 40, 30, "m", 14)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);

            Assert.Equal(0, diag["text_overlap_count"]);
            Assert.Equal(0, diag["object_overlap_count"]);
        }

        [Fact]
        public void ReallyOverlappingGlyphsAreFlaggedDespiteGlyphSizing()
        {
            // Unit starts at 120, inside the "LEVEL" glyph box (100..144).
            var objects = new List<GraphicsPageObject>
            {
                TextObj(1, 100, 100, 200, 30, "LEVEL", 14),
                TextObj(2, 120, 100, 40, 30, "m", 14)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);

            Assert.Equal(1, diag["text_overlap_count"]);
        }

        [Fact]
        public void ClippedDetectionStillUsesExactBuilderBounds()
        {
            // Glyphs ("Hi" at 12pt) would fit, but the Builder box runs
            // past the canvas edge — clipped must use the Builder box.
            var objects = new List<GraphicsPageObject>
            {
                TextObj(1, 950, 100, 200, 30, "Hi", 12)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Appearance(1000, 500));
            List<Dictionary<string, object>> clipped = DictRows(diag["clipped_objects"]);

            Dictionary<string, object> entry = Assert.Single(clipped);
            Assert.Equal(1, entry["an"]);
            Assert.Equal(1150, entry["right"]);
        }

        [Fact]
        public void DisconnectedPipeEndpointsAreFlagged()
        {
            GraphicsPageObject pipe = Obj(10, "Pipe", 100, 100, 200, 20);
            pipe.Points = new List<PidPoint> { new PidPoint(100, 100), new PidPoint(300, 100) };
            var objects = new List<GraphicsPageObject>
            {
                pipe,
                Obj(11, "Symbol", 800, 800, 100, 100)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);
            List<Dictionary<string, object>> unattached = DictRows(diag["pipe_endpoints_unattached"]);

            Assert.Equal(2, unattached.Count);
            Assert.Contains(unattached, e => (int)e["an"] == 10 && (string)e["endpoint"] == "start"
                && (int)e["x"] == 100 && (double)e["nearest_distance_px"] > 16.0);
            Assert.Contains(unattached, e => (int)e["an"] == 10 && (string)e["endpoint"] == "end"
                && (int)e["x"] == 300 && (double)e["nearest_distance_px"] > 16.0);
        }

        [Fact]
        public void ConnectedPipeEndpointsPass()
        {
            GraphicsPageObject pipe = Obj(10, "Pipe", 100, 100, 200, 20);
            pipe.Points = new List<PidPoint> { new PidPoint(100, 100), new PidPoint(300, 100) };
            var objects = new List<GraphicsPageObject>
            {
                pipe,
                Obj(11, "Symbol", 50, 80, 120, 40),
                Obj(12, "Symbol", 280, 80, 120, 40)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);

            Assert.Empty(DictRows(diag["pipe_endpoints_unattached"]));
        }

        [Fact]
        public void PipeEndpointNearAnotherPipeSegmentIsAttached()
        {
            GraphicsPageObject horizontal = Obj(10, "Pipe", 100, 100, 200, 20);
            horizontal.Points = new List<PidPoint> { new PidPoint(100, 100), new PidPoint(300, 100) };
            GraphicsPageObject drop = Obj(11, "Pipe", 200, 110, 10, 190);
            drop.Points = new List<PidPoint> { new PidPoint(200, 110), new PidPoint(200, 300) };
            var objects = new List<GraphicsPageObject> { horizontal, drop };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, null);
            List<Dictionary<string, object>> unattached = DictRows(diag["pipe_endpoints_unattached"]);

            // Drop start (200,110) is 10px from the horizontal segment: attached.
            Assert.DoesNotContain(unattached, e => (int)e["an"] == 11 && (string)e["endpoint"] == "start");
            // Drop end hangs in empty space: flagged.
            Assert.Contains(unattached, e => (int)e["an"] == 11 && (string)e["endpoint"] == "end"
                && (double)e["nearest_distance_px"] > 16.0);
        }

        [Fact]
        public void OccupancyGridCountsForegroundOnlyNotCards()
        {
            // 640x480 canvas = 20x15 = 300 cells of 32px. The 640x240 card
            // is background; its 64x64 child covers 2x2 cells = 4/300.
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 0, 0, 640, 240),
                Obj(2, "SquareV3", 32, 32, 64, 64)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Appearance(640, 480));

            Assert.Equal(1.3, diag["occupancy_coverage_pct"]);
        }

        [Fact]
        public void OccupancyIsZeroWhenPageHasOnlyCards()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 0, 0, 300, 200),
                Obj(2, "SquareV3", 320, 220, 300, 200)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Appearance(640, 480));

            Assert.Equal(0.0, diag["occupancy_coverage_pct"]);
        }

        [Fact]
        public void MostlyEmptyCardIsReportedWithEmptyAreaPct()
        {
            // Card (100,100,400,300): 25x19 = 475 cells of 16px. The 80x40
            // child covers 5x3 = 15 cells, leaving 460/475 = 96.8% empty.
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 100, 100, 400, 300),
                Obj(2, "SquareV3", 116, 116, 80, 40)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Appearance(1920, 1080));
            List<Dictionary<string, object>> cards = DictRows(diag["card_emptiness"]);

            Dictionary<string, object> entry = Assert.Single(cards);
            Assert.Equal(1, entry["an"]);
            Assert.Equal(100, entry["x"]);
            Assert.Equal(100, entry["y"]);
            Assert.Equal(400, entry["width"]);
            Assert.Equal(300, entry["height"]);
            Assert.Equal(96.8, entry["empty_area_pct"]);
            Assert.True((double)entry["empty_area_pct"] >= 50.0);
        }

        [Fact]
        public void FullyPopulatedCardReportsZeroEmptyArea()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 100, 100, 200, 120),
                Obj(2, "SquareV3", 100, 100, 200, 120)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Appearance(1920, 1080));
            List<Dictionary<string, object>> cards = DictRows(diag["card_emptiness"]);

            Dictionary<string, object> entry = cards.Single(c => (int)c["an"] == 1);
            Assert.Equal(0.0, entry["empty_area_pct"]);
        }

        [Fact]
        public void FullCanvasBackgroundIsNotACard()
        {
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 0, 0, 1920, 1080),
                TextObj(2, 100, 100, 200, 30, "Title")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Appearance(1920, 1080));

            Assert.Empty(DictRows(diag["card_emptiness"]));
        }

        [Fact]
        public void OffPaletteFlagsUnknownHexAndVividGreenOnIsa101Page()
        {
            var objects = new List<GraphicsPageObject>
            {
                FilledSquare(1, 0, 0, 200, 100, "#1E293B"),
                FilledSquare(3, 220, 0, 200, 100, "#123456"),
                FilledSquare(4, 440, 0, 200, 100, "#22C55E")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#0F172A"));

            Assert.Equal("isa101_dark", diag["active_theme"]);
            List<Dictionary<string, object>> offPalette = DictRows(diag["off_palette_colors"]);
            Assert.Equal(2, offPalette.Count);

            Dictionary<string, object> unknown = offPalette.Single(o => (string)o["hex"] == "#123456");
            Assert.True(unknown["in_other_theme"] == null);
            Assert.Contains(3, ((List<object>)unknown["animation_numbers"]).Cast<int>());

            Dictionary<string, object> vivid = offPalette.Single(o => (string)o["hex"] == "#22C55E");
            Assert.Equal("vivid_dark", vivid["in_other_theme"]);
            Assert.Contains(4, ((List<object>)vivid["animation_numbers"]).Cast<int>());
        }

        [Fact]
        public void CleanIsa101PageHasNoOffPaletteColors()
        {
            GraphicsPageObject text = TextObj(3, 120, 120, 200, 30, "Pump P-101");
            text.TextColorValue = GraphicsColorValue.FromHex("#F8FAFC");
            var objects = new List<GraphicsPageObject>
            {
                FilledSquare(1, 100, 100, 400, 200, "#1E293B"),
                Obj(2, "Line", 100, 100, 400, 2),
                text
            };
            objects[1].LineColorValue = GraphicsColorValue.FromHex("#334155");

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#0F172A"));

            Assert.Empty(DictRows(diag["off_palette_colors"]));
            Assert.Empty(DictRows(diag["contrast_issues"]));
        }

        [Fact]
        public void LightPageFlagsDarkOnlyColourAsIsa101Dark()
        {
            // #263348 (dark card_elevated) exists only in the dark themes;
            // note #0F172A would NOT flag here — it is also isa101_light's
            // text_on_warning token.
            var objects = new List<GraphicsPageObject>
            {
                FilledSquare(1, 0, 0, 200, 100, "#E5E9EC"),
                FilledSquare(2, 220, 0, 200, 100, "#263348")
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#D4D8DC"));

            Assert.Equal("isa101_light", diag["active_theme"]);
            List<Dictionary<string, object>> offPalette = DictRows(diag["off_palette_colors"]);
            Dictionary<string, object> entry = Assert.Single(offPalette);
            Assert.Equal("#263348", entry["hex"]);
            Assert.Equal("isa101_dark", entry["in_other_theme"]);
        }

        [Fact]
        public void WhiteTextOnYellowPillFailsWcagContrast()
        {
            GraphicsPageObject text = TextObj(2, 120, 115, 200, 30, "ALARM HIGH");
            text.TextColorValue = GraphicsColorValue.FromHex("#F8FAFC");
            var objects = new List<GraphicsPageObject>
            {
                FilledSquare(1, 100, 100, 300, 60, "#FACC15"),
                text
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#0F172A"));
            List<Dictionary<string, object>> issues = DictRows(diag["contrast_issues"]);

            Dictionary<string, object> entry = Assert.Single(issues);
            Assert.Equal(2, entry["an"]);
            Assert.Equal("ALARM HIGH", entry["text"]);
            Assert.Equal("#F8FAFC", entry["text_color"]);
            Assert.Equal("#FACC15", entry["background_color"]);
            Assert.Equal(1.46, entry["contrast_ratio"]);
            Assert.Equal(4.5, entry["min_required"]);
        }

        [Fact]
        public void DarkTextOnYellowPillAndWhiteTextOnDarkPagePassContrast()
        {
            GraphicsPageObject darkText = TextObj(2, 120, 115, 200, 30, "ALARM HIGH");
            darkText.TextColorValue = GraphicsColorValue.FromHex("#0F172A");
            GraphicsPageObject pageText = TextObj(3, 500, 115, 200, 30, "Header");
            pageText.TextColorValue = GraphicsColorValue.FromHex("#F8FAFC");
            var objects = new List<GraphicsPageObject>
            {
                FilledSquare(1, 100, 100, 300, 60, "#FACC15"),
                darkText,
                pageText
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#0F172A"));

            Assert.Empty(DictRows(diag["contrast_issues"]));
        }

        [Fact]
        public void FlashingFillColourIsContrastChecked()
        {
            GraphicsPageObject pill = Obj(1, "SquareV3", 100, 100, 300, 60);
            pill.FillColorValue = GraphicsColorValue.FromHex("#334155", "#FACC15");
            GraphicsPageObject text = TextObj(2, 120, 115, 200, 30, "ALARM HIGH");
            text.TextColorValue = GraphicsColorValue.FromHex("#F8FAFC");
            var objects = new List<GraphicsPageObject> { pill, text };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#0F172A"));
            List<Dictionary<string, object>> issues = DictRows(diag["contrast_issues"]);

            // Steady state (#334155) passes; the #FACC15 flash does not.
            Dictionary<string, object> entry = Assert.Single(issues);
            Assert.Equal("#FACC15", entry["background_color"]);
            Assert.True(entry.ContainsKey("flash") && (bool)entry["flash"]);
            Assert.Equal(1.46, entry["contrast_ratio"]);
        }

        [Fact]
        public void ContrastUsesSmallestEnclosingFilledShape()
        {
            GraphicsPageObject text = TextObj(3, 140, 130, 200, 30, "ALARM HIGH");
            text.TextColorValue = GraphicsColorValue.FromHex("#F8FAFC");
            var objects = new List<GraphicsPageObject>
            {
                FilledSquare(1, 80, 80, 600, 300, "#1E293B"),
                FilledSquare(2, 120, 120, 300, 60, "#FACC15"),
                text
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#0F172A"));
            List<Dictionary<string, object>> issues = DictRows(diag["contrast_issues"]);

            Dictionary<string, object> entry = Assert.Single(issues);
            Assert.Equal("#FACC15", entry["background_color"]);
        }

        [Fact]
        public void EmptyCardOverFullCanvasAndEnclosingPanelReportsFullEmptiness()
        {
            // Full-canvas backdrop + enclosing outer panel must not mask an
            // empty inner card as 0% empty.
            var objects = new List<GraphicsPageObject>
            {
                Obj(1, "SquareV3", 0, 0, 1920, 1080),
                Obj(2, "SquareV3", 50, 50, 800, 600),
                Obj(3, "SquareV3", 100, 100, 300, 200)
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(objects, Appearance(1920, 1080));
            List<Dictionary<string, object>> cards = DictRows(diag["card_emptiness"]);

            Dictionary<string, object> inner = cards.Single(c => (int)c["an"] == 3);
            Assert.Equal(100.0, inner["empty_area_pct"]);
        }

        [Fact]
        public void ZeroSizeFilledSquareDoesNotOverrideContrastBackground()
        {
            // A 0x0 filled yellow shape sitting at the text centre must be
            // ignored so the real enclosing dark card (#1E293B) is used.
            GraphicsPageObject text = TextObj(3, 100, 100, 200, 40, "PRESSURE");
            text.TextColorValue = GraphicsColorValue.FromHex("#F8FAFC");
            var objects = new List<GraphicsPageObject>
            {
                FilledSquare(1, 50, 50, 400, 200, "#1E293B"),
                FilledSquare(2, 200, 120, 0, 0, "#FACC15"),
                text
            };

            Dictionary<string, object> diag = LayoutDiagnosticsAnalyzer.Analyze(
                objects, Appearance(1920, 1080, "#0F172A"));

            Assert.Empty(DictRows(diag["contrast_issues"]));
        }
    }
}
