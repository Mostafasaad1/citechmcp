using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Collaborators handed to every tool handler at dispatch time: the
    /// two edge seams and the logger. Production handlers run against the
    /// real host/Builder implementations; tests inject the fakes, so all
    /// business logic runs for real against temporary disk directories.
    /// </summary>
    public sealed class ToolContext
    {
        public ToolContext(ICitectHostEnvironment hostEnvironment, IGraphicsBuilderBridge graphicsBuilder, ICitechMcpLogger logger)
        {
            HostEnvironment = hostEnvironment;
            GraphicsBuilder = graphicsBuilder;
            Logger = logger;
        }

        public ICitectHostEnvironment HostEnvironment { get; }

        public IGraphicsBuilderBridge GraphicsBuilder { get; }

        public ICitechMcpLogger Logger { get; }
    }
}
