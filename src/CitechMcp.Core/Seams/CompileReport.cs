using System.Collections.Generic;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Outcome of a <c>ProjectCompile</c> run: pass/fail status, parsed
    /// <b>Compile Diagnostics</b>, and the raw compile text.
    /// </summary>
    public sealed class CompileReport
    {
        public string ProjectName { get; set; }

        public bool Passed { get; set; }

        public IReadOnlyList<CompileDiagnostic> Diagnostics { get; set; }

        public string RawOutput { get; set; }
    }
}
