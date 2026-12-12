using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Offline dispatch tests for <c>search_graphics_library</c>
    /// (ticket #39, ADR-0019 + Spike B addendum) through
    /// <see cref="ToolRegistry"/> against temp Main -&gt; Include -&gt;
    /// Leaf fixture Projects whose <c>.ctt</c>/<c>.ctl</c>/<c>.ctm</c>
    /// files are synthetic Spike-B directory buffers. The real install,
    /// Graphics Builder COM, and real Citect files are never touched;
    /// the fake bridge's call log must stay empty in every test.
    ///
    /// Fixture catalog (13 live entries):
    /// MainProj: mainstyle.ctt [blank@HD1080, dashboard@HD1080],
    /// valves.ctl [Valve_1, Valve_2, (OldValve dead)],
    /// motors.ctm [Motor_1, Motor_2], SYMBOL.DBF [valve_dbf_only,
    /// VALVES/Valve_1 duplicate of the .ctl entry];
    /// IncludeProj: incstyle.ctt [blank@XGA], tanks.ctl [Tank_1,
    /// Tank_Level], pumps.ctm [Pump_1];
    /// LeafProj: leaf.ctt [leaf@HD1080], gauges.ctl [Gauge_1].
    /// </summary>
    public sealed class SearchGraphicsLibraryToolTests : IDisposable
    {
        private const string MainProject = "MainProj";
        private const string IncludeProject = "IncludeProj";
        private const string LeafProject = "LeafProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly FakeCitectHostEnvironment _host;
        private readonly FakeGraphicsBuilderBridge _bridge;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public SearchGraphicsLibraryToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpSearchGraphicsLibraryTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            Directory.CreateDirectory(_userRoot);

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
            _host.Projects[LeafProject] = ProjectDir(LeafProject);

            _bridge = new FakeGraphicsBuilderBridge();
            _registry = new ToolRegistry();
            _registry.Register(SearchGraphicsLibraryTool.CreateDefinition());

            _context = new ToolContext(_host, _bridge, null);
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
        // Fixture projects
        // --------------------------------------------------------------

        private void BuildProjects()
        {
            string fixture = LocateFixtureDirectory();

            string mainDir = ProjectDir(MainProject);
            Directory.CreateDirectory(mainDir);
            WriteLibrary(mainDir, "mainstyle.ctt", "blank@HD1080", "dashboard@HD1080");
            WriteLibrary(mainDir, "valves.ctl",
                SyntheticCitectLibrary.Live("Valve_1"),
                SyntheticCitectLibrary.Dead("OldValve"),
                SyntheticCitectLibrary.Live("Valve_2"));
            WriteLibrary(mainDir, "motors.ctm", "Motor_1", "Motor_2");
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(mainDir, "SYMBOL.DBF"));
            RewriteTable(mainDir, "SYMBOL.DBF",
                Row(
                    Tuple.Create("TYPE", "Symbol"),
                    Tuple.Create("PROJECT", "MainProj"),
                    Tuple.Create("LIBRARY", "valves"),
                    Tuple.Create("SYMBOLNAME", "valve_dbf_only")),
                Row(
                    Tuple.Create("TYPE", "Symbol"),
                    Tuple.Create("PROJECT", "MainProj"),
                    Tuple.Create("LIBRARY", "VALVES"),
                    Tuple.Create("SYMBOLNAME", "Valve_1")));
            WriteIncludeDbf(mainDir, IncludeProject);

            string includeDir = ProjectDir(IncludeProject);
            Directory.CreateDirectory(includeDir);
            WriteLibrary(includeDir, "incstyle.ctt", "blank@XGA");
            WriteLibrary(includeDir, "tanks.ctl", "Tank_1", "Tank_Level");
            WriteLibrary(includeDir, "pumps.ctm", "Pump_1");
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(includeDir, "SYMBOL.DBF"));
            RewriteTable(includeDir, "SYMBOL.DBF");
            WriteIncludeDbf(includeDir, LeafProject);

            string leafDir = ProjectDir(LeafProject);
            Directory.CreateDirectory(leafDir);
            WriteLibrary(leafDir, "leaf.ctt", "leaf@HD1080");
            WriteLibrary(leafDir, "gauges.ctl", "Gauge_1");
            File.Copy(Path.Combine(fixture, "SYMBOL.DBF"), ProjectFile(leafDir, "SYMBOL.DBF"));
            RewriteTable(leafDir, "SYMBOL.DBF");
            WriteIncludeDbf(leafDir);
        }

        private static void WriteLibrary(string projectDirectory, string fileName, params string[] liveNames)
        {
            File.WriteAllBytes(
                Path.Combine(projectDirectory, fileName),
                SyntheticCitectLibrary.BuildLibraryBytes(liveNames));
        }

        private static void WriteLibrary(string projectDirectory, string fileName, params SyntheticCitectLibrary.RecordSpec[] records)
        {
            File.WriteAllBytes(
                Path.Combine(projectDirectory, fileName),
                SyntheticCitectLibrary.BuildLibraryBytes(records));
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

        private static byte[] CraftIncludeBytes(IList<string> includeNames)
        {
            const int headerLength = 97;
            const int recordLength = 113;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(includeNames.Count), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)recordLength), 0, header, 10, 2);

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

        private void WriteIncludeDbf(string projectDirectory, params string[] includeNames)
        {
            Directory.CreateDirectory(projectDirectory);
            File.WriteAllBytes(
                Path.Combine(projectDirectory, "INCLUDE.DBF"),
                CraftIncludeBytes(includeNames.ToList()));
        }

        private static void BumpStamp(string path)
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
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

        private string ProjectFile(string projectDirectory, params string[] parts)
        {
            string path = projectDirectory;
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private ToolResult Call(Dictionary<string, object> arguments)
        {
            return _registry.Dispatch("search_graphics_library", arguments, _context);
        }

        private static Dictionary<string, object> Data(ToolResult result)
        {
            Assert.True(result.Ok, result.Error != null ? result.Error.Message : "expected success");
            return (Dictionary<string, object>)result.Data;
        }

        private static List<Dictionary<string, object>> Entries(Dictionary<string, object> data)
        {
            return ((List<object>)data["entries"]).Cast<Dictionary<string, object>>().ToList();
        }

        private static List<string> EntryNames(Dictionary<string, object> data)
        {
            return Entries(data).Select(e => Convert.ToString(e["name"])).ToList();
        }

        private static string ErrorCode(ToolResult result)
        {
            Assert.False(result.Ok);
            return result.Error.Code.ToWireString();
        }

        // --------------------------------------------------------------
        // Catalog coverage, dedupe, chain order
        // --------------------------------------------------------------

        [Fact]
        public void SearchReturnsFullChainCatalogWithKindMappingAndDedupedSymbols()
        {
            Dictionary<string, object> data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject }
            }));

            Assert.Equal(MainProject, data["project_name"]);
            Assert.Null(data["query"]);
            Assert.Null(data["kind"]);
            Assert.Null(data["library"]);
            Assert.False((bool)data["cached"]);
            Assert.Equal(13, data["total_count"]);
            Assert.False((bool)data["truncated"]);
            Assert.Equal(50, data["limit"]);
            Assert.Equal(0, data["offset"]);
            Assert.Equal(
                new object[] { MainProject, IncludeProject, LeafProject },
                ((List<object>)data["chain_projects"]).ToArray());

            Dictionary<string, object> counts = (Dictionary<string, object>)data["kind_counts"];
            Assert.Equal(4, counts["template"]);
            Assert.Equal(6, counts["symbol"]);
            Assert.Equal(3, counts["super_genie"]);

            List<Dictionary<string, object>> entries = Entries(data);
            Assert.Equal(13, entries.Count);

            // Dead .ctl slot is catalogued nowhere.
            Assert.DoesNotContain(entries, e => string.Equals(Convert.ToString(e["name"]), "OldValve", StringComparison.OrdinalIgnoreCase));
            // SYMBOL.DBF Valve_1 row dedupes against the valves.ctl entry.
            Assert.Single(entries, e => string.Equals(Convert.ToString(e["name"]), "Valve_1", StringComparison.OrdinalIgnoreCase));

            Dictionary<string, object> template = Assert.Single(entries, e => string.Equals(Convert.ToString(e["name"]), "blank@HD1080"));
            Assert.Equal("template", template["kind"]);
            Assert.Equal("mainstyle", template["library"]);
            Assert.Equal("mainstyle.ctt", template["library_file"]);
            Assert.Equal("mainstyle.ctt", template["file_name"]);
            Assert.Equal(MainProject, template["source_project"]);
            Assert.Equal(0, template["search_order"]);

            Dictionary<string, object> super = Assert.Single(entries, e => string.Equals(Convert.ToString(e["name"]), "Pump_1"));
            Assert.Equal("super_genie", super["kind"]);
            Assert.Equal("pumps", super["library"]);
            Assert.Equal("pumps.ctm", super["library_file"]);
            Assert.Equal(IncludeProject, super["source_project"]);
            Assert.Equal(1, super["search_order"]);

            Dictionary<string, object> gauge = Assert.Single(entries, e => string.Equals(Convert.ToString(e["name"]), "Gauge_1"));
            Assert.Equal("symbol", gauge["kind"]);
            Assert.Equal(LeafProject, gauge["source_project"]);
            Assert.Equal(2, gauge["search_order"]);

            // DBF-only symbol survives with its stored fields.
            Dictionary<string, object> dbfOnly = Assert.Single(entries, e => string.Equals(Convert.ToString(e["name"]), "valve_dbf_only"));
            Assert.Equal("symbol", dbfOnly["kind"]);
            Assert.Equal("Symbol", dbfOnly["type"]);
            Assert.Equal("MainProj", dbfOnly["project"]);
            Assert.Equal("valve_dbf_only", dbfOnly["symbol_name"]);
            Assert.Equal("valves", dbfOnly["library"]);
            Assert.Equal("valves.ctl", dbfOnly["file_name"]);

            // Own Project first (DFS): the first entry is a MainProj template.
            Assert.Equal(MainProject, entries[0]["source_project"]);
            Assert.Equal(LeafProject, entries[entries.Count - 1]["source_project"]);

            // Metadata-only offline search: zero Builder COM contact.
            Assert.Empty(_bridge.CallLog);
        }

        // --------------------------------------------------------------
        // Query / kind / library filtering
        // --------------------------------------------------------------

        [Fact]
        public void SearchQueryIsCaseInsensitiveSubstring()
        {
            Dictionary<string, object> data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "query", "VALVE" }
            }));

            Assert.Equal("VALVE", data["query"]);
            Assert.Equal(3, data["total_count"]);
            Assert.Equal(
                new[] { "Valve_1", "Valve_2", "valve_dbf_only" },
                EntryNames(data).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray());
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void SearchMultiTokenQueryMatchesAcrossNameLibraryAndSourceProject()
        {
            // "motor" hits the names, "motors" the library stem.
            Dictionary<string, object> data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "query", "motor motors" }
            }));
            Assert.Equal(new[] { "Motor_1", "Motor_2" }, EntryNames(data).ToArray());

            // "pump" hits the name, "includeproj" the source project.
            data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "query", "pump includeproj" }
            }));
            Assert.Equal(new[] { "Pump_1" }, EntryNames(data).ToArray());

            // Every token must match somewhere: no Tank lives in LeafProj.
            data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "query", "tank leafproj" }
            }));
            Assert.Equal(0, data["total_count"]);

            // "gauge" hits the name, "leaf" the source project (LeafProj).
            data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "query", "gauge leaf" }
            }));
            Assert.Equal(new[] { "Gauge_1" }, EntryNames(data).ToArray());
        }

        [Fact]
        public void SearchKindFiltersTemplateSymbolAndSuperGenie()
        {
            Dictionary<string, object> data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "kind", "template" }
            }));
            Assert.Equal("template", data["kind"]);
            Assert.Equal(4, data["total_count"]);
            Assert.All(Entries(data), e => Assert.Equal("template", e["kind"]));
            Assert.Equal(
                new[] { "blank@HD1080", "blank@XGA", "dashboard@HD1080", "leaf@HD1080" },
                EntryNames(data).OrderBy(n => n, StringComparer.Ordinal).ToArray());

            data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "kind", "symbol" }
            }));
            Assert.Equal(6, data["total_count"]);
            Assert.All(Entries(data), e => Assert.Equal("symbol", e["kind"]));

            data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "kind", "SUPER_GENIE" }
            }));
            Assert.Equal("super_genie", data["kind"]);
            Assert.Equal(3, data["total_count"]);
            Assert.All(Entries(data), e => Assert.Equal("super_genie", e["kind"]));
        }

        [Fact]
        public void SearchKindGenieMatchesSymbolAndSuperGenieSuperset()
        {
            Dictionary<string, object> data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "kind", "genie" }
            }));

            Assert.Equal("genie", data["kind"]);
            Assert.Equal(9, data["total_count"]);
            Assert.All(Entries(data), e => Assert.NotEqual("template", e["kind"]));
            Assert.Contains(Entries(data), e => string.Equals(Convert.ToString(e["kind"]), "super_genie"));
            Assert.Contains(Entries(data), e => string.Equals(Convert.ToString(e["kind"]), "symbol"));
            Assert.DoesNotContain(Entries(data), e => string.Equals(Convert.ToString(e["kind"]), "genie"));

            Dictionary<string, object> counts = (Dictionary<string, object>)data["kind_counts"];
            Assert.Equal(6, counts["symbol"]);
            Assert.Equal(3, counts["super_genie"]);
            Assert.Equal(0, counts["template"]);
        }

        [Fact]
        public void SearchLibraryFilterMatchesStemCaseInsensitivelyAndStripsExtension()
        {
            Dictionary<string, object> data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "library", "VALVES.ctl" }
            }));

            Assert.Equal("VALVES", data["library"]);
            Assert.Equal(3, data["total_count"]);
            Assert.All(Entries(data), e => Assert.Equal("valves", e["library"]));

            data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "library", "motors" },
                { "kind", "super_genie" }
            }));
            Assert.Equal(new[] { "Motor_1", "Motor_2" }, EntryNames(data).ToArray());

            data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "library", "no_such_library" }
            }));
            Assert.Equal(0, data["total_count"]);
            Assert.Empty(Entries(data));
        }

        [Fact]
        public void SearchInvalidKindFailsValidation()
        {
            ToolResult result = Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "kind", "page" }
            });

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Empty(_bridge.CallLog);
        }

        // --------------------------------------------------------------
        // Pagination / limit handling
        // --------------------------------------------------------------

        [Fact]
        public void SearchPaginatesWithLimitOffsetAndTruncated()
        {
            Dictionary<string, object> first = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "limit", 5 },
                { "offset", 0 }
            }));
            Assert.Equal(13, first["total_count"]);
            Assert.True((bool)first["truncated"]);
            Assert.Equal(5, Entries(first).Count);

            Dictionary<string, object> middle = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "limit", 2 },
                { "offset", 10 }
            }));
            Assert.True((bool)middle["truncated"]);
            Assert.Equal(new[] { "Pump_1", "leaf@HD1080" }, EntryNames(middle).ToArray());

            Dictionary<string, object> last = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "limit", 5 },
                { "offset", 12 }
            }));
            Assert.False((bool)last["truncated"]);
            Assert.Equal(new[] { "Gauge_1" }, EntryNames(last).ToArray());

            Dictionary<string, object> beyond = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "limit", 5 },
                { "offset", 99 }
            }));
            Assert.False((bool)beyond["truncated"]);
            Assert.Empty(Entries(beyond));
        }

        [Fact]
        public void SearchClampsLimitToMax500AndRejectsNegativePaging()
        {
            Dictionary<string, object> data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "limit", 9999 }
            }));
            Assert.Equal(500, data["limit"]);
            Assert.Equal(13, Entries(data).Count);

            ToolResult negativeLimit = Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "limit", -1 }
            });
            Assert.Equal("validation_failed", ErrorCode(negativeLimit));

            ToolResult negativeOffset = Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "offset", -1 }
            });
            Assert.Equal("validation_failed", ErrorCode(negativeOffset));
        }

        // --------------------------------------------------------------
        // Cache + invalidation
        // --------------------------------------------------------------

        [Fact]
        public void SearchCachesCatalogAndReportsCachedOnSecondCall()
        {
            Dictionary<string, object> args = new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "query", "valve" }
            };

            Dictionary<string, object> first = Data(Call(args));
            Assert.False((bool)first["cached"]);

            Dictionary<string, object> second = Data(Call(args));
            Assert.True((bool)second["cached"]);
            Assert.Equal(EntryNames(first), EntryNames(second));

            // A different filter still hits the same cached catalog.
            Dictionary<string, object> filtered = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "kind", "template" }
            }));
            Assert.True((bool)filtered["cached"]);
            Assert.Equal(4, filtered["total_count"]);

            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void SearchInvalidatesCacheWhenLibraryFileChanges()
        {
            Dictionary<string, object> args = new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "query", "valve" }
            };

            Assert.False((bool)Data(Call(args))["cached"]);
            Assert.True((bool)Data(Call(args))["cached"]);

            string valvesPath = ProjectFile(ProjectDir(MainProject), "valves.ctl");
            WriteLibrary(ProjectDir(MainProject), "valves.ctl",
                SyntheticCitectLibrary.Live("Valve_1"),
                SyntheticCitectLibrary.Live("Valve_2"),
                SyntheticCitectLibrary.Live("Valve_3"));
            BumpStamp(valvesPath);

            Dictionary<string, object> after = Data(Call(args));
            Assert.False((bool)after["cached"]);
            Assert.Equal(4, after["total_count"]);
            Assert.Contains("Valve_3", EntryNames(after));

            Assert.True((bool)Data(Call(args))["cached"]);
        }

        [Fact]
        public void SearchInvalidatesCacheWhenIncludeDbfChanges()
        {
            Dictionary<string, object> args = new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "query", "tank" }
            };

            Dictionary<string, object> before = Data(Call(args));
            Assert.False((bool)before["cached"]);
            Assert.Equal(2, before["total_count"]);
            Assert.True((bool)Data(Call(args))["cached"]);

            string mainDir = ProjectDir(MainProject);
            WriteIncludeDbf(mainDir);
            BumpStamp(ProjectFile(mainDir, "INCLUDE.DBF"));

            Dictionary<string, object> after = Data(Call(args));
            Assert.False((bool)after["cached"]);
            Assert.Equal(0, after["total_count"]);
            Assert.Equal(
                new object[] { MainProject },
                ((List<object>)after["chain_projects"]).ToArray());
        }

        // --------------------------------------------------------------
        // include_preview cap
        // --------------------------------------------------------------

        [Fact]
        public void SearchIncludePreviewExplicitLimitAboveFiveFailsValidation()
        {
            ToolResult result = Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "include_preview", true },
                { "limit", 6 }
            });

            Assert.Equal("validation_failed", ErrorCode(result));
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void SearchIncludePreviewDefaultsLimitToFive()
        {
            Dictionary<string, object> data = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "include_preview", true }
            }));

            Assert.True((bool)data["include_preview"]);
            Assert.Equal(5, data["limit"]);
            Assert.Equal(13, data["total_count"]);
            Assert.True((bool)data["truncated"]);
            Assert.Equal(5, Entries(data).Count);
            Assert.All(Entries(data), e => Assert.Null(e["preview"]));
            Assert.Empty(_bridge.CallLog);

            Dictionary<string, object> atCap = Data(Call(new Dictionary<string, object>
            {
                { "project_name", MainProject },
                { "include_preview", true },
                { "limit", 5 }
            }));
            Assert.Equal(5, atCap["limit"]);
            Assert.Equal(5, Entries(atCap).Count);
        }

        [Fact]
        public void SearchLockedLibraryFile_WarnsAndDoesNotCacheDegradedCatalog()
        {
            // Medium #1 regression: an exclusively locked .ctl during
            // catalog build emits a non-blocking warning and must NOT
            // poison the session cache; after unlock the next call
            // returns all entries (uncached) and then caches cleanly.
            string valvesPath = ProjectFile(ProjectDir(MainProject), "valves.ctl");
            Dictionary<string, object> args = new Dictionary<string, object>
            {
                { "project_name", MainProject }
            };

            ToolResult lockedResult;
            using (FileStream held = new FileStream(valvesPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                lockedResult = Call(args);
            }

            Dictionary<string, object> locked = Data(lockedResult);
            Assert.False((bool)locked["cached"]);
            Assert.True((int)locked["total_count"] < 13, "expected degraded catalog under lock, got " + locked["total_count"]);
            Assert.Contains(lockedResult.Warnings, w => w.Contains("library_read_failed"));

            Dictionary<string, object> after = Data(Call(args));
            Assert.False((bool)after["cached"], "degraded catalog must not have been cached");
            Assert.Equal(13, after["total_count"]);
            Assert.Contains("Valve_1", EntryNames(after));
            Assert.Contains("Valve_2", EntryNames(after));

            Dictionary<string, object> cached = Data(Call(args));
            Assert.True((bool)cached["cached"]);
            Assert.Equal(13, cached["total_count"]);
            Assert.Empty(_bridge.CallLog);
        }

        [Fact]
        public void SearchMissingProjectFailsNotFound()
        {
            ToolResult result = Call(new Dictionary<string, object>
            {
                { "project_name", "NoSuchProj" }
            });

            Assert.Equal("not_found", ErrorCode(result));
            Assert.Empty(_bridge.CallLog);
        }
    }
}
