using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Frozen CtAPI error constants and mapping helpers from ADR 0016
    /// (spike-proven on this install): Citect statuses are offset by
    /// <see cref="CitectErrorBase"/> from <c>GetLastError</c>; Win32
    /// codes below the base mean transport/connection trouble. Unknown
    /// tag ⇒ Citect status 424 (frozen live from Lane D,
    /// <c>gle=0x100001A8</c>); disconnected connect ⇒ Win32 <c>gle=2</c>
    /// (file not found) or 233 (pipe not connected).
    /// </summary>
    public static class RuntimeCtApiErrors
    {
        /// <summary><c>ERROR_USER_DEFINED_BASE</c> (`ctapi.h`): Citect status = gle − base.</summary>
        public const uint CitectErrorBase = 0x10000000;

        /// <summary>Spike-frozen unknown-tag Citect status (Lane D: <c>ctTagRead</c> on a bogus name).</summary>
        public const uint UnknownTagCitectStatus = 424;

        /// <summary><c>ctFindNext</c> end-of-table status (internal to enumeration; not a tool error).</summary>
        public const uint FindNextEndOfTableStatus = 347;

        /// <summary>Empty-result status: <c>ctFindFirst</c> returns NULL with status 347 (identical to end-of-table; Issue #73 spike — an empty alarm/trend result, not an error for alarm listing).</summary>
        public const uint EmptyResultStatus = 347;

        /// <summary>Invalid-filter status: <c>ctFindFirst</c> filter grammar rejected (e.g. `CATEGORY=*`, bogus field; Issue #73 spike).</summary>
        public const uint InvalidFilterStatus = 413;

        /// <summary>Invalid-search status: malformed search (e.g. wrong `TRNQUERY` arity — the documented 10-arg form, Issue #73 spike).</summary>
        public const uint InvalidSearchStatus = 274;

        /// <summary>Property-not-found status: <c>ctGetProperty</c> on a field the row's table does not carry (Issue #73 spike).</summary>
        public const uint PropertyNotFoundStatus = 348;

        /// <summary>`STATENUMERIC` disable mask (`c_STATENUMERIC_DISABLE_MASK = 0x200`, installed `TabAlarm_Utility.ci`; Issue #73 spike).</summary>
        public const int StateNumericDisableMask = 0x200;

        /// <summary>Win32 <c>ERROR_FILE_NOT_FOUND</c>: the disconnected-connect signature on this install (Lane B/D).</summary>
        public const uint ErrorFileNotFound = 2;

        /// <summary>Win32 <c>ERROR_PIPE_NOT_CONNECTED</c>: transport not established (ADR 0016).</summary>
        public const uint ErrorPipeNotConnected = 233;

        /// <summary>True when <paramref name="gle"/> is a Citect status error (<c>gle &gt; base</c> per `ctapi.h`/help).</summary>
        public static bool IsCitectError(uint gle)
        {
            return gle > CitectErrorBase;
        }

        /// <summary>Citect status for a Citect error gle, or null for a Win32 gle.</summary>
        public static int? CitectStatusOf(uint gle)
        {
            return IsCitectError(gle) ? (int?)(gle - CitectErrorBase) : null;
        }

        /// <summary>True for the Win32 not-running connect signatures (2=file-not-found, 233=pipe-not-connected).</summary>
        public static bool IsNotRunningGle(uint gle)
        {
            return gle == ErrorFileNotFound || gle == ErrorPipeNotConnected;
        }

        /// <summary>
        /// Frozen per-tag error-code mapping (ADR 0016): Citect status
        /// 424 ⇒ <c>not_found</c>; any other Citect status ⇒
        /// <c>validation_failed</c> (connection stays usable); Win32
        /// not-running gle (2/233) ⇒ <c>validation_failed</c> (the
        /// caller attaches <c>reason=runtime_not_running</c>); any other
        /// Win32 transport gle ⇒ <c>internal_error</c>. Raw gle/status
        /// always ride along in the error details/entry so the frozen
        /// code stays diagnosable. No new error code is invented.
        /// </summary>
        public static ToolErrorCode PerTagErrorCode(uint gle)
        {
            if (IsCitectError(gle))
            {
                return CitectStatusOf(gle).Value == (int)UnknownTagCitectStatus
                    ? ToolErrorCode.NotFound
                    : ToolErrorCode.ValidationFailed;
            }

            return IsNotRunningGle(gle)
                ? ToolErrorCode.ValidationFailed
                : ToolErrorCode.InternalError;
        }
    }

    /// <summary>
    /// One per-tag outcome of a CtAPI <c>ctTagRead</c> lane
    /// (<c>runtime_read_tags</c>, ticket #29): on success
    /// <see cref="Value"/> is the engine's formatted value string
    /// <b>verbatim</b> (ADR 0016 Lane D recorded a garbage-but-`ok`
    /// REAL string, <c>1.42031000505912E+31</c>; the seam never parses,
    /// scales, or sanitises it). On failure <see cref="Gle"/> carries the
    /// raw <c>GetLastError</c> and <see cref="CitectStatus"/> the derived
    /// Citect status when applicable; the Core service maps them to the
    /// frozen per-tag error code via <see cref="RuntimeCtApiErrors"/>.
    /// Quality/timestamps (<c>ctTagReadEx</c>) are deliberately absent:
    /// the spike did not prove the item struct live, so no quality field
    /// is reported rather than guessed.
    /// </summary>
    public sealed class RuntimeTagReadResult
    {
        public string Name { get; set; }

        public bool Success { get; set; }

        /// <summary>Verbatim engine string when <see cref="Success"/>; null otherwise.</summary>
        public string Value { get; set; }

        /// <summary>Raw <c>GetLastError</c> when the read failed; null on success.</summary>
        public uint? Gle { get; set; }

        /// <summary>Derived Citect status (<c>gle − 0x10000000</c>) for Citect errors; null for Win32 errors/success.</summary>
        public int? CitectStatus { get; set; }

        /// <summary>Adapter-composed failure message (raw native detail); null on success.</summary>
        public string ErrorMessage { get; set; }

        /// <summary>Builds a successful verbatim-value result.</summary>
        public static RuntimeTagReadResult Ok(string name, string value)
        {
            return new RuntimeTagReadResult { Name = name, Success = true, Value = value };
        }

        /// <summary>Builds a failed result from a raw gle (status derived via <see cref="RuntimeCtApiErrors.CitectStatusOf"/>).</summary>
        public static RuntimeTagReadResult Failed(string name, uint gle, string message)
        {
            return new RuntimeTagReadResult
            {
                Name = name,
                Success = false,
                Gle = gle,
                CitectStatus = RuntimeCtApiErrors.CitectStatusOf(gle),
                ErrorMessage = message
            };
        }
    }
}
