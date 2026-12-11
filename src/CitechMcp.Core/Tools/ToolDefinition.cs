using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Handler invoked by <see cref="ToolRegistry.Dispatch"/> for one tool.
    /// Arguments are the caller-supplied input values by name; the result
    /// is always the standard envelope.
    /// </summary>
    public delegate ToolResult ToolHandler(ToolContext context, IReadOnlyDictionary<string, object> arguments);

    /// <summary>
    /// One tool, defined once: name, description, input schema, and handler.
    /// This single registration is the source for tool-listing metadata
    /// (<c>tools/list</c> in the future transport), in-process dispatch,
    /// and tests.
    /// </summary>
    public sealed class ToolDefinition
    {
        public ToolDefinition(string name, string description, object inputSchema, ToolHandler handler)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Tool name is required.", nameof(name));
            }

            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }

            Name = name;
            Description = description ?? string.Empty;
            InputSchema = inputSchema ?? new Dictionary<string, object>();
            Handler = handler;
        }

        public string Name { get; }

        public string Description { get; }

        /// <summary>Opaque input-schema description (JSON-schema-shaped in the future transport).</summary>
        public object InputSchema { get; }

        public ToolHandler Handler { get; }
    }
}
