using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Topology
{
    /// <summary>Which <see cref="SystemProjectClassifier"/> rule (if any) classified a Project name.</summary>
    public enum SystemProjectClassification
    {
        /// <summary>Not a System Project.</summary>
        UserProject,

        /// <summary>The name is in the frozen shipped System Project set.</summary>
        ShippedName,

        /// <summary>The name ends with <c>_Include</c> (fail-closed suffix rule).</summary>
        IncludeSuffix
    }

    /// <summary>
    /// Name-based <b>System Project</b> classifier. The shipped set is frozen
    /// (System, Include, CSV_Include, Library_Controls, Library_Equipment,
    /// SxW_Style_Include, Tab_Style_Include, SA_Include, SA_Library,
    /// SA_Controls) matched case-insensitively, plus any name ending in
    /// <c>_Include</c> (also case-insensitive). This is the write-block half of
    /// the classifier; System Projects remain readable.
    /// </summary>
    public static class SystemProjectClassifier
    {
        private static readonly HashSet<string> ShippedSystemProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System",
            "Include",
            "CSV_Include",
            "Library_Controls",
            "Library_Equipment",
            "SxW_Style_Include",
            "Tab_Style_Include",
            "SA_Include",
            "SA_Library",
            "SA_Controls"
        };

        public static bool IsSystemProject(string projectName)
        {
            return Classify(projectName) != SystemProjectClassification.UserProject;
        }

        /// <summary>
        /// Classifies a Project name and reports which classifier rule hit, so
        /// <c>list_projects</c> can surface over-classification (for example a
        /// user Project whose name merely ends in <c>_Include</c>). The frozen
        /// shipped set is checked first: shipped names that also end in
        /// <c>_Include</c> report <see cref="SystemProjectClassification.ShippedName"/>.
        /// </summary>
        public static SystemProjectClassification Classify(string projectName)
        {
            if (string.IsNullOrWhiteSpace(projectName))
            {
                return SystemProjectClassification.UserProject;
            }

            string name = projectName.Trim();
            if (ShippedSystemProjects.Contains(name))
            {
                return SystemProjectClassification.ShippedName;
            }

            return name.EndsWith("_Include", StringComparison.OrdinalIgnoreCase)
                ? SystemProjectClassification.IncludeSuffix
                : SystemProjectClassification.UserProject;
        }
    }
}
