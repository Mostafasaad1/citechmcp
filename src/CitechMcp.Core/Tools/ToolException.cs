using System;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Handlers throw this to fail a tool call with a specific frozen V1
    /// error code. Dispatch maps it to the
    /// <c>{ok:false, error:{code, message, details}}</c> envelope instead
    /// of <c>internal_error</c>.
    /// </summary>
    public sealed class ToolException : Exception
    {
        public ToolException(ToolErrorCode code, string message, object details = null)
            : base(message ?? string.Empty)
        {
            Code = code;
            Details = details;
        }

        public ToolErrorCode Code { get; }

        public object Details { get; }
    }
}
