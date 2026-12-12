using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>bulk_upsert_parameters</c>: atomic fail-all bulk upsert of
    /// Project Parameters in the own Project over param.dbf (ticket #36).
    /// </summary>
    public static class BulkUpsertParametersTool
    {
        public const string ToolName = "bulk_upsert_parameters";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Create or patch Project Parameters in one Project in a single atomic batch (all-or-nothing) over param.dbf. "
                + "Arguments: project_name (required), parameters (required array of domain-shaped objects). "
                + "Fields: section, name, value (stored in DBF DATA), comment. Unknown fields are rejected per row. "
                + "Identity is (section, name), matched case-insensitively with caller casing stored; section and name are required non-empty on every row. "
                + "Patch semantics: omitted value/comment keep existing values, explicit empty/null clears a field, missing fields on create default to blank; a single own live row is the patch target, and a key live only in an Include creates an own row that shadows it. "
                + "Every row is validated before any write: values are width/ANSI (CP1252) validated against the live param.dbf header. Duplicate (section, name) keys in the batch, empty section/name, and keys matching multiple live own rows fail the whole batch as validation_failed with no writes. "
                + "When a (Page, Startup) row (case-insensitive) has a non-empty merged value that matches no live Graphics Page NAME in PAGES.DBF across the Project or its Include chain, a non-blocking startup_page_not_found warning is returned and the write still succeeds. "
                + "param.dbf gets a Snapshot Backup under the operation_id. "
                + "Returns created and updated {section, name} keys, operation_id, and Snapshot Backups. Enforces System Project block, Studio Lockout, Runtime Lockout, per-Project write lock, atomic swap, and stale .ndx removal (param.dbf is not vendor-indexed, so no index rebuild is requested).",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "parameters", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "object" } } }
                                }
                            }
                        }
                    },
                    { "required", new List<object> { "project_name", "parameters" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Parameters.ParameterService(context).BulkUpsertParameters(arguments);
                });
        }
    }
}
