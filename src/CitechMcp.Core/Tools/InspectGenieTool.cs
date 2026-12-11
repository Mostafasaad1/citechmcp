using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>inspect_genie</c>: a Genie's exact substitution parameters via
    /// bridge probing behind a memory-only cache.
    /// </summary>
    public static class InspectGenieTool
    {
        public const string ToolName = "inspect_genie";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Inspect a Genie's exact substitution parameters across a Project and its Include chain, via the Graphics Builder bridge library-property probe (read-only; nothing is persisted). "
                + "Arguments: project_name, genie_name (required), optional library_name (restrict probing to that library stem). "
                + "Results are memory-cached per process and validated against the resolved library file stamp and Include-chain fingerprint; cached=true when a validated entry was reused instead of re-probing. "
                + "Likely-standard placement fields (Tag/X/Y/Width/Height/Privilege/Mode etc.) are marked is_likely_standard, never dropped; substitution_parameters lists the remaining names. "
                + "Returns genie_name, library/library_name, source_project, kind, parameters (name, default_value, is_likely_standard), substitution_parameters, parameter_count, cached. "
                + "Builder project-mismatch and modal-dialog errors propagate.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "genie_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "library_name", new Dictionary<string, object> { { "type", "string" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "genie_name" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Graphics.GraphicsLibraryService(context).InspectGenie(arguments);
                });
        }
    }
}
