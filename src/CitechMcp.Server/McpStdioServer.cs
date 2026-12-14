using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace CitechMcp.Server
{
    /// <summary>
    /// MCP stdio transport host (ModelContextProtocol.Core 2.4.1,
    /// netstandard2.0 asset, proven on net48/x86 by the transport spike —
    /// see docs/adr/0006). Bridges the single Core <see cref="ToolRegistry"/>
    /// to the SDK's low-level handlers and the <c>hmi-guidelines</c>
    /// resources to the user-root filesystem scan. Stdout carries only
    /// protocol frames written by the SDK transport; all diagnostics go
    /// to the Core logger (stderr + rolling file).
    ///
    /// Wire format choice (single, consistent): <c>tools/call</c> results
    /// always carry the standard envelope as one text content block —
    /// success <c>{ok:true,data,warnings}</c>, failure
    /// <c>{ok:false,error:{code,message,details}}</c> with
    /// <c>isError:true</c>. No structuredContent is used. The one
    /// exception (ticket #16, <c>preview_graphics_page</c>): a result
    /// carrying image bytes gets a second MCP <c>image</c> content
    /// block (base64 data + mimeType) after the text envelope; the raw
    /// bytes never enter the JSON text. Every other tool keeps the
    /// single-text-block shape unchanged.
    /// </summary>
    internal sealed class McpStdioServer
    {
        public const string ServerName = "CitechMCP";
        public const string ServerVersion = "0.1.0";

        private static readonly JsonSerializerOptions EnvelopeJsonOptions = new JsonSerializerOptions();

        private readonly ToolRegistry _registry;
        private readonly ToolContext _context;
        private readonly ICitechMcpLogger _logger;

        public McpStdioServer(ToolRegistry registry, ToolContext context, ICitechMcpLogger logger)
        {
            _registry = registry;
            _context = context;
            _logger = logger;
        }

        public int Run()
        {
            SdkLoggerFactory loggerFactory = new SdkLoggerFactory(_logger);
            McpServerOptions options = new McpServerOptions
            {
                ServerInfo = new Implementation { Name = ServerName, Version = ServerVersion },
                Capabilities = new ServerCapabilities
                {
                    Tools = new ToolsCapability(),
                    Resources = new ResourcesCapability(),
                    // Issue #58 (ADR-0022): structured workflow prompts
                    // backed by the pure Core McpPromptCatalog; issue #66
                    // (ADR-0023) adds the 5th, layout_grid. Zero new tools.
                    Prompts = new PromptsCapability()
                },
                Handlers = new McpServerHandlers
                {
                    ListToolsHandler = ListTools,
                    CallToolHandler = CallTool,
                    ListResourcesHandler = ListResources,
                    ReadResourceHandler = ReadResource,
                    ListPromptsHandler = ListPrompts,
                    GetPromptHandler = GetPrompt
                }
            };

            try
            {
                _logger.Info("CitechMCP stdio transport starting (server " + ServerName + " " + ServerVersion + ", tools: " + _registry.Definitions.Count + ").");
                StdioServerTransport transport = new StdioServerTransport(options, loggerFactory);
                McpServer server = McpServer.Create(transport, options, loggerFactory, null);
                server.RunAsync(CancellationToken.None).GetAwaiter().GetResult();
                _logger.Info("CitechMCP stdio transport stopped (stdin closed).");
                return 0;
            }
            catch (Exception ex)
            {
                _logger.Error("CitechMCP stdio transport failed.", ex);
                return 1;
            }
        }

        private ValueTask<ListToolsResult> ListTools(RequestContext<ListToolsRequestParams> context, CancellationToken cancellationToken)
        {
            List<Tool> tools = new List<Tool>();
            foreach (ToolDefinition definition in _registry.Definitions)
            {
                tools.Add(new Tool
                {
                    Name = definition.Name,
                    Description = definition.Description,
                    InputSchema = JsonSerializer.SerializeToElement(definition.InputSchema, EnvelopeJsonOptions).Clone()
                });
            }

            return new ValueTask<ListToolsResult>(new ListToolsResult { Tools = tools });
        }

        private ValueTask<CallToolResult> CallTool(RequestContext<CallToolRequestParams> context, CancellationToken cancellationToken)
        {
            CallToolRequestParams parameters = context.Params;
            Dictionary<string, object> arguments = ConvertArguments(parameters != null ? parameters.Arguments : null);

            ToolResult result = _registry.Dispatch(parameters != null ? parameters.Name : null, arguments, _context);

            return new ValueTask<CallToolResult>(BuildCallToolResult(result));
        }

        /// <summary>
        /// Builds the wire result for one dispatched tool: always the
        /// text envelope block first; when the result carries image
        /// bytes (ticket #16 preview only), a second MCP image block
        /// with base64 data + mime type follows. Internal-static so
        /// unit tests can pin the wire shape without a subprocess.
        /// </summary>
        internal static CallToolResult BuildCallToolResult(ToolResult result)
        {
            if (result == null) throw new ArgumentNullException("result");

            var content = new List<ContentBlock>
            {
                new TextContentBlock { Text = SerializeEnvelope(result) }
            };

            if (result.Ok && result.ImageBytes != null && result.ImageBytes.Length > 0)
            {
                content.Add(new ImageContentBlock
                {
                    MimeType = result.ImageMimeType ?? "application/octet-stream",
                    // SDK 2.4.1: ImageContentBlock.Data holds the base64 TEXT
                    // (the serializer UTF-8-decodes the memory into the JSON
                    // string). Stuffing raw image bytes here corrupts invalid
                    // UTF-8 sequences into U+FFFD on the wire (live demo
                    // evidence, ticket #17) — store base64 ASCII bytes instead.
                    Data = Encoding.ASCII.GetBytes(Convert.ToBase64String(result.ImageBytes))
                });
            }

            return new CallToolResult
            {
                IsError = !result.Ok,
                Content = content
            };
        }

        private ValueTask<ListResourcesResult> ListResources(RequestContext<ListResourcesRequestParams> context, CancellationToken cancellationToken)
        {
            List<Resource> resources = new List<Resource>();
            // Issue #58 (ADR-0022): modular 5+1 built-in guides, always
            // advertised (index citech://guides/hmi-design first).
            foreach (GuideDefinition guide in GuideCatalog.All)
            {
                resources.Add(new Resource
                {
                    Name = guide.Name,
                    Uri = guide.Uri,
                    MimeType = guide.MimeType,
                    Description = guide.Description
                });
            }
            string userRoot = ResolveUserRootPathOrNull();
            foreach (string projectName in HmiGuidelines.ListProjectsWithGuidelines(userRoot))
            {
                resources.Add(new Resource
                {
                    Name = projectName + " HMI guidelines",
                    Uri = HmiGuidelines.BuildUri(projectName),
                    MimeType = HmiGuidelines.MimeType,
                    Description = "HMI layout guidelines (hmi-guidelines.md) for Project '" + projectName + "'."
                });
            }

            return new ValueTask<ListResourcesResult>(new ListResourcesResult { Resources = resources });
        }

        private ValueTask<ReadResourceResult> ReadResource(RequestContext<ReadResourceRequestParams> context, CancellationToken cancellationToken)
        {
            ReadResourceRequestParams parameters = context.Params;
            string uri = parameters != null ? parameters.Uri : null;

            GuideDefinition guide;
            if (GuideCatalog.TryGetByUri(uri, out guide))
            {
                return new ValueTask<ReadResourceResult>(new ReadResourceResult
                {
                    Contents = new List<ResourceContents>
                    {
                        new TextResourceContents
                        {
                            Uri = uri,
                            MimeType = guide.MimeType,
                            Text = guide.GetContent()
                        }
                    }
                });
            }

            string projectName;
            string content;
            if (!HmiGuidelines.TryParseProjectName(uri, out projectName)
                || !HmiGuidelines.TryReadGuidelines(ResolveUserRootPathOrNull(), projectName, out content))
            {
                throw new McpProtocolException(
                    "Resource '" + (uri ?? string.Empty) + "' was not found. Only the seven citech://guides/* built-in guides (including citech://guides/theme.json) and citech://projects/{project_name}/hmi-guidelines resources with an existing hmi-guidelines.md are advertised.",
                    McpErrorCode.InvalidParams);
            }

            return new ValueTask<ReadResourceResult>(new ReadResourceResult
            {
                Contents = new List<ResourceContents>
                {
                    new TextResourceContents
                    {
                        Uri = uri,
                        MimeType = HmiGuidelines.MimeType,
                        Text = content
                    }
                }
            });
        }

        private ValueTask<ListPromptsResult> ListPrompts(RequestContext<ListPromptsRequestParams> context, CancellationToken cancellationToken)
        {
            var prompts = new List<Prompt>();
            foreach (McpPromptDefinition definition in McpPromptCatalog.All)
            {
                var arguments = new List<PromptArgument>();
                foreach (McpPromptArgumentDefinition argument in definition.Arguments)
                {
                    arguments.Add(new PromptArgument
                    {
                        Name = argument.Name,
                        Description = argument.Description,
                        Required = argument.Required
                    });
                }

                prompts.Add(new Prompt
                {
                    Name = definition.Name,
                    Description = definition.Description,
                    Arguments = arguments
                });
            }

            return new ValueTask<ListPromptsResult>(new ListPromptsResult { Prompts = prompts });
        }

        private ValueTask<GetPromptResult> GetPrompt(RequestContext<GetPromptRequestParams> context, CancellationToken cancellationToken)
        {
            GetPromptRequestParams parameters = context != null ? context.Params : null;
            string name = parameters != null ? parameters.Name : null;
            Dictionary<string, string> arguments = ConvertPromptArguments(parameters != null ? parameters.Arguments : null);

            McpPromptResult result;
            if (!McpPromptCatalog.TryGetPrompt(name, arguments, out result))
            {
                var available = new List<string>();
                foreach (McpPromptDefinition definition in McpPromptCatalog.All) available.Add(definition.Name);
                throw new McpProtocolException(
                    "Prompt '" + (name ?? string.Empty) + "' was not found. Available prompts: " + string.Join(", ", available.ToArray()) + ".",
                    McpErrorCode.InvalidParams);
            }

            var messages = new List<PromptMessage>();
            foreach (McpPromptMessage message in result.Messages)
            {
                messages.Add(new PromptMessage
                {
                    Role = Role.User,
                    Content = new TextContentBlock { Text = message.Text }
                });
            }

            return new ValueTask<GetPromptResult>(new GetPromptResult
            {
                Description = result.Description,
                Messages = messages
            });
        }

        private static Dictionary<string, string> ConvertPromptArguments(IDictionary<string, JsonElement> arguments)
        {
            var converted = new Dictionary<string, string>();
            if (arguments == null) return converted;

            foreach (KeyValuePair<string, JsonElement> entry in arguments)
            {
                converted[entry.Key] = ConvertPromptArgumentValue(entry.Value);
            }

            return converted;
        }

        private static string ConvertPromptArgumentValue(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.String:
                    return element.GetString() ?? string.Empty;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    return string.Empty;
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return "false";
                default:
                    return element.GetRawText();
            }
        }

        private string ResolveUserRootPathOrNull()
        {
            ICitectHostEnvironment host = _context != null ? _context.HostEnvironment : null;
            if (host == null)
            {
                return null;
            }

            ResolvedPath resolved = host.ResolveUserRootPath();
            return resolved != null ? resolved.Path : null;
        }

        private static string SerializeEnvelope(ToolResult result)
        {
            Dictionary<string, object> envelope;
            if (result.Ok)
            {
                envelope = new Dictionary<string, object>
                {
                    { "ok", true },
                    { "data", result.Data },
                    { "warnings", new List<string>(result.Warnings) }
                };
            }
            else
            {
                envelope = new Dictionary<string, object>
                {
                    { "ok", false },
                    {
                        "error", new Dictionary<string, object>
                        {
                            { "code", result.Error.WireCode },
                            { "message", result.Error.Message },
                            { "details", result.Error.Details }
                        }
                    }
                };
            }

            return JsonSerializer.Serialize(envelope, EnvelopeJsonOptions);
        }

        private static Dictionary<string, object> ConvertArguments(IDictionary<string, JsonElement> arguments)
        {
            Dictionary<string, object> converted = new Dictionary<string, object>();
            if (arguments == null)
            {
                return converted;
            }

            foreach (KeyValuePair<string, JsonElement> entry in arguments)
            {
                converted[entry.Key] = ConvertJsonElement(entry.Value);
            }

            return converted;
        }

        private static object ConvertJsonElement(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    {
                        Dictionary<string, object> map = new Dictionary<string, object>();
                        foreach (JsonProperty property in element.EnumerateObject())
                        {
                            map[property.Name] = ConvertJsonElement(property.Value);
                        }

                        return map;
                    }
                case JsonValueKind.Array:
                    {
                        List<object> list = new List<object>();
                        foreach (JsonElement item in element.EnumerateArray())
                        {
                            list.Add(ConvertJsonElement(item));
                        }

                        return list;
                    }
                case JsonValueKind.String:
                    return element.GetString();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                case JsonValueKind.Number:
                    {
                        long integer;
                        if (element.TryGetInt64(out integer))
                        {
                            return integer;
                        }

                        double number;
                        return element.TryGetDouble(out number) ? (object)number : null;
                    }
                default:
                    return null;
            }
        }
    }
}
