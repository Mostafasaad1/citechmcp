using System.Collections.Generic;

namespace CitechMcp.Core.Seams
{
    /// <summary>
    /// One substitution parameter discovered by probing a <b>Genie</b>:
    /// its exact name plus the default/current value the library
    /// definition carries (when the probing route reports one).
    /// </summary>
    public sealed class GenieParameter
    {
        public string Name { get; set; }

        /// <summary>Default/current value reported by the library definition, or null when none was reported.</summary>
        public string DefaultValue { get; set; }
    }

    /// <summary>
    /// Substitution parameters discovered by probing a <b>Genie</b> on a
    /// disposable scratch page. Agents bind <b>Variable Tags</b> or
    /// <b>Equipment</b> through these exact substitution names.
    /// </summary>
    public sealed class GenieSchema
    {
        public string GenieName { get; set; }

        /// <summary>Parameter names only (kept for callers that bind by name).</summary>
        public IReadOnlyList<string> SubstitutionParameters { get; set; }

        /// <summary>Full parameters (name + default/current value) when the probing route reports values.</summary>
        public IReadOnlyList<GenieParameter> Parameters { get; set; }

        /// <summary>
        /// Library stem the <b>Genie</b> was resolved in (for example the
        /// <c>.ctl</c> file stem), when probing resolved one; otherwise null.
        /// </summary>
        public string LibraryName { get; set; }

        /// <summary>
        /// **Project** the resolved library was found in (the requested
        /// **Project** or one of its **Includes**), when known; otherwise null.
        /// </summary>
        public string SourceProject { get; set; }
    }
}
