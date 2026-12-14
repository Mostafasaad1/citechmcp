using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using CitechMcp.Core.Tools;
using CitechMcp.Server;
using ModelContextProtocol.Protocol;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Subprocess stdio smoke tests against the built x86 Server executable:
    /// newline-delimited JSON-RPC frames in, protocol frames out on stdout
    /// only, exit 0 when stdin closes. These pin the SDK-route wire behavior
    /// (ModelContextProtocol.Core 2.4.1 on net48/x86). If the Server exe has
    /// not been built yet the tests skip with instructions rather than fail.
    /// </summary>
    public sealed class ProtocolStdioTests
    {
        private const int ResponseTimeoutMs = 30000;
        private const int ExitTimeoutMs = 20000;

        [Fact]
        public void BuildCallToolResult_ImageBlockSerializesBase64WithoutLoss()
        {
            byte[] imageBytes = { 0x42, 0x4D, 0xFF, 0x00, 0xFE, 0x41, 0x80, 0x7F };
            ToolResult result = ToolResult.Success(
                new Dictionary<string, object> { { "page_name", "BoolDemo" } },
                null,
                imageBytes,
                "image/bmp");

            CallToolResult call = McpStdioServer.BuildCallToolResult(result);

            Assert.Equal(2, call.Content.Count);
            ImageContentBlock block = Assert.IsType<ImageContentBlock>(call.Content[1]);
            // Transport contract: Data holds base64 TEXT bytes (the SDK
            // transport serializer writes that memory verbatim as the JSON
            // string — proven on the live wire in the ticket #17 demo).
            // Default STJ serialization would double-encode, so pin the
            // Data contract itself rather than a serializer round-trip.
            string dataText = Encoding.ASCII.GetString(block.Data.ToArray());
            Assert.Equal(Convert.ToBase64String(imageBytes), dataText);
            Assert.Equal(imageBytes, Convert.FromBase64String(dataText));
        }

        [Fact]
        public void HandshakeToolsCallPingResourcesAndCleanExit()
        {
            using (StdioSession session = StdioSession.Start())
            {
                session.SendInitialize(1, "2025-06-18");
                JObject initialize = session.WaitForId(1);
                Assert.Equal("2025-06-18", (string)initialize["result"]["protocolVersion"]);
                Assert.Equal("CitechMCP", (string)initialize["result"]["serverInfo"]["name"]);
                Assert.Equal("0.1.0", (string)initialize["result"]["serverInfo"]["version"]);
                Assert.NotNull(initialize["result"]["capabilities"]["tools"]);
                Assert.NotNull(initialize["result"]["capabilities"]["resources"]);
                Assert.NotNull(initialize["result"]["capabilities"]["prompts"]);

                session.SendRaw("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
                JObject toolsList = session.WaitForId(2);
                JArray tools = (JArray)toolsList["result"]["tools"];
                Assert.Equal(57, tools.Count);
                JObject diagnose = null;
                List<string> toolNames = new List<string>();
                foreach (JObject tool in tools)
                {
                    toolNames.Add((string)tool["name"]);
                    if ((string)tool["name"] == "diagnose_environment")
                    {
                        diagnose = tool;
                    }
                }

                Assert.NotNull(diagnose);
                Assert.Contains("describe_table", toolNames);
                Assert.Contains("list_records", toolNames);
                Assert.Contains("upsert_record", toolNames);
                Assert.Contains("delete_record", toolNames);
                Assert.Equal("object", (string)diagnose["inputSchema"]["type"]);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"diagnose_environment\",\"arguments\":{}}}");
                JObject call = session.WaitForId(3);
                JToken isError = call["result"]["isError"];
                Assert.True(isError == null || !(bool)isError);
                JObject envelope = JObject.Parse((string)call["result"]["content"][0]["text"]);
                Assert.True((bool)envelope["ok"]);
                JObject data = (JObject)envelope["data"];
                Assert.NotNull(data["citect_home"]["path"] == null ? (object)data["citect_home"]["source"] : (object)data["citect_home"]["path"]);
                Assert.False(string.IsNullOrWhiteSpace((string)data["citect_home"]["source"]));
                Assert.False(string.IsNullOrWhiteSpace((string)data["user_root"]["source"]));
                Assert.NotNull(data["studio_running"]);
                Assert.NotNull(data["graphics_builder_running"]);
                Assert.NotNull(data["starter_projects"]);
                Assert.Contains("only", (string)data["studio_lockout_note"]);
                Assert.NotNull(envelope["warnings"]);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"ping\"}");
                JObject ping = session.WaitForId(4);
                Assert.NotNull(ping["result"]);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"resources/list\",\"params\":{}}");
                JObject resources = session.WaitForId(5);
                Assert.NotNull(resources["result"]["resources"]);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"bogus/method\",\"params\":{}}");
                JObject unknownMethod = session.WaitForId(6);
                Assert.Equal(-32601, (int)unknownMethod["error"]["code"]);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"resources/read\",\"params\":{\"uri\":\"citech://projects/Nope/hmi-guidelines\"}}");
                JObject missingResource = session.WaitForId(7);
                Assert.Equal(-32602, (int)missingResource["error"]["code"]);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":8,\"method\":\"tools/call\",\"params\":{\"name\":\"no_such_tool\",\"arguments\":{}}}");
                JObject unknownTool = session.WaitForId(8);
                Assert.True((bool)unknownTool["result"]["isError"]);
                JObject errorEnvelope = JObject.Parse((string)unknownTool["result"]["content"][0]["text"]);
                Assert.False((bool)errorEnvelope["ok"]);
                Assert.Equal("not_found", (string)errorEnvelope["error"]["code"]);

                session.AssertStdoutPurity();
                int exitCode = session.CloseAndWaitForExit(ExitTimeoutMs);
                Assert.Equal(0, exitCode);
                session.AssertStdoutPurity();
            }
        }

        [Fact]
        public void RuntimeStatusCallThenCleanExit()
        {
            // Ticket #32 regression: startup used to hang after stdin
            // closed once a CtAPI probe had faulted the adapter worker
            // (the host had to kill the server). runtime_status is data
            // in every environment (not-running, load failure, or a
            // wedged connect bounded by the adapter's own 15s probe
            // budget), and the server must still exit 0 promptly.
            using (StdioSession session = StdioSession.Start())
            {
                session.SendInitialize(1, "2025-06-18");
                session.WaitForId(1);
                session.SendRaw("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"runtime_status\",\"arguments\":{}}}");
                JObject call = session.WaitForId(2);
                JObject envelope = JObject.Parse((string)call["result"]["content"][0]["text"]);
                Assert.True((bool)envelope["ok"]);
                JObject data = (JObject)envelope["data"];
                Assert.NotNull(data["running"]);
                Assert.NotNull(data["connected"]);
                Assert.NotNull(data["servers"]);

                int exitCode = session.CloseAndWaitForExit(ExitTimeoutMs);
                Assert.Equal(0, exitCode);
            }
        }

        [Theory]
        [InlineData("2024-11-05")]
        [InlineData("2025-03-26")]
        [InlineData("2025-06-18")]
        public void InitializeEchoesKnownClientProtocolVersions(string clientVersion)
        {
            using (StdioSession session = StdioSession.Start())
            {
                session.SendInitialize(1, clientVersion);
                JObject initialize = session.WaitForId(1);
                Assert.Equal(clientVersion, (string)initialize["result"]["protocolVersion"]);
                Assert.Equal(0, session.CloseAndWaitForExit(ExitTimeoutMs));
            }
        }

        [Fact]
        public void InitializeWithUnknownVersionGetsSdkLatestVersion()
        {
            // ModelContextProtocol.Core 2.4.1 answers unknown versions with its latest supported protocol version.
            using (StdioSession session = StdioSession.Start())
            {
                session.SendInitialize(1, "1999-01-01");
                JObject initialize = session.WaitForId(1);
                Assert.Equal("2025-11-25", (string)initialize["result"]["protocolVersion"]);
                Assert.Equal(0, session.CloseAndWaitForExit(ExitTimeoutMs));
            }
        }

        [Fact]
        public void MalformedJsonLineIsDroppedAndServerKeepsServing()
        {
            // The SDK transport logs and drops unparseable lines instead of
            // emitting a -32700 frame (observed SDK 2.4.1 behavior, net48).
            // The required invariants: no stdout garbage, server survives.
            using (StdioSession session = StdioSession.Start())
            {
                session.SendInitialize(1, "2025-06-18");
                session.WaitForId(1);

                session.SendRaw("{not json");
                session.Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"ping\"}");
                JObject ping = session.WaitForId(2);
                Assert.NotNull(ping["result"]);

                session.AssertStdoutPurity();
                Assert.Equal(0, session.CloseAndWaitForExit(ExitTimeoutMs));
                session.AssertStdoutPurity();
            }
        }

        [Fact]
        public void ResourcesAdvertisedAndReadableWithCliOverrides()
        {
            string root = Path.Combine(Path.GetTempPath(), "CitechMcpProtocolTests-" + Guid.NewGuid().ToString("N"));
            string userRoot = Path.Combine(root, "User");
            string home = Path.Combine(root, "Install");
            Directory.CreateDirectory(Path.Combine(userRoot, "ProjA"));
            Directory.CreateDirectory(Path.Combine(userRoot, "ProjB"));
            Directory.CreateDirectory(home);
            string guidelines = "# HMI guidelines\n\nKeep alignment consistent.\n";
            File.WriteAllText(Path.Combine(userRoot, "ProjA", "hmi-guidelines.md"), guidelines);

            try
            {
                using (StdioSession session = StdioSession.Start("--citect-home", home, "--user-root", userRoot))
                {
                    session.SendInitialize(1, "2025-06-18");
                    session.WaitForId(1);

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"resources/list\",\"params\":{}}");
                    JObject list = session.WaitForId(2);
                    JArray resources = (JArray)list["result"]["resources"];
                    // Issue #58: the modular 5+1 built-in guides are always
                    // advertised alongside any per-Project hmi-guidelines.
                    // Issue #64: theme.json is the 7th built-in guide.
                    Assert.Equal(8, resources.Count);
                    JObject projAGuide = null;
                    JObject builtInGuide = null;
                    JObject themeGuide = null;
                    var guideUris = new List<string>();
                    foreach (JObject resource in resources)
                    {
                        if ((string)resource["uri"] == "citech://projects/ProjA/hmi-guidelines") projAGuide = resource;
                        if ((string)resource["uri"] == "citech://guides/hmi-design") builtInGuide = resource;
                        if ((string)resource["uri"] == "citech://guides/theme.json") themeGuide = resource;
                        if (((string)resource["uri"]).StartsWith("citech://guides/"))
                        {
                            guideUris.Add((string)resource["uri"]);
                            string expectedMime = (string)resource["uri"] == "citech://guides/theme.json"
                                ? "application/json"
                                : "text/markdown";
                            Assert.Equal(expectedMime, (string)resource["mimeType"]);
                        }
                    }

                    Assert.NotNull(projAGuide);
                    Assert.Equal("text/markdown", (string)projAGuide["mimeType"]);
                    Assert.NotNull(builtInGuide);
                    Assert.Equal("CitechMCP HMI Design Guide", (string)builtInGuide["name"]);
                    Assert.Equal("text/markdown", (string)builtInGuide["mimeType"]);
                    Assert.Contains("citech://guides/hmi-design", guideUris);
                    Assert.Contains("citech://guides/scada-bootstrap", guideUris);
                    Assert.Contains("citech://guides/hmi-layout-theme", guideUris);
                    Assert.Contains("citech://guides/pid-graphics", guideUris);
                    Assert.Contains("citech://guides/instrumentation-trends-alarms", guideUris);
                    Assert.Contains("citech://guides/visual-qa", guideUris);
                    Assert.Contains("citech://guides/theme.json", guideUris);
                    Assert.Equal(7, guideUris.Count);
                    Assert.NotNull(themeGuide);
                    Assert.Equal("application/json", (string)themeGuide["mimeType"]);

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"resources/read\",\"params\":{\"uri\":\"citech://guides/hmi-design\"}}");
                    JObject guideRead = session.WaitForId(6);
                    string guideText = (string)guideRead["result"]["contents"][0]["text"];
                    Assert.Contains("citech://guides/scada-bootstrap", guideText);
                    Assert.Contains("ISA-101", guideText);
                    Assert.Equal("text/markdown", (string)guideRead["result"]["contents"][0]["mimeType"]);

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"resources/read\",\"params\":{\"uri\":\"citech://guides/hmi-layout-theme\"}}");
                    JObject layoutRead = session.WaitForId(9);
                    string layoutText = (string)layoutRead["result"]["contents"][0]["text"];
                    Assert.Contains("1920x1080", layoutText);
                    Assert.Contains("#0F172A", layoutText);
                    Assert.Equal("text/markdown", (string)layoutRead["result"]["contents"][0]["mimeType"]);

                    // Issue #64: machine-readable theme palette over MCP resources.
                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":11,\"method\":\"resources/read\",\"params\":{\"uri\":\"citech://guides/theme.json\"}}");
                    JObject themeRead = session.WaitForId(11);
                    string themeText = (string)themeRead["result"]["contents"][0]["text"];
                    Assert.Contains("isa101_dark", themeText);
                    Assert.Contains("vivid_dark", themeText);
                    Assert.Contains("#0F172A", themeText);
                    Assert.Equal("application/json", (string)themeRead["result"]["contents"][0]["mimeType"]);

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"resources/read\",\"params\":{\"uri\":\"citech://projects/ProjA/hmi-guidelines\"}}");
                    JObject read = session.WaitForId(3);
                    Assert.Equal(guidelines, (string)read["result"]["contents"][0]["text"]);
                    Assert.Equal("text/markdown", (string)read["result"]["contents"][0]["mimeType"]);

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"resources/read\",\"params\":{\"uri\":\"citech://projects/ProjB/hmi-guidelines\"}}");
                    JObject missing = session.WaitForId(4);
                    Assert.Equal(-32602, (int)missing["error"]["code"]);

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"tools/call\",\"params\":{\"name\":\"diagnose_environment\",\"arguments\":{}}}");
                    JObject call = session.WaitForId(5);
                    JObject envelope = JObject.Parse((string)call["result"]["content"][0]["text"]);
                    JObject data = (JObject)envelope["data"];
                    Assert.Equal("cli", (string)data["citect_home"]["source"]);
                    Assert.Equal(home, (string)data["citect_home"]["path"]);
                    Assert.Equal("cli", (string)data["user_root"]["source"]);
                    Assert.Equal(userRoot, (string)data["user_root"]["path"]);

                    session.AssertStdoutPurity();
                    Assert.Equal(0, session.CloseAndWaitForExit(ExitTimeoutMs));
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, true);
                    }
                }
                catch
                {
                    // Best-effort test cleanup only.
                }
            }
        }

        [Fact]
        public void PreviewGraphicsPageListedAndMissingPageIsNotFoundBeforeBuilderContact()
        {
            // Ticket #16: the production tool is listed with the frozen
            // argument shape, and a missing Graphics Page fails
            // not_found from the filesystem/PAGES check alone — the
            // bridge (and thus any running Builder session) is never
            // contacted. Single text content block on the error path.
            string root = Path.Combine(Path.GetTempPath(), "CitechMcpProtocolTests-" + Guid.NewGuid().ToString("N"));
            string userRoot = Path.Combine(root, "User");
            string home = Path.Combine(root, "Install");
            Directory.CreateDirectory(Path.Combine(userRoot, "ProjEmpty"));
            Directory.CreateDirectory(home);

            try
            {
                using (StdioSession session = StdioSession.Start("--citect-home", home, "--user-root", userRoot))
                {
                    session.SendInitialize(1, "2025-06-18");
                    session.WaitForId(1);

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\",\"params\":{}}");
                    JObject toolsList = session.WaitForId(2);
                    JObject preview = null;
                    foreach (JObject tool in (JArray)toolsList["result"]["tools"])
                    {
                        if ((string)tool["name"] == "preview_graphics_page")
                        {
                            preview = tool;
                        }
                    }

                    Assert.NotNull(preview);
                    JArray required = (JArray)preview["inputSchema"]["required"];
                    Assert.Contains("project_name", required.Values<string>());
                    Assert.Contains("page_name", required.Values<string>());

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"preview_graphics_page\",\"arguments\":{\"project_name\":\"ProjEmpty\",\"page_name\":\"Nope\"}}}");
                    JObject call = session.WaitForId(3);
                    Assert.True((bool)call["result"]["isError"]);
                    JArray content = (JArray)call["result"]["content"];
                    Assert.Single(content);
                    Assert.Equal("text", (string)content[0]["type"]);
                    JObject envelope = JObject.Parse((string)content[0]["text"]);
                    Assert.False((bool)envelope["ok"]);
                    Assert.Equal("not_found", (string)envelope["error"]["code"]);

                    session.AssertStdoutPurity();
                    Assert.Equal(0, session.CloseAndWaitForExit(ExitTimeoutMs));
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, true);
                    }
                }
                catch
                {
                    // Best-effort test cleanup only.
                }
            }
        }

        [Fact]
        public void GuidelineResourcesRejectTraversalUris()
        {
            // Ticket #16 audit over real stdio: only the advertised
            // resource reads; traversal-ish spellings (dot segments,
            // percent-encoded separators, trailing-dot normalization)
            // are -32602 and never reach the filesystem outside the
            // Project directory.
            string root = Path.Combine(Path.GetTempPath(), "CitechMcpProtocolTests-" + Guid.NewGuid().ToString("N"));
            string userRoot = Path.Combine(root, "User");
            string home = Path.Combine(root, "Install");
            Directory.CreateDirectory(Path.Combine(userRoot, "ProjA"));
            Directory.CreateDirectory(home);
            File.WriteAllText(Path.Combine(userRoot, "ProjA", "hmi-guidelines.md"), "# ProjA guidelines\n");
            File.WriteAllText(Path.Combine(userRoot, "hmi-guidelines.md"), "# user-root level secret\n");

            try
            {
                using (StdioSession session = StdioSession.Start("--citect-home", home, "--user-root", userRoot))
                {
                    session.SendInitialize(1, "2025-06-18");
                    session.WaitForId(1);

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"resources/list\",\"params\":{}}");
                    JObject list = session.WaitForId(2);
                    JArray resources = (JArray)list["result"]["resources"];
                    // Issue #58: six built-in guides + the one Project guideline.
                    // Issue #64: theme.json makes seven built-in guides.
                    Assert.Equal(8, resources.Count);
                    Assert.Contains(resources, resource =>
                        (string)resource["uri"] == "citech://projects/ProjA/hmi-guidelines");

                    string[] traversalUris =
                    {
                        "citech://projects/../ProjA/hmi-guidelines",
                        "citech://projects/%2e%2e%2fProjA/hmi-guidelines",
                        "citech://projects/%2e%2e%5cProjA/hmi-guidelines",
                        "citech://projects/ProjA./hmi-guidelines",
                        "citech://projects/ProjA/hmi-guidelines/extra"
                    };
                    for (int i = 0; i < traversalUris.Length; i++)
                    {
                        int id = 10 + i;
                        session.Send("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"resources/read\",\"params\":{\"uri\":\"" + traversalUris[i] + "\"}}");
                        JObject rejected = session.WaitForId(id);
                        Assert.Equal(-32602, (int)rejected["error"]["code"]);
                    }

                    session.Send("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"resources/read\",\"params\":{\"uri\":\"citech://projects/ProjA/hmi-guidelines\"}}");
                    JObject read = session.WaitForId(3);
                    Assert.Equal("# ProjA guidelines\n", (string)read["result"]["contents"][0]["text"]);
                    Assert.Equal("text/markdown", (string)read["result"]["contents"][0]["mimeType"]);

                    session.AssertStdoutPurity();
                    Assert.Equal(0, session.CloseAndWaitForExit(ExitTimeoutMs));
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, true);
                    }
                }
                catch
                {
                    // Best-effort test cleanup only.
                }
            }
        }

        [Fact]
        public void PromptsListedGetWithAndWithoutArgsAndUnknownPromptFails()
        {
            using (StdioSession session = StdioSession.Start())
            {
                session.SendInitialize(1, "2025-06-18");
                JObject initialize = session.WaitForId(1);
                Assert.NotNull(initialize["result"]["capabilities"]["prompts"]);
                session.SendRaw("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"prompts/list\",\"params\":{}}");
                JObject list = session.WaitForId(2);
                JArray prompts = (JArray)list["result"]["prompts"];
                Assert.Equal(5, prompts.Count);
                var promptNames = new List<string>();
                JObject bootstrap = null;
                JObject layoutGrid = null;
                foreach (JObject prompt in prompts)
                {
                    promptNames.Add((string)prompt["name"]);
                    if ((string)prompt["name"] == "bootstrap_scada_project") bootstrap = prompt;
                    if ((string)prompt["name"] == "layout_grid") layoutGrid = prompt;
                }

                Assert.Contains("bootstrap_scada_project", promptNames);
                Assert.Contains("design_hmi_page", promptNames);
                Assert.Contains("layout_grid", promptNames);
                Assert.Contains("wire_pid_and_animations", promptNames);
                Assert.Contains("qa_graphics_page", promptNames);
                Assert.NotNull(layoutGrid);
                var layoutGridArgNames = new List<string>();
                foreach (JObject arg in (JArray)layoutGrid["arguments"])
                {
                    layoutGridArgNames.Add((string)arg["name"]);
                    Assert.False(arg["required"] != null && (bool)arg["required"]);
                }
                Assert.Contains("archetype", layoutGridArgNames);
                Assert.Contains("theme", layoutGridArgNames);
                Assert.Contains("card_count", layoutGridArgNames);
                Assert.NotNull(bootstrap);
                var argNames = new List<string>();
                foreach (JObject arg in (JArray)bootstrap["arguments"])
                {
                    argNames.Add((string)arg["name"]);
                    Assert.False(arg["required"] != null && (bool)arg["required"]);
                }
                Assert.Contains("project_name", argNames);
                Assert.Contains("starter_style", argNames);
                Assert.Contains("plc_protocol", argNames);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"prompts/get\",\"params\":{\"name\":\"bootstrap_scada_project\",\"arguments\":{\"project_name\":\"SteamBoiler\",\"starter_style\":\"situational_awareness\"}}}");
                JObject getWithArgs = session.WaitForId(3);
                string withArgsText = (string)getWithArgs["result"]["messages"][0]["content"]["text"];
                Assert.Contains("SteamBoiler", withArgsText);
                Assert.Contains("situational_awareness", withArgsText);
                Assert.Contains("citech://guides/scada-bootstrap", withArgsText);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":4,\"method\":\"prompts/get\",\"params\":{\"name\":\"qa_graphics_page\"}}");
                JObject getNoArgs = session.WaitForId(4);
                string noArgsText = (string)getNoArgs["result"]["messages"][0]["content"]["text"];
                Assert.Contains("citech://guides/visual-qa", noArgsText);
                Assert.Contains("layout_diagnostics", noArgsText);
                Assert.Contains(">= 16/20", noArgsText);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":6,\"method\":\"prompts/get\",\"params\":{\"name\":\"layout_grid\",\"arguments\":{\"archetype\":\"trend\",\"theme\":\"vivid_dark\"}}}");
                JObject layoutGet = session.WaitForId(6);
                string layoutText = (string)layoutGet["result"]["messages"][0]["content"]["text"];
                Assert.Contains("trend", layoutText);
                Assert.Contains("vivid_dark", layoutText);
                Assert.Contains("x=24, y=24, w=1872, h=72", layoutText);
                Assert.Contains("x=24, y=1000, w=1872, h=56", layoutText);

                session.Send("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"prompts/get\",\"params\":{\"name\":\"no_such_prompt\"}}");
                JObject unknown = session.WaitForId(5);
                Assert.Equal(-32602, (int)unknown["error"]["code"]);

                session.AssertStdoutPurity();
                Assert.Equal(0, session.CloseAndWaitForExit(ExitTimeoutMs));
            }
        }

        [Fact]
        public void UnknownCliArgumentExitsNonzeroWithUsageOnStderrAndEmptyStdout()
        {
            using (StdioSession session = StdioSession.Start("--bogus"))
            {
                int exitCode = session.WaitForExitWithoutClosingStdin(ExitTimeoutMs);
                Assert.Equal(2, exitCode);
                session.WaitForOutputDrain();
                Assert.Empty(session.StdoutLinesSnapshot());
                Assert.Contains("Usage:", session.StderrText());
            }
        }

        private sealed class StdioSession : IDisposable
        {
            private readonly Process _process;
            private readonly List<string> _stdoutLines = new List<string>();
            private readonly List<string> _stderrLines = new List<string>();
            private readonly object _gate = new object();

            private StdioSession(Process process)
            {
                _process = process;
                Thread stdoutReader = new Thread(delegate ()
                {
                    string line;
                    while ((line = _process.StandardOutput.ReadLine()) != null)
                    {
                        lock (_gate)
                        {
                            _stdoutLines.Add(line);
                        }
                    }
                });
                stdoutReader.IsBackground = true;
                stdoutReader.Start();

                Thread stderrReader = new Thread(delegate ()
                {
                    string line;
                    while ((line = _process.StandardError.ReadLine()) != null)
                    {
                        lock (_gate)
                        {
                            _stderrLines.Add(line);
                            if (_stderrLines.Count > 400)
                            {
                                _stderrLines.RemoveRange(0, _stderrLines.Count - 400);
                            }
                        }
                    }
                });
                stderrReader.IsBackground = true;
                stderrReader.Start();
            }

            public static StdioSession Start(params string[] arguments)
            {
                string exe = LocateServerExe();
                if (exe == null)
                {
                    throw Xunit.Sdk.SkipException.ForSkip("CitechMcp.Server.exe not found. Build the solution first: dotnet build -p:Platform=x86");
                }

                ProcessStartInfo startInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = string.Join(" ", QuoteArguments(arguments)),
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.EnvironmentVariables.Remove("CITECHMCP_CITECT_HOME");
                startInfo.EnvironmentVariables.Remove("CITECHMCP_USER_ROOT");

                Process process = new Process { StartInfo = startInfo };
                process.Start();
                return new StdioSession(process);
            }

            public void SendInitialize(int id, string protocolVersion)
            {
                JObject request = new JObject
                {
                    { "jsonrpc", "2.0" },
                    { "id", id },
                    { "method", "initialize" },
                    {
                        "params", new JObject
                        {
                            { "protocolVersion", protocolVersion },
                            { "capabilities", new JObject() },
                            { "clientInfo", new JObject { { "name", "CitechMcp.Tests" }, { "version", "test" } } }
                        }
                    }
                };
                Send(request.ToString(Formatting.None));
            }

            public void Send(string jsonLine)
            {
                SendRaw(jsonLine);
            }

            public void SendRaw(string line)
            {
                _process.StandardInput.WriteLine(line);
                _process.StandardInput.Flush();
            }

            public JObject WaitForId(int id)
            {
                long deadline = Environment.TickCount + ResponseTimeoutMs;
                while (Environment.TickCount < deadline)
                {
                    foreach (string line in StdoutLinesSnapshot())
                    {
                        JObject frame;
                        try
                        {
                            frame = JObject.Parse(line);
                        }
                        catch (JsonException)
                        {
                            continue;
                        }

                        JToken idToken = frame["id"];
                        if (idToken != null && idToken.Type == JTokenType.Integer && (int)idToken == id)
                        {
                            return frame;
                        }
                    }

                    if (_process.HasExited)
                    {
                        break;
                    }

                    Thread.Sleep(50);
                }

                throw new Xunit.Sdk.XunitException(
                    "Timed out waiting for response id=" + id + ".\nStdout:\n" + string.Join("\n", StdoutLinesSnapshot())
                    + "\nStderr (tail):\n" + StderrText());
            }

            public void AssertStdoutPurity()
            {
                foreach (string line in StdoutLinesSnapshot())
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JObject frame = JObject.Parse(line);
                    Assert.Equal("2.0", (string)frame["jsonrpc"]);
                }
            }

            public int CloseAndWaitForExit(int timeoutMs)
            {
                try
                {
                    _process.StandardInput.Close();
                }
                catch
                {
                    // Already closed/broken pipe on shutdown is fine.
                }

                Assert.True(_process.WaitForExit(timeoutMs), "Server did not exit within " + timeoutMs + "ms after stdin closed.\nStderr (tail):\n" + StderrText());
                WaitForOutputDrain();
                return _process.ExitCode;
            }

            public int WaitForExitWithoutClosingStdin(int timeoutMs)
            {
                Assert.True(_process.WaitForExit(timeoutMs), "Server did not exit within " + timeoutMs + "ms.\nStderr (tail):\n" + StderrText());
                return _process.ExitCode;
            }

            public void WaitForOutputDrain()
            {
                Thread.Sleep(300);
            }

            public List<string> StdoutLinesSnapshot()
            {
                lock (_gate)
                {
                    return new List<string>(_stdoutLines);
                }
            }

            public string StderrText()
            {
                lock (_gate)
                {
                    return string.Join("\n", _stderrLines.ToArray());
                }
            }

            public void Dispose()
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill();
                        _process.WaitForExit(5000);
                    }
                }
                catch
                {
                    // Best-effort test cleanup only.
                }
                finally
                {
                    _process.Dispose();
                }
            }

            private static string[] QuoteArguments(string[] arguments)
            {
                string[] quoted = new string[arguments.Length];
                for (int i = 0; i < arguments.Length; i++)
                {
                    quoted[i] = "\"" + arguments[i].Replace("\"", "\\\"") + "\"";
                }

                return quoted;
            }

            private static string LocateServerExe()
            {
                string directory = AppDomain.CurrentDomain.BaseDirectory;
                string solutionRoot = null;
                for (int depth = 0; depth < 12 && directory != null; depth++)
                {
                    if (File.Exists(Path.Combine(directory, "CitechMcp.sln")))
                    {
                        solutionRoot = directory;
                        break;
                    }

                    DirectoryInfo parent = Directory.GetParent(directory);
                    directory = parent != null ? parent.FullName : null;
                }

                if (solutionRoot == null)
                {
                    return null;
                }

                string[] candidates = new[]
                {
                    Path.Combine(solutionRoot, "src", "CitechMcp.Server", "bin", "x86", "Debug", "net48", "CitechMcp.Server.exe"),
                    Path.Combine(solutionRoot, "src", "CitechMcp.Server", "bin", "Debug", "net48", "CitechMcp.Server.exe"),
                    Path.Combine(solutionRoot, "src", "CitechMcp.Server", "bin", "x86", "Release", "net48", "CitechMcp.Server.exe"),
                    Path.Combine(solutionRoot, "src", "CitechMcp.Server", "bin", "Release", "net48", "CitechMcp.Server.exe")
                };
                foreach (string candidate in candidates)
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }

                return null;
            }
        }
    }
}
