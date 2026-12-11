namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Failure payload of the standard tool envelope:
    /// <c>{ok:false, error:{code, message, details}}</c>. <see cref="Details"/>
    /// carries typed per-code details (for example the dependent-record
    /// list for <c>dependent_records_exist</c>); it is opaque at this layer.
    /// </summary>
    public sealed class ToolError
    {
        public ToolError(ToolErrorCode code, string message, object details = null)
        {
            Code = code;
            Message = message ?? string.Empty;
            Details = details;
        }

        public ToolErrorCode Code { get; }

        /// <summary>Frozen snake_case wire string for <see cref="Code"/>.</summary>
        public string WireCode
        {
            get { return Code.ToWireString(); }
        }

        public string Message { get; }

        public object Details { get; }
    }
}
