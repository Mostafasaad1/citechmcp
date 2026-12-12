namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// One single-tag outcome of a CtAPI <c>ctTagWrite</c> lane
    /// (<c>runtime_write_tag</c>, ticket #30): on success the write was
    /// applied with the caller's value string forwarded
    /// <b>verbatim</b> (the service echoes that same string back as
    /// <c>value_written</c>; no read-back is performed — ADR 0016 Lane D
    /// proved the write itself, and the ticket shape carries no
    /// read-back field). On failure <see cref="Gle"/> carries the raw
    /// <c>GetLastError</c> and <see cref="CitectStatus"/> the derived
    /// Citect status when applicable (spike-frozen unknown-tag status
    /// 424 applies to writes by design; live confirmation is part of
    /// hardening ticket #32). The Core service maps failures to the
    /// frozen codes via <see cref="RuntimeCtApiErrors"/> (424 ⇒
    /// <c>not_found</c>; other Citect statuses ⇒
    /// <c>validation_failed</c>; Win32 gle 2/233 ⇒
    /// <c>validation_failed</c>/<c>reason=runtime_not_running</c>; other
    /// Win32 ⇒ <c>internal_error</c>).
    /// </summary>
    public sealed class RuntimeTagWriteResult
    {
        public string TagName { get; set; }

        public bool Success { get; set; }

        /// <summary>Raw <c>GetLastError</c> when the write failed; null on success.</summary>
        public uint? Gle { get; set; }

        /// <summary>Derived Citect status (<c>gle − 0x10000000</c>) for Citect errors; null for Win32 errors/success.</summary>
        public int? CitectStatus { get; set; }

        /// <summary>Adapter-composed failure message (raw native detail); null on success.</summary>
        public string ErrorMessage { get; set; }

        /// <summary>Builds a successful single-tag write result.</summary>
        public static RuntimeTagWriteResult Ok(string tagName)
        {
            return new RuntimeTagWriteResult { TagName = tagName, Success = true };
        }

        /// <summary>Builds a failed write result from a raw gle (status derived via <see cref="RuntimeCtApiErrors.CitectStatusOf"/>).</summary>
        public static RuntimeTagWriteResult Failed(string tagName, uint gle, string message)
        {
            return new RuntimeTagWriteResult
            {
                TagName = tagName,
                Success = false,
                Gle = gle,
                CitectStatus = RuntimeCtApiErrors.CitectStatusOf(gle),
                ErrorMessage = message
            };
        }
    }
}
