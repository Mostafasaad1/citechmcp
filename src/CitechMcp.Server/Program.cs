using System;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Server
{
    /// <summary>
    /// Foundation-skeleton stdio host stub. Composes the Core logger
    /// (daily rolling file under %LOCALAPPDATA%\CitechMcp\logs\, mirrored
    /// to stderr), an empty tool registry (no production tools exist yet;
    /// the placeholder round-trip tool lives only in tests), and seam
    /// stubs, then exits cleanly. Stdout is never written here: it stays
    /// reserved for the MCP stdio transport, which is the next ticket.
    /// </summary>
    internal static class Program
    {
        private static int Main()
        {
            ICitechMcpLogger logger = CitechMcpLogger.CreateDefault(Console.Error);

            ToolRegistry registry = new ToolRegistry();

            ToolContext context = new ToolContext(
                new StubCitectHostEnvironment(),
                new StubGraphicsBuilderBridge(),
                logger);

            logger.Info(
                "CitechMcp.Server foundation skeleton started (x86). MCP stdio transport is not implemented yet; registered tools: "
                + registry.Definitions.Count
                + "; host seam: " + context.HostEnvironment.GetType().Name
                + "; graphics seam: " + context.GraphicsBuilder.GetType().Name + ".");

            return 0;
        }

        private sealed class StubCitectHostEnvironment : ICitectHostEnvironment
        {
            private static NotSupportedException NotImplemented()
            {
                return new NotSupportedException(
                    "Host environment resolution is not implemented in the foundation skeleton (next tickets add the resolver and the MCP stdio transport).");
            }

            public string ResolveCitectHome() { throw NotImplemented(); }

            public string ResolveUserRoot() { throw NotImplemented(); }

            public string ResolveProjectDirectory(string projectName) { throw NotImplemented(); }

            public bool IsCitectStudioRunning() { throw NotImplemented(); }

            public bool IsGraphicsBuilderRunning() { throw NotImplemented(); }
        }

        private sealed class StubGraphicsBuilderBridge : IGraphicsBuilderBridge
        {
            private static NotSupportedException NotImplemented()
            {
                return new NotSupportedException(
                    "Graphics Builder COM automation is not implemented in the foundation skeleton (the COM spike and bridge tickets fill this seam).");
            }

            public void AttachOrLaunch(string projectName) { throw NotImplemented(); }

            public bool VerifyActiveProject(string projectName) { throw NotImplemented(); }

            public bool VerifyActivePage(string projectName, string pageName) { throw NotImplemented(); }

            public System.Collections.Generic.IReadOnlyList<GraphicsPageObject> EnumeratePageObjects(string projectName, string pageName) { throw NotImplemented(); }

            public GraphicsPageObject ApplyMutation(string projectName, string pageName, GraphicsPageMutation mutation) { throw NotImplemented(); }

            public GenieSchema ProbeGenieSchema(string projectName, string genieName) { throw NotImplemented(); }

            public byte[] CapturePreview(string projectName, string pageName) { throw NotImplemented(); }

            public CompileReport ProjectCompile(string projectName) { throw NotImplemented(); }

            public void PackProject(string projectName) { throw NotImplemented(); }

            public ModalDialogInfo DetectModalDialog() { throw NotImplemented(); }
        }
    }
}
