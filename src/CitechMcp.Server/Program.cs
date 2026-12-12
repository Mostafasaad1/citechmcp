using System;
using System.IO;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.GraphicsBuilder;

namespace CitechMcp.Server
{
    /// <summary>
    /// CitechMCP stdio MCP server host. Parses CLI overrides
    /// (<c>--citect-home</c> / <c>--user-root</c> plus the
    /// <c>--allow-runtime-writes</c> Runtime Write Gate flag, ticket #30;
    /// unknown arguments print usage to stderr and exit nonzero before
    /// the transport starts),
    /// composes the production <see cref="ICitectHostEnvironment"/> and the
    /// single <see cref="ToolRegistry"/> with <c>diagnose_environment</c>,
    /// then blocks on the MCP stdio transport until stdin closes.
    /// Diagnostics go to stderr / the rolling log file; stdout carries
    /// only MCP protocol frames.
    /// </summary>
    internal static class Program
    {
        internal const int ExitUsageError = 2;
        internal const int ExitHandled = -1;

        /// <summary>The startup flag that opens the <b>Runtime Write Gate</b> (ticket #30).</summary>
        internal const string AllowRuntimeWritesFlag = "--allow-runtime-writes";

        private static int Main(string[] args)
        {
            string citectHomeOverride;
            string userRootOverride;
            bool allowRuntimeWrites;
            int parseResult = ParseArguments(args, out citectHomeOverride, out userRootOverride, out allowRuntimeWrites, Console.Error);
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

            ToolRegistry registry = ProductionComposition.CreateRegistry();

            IGraphicsBuilderBridge graphicsBuilder = ProductionComposition.CreateGraphicsBuilderBridge(hostEnvironment, logger);

            ToolContext context = ProductionComposition.CreateToolContext(hostEnvironment, graphicsBuilder, logger, allowRuntimeWrites);

            ResolvedPath home = hostEnvironment.ResolveCitectHomePath();
            ResolvedPath userRoot = hostEnvironment.ResolveUserRootPath();
            logger.Info(
                "CitechMCP starting. Citect home: " + (home.Path ?? "(not found)") + " [" + home.Source.ToWireString() + "]; "
                + "user root: " + (userRoot.Path ?? "(not found)") + " [" + userRoot.Source.ToWireString() + "]; "
                + "registered tools: " + registry.Definitions.Count + "; "
                + "runtime writes: " + (allowRuntimeWrites ? "ALLOWED (--allow-runtime-writes)" : "disabled (read-only; gated tools fail closed)") + ".");

            int exitCode = new McpStdioServer(registry, context, logger).Run();

            // Ticket #32 live evidence: after a CtAPI timeout faults the
            // adapter's MTA worker, the abandoned thread stays wedged in a
            // native ctapi call and the process does not terminate when
            // Main merely returns (the transport already logged its stop;
            // the server only died when the host killed it after 90s).
            // The transport is stopped and the logger writes synchronously
            // per line, so exit explicitly instead of returning into a
            // runtime shutdown that waits on the wedged worker.
            Environment.Exit(exitCode);
            return exitCode;
        }

        /// <summary>
        /// Parses the server CLI (internal for offline CLI tests; the
        /// production host passes <see cref="Console.Error"/>). Returns
        /// 0 on success, <see cref="ExitHandled"/> for
        /// <c>--help</c>/<c>-h</c>, <see cref="ExitUsageError"/> for a
        /// missing flag value, an invalid boolean gate value, or any
        /// unknown argument (exactly the pre-existing handling).
        /// <paramref name="allowRuntimeWrites"/> defaults false and is
        /// set only by the bare <c>--allow-runtime-writes</c> flag (or
        /// an explicit <c>=true</c>/<c>=false</c>); it is parsed once
        /// here and handed to production composition.
        /// </summary>
        internal static int ParseArguments(string[] args, out string citectHome, out string userRoot, out bool allowRuntimeWrites, TextWriter output)
        {
            citectHome = null;
            userRoot = null;
            allowRuntimeWrites = false;
            if (args == null)
            {
                return 0;
            }

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg == "--help" || arg == "-h")
                {
                    WriteUsage(output);
                    return ExitHandled;
                }

                if (IsFlag(arg, CitectHostEnvironment.CitectHomeCliFlag))
                {
                    string value = FlagValue(arg, CitectHostEnvironment.CitectHomeCliFlag, args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        output.WriteLine("Missing value for " + CitectHostEnvironment.CitectHomeCliFlag + ".");
                        WriteUsage(output);
                        return ExitUsageError;
                    }

                    citectHome = value;
                }
                else if (IsFlag(arg, CitectHostEnvironment.UserRootCliFlag))
                {
                    string value = FlagValue(arg, CitectHostEnvironment.UserRootCliFlag, args, ref i);
                    if (string.IsNullOrWhiteSpace(value))
                    {
                        output.WriteLine("Missing value for " + CitectHostEnvironment.UserRootCliFlag + ".");
                        WriteUsage(output);
                        return ExitUsageError;
                    }

                    userRoot = value;
                }
                else if (IsFlag(arg, AllowRuntimeWritesFlag))
                {
                    int equals = arg.IndexOf('=');
                    if (equals < 0)
                    {
                        allowRuntimeWrites = true;
                    }
                    else
                    {
                        string inline = arg.Substring(equals + 1).Trim();
                        bool parsed;
                        if (!bool.TryParse(inline, out parsed))
                        {
                            output.WriteLine("Invalid value '" + inline + "' for " + AllowRuntimeWritesFlag
                                + ": expected 'true' or 'false' (or omit '=value' to enable).");
                            WriteUsage(output);
                            return ExitUsageError;
                        }

                        allowRuntimeWrites = parsed;
                    }
                }
                else
                {
                    output.WriteLine("Unknown argument '" + arg + "'.");
                    WriteUsage(output);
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

        private static void WriteUsage(TextWriter writer)
        {
            writer.WriteLine("Usage: CitechMcp.Server [--citect-home <path>] [--user-root <path>] [--allow-runtime-writes]");
            writer.WriteLine("  --citect-home <path>   Citect SCADA 2018 R2 install root (overrides env/registry/standard discovery)");
            writer.WriteLine("  --user-root <path>     Citect user-data root containing Projects (overrides env/registry/standard discovery)");
            writer.WriteLine("  --allow-runtime-writes  Open the Runtime Write Gate: allow runtime_write_tag / runtime_call_cicode to write/execute against a running Runtime (default disabled/read-only: gated tools fail closed with runtime_writes_disabled)");
            writer.WriteLine("Environment overrides: CITECHMCP_CITECT_HOME, CITECHMCP_USER_ROOT");
            writer.WriteLine("Precedence: CLI > environment > Windows Registry / citect.ini > standard paths. Speaks MCP over stdio until stdin closes.");
        }

    }
}
