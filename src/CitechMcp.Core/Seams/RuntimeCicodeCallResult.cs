namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// One outcome of a CtAPI <c>ctCicode</c> synchronous call
    /// (<c>runtime_call_cicode</c>, ticket #30, ADR 0016): the caller's
    /// single function-call string is forwarded <b>verbatim</b> (the
    /// service never validates Cicode grammar — non-call-shaped input
    /// surfaces as a Citect error from <c>ctCicode</c> itself).
    /// <see cref="ReturnValue"/> is the raw <c>DWORD</c> return of
    /// <c>ctCicode</c> (TRUE/FALSE per the vendor help; the spike's
    /// <c>Version(0)</c> returned 1); <see cref="Success"/> is
    /// <c>ReturnValue != 0</c>. <see cref="Result"/> is the result-buffer
    /// string exactly as returned (the production adapter sizes the
    /// buffer at 4096 chars; a function result longer than the buffer
    /// makes <c>ctCicode</c> report failure even though the function
    /// still executed — vendor help). On failure <see cref="Gle"/>
    /// carries the raw <c>GetLastError</c> and <see cref="CitectStatus"/>
    /// the derived Citect status when applicable: a Citect-status
    /// failure (e.g. an unknown function) is <b>data</b>
    /// (<c>success:false</c> on an ok tool result), while a Win32
    /// transport/not-running gle is mapped by the Core service to a
    /// whole-call error exactly like the read lane (2/233 ⇒
    /// <c>validation_failed</c>/<c>reason=runtime_not_running</c>, other
    /// Win32 ⇒ <c>internal_error</c>). Load/connect whole-call failures
    /// never ride this DTO — they throw from the bridge like reads.
    /// </summary>
    public sealed class RuntimeCicodeCallResult
    {
        public string Expression { get; set; }

        /// <summary>True when <c>ctCicode</c> returned non-zero (TRUE).</summary>
        public bool Success { get; set; }

        /// <summary>Raw <c>DWORD</c> return value of <c>ctCicode</c> (1 = TRUE on the spike's <c>Version(0)</c> call).</summary>
        public uint ReturnValue { get; set; }

        /// <summary>Result-buffer string exactly as returned; null when the native call produced none.</summary>
        public string Result { get; set; }

        /// <summary>Raw <c>GetLastError</c> when the call returned FALSE; null on success.</summary>
        public uint? Gle { get; set; }

        /// <summary>Derived Citect status (<c>gle − 0x10000000</c>) for Citect errors; null for Win32 errors/success.</summary>
        public int? CitectStatus { get; set; }

        /// <summary>Adapter-composed failure message (raw native detail); null on success.</summary>
        public string ErrorMessage { get; set; }

        /// <summary>Builds a successful call result from the raw return value + result string.</summary>
        public static RuntimeCicodeCallResult Ok(string expression, uint returnValue, string result)
        {
            return new RuntimeCicodeCallResult
            {
                Expression = expression,
                Success = true,
                ReturnValue = returnValue,
                Result = result
            };
        }

        /// <summary>Builds a failed call result from the raw return value/result + gle (status derived via <see cref="RuntimeCtApiErrors.CitectStatusOf"/>).</summary>
        public static RuntimeCicodeCallResult Failed(string expression, uint returnValue, string result, uint gle, string message)
        {
            return new RuntimeCicodeCallResult
            {
                Expression = expression,
                Success = false,
                ReturnValue = returnValue,
                Result = result,
                Gle = gle,
                CitectStatus = RuntimeCtApiErrors.CitectStatusOf(gle),
                ErrorMessage = message
            };
        }
    }
}
