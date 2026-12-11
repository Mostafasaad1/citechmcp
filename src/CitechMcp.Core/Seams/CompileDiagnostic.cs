namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// A structured <b>Compile Diagnostic</b>: one error or warning produced
    /// by compiling a <b>Project</b>, identifying the offending table,
    /// record, field, code, and message.
    /// </summary>
    public sealed class CompileDiagnostic
    {
        public string Table { get; set; }

        public string Record { get; set; }

        public string Field { get; set; }

        public string Code { get; set; }

        public string Message { get; set; }
    }
}
