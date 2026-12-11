using System.Collections.Generic;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// Substitution parameters discovered by probing a <b>Genie</b> on a
    /// disposable scratch page. Agents bind <b>Variable Tags</b> or
    /// <b>Equipment</b> through these exact substitution names.
    /// </summary>
    public sealed class GenieSchema
    {
        public string GenieName { get; set; }

        public IReadOnlyList<string> SubstitutionParameters { get; set; }
    }
}
