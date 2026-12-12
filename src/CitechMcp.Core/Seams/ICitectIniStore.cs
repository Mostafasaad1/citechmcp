namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Shared <c>citect.ini</c> seam (ticket #37): the single INI store
    /// consumed by both the Server-side Runtime lifecycle adapter
    /// (<c>runtime_start</c> preflight / <c>[CtEdit]RUN</c> switch) and
    /// Core tools such as <c>configure_computer_setup</c> (ticket #40),
    /// so no INI plumbing is duplicated between Core and Server.
    /// Path resolution honors <c>--user-root</c> /
    /// <c>CITECHMCP_USER_ROOT</c> isolation (see
    /// <see cref="CitectIniPathResolver"/>), and the production
    /// implementation (<see cref="FileCitectIniStore"/>) writes
    /// atomically (temp file + swap in the ini's own directory).
    /// UTF-8 BOM-safe byte/text conversion lives in
    /// <see cref="CitectIniCodec"/>; lifted verbatim from the Server
    /// runtime lane's former internal ini seam (ticket #31) with zero
    /// behavior change.
    /// </summary>
    public interface ICitectIniStore
    {
        /// <summary>Resolved default <c>citect.ini</c> path, or null when none resolves.</summary>
        string ResolveIniPath();

        bool Exists(string path);

        byte[] ReadAllBytes(string path);

        /// <summary>Atomically replaces the target's bytes (temp + swap); throws on failure leaving the target untouched.</summary>
        void WriteAllBytesAtomic(string path, byte[] bytes);
    }
}
