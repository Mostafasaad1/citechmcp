using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Standard tool envelope returned by every handler and by dispatch:
    /// success is <c>{ok:true, data, warnings[]}</c>; failure is
    /// <c>{ok:false, error:{code, message, details}}</c>. Exactly one of
    /// <see cref="Data"/> (success) or <see cref="Error"/> (failure) is set.
    /// </summary>
    public sealed class ToolResult
    {
        private ToolResult(bool ok, object data, IReadOnlyList<string> warnings, ToolError error)
        {
            Ok = ok;
            Data = data;
            Warnings = warnings ?? new string[0];
            Error = error;
        }

        public bool Ok { get; }

        public object Data { get; }

        public IReadOnlyList<string> Warnings { get; }

        public ToolError Error { get; }

        public static ToolResult Success(object data, IEnumerable<string> warnings = null)
        {
            List<string> warningList = warnings == null ? new List<string>() : new List<string>(warnings);
            return new ToolResult(true, data, warningList, null);
        }

        public static ToolResult Failure(ToolErrorCode code, string message, object details = null)
        {
            return new ToolResult(false, null, new string[0], new ToolError(code, message, details));
        }

        public static ToolResult Failure(ToolError error)
        {
            if (error == null)
            {
                throw new ArgumentNullException(nameof(error));
            }

            return new ToolResult(false, null, new string[0], error);
        }
    }
}
