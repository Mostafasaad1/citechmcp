namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// A structured <b>Compile Diagnostic</b>: one error or warning produced
    /// by compiling a <b>Project</b>, identifying the offending table,
    /// record, field, code, and message. <see cref="Severity"/> and
    /// <see cref="Context"/> are populated only when evidenced by the raw
    /// compile text (documented Compile Messages fields Type and Context,
    /// ADR 0007); unparseable lines carry only <see cref="Message"/>.
    /// </summary>
    public sealed class CompileDiagnostic
    {
        public string Table { get; set; }

        public string Record { get; set; }

        public string Field { get; set; }

        public string Code { get; set; }

        public string Message { get; set; }

        /// <summary>
        /// Documented Type field value normalized to <c>ERROR</c>,
        /// <c>WARNING</c>, or <c>FATAL</c> when evidenced (leading Type
        /// token, or derived from an <c>E</c>/<c>W</c>/<c>F</c> code prefix);
        /// otherwise null.
        /// </summary>
        public string Severity { get; set; }

        /// <summary>
        /// Documented Context field: the braced <c>{...}</c> location text
        /// when present in the raw line; otherwise null.
        /// </summary>
        public string Context { get; set; }
    }
}
