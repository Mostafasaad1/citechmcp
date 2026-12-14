using System;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Internal seam over the native 32-bit <c>ctapi.dll</c> surface the
    /// production adapter uses: one-time load preparation plus the
    /// three calls of the read lane (ticket #29) — <c>ctOpen</c> /
    /// <c>ctClose</c> (Lane A, the spike-proven connected lane, ADR
    /// 0016) and <c>ctTagRead</c> — the two gated-write calls
    /// (ticket #30) <c>ctTagWrite</c> / <c>ctCicode</c> (both
    /// spike-proven live in ADR 0016 Lane D) — and the four Issue #73
    /// enumeration calls <c>ctFindFirst</c> / <c>ctFindNext</c> /
    /// <c>ctGetProperty</c> / <c>ctFindClose</c> (spike-proven live in
    /// ADR-0024 Probes 1/3 for the `Alarm` table and 8-arg `TRNQUERY`). Handles stay
    /// <see cref="IntPtr"/> inside the Server; nothing native crosses
    /// into Core. Tests substitute a recording fake so the adapter's
    /// MTA threading, per-call connect/disconnect lifecycle, and
    /// gle→result mapping are proven offline without loading the real
    /// DLL or touching a live **Runtime**.
    /// </summary>
    internal interface INativeCtApi
    {
        /// <summary>
        /// One-time load preparation (ADR 0016 Lane A): resolve the
        /// Citect Bin directory from the host environment,
        /// <c>SetDllDirectory(Bin)</c>, install the Bin-probing
        /// <c>AssemblyResolve</c> handler, <c>LoadLibrary</c> the full
        /// <c>ctapi.dll</c> path, and resolve the exports. Returns false
        /// (with detail naming the expected path/export and the raw gle)
        /// when the library cannot be loaded; never throws for a load
        /// failure. Must complete before the first connect.
        /// </summary>
        bool EnsureLoaded(out string detail, out uint gle);

        /// <summary>
        /// <c>ctOpen(NULL,NULL,NULL,0)</c> (local connection, normal
        /// mode). Returns the connection handle, or
        /// <see cref="IntPtr.Zero"/> with <paramref name="gle"/> set
        /// (2/233 when no Runtime is running — the disconnected
        /// signature, ~3.2s to fail on this install).
        /// </summary>
        IntPtr CtOpen(out uint gle);

        /// <summary><c>ctClose(handle)</c> (Lane A teardown; no client handle exists on this lane).</summary>
        bool CtClose(IntPtr handle, out uint gle);

        /// <summary>
        /// <c>ctTagRead(handle, tagName, buf, len)</c> returning the
        /// engine's formatted value string <b>verbatim</b>. The
        /// production implementation retries once with a larger buffer
        /// before reporting failure (ADR 0016). On failure
        /// <paramref name="gle"/> carries raw <c>GetLastError</c>
        /// (Citect status = gle − 0x10000000 when applicable; 424 for
        /// an unknown tag).
        /// </summary>
        bool CtTagRead(IntPtr handle, string tagName, out string value, out uint gle);

        /// <summary>
        /// <c>ctTagWrite(handle, tagName, value)</c> (`BOOL __stdcall`,
        /// blocking/synchronous-only per `ctapi.h`): <paramref name="value"/>
        /// is forwarded <b>verbatim</b> as the caller's string (no
        /// numeric/bool coercion anywhere in the stack). On failure
        /// <paramref name="gle"/> carries raw <c>GetLastError</c> (an
        /// unknown tag is assumed to surface as Citect status 424 like
        /// reads — designed for it, live confirmation is hardening #32).
        /// </summary>
        bool CtTagWrite(IntPtr handle, string tagName, string value, out uint gle);

        /// <summary>
        /// <c>ctCicode(handle, expression, 0, 0, buf, 4096, NULL)</c>
        /// (`DWORD __stdcall`, NULL overlapped = synchronous, V2 lane):
        /// <paramref name="expression"/> is a single function-call string
        /// forwarded <b>verbatim</b>. Returns the raw <c>DWORD</c> return
        /// (TRUE ≠ 0 on success — the spike's <c>Version(0)</c> returned
        /// 1); <paramref name="result"/> is the result-buffer string
        /// exactly as returned (4096-char buffer; a longer function
        /// result makes the vendor call report failure even though the
        /// function executed), and <paramref name="gle"/> carries raw
        /// <c>GetLastError</c> captured immediately after the call.
        /// </summary>
        uint CtCicode(IntPtr handle, string expression, out string result, out uint gle);

        /// <summary>
        /// <c>ctFindFirst(handle, tableName, filter, out hObject, flags)</c>
        /// (Issue #73, ADR-0024 Phase-0 Spike Probe 1/3): starts a table
        /// search — <paramref name="tableName"/> is a table name
        /// (<c>"Alarm"</c>) or, for trend queries, the whole 8-arg
        /// <c>TRNQUERY,...</c> command string; <paramref name="filter"/>
        /// is the <c>Property=Criteria;...</c> grammar or null for all
        /// rows (spike: NULL/trend form); <paramref name="flags"/> must
        /// be 0. Returns the search handle (<see cref="IntPtr.Zero"/> =
        /// no search) with the first row in <paramref name="hObject"/>;
        /// <paramref name="gle"/> carries raw <c>GetLastError</c>
        /// (Citect status = gle − 0x10000000: 347 empty result, 413
        /// invalid filter, 274 invalid search).
        /// </summary>
        IntPtr CtFindFirst(IntPtr handle, string tableName, string filter, out IntPtr hObject, uint flags, out uint gle);

        /// <summary>
        /// <c>ctFindNext(hSearch, out hObject)</c>: advances a search
        /// started by <see cref="CtFindFirst"/>. <c>false</c> with
        /// Citect status 347 is end-of-table (normal termination);
        /// <paramref name="gle"/> is meaningful only on failure — a
        /// stale success gle is ignored by callers.
        /// </summary>
        bool CtFindNext(IntPtr hSearch, out IntPtr hObject, out uint gle);

        /// <summary>
        /// <c>ctGetProperty(hObject, propertyName, DBTYPE_STR)</c>
        /// returning the property value as a string. <b>CRITICAL spike
        /// rule:</b> when this returns <c>true</c> the gle is IGNORED
        /// (the spike observed a stale gle=87 on successful reads);
        /// on failure gle carries the raw status (348 = property not
        /// found on this row's table). The production implementation
        /// retries with larger buffers before reporting failure.
        /// </summary>
        bool CtGetProperty(IntPtr hObject, string propertyName, out string value, out uint gle);

        /// <summary><c>ctFindClose(hSearch)</c>: closes a search handle (always called in a finally by the adapter).</summary>
        bool CtFindClose(IntPtr hSearch, out uint gle);
    }
}
