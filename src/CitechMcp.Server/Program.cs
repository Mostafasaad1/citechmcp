using System;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;

namespace CitechMcp.Server
{
    /// <summary>
    /// CitechMCP stdio MCP server host. Parses CLI overrides
    /// (<c>--citect-home</c> / <c>--user-root</c>; unknown arguments print
    /// usage to stderr and exit nonzero before the transport starts),
    /// composes the production <see cref="ICitectHostEnvironment"/> and the
    /// single <see cref="ToolRegistry"/> with <c>diagnose_environment</c>,
    /// then blocks on the MCP stdio transport until stdin closes.
    /// Diagnostics go to stderr / the rolling log file; stdout carries
    /// only MCP protocol frames.
    /// </summary>
    internal static class Program
    {
        private const int ExitUsageError = 2;
        private const int ExitHandled = -1;

        private static int Main(string[] args)
        {
            string citectHomeOverride;
            string userRootOverride;
            int parseResult = ParseArguments(args, out citectHomeOverride, out userRootOverride);
            if (parseResult == ExitHandled)
            {
                return 0;
            }

            if (parseResult != 0)
            {
                return parseResult;
            }

            ICitechMcpLogger logger = CitechMcpLogger.CreateDefault(Console.Error);

            CitectHostEnvironment hostEnvironment = new CitectHostEnvironment(citectHomeOverride, userRootOverride);

            ToolRegistry registry = new ToolRegistry();
            registry.Register(DiagnoseEnvironmentTool.CreateDefinition());
            registry.Register(ListProjectsTool.CreateDefinition());
            registry.Register(InspectProjectTool.CreateDefinition());
            registry.Register(CreateProjectTool.CreateDefinition());
            registry.Register(SetProjectIncludesTool.CreateDefinition());
            registry.Register(DescribeTableTool.CreateDefinition());
            registry.Register(ListRecordsTool.CreateDefinition());
            registry.Register(UpsertRecordTool.CreateDefinition());
            registry.Register(DeleteRecordTool.CreateDefinition());
            registry.Register(ProvisionStandaloneTopologyTool.CreateDefinition());
            registry.Register(ProvisionIoDeviceTool.CreateDefinition());
            registry.Register(QueryVariableTagsTool.CreateDefinition());
            registry.Register(BulkUpsertVariableTagsTool.CreateDefinition());
            registry.Register(DeleteVariableTagsTool.CreateDefinition());
            registry.Register(QueryEquipmentTool.CreateDefinition());
            registry.Register(BulkUpsertEquipmentTool.CreateDefinition());
            registry.Register(DeleteEquipmentTool.CreateDefinition());
            registry.Register(PackProjectTool.CreateDefinition());
            registry.Register(CompileProjectTool.CreateDefinition());
            registry.Register(ListBackupsTool.CreateDefinition());
            registry.Register(RestoreBackupTool.CreateDefinition());
            registry.Register(ListGraphicsPagesTool.CreateDefinition());
            registry.Register(ListGraphicsLibraryTool.CreateDefinition());
            registry.Register(InspectGenieTool.CreateDefinition());
            registry.Register(InspectGraphicsPageTool.CreateDefinition());
            registry.Register(CreateGraphicsPageTool.CreateDefinition());
            registry.Register(MutateGraphicsPageTool.CreateDefinition());
            registry.Register(PreviewGraphicsPageTool.CreateDefinition());

            IGraphicsBuilderBridge graphicsBuilder = new GraphicsBuilderBridge(hostEnvironment, logger);

            ToolContext context = new ToolContext(hostEnvironment, graphicsBuilder, logger);

            ResolvedPath home = hostEnvironment.ResolveCitectHomePath();
            ResolvedPath userRoot = hostEnvironment.ResolveUserRootPath();
            logger.Info(
                "CitechMCP starting. Citect home: " + (home.Path ?? "(not found)") + " [" + home.Source.ToWireString() + "]; "
                + "user root: " + (userRoot.Path ?? "(not found)") + " [" + userRoot.Source.ToWireString() + "]; "
                + "registered tools: " + registry.Definitions.Count + ".");

            return new McpStdioServer(registry, context, logger).Run();
        }

        private static int ParseArguments(string[] args, out string citectHome, out string userRoot)
        {
            citectHome = null;
            userRoot = null;
            if (args == null)
            {
                return 0;
            }

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg == "--help" || arg == "-h")
                {
                    WriteUsage(Console.Error);
                    return ExitHandled;
                }

                if (IsFlag(arg, CitectHostEnvironment.CitectHomeCliFlag))
                {
                    string value = FlagValue(arg, CitectHostEnvironment.CitectHomeCliFlag, args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        Console.Error.WriteLine("Missing value for " + CitectHostEnvironment.CitectHomeCliFlag + ".");
                        WriteUsage(Console.Error);
                        return ExitUsageError;
                    }

                    citectHome = value;
                }
                else if (IsFlag(arg, CitectHostEnvironment.UserRootCliFlag))
                {
                    string value = FlagValue(arg, CitectHostEnvironment.UserRootCliFlag, args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        Console.Error.WriteLine("Missing value for " + CitectHostEnvironment.UserRootCliFlag + ".");
                        WriteUsage(Console.Error);
                        return ExitUsageError;
                    }

                    userRoot = value;
                }
                else
                {
                    Console.Error.WriteLine("Unknown argument '" + arg + "'.");
                    WriteUsage(Console.Error);
                    return ExitUsageError;
                }
            }

            return 0;
        }

        private static bool IsFlag(string arg, string flag)
        {
            return arg == flag || arg.StartsWith(flag + "=", StringComparison.Ordinal);
        }

        private static string FlagValue(string arg, string flag, string[] args, ref int index)
        {
            int equals = arg.IndexOf('=');
            if (equals >= 0)
            {
                return arg.Substring(equals + 1).Trim();
            }

            if (index + 1 >= args.Length)
            {
                return null;
            }

            index++;
            return args[index] != null ? args[index].Trim() : null;
        }

        private static void WriteUsage(System.IO.TextWriter writer)
        {
            writer.WriteLine("Usage: CitechMcp.Server [--citect-home <path>] [--user-root <path>]");
            writer.WriteLine("  --citect-home <path>   Citect SCADA 2018 R2 install root (overrides env/registry/standard discovery)");
            writer.WriteLine("  --user-root <path>     Citect user-data root containing Projects (overrides env/registry/standard discovery)");
            writer.WriteLine("Environment overrides: CITECHMCP_CITECT_HOME, CITECHMCP_USER_ROOT");
            writer.WriteLine("Precedence: CLI > environment > Windows Registry / citect.ini > standard paths. Speaks MCP over stdio until stdin closes.");
        }

    }
}
