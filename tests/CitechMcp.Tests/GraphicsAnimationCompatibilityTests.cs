using System;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Tools;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #44: spike-locked object-type/animation compatibility
    /// helper (ADR-0020 Addendum §4). symbol_set only on Set;
    /// display_states only on Text; fill_level rejected on
    /// Text/Button/Line; every other animation allowed on all probed
    /// classes (Genie unverified - never asserted rejected).
    /// </summary>
    public sealed class GraphicsAnimationCompatibilityTests
    {
        [Theory]
        [InlineData("Set", "symbol_set", true)]
        [InlineData("SymbolSet", "symbol_set", true)]
        [InlineData("symbol_set", "symbol_set", true)]
        [InlineData("SquareV3", "symbol_set", false)]
        [InlineData("Rectangle", "symbol_set", false)]
        [InlineData("CircleV2", "symbol_set", false)]
        [InlineData("Ellipse", "symbol_set", false)]
        [InlineData("Symbol", "symbol_set", false)]
        [InlineData("Line", "symbol_set", false)]
        [InlineData("Pipe", "symbol_set", false)]
        [InlineData("Text", "symbol_set", false)]
        [InlineData("Number", "symbol_set", false)]
        [InlineData("Button", "symbol_set", false)]
        [InlineData("Genie", "symbol_set", false)]
        [InlineData("Text", "display_states", true)]
        [InlineData("Number", "display_states", true)]
        [InlineData("Set", "display_states", false)]
        [InlineData("Symbol", "display_states", false)]
        [InlineData("SquareV3", "display_states", false)]
        [InlineData("CircleV2", "display_states", false)]
        [InlineData("Line", "display_states", false)]
        [InlineData("Pipe", "display_states", false)]
        [InlineData("Button", "display_states", false)]
        [InlineData("Genie", "display_states", false)]
        [InlineData("SquareV3", "fill_level", true)]
        [InlineData("Rectangle", "fill_level", true)]
        [InlineData("CircleV2", "fill_level", true)]
        [InlineData("Ellipse", "fill_level", true)]
        [InlineData("Pipe", "fill_level", true)]
        [InlineData("Symbol", "fill_level", true)]
        [InlineData("Set", "fill_level", true)]
        [InlineData("SymbolSet", "fill_level", true)]
        [InlineData("Genie", "fill_level", true)]
        [InlineData("Text", "fill_level", false)]
        [InlineData("Number", "fill_level", false)]
        [InlineData("Button", "fill_level", false)]
        [InlineData("Line", "fill_level", false)]
        public void RestrictedCategoriesFollowSpikeMatrix(string objectClass, string category, bool expected)
        {
            Assert.Equal(expected, GraphicsAnimationCompatibility.IsCompatible(objectClass, category));
        }

        [Theory]
        [InlineData("fill_color_animation")]
        [InlineData("movement")]
        [InlineData("scaling")]
        [InlineData("rotation")]
        [InlineData("slider")]
        [InlineData("touch")]
        [InlineData("access")]
        public void OtherCategoriesAllowedOnAllProbedClasses(string category)
        {
            foreach (string objectClass in new[] { "Set", "Symbol", "SquareV3", "CircleV2", "Line", "Pipe", "Text", "Button", "Genie", "Rectangle", "Ellipse", "Number", "SymbolSet" })
            {
                Assert.True(
                    GraphicsAnimationCompatibility.IsCompatible(objectClass, category),
                    objectClass + " should accept " + category);
            }
        }

        [Fact]
        public void NormalizeClassMapsAliasesToExactAttributeClassNames()
        {
            Assert.Equal("Set", GraphicsAnimationCompatibility.NormalizeClass("SymbolSet"));
            Assert.Equal("Set", GraphicsAnimationCompatibility.NormalizeClass("symbol_set"));
            Assert.Equal("Set", GraphicsAnimationCompatibility.NormalizeClass("set"));
            Assert.Equal("SquareV3", GraphicsAnimationCompatibility.NormalizeClass("Rectangle"));
            Assert.Equal("SquareV3", GraphicsAnimationCompatibility.NormalizeClass("Square"));
            Assert.Equal("CircleV2", GraphicsAnimationCompatibility.NormalizeClass("Ellipse"));
            Assert.Equal("CircleV2", GraphicsAnimationCompatibility.NormalizeClass("Circle"));
            Assert.Equal("Text", GraphicsAnimationCompatibility.NormalizeClass("Number"));
            Assert.Equal("SquareV3", GraphicsAnimationCompatibility.NormalizeClass("SquareV3"));
            Assert.Equal("Text", GraphicsAnimationCompatibility.NormalizeClass("Text"));
            Assert.Equal("Genie", GraphicsAnimationCompatibility.NormalizeClass("Genie"));
        }

        [Fact]
        public void ExactClassConstantsMatchSpikeStrings()
        {
            Assert.Equal("Set", GraphicsAnimationCompatibility.ClassSet);
            Assert.Equal("Symbol", GraphicsAnimationCompatibility.ClassSymbol);
            Assert.Equal("SquareV3", GraphicsAnimationCompatibility.ClassSquareV3);
            Assert.Equal("CircleV2", GraphicsAnimationCompatibility.ClassCircleV2);
            Assert.Equal("Line", GraphicsAnimationCompatibility.ClassLine);
            Assert.Equal("Pipe", GraphicsAnimationCompatibility.ClassPipe);
            Assert.Equal("Text", GraphicsAnimationCompatibility.ClassText);
            Assert.Equal("Button", GraphicsAnimationCompatibility.ClassButton);
            Assert.Equal("Genie", GraphicsAnimationCompatibility.ClassGenie);
        }

        [Fact]
        public void KnownAnimationCategoriesAreTheSpecTen()
        {
            Assert.Equal(
                new[] { "symbol_set", "fill_color_animation", "fill_level", "display_states", "movement", "scaling", "rotation", "slider", "touch", "access" },
                GraphicsAnimationCompatibility.AnimationCategories);
            Assert.True(GraphicsAnimationCompatibility.IsAnimationCategory("fill_level"));
            Assert.True(GraphicsAnimationCompatibility.IsAnimationCategory("Symbol_Set"));
            Assert.False(GraphicsAnimationCompatibility.IsAnimationCategory("fill_color"));
            Assert.False(GraphicsAnimationCompatibility.IsAnimationCategory("bogus"));
        }

        [Fact]
        public void ValidateMessageNamesAnClassAndCategory()
        {
            string message = GraphicsAnimationCompatibility.Validate(42, "Button", "symbol_set");
            Assert.NotNull(message);
            Assert.Contains("42", message);
            Assert.Contains("Button", message);
            Assert.Contains("symbol_set", message);

            Assert.Null(GraphicsAnimationCompatibility.Validate(42, "Set", "symbol_set"));
            Assert.Null(GraphicsAnimationCompatibility.Validate(42, "Text", "display_states"));
            Assert.Null(GraphicsAnimationCompatibility.Validate(42, "SquareV3", "fill_level"));
        }

        [Fact]
        public void ThrowIfIncompatibleRaisesValidationFailedWithDetails()
        {
            ToolException ex = Assert.Throws<ToolException>(
                delegate { GraphicsAnimationCompatibility.ThrowIfIncompatible(7, "Text", "fill_level"); });

            Assert.Equal("validation_failed", ex.Code.ToWireString());
            Assert.Contains("7", ex.Message);
            Assert.Contains("Text", ex.Message);
            Assert.Contains("fill_level", ex.Message);
            var details = (System.Collections.Generic.Dictionary<string, object>)ex.Details;
            Assert.Equal(7, details["an"]);
            Assert.Equal("Text", details["object_class"]);
            Assert.Equal("fill_level", details["animation"]);

            // Compatible combinations never throw (Genie unverified rows
            // for unrestricted categories stay allowed).
            GraphicsAnimationCompatibility.ThrowIfIncompatible(7, "Genie", "movement");
            GraphicsAnimationCompatibility.ThrowIfIncompatible(7, "Genie", "fill_level");
        }
    }
}
