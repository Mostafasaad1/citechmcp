using System;
using System.Collections.Generic;
using System.IO;

namespace CitechMcp.Core.Environment
{
    /// <summary>
    /// The optional per-<b>Project</b> <c>hmi-guidelines</c> MCP resource
    /// (<c>citech://projects/{project_name}/hmi-guidelines</c>), sourced
    /// from <c>&lt;project_dir&gt;/hmi-guidelines.md</c>. A <b>Project</b>
    /// whose file is absent is not advertised. Discovery here is a
    /// filesystem scan of the user root subdirectories; full registered
    /// <b>Project</b> listing arrives with the project-lifecycle ticket.
    /// Pure filesystem logic so both the transport resource handlers and
    /// unit tests exercise it for real against temporary directories.
    /// </summary>
    public static class HmiGuidelines
    {
        public const string GuidelinesFileName = "hmi-guidelines.md";
        public const string MimeType = "text/markdown";

        public static string BuildUri(string projectName)
        {
            return "citech://projects/" + projectName + "/hmi-guidelines";
        }

        public static bool TryParseProjectName(string uri, out string projectName)
        {
            projectName = null;
            if (string.IsNullOrWhiteSpace(uri))
            {
                return false;
            }

            const string prefix = "citech://projects/";
            const string suffix = "/hmi-guidelines";
            string trimmed = uri.Trim();
            if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                || !trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string candidate = trimmed.Substring(prefix.Length, trimmed.Length - prefix.Length - suffix.Length);

            // Traversal hardening (ticket #16 audit): decode percent-
            // escapes before validating, so %2e%2e%2f / %5c spellings of
            // separators or ".." cannot smuggle a multi-segment path
            // past the single-segment check; the decoded name is what
            // gets read, so a legitimately escaped name (%20) still
            // resolves. A trailing dot is also rejected: Win32 path
            // normalization strips it, which would let an unadvertised
            // spelling ("ProjA.") read ProjA's file.
            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(candidate);
            }
            catch
            {
                return false;
            }

            if (!CitectHostEnvironment.IsSinglePathSegment(decoded)
                || decoded.EndsWith(".", StringComparison.Ordinal))
            {
                return false;
            }

            projectName = decoded;
            return true;
        }

        /// <summary>Names of user-root subdirectories (sorted) whose <c>hmi-guidelines.md</c> exists.</summary>
        public static IReadOnlyList<string> ListProjectsWithGuidelines(string userRoot)
        {
            List<string> projects = new List<string>();
            if (string.IsNullOrWhiteSpace(userRoot) || !Directory.Exists(userRoot))
            {
                return projects;
            }

            try
            {
                foreach (string directory in Directory.GetDirectories(userRoot))
                {
                    if (File.Exists(Path.Combine(directory, GuidelinesFileName)))
                    {
                        projects.Add(Path.GetFileName(directory));
                    }
                }
            }
            catch
            {
                // Best-effort scan; an unreadable user root advertises nothing.
            }

            projects.Sort(StringComparer.OrdinalIgnoreCase);
            return projects;
        }

        public static bool TryReadGuidelines(string userRoot, string projectName, out string content)
        {
            content = null;
            if (string.IsNullOrWhiteSpace(userRoot)
                || !CitectHostEnvironment.IsSinglePathSegment(projectName)
                || projectName.Trim().EndsWith(".", StringComparison.Ordinal))
            {
                return false;
            }

            string filePath = Path.Combine(userRoot, projectName.Trim(), GuidelinesFileName);
            try
            {
                if (!File.Exists(filePath))
                {
                    return false;
                }

                content = File.ReadAllText(filePath);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
