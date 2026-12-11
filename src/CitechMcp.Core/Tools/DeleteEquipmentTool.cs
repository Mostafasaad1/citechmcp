using System.Collections.Generic;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// <c>delete_equipment</c>: logical (dBASE deleted-flag) deletes of
    /// Equipment in the own Project, all-or-nothing per batch, blocking
    /// on dependent child Equipment / linked Variable Tags unless forced.
    /// </summary>
    public static class DeleteEquipmentTool
    {
        public const string ToolName = "delete_equipment";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Logically delete Equipment from one Project in a single atomic batch (all-or-nothing). "
                + "Arguments: project_name (required), names (required array of Equipment names, matched case-insensitively against live rows in the own Project only; names existing only in an Include are not_found), force (default false). "
                + "Every name must be live in the own Project or the whole batch fails listing the missing names; duplicate names in the input fail validation. "
                + "Dependents are live child Equipment (dotted descendants in the own Project) and live Variable Tags in the own Project whose EQUIP exactly equals a deleted Equipment name. "
                + "Without force, any dependent blocks the delete with dependent_records_exist listing both categories. "
                + "With force=true, descendants (deepest first) and linked Variable Tags are logically deleted in ONE batch sharing one operation_id (equip.dbf and variable.dbf Snapshot Backups, atomic swaps, and stale .ndx removal), returning the full manifest by category (deleted, deleted_equipment, deleted_variable_tags). "
                + "Enforces System Project block, Studio Lockout, and per-Project write lock.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            {
                                "names", new Dictionary<string, object>
                                {
                                    { "type", "array" },
                                    { "items", new Dictionary<string, object> { { "type", "string" } } }
                                }
                            },
                            { "force", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    },
                    { "required", new List<object> { "project_name", "names" } },
                    { "additionalProperties", false }
                },
                delegate (ToolContext context, IReadOnlyDictionary<string, object> arguments)
                {
                    return new Equipment.EquipmentService(context).DeleteEquipment(arguments);
                });
        }
    }
}
