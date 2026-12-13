using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Graphics;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #52: typography, styled buttons, shape styling/effects,
    /// ellipse arcs and full alarm-indicator styling (ADR-0021 Phase-0
    /// Spike Addendum §§1–5). Offline only: pure parser tests, dispatch
    /// tests against temp fixture Projects with the fake Builder bridge,
    /// and bridge tests against <see cref="FakeComInvoker"/>.
    /// </summary>
    public sealed class VisualDesignStylingTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";
        private const int DispEException = unchecked((int)0x80020009);
        private const int RpcCallFailed = unchecked((int)0x800706BE);

        private static readonly byte[] OriginalPageBytes = { 1, 2, 3, 4, 5 };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public VisualDesignStylingTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpVisualDesignTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_userRoot);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            BuildProjects();

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[MainProject] = ProjectDir(MainProject);
            _host.Projects[IncludeProject] = ProjectDir(IncludeProject);

            _bridge = new FakeGraphicsBuilderBridge();
            _registry = new ToolRegistry();
            _registry.Register(MutateGraphicsPageTool.CreateDefinition());
            _registry.Register(InspectGraphicsPageTool.CreateDefinition());

            _context = new ToolContext(_host, _bridge, null)
            {
                LocksDirectoryOverride = _locksDirectory,
                BackupsDirectoryOverride = _backupsDirectory
            };
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root)) Directory.Delete(_root, true);
            }
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        // --------------------------------------------------------------
        // Fixture projects: MainProj (valves.ctl + SYMBOL.DBF) -> IncludeProj (tanks.ctl)
        // --------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();

            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            File.Copy(Path.Combine(fixture, "pages.DBF"), ProjectFile(mainDir, "PAGES.DBF"));
            RewriteTable(mainDir, "PAGES.DBF",
                Row(Tuple.Create("NAME", "Home"), Tuple.Create("TITLE", "Home Page")));
            File.Copy(Path.Combine(fixture, "variable.DBF"), ProjectFile(mainDir, "variable.DBF"));
            RewriteTable(mainDir, "variable.DBF",
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On", "Pump run"),
                VarRow("Tank_Level", "REAL", "DISK_PLC", "I10", "Cluster1", "", "Level", "Tank level"));
            File.Copy(Path.Combine(fixture, "equip.DBF"), ProjectFile(mainDir, "equip.DBF"));
            RewriteTable(mainDir, "equip.DBF",
                Row(Tuple.Create("NAME", "Plant")),
                Row(Tuple.Create("NAME", "Plant.Bottler.Filler")));
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(mainDir, "SYMBOL.DBF"));
            RewriteTable(mainDir, "SYMBOL.DBF",
                Row(
                    Tuple.Create("TYPE", "Symbol"),
                    Tuple.Create("PROJECT", MainProject),
                    Tuple.Create("LIBRARY", "valves"),
                    Tuple.Create("SYMBOLNAME", "valve_dbf_only")));
            File.WriteAllBytes(ProjectFile(mainDir, "Home.ctg"), (byte[])OriginalPageBytes.Clone());
            File.WriteAllBytes(ProjectFile(mainDir, "valves.ctl"),
                SyntheticCitectLibrary.BuildLibraryBytes("Valve_Off", "Valve_On"));
            WriteIncludeDbf(mainDir, IncludeProject);

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            File.WriteAllBytes(ProjectFile(includeDir, "tanks.ctl"),
                SyntheticCitectLibrary.BuildLibraryBytes("Tank_1", "Tank_2"));
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(includeDir, "SYMBOL.DBF"));
            RewriteTable(includeDir, "SYMBOL.DBF");
            WriteIncludeDbf(includeDir);
        }

        private static Dictionary<string, string> Row(params Tuple<string, string>[] fields)
        {
            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string> field in fields) row[field.Item1] = field.Item2;
            return row;
        }

        private static Dictionary<string, string> VarRow(
            string name, string type, string unit, string address, string cluster,
            string equip, string item, string comment)
        {
            return Row(
                Tuple.Create("NAME", name), Tuple.Create("TYPE", type),
                Tuple.Create("UNIT", unit), Tuple.Create("ADDR", address),
                Tuple.Create("CLUSTER", cluster), Tuple.Create("EQUIP", equip),
                Tuple.Create("ITEM", item), Tuple.Create("COMMENT", comment));
        }

        private static void RewriteTable(string projectDirectory, string fileName, params Dictionary<string, string>[] rows)
        {
            string path = Path.Combine(projectDirectory, fileName);
            DbfTableFile table = DbfTableFile.ReadFromFile(path);
            table.Records.Clear();
            int index = 0;
            foreach (Dictionary<string, string> row in rows)
            {
                byte[] raw = table.CreateBlankRecordBytes();
                foreach (KeyValuePair<string, string> entry in row)
                {
                    DbfFieldDefinition field = table.FindField(entry.Key);
                    Assert.NotNull(field);
                    table.ApplyFieldValue(raw, field, entry.Value);
                }

                table.Records.Add(new DbfRecord(index, false, raw, table.DecodeRecord(raw)));
                index++;
            }

            File.WriteAllBytes(path, table.ToBytes());
        }

        private static void WriteIncludeDbf(string projectDirectory, params string[] includeNames)
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(Path.Combine(projectDirectory, "INCLUDE.DBF"), CraftIncludeBytes(includeNames.ToList()));
        }

        private static byte[] CraftIncludeBytes(IList<string> includeNames)
        {
            const int headerLength = 97;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(includeNames.Count), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)113), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);
                WriteFieldDescriptor(stream, "NAME", 64);
                WriteFieldDescriptor(stream, "COMMENT", 48);
                stream.WriteByte(0x0D);
                foreach (string name in includeNames)
                {
                    stream.WriteByte(0x20);
                    WritePadded(stream, name, 64);
                    WritePadded(stream, string.Empty, 48);
                }

                stream.WriteByte(0x1A);
                return stream.ToArray();
            }
        }

        private static void WriteFieldDescriptor(Stream stream, string name, int width)
        {
            byte[] descriptor = new byte[32];
            byte[] nameBytes = Encoding.ASCII.GetBytes(name);
            Array.Copy(nameBytes, 0, descriptor, 0, nameBytes.Length);
            descriptor[11] = (byte)'C';
            descriptor[16] = (byte)width;
            stream.Write(descriptor, 0, descriptor.Length);
        }

        private static void WritePadded(Stream stream, string value, int width)
        {
            byte[] bytes = Encoding.GetEncoding(1252).GetBytes(value);
            stream.Write(bytes, 0, Math.Min(bytes.Length, width));
            for (int i = Math.Min(bytes.Length, width); i < width; i++) stream.WriteByte((byte)' ');
        }

        private static string LocateFixtureDirectory()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                string candidate = Path.Combine(directory, "tests", "CitechMcp.Tests", "Fixtures", "minimal-project");
                if (Directory.Exists(candidate)) return candidate;
                if (File.Exists(Path.Combine(directory, "CitechMcp.sln")))
                {
                    throw new Xunit.Sdk.XunitException("Fixture directory not found under solution root: " + candidate);
                }

                DirectoryInfo parent = Directory.GetParent(directory);
                directory = parent != null ? parent.FullName : null;
            }

            throw new Xunit.Sdk.XunitException("Could not locate the minimal-project fixture directory.");
        }

        // --------------------------------------------------------------
        // Helpers
        // --------------------------------------------------------------

        private string ProjectDir(string projectName)
        {
            return Path.Combine(_userRoot, projectName);
        }

        private string ProjectFile(string projectDirectory, params string[] parts)
        {
            string path = projectDirectory;
            foreach (string part in parts) path = Path.Combine(path, part);
            return path;
        }

        private ToolResult CallMutate(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("mutate_graphics_page", arguments, _context);
        }

        private ToolResult CallInspect(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("inspect_graphics_page", arguments, _context);
        }

        private static Dictionary<string, object> Data(ToolResult result)
        {
            Assert.True(result.Ok, result.Error != null ? result.Error.Message : "expected success");
            return (Dictionary<string, object>)result.Data;
        }

        private static Dictionary<string, object> ErrorDetails(ToolResult result)
        {
            Assert.False(result.Ok);
            return (Dictionary<string, object>)result.Error.Details;
        }

        private static string ErrorCode(ToolResult result)
        {
            Assert.False(result.Ok);
            return result.Error.Code.ToWireString();
        }

        private static List<Dictionary<string, object>> Rows(object value)
        {
            return ((List<object>)value).Cast<Dictionary<string, object>>().ToList();
        }

        private static Dictionary<string, object> Op(params object[] keysAndValues)
        {
            var op = new Dictionary<string, object>();
            for (int i = 0; i < keysAndValues.Length; i += 2) op[(string)keysAndValues[i]] = keysAndValues[i + 1];
            return op;
        }

        private Dictionary<string, object> MutateArgs(params Dictionary<string, object>[] operations)
        {
            return new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" },
                { "operations", operations.Cast<object>().ToList() }
            };
        }

        private static Dictionary<string, object> Props(params object[] keysAndValues)
        {
            return Op(keysAndValues);
        }

        private static Dictionary<string, object> SetPropsOp(int an, Dictionary<string, object> properties)
        {
            return Op("kind", "set_properties", "an", an, "properties", properties);
        }

        // --------------------------------------------------------------
        // Pure parsers / enum tables (ADR-0021 §§1–5)
        // --------------------------------------------------------------

        [Fact]
        public void TextStyleParsesBitmaskIntAndNameArray()
        {
            int code;
            string error;
            Assert.True(VisualDesignStyling.TryParseTextStyle(0, out code, out error));
            Assert.Equal(0, code);
            Assert.True(VisualDesignStyling.TryParseTextStyle(15, out code, out error));
            Assert.Equal(15, code);
            Assert.True(VisualDesignStyling.TryParseTextStyle(
                new List<object> { "bold", "underline" }, out code, out error));
            Assert.Equal(5, code);
            Assert.True(VisualDesignStyling.TryParseTextStyle(
                new List<object> { "BOLD", "Italic", "strikeout" }, out code, out error));
            Assert.Equal(11, code);
            Assert.True(VisualDesignStyling.TryParseTextStyle(new List<object>(), out code, out error));
            Assert.Equal(0, code);

            Assert.False(VisualDesignStyling.TryParseTextStyle(16, out code, out error));
            Assert.False(VisualDesignStyling.TryParseTextStyle(-1, out code, out error));
            Assert.False(VisualDesignStyling.TryParseTextStyle(new List<object> { "blink" }, out code, out error));
            Assert.False(VisualDesignStyling.TryParseTextStyle("bold", out code, out error));
        }

        [Fact]
        public void TextAlignAndShapeEnumTablesMatchSpike()
        {
            int code;
            string error;
            Assert.True(VisualDesignStyling.TryParseTextAlign("left", out code, out error));
            Assert.Equal(0, code);
            Assert.True(VisualDesignStyling.TryParseTextAlign("RIGHT", out code, out error));
            Assert.Equal(1, code);
            Assert.True(VisualDesignStyling.TryParseTextAlign("center", out code, out error));
            Assert.Equal(2, code);
            Assert.False(VisualDesignStyling.TryParseTextAlign("justify", out code, out error));
            Assert.Equal("center", VisualDesignStyling.TextAlignName(2));
            Assert.Equal("left", VisualDesignStyling.TextAlignName(0));

            Assert.True(VisualDesignStyling.TryParseLineStyle("solid", out code, out error));
            Assert.Equal(0, code);
            Assert.True(VisualDesignStyling.TryParseLineStyle("dash_dot_dot", out code, out error));
            Assert.Equal(4, code);
            Assert.False(VisualDesignStyling.TryParseLineStyle("none", out code, out error));
            Assert.False(VisualDesignStyling.TryParseLineStyle("dotted", out code, out error));
            Assert.Equal("dash_dot", VisualDesignStyling.LineStyleName(3));

            Assert.True(VisualDesignStyling.TryParseRectangleStyle("border_extra_line", out code, out error));
            Assert.Equal(3, code);
            Assert.False(VisualDesignStyling.TryParseRectangleStyle("rounded", out code, out error));

            Assert.True(VisualDesignStyling.TryParseEllipseStyle("pie", out code, out error));
            Assert.Equal(1, code);
            Assert.True(VisualDesignStyling.TryParseEllipseStyle("arc", out code, out error));
            Assert.Equal(2, code);
            Assert.False(VisualDesignStyling.TryParseEllipseStyle("sector", out code, out error));

            Assert.True(VisualDesignStyling.TryParseGradientMode("middle_to_vertical_edge", out code, out error));
            Assert.Equal(8, code);
            Assert.False(VisualDesignStyling.TryParseGradientMode("diagonal", out code, out error));

            Assert.True(VisualDesignStyling.TryParseEffectStyle("embossed", out code, out error));
            Assert.Equal(4, code);
            Assert.False(VisualDesignStyling.TryParseEffectStyle("sunken", out code, out error));

            Assert.True(VisualDesignStyling.TryParseButtonType("xp_symbol", out code, out error));
            Assert.Equal(6, code);
            Assert.True(VisualDesignStyling.TryParseButtonType(3, out code, out error));
            Assert.Equal(3, code);
            Assert.False(VisualDesignStyling.TryParseButtonType("fancy", out code, out error));
            Assert.False(VisualDesignStyling.TryParseButtonType(7, out code, out error));
        }

        [Fact]
        public void AlarmFlagAndHierarchyParsersAcceptCodesAndNames()
        {
            int code;
            string error;
            Assert.True(VisualDesignStyling.TryParseAlarmFlagLocation(7, out code, out error));
            Assert.Equal(7, code);
            Assert.True(VisualDesignStyling.TryParseAlarmFlagLocation("bottom_right", out code, out error));
            Assert.Equal(7, code);
            Assert.True(VisualDesignStyling.TryParseAlarmFlagLocation("center_left", out code, out error));
            Assert.Equal(1, code);
            Assert.False(VisualDesignStyling.TryParseAlarmFlagLocation(8, out code, out error));
            Assert.False(VisualDesignStyling.TryParseAlarmFlagLocation("middle", out code, out error));
            Assert.Equal("top_center", VisualDesignStyling.AlarmFlagLocationName(3));

            Assert.True(VisualDesignStyling.TryParseAlarmEquipHierarchy("children_only", out code, out error));
            Assert.Equal(2, code);
            Assert.True(VisualDesignStyling.TryParseAlarmEquipHierarchy(0, out code, out error));
            Assert.Equal(0, code);
            Assert.False(VisualDesignStyling.TryParseAlarmEquipHierarchy(3, out code, out error));
            Assert.Equal("equipment_only", VisualDesignStyling.AlarmEquipHierarchyName(1));
        }

        [Fact]
        public void GradientParserRejectsPaletteColorAndUnknownKeys()
        {
            GradientStyleSpec gradient;
            string error;
            Assert.True(VisualDesignStyling.TryParseGradient(
                Props("mode", "left_to_right", "color", "#112233"), out gradient, out error));
            Assert.Equal("left_to_right", gradient.Mode);
            Assert.Equal(1, gradient.ModeCode);
            Assert.NotNull(gradient.Color);
            Assert.Equal(0x00112233, gradient.Color.OnRgb);
            Assert.Equal(gradient.Color.OnRgb, gradient.OffRgb);

            Assert.True(VisualDesignStyling.TryParseGradient(
                Props("mode", "off"), out gradient, out error));
            Assert.Equal(0, gradient.ModeCode);
            Assert.Null(gradient.Color);

            Assert.False(VisualDesignStyling.TryParseGradient(
                Props("mode", "left_to_right", "color", 12), out gradient, out error));
            Assert.False(VisualDesignStyling.TryParseGradient(
                Props("mode", "left_to_right", "bogus", 1), out gradient, out error));
            Assert.False(VisualDesignStyling.TryParseGradient(
                Props("color", "#112233"), out gradient, out error));
            Assert.False(VisualDesignStyling.TryParseGradient("left_to_right", out gradient, out error));
        }

        [Fact]
        public void Effect3dParserValidatesDepthAndColors()
        {
            Effect3dSpec effect;
            string error;
            Assert.True(VisualDesignStyling.TryParseEffect3d(
                Props("style", "raised", "depth", 6, "shadow_color", "#010203", "highlight_color", "#040506", "lowlight_color", "#070809"),
                out effect, out error));
            Assert.Equal("raised", effect.Style);
            Assert.Equal(1, effect.StyleCode);
            Assert.Equal(6, effect.Depth);
            Assert.Equal(0x00010203, effect.ShadowColor.OnRgb);
            Assert.Equal(0x00040506, effect.HighlightColor.OnRgb);
            Assert.Equal(0x00070809, effect.LowlightColor.OnRgb);

            Assert.False(VisualDesignStyling.TryParseEffect3d(
                Props("style", "raised", "depth", 0), out effect, out error));
            Assert.False(VisualDesignStyling.TryParseEffect3d(
                Props("style", "raised", "depth", 33), out effect, out error));
            Assert.False(VisualDesignStyling.TryParseEffect3d(
                Props("depth", 6), out effect, out error));
            Assert.False(VisualDesignStyling.TryParseEffect3d(
                Props("style", "raised", "shadow_color", 9), out effect, out error));
        }

        [Fact]
        public void ButtonParserDefaultsTypeFromSymbolPresence()
        {
            ButtonStyleSpec button;
            string error;
            Assert.True(VisualDesignStyling.TryParseButton(Props("text", "Start"), out button, out error));
            Assert.Equal("text", button.Type);
            Assert.Equal(0, button.TypeCode);

            Assert.True(VisualDesignStyling.TryParseButton(
                Props("library_name", "valves.ctl", "symbol_name", "Valve_On"), out button, out error));
            Assert.Equal("symbol", button.Type);
            Assert.Equal(4, button.TypeCode);
            Assert.Equal("valves", button.LibraryName);

            Assert.True(VisualDesignStyling.TryParseButton(
                Props("type", "xp_text", "text", "Go", "font", "Arial", "fill_color_up", "#112233", "fill_color_down", "#445566"),
                out button, out error));
            Assert.Equal(5, button.TypeCode);
            Assert.Equal(0x00112233, button.FillColorUp.OnRgb);
            Assert.Equal(0x00445566, button.FillColorDown.OnRgb);

            Assert.False(VisualDesignStyling.TryParseButton(
                Props("type", "text", "bogus", 1), out button, out error));
            Assert.False(VisualDesignStyling.TryParseButton(
                Props("fill_color_up", 12), out button, out error));
            Assert.False(VisualDesignStyling.TryParseButton("text", out button, out error));
        }

        [Fact]
        public void AlarmStyleParserValidatesSpikeRanges()
        {
            AlarmIndicatorStyleSpec style;
            string error;
            Assert.True(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                Props(
                    "frame_color", "#80AAD5", "border_width", 4, "border_padding", 0,
                    "border_is_inside", true, "flag_enabled", false,
                    "flag_location", "top_right", "equip_hierarchy", "children_only", "include", true),
                out style, out error));
            Assert.Equal(0x0080AAD5, style.FrameColor.OnRgb);
            Assert.Equal(4, style.BorderWidth);
            Assert.Equal(0, style.BorderPadding);
            Assert.Equal(true, style.BorderIsInside);
            Assert.Equal(false, style.FlagEnabled);
            Assert.Equal(5, style.FlagLocation);
            Assert.Equal("top_right", style.FlagLocationName);
            Assert.Equal(2, style.EquipHierarchy);
            Assert.Equal(true, style.Include);

            Assert.False(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                Props("border_width", 0), out style, out error));
            Assert.False(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                Props("border_width", 21), out style, out error));
            Assert.False(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                Props("border_padding", 101), out style, out error));
            Assert.False(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                Props("border_padding", -1), out style, out error));
            Assert.False(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                Props("frame_color", 12), out style, out error));
            Assert.False(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                Props("bogus", 1), out style, out error));
            Assert.True(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                Props("border_padding", 100), out style, out error));
        }

        // --------------------------------------------------------------
        // Dispatch: mutate_graphics_page pre-validation (zero Builder calls)
        // --------------------------------------------------------------

        [Fact]
        public void MutateTypographyValidPayloadPopulatesDtoAndMirror()
        {
            Dictionary<string, object> properties = Props(
                "font", "Courier New",
                "font_size", 14,
                "text_style", new List<object> { "bold", "underline" },
                "text_align", "center",
                "display_format", "###.# degC");
            ToolResult result = CallMutate(MutateArgs(SetPropsOp(11, properties)));

            Data(result);
            GraphicsPageMutation dto = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("Courier New", dto.Font);
            Assert.Equal(14, dto.FontSize);
            Assert.Equal(5, dto.TextStyle);
            Assert.Equal(2, dto.TextAlignCode);
            Assert.Equal("center", dto.TextAlign);
            Assert.Equal("###.# degC", dto.DisplayFormat);
            Assert.Equal("Courier New", dto.Properties["font"]);
            Assert.Equal(5, dto.Properties["text_style"]);
        }

        [Theory]
        [InlineData("font_size", 0)]
        [InlineData("font_size", 256)]
        [InlineData("font_size", -1)]
        [InlineData("line_width", 0)]
        [InlineData("line_width", 33)]
        [InlineData("corner_radius", 33)]
        [InlineData("corner_radius", -1)]
        [InlineData("start_angle", -1)]
        [InlineData("start_angle", 361)]
        [InlineData("end_angle", 361)]
        public void MutateRejectsOutOfRangeVisualScalarsWithZeroBuilderCalls(string field, int value)
        {
            ToolResult result = CallMutate(MutateArgs(SetPropsOp(11, Props(field, value))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.AppliedMutations);
        }

        [Theory]
        [InlineData("font", "")]
        [InlineData("text_align", "justify")]
        [InlineData("line_style", "none")]
        [InlineData("line_style", "dotted")]
        [InlineData("rectangle_style", "rounded")]
        [InlineData("ellipse_style", "sector")]
        public void MutateRejectsInvalidVisualEnumStringsWithZeroBuilderCalls(string field, object value)
        {
            ToolResult result = CallMutate(MutateArgs(SetPropsOp(11, Props(field, value))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void MutateRejectsUnknownVisualPropertiesWithZeroBuilderCalls()
        {
            ToolResult result = CallMutate(MutateArgs(SetPropsOp(11, Props("shadow_depth", 3))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
        }

        [Fact]
        public void MutateBorderlessAndRectangleStyleAreMutuallyExclusive()
        {
            ToolResult result = CallMutate(MutateArgs(SetPropsOp(11,
                Props("borderless", true, "rectangle_style", "border"))));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);

            ToolResult ok = CallMutate(MutateArgs(SetPropsOp(11, Props("borderless", true))));
            Data(ok);
            GraphicsPageMutation dto = _bridge.AppliedMutations[_bridge.AppliedMutations.Count - 1];
            Assert.Equal(true, dto.Borderless);
            Assert.Equal(0, dto.RectangleStyleCode);
            Assert.Equal("none", dto.RectangleStyle);
        }

        [Fact]
        public void MutateGradientAndEffectNullClearingsRideOnClearedProperties()
        {
            ToolResult result = CallMutate(MutateArgs(SetPropsOp(11,
                Props("gradient", null, "effect_3d", null))));

            Data(result);
            GraphicsPageMutation dto = Assert.Single(_bridge.AppliedMutations);
            Assert.Contains("gradient", dto.ClearedProperties);
            Assert.Contains("effect_3d", dto.ClearedProperties);
            Assert.Null(dto.Gradient);
            Assert.Null(dto.Effect3d);
            Assert.False(dto.Properties.ContainsKey("gradient"));
        }

        [Fact]
        public void MutateShapeAlarmAndEllipsePayloadsPopulateDto()
        {
            Dictionary<string, object> properties = Props(
                "line_width", 3,
                "line_style", "dashed",
                "rectangle_style", "border",
                "filled", true,
                "corner_radius", 8,
                "gradient", Props("mode", "top_to_bottom", "color", "#0F172A"),
                "effect_3d", Props("style", "shadowed", "depth", 4, "shadow_color", "#010101"),
                "ellipse_style", "arc",
                "start_angle", 0,
                "end_angle", 180,
                "alarm_indicator_style", Props("frame_color", "#FF0000", "border_width", 2, "flag_location", "bottom_right"));
            ToolResult result = CallMutate(MutateArgs(SetPropsOp(11, properties)));

            Data(result);
            GraphicsPageMutation dto = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal(3, dto.LineWidth);
            Assert.Equal(1, dto.LineStyleCode);
            Assert.Equal("dashed", dto.LineStyle);
            Assert.Equal(1, dto.RectangleStyleCode);
            Assert.Equal(true, dto.Filled);
            Assert.Equal(8, dto.CornerRadius);
            Assert.NotNull(dto.Gradient);
            Assert.Equal(3, dto.Gradient.ModeCode);
            Assert.Equal(0x000F172A, dto.Gradient.Color.OnRgb);
            Assert.NotNull(dto.Effect3d);
            Assert.Equal("shadowed", dto.Effect3d.Style);
            Assert.Equal(4, dto.Effect3d.Depth);
            Assert.Equal(2, dto.EllipseStyleCode);
            Assert.Equal(0, dto.StartAngle);
            Assert.Equal(180, dto.EndAngle);
            Assert.NotNull(dto.AlarmIndicatorStyle);
            Assert.Equal(7, dto.AlarmIndicatorStyle.FlagLocation);
            Assert.Equal(0x00FF0000, dto.AlarmIndicatorStyle.FrameColor.OnRgb);
        }

        [Fact]
        public void MutateButtonSymbolPrevalidatesOfflineWithSuggestionsAndZeroBuilderCalls()
        {
            Dictionary<string, object> properties = Props(
                "button", Props("library_name", "valves", "symbol_name", "Valve_Offf"));
            ToolResult result = CallMutate(MutateArgs(SetPropsOp(11, properties)));

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Dictionary<string, object> details = ErrorDetails(result);
            string detailsText = string.Join(";", Flatten(details));
            Assert.Contains("Valve_Offf", detailsText);
            var issues = (List<object>)details["issues"];
            var firstIssue = (Dictionary<string, object>)issues[0];
            var suggestions = (List<object>)firstIssue["suggestions"];
            Assert.NotEmpty(suggestions);
            Assert.Contains(suggestions, s => ((Dictionary<string, object>)s)["symbol_name"].ToString() == "Valve_Off");

            // A catalogued symbol passes offline validation and defaults to type symbol (4).
            ToolResult ok = CallMutate(MutateArgs(SetPropsOp(11, Props(
                "button", Props("library_name", "valves", "symbol_name", "Valve_On")))));
            Data(ok);
            GraphicsPageMutation dto = _bridge.AppliedMutations[_bridge.AppliedMutations.Count - 1];
            Assert.NotNull(dto.Button);
            Assert.Equal(4, dto.Button.TypeCode);
            Assert.Equal("Valve_On", dto.Button.SymbolName);
        }

        [Fact]
        public void MutateInlinePropertiesOnPlacementCarryVisualStyling()
        {
            Dictionary<string, object> op = Op(
                "kind", "place_primitive",
                "primitive_type", "rectangle",
                "x", 40, "y", 50, "width", 200, "height", 80,
                "properties", Props("corner_radius", 12, "filled", true, "line_width", 2));
            ToolResult result = CallMutate(MutateArgs(op));

            Data(result);
            GraphicsPageMutation dto = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal(12, dto.CornerRadius);
            Assert.Equal(true, dto.Filled);
            Assert.Equal(2, dto.LineWidth);
            Assert.True(dto.HasInlineProperties);
            Assert.Equal(12, dto.InlineProperties["corner_radius"]);
        }

        private static IEnumerable<string> Flatten(object value)
        {
            if (value == null) yield break;
            string text = value as string;
            if (text != null)
            {
                yield return text;
                yield break;
            }

            System.Collections.IEnumerable enumerable = value as System.Collections.IEnumerable;
            if (enumerable != null)
            {
                foreach (object item in enumerable)
                {
                    foreach (string entry in Flatten(item)) yield return entry;
                }

                yield break;
            }

            System.Collections.IDictionary dictionary = value as System.Collections.IDictionary;
            if (dictionary != null)
            {
                foreach (System.Collections.DictionaryEntry entry in dictionary)
                {
                    yield return Convert.ToString(entry.Key);
                    foreach (string nested in Flatten(entry.Value)) yield return nested;
                }

                yield break;
            }

            // KeyValuePair<,> items from Dictionary enumeration.
            var genericPair = value.GetType();
            if (genericPair.IsGenericType && genericPair.GetGenericTypeDefinition() == typeof(KeyValuePair<,>))
            {
                object key = genericPair.GetProperty("Key").GetValue(value, null);
                object pairValue = genericPair.GetProperty("Value").GetValue(value, null);
                yield return Convert.ToString(key);
                foreach (string nested in Flatten(pairValue)) yield return nested;
            }
        }

        // --------------------------------------------------------------
        // Bridge lane (FakeComInvoker): exact COM writes + class gates
        // --------------------------------------------------------------

        private readonly FakeCitectHostEnvironment _comHost = new FakeCitectHostEnvironment();
        private readonly FakeComInvoker _com = new FakeComInvoker();

        private GraphicsBuilderBridge CreateComBridge()
        {
            return new GraphicsBuilderBridge(
                _comHost,
                null,
                _com,
                new StaComQueue(),
                null,
                delegate { return null; },
                null,
                null,
                null,
                null,
                null,
                null,
                TimeSpan.Zero);
        }

        private void ScriptComSetPropertiesBase(string objectClass)
        {
            _com.OnReturns("ProjectSelected", "qq");
            _com.OnReturns("PageName", "Home");
            _com.OnReturns("PageSelectObject", null);
            _com.OnReturns("AttributeClass", objectClass);
            _com.OnReturns("PageSave", null);
            _com.OnReturns("PageSelectFirstObjectEx", null);
            _com.OnReturns("AttributeAN", (short)11);
            _com.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        private bool HasPut(string member, object value)
        {
            return _com.PropertyPuts.Exists(p => (string)p[0] == member && object.Equals(p[1], value));
        }

        [Fact]
        public void BridgeDisplayValueWithFormatOnTextClassUsesNumericType()
        {
            // Ticket #55 live evidence: a Text-class number display with
            // display_value + display_format (no explicit type) took the
            // ADR-0008 String branch (type 4), so inspect (gated on
            // numeric type 3) read display_format back as null. Presence
            // of display_format must select Numeric (3).
            ScriptComSetPropertiesBase("Text");
            object[] displayPutArgs = null;
            _com.On("PropertiesDisplayValuePut", delegate(object[] args)
            {
                displayPutArgs = args;
                return new ComInvocationResult(null, null);
            });
            object[] textPutArgs = null;
            _com.On("PropertiesDisplayValueTextPut", delegate(object[] args)
            {
                textPutArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        DisplayFormat = "###.#",
                        Properties = new Dictionary<string, object>
                        {
                            { "display_value", "Tank_Level" },
                            { "display_format", "###.#" }
                        }
                    }
                });

                Assert.NotNull(displayPutArgs);
                Assert.Equal((short)3, displayPutArgs[0]);
                Assert.Equal("Tank_Level", displayPutArgs[1]);
                Assert.NotNull(textPutArgs);
                Assert.Equal((short)0, textPutArgs[0]);
                Assert.Equal("###.#", textPutArgs[1]);
            }
        }

        [Fact]
        public void BridgeWritesTypographyDisplayFormatAndGatesNonText()
        {
            ScriptComSetPropertiesBase("Text");
            object[] textPutArgs = null;
            _com.On("PropertiesDisplayValueTextPut", delegate(object[] args)
            {
                textPutArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        Font = "Courier New",
                        FontSize = 14,
                        TextStyle = 5,
                        TextAlignCode = 2,
                        DisplayFormat = "###.# degC",
                        Properties = new Dictionary<string, object>()
                    }
                });

                Assert.True(HasPut("AttributeTextFont", "Courier New"));
                Assert.True(HasPut("AttributeTextFontSize", (short)14));
                Assert.True(HasPut("AttributeTextStyle", (short)5));
                Assert.True(HasPut("AttributeTextJustification", (short)2));
                Assert.NotNull(textPutArgs);
                Assert.Equal((short)0, textPutArgs[0]);
                Assert.Equal("###.# degC", textPutArgs[1]);
            }

            // Non-Text target: validation_failed before any typography put.
            var com2 = new FakeComInvoker();
            using (GraphicsBuilderBridge bridge = CreateComBridgeWith(com2))
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    () => bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            Font = "Arial",
                            Properties = new Dictionary<string, object>()
                        }
                    }));
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Empty(com2.PropertyPuts.FindAll(p => (string)p[0] == "AttributeTextFont"));
            }
        }

        private readonly FakeCitectHostEnvironment _host2 = new FakeCitectHostEnvironment();

        private GraphicsBuilderBridge CreateComBridgeWith(FakeComInvoker com)
        {
            com.OnReturns("ProjectSelected", "qq");
            com.OnReturns("PageName", "Home");
            com.OnReturns("PageSelectObject", null);
            com.OnReturns("AttributeClass", "SquareV3");
            com.OnReturns("PageSave", null);
            com.OnReturns("PageSelectFirstObjectEx", null);
            com.OnReturns("AttributeAN", (short)11);
            com.OnThrows("PageSelectNextObjectEx", DispEException);
            return new GraphicsBuilderBridge(
                _host2, null, com, new StaComQueue(), null,
                delegate { return null; }, null, null, null, null, null, null, TimeSpan.Zero);
        }

        [Fact]
        public void BridgeWritesButtonPutExAndGatesNonButton()
        {
            ScriptComSetPropertiesBase("Button");
            object[] putExArgs = null;
            _com.On("PropertiesButtonPutEx", delegate(object[] args)
            {
                putExArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                ButtonStyleSpec button;
                string error;
                Assert.True(VisualDesignStyling.TryParseButton(
                    Props("type", "xp_text", "text", "Go", "font", "Arial", "fill_color_up", "#112233", "fill_color_down", "#445566"),
                    out button, out error), error);
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        Button = button,
                        Properties = new Dictionary<string, object>()
                    }
                });

                Assert.NotNull(putExArgs);
                Assert.Equal(7, putExArgs.Length);
                Assert.Equal((short)5, putExArgs[0]);
                Assert.Equal("Go", putExArgs[1]);
                Assert.Equal("Arial", putExArgs[2]);
                Assert.Equal("", putExArgs[3]);
                Assert.Equal("", putExArgs[4]);
                Assert.Equal(0x00112233, putExArgs[5]);
                Assert.Equal(0x00445566, putExArgs[6]);
            }
        }

        [Fact]
        public void BridgeWritesShapeGradientEffectAlarmAndEllipse()
        {
            ScriptComSetPropertiesBase("SquareV3");
            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                GradientStyleSpec gradient;
                Effect3dSpec effect;
                AlarmIndicatorStyleSpec alarm;
                string error;
                Assert.True(VisualDesignStyling.TryParseGradient(
                    Props("mode", "left_to_right", "color", "#112233"), out gradient, out error), error);
                Assert.True(VisualDesignStyling.TryParseEffect3d(
                    Props("style", "raised", "depth", 6, "shadow_color", "#010203"), out effect, out error), error);
                Assert.True(VisualDesignStyling.TryParseAlarmIndicatorStyle(
                    Props("frame_color", "#80AAD5", "border_width", 4, "border_padding", 3,
                          "border_is_inside", true, "flag_enabled", false,
                          "flag_location", 5, "equip_hierarchy", 2, "include", true),
                    out alarm, out error), error);

                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        LineWidth = 3,
                        LineStyleCode = 1,
                        RectangleStyleCode = 1,
                        Filled = true,
                        CornerRadius = 8,
                        Gradient = gradient,
                        Effect3d = effect,
                        AlarmIndicatorStyle = alarm,
                        Properties = new Dictionary<string, object>()
                    }
                });

                Assert.True(HasPut("AttributeLineWidth", (short)3));
                Assert.True(HasPut("AttributeLineStyle", (short)1));
                Assert.True(HasPut("AttributeRectangleStyle", (short)1));
                Assert.True(HasPut("AttributeSetFill", (short)1));
                Assert.True(HasPut("AttributeCornerRadius", (short)8));
                Assert.True(HasPut("AttributeGradientMode", (short)1));
                Assert.True(HasPut("AttributeGradientOnColour", 0x00112233));
                Assert.True(HasPut("AttributeGradientOffColour", 0x00112233));
                Assert.True(HasPut("Attribute3dEffects", (short)1));
                Assert.True(HasPut("Attribute3dEffectDepth", (short)6));
                Assert.True(HasPut("AttributeShadowOnColourEx", 0x00010203));
                Assert.True(HasPut("AttributeShadowOffColourEx", 0x00010203));
                Assert.True(HasPut("AlarmIndicatorSetFrameColor", 0x0080AAD5));
                Assert.True(HasPut("AlarmIndicatorSetBorderWidth", (short)4));
                Assert.True(HasPut("AlarmIndicatorSetBorderPadding", (short)3));
                Assert.True(HasPut("AlarmIndicatorSetBorderIsInside", true));
                Assert.True(HasPut("AlarmIndicatorSetFlagEnabled", false));
                Assert.True(HasPut("AlarmIndicatorSetFlagLocation", (short)5));
                Assert.True(HasPut("AlarmIndicatorSetEquipHierarchy", (short)2));
                Assert.True(HasPut("AlarmIndicatorSetInclude", true));
            }
        }

        [Fact]
        public void BridgeWritesEllipseArcsOnCircleV2()
        {
            ScriptComSetPropertiesBase("CircleV2");
            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        EllipseStyleCode = 2,
                        StartAngle = 45,
                        EndAngle = 270,
                        Properties = new Dictionary<string, object>()
                    }
                });

                Assert.True(HasPut("AttributeEllipseStyle", (short)2));
                Assert.True(HasPut("AttributeStartAngle", (short)45));
                Assert.True(HasPut("AttributeEndAngle", (short)270));
            }
        }

        [Theory]
        [InlineData("CircleV2", "corner")]
        [InlineData("Text", "corner")]
        [InlineData("Button", "corner")]
        [InlineData("Text", "gradient")]
        [InlineData("SquareV3", "ellipse")]
        [InlineData("SquareV3", "button")]
        public void BridgeRejectsClassGatedVisualWritesWithValidationFailed(string objectClass, string which)
        {
            var com = new FakeComInvoker();
            com.OnReturns("ProjectSelected", "qq");
            com.OnReturns("PageName", "Home");
            com.OnReturns("PageSelectObject", null);
            com.OnReturns("AttributeClass", objectClass);
            com.OnReturns("PageSave", null);
            var mutation = new GraphicsPageMutation
            {
                Operation = "set_properties",
                AnimationNumber = 11,
                Properties = new Dictionary<string, object>()
            };
            if (which == "corner")
            {
                mutation.CornerRadius = 8;
            }
            else if (which == "gradient")
            {
                string error;
                GradientStyleSpec gradient;
                Assert.True(VisualDesignStyling.TryParseGradient(
                    Props("mode", "left_to_right", "color", "#112233"), out gradient, out error), error);
                mutation.Gradient = gradient;
            }
            else if (which == "ellipse")
            {
                mutation.StartAngle = 45;
            }
            else
            {
                mutation.Button = new ButtonStyleSpec { Type = "text", Text = "Go" };
            }

            var bridge = new GraphicsBuilderBridge(
                _host2, null, com, new StaComQueue(), null,
                delegate { return null; }, null, null, null, null, null, null, TimeSpan.Zero);
            using (bridge)
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    () => bridge.ApplyMutationBatch("qq", "Home", new[] { mutation }));
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
                Assert.Equal(0, com.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeClearsGradientAndEffectOnExplicitNull()
        {
            ScriptComSetPropertiesBase("SquareV3");
            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "gradient", "effect_3d" },
                        Properties = new Dictionary<string, object>()
                    }
                });

                Assert.True(HasPut("AttributeGradientMode", (short)0));
                Assert.True(HasPut("Attribute3dEffects", (short)0));
            }
        }

        [Fact]
        public void BridgeRethrowsRpcOnVisualPut()
        {
            ScriptComSetPropertiesBase("Text");
            _com.OnThrows("AttributeTextFont", RpcCallFailed);
            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    () => bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            Font = "Arial",
                            Properties = new Dictionary<string, object>()
                        }
                    }));
                Assert.Equal(ToolErrorCode.InternalError, ex.FailureCode);
                Assert.False(bridge.SessionVerified);
            }
        }

        [Fact]
        public void BridgeRejectsInvalidDirectBagVisualValues()
        {
            ScriptComSetPropertiesBase("SquareV3");
            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    () => bridge.ApplyMutationBatch("qq", "Home", new[]
                    {
                        new GraphicsPageMutation
                        {
                            Operation = "set_properties",
                            AnimationNumber = 11,
                            Properties = new Dictionary<string, object> { { "line_width", 0 } }
                        }
                    }));
                Assert.Equal(ToolErrorCode.ValidationFailed, ex.FailureCode);
            }
        }

        // --------------------------------------------------------------
        // Bridge inspect lane: gated compact read-back
        // --------------------------------------------------------------

        private void ScriptComSingleObjectPage(string objectClass, short an)
        {
            _com.OnReturns("ProjectSelected", "qq");
            _com.OnReturns("PageName", "Home");
            _com.OnReturns("PageSelectFirstObjectEx", null);
            _com.OnReturns("AttributeAN", an);
            _com.OnReturns("AttributeClass", objectClass);
            _com.OnThrows("PageSelectNextObjectEx", DispEException);
            _com.OnReturns("AttributeX", (short)10);
            _com.OnReturns("AttributeY", (short)20);
            _com.OnReturns("AttributeExtentX", (short)110);
            _com.OnReturns("AttributeExtentY", (short)70);
        }

        [Fact]
        public void BridgeEnumerateSquareReadsVisualStyling()
        {
            ScriptComSingleObjectPage("SquareV3", 6);
            _com.OnReturns("AttributeLineWidth", (short)3);
            _com.OnReturns("AttributeLineStyle", (short)1);
            _com.OnReturns("AttributeRectangleStyle", (short)1);
            _com.OnReturns("AttributeSetFill", (short)1);
            _com.OnReturns("AttributeCornerRadius", (short)8);
            _com.OnReturns("AttributeGradientMode", (short)3);
            _com.OnReturns("AttributeGradientOnColour", 0x00112233);
            _com.OnReturns("AttributeGradientOffColour", 0x00112233);
            _com.OnReturns("Attribute3dEffects", (short)1);
            _com.OnReturns("Attribute3dEffectDepth", (short)6);
            _com.OnReturns("AttributeShadowOnColourEx", 0x00010101);
            _com.OnReturns("AttributeShadowOffColourEx", 0x00010101);

            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));
                Assert.Equal(3, obj.LineWidth);
                Assert.Equal(1, obj.LineStyleCode);
                Assert.Equal("dashed", obj.LineStyle);
                Assert.Equal(1, obj.RectangleStyleCode);
                Assert.Equal(true, obj.Filled);
                Assert.Equal(8, obj.CornerRadius);
                Assert.NotNull(obj.Gradient);
                Assert.Equal(3, obj.Gradient.ModeCode);
                Assert.Equal(0x00112233, obj.Gradient.Color.OnRgb);
                Assert.NotNull(obj.Effect3d);
                Assert.Equal("raised", obj.Effect3d.Style);
                Assert.Equal(6, obj.Effect3d.Depth);
                Assert.Equal(0, _com.CallCount("AttributeStartAngle"));
                Assert.Equal(0, _com.CallCount("AttributeTextStyle"));
            }
        }

        [Fact]
        public void BridgeEnumerateTextReadsTypographyAndCircleReadsEllipse()
        {
            ScriptComSingleObjectPage("Text", 4);
            _com.OnReturns("AttributeTextStyle", (short)5);
            _com.OnReturns("AttributeTextJustification", (short)2);
            _com.On("PropertiesDisplayValueGet", delegate
            {
                return new ComInvocationResult(null, new object[] { (short)3, "Tank_Level", "", "", "", "" });
            });
            _com.On("PropertiesDisplayValueTextGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[] { null, "###.# degC" });
            });

            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));
                Assert.Equal(5, obj.TextStyle);
                Assert.Equal(2, obj.TextJustification);
                Assert.Equal("center", obj.TextAlign);
                Assert.Equal("###.# degC", obj.DisplayFormat);
                Assert.Equal(0, _com.CallCount("AttributeCornerRadius"));
            }

            var com2 = new FakeComInvoker();
            var host2 = new FakeCitectHostEnvironment();
            com2.OnReturns("ProjectSelected", "qq");
            com2.OnReturns("PageName", "Home");
            com2.OnReturns("PageSelectFirstObjectEx", null);
            com2.OnReturns("AttributeAN", (short)7);
            com2.OnReturns("AttributeClass", "CircleV2");
            com2.OnThrows("PageSelectNextObjectEx", DispEException);
            com2.OnReturns("AttributeX", (short)10);
            com2.OnReturns("AttributeY", (short)20);
            com2.OnReturns("AttributeExtentX", (short)110);
            com2.OnReturns("AttributeExtentY", (short)70);
            com2.OnReturns("AttributeEllipseStyle", (short)2);
            com2.OnReturns("AttributeStartAngle", (short)45);
            com2.OnReturns("AttributeEndAngle", (short)270);
            com2.OnReturns("AttributeGradientMode", (short)1);
            com2.OnReturns("AttributeGradientOnColour", 0x00010203);
            com2.OnReturns("AttributeGradientOffColour", 0x00010203);
            using (var bridge2 = new GraphicsBuilderBridge(
                host2, null, com2, new StaComQueue(), null,
                delegate { return null; }, null, null, null, null, null, null, TimeSpan.Zero))
            {
                GraphicsPageObject obj = Assert.Single(bridge2.EnumeratePageObjects("qq", "Home"));
                Assert.Equal(2, obj.EllipseStyleCode);
                Assert.Equal("arc", obj.EllipseStyle);
                Assert.Equal(45, obj.StartAngle);
                Assert.Equal(270, obj.EndAngle);
                Assert.NotNull(obj.Gradient);
                Assert.Equal(0, com2.CallCount("AttributeCornerRadius"));
                Assert.Equal(0, com2.CallCount("AttributeRectangleStyle"));
            }
        }

        [Fact]
        public void BridgeEnumerateGenieSkipsVisualReads()
        {
            ScriptComSingleObjectPage("Genie", 10);
            using (GraphicsBuilderBridge bridge = CreateComBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));
                Assert.Null(obj.LineWidth);
                Assert.Null(obj.CornerRadius);
                Assert.Null(obj.Gradient);
                Assert.Equal(0, _com.CallCount("AttributeLineWidth"));
                Assert.Equal(0, _com.CallCount("AttributeCornerRadius"));
                Assert.Equal(0, _com.CallCount("AttributeGradientMode"));
                Assert.Equal(0, _com.CallCount("AttributeTextStyle"));
            }
        }

        // --------------------------------------------------------------
        // Inspect mapping (library service): compact defaults omitted
        // --------------------------------------------------------------

        [Fact]
        public void InspectEmitsVisualStylingAndOmitsDefaults()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 11,
                    ObjectType = "SquareV3",
                    LineWidth = 3,
                    LineStyleCode = 1,
                    RectangleStyleCode = 1,
                    Filled = true,
                    CornerRadius = 8,
                    Gradient = new GradientStyleSpec { ModeCode = 3, Color = GraphicsColorValue.FromHex("#112233") },
                    Effect3d = new Effect3dSpec { StyleCode = 1, Depth = 6, ShadowColor = GraphicsColorValue.FromHex("#010101") }
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 12,
                    ObjectType = "Text",
                    TextFont = "Arial",
                    TextFontSize = 11,
                    TextStyle = 5,
                    TextAlignCode = 2,
                    DisplayFormat = "###.#"
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 13,
                    ObjectType = "CircleV2",
                    EllipseStyleCode = 2,
                    StartAngle = 45,
                    EndAngle = 270
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 14,
                    ObjectType = "SquareV3",
                    LineWidth = 1,
                    LineStyleCode = 0,
                    CornerRadius = 0,
                    Gradient = new GradientStyleSpec { ModeCode = 0 },
                    Effect3d = new Effect3dSpec { StyleCode = 0 }
                }
            };

            ToolResult result = CallInspect(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            });

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> objects = Rows(data["objects"]);
            Assert.Equal(4, objects.Count);

            Dictionary<string, object> square = objects[0];
            Assert.Equal(3, square["line_width"]);
            Assert.Equal("dashed", square["line_style"]);
            Assert.Equal("border", square["rectangle_style"]);
            Assert.Equal(true, square["filled"]);
            Assert.Equal(8, square["corner_radius"]);
            var gradient = (Dictionary<string, object>)square["gradient"];
            Assert.Equal("top_to_bottom", gradient["mode"]);
            Assert.Equal("#112233", gradient["color"]);
            var effect = (Dictionary<string, object>)square["effect_3d"];
            Assert.Equal("raised", effect["style"]);
            Assert.Equal(6, effect["depth"]);
            Assert.Equal("#010101", effect["shadow_color"]);

            Dictionary<string, object> text = objects[1];
            Assert.Equal(5, text["text_style"]);
            Assert.Equal("center", text["text_align"]);
            Assert.Equal("###.#", text["display_format"]);

            Dictionary<string, object> circle = objects[2];
            Assert.Equal("arc", circle["ellipse_style"]);
            Assert.Equal(45, circle["start_angle"]);
            Assert.Equal(270, circle["end_angle"]);

            Dictionary<string, object> plain = objects[3];
            Assert.False(plain.ContainsKey("line_width"));
            Assert.False(plain.ContainsKey("line_style"));
            Assert.False(plain.ContainsKey("corner_radius"));
            Assert.False(plain.ContainsKey("gradient"));
            Assert.False(plain.ContainsKey("effect_3d"));
            Assert.False(plain.ContainsKey("filled"));
        }
    }
}
