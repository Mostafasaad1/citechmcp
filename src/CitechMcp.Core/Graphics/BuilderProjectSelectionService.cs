using System;
using System.Collections.Generic;
using System.IO;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Projects;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Graphics
{
    /// <summary>
    /// Service behind <c>select_builder_project</c> (Issue #82,
    /// ADR-0025 Probe 3; extends ADR-0009): validates the target
    /// against the registered/newly-resolved Project directory,
    /// computes the expected <c>PROJECT.CIT</c> internal name via
    /// <see cref="ProjectCitReader"/> when readable, then delegates
    /// the actual <c>ProjectSelect</c> + <c>ProjectSelected</c>
    /// readback verification to the Graphics Builder bridge seam.
    /// The bridge owns COM; this service owns the wire shape. A
    /// Builder that silently ignores the switch (Studio-embedded
    /// shape) surfaces as <c>builder_project_mismatch</c> from the
    /// bridge with before/after readback evidence — the
    /// <c>ProjectSelect</c> return value is never trusted here
    /// either. All pre-existing Builder tools keep ADR-0009's
    /// fail-closed guard and never route through this service.
    /// </summary>
    public sealed class BuilderProjectSelectionService
    {
        private readonly ToolContext _context;

        public BuilderProjectSelectionService(ToolContext context)
        {
            _context = context;
        }

        public ToolResult SelectBuilderProject(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = RequireProjectName(arguments);
            string projectDirectory = ResolveRegisteredProjectDirectoryOrThrow(projectName);
            string expectedInternalName = ProjectCitReader.TryReadInternalName(projectDirectory);

            if (_context == null || _context.GraphicsBuilder == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "select_builder_project requires a Graphics Builder bridge, which is not configured.",
                    new Dictionary<string, object> { { "project_name", projectName } });
            }

            BuilderProjectSelectionResult result;
            try
            {
                result = _context.GraphicsBuilder.SelectProject(projectName, expectedInternalName);
            }
            catch (ToolException ex)
            {
                if (ex.Code == ToolErrorCode.BuilderProjectMismatch)
                {
                    throw AugmentMismatch(ex, projectName, expectedInternalName);
                }

                throw;
            }

            if (result == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "Graphics Builder bridge returned no selection result for Project '" + projectName + "'.",
                    new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        { "expected_project", projectName },
                        { "expected_internal_name", expectedInternalName }
                    });
            }

            var data = new Dictionary<string, object>
            {
                { "selected_project", result.SelectedProject ?? projectName },
                { "previous_project", result.PreviousProject },
                { "switched", result.Switched },
                { "project_selected_readback", result.ProjectSelectedReadback },
                { "expected_internal_name", expectedInternalName }
            };
            return ToolResult.Success(data);
        }

        private static ToolException AugmentMismatch(ToolException ex, string projectName, string expectedInternalName)
        {
            var details = new Dictionary<string, object>();
            IDictionary<string, object> original = ex.Details as IDictionary<string, object>;
            if (original != null)
            {
                foreach (KeyValuePair<string, object> pair in original)
                {
                    details[pair.Key] = pair.Value;
                }
            }
            else if (ex.Details != null)
            {
                details["bridge_details"] = ex.Details;
            }

            if (!details.ContainsKey("expected_project"))
            {
                details["expected_project"] = projectName;
            }

            if (!details.ContainsKey("expected_internal_name"))
            {
                details["expected_internal_name"] = expectedInternalName;
            }

            return new ToolException(ex.Code, ex.Message, details);
        }

        private static string RequireProjectName(IReadOnlyDictionary<string, object> arguments)
        {
            string projectName = TopologyToolArguments.RequireString(arguments, "project_name");
            if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                string message = "Argument 'project_name' must be a single Project name without path separators.";
                throw TopologyToolArguments.Validation(
                    message,
                    TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                    {
                        { "project_name", projectName },
                        {
                            "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, "project_name"))
                        }
                    }));
            }

            return projectName;
        }

        private string ResolveRegisteredProjectDirectoryOrThrow(string projectName)
        {
            if (_context == null || _context.HostEnvironment == null)
            {
                throw new ToolException(
                    ToolErrorCode.InternalError,
                    "select_builder_project requires a host environment, which is not configured.");
            }

            string directory = null;
            try
            {
                directory = _context.HostEnvironment.ResolveProjectDirectory(projectName);
            }
            catch (Exception)
            {
                directory = null;
            }

            string userRoot = ResolveUserRootOrNull();
            if ((string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                && !string.IsNullOrWhiteSpace(userRoot))
            {
                string candidate = Path.Combine(userRoot, projectName);
                if (Directory.Exists(candidate))
                {
                    directory = candidate;
                }
            }

            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                throw ProjectNotFound(projectName, "project_directory_not_found");
            }

            if (!IsRegisteredWhenMasterPresent(userRoot, projectName))
            {
                throw ProjectNotFound(projectName, "project_not_registered");
            }

            return directory;
        }

        private static ToolException ProjectNotFound(string projectName, string reason)
        {
            return new ToolException(
                ToolErrorCode.NotFound,
                "Project '" + projectName + "' was not found."
                    + (string.Equals(reason, "project_not_registered", StringComparison.Ordinal)
                        ? " It is not registered in MASTER.DBF."
                        : string.Empty),
                new Dictionary<string, object>
                {
                    { "project_name", projectName },
                    { "reason", reason }
                });
        }

        private string ResolveUserRootOrNull()
        {
            try
            {
                ResolvedPath resolved = _context.HostEnvironment.ResolveUserRootPath();
                if (resolved != null && !string.IsNullOrWhiteSpace(resolved.Path))
                {
                    return resolved.Path;
                }
            }
            catch (Exception)
            {
                // Fall through to the plain resolver below.
            }

            try
            {
                return _context.HostEnvironment.ResolveUserRoot();
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// MASTER.DBF registration check: the host resolver is the
        /// registry seam other Core tools use, but when a readable
        /// <c>MASTER.DBF</c> with a NAME field is present under the
        /// resolved User root the target must have a live row there
        /// (Probe 3: validate registration before any COM call).
        /// An absent or unreadable registry falls back to the
        /// directory-resolution verdict so fake-host test fixtures
        /// without a registry file keep working unchanged.
        /// </summary>
        private static bool IsRegisteredWhenMasterPresent(string userRoot, string projectName)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(userRoot) || !Directory.Exists(userRoot))
                {
                    return true;
                }

                string masterPath = null;
                foreach (string file in Directory.GetFiles(userRoot))
                {
                    if (string.Equals(Path.GetFileName(file), "MASTER.DBF", StringComparison.OrdinalIgnoreCase))
                    {
                        masterPath = file;
                        break;
                    }
                }

                if (masterPath == null)
                {
                    return true;
                }

                DbfTableFile table = DbfTableFile.ReadFromFile(masterPath);
                bool hasNameField = false;
                if (table.Fields != null)
                {
                    foreach (DbfFieldDefinition field in table.Fields)
                    {
                        if (field != null && string.Equals(field.Name, "NAME", StringComparison.OrdinalIgnoreCase))
                        {
                            hasNameField = true;
                            break;
                        }
                    }
                }

                if (!hasNameField)
                {
                    return true;
                }

                if (table.Records == null)
                {
                    return false;
                }

                foreach (DbfRecord record in table.Records)
                {
                    if (record == null || record.IsDeleted || record.Values == null)
                    {
                        continue;
                    }

                    foreach (KeyValuePair<string, object> pair in record.Values)
                    {
                        if (!string.Equals(pair.Key, "NAME", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string rowName = pair.Value != null ? pair.Value.ToString().Trim() : string.Empty;
                        if (string.Equals(rowName, projectName, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }

                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
