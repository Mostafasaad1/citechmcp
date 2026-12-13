using System;
using System.Collections.Generic;
using CitechMcp.Core.Graphics;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #44: shared TrueColor/palette colour model and codec
    /// (ADR-0020 Phase-0 Addendum §2: direct RGB 0x00RRGGBB, native
    /// flashing as Off != On, unassigned sentinel 0xFF000000, legacy
    /// -1 never a palette index).
    /// </summary>
    public sealed class GraphicsColorCodecTests
    {
        private static GraphicsColorValue Parse(object value)
        {
            GraphicsColorValue color;
            string error;
            Assert.True(GraphicsColorCodec.TryParse(value, out color, out error), error ?? "try-parse failed");
            return color;
        }

        private static void AssertInvalid(object value)
        {
            GraphicsColorValue color;
            string error;
            Assert.False(GraphicsColorCodec.TryParse(value, out color, out error));
            Assert.Null(color);
            Assert.False(string.IsNullOrEmpty(error));
        }

        [Fact]
        public void LegacyIntegerIsPaletteColour()
        {
            GraphicsColorValue color = Parse(200);
            Assert.True(color.IsPalette);
            Assert.Equal(200, color.PaletteIndex);
            Assert.False(color.IsFlashing);
            Assert.Null(color.Hex);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(255)]
        [InlineData(9)]
        public void PaletteBoundsAreAccepted(int index)
        {
            Assert.Equal(index, Parse(index).PaletteIndex);
            Assert.Equal(index, Parse((long)index).PaletteIndex);
            Assert.Equal(index, Parse((short)index).PaletteIndex);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(256)]
        [InlineData(-16777216)]
        public void OutOfRangePaletteIntegersFail(int index)
        {
            AssertInvalid(index);
        }

        [Fact]
        public void HexStringIsDirectRgbTrueColour()
        {
            GraphicsColorValue color = Parse("#123456");
            Assert.False(color.IsPalette);
            Assert.Null(color.PaletteIndex);
            Assert.Equal(0x00123456, color.OnRgb);
            Assert.Equal(0x00123456, color.OffRgb);
            Assert.Equal("#123456", color.Hex);
            Assert.False(color.IsFlashing);
            Assert.Null(color.FlashHex);
        }

        [Fact]
        public void HexStringIsCaseInsensitiveAndNormalizesUppercase()
        {
            GraphicsColorValue color = Parse("#a0b1c2");
            Assert.Equal(0x00A0B1C2, color.OnRgb);
            Assert.Equal("#A0B1C2", color.Hex);
        }

        [Fact]
        public void ObjectFormWithFlashColourIsFlashing()
        {
            var value = new Dictionary<string, object>
            {
                { "color", "#FF0000" },
                { "flash_color", "#00FF00" }
            };
            GraphicsColorValue color = Parse(value);
            Assert.Equal(0x00FF0000, color.OnRgb);
            Assert.Equal(0x0000FF00, color.OffRgb);
            Assert.True(color.IsFlashing);
            Assert.Equal("#FF0000", color.Hex);
            Assert.Equal("#00FF00", color.FlashHex);
        }

        [Fact]
        public void ObjectFormAcceptsOffColourAlias()
        {
            var value = new Dictionary<string, object>
            {
                { "color", "#112233" },
                { "off_color", "#445566" }
            };
            GraphicsColorValue color = Parse(value);
            Assert.True(color.IsFlashing);
            Assert.Equal(0x00445566, color.OffRgb);
        }

        [Fact]
        public void ObjectFormWithoutFlashIsNonFlashing()
        {
            var value = new Dictionary<string, object> { { "color", "#112233" } };
            GraphicsColorValue color = Parse(value);
            Assert.False(color.IsFlashing);
            Assert.Equal(color.OnRgb, color.OffRgb);
        }

        [Fact]
        public void ObjectFormWithFlashEqualToColourIsNonFlashing()
        {
            var value = new Dictionary<string, object>
            {
                { "color", "#aabbcc" },
                { "flash_color", "#AABBCC" }
            };
            GraphicsColorValue color = Parse(value);
            Assert.False(color.IsFlashing);
            Assert.Equal("#AABBCC", color.Hex);
        }

        [Fact]
        public void ObjectFormWithBothFlashKeysEqualIsAccepted()
        {
            var value = new Dictionary<string, object>
            {
                { "color", "#112233" },
                { "flash_color", "#445566" },
                { "off_color", "#445566" }
            };
            Assert.True(Parse(value).IsFlashing);
        }

        [Fact]
        public void ConflictingFlashAndOffColourFails()
        {
            AssertInvalid(new Dictionary<string, object>
            {
                { "color", "#112233" },
                { "flash_color", "#445566" },
                { "off_color", "#778899" }
            });
        }

        [Theory]
        [InlineData("#12345")]
        [InlineData("#1234567")]
        [InlineData("123456")]
        [InlineData("#GGGGGG")]
        [InlineData("#12345G")]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("5")]
        [InlineData("red")]
        public void InvalidHexStringsFail(string value)
        {
            AssertInvalid(value);
        }

        [Fact]
        public void WrongJsonTypesFail()
        {
            AssertInvalid(true);
            AssertInvalid(1.5);
            AssertInvalid(new List<object> { "#112233" });
            AssertInvalid(null);
        }

        [Fact]
        public void ObjectFormUnknownPropertyFails()
        {
            AssertInvalid(new Dictionary<string, object>
            {
                { "color", "#112233" },
                { "sparkle", "#445566" }
            });
        }

        [Fact]
        public void ObjectFormWithoutColourFails()
        {
            AssertInvalid(new Dictionary<string, object> { { "flash_color", "#445566" } });
            AssertInvalid(new Dictionary<string, object>());
        }

        [Fact]
        public void ObjectFormWithNonStringColourFails()
        {
            AssertInvalid(new Dictionary<string, object> { { "color", 5 } });
            AssertInvalid(new Dictionary<string, object>
            {
                { "color", "#112233" },
                { "flash_color", 7 }
            });
        }

        [Fact]
        public void DecodeUnassignedSentinelIsNull()
        {
            Assert.Null(GraphicsColorValue.Decode(unchecked((int)0xFF000000), unchecked((int)0xFF000000)));
            Assert.Null(GraphicsColorValue.Decode(-16777216, -16777216));
            Assert.Null(GraphicsColorValue.DecodeOnOff(-16777216, -16777216));
            Assert.Null(GraphicsColorValue.DecodeOnOff(null, null));
        }

        [Fact]
        public void DecodeNonFlashingPair()
        {
            GraphicsColorValue color = GraphicsColorValue.Decode(0x00123456, 0x00123456);
            Assert.NotNull(color);
            Assert.False(color.IsPalette);
            Assert.False(color.IsFlashing);
            Assert.Equal("#123456", color.Hex);
        }

        [Fact]
        public void DecodeFlashingPairRoundTrips()
        {
            GraphicsColorValue color = GraphicsColorValue.Decode(0x00FF0000, 0x0000FF00);
            Assert.NotNull(color);
            Assert.True(color.IsFlashing);
            Assert.Equal("#FF0000", color.Hex);
            Assert.Equal("#00FF00", color.FlashHex);
            // Round-trip through the value factories.
            GraphicsColorValue again = GraphicsColorValue.FromHex(color.Hex, color.FlashHex);
            Assert.Equal(color, again);
        }

        [Fact]
        public void DecodeOffSentinelFallsBackToOn()
        {
            GraphicsColorValue color = GraphicsColorValue.Decode(0x00112233, -16777216);
            Assert.NotNull(color);
            Assert.Equal("#112233", color.Hex);
            Assert.False(color.IsFlashing);
        }

        [Fact]
        public void LegacyPaletteDecodeNeverSurfacesMinusOne()
        {
            Assert.Null(GraphicsColorValue.FromPaletteOrNull(-1));
            Assert.Null(GraphicsColorValue.FromPaletteOrNull(256));
            Assert.Equal(9, GraphicsColorValue.FromPaletteOrNull(9).PaletteIndex);
        }

        [Fact]
        public void ToHexFormatsDirectRgbUppercase()
        {
            Assert.Equal("#0000FF", GraphicsColorValue.ToHex(0x0000FF));
            Assert.Equal("#FF8000", GraphicsColorValue.ToHex(0x00FF8000));
            Assert.Equal("#123456", GraphicsColorValue.ToHex(unchecked((int)0xFF123456)));
        }

        [Fact]
        public void EqualityIsByKindAndRgbPair()
        {
            Assert.Equal(Parse("#112233"), Parse("#112233"));
            Assert.NotEqual(Parse("#112233"), Parse(17));
            Assert.NotEqual(Parse(200), Parse(201));
            Assert.Equal(Parse(200).GetHashCode(), GraphicsColorValue.FromPalette(200).GetHashCode());
        }

        [Fact]
        public void FromPaletteRejectsOutOfRange()
        {
            Assert.Throws<ArgumentOutOfRangeException>(delegate { GraphicsColorValue.FromPalette(-1); });
            Assert.Throws<ArgumentOutOfRangeException>(delegate { GraphicsColorValue.FromPalette(256); });
        }

        [Fact]
        public void FromHexRejectsInvalid()
        {
            Assert.Throws<FormatException>(delegate { GraphicsColorValue.FromHex("#12"); });
            Assert.Throws<FormatException>(delegate { GraphicsColorValue.FromHex("red"); });
        }
    }
}
