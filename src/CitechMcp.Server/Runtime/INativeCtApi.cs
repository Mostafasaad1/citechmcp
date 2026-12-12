using System;

namespace CitechMcp.Server.Runtime
{
    /// <summary>
    /// Internal seam over the native 32-bit <c>ctapi.dll</c> surface the
    /// production adapter uses: one-time load preparation plus the
    /// three calls of the read lane (ticket #29) — <c>ctOpen</c> /
    /// <c>ctClose</c> (Lane A, the spike-proven connected lane, ADR
    /// 0016) and <c>ctTagRead</c> — and the two gated-write calls
    /// (ticket #30) <c>ctTagWrite</c> / <c>ctCicode</c> (both
    /// spike-proven live in ADR 0016 Lane D). Handles stay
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
    }
}
