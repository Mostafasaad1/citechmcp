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
    /// Ticket #46: dynamic fill colour / flashing, fill level, and
    /// display-state text tables through <c>mutate_graphics_page</c>
    /// <c>set_properties</c> and <c>inspect_graphics_page</c> read-back
    /// (ADR-0020 Addendum §1/§3/§4/§5/§6). Offline only: service tests
    /// run against the fake Builder bridge and temp fixture Projects;
    /// bridge tests run through the scripted fake COM invoker. No real
    /// Citect process is ever launched.
    /// </summary>
    public sealed class FillAndDisplayAnimationTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";
        private const int DispEException = unchecked((int)0x80020009);

        private static readonly byte[] OriginalPageBytes = { 1, 2, 3, 4, 5 };

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly FakeComInvoker _com;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public FillAndDisplayAnimationTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpFillDisplayTests-" + Guid.NewGuid().ToString("N"));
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
            _com = new FakeComInvoker();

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
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        // --------------------------------------------------------------
        // Fixture projects (mirrors GraphicsMutationToolTests)
        // --------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();

            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            File.Copy(Path.Combine(fixture, "pages.DBF"), ProjectFile(mainDir, "PAGES.DBF"));
            RewriteTable(mainDir, "PAGES.DBF",
                Row(
                    Tuple.Create("NAME", "Home"),
                    Tuple.Create("TITLE", "Home Page")));
            File.Copy(Path.Combine(fixture, "variable.DBF"), ProjectFile(mainDir, "variable.DBF"));
            RewriteTable(mainDir, "variable.DBF",
                VarRow("Pump01_Run", "DIGITAL", "DISK_PLC", "D1", "Cluster1", "Plant.Bottler.Filler", "On", "Pump run"),
                VarRow("Tank_Level", "REAL", "DISK_PLC", "I10", "Cluster1", "", "Level", "Tank level"));
            File.Copy(Path.Combine(fixture, "equip.DBF"), ProjectFile(mainDir, "equip.DBF"));
            RewriteTable(mainDir, "equip.DBF",
                Row(Tuple.Create("NAME", "Plant")),
                Row(Tuple.Create("NAME", "Plant.Bottler.Filler")));
            File.WriteAllBytes(ProjectFile(mainDir, "Home.ctg"), (byte[])OriginalPageBytes.Clone());
            File.WriteAllBytes(ProjectFile(mainDir, "mylib.ctl"), new byte[] { 9, 9 });
            WriteIncludeDbf(mainDir, IncludeProject);

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            File.Copy(Path.Combine(fixture, "variable.DBF"), ProjectFile(includeDir, "variable.DBF"));
            RewriteTable(includeDir, "variable.DBF",
                VarRow("IncludeOnlyTag", "DIGITAL", "IncDevice", "D10", "Cluster1", "", "", "include only"));
            File.Copy(Path.Combine(fixture, "equip.DBF"), ProjectFile(includeDir, "equip.DBF"));
            RewriteTable(includeDir, "equip.DBF",
                Row(Tuple.Create("NAME", "IncEquip.Area")));
            WriteIncludeDbf(includeDir);
        }

        private static Dictionary<string, string> Row(params Tuple<string, string>[] fields)
        {
            Dictionary<string, string> row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Tuple<string, string> field in fields)
            {
                row[field.Item1] = field.Item2;
            }

            return row;
        }

        private static Dictionary<string, string> VarRow(
            string name, string type, string unit, string address, string cluster,
            string equip, string item, string comment)
        {
            return Row(
                Tuple.Create("NAME", name),
                Tuple.Create("TYPE", type),
                Tuple.Create("UNIT", unit),
                Tuple.Create("ADDR", address),
                Tuple.Create("CLUSTER", cluster),
                Tuple.Create("EQUIP", equip),
                Tuple.Create("ITEM", item),
                Tuple.Create("COMMENT", comment));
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
            File.WriteAllBytes(
                Path.Combine(projectDirectory, "INCLUDE.DBF"),
                CraftIncludeBytes(includeNames.ToList()));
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
            for (int i = Math.Min(bytes.Length, width); i < width; i++)
            {
                stream.WriteByte((byte)' ');
            }
        }

        private static string LocateFixtureDirectory()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            for (int depth = 0; depth < 12 && directory != null; depth++)
            {
                string candidate = Path.Combine(directory, "tests", "CitechMcp.Tests", "Fixtures", "minimal-project");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }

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

        private static string ProjectFile(string projectDirectory, params string[] parts)
        {
            string path = projectDirectory;
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private ToolResult CallMutate(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("mutate_graphics_page", arguments, _context);
        }

        private ToolResult CallInspect()
        {
            return _registry.Dispatch("inspect_graphics_page", new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "page_name", "Home" }
            }, _context);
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
            for (int i = 0; i < keysAndValues.Length; i += 2)
            {
                op[(string)keysAndValues[i]] = keysAndValues[i + 1];
            }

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

        private static Dictionary<string, object> SetPropsOp(int an, Dictionary<string, object> properties)
        {
            return Op("kind", "set_properties", "an", an, "properties", properties);
        }

        private ToolResult MutateSetProps(Dictionary<string, object> properties)
        {
            return CallMutate(MutateArgs(SetPropsOp(11, properties)));
        }

        private static Dictionary<string, object> State(int index, object color)
        {
            return new Dictionary<string, object> { { "index", index }, { "color", color } };
        }

        private static List<object> Exprs(params string[] expressions)
        {
            return expressions.Cast<object>().ToList();
        }

        private static List<object> States(params Dictionary<string, object>[] states)
        {
            return states.Cast<object>().ToList();
        }

        private void AssertValidationFailedWithZeroBridgeCalls(ToolResult result)
        {
            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Equal(0, _bridge.BatchCallCount);
            Assert.Empty(_bridge.CallLog);
            Assert.Empty(_bridge.AppliedMutations);
        }

        // --------------------------------------------------------------
        // fill_color_animation: Core parsing / validation (offline)
        // --------------------------------------------------------------

        [Fact]
        public void FillColorAnimationOnOffAcceptedWithTypedDto()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run") },
                        {
                            "states", States(
                                State(0, 9),
                                State(1, new Dictionary<string, object>
                                {
                                    { "color", "#FF0000" },
                                    { "flash_color", "#00FF00" }
                                }))
                        }
                    }
                }
            });

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.FillColorAnimation);
            Assert.Equal("on_off", applied.FillColorAnimation.Mode);
            Assert.Equal(0, applied.FillColorAnimation.ModeCode);
            Assert.Equal(new[] { "Pump01_Run" }, applied.FillColorAnimation.Expressions);
            Assert.False(applied.FillColorAnimation.RangeEnabled);
            Assert.Equal(2, applied.FillColorAnimation.States.Count);
            Assert.True(applied.FillColorAnimation.States[0].Color.IsPalette);
            Assert.Equal(9, applied.FillColorAnimation.States[0].Color.PaletteIndex);
            Assert.Equal("#FF0000", applied.FillColorAnimation.States[1].Color.Hex);
            Assert.True(applied.FillColorAnimation.States[1].Color.IsFlashing);
            Assert.Equal("#00FF00", applied.FillColorAnimation.States[1].Color.FlashHex);
            Assert.True(applied.Properties.ContainsKey("fill_color_animation"));
        }

        [Fact]
        public void FillColorAnimationThresholdAcceptedWithLimitAndOperator()
        {
            Dictionary<string, object> state = State(3, "#112233");
            state["limit"] = 42;
            state["operator"] = ">=";

            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "threshold" },
                        { "expressions", Exprs("Tank_Level") },
                        { "range_enabled", true },
                        { "range_min", 0.0 },
                        { "range_max", 100.0 },
                        { "states", States(state) }
                    }
                }
            });

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("threshold", applied.FillColorAnimation.Mode);
            Assert.Equal(3, applied.FillColorAnimation.ModeCode);
            Assert.True(applied.FillColorAnimation.RangeEnabled);
            Assert.Equal(100.0, applied.FillColorAnimation.RangeMax);
            FillColorAnimationState parsed = Assert.Single(applied.FillColorAnimation.States);
            Assert.Equal(3, parsed.Index);
            Assert.Equal(42, parsed.Limit);
            Assert.Equal(">=", parsed.Operator);
            Assert.Equal(3, parsed.OperatorCode);
        }

        [Fact]
        public void FillColorAnimationGradientAndMultistateModesMapToLockedCodes()
        {
            Assert.Equal(0, ModeCodeFor("on_off"));
            Assert.Equal(1, ModeCodeFor("multistate"));
            Assert.Equal(2, ModeCodeFor("array"));
            Assert.Equal(3, ModeCodeFor("threshold"));
            Assert.Equal(4, ModeCodeFor("gradient"));
        }

        private static int ModeCodeFor(string mode)
        {
            FillColorAnimationProperties dto; string error;
            Dictionary<string, object> state = State(0, 5);
            if (mode == "threshold") { state["operator"] = "<"; }
            bool ok = FillAndDisplayAnimationParser.TryParseFillColorAnimation(new Dictionary<string, object>
            {
                { "mode", mode },
                {
                    "expressions", mode == "multistate"
                        ? Exprs("Pump01_Run", "Tank_Level")
                        : Exprs("Tank_Level")
                },
                { "states", States(state) }
            }, out dto, out error);
            Assert.True(ok, error ?? "parse failed");
            return dto.ModeCode;
        }

        [Theory]
        [InlineData("on_off", 2)]
        [InlineData("multistate", 32)]
        [InlineData("array", 256)]
        [InlineData("threshold", 65)]
        [InlineData("gradient", 2)]
        public void FillColorAnimationOutOfRangeIndexRejectedOffline(string mode, int index)
        {
            Dictionary<string, object> state = State(index, "#FF0000");
            if (mode == "threshold") { state["operator"] = "<"; }

            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", mode },
                        { "expressions", Exprs("Tank_Level") },
                        { "states", States(state) }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        [Fact]
        public void FillColorAnimationDuplicateAndNegativeIndexRejectedOffline()
        {
            ToolResult duplicate = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run") },
                        { "states", States(State(0, 9), State(0, 10)) }
                    }
                }
            });
            AssertValidationFailedWithZeroBridgeCalls(duplicate);
        }

        [Fact]
        public void FillColorAnimationNegativeIndexRejectedOffline()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run") },
                        { "states", States(State(-1, 9)) }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void FillColorAnimationEmptyExpressionRejectedOffline(string expression)
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs(expression) },
                        { "states", States(State(0, 9)) }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        [Fact]
        public void FillColorAnimationInvalidOperatorRejectedOffline()
        {
            Dictionary<string, object> state = State(0, "#FF0000");
            state["operator"] = "==";
            state["limit"] = 10;

            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "threshold" },
                        { "expressions", Exprs("Tank_Level") },
                        { "states", States(state) }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        [Fact]
        public void FillColorAnimationOperatorOutsideThresholdRejectedOffline()
        {
            Dictionary<string, object> state = State(1, "#FF0000");
            state["operator"] = "<";

            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run") },
                        { "states", States(state) }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        [Fact]
        public void FillColorAnimationUnknownModeAndBadColourRejectedOffline()
        {
            ToolResult badMode = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "blink" },
                        { "expressions", Exprs("Tank_Level") },
                        { "states", States(State(0, 9)) }
                    }
                }
            });
            AssertValidationFailedWithZeroBridgeCalls(badMode);

            ToolResult badColor = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run") },
                        { "states", States(State(0, "red")) }
                    }
                }
            });
            AssertValidationFailedWithZeroBridgeCalls(badColor);
        }

        // --------------------------------------------------------------
        // fill_level: Core parsing / validation (offline)
        // --------------------------------------------------------------

        [Fact]
        public void FillLevelAcceptedWithDirectionAndPaletteBackground()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_level", new Dictionary<string, object>
                    {
                        { "expression", "Tank_Level" },
                        { "range_enabled", true },
                        { "range_min", 0.0 },
                        { "range_max", 100.0 },
                        { "offset_min", -5 },
                        { "offset_max", 5 },
                        { "direction", "left" },
                        { "background_color", 12 }
                    }
                }
            });

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.FillLevel);
            Assert.Equal("Tank_Level", applied.FillLevel.Expression);
            Assert.True(applied.FillLevel.RangeEnabled);
            Assert.Equal(100.0, applied.FillLevel.RangeMax);
            Assert.Equal(-5, applied.FillLevel.OffsetMin);
            Assert.Equal(5, applied.FillLevel.OffsetMax);
            Assert.Equal("left", applied.FillLevel.Direction);
            Assert.Equal(2, applied.FillLevel.DirectionCode);
            Assert.True(applied.FillLevel.BackgroundColor.IsPalette);
            Assert.Equal(12, applied.FillLevel.BackgroundColor.PaletteIndex);
            Assert.True(applied.Properties.ContainsKey("fill_level"));
        }

        [Fact]
        public void FillLevelDefaultsDirectionUpAndTrueColorBackground()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_level", new Dictionary<string, object>
                    {
                        { "expression", "Tank_Level" },
                        { "background_color", "#102030" }
                    }
                }
            });

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Equal("up", applied.FillLevel.Direction);
            Assert.Equal(0, applied.FillLevel.DirectionCode);
            Assert.Equal(0, applied.FillLevel.OffsetMin);
            Assert.Equal(100, applied.FillLevel.OffsetMax);
            Assert.False(applied.FillLevel.BackgroundColor.IsPalette);
            Assert.Equal("#102030", applied.FillLevel.BackgroundColor.Hex);
        }

        [Fact]
        public void FillLevelWithRangeBoundsEnablesRangeAutomaticallyAndDefaultsOffsetMaxTo100()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_level", new Dictionary<string, object>
                    {
                        { "expression", "Plant_TankLevel" },
                        { "range_min", 0.0 },
                        { "range_max", 100.0 }
                    }
                }
            });

            Assert.True(result.Ok);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.True(applied.FillLevel.RangeEnabled);
            Assert.Equal(0.0, applied.FillLevel.RangeMin);
            Assert.Equal(100.0, applied.FillLevel.RangeMax);
            Assert.Equal(0, applied.FillLevel.OffsetMin);
            Assert.Equal(100, applied.FillLevel.OffsetMax);
        }

        [Theory]
        [InlineData("diagonal")]
        [InlineData("")]
        [InlineData("UPWARDS")]
        public void FillLevelInvalidDirectionRejectedOffline(string direction)
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_level", new Dictionary<string, object>
                    {
                        { "expression", "Tank_Level" },
                        { "direction", direction }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        [Fact]
        public void FillLevelEmptyExpressionRejectedOffline()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_level", new Dictionary<string, object>
                    {
                        { "expression", "  " }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        // --------------------------------------------------------------
        // display_states: Core parsing / validation (offline)
        // --------------------------------------------------------------

        [Fact]
        public void DisplayStatesMultistateAcceptedWithTypedDto()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", "multistate" },
                        { "expressions", Exprs("Pump01_Run", "Tank_Level") },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", 0 }, { "text", "STOPPED" } },
                                new Dictionary<string, object> { { "index", 1 }, { "text", "RUNNING" } },
                                new Dictionary<string, object> { { "index", 2 }, { "text", "FAULT" } }
                            }
                        }
                    }
                }
            });

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.NotNull(applied.DisplayStates);
            Assert.Equal("multistate", applied.DisplayStates.Mode);
            Assert.Equal(1, applied.DisplayStates.ModeCode);
            Assert.Equal(new[] { "Pump01_Run", "Tank_Level" }, applied.DisplayStates.Expressions);
            Assert.Equal(3, applied.DisplayStates.States.Count);
            Assert.Equal("STOPPED", applied.DisplayStates.States[0].Text);
            Assert.Equal(2, applied.DisplayStates.States[2].Index);
            Assert.True(applied.Properties.ContainsKey("display_states"));
        }

        [Fact]
        public void DisplayStatesAndLegacyDisplayValueAreMutuallyExclusive()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                { "display_value", "Tank_Level" },
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run") },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", 0 }, { "text", "OFF" } }
                            }
                        }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        [Theory]
        [InlineData("on_off", 2)]
        [InlineData("multistate", 32)]
        public void DisplayStatesOutOfRangeIndexRejectedOffline(string mode, int index)
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", mode },
                        { "expressions", Exprs("Pump01_Run") },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", index }, { "text", "X" } }
                            }
                        }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        [Fact]
        public void DisplayStatesDuplicateNegativeAndEmptyExpressionsRejectedOffline()
        {
            ToolResult duplicate = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run") },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", 0 }, { "text", "A" } },
                                new Dictionary<string, object> { { "index", 0 }, { "text", "B" } }
                            }
                        }
                    }
                }
            });
            AssertValidationFailedWithZeroBridgeCalls(duplicate);

            ToolResult negative = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run") },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", -1 }, { "text", "A" } }
                            }
                        }
                    }
                }
            });
            AssertValidationFailedWithZeroBridgeCalls(negative);

            ToolResult emptyExpr = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("") },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", 0 }, { "text", "A" } }
                            }
                        }
                    }
                }
            });
            AssertValidationFailedWithZeroBridgeCalls(emptyExpr);
        }

        [Fact]
        public void DisplayStatesOnOffRequiresExactlyOneExpression()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("Pump01_Run", "Tank_Level") },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", 0 }, { "text", "A" } }
                            }
                        }
                    }
                }
            });

            AssertValidationFailedWithZeroBridgeCalls(result);
        }

        // --------------------------------------------------------------
        // Explicit-null clears + warnings (service level)
        // --------------------------------------------------------------

        [Theory]
        [InlineData("fill_color_animation")]
        [InlineData("fill_level")]
        [InlineData("display_states")]
        public void ExplicitNullAnimationKeysTrackedAsCleared(string animationKey)
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                { animationKey, null },
                { "fill_color", 5 }
            });

            Data(result);
            GraphicsPageMutation applied = Assert.Single(_bridge.AppliedMutations);
            Assert.Contains(applied.ClearedProperties, key => string.Equals(key, animationKey, StringComparison.OrdinalIgnoreCase));
            Assert.False(applied.Properties.ContainsKey(animationKey));
        }

        [Fact]
        public void UnresolvedReferencesInNewAnimationsWarnWithoutBlocking()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "fill_color_animation", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("GhostFillTag") },
                        { "states", States(State(0, 9), State(1, "#FF0000")) }
                    }
                },
                {
                    "fill_level", new Dictionary<string, object>
                    {
                        { "expression", "GhostLevelTag" },
                        { "direction", "up" }
                    }
                }
            });

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Contains(warnings, w => string.Equals(Convert.ToString(w["field"]), "fill_color_animation", StringComparison.Ordinal)
                && string.Equals(Convert.ToString(w["reference"]), "GhostFillTag", StringComparison.Ordinal));
            Assert.Contains(warnings, w => string.Equals(Convert.ToString(w["field"]), "fill_level", StringComparison.Ordinal)
                && string.Equals(Convert.ToString(w["reference"]), "GhostLevelTag", StringComparison.Ordinal));
        }

        [Fact]
        public void UnresolvedReferenceInDisplayStatesWarnsWithoutBlocking()
        {
            ToolResult result = MutateSetProps(new Dictionary<string, object>
            {
                {
                    "display_states", new Dictionary<string, object>
                    {
                        { "mode", "on_off" },
                        { "expressions", Exprs("GhostStateTag") },
                        {
                            "states", new List<object>
                            {
                                new Dictionary<string, object> { { "index", 0 }, { "text", "OFF" } }
                            }
                        }
                    }
                }
            });

            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> warnings = Rows(data["warnings"]);
            Assert.Contains(warnings, w => string.Equals(Convert.ToString(w["field"]), "display_states", StringComparison.Ordinal)
                && string.Equals(Convert.ToString(w["reference"]), "GhostStateTag", StringComparison.Ordinal));
        }

        // --------------------------------------------------------------
        // Bridge harness
        // --------------------------------------------------------------

        private GraphicsBuilderBridge CreateBridge()
        {
            return new GraphicsBuilderBridge(
                _host,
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

        private void ScriptBatchBase(string objectClass)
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

        private void ScriptSingleObjectPage(string objectClass, short an)
        {
            _com.OnReturns("ProjectSelected", "qq");
            _com.OnReturns("PageName", "Home");
            _com.OnReturns("PageSelectFirstObjectEx", null);
            _com.OnReturns("AttributeAN", an);
            _com.OnReturns("AttributeClass", objectClass);
            _com.OnThrows("PageSelectNextObjectEx", DispEException);
        }

        private void ScriptGeometry(short x, short y, short extentX, short extentY)
        {
            _com.OnReturns("AttributeX", x);
            _com.OnReturns("AttributeY", y);
            _com.OnReturns("AttributeExtentX", extentX);
            _com.OnReturns("AttributeExtentY", extentY);
        }

        private bool HasPropertyPut(string member, object value)
        {
            return _com.PropertyPuts.Exists(
                put => (string)put[0] == member && object.Equals(put[1], value));
        }

        // --------------------------------------------------------------
        // Bridge writes: fill_color_animation
        // --------------------------------------------------------------

        [Fact]
        public void BridgeFillColorOnOffUsesPaletteAndExPutsAndSetsFillOnSquare()
        {
            ScriptBatchBase("SquareV3");
            object[] fillPutArgs = null;
            var colourPuts = new List<object[]>();
            var colourExPuts = new List<object[]>();
            _com.On("PropertiesFillColourPut", delegate(object[] args)
            {
                fillPutArgs = args;
                return new ComInvocationResult(null, null);
            });
            _com.On("PropertiesFillColourColourPut", delegate(object[] args)
            {
                colourPuts.Add(args);
                return new ComInvocationResult(null, null);
            });
            _com.On("PropertiesFillColourColourPutEx", delegate(object[] args)
            {
                colourExPuts.Add(args);
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillColorAnimation = new FillColorAnimationProperties
                        {
                            Mode = "on_off",
                            Expressions = new List<string> { "Pump01_Run" },
                            States = new List<FillColorAnimationState>
                            {
                                new FillColorAnimationState { Index = 0, Color = GraphicsColorValue.FromPalette(9) },
                                new FillColorAnimationState { Index = 1, Color = GraphicsColorValue.FromHex("#FF0000", "#00FF00") }
                            }
                        }
                    }
                });

                Assert.NotNull(fillPutArgs);
                Assert.Equal(9, fillPutArgs.Length);
                Assert.Equal((short)0, fillPutArgs[0]);
                Assert.Equal("Pump01_Run", fillPutArgs[1]);
                Assert.Equal("", fillPutArgs[2]);
                Assert.Equal("", fillPutArgs[3]);
                Assert.Equal("", fillPutArgs[4]);
                Assert.Equal("", fillPutArgs[5]);
                Assert.Equal(false, fillPutArgs[6]);
                Assert.IsType<double>(fillPutArgs[7]);
                Assert.Equal(0.0, (double)fillPutArgs[7]);
                Assert.Equal(0.0, (double)fillPutArgs[8]);

                object[] legacy = Assert.Single(colourPuts);
                Assert.Equal((short)0, legacy[0]);
                Assert.Equal((short)9, legacy[1]);
                Assert.Equal((short)0, legacy[2]);
                Assert.Equal((short)0, legacy[3]);

                object[] ex = Assert.Single(colourExPuts);
                Assert.Equal((short)1, ex[0]);
                Assert.Equal(0x00FF0000, ex[1]);
                Assert.Equal(0x0000FF00, ex[2]);
                Assert.Equal((short)0, ex[3]);
                Assert.Equal((short)0, ex[4]);

                Assert.True(HasPropertyPut("AttributeSetFill", true));
            }
        }

        [Fact]
        public void BridgeFillColorThresholdUsesLimitOperatorAndRangeDoubles()
        {
            ScriptBatchBase("CircleV2");
            object[] fillPutArgs = null;
            object[] exArgs = null;
            _com.On("PropertiesFillColourPut", delegate(object[] args)
            {
                fillPutArgs = args;
                return new ComInvocationResult(null, null);
            });
            _com.On("PropertiesFillColourColourPutEx", delegate(object[] args)
            {
                exArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillColorAnimation = new FillColorAnimationProperties
                        {
                            Mode = "threshold",
                            Expressions = new List<string> { "Tank_Level" },
                            RangeEnabled = true,
                            RangeMin = 1.5,
                            RangeMax = 9.5,
                            States = new List<FillColorAnimationState>
                            {
                                new FillColorAnimationState
                                {
                                    Index = 3,
                                    Color = GraphicsColorValue.FromHex("#112233"),
                                    Limit = 42,
                                    Operator = ">="
                                }
                            }
                        }
                    }
                });

                Assert.NotNull(fillPutArgs);
                Assert.Equal((short)3, fillPutArgs[0]);
                Assert.Equal(true, fillPutArgs[6]);
                Assert.Equal(1.5, (double)fillPutArgs[7]);
                Assert.Equal(9.5, (double)fillPutArgs[8]);
                Assert.NotNull(exArgs);
                Assert.Equal((short)3, exArgs[0]);
                Assert.Equal(0x00112233, exArgs[1]);
                Assert.Equal(0x00112233, exArgs[2]);
                Assert.Equal((short)42, exArgs[3]);
                Assert.Equal((short)3, exArgs[4]);
                Assert.True(HasPropertyPut("AttributeSetFill", true));
            }
        }

        [Fact]
        public void BridgeFillColorOnLineDoesNotSetFill()
        {
            ScriptBatchBase("Line");
            _com.OnReturns("PropertiesFillColourPut", null);
            _com.OnReturns("PropertiesFillColourColourPut", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillColorAnimation = new FillColorAnimationProperties
                        {
                            Mode = "on_off",
                            Expressions = new List<string> { "Pump01_Run" },
                            States = new List<FillColorAnimationState>
                            {
                                new FillColorAnimationState { Index = 0, Color = GraphicsColorValue.FromPalette(9) }
                            }
                        }
                    }
                });

                Assert.False(HasPropertyPut("AttributeSetFill", true));
            }
        }

        [Fact]
        public void BridgeFillColorExplicitNullClearsWithLockedSequence()
        {
            ScriptBatchBase("SquareV3");
            object[] fillPutArgs = null;
            _com.On("PropertiesFillColourPut", delegate(object[] args)
            {
                fillPutArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "fill_color_animation" }
                    }
                });

                Assert.NotNull(fillPutArgs);
                Assert.Equal(9, fillPutArgs.Length);
                Assert.Equal((short)0, fillPutArgs[0]);
                Assert.Equal("", fillPutArgs[1]);
                Assert.Equal("", fillPutArgs[2]);
                Assert.Equal("", fillPutArgs[3]);
                Assert.Equal("", fillPutArgs[4]);
                Assert.Equal("", fillPutArgs[5]);
                Assert.Equal(false, fillPutArgs[6]);
                Assert.Equal(0.0, (double)fillPutArgs[7]);
                Assert.Equal(0.0, (double)fillPutArgs[8]);
                Assert.Equal(0, _com.CallCount("PropertiesFillColourColourPut"));
                Assert.Equal(0, _com.CallCount("PropertiesFillColourColourPutEx"));
            }
        }

        // --------------------------------------------------------------
        // Bridge writes: fill_level
        // --------------------------------------------------------------

        [Fact]
        public void BridgeFillLevelPaletteUsesLegacyPut()
        {
            ScriptBatchBase("SquareV3");
            object[] argsSeen = null;
            _com.On("PropertiesFillLevelPut", delegate(object[] args)
            {
                argsSeen = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillLevel = new FillLevelProperties
                        {
                            Expression = "Tank_Level",
                            RangeEnabled = true,
                            RangeMin = 0.0,
                            RangeMax = 100.0,
                            OffsetMin = -5,
                            OffsetMax = 5,
                            Direction = "left",
                            BackgroundColor = GraphicsColorValue.FromPalette(12)
                        }
                    }
                });

                Assert.NotNull(argsSeen);
                Assert.Equal(8, argsSeen.Length);
                Assert.Equal("Tank_Level", argsSeen[0]);
                Assert.Equal(true, argsSeen[1]);
                Assert.Equal(0.0, (double)argsSeen[2]);
                Assert.Equal(100.0, (double)argsSeen[3]);
                Assert.Equal((short)-5, argsSeen[4]);
                Assert.Equal((short)5, argsSeen[5]);
                Assert.Equal((short)2, argsSeen[6]);
                Assert.Equal((short)12, argsSeen[7]);
                Assert.Equal(0, _com.CallCount("PropertiesFillLevelPutEx"));
            }
        }

        [Fact]
        public void BridgeFillLevelTrueColorUsesPutEx()
        {
            ScriptBatchBase("SquareV3");
            object[] argsSeen = null;
            _com.On("PropertiesFillLevelPutEx", delegate(object[] args)
            {
                argsSeen = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillLevel = new FillLevelProperties
                        {
                            Expression = "Tank_Level",
                            Direction = "down",
                            BackgroundColor = GraphicsColorValue.FromHex("#102030", "#405060")
                        }
                    }
                });

                Assert.NotNull(argsSeen);
                Assert.Equal(9, argsSeen.Length);
                Assert.Equal((short)1, argsSeen[6]);
                Assert.Equal(0x00102030, argsSeen[7]);
                Assert.Equal(0x00405060, argsSeen[8]);
                Assert.Equal(0, _com.CallCount("PropertiesFillLevelPut"));
            }
        }

        [Fact]
        public void BridgeFillLevelOmittedBackgroundUsesUnassignedSentinel()
        {
            ScriptBatchBase("SquareV3");
            object[] argsSeen = null;
            _com.On("PropertiesFillLevelPutEx", delegate(object[] args)
            {
                argsSeen = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        FillLevel = new FillLevelProperties { Expression = "Tank_Level" }
                    }
                });

                Assert.NotNull(argsSeen);
                Assert.Equal(unchecked((int)0xFF000000), argsSeen[7]);
                Assert.Equal(unchecked((int)0xFF000000), argsSeen[8]);
            }
        }

        [Fact]
        public void BridgeFillLevelOnTextFailsValidationBeforeAnyPut()
        {
            ScriptBatchBase("Text");
            _com.OnReturns("PropertiesFillLevelPutEx", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate
                    {
                        bridge.ApplyMutationBatch("qq", "Home", new[]
                        {
                            new GraphicsPageMutation
                            {
                                Operation = "set_properties",
                                AnimationNumber = 11,
                                FillLevel = new FillLevelProperties { Expression = "Tank_Level" }
                            }
                        });
                    });

                Assert.Equal("validation_failed", ex.FailureCode.ToWireString());
                Assert.Equal(0, _com.CallCount("PropertiesFillLevelPut"));
                Assert.Equal(0, _com.CallCount("PropertiesFillLevelPutEx"));
                Assert.Equal(0, _com.CallCount("PageSave"));
            }
        }

        [Fact]
        public void BridgeFillLevelExplicitNullClearsWithLockedSequence()
        {
            ScriptBatchBase("SquareV3");
            object[] argsSeen = null;
            _com.On("PropertiesFillLevelPutEx", delegate(object[] args)
            {
                argsSeen = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "fill_level" }
                    }
                });

                Assert.NotNull(argsSeen);
                Assert.Equal(9, argsSeen.Length);
                Assert.Equal("", argsSeen[0]);
                Assert.Equal(false, argsSeen[1]);
                Assert.Equal(0.0, (double)argsSeen[2]);
                Assert.Equal(0.0, (double)argsSeen[3]);
                Assert.Equal((short)0, argsSeen[4]);
                Assert.Equal((short)0, argsSeen[5]);
                Assert.Equal((short)0, argsSeen[6]);
                Assert.Equal(0, argsSeen[7]);
                Assert.Equal(0, argsSeen[8]);
            }
        }

        // --------------------------------------------------------------
        // Bridge writes: display_states
        // --------------------------------------------------------------

        [Fact]
        public void BridgeDisplayStatesUsesDisplayValuePutThenTextPuts()
        {
            ScriptBatchBase("Text");
            object[] putArgs = null;
            var textPuts = new List<object[]>();
            _com.On("PropertiesDisplayValuePut", delegate(object[] args)
            {
                putArgs = args;
                return new ComInvocationResult(null, null);
            });
            _com.On("PropertiesDisplayValueTextPut", delegate(object[] args)
            {
                textPuts.Add(args);
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        DisplayStates = new DisplayStatesProperties
                        {
                            Mode = "multistate",
                            Expressions = new List<string> { "Pump01_Run", "Tank_Level" },
                            States = new List<DisplayStateEntry>
                            {
                                new DisplayStateEntry { Index = 0, Text = "STOPPED" },
                                new DisplayStateEntry { Index = 1, Text = "RUNNING" }
                            }
                        }
                    }
                });

                Assert.NotNull(putArgs);
                Assert.Equal((short)1, putArgs[0]);
                Assert.Equal("Pump01_Run", putArgs[1]);
                Assert.Equal("Tank_Level", putArgs[2]);
                Assert.Equal("", putArgs[3]);
                Assert.Equal("", putArgs[4]);
                Assert.Equal("", putArgs[5]);
                Assert.Equal(2, textPuts.Count);
                Assert.Equal((short)0, textPuts[0][0]);
                Assert.Equal("STOPPED", textPuts[0][1]);
                Assert.Equal((short)1, textPuts[1][0]);
                Assert.Equal("RUNNING", textPuts[1][1]);
            }
        }

        [Fact]
        public void BridgeDisplayStatesOnSquareFailsValidationBeforeAnyPut()
        {
            ScriptBatchBase("SquareV3");
            _com.OnReturns("PropertiesDisplayValuePut", null);

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsMutationBatchException ex = Assert.Throws<GraphicsMutationBatchException>(
                    delegate
                    {
                        bridge.ApplyMutationBatch("qq", "Home", new[]
                        {
                            new GraphicsPageMutation
                            {
                                Operation = "set_properties",
                                AnimationNumber = 11,
                                DisplayStates = new DisplayStatesProperties
                                {
                                    Mode = "on_off",
                                    Expressions = new List<string> { "Pump01_Run" },
                                    States = new List<DisplayStateEntry>
                                    {
                                        new DisplayStateEntry { Index = 0, Text = "OFF" }
                                    }
                                }
                            }
                        });
                    });

                Assert.Equal("validation_failed", ex.FailureCode.ToWireString());
                Assert.Equal(0, _com.CallCount("PropertiesDisplayValuePut"));
                Assert.Equal(0, _com.CallCount("PropertiesDisplayValueTextPut"));
            }
        }

        [Fact]
        public void BridgeDisplayStatesExplicitNullProbesThenEmptiesThenClearsType3()
        {
            ScriptBatchBase("Text");
            var textGets = new List<int>();
            var textPuts = new List<object[]>();
            object[] putArgs = null;
            _com.On("PropertiesDisplayValueTextGet", delegate(object[] args)
            {
                int idx = Convert.ToInt32(args[0]);
                textGets.Add(idx);
                string text = idx == 0 ? "STOPPED" : idx == 1 ? "RUNNING" : string.Empty;
                return new ComInvocationResult(null, new object[] { null, text });
            });
            _com.On("PropertiesDisplayValueTextPut", delegate(object[] args)
            {
                textPuts.Add(args);
                return new ComInvocationResult(null, null);
            });
            _com.On("PropertiesDisplayValuePut", delegate(object[] args)
            {
                putArgs = args;
                return new ComInvocationResult(null, null);
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                bridge.ApplyMutationBatch("qq", "Home", new[]
                {
                    new GraphicsPageMutation
                    {
                        Operation = "set_properties",
                        AnimationNumber = 11,
                        ClearedProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "display_states" }
                    }
                });

                // Slot 0 always probed/emptied; non-empty slot 1 probed/emptied.
                Assert.Contains(0, textGets);
                Assert.Contains(1, textGets);
                Assert.Equal(2, textPuts.Count);
                Assert.Equal((short)0, textPuts[0][0]);
                Assert.Equal("", textPuts[0][1]);
                Assert.Equal((short)1, textPuts[1][0]);
                Assert.Equal("", textPuts[1][1]);
                Assert.NotNull(putArgs);
                Assert.Equal((short)3, putArgs[0]);
                Assert.Equal("", putArgs[1]);
                Assert.Equal("", putArgs[2]);
                Assert.Equal("", putArgs[3]);
                Assert.Equal("", putArgs[4]);
                Assert.Equal("", putArgs[5]);

                // TextPut-before-final-Put order.
                IReadOnlyList<string> calls = _com.Calls;
                int lastTextPut = -1;
                int finalPut = -1;
                for (int i = 0; i < calls.Count; i++)
                {
                    if (calls[i] == "PropertiesDisplayValueTextPut") lastTextPut = i;
                    if (calls[i] == "PropertiesDisplayValuePut") finalPut = i;
                }

                Assert.True(lastTextPut >= 0 && finalPut > lastTextPut);
            }
        }

        // --------------------------------------------------------------
        // Bridge inspect read-back
        // --------------------------------------------------------------

        [Fact]
        public void EnumerateSquareReadsFillColorThresholdAndFillLevel()
        {
            ScriptSingleObjectPage("SquareV3", 6);
            ScriptGeometry(10, 20, 110, 70);

            _com.On("PropertiesFillColourGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[]
                {
                    (short)3, "Tank_Level", "", "", "", "", true, 0.0, 100.0
                });
            });
            _com.On("PropertiesFillColourColourGetEx", delegate(object[] args)
            {
                int idx = Convert.ToInt32(args[0]);
                if (idx == 0)
                {
                    // ADR-0020 §6 persistence quirk: idx 0 GetEx fails after reopen.
                    throw new ComInvocationException("PropertiesFillColourColourGetEx", DispEException);
                }

                if (idx == 2)
                {
                    return new ComInvocationResult(null, new object[]
                    {
                        null, unchecked((int)0xFF000000), unchecked((int)0xFF000000), (short)0, (short)0
                    });
                }

                if (idx == 1)
                {
                    return new ComInvocationResult(null, new object[]
                    {
                        null, 0x00FF0000, 0x0000FF00, (short)42, (short)1
                    });
                }

                if (idx == 3)
                {
                    return new ComInvocationResult(null, new object[]
                    {
                        null, 0x00112233, 0x00112233, (short)9, (short)3
                    });
                }

                throw new ComInvocationException("PropertiesFillColourColourGetEx", DispEException);
            });
            _com.On("PropertiesFillLevelGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[]
                {
                    "Tank_Level", true, 0.0, 100.0, (short)-5, (short)5, (short)2, 0x00102030, 0x00405060
                });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.NotNull(obj.FillColorAnimation);
                Assert.Equal("threshold", obj.FillColorAnimation.Mode);
                Assert.Equal(3, obj.FillColorAnimation.ModeCode);
                Assert.Equal(new[] { "Tank_Level" }, obj.FillColorAnimation.Expressions);
                Assert.True(obj.FillColorAnimation.RangeEnabled);
                Assert.Equal(100.0, obj.FillColorAnimation.RangeMax);
                // idx0 (COM failure) and idx2 (unassigned sentinel) skipped.
                Assert.Equal(2, obj.FillColorAnimation.States.Count);
                Assert.Equal(1, obj.FillColorAnimation.States[0].Index);
                Assert.Equal("#FF0000", obj.FillColorAnimation.States[0].Color.Hex);
                Assert.Equal("#00FF00", obj.FillColorAnimation.States[0].Color.FlashHex);
                Assert.Equal(42, obj.FillColorAnimation.States[0].Limit);
                Assert.Equal(">", obj.FillColorAnimation.States[0].Operator);
                Assert.Equal(3, obj.FillColorAnimation.States[1].Index);
                Assert.Equal(">=", obj.FillColorAnimation.States[1].Operator);

                Assert.NotNull(obj.FillLevel);
                Assert.Equal("Tank_Level", obj.FillLevel.Expression);
                Assert.Equal("left", obj.FillLevel.Direction);
                Assert.Equal(2, obj.FillLevel.DirectionCode);
                Assert.Equal(-5, obj.FillLevel.OffsetMin);
                Assert.NotNull(obj.FillLevel.BackgroundColor);
                Assert.Equal("#102030", obj.FillLevel.BackgroundColor.Hex);
                Assert.Equal("#405060", obj.FillLevel.BackgroundColor.FlashHex);
            }
        }

        [Fact]
        public void EnumerateUnanimatedSquareOmitsFillAnimations()
        {
            ScriptSingleObjectPage("SquareV3", 6);
            ScriptGeometry(10, 20, 110, 70);

            _com.On("PropertiesFillColourGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[]
                {
                    (short)0, "", "", "", "", "", true, 0.0, 0.0
                });
            });
            _com.On("PropertiesFillLevelGetEx", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[]
                {
                    "", false, 0.0, 0.0, (short)0, (short)0, (short)0,
                    unchecked((int)0xFF000000), unchecked((int)0xFF000000)
                });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Null(obj.FillColorAnimation);
                Assert.Null(obj.FillLevel);
                Assert.Equal(0, _com.CallCount("PropertiesFillColourColourGetEx"));
            }
        }

        [Fact]
        public void EnumerateTextReadsDisplayStatesOnlyWhenAnimated()
        {
            ScriptSingleObjectPage("Text", 4);
            ScriptGeometry(100, 120, 300, 220);

            _com.On("PropertiesFillColourGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[]
                {
                    (short)0, "", "", "", "", "", true, 0.0, 0.0
                });
            });
            _com.On("PropertiesDisplayValueGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[]
                {
                    (short)0, "Pump01_Run", "", "", "", ""
                });
            });
            _com.On("PropertiesDisplayValueTextGet", delegate(object[] args)
            {
                int idx = Convert.ToInt32(args[0]);
                string text = idx == 0 ? "STOPPED" : idx == 1 ? "RUNNING" : string.Empty;
                return new ComInvocationResult(null, new object[] { null, text });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.NotNull(obj.DisplayStates);
                Assert.Equal("on_off", obj.DisplayStates.Mode);
                Assert.Equal(0, obj.DisplayStates.ModeCode);
                Assert.Equal(new[] { "Pump01_Run" }, obj.DisplayStates.Expressions);
                Assert.Equal(2, obj.DisplayStates.States.Count);
                Assert.Equal("STOPPED", obj.DisplayStates.States[0].Text);
                Assert.Equal("RUNNING", obj.DisplayStates.States[1].Text);
                // fill_level is gated off Text-class objects.
                Assert.Equal(0, _com.CallCount("PropertiesFillLevelGetEx"));
                Assert.Null(obj.FillLevel);
                Assert.Null(obj.FillColorAnimation);
            }
        }

        [Fact]
        public void EnumeratePlainTextWithEmptyDisplayExprOmitsDisplayStates()
        {
            ScriptSingleObjectPage("Text", 4);
            ScriptGeometry(100, 120, 300, 220);

            _com.On("PropertiesFillColourGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[]
                {
                    (short)0, "", "", "", "", "", true, 0.0, 0.0
                });
            });
            _com.On("PropertiesDisplayValueGet", delegate(object[] args)
            {
                return new ComInvocationResult(null, new object[]
                {
                    (short)0, "", "", "", "", ""
                });
            });

            using (GraphicsBuilderBridge bridge = CreateBridge())
            {
                GraphicsPageObject obj = Assert.Single(bridge.EnumeratePageObjects("qq", "Home"));

                Assert.Null(obj.DisplayStates);
                Assert.Equal(0, _com.CallCount("PropertiesDisplayValueTextGet"));
            }
        }

        // --------------------------------------------------------------
        // inspect_graphics_page mapping (library service)
        // --------------------------------------------------------------

        [Fact]
        public void InspectEmitsFillAndDisplayAnimationsAsWireDictionaries()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 11,
                    ObjectType = "SquareV3",
                    FillColorAnimation = new FillColorAnimationProperties
                    {
                        Mode = "threshold",
                        Expressions = new List<string> { "Tank_Level" },
                        RangeEnabled = true,
                        RangeMin = 0.0,
                        RangeMax = 100.0,
                        States = new List<FillColorAnimationState>
                        {
                            new FillColorAnimationState
                            {
                                Index = 1,
                                Color = GraphicsColorValue.FromHex("#FF0000", "#00FF00"),
                                Limit = 42,
                                Operator = ">"
                            },
                            new FillColorAnimationState
                            {
                                Index = 2,
                                Color = GraphicsColorValue.FromPalette(9)
                            }
                        }
                    },
                    FillLevel = new FillLevelProperties
                    {
                        Expression = "Tank_Level",
                        RangeEnabled = true,
                        RangeMin = 0.0,
                        RangeMax = 100.0,
                        OffsetMin = -5,
                        OffsetMax = 5,
                        Direction = "left",
                        BackgroundColor = GraphicsColorValue.FromHex("#102030")
                    }
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 12,
                    ObjectType = "Text",
                    DisplayStates = new DisplayStatesProperties
                    {
                        Mode = "on_off",
                        Expressions = new List<string> { "Pump01_Run" },
                        States = new List<DisplayStateEntry>
                        {
                            new DisplayStateEntry { Index = 0, Text = "STOPPED" },
                            new DisplayStateEntry { Index = 1, Text = "RUNNING" }
                        }
                    }
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 13,
                    ObjectType = "SquareV3"
                }
            };

            ToolResult result = CallInspect();
            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> objects = Rows(data["objects"]);
            Assert.Equal(3, objects.Count);

            Dictionary<string, object> fill = (Dictionary<string, object>)objects[0]["fill_color_animation"];
            Assert.Equal("threshold", fill["mode"]);
            Assert.Equal(new List<object> { "Tank_Level" }, (List<object>)fill["expressions"]);
            Assert.Equal(true, fill["range_enabled"]);
            Assert.Equal(100.0, fill["range_max"]);
            List<Dictionary<string, object>> states = Rows(fill["states"]);
            Assert.Equal(2, states.Count);
            Assert.Equal(1, states[0]["index"]);
            Dictionary<string, object> flashing = (Dictionary<string, object>)states[0]["color"];
            Assert.Equal("#FF0000", flashing["color"]);
            Assert.Equal("#00FF00", flashing["flash_color"]);
            Assert.Equal(42, states[0]["limit"]);
            Assert.Equal(">", states[0]["operator"]);
            Assert.Equal(9, states[1]["color"]);

            Dictionary<string, object> level = (Dictionary<string, object>)objects[0]["fill_level"];
            Assert.Equal("Tank_Level", level["expression"]);
            Assert.Equal("left", level["direction"]);
            Assert.Equal(2, level["direction_code"]);
            Assert.Equal("#102030", level["background_color"]);
            Assert.Equal(-5, level["offset_min"]);

            Dictionary<string, object> display = (Dictionary<string, object>)objects[1]["display_states"];
            Assert.Equal("on_off", display["mode"]);
            Assert.Equal(new List<object> { "Pump01_Run" }, (List<object>)display["expressions"]);
            List<Dictionary<string, object>> displayStates = Rows(display["states"]);
            Assert.Equal(2, displayStates.Count);
            Assert.Equal("STOPPED", displayStates[0]["text"]);
            Assert.Equal("RUNNING", displayStates[1]["text"]);

            Assert.False(objects[2].ContainsKey("fill_color_animation"));
            Assert.False(objects[2].ContainsKey("fill_level"));
            Assert.False(objects[2].ContainsKey("display_states"));
            Assert.False(objects[0].ContainsKey("display_states"));
            Assert.False(objects[1].ContainsKey("fill_level"));
        }

        [Fact]
        public void InspectGatesFillLevelAndDisplayStatesByClass()
        {
            _bridge.PageObjects = new List<GraphicsPageObject>
            {
                // A mis-gated bridge DTO on an incompatible class must not leak.
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 21,
                    ObjectType = "Text",
                    FillLevel = new FillLevelProperties { Expression = "Tank_Level", Direction = "up" }
                },
                new GraphicsPageObject
                {
                    ProjectName = MainProject,
                    PageName = "Home",
                    AnimationNumber = 22,
                    ObjectType = "SquareV3",
                    DisplayStates = new DisplayStatesProperties
                    {
                        Mode = "on_off",
                        Expressions = new List<string> { "Pump01_Run" },
                        States = new List<DisplayStateEntry>
                        {
                            new DisplayStateEntry { Index = 0, Text = "OFF" }
                        }
                    }
                }
            };

            ToolResult result = CallInspect();
            Dictionary<string, object> data = Data(result);
            List<Dictionary<string, object>> objects = Rows(data["objects"]);

            Assert.False(objects[0].ContainsKey("fill_level"));
            Assert.False(objects[1].ContainsKey("display_states"));
        }
    }
}
