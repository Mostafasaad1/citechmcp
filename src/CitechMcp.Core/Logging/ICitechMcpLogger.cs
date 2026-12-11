using System;

namespace CitechMcp.Core.Logging
{
    /// <summary>
    /// Minimal logging seam for CitechMCP. Diagnostics go to a daily rolling
    /// log file and (when wired by the Server host) to stderr. Stdout is
    /// reserved exclusively for the future MCP stdio transport framing.
    /// </summary>
    public interface ICitechMcpLogger
    {
        void Info(string message);

        void Warning(string message);

        void Error(string message, Exception exception = null);
    }
}
