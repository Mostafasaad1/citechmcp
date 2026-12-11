using System;
using System.Collections.Generic;

namespace CitechMcp.Core.Topology
{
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
            if (string.IsNullOrWhiteSpace(projectName))
            {
                return false;
            }

            string name = projectName.Trim();
            if (ShippedSystemProjects.Contains(name))
            {
                return true;
            }

            return name.EndsWith("_Include", StringComparison.OrdinalIgnoreCase);
        }
    }
}
