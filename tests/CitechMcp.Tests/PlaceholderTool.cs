using System;
using System.Collections.Generic;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Placeholder round-trip tool registered ONLY inside tests (never in
    /// the Server). It echoes its input and, through dispatch, exercises
    /// both edge seams so tests can prove the fakes are usable end to end:
    /// host path/process probes, page-object enumeration/mutation,
    /// <b>Genie</b> probing, preview capture, compile/pack, modal detection.
    /// </summary>
    internal static class PlaceholderTool
    {
        public const string ToolName = "foundation_placeholder";

        public static ToolDefinition CreateDefinition()
        {
            return new ToolDefinition(
                ToolName,
                "Placeholder tool registered only in tests to prove the dispatch round-trip.",
                new Dictionary<string, object>
                {
                    { "type", "object" },
                    {
                        "properties", new Dictionary<string, object>
                        {
                            { "message", new Dictionary<string, object> { { "type", "string" } } },
                            { "project_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "page_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "genie_name", new Dictionary<string, object> { { "type", "string" } } },
                            { "throw_exception", new Dictionary<string, object> { { "type", "boolean" } } }
                        }
                    }
                },
                Handle);
        }

        private static ToolResult Handle(ToolContext context, IReadOnlyDictionary<string, object> arguments)
        {
            if (GetBool(arguments, "throw_exception"))
            {
                throw new InvalidOperationException("Placeholder failure requested by test.");
            }

            Dictionary<string, object> data = new Dictionary<string, object>();
            List<string> warnings = new List<string>();

            object message;
            data["echo"] = arguments.TryGetValue("message", out message) ? message : null;
            if (string.Equals(message as string, "warn", StringComparison.Ordinal))
            {
                warnings.Add("placeholder warning");
            }

            if (context.HostEnvironment != null)
            {
                data["citect_home"] = context.HostEnvironment.ResolveCitectHome();
                data["user_root"] = context.HostEnvironment.ResolveUserRoot();
                data["studio_running"] = context.HostEnvironment.IsCitectStudioRunning();
                data["graphics_builder_running"] = context.HostEnvironment.IsGraphicsBuilderRunning();
            }

            string projectName = GetString(arguments, "project_name") ?? "TestProject";
            string pageName = GetString(arguments, "page_name");

            if (context.GraphicsBuilder != null)
            {
                ModalDialogInfo modal = context.GraphicsBuilder.DetectModalDialog();
                if (modal != null && pageName != null)
                {
                    throw new ToolException(
                        ToolErrorCode.BuilderModalDialog,
                        "Graphics Builder is blocked by a modal dialog.",
                        new Dictionary<string, object> { { "dialog_title", modal.Title }, { "dialog_text", modal.Text } });
                }

                if (pageName != null)
                {
                    context.GraphicsBuilder.AttachOrLaunch(projectName);
                    data["active_project_verified"] = context.GraphicsBuilder.VerifyActiveProject(projectName);
                    data["active_page_verified"] = context.GraphicsBuilder.VerifyActivePage(projectName, pageName);

                    IReadOnlyList<GraphicsPageObject> objects = context.GraphicsBuilder.EnumeratePageObjects(projectName, pageName);
                    data["object_count"] = objects.Count;
                    data["first_animation_number"] = objects.Count > 0 ? (object)objects[0].AnimationNumber : null;

                    if (arguments.ContainsKey("mutate"))
                    {
                        GraphicsPageObject mutated = context.GraphicsBuilder.ApplyMutation(
                            projectName,
                            pageName,
                            new GraphicsPageMutation
                            {
                                Operation = "place_genie",
                                Properties = new Dictionary<string, object> { { "genie_name", GetString(arguments, "genie_name") } }
                            });
                        data["mutated_animation_number"] = mutated.AnimationNumber;
                        data["mutated_object_type"] = mutated.ObjectType;
                    }

                    PreviewCapture preview = context.GraphicsBuilder.CapturePreview(projectName, pageName, PreviewModes.Thumbnail);
                    data["preview_byte_count"] = preview == null || preview.ImageBytes == null ? 0 : preview.ImageBytes.Length;
                }

                string genieName = GetString(arguments, "genie_name");
                if (genieName != null)
                {
                    GenieSchema schema = context.GraphicsBuilder.ProbeGenieSchema(projectName, genieName);
                    data["genie_substitutions"] = schema == null ? null : schema.SubstitutionParameters;
                }

                if (GetBool(arguments, "compile"))
                {
                    CompileReport report = context.GraphicsBuilder.ProjectCompile(projectName);
                    data["compile_passed"] = report != null && report.Passed;
                    data["compile_diagnostic_count"] = report == null || report.Diagnostics == null ? 0 : report.Diagnostics.Count;
                }

                if (GetBool(arguments, "pack"))
                {
                    context.GraphicsBuilder.PackProject(projectName);
                    data["packed"] = true;
                }
            }

            return ToolResult.Success(data, warnings);
        }

        private static string GetString(IReadOnlyDictionary<string, object> arguments, string key)
        {
            object value;
            return arguments.TryGetValue(key, out value) ? value as string : null;
        }

        private static bool GetBool(IReadOnlyDictionary<string, object> arguments, string key)
        {
            object value;
            return arguments.TryGetValue(key, out value) && value is bool && (bool)value;
        }
    }
}
