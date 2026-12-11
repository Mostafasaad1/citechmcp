using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Single-source tool registry and in-process dispatcher. Tools are
    /// registered once (name, description, input schema, handler); the
    /// same registration drives tool listing and <see cref="Dispatch"/>.
    /// Dispatch always returns the standard envelope: handler
    /// <see cref="ToolException"/>s keep their frozen code, any other
    /// handler exception maps to <c>internal_error</c>, and an unknown
    /// tool maps to <c>not_found</c>.
    /// </summary>
    public sealed class ToolRegistry
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, ToolDefinition> _toolsByName = new Dictionary<string, ToolDefinition>(StringComparer.Ordinal);
        private readonly List<ToolDefinition> _tools = new List<ToolDefinition>();

        /// <summary>Snapshot of every registered tool definition, in registration order.</summary>
        public IReadOnlyList<ToolDefinition> Definitions
        {
            get
            {
                lock (_gate)
                {
                    return new List<ToolDefinition>(_tools);
                }
            }
        }

        public void Register(ToolDefinition definition)
        {
            if (definition == null)
            {
                throw new ArgumentNullException(nameof(definition));
            }

            lock (_gate)
            {
                if (_toolsByName.ContainsKey(definition.Name))
                {
                    throw new ArgumentException("A tool named '" + definition.Name + "' is already registered.", nameof(definition));
                }

                _toolsByName.Add(definition.Name, definition);
                _tools.Add(definition);
            }
        }

        public bool TryGet(string toolName, out ToolDefinition definition)
        {
            definition = null;
            if (string.IsNullOrWhiteSpace(toolName))
            {
                return false;
            }

            lock (_gate)
            {
                return _toolsByName.TryGetValue(toolName, out definition);
            }
        }

        public ToolResult Dispatch(string toolName, IReadOnlyDictionary<string, object> arguments, ToolContext context)
        {
            if (string.IsNullOrWhiteSpace(toolName))
            {
                return ToolResult.Failure(ToolErrorCode.ValidationFailed, "Tool name is required.");
            }

            ToolDefinition definition;
            if (!TryGet(toolName, out definition))
            {
                return ToolResult.Failure(
                    ToolErrorCode.NotFound,
                    "Unknown tool '" + toolName + "'.",
                    new Dictionary<string, object> { { "tool_name", toolName } });
            }

            IReadOnlyDictionary<string, object> safeArguments = arguments ?? new Dictionary<string, object>();

            try
            {
                ToolResult result = definition.Handler(context, safeArguments);
                if (result == null)
                {
                    LogError(context, "Tool '" + toolName + "' handler returned null.");
                    return ToolResult.Failure(
                        ToolErrorCode.InternalError,
                        "Internal error while executing tool '" + toolName + "'.");
                }

                return result;
            }
            catch (ToolException ex)
            {
                if (context != null && context.Logger != null)
                {
                    context.Logger.Warning("Tool '" + toolName + "' failed with " + ex.Code.ToWireString() + ": " + ex.Message);
                }

                return ToolResult.Failure(ex.Code, ex.Message, ex.Details);
            }
            catch (Exception ex)
            {
                LogError(context, "Tool '" + toolName + "' threw an unhandled exception.", ex);
                return ToolResult.Failure(
                    ToolErrorCode.InternalError,
                    "Internal error while executing tool '" + toolName + "'.",
                    new Dictionary<string, object>
                    {
                        { "exception_type", ex.GetType().Name },
                        { "exception_message", ex.Message }
                    });
            }
        }

        private static void LogError(ToolContext context, string message, Exception exception = null)
        {
            if (context != null && context.Logger != null)
            {
                context.Logger.Error(message, exception);
            }
        }
    }
}
