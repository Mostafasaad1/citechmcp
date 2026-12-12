using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// End-to-end tests for the generic Topology tools through the dispatch
    /// boundary against temp copies of the captured minimal-project fixture.
    /// The real install Example project is never written to.
    /// </summary>
    public sealed class TopologyDbfToolTests : IDisposable
    {
        private const string ProjectName = "TestProj";

        private readonly string _root;
        private readonly string _userRoot;
        private readonly string _projectDirectory;
        private readonly string _locksDirectory;
        private readonly string _backupsDirectory;
        private readonly FakeCitectHostEnvironment _host;
        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;

        public TopologyDbfToolTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpTopologyTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            _projectDirectory = Path.Combine(_userRoot, ProjectName);
            _locksDirectory = Path.Combine(_root, "AppData", "CitechMcp", "locks");
            _backupsDirectory = Path.Combine(_root, "AppData", "CitechMcp", "backups");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_locksDirectory);
            Directory.CreateDirectory(_backupsDirectory);

            string fixtureDirectory = LocateFixtureDirectory();
            foreach (string file in Directory.GetFiles(fixtureDirectory))
            {
                File.Copy(file, Path.Combine(_projectDirectory, Path.GetFileName(file)));
            }

            _host = new FakeCitectHostEnvironment
            {
                CitectHome = Path.Combine(_root, "Install"),
                UserRoot = _userRoot,
                StudioRunning = false,
                GraphicsBuilderRunning = false
            };
            _host.Projects[ProjectName] = _projectDirectory;
            _host.Projects["System"] = _projectDirectory;
            _host.Projects["Custom_Include"] = _projectDirectory;

            _registry = new ToolRegistry();
            _registry.Register(DescribeTableTool.CreateDefinition());
            _registry.Register(ListRecordsTool.CreateDefinition());
            _registry.Register(UpsertRecordTool.CreateDefinition());
            _registry.Register(DeleteRecordTool.CreateDefinition());

            _context = new ToolContext(_host, new FakeGraphicsBuilderBridge(), null)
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
        // Helpers
        // --------------------------------------------------------------

        private ToolResult Call(string tool, Dictionary<string, object> arguments)
        {
            return _registry.Dispatch(tool, arguments, _context);
        }

        private static Dictionary<string, object> Args(params object[] nameValues)
        {
            Dictionary<string, object> args = new Dictionary<string, object>();
            for (int i = 0; i + 1 < nameValues.Length; i += 2)
            {
                args[(string)nameValues[i]] = nameValues[i + 1];
            }

            return args;
        }

        private static Dictionary<string, object> DataOf(ToolResult result)
        {
            Assert.True(result.Ok, result.Ok ? string.Empty : result.Error.Code + ": " + result.Error.Message);
            return Assert.IsType<Dictionary<string, object>>(result.Data);
        }

        private static Dictionary<string, object> ErrorDetailsOf(ToolResult result)
        {
            Assert.False(result.Ok);
            Assert.NotNull(result.Error);
            return Assert.IsType<Dictionary<string, object>>(result.Error.Details);
        }

        private static List<Dictionary<string, object>> RecordsOf(Dictionary<string, object> data)
        {
            List<Dictionary<string, object>> rows = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(data["records"]))
            {
                rows.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return rows;
        }

        private static List<Dictionary<string, object>> IssuesOf(Dictionary<string, object> details)
        {
            List<Dictionary<string, object>> issues = new List<Dictionary<string, object>>();
            foreach (object item in Assert.IsType<List<object>>(details["issues"]))
            {
                issues.Add(Assert.IsType<Dictionary<string, object>>(item));
            }

            return issues;
        }

        private ToolResult Upsert(string table, Dictionary<string, object> record, string projectName = ProjectName)
        {
            return Call("upsert_record", Args("table", table, "project_name", projectName, "record", record));
        }

        private ToolResult List(string table, string projectName = ProjectName, Dictionary<string, object> extra = null)
        {
            Dictionary<string, object> args = Args("table", table, "project_name", projectName);
            if (extra != null)
            {
                foreach (KeyValuePair<string, object> pair in extra)
                {
                    args[pair.Key] = pair.Value;
                }
            }

            return Call("list_records", args);
        }

        private List<Dictionary<string, object>> ListRows(string table, Dictionary<string, object> extra = null)
        {
            return RecordsOf(DataOf(List(table, extra: extra)));
        }

        private Dictionary<string, object> FindRow(List<Dictionary<string, object>> rows, string field, string value)
        {
            return Assert.Single(rows, r => string.Equals(Convert.ToString(r[field]), value, StringComparison.OrdinalIgnoreCase));
        }

        private string ProjectFile(params string[] parts)
        {
            string path = _projectDirectory;
            foreach (string part in parts)
            {
                path = Path.Combine(path, part);
            }

            return path;
        }

        private byte[] ReadProjectFile(string fileName)
        {
            return File.ReadAllBytes(ProjectFile(fileName));
        }

        private void CreateComputerBoardPortIoChain()
        {
            DataOf(Upsert("board", new Dictionary<string, object>
            {
                { "SERVER", "LocalComputer" }, { "NAME", "Board1" }, { "TYPE", "MODBUS" }
            }));
            DataOf(Upsert("port", new Dictionary<string, object>
            {
                { "SERVER", "LocalComputer" }, { "NAME", "Port1" }, { "BOARD", "Board1" }
            }));
            DataOf(Upsert("io_device", new Dictionary<string, object>
            {
                { "SERVER", "LocalComputer" }, { "NAME", "Dev1" }, { "PORT", "Port1" }, { "PROTOCOL", "MODBUS" }
            }));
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

        private static string F(string name, int width, string type)
        {
            return name + ":" + width + ":" + type;
        }

        private static bool ContainsBytes(byte[] haystack, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= haystack.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }

                if (match)
                {
                    return true;
                }
            }

            return false;
        }

        private byte[] RawRecordBytes(string fileName, int recordIndex)
        {
            byte[] bytes = ReadProjectFile(fileName);
            int headerLength = BitConverter.ToUInt16(bytes, 8);
            int recordLength = BitConverter.ToUInt16(bytes, 10);
            byte[] raw = new byte[recordLength];
            Array.Copy(bytes, headerLength + recordIndex * recordLength, raw, 0, recordLength);
            return raw;
        }

        private void AppendDuplicateFirstRecord(string fileName)
        {
            string path = ProjectFile(fileName);
            byte[] bytes = File.ReadAllBytes(path);
            int headerLength = BitConverter.ToUInt16(bytes, 8);
            int recordLength = BitConverter.ToUInt16(bytes, 10);
            int recordCount = BitConverter.ToInt32(bytes, 4);
            byte[] firstRecord = new byte[recordLength];
            Array.Copy(bytes, headerLength, firstRecord, 0, recordLength);

            int insertAt = bytes.Length;
            if (bytes.Length > 0 && bytes[bytes.Length - 1] == 0x1A)
            {
                insertAt = bytes.Length - 1;
            }

            using (MemoryStream stream = new MemoryStream())
            {
                stream.Write(bytes, 0, insertAt);
                stream.Write(firstRecord, 0, firstRecord.Length);
                if (insertAt < bytes.Length)
                {
                    stream.WriteByte(0x1A);
                }

                byte[] updated = stream.ToArray();
                byte[] countBytes = BitConverter.GetBytes(recordCount + 1);
                Array.Copy(countBytes, 0, updated, 4, 4);
                File.WriteAllBytes(path, updated);
            }
        }

        // --------------------------------------------------------------
        // describe_table
        // --------------------------------------------------------------

        [Fact]
        public void Describe_TopologyAndSchemaOnlyTables_ReturnLiveFixtureHeaders()
        {
            Dictionary<string, string[]> expected = new Dictionary<string, string[]>
            {
                {
                    "cluster", new[]
                    {
                        F("NAME", 16, "C"), F("COMMENT", 48, "C")
                    }
                },
                {
                    "computer", new[]
                    {
                        F("NAME", 64, "C"), F("COMMENT", 64, "C"), F("DNSNAME", 254, "C")
                    }
                },
                {
                    "board", new[]
                    {
                        F("SERVER", 16, "C"), F("NAME", 16, "C"), F("TYPE", 16, "C"), F("ADDR", 8, "C"),
                        F("PORT", 8, "C"), F("INTERRUPT", 4, "C"), F("OPTIONS", 32, "C"), F("COMMENT", 48, "C")
                    }
                },
                {
                    "port", new[]
                    {
                        F("SERVER", 16, "C"), F("NAME", 32, "C"), F("PORT", 4, "C"), F("BOARD", 16, "C"),
                        F("BAUD_RATE", 16, "C"), F("DATA_BITS", 4, "C"), F("STOP_BITS", 4, "C"), F("PARITY", 6, "C"),
                        F("OPTIONS", 80, "C"), F("COMMENT", 48, "C")
                    }
                },
                {
                    "io_device", new[]
                    {
                        F("SERVER", 16, "C"), F("NAME", 31, "C"), F("NUMBER", 8, "C"), F("ADDR", 254, "C"),
                        F("PROTOCOL", 16, "C"), F("PORT", 32, "C"), F("MODE", 16, "C"), F("LOGWRITE", 8, "C"),
                        F("LOGREAD", 8, "C"), F("CACHE", 8, "C"), F("CACHETIME", 8, "C"), F("COMMENT", 48, "C"),
                        F("PROTOCOLID", 16, "C"), F("EXTERNDB", 253, "C"), F("DRIVERID", 128, "C"), F("CONNSTRING", 128, "C"),
                        F("REFRESH", 8, "C"), F("TAGPREFIX", 8, "C"), F("LASTUPDATE", 128, "C"), F("REMOTE", 8, "C"),
                        F("REMOTEWRIT", 8, "C"), F("TIME", 32, "C"), F("PERIOD", 32, "C"), F("PHONE", 64, "C"),
                        F("LINKED", 12, "C"), F("CALLERID", 32, "C"), F("ONCONNECT", 254, "C"), F("ONHANGUP", 254, "C"),
                        F("ONBROWSE", 1, "C"), F("LIVEUPDATE", 8, "C"), F("LASTVARMOD", 128, "C"), F("MEMORY", 8, "C"),
                        F("PERSIST", 8, "C"), F("TAGGEN", 8, "C"), F("TAGGENTEMP", 64, "C"), F("PRIORITY", 8, "C"),
                        F("BGPOLL", 8, "C"), F("BGPOLLRATE", 32, "C"), F("PERSFREQ", 32, "C"), F("PERSPATH", 254, "C"),
                        F("MINUPDATE", 32, "C"), F("STALEPERIO", 32, "C"), F("READONLY", 8, "C"), F("EXCLUSIVE", 8, "C")
                    }
                },
                {
                    "alarm_server", new[]
                    {
                        F("NAME", 16, "C"), F("MODE", 16, "C"), F("CLUSTER", 16, "C"), F("NETADDR", 70, "C"),
                        F("PORT", 16, "C"), F("COMMENT", 48, "C"), F("PUBPORT", 16, "C"), F("DBPORT", 16, "C"),
                        F("ARCHIVE", 16, "C"), F("ARCHPATH", 254, "C"), F("ARCHPREFIX", 79, "C"), F("EXTMEM", 8, "C"),
                        F("ALGORITHM", 32, "C"), F("ALLOW_RPC", 16, "C")
                    }
                },
                {
                    "trend_server", new[]
                    {
                        F("NAME", 16, "C"), F("MODE", 16, "C"), F("CLUSTER", 16, "C"), F("NETADDR", 70, "C"),
                        F("PORT", 16, "C"), F("COMMENT", 48, "C"), F("PFPORT", 16, "C"), F("ALLOW_RPC", 16, "C")
                    }
                },
                {
                    "report_server", new[]
                    {
                        F("NAME", 16, "C"), F("MODE", 16, "C"), F("CLUSTER", 16, "C"), F("NETADDR", 70, "C"),
                        F("PORT", 16, "C"), F("COMMENT", 48, "C"), F("PFPORT", 16, "C"), F("ALLOW_RPC", 16, "C")
                    }
                },
                {
                    "variable_tags", new[]
                    {
                        F("NAME", 79, "C"), F("TYPE", 16, "C"), F("UNIT", 31, "C"), F("ADDR", 254, "C"),
                        F("RAW_ZERO", 11, "C"), F("RAW_FULL", 11, "C"), F("ENG_ZERO", 11, "C"), F("ENG_FULL", 11, "C"),
                        F("ENG_UNITS", 8, "C"), F("FORMAT", 11, "C"), F("COMMENT", 254, "C"), F("EDITCODE", 16, "C"),
                        F("LINKED", 1, "C"), F("OID", 10, "C"), F("REF1", 11, "C"), F("REF2", 11, "C"),
                        F("DEADBAND", 11, "C"), F("CUSTOM", 128, "C"), F("TAGGENLINK", 32, "C"), F("CLUSTER", 16, "C"),
                        F("HISTORIAN", 6, "C"), F("EQUIP", 254, "C"), F("ITEM", 63, "C"),
                        F("CUSTOM1", 254, "C"), F("CUSTOM2", 254, "C"), F("CUSTOM3", 254, "C"), F("CUSTOM4", 254, "C"),
                        F("CUSTOM5", 254, "C"), F("CUSTOM6", 254, "C"), F("CUSTOM7", 254, "C"), F("CUSTOM8", 254, "C")
                    }
                },
                {
                    "equipment", new[]
                    {
                        F("NAME", 254, "C"), F("CLUSTER", 16, "C"), F("TYPE", 254, "C"), F("AREA", 16, "C"),
                        F("LOCATION", 254, "C"), F("COMMENT", 254, "C"),
                        F("CUSTOM1", 254, "C"), F("CUSTOM2", 254, "C"), F("CUSTOM3", 254, "C"), F("CUSTOM4", 254, "C"),
                        F("CUSTOM5", 254, "C"), F("CUSTOM6", 254, "C"), F("CUSTOM7", 254, "C"), F("CUSTOM8", 254, "C"),
                        F("IODEVICE", 254, "C"), F("PAGE", 254, "C"), F("HELP", 254, "C"), F("DEFSTATE", 64, "C"),
                        F("SCHEDULED", 6, "C"), F("TAGPREFIX", 79, "C"), F("TAGGENLINK", 32, "C"), F("LINKED", 1, "C"),
                        F("EDITCODE", 8, "C"), F("PARAM", 254, "C"), F("COMPOSITE", 254, "C"), F("REFERENCE", 254, "C"),
                        F("DEVSCHED", 6, "C"), F("SCHEDID", 16, "C"), F("ALIAS", 254, "C"), F("CONTENT", 254, "C"),
                        F("HIDDEN", 6, "C")
                    }
                }
            };

            Dictionary<string, string> expectedFiles = new Dictionary<string, string>
            {
                { "cluster", "cluster.DBF" },
                { "computer", "computer.DBF" },
                { "board", "BOARDS.DBF" },
                { "port", "ports.DBF" },
                { "io_device", "units.DBF" },
                { "alarm_server", "almsrv.DBF" },
                { "trend_server", "trnsrv.DBF" },
                { "report_server", "repsrv.DBF" },
                { "variable_tags", "variable.DBF" },
                { "equipment", "equip.DBF" }
            };

            foreach (KeyValuePair<string, string[]> pair in expected)
            {
                ToolResult result = Call("describe_table", Args("table", pair.Key, "project_name", ProjectName));
                Dictionary<string, object> data = DataOf(result);
                Assert.Equal(pair.Key, data["table"]);
                Assert.Equal(expectedFiles[pair.Key], data["dbf_file"]);
                List<string> actual = new List<string>();
                foreach (object fieldObject in Assert.IsType<List<object>>(data["fields"]))
                {
                    Dictionary<string, object> field = Assert.IsType<Dictionary<string, object>>(fieldObject);
                    actual.Add(F((string)field["name"], (int)field["width"], (string)field["type"]));
                }

                Assert.Equal(pair.Value, actual);
            }
        }

        [Fact]
        public void Describe_UnknownTable_ReturnsValidationFailed()
        {
            ToolResult result = Call("describe_table", Args("table", "bogus_table", "project_name", ProjectName));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
        }

        [Fact]
        public void Describe_WithoutProjectName_ReturnsValidationFailed()
        {
            ToolResult result = Call("describe_table", Args("table", "computer"));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
        }

        // --------------------------------------------------------------
        // list_records
        // --------------------------------------------------------------

        [Fact]
        public void List_Computer_ReturnsFixtureRow()
        {
            Dictionary<string, object> data = DataOf(List("computer"));
            Assert.Equal(1, data["total_count"]);
            Assert.False((bool)data["truncated"]);
            Dictionary<string, object> row = Assert.Single(RecordsOf(data));
            Assert.Equal("LocalComputer", row["NAME"]);
            Assert.Equal("localhost", row["DNSNAME"]);
            Assert.Equal("Suitable for Standalone Demonstration", row["COMMENT"]);
        }

        [Fact]
        public void List_IoDevice_SortsByKeyPaginatesAndFilters()
        {
            Dictionary<string, object> allData = DataOf(List("io_device", extra: Args("limit", 5000)));
            Assert.Equal(24, allData["total_count"]);
            List<Dictionary<string, object>> all = RecordsOf(allData);
            List<string> names = all.Select(r => (string)r["NAME"]).ToList();
            List<string> sorted = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            Assert.Equal(sorted, names);

            Dictionary<string, object> pageData = DataOf(List("io_device", extra: Args("limit", 5, "offset", 20)));
            Assert.Equal(24, pageData["total_count"]);
            Assert.False((bool)pageData["truncated"]);
            Assert.Equal(4, RecordsOf(pageData).Count);

            Dictionary<string, object> firstPage = DataOf(List("io_device", extra: Args("limit", 5)));
            Assert.True((bool)firstPage["truncated"]);
            Assert.Equal(5, RecordsOf(firstPage).Count);

            Dictionary<string, object> filtered = DataOf(List("io_device", extra: Args(
                "filter", new Dictionary<string, object> { { "SERVER", "ioserver" }, { "NAME", "DISK_PLC" } })));
            Assert.Equal(1, filtered["total_count"]);
            Assert.Equal("DISK_PLC", Assert.Single(RecordsOf(filtered))["NAME"]);

            Dictionary<string, object> textFiltered = DataOf(List("io_device", extra: Args("filter", "NAME=disk_plc")));
            Assert.Equal(1, textFiltered["total_count"]);
        }

        [Fact]
        public void List_UnknownFilterField_ReturnsValidationFailed()
        {
            ToolResult result = List("computer", extra: Args(
                "filter", new Dictionary<string, object> { { "NOPE", "x" } }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
        }

        [Theory]
        [InlineData("variable_tags")]
        [InlineData("equipment")]
        public void GenericTopologyTools_RejectSchemaOnlyTables(string table)
        {
            Assert.Equal(ToolErrorCode.ValidationFailed, List(table).Error.Code);
            Assert.Equal(ToolErrorCode.ValidationFailed, Upsert(table, new Dictionary<string, object> { { "NAME", "X" } }).Error.Code);
            Assert.Equal(
                ToolErrorCode.ValidationFailed,
                Call("delete_record", Args("table", table, "project_name", ProjectName, "key", new Dictionary<string, object> { { "NAME", "X" } })).Error.Code);
        }

        // --------------------------------------------------------------
        // upsert_record
        // --------------------------------------------------------------

        [Fact]
        public void Upsert_Computer_CreatePatchExplicitClearAndAnsiBytes()
        {
            Dictionary<string, object> created = DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "NewComp" }, { "DNSNAME", "newhost" }
            }));
            Assert.Equal("created", created["action"]);
            Dictionary<string, object> createdRow = FindRow(ListRows("computer"), "NAME", "NewComp");
            Assert.Equal("newhost", createdRow["DNSNAME"]);
            Assert.Equal(string.Empty, createdRow["COMMENT"]);

            byte[] untouchedBefore = RawRecordBytes("computer.DBF", 1);

            Dictionary<string, object> patched = DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "localcomputer" }, { "COMMENT", "Updated Café" }
            }));
            Assert.Equal("updated", patched["action"]);

            List<Dictionary<string, object>> rows = ListRows("computer");
            Dictionary<string, object> local = FindRow(rows, "DNSNAME", "localhost");
            Assert.Equal("localcomputer", local["NAME"]); // caller casing stored on write
            Assert.Equal("Updated Café", local["COMMENT"]);
            Assert.Equal("localhost", local["DNSNAME"]); // omitted field kept

            byte[] persisted = ReadProjectFile("computer.DBF");
            Assert.True(ContainsBytes(persisted, Encoding.GetEncoding(1252).GetBytes("Updated Café")));
            Assert.False(ContainsBytes(persisted, Encoding.UTF8.GetBytes("Café")));
            Assert.Equal(untouchedBefore, RawRecordBytes("computer.DBF", 1)); // untouched row preserved exactly

            DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LOCALCOMPUTER" }, { "COMMENT", string.Empty }
            }));
            Dictionary<string, object> cleared = FindRow(ListRows("computer"), "DNSNAME", "localhost");
            Assert.Equal(string.Empty, cleared["COMMENT"]);
            Assert.Equal("LOCALCOMPUTER", cleared["NAME"]);

            // Explicit null also clears.
            DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LOCALCOMPUTER" }, { "COMMENT", "temporary" }
            }));
            DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LOCALCOMPUTER" }, { "COMMENT", null }
            }));
            Assert.Equal(string.Empty, FindRow(ListRows("computer"), "DNSNAME", "localhost")["COMMENT"]);
        }

        [Fact]
        public void Upsert_NonCharacterFieldTypes_ConvertAndValidate()
        {
            // Craft a table with N/L/D fields (the shipped Topology tables are
            // all character fields) to exercise generic engine conversions.
            WriteCraftedTypedComputerTable();

            DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "Comp1" }, { "COUNT", 42 }, { "FLAG", true }, { "WHEN", "2026-12-11" }
            }));

            Dictionary<string, object> row = Assert.Single(ListRows("computer"));
            Assert.Equal(42L, row["COUNT"]);
            Assert.Equal(true, row["FLAG"]);
            Assert.Equal(new DateTime(2026, 12, 11), row["WHEN"]);

            ToolResult badNumber = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "Comp1" }, { "COUNT", "not-a-number" }
            });
            Assert.False(badNumber.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, badNumber.Error.Code);

            ToolResult overflowNumber = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "Comp1" }, { "COUNT", 123456 }
            });
            Assert.False(overflowNumber.Ok);
            Assert.Equal(ToolErrorCode.FieldOverflow, overflowNumber.Error.Code);
            Assert.Equal(42L, Assert.Single(ListRows("computer"))["COUNT"]);
        }

        private void WriteCraftedTypedComputerTable()
        {
            List<KeyValuePair<string, Tuple<char, int>>> fields = new List<KeyValuePair<string, Tuple<char, int>>>
            {
                new KeyValuePair<string, Tuple<char, int>>("NAME", Tuple.Create('C', 16)),
                new KeyValuePair<string, Tuple<char, int>>("COUNT", Tuple.Create('N', 5)),
                new KeyValuePair<string, Tuple<char, int>>("FLAG", Tuple.Create('L', 1)),
                new KeyValuePair<string, Tuple<char, int>>("WHEN", Tuple.Create('D', 8))
            };
            int recordLength = 1 + fields.Sum(f => f.Value.Item2);
            int headerLength = 32 + fields.Count * 32 + 1;
            using (MemoryStream stream = new MemoryStream())
            {
                byte[] header = new byte[32];
                header[0] = 0x03;
                Array.Copy(BitConverter.GetBytes(0), 0, header, 4, 4);
                Array.Copy(BitConverter.GetBytes((ushort)headerLength), 0, header, 8, 2);
                Array.Copy(BitConverter.GetBytes((ushort)recordLength), 0, header, 10, 2);
                stream.Write(header, 0, header.Length);
                foreach (KeyValuePair<string, Tuple<char, int>> field in fields)
                {
                    byte[] descriptor = new byte[32];
                    byte[] nameBytes = Encoding.ASCII.GetBytes(field.Key);
                    Array.Copy(nameBytes, 0, descriptor, 0, nameBytes.Length);
                    descriptor[11] = (byte)field.Value.Item1;
                    descriptor[16] = (byte)field.Value.Item2;
                    stream.Write(descriptor, 0, descriptor.Length);
                }

                stream.WriteByte(0x0D);
                stream.WriteByte(0x1A);
                File.WriteAllBytes(ProjectFile("computer.DBF"), stream.ToArray());
            }
        }

        [Fact]
        public void Upsert_Cluster_PatchKeepsOmittedFields()
        {
            DataOf(Upsert("cluster", new Dictionary<string, object>
            {
                { "NAME", "Cluster1" }, { "COMMENT", "primary cluster" }
            }));
            Dictionary<string, object> row = Assert.Single(ListRows("cluster"));
            Assert.Equal("Cluster1", row["NAME"]);
            Assert.Equal("primary cluster", row["COMMENT"]);
        }

        [Fact]
        public void Upsert_FieldOverflow_FailsWithDetailsAndBytesUnchanged()
        {
            byte[] before = ReadProjectFile("cluster.DBF");
            ToolResult result = Upsert("cluster", new Dictionary<string, object>
            {
                { "NAME", "Cluster1" }, { "COMMENT", new string('x', 49) }
            });
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.FieldOverflow, result.Error.Code);
            Assert.Equal("field_overflow", result.Error.WireCode);
            Dictionary<string, object> issue = Assert.Single(IssuesOf(ErrorDetailsOf(result)));
            Assert.Equal("COMMENT", issue["field"]);
            Assert.Equal(48, issue["width"]);
            Assert.Equal(49, issue["byte_length"]);
            Assert.Equal(before, ReadProjectFile("cluster.DBF"));

            // Encoded-byte width: each 'é' is one CP1252 byte; 17 of them overflow NAME(16).
            ToolResult encodedResult = Upsert("cluster", new Dictionary<string, object>
            {
                { "NAME", new string('é', 17) }, { "COMMENT", "x" }
            });
            Assert.False(encodedResult.Ok);
            Assert.Equal(ToolErrorCode.FieldOverflow, encodedResult.Error.Code);
            Assert.Equal("NAME", Assert.Single(IssuesOf(ErrorDetailsOf(encodedResult)))["field"]);
            Assert.Equal(before, ReadProjectFile("cluster.DBF"));
        }

        [Fact]
        public void Upsert_UnmappableCharacter_FailsValidationAndBytesUnchanged()
        {
            byte[] before = ReadProjectFile("cluster.DBF");
            ToolResult result = Upsert("cluster", new Dictionary<string, object>
            {
                { "NAME", "Cluster1" }, { "COMMENT", "bad 漢字" }
            });
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
            Dictionary<string, object> issue = IssuesOf(ErrorDetailsOf(result))
                .Single(i => string.Equals(Convert.ToString(i["field"]), "COMMENT", StringComparison.Ordinal));
            Assert.Equal("unmappable_character", issue["kind"]);
            Assert.Equal(before, ReadProjectFile("cluster.DBF"));
        }

        [Fact]
        public void Upsert_UnknownFieldAndMissingKey_AreRejected()
        {
            ToolResult unknown = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "XComp" }, { "BOGUS", "1" }
            });
            Assert.False(unknown.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, unknown.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(unknown)), i => Convert.ToString(i["field"]) == "BOGUS");

            ToolResult missingKey = Upsert("computer", new Dictionary<string, object> { { "COMMENT", "no name" } });
            Assert.False(missingKey.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, missingKey.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(missingKey)), i => Convert.ToString(i["field"]) == "NAME");
        }

        [Fact]
        public void Upsert_ReferenceValidation_BoardPortIoDeviceAndCluster()
        {
            ToolResult badBoard = Upsert("board", new Dictionary<string, object>
            {
                { "SERVER", "MissingComp" }, { "NAME", "Board1" }
            });
            Assert.False(badBoard.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, badBoard.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(badBoard)), i => Convert.ToString(i["field"]) == "SERVER");

            DataOf(Upsert("board", new Dictionary<string, object>
            {
                { "SERVER", "LocalComputer" }, { "NAME", "Board1" }, { "TYPE", "MODBUS" }
            }));

            ToolResult badPort = Upsert("port", new Dictionary<string, object>
            {
                { "SERVER", "LocalComputer" }, { "NAME", "Port1" }, { "BOARD", "MissingBoard" }
            });
            Assert.False(badPort.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, badPort.Error.Code);
            Dictionary<string, object> badPortIssue = IssuesOf(ErrorDetailsOf(badPort)).Single(i => Convert.ToString(i["field"]) == "BOARD");
            Assert.Equal("board", badPortIssue["referenced_table"]);

            DataOf(Upsert("port", new Dictionary<string, object>
            {
                { "SERVER", "LocalComputer" }, { "NAME", "Port1" }, { "BOARD", "Board1" }
            }));

            ToolResult badIo = Upsert("io_device", new Dictionary<string, object>
            {
                { "SERVER", "LocalComputer" }, { "NAME", "Dev1" }, { "PORT", "MissingPort" }
            });
            Assert.False(badIo.Ok);
            Assert.Equal(ToolErrorCode.ValidationFailed, badIo.Error.Code);
            Assert.Contains(IssuesOf(ErrorDetailsOf(badIo)), i => Convert.ToString(i["field"]) == "PORT");

            ToolResult badIoServer = Upsert("io_device", new Dictionary<string, object>
            {
                { "SERVER", "MissingComp" }, { "NAME", "Dev1" }, { "PORT", "Port1" }
            });
            Assert.False(badIoServer.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(badIoServer)), i => Convert.ToString(i["field"]) == "SERVER");

            DataOf(Upsert("io_device", new Dictionary<string, object>
            {
                { "SERVER", "LocalComputer" }, { "NAME", "Dev1" }, { "PORT", "Port1" }, { "PROTOCOL", "MODBUS" }
            }));
            Dictionary<string, object> ioRow = FindRow(ListRows("io_device"), "NAME", "Dev1");
            Assert.Equal("Port1", ioRow["PORT"]);
            Assert.Equal("MODBUS", ioRow["PROTOCOL"]);

            ToolResult badCluster = Upsert("alarm_server", new Dictionary<string, object>
            {
                { "NAME", "AlarmServer2" }, { "CLUSTER", "MissingCluster" }
            });
            Assert.False(badCluster.Ok);
            Assert.Contains(IssuesOf(ErrorDetailsOf(badCluster)), i => Convert.ToString(i["field"]) == "CLUSTER");

            DataOf(Upsert("alarm_server", new Dictionary<string, object>
            {
                { "NAME", "AlarmServer2" }, { "CLUSTER", "Cluster1" }, { "MODE", "Primary" }
            }));
            DataOf(Upsert("alarm_server", new Dictionary<string, object>
            {
                { "NAME", "AlarmServer3" }, { "CLUSTER", string.Empty }
            }));
        }

        // --------------------------------------------------------------
        // delete_record
        // --------------------------------------------------------------

        [Fact]
        public void Delete_LogicalDeleteHiddenByDefaultVisibleWithFlag()
        {
            DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "DelComp" }, { "DNSNAME", "delhost" }
            }));
            ToolResult deleted = Call("delete_record", Args(
                "table", "computer", "project_name", ProjectName,
                "key", "DelComp")); // string shorthand for single-field keys
            Dictionary<string, object> data = DataOf(deleted);
            Assert.Equal(1, data["deleted_count"]);

            Assert.DoesNotContain(ListRows("computer"), r => Convert.ToString(r["NAME"]) == "DelComp");

            List<Dictionary<string, object>> withDeleted = ListRows("computer", Args("include_deleted", true));
            Dictionary<string, object> row = FindRow(withDeleted, "NAME", "DelComp");
            Assert.True((bool)row["_deleted"]);
            Dictionary<string, object> active = FindRow(withDeleted, "NAME", "LocalComputer");
            Assert.False((bool)active["_deleted"]);
        }

        [Fact]
        public void Delete_NotFoundReturnsNotFound()
        {
            ToolResult result = Call("delete_record", Args(
                "table", "computer", "project_name", ProjectName,
                "key", new Dictionary<string, object> { { "NAME", "NoSuchComputer" } }));
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.NotFound, result.Error.Code);
        }

        [Fact]
        public void Delete_ComputerBlockedByDependents_ForceCascadesWithManifest()
        {
            CreateComputerBoardPortIoChain();
            byte[] boardsBefore = ReadProjectFile("BOARDS.DBF");

            ToolResult blocked = Call("delete_record", Args(
                "table", "computer", "project_name", ProjectName,
                "key", new Dictionary<string, object> { { "NAME", "LocalComputer" } }));
            Assert.False(blocked.Ok);
            Assert.Equal(ToolErrorCode.DependentRecordsExist, blocked.Error.Code);
            Dictionary<string, object> blockedDetails = ErrorDetailsOf(blocked);
            List<string> dependentTables = Assert.IsType<List<object>>(blockedDetails["dependents"])
                .Cast<Dictionary<string, object>>()
                .Select(d => (string)d["table"])
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();
            Assert.Equal(new[] { "board", "io_device", "port" }, dependentTables);
            Assert.Equal(boardsBefore, ReadProjectFile("BOARDS.DBF"));

            ToolResult forced = Call("delete_record", Args(
                "table", "computer", "project_name", ProjectName, "force", true,
                "key", new Dictionary<string, object> { { "NAME", "LocalComputer" } }));
            Dictionary<string, object> forcedData = DataOf(forced);
            Assert.Equal(4, forcedData["deleted_count"]);
            List<string> manifestTables = Assert.IsType<List<object>>(forcedData["deleted"])
                .Cast<Dictionary<string, object>>()
                .Select(d => (string)d["table"])
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList();
            Assert.Equal(new[] { "board", "computer", "io_device", "port" }, manifestTables);
            Assert.Equal(4, Assert.IsType<List<object>>(forcedData["backups"]).Count);

            Assert.Equal(0, DataOf(List("computer"))["total_count"]);
            Assert.Equal(0, DataOf(List("board"))["total_count"]);
            Assert.Equal(0, DataOf(List("port"))["total_count"]);
            Dictionary<string, object> ioFiltered = DataOf(List("io_device", extra: Args(
                "filter", new Dictionary<string, object> { { "SERVER", "LocalComputer" } })));
            Assert.Equal(0, ioFiltered["total_count"]);

            Dictionary<string, object> computerWithDeleted = DataOf(List("computer", extra: Args("include_deleted", true)));
            Assert.Equal(1, computerWithDeleted["total_count"]);
            Assert.True((bool)Assert.Single(RecordsOf(computerWithDeleted))["_deleted"]);

            Assert.False(File.Exists(ProjectFile("computer.NDX")));
            Assert.False(File.Exists(ProjectFile("boards.NDX")));
            Assert.False(File.Exists(ProjectFile("ports.NDX")));
            Assert.False(File.Exists(ProjectFile("units.NDX")));
        }

        [Fact]
        public void Delete_BoardBlockedByPort()
        {
            CreateComputerBoardPortIoChain();
            ToolResult blocked = Call("delete_record", Args(
                "table", "board", "project_name", ProjectName,
                "key", new Dictionary<string, object> { { "SERVER", "LocalComputer" }, { "NAME", "Board1" } }));
            Assert.False(blocked.Ok);
            Assert.Equal(ToolErrorCode.DependentRecordsExist, blocked.Error.Code);
            Dictionary<string, object> details = ErrorDetailsOf(blocked);
            List<Dictionary<string, object>> dependents = Assert.IsType<List<object>>(details["dependents"])
                .Cast<Dictionary<string, object>>().ToList();
            Assert.Equal("port", Assert.Single(dependents)["table"]);
        }

        [Fact]
        public void Delete_ClusterBlockedByRoleServer_ForceCascades()
        {
            DataOf(Upsert("alarm_server", new Dictionary<string, object>
            {
                { "NAME", "AlarmServerX" }, { "CLUSTER", "Cluster1" }
            }));
            ToolResult blocked = Call("delete_record", Args(
                "table", "cluster", "project_name", ProjectName,
                "key", new Dictionary<string, object> { { "NAME", "Cluster1" } }));
            Assert.False(blocked.Ok);
            Assert.Equal(ToolErrorCode.DependentRecordsExist, blocked.Error.Code);

            ToolResult forced = Call("delete_record", Args(
                "table", "cluster", "project_name", ProjectName, "force", true,
                "key", new Dictionary<string, object> { { "NAME", "Cluster1" } }));
            Dictionary<string, object> data = DataOf(forced);
            Assert.Equal(2, data["deleted_count"]);
            Assert.Equal(0, DataOf(List("cluster"))["total_count"]);
            Assert.DoesNotContain(ListRows("alarm_server"), r => Convert.ToString(r["NAME"]) == "AlarmServerX");
        }

        // --------------------------------------------------------------
        // Write guards, backups, locks, duplicates
        // --------------------------------------------------------------

        [Fact]
        public void Write_StudioLockoutBlocksAndLeavesBytesUnchanged()
        {
            byte[] before = ReadProjectFile("computer.DBF");
            _host.StudioRunning = true;
            ToolResult result = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LocalComputer" }, { "COMMENT", "should not persist" }
            });
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.StudioLockout, result.Error.Code);
            Assert.Equal("studio_lockout", result.Error.WireCode);
            Assert.Equal(before, ReadProjectFile("computer.DBF"));

            // Reads are not blocked by Studio Lockout.
            Assert.True(List("computer").Ok);
        }

        [Fact]
        public void Write_RuntimeLockoutBlocksUpsertAndDeleteWithBytesUnchanged()
        {
            byte[] before = ReadProjectFile("computer.DBF");
            _host.RuntimeRunning = true;

            ToolResult result = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LocalComputer" }, { "COMMENT", "should not persist" }
            });
            Assert.False(result.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, result.Error.Code);
            Assert.Equal("runtime_lockout", result.Error.WireCode);
            Dictionary<string, object> details = ErrorDetailsOf(result);
            Assert.Equal(ProjectName, details["project_name"]);
            Assert.Equal("runtime_running", details["reason"]);
            Assert.Equal(before, ReadProjectFile("computer.DBF"));
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, ProjectName)));

            // Reads are not blocked by Runtime Lockout.
            Assert.True(List("computer").Ok);

            ToolResult deleted = Call("delete_record", Args(
                "table", "computer", "project_name", ProjectName,
                "key", new Dictionary<string, object> { { "NAME", "LocalComputer" } }));
            Assert.False(deleted.Ok);
            Assert.Equal(ToolErrorCode.RuntimeLockout, deleted.Error.Code);
            Assert.Equal("runtime_lockout", deleted.Error.WireCode);
            Assert.Equal(before, ReadProjectFile("computer.DBF"));
            Assert.False(Directory.Exists(Path.Combine(_backupsDirectory, ProjectName)));
        }

        [Fact]
        public void Write_GuardOrderSystemThenStudioThenRuntime()
        {
            byte[] before = ReadProjectFile("computer.DBF");
            _host.RuntimeRunning = true;

            // System Project block precedes Runtime Lockout.
            ToolResult frozen = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LocalComputer" }, { "COMMENT", "nope" }
            }, projectName: "System");
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, frozen.Error.Code);

            // Studio Lockout precedes Runtime Lockout.
            _host.StudioRunning = true;
            ToolResult studioFirst = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LocalComputer" }, { "COMMENT", "nope" }
            });
            Assert.Equal(ToolErrorCode.StudioLockout, studioFirst.Error.Code);
            Assert.Equal(before, ReadProjectFile("computer.DBF"));
        }

        [Fact]
        public void Write_SystemProjectBlocksBeforeStudioLockout()
        {
            byte[] before = ReadProjectFile("computer.DBF");
            _host.StudioRunning = true; // system check is first in the guard chain
            ToolResult frozen = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LocalComputer" }, { "COMMENT", "nope" }
            }, projectName: "System");
            Assert.False(frozen.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, frozen.Error.Code);
            Assert.Equal("system_project_readonly", frozen.Error.WireCode);

            _host.StudioRunning = false;
            ToolResult suffixed = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LocalComputer" }, { "COMMENT", "nope" }
            }, projectName: "Custom_Include");
            Assert.False(suffixed.Ok);
            Assert.Equal(ToolErrorCode.SystemProjectReadonly, suffixed.Error.Code);
            Assert.Equal(before, ReadProjectFile("computer.DBF"));

            // Reads of System Projects remain allowed.
            Assert.True(List("computer", projectName: "System").Ok);
        }

        [Fact]
        public void Write_HeldLockFailsFastWithOwnerInfoThenSucceedsAfterRelease()
        {
            string lockPath = Path.Combine(_locksDirectory, ProjectName + ".lock");
            byte[] before = ReadProjectFile("computer.DBF");
            using (FileStream hold = new FileStream(lockPath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read))
            {
                byte[] identity = Encoding.ASCII.GetBytes(
                    "pid=424242" + Environment.NewLine
                    + "timestamp=2026-12-11T10:00:00.0000000Z" + Environment.NewLine
                    + "project=" + ProjectName + Environment.NewLine);
                hold.Write(identity, 0, identity.Length);
                hold.Flush();

                ToolResult result = Upsert("computer", new Dictionary<string, object>
                {
                    { "NAME", "LocalComputer" }, { "COMMENT", "blocked" }
                });
                Assert.False(result.Ok);
                Assert.Equal(ToolErrorCode.ValidationFailed, result.Error.Code);
                Dictionary<string, object> details = ErrorDetailsOf(result);
                Assert.Equal("project_write_lock_held", details["reason"]);
                Assert.Equal(424242, details["owner_pid"]);
                Assert.Equal("2026-12-11T10:00:00.0000000Z", details["owner_timestamp"]);
                Assert.Equal(before, ReadProjectFile("computer.DBF"));

                // Reads take no lock.
                Assert.True(List("computer").Ok);
            }

            DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LocalComputer" }, { "COMMENT", "after release" }
            }));
        }

        [Fact]
        public void Write_CreatesSnapshotBackupAndRemovesStaleIndex()
        {
            byte[] before = ReadProjectFile("computer.DBF");
            Assert.True(File.Exists(ProjectFile("computer.NDX")));

            Dictionary<string, object> data = DataOf(Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "LocalComputer" }, { "COMMENT", "backed up" }
            }));

            Assert.False(File.Exists(ProjectFile("computer.NDX")));
            List<object> backups = Assert.IsType<List<object>>(data["backups"]);
            string backupPath = Assert.Single(backups.Select(b => (string)b).ToList());
            Assert.True(File.Exists(backupPath));
            Assert.Equal(before, File.ReadAllBytes(backupPath));

            string operationId = (string)data["operation_id"];
            Assert.Contains(operationId.Substring(0, 8), Path.GetFileName(backupPath));
            string projectBackupDirectory = Path.Combine(_backupsDirectory, ProjectName);
            Assert.True(Directory.Exists(projectBackupDirectory));
            Assert.Single(Directory.GetFiles(projectBackupDirectory, "computer.DBF.*.bak"));
        }

        [Fact]
        public void DuplicateKey_WarnsOnReadAndFailsWritesToThatKey()
        {
            AppendDuplicateFirstRecord("computer.DBF");
            byte[] before = ReadProjectFile("computer.DBF");

            ToolResult listed = List("computer");
            Dictionary<string, object> data = DataOf(listed);
            Assert.Equal(2, data["total_count"]);
            Assert.Contains(listed.Warnings, w => w.StartsWith("duplicate_key", StringComparison.Ordinal));
            List<object> duplicateKeys = Assert.IsType<List<object>>(data["duplicate_keys"]);
            Dictionary<string, object> duplicate = Assert.Single(duplicateKeys.Cast<Dictionary<string, object>>().ToList());
            Assert.Equal(2, duplicate["count"]);
            Assert.Equal("LocalComputer", ((Dictionary<string, object>)duplicate["key"])["NAME"]);

            ToolResult upsert = Upsert("computer", new Dictionary<string, object>
            {
                { "NAME", "localcomputer" }, { "COMMENT", "ambiguous" }
            });
            Assert.False(upsert.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, upsert.Error.Code);
            Dictionary<string, object> upsertDetails = ErrorDetailsOf(upsert);
            List<Dictionary<string, object>> duplicates = Assert.IsType<List<object>>(upsertDetails["duplicates"])
                .Cast<Dictionary<string, object>>().ToList();
            Assert.Equal(2, Assert.Single(duplicates)["count"]);
            Assert.Equal(before, ReadProjectFile("computer.DBF"));

            ToolResult delete = Call("delete_record", Args(
                "table", "computer", "project_name", ProjectName,
                "key", new Dictionary<string, object> { { "NAME", "LocalComputer" } }));
            Assert.False(delete.Ok);
            Assert.Equal(ToolErrorCode.Duplicate, delete.Error.Code);
            Assert.Equal(before, ReadProjectFile("computer.DBF"));
        }

        [Fact]
        public void UnknownProject_ReturnsNotFoundForReadsAndWrites()
        {
            Assert.Equal(ToolErrorCode.NotFound, List("computer", projectName: "NoSuchProject").Error.Code);
            ToolResult write = Upsert("computer", new Dictionary<string, object> { { "NAME", "X" } }, projectName: "NoSuchProject");
            Assert.False(write.Ok);
            Assert.Equal(ToolErrorCode.NotFound, write.Error.Code);
        }
    }
}
