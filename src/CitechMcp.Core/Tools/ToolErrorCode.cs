using System;

namespace CitechMcp.Core.Tools
{
    /// <summary>
    /// Frozen V1 error-code enum from the CitechMCP specification. Wire
    /// strings are snake_case and must never change within V1.
    /// <see cref="RuntimeLockout"/> is the sole additive V2 code (ticket #19);
    /// every V1 member keeps its wire string and relative placement.
    /// </summary>
    public enum ToolErrorCode
    {
        StudioLockout,
        SystemProjectReadonly,
        ValidationFailed,
        FieldOverflow,
        NotFound,
        Duplicate,
        DependentRecordsExist,
        IncludeBroken,
        BuilderModalDialog,
        BuilderProjectMismatch,
        BackupNotFound,
        PreviewFailed,
        InternalError,
        RuntimeLockout
    }

    public static class ToolErrorCodeExtensions
    {
        /// <summary>Frozen snake_case wire string for a <see cref="ToolErrorCode"/>.</summary>
        public static string ToWireString(this ToolErrorCode code)
        {
            switch (code)
            {
                case ToolErrorCode.StudioLockout: return "studio_lockout";
                case ToolErrorCode.SystemProjectReadonly: return "system_project_readonly";
                case ToolErrorCode.ValidationFailed: return "validation_failed";
                case ToolErrorCode.FieldOverflow: return "field_overflow";
                case ToolErrorCode.NotFound: return "not_found";
                case ToolErrorCode.Duplicate: return "duplicate";
                case ToolErrorCode.DependentRecordsExist: return "dependent_records_exist";
                case ToolErrorCode.IncludeBroken: return "include_broken";
                case ToolErrorCode.BuilderModalDialog: return "builder_modal_dialog";
                case ToolErrorCode.BuilderProjectMismatch: return "builder_project_mismatch";
                case ToolErrorCode.BackupNotFound: return "backup_not_found";
                case ToolErrorCode.PreviewFailed: return "preview_failed";
                case ToolErrorCode.InternalError: return "internal_error";
                case ToolErrorCode.RuntimeLockout: return "runtime_lockout";
                default: throw new ArgumentOutOfRangeException(nameof(code), code, "Unknown tool error code.");
            }
        }
    }
}
