using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using CitechMcp.Core.Dbf;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Tools;

namespace CitechMcp.Core.Runtime
{
    /// <summary>
    /// Stateless single-call declarative **FAT Suite** runner behind
    /// <c>runtime_run_fat</c> (Issue #74, ADR-0024). All CtAPI contact
    /// flows through the existing <see cref="RuntimeService"/> over the
    /// <see cref="Seams.ICtApiRuntimeBridge"/> seam — this service adds
    /// no native CtAPI calls of its own.
    ///
    /// Contract:
    /// <list type="bullet">
    /// <item>100% of <c>steps</c> (and <c>save_report</c>) are validated
    /// before step 0 executes; any schema problem fails
    /// <c>validation_failed</c> with zero Runtime contact.</item>
    /// <item><b>Pre-flight Runtime Write Gate:</b> if any step is mutating
    /// (<c>write_tag</c>/<c>alarm_action</c>/<c>call_cicode</c>) and
    /// writes are disabled, the suite fails closed before step 0 with
    /// <c>validation_failed</c>/<c>reason=runtime_writes_disabled</c>.
    /// Pure read-only suites run without the gate.</item>
    /// <item>An assertion/step failure returns a structured ok result
    /// with <c>data.passed == false</c> and the full step-by-step report;
    /// malformed input, gate refusal, an in-Project <c>output_dir</c>,
    /// and Runtime-not-running/transport whole-call failures surface as
    /// <see cref="ToolException"/> errors instead.</item>
    /// <item><c>auto_restore</c> (default true) snapshots each distinct
    /// tag before its first write (a failed snapshot read fails that
    /// write step before any write, so a tag is never modified without
    /// a restorable original) and restores modified tags in reverse
    /// first-write order inside <c>finally</c> — per-tag restore failures
    /// are recorded and never stop the remaining restores.</item>
    /// <item>Polling assertions track virtual elapsed time as the sum of
    /// requested poll sleeps, so the injectable sleep delegate makes
    /// tests instantaneous and deterministic.</item>
    /// </list>
    /// </summary>
    public sealed class FatSuiteService
    {
        public const int MaxSteps = 100;
        public const int MaxDurationMs = 30000;
        public const int MaxPollTimeoutMs = 30000;
        public const int MinPollIntervalMs = 50;
        public const int MaxPollIntervalMs = 5000;

        private const int DefaultPollIntervalMs = 250;

        private readonly ToolContext _context;
        private readonly Action<int> _sleep;

        public FatSuiteService(ToolContext context)
            : this(context, delegate(int ms)
            {
                if (ms > 0)
                {
                    Thread.Sleep(ms);
                }
            })
        {
        }

        public FatSuiteService(ToolContext context, Action<int> sleep)
        {
            _context = context;
            _sleep = sleep ?? delegate(int ms)
            {
                if (ms > 0)
                {
                    Thread.Sleep(ms);
                }
            };
        }

        public ToolResult RunFat(IReadOnlyDictionary<string, object> arguments)
        {
            ParsedSuite parsed = ParseAndValidate(arguments);
            var runtime = new RuntimeService(_context);

            var snapshots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var modifiedOrder = new List<string>();
            var modifiedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var restoredTags = new List<object>();
            var stepResults = new List<object>();

            DateTime suiteStartUtc = DateTime.UtcNow;
            var suiteWatch = Stopwatch.StartNew();
            ToolException fatal = null;
            bool stopping = false;

            try
            {
                for (int i = 0; i < parsed.Steps.Count; i++)
                {
                    Dictionary<string, object> step = parsed.Steps[i];
                    string kind = RequiredKind(step);
                    string name = OptionalTrimmedString(step, "name");

                    if (stopping)
                    {
                        stepResults.Add(StepEntry(i, kind, name, "skipped", 0, new Dictionary<string, object>(), null));
                        continue;
                    }

                    var stepWatch = Stopwatch.StartNew();
                    StepOutcome outcome = ExecuteStep(runtime, step, parsed, snapshots, modifiedOrder, modifiedSet);
                    stepWatch.Stop();

                    string status;
                    if (outcome.Fatal != null)
                    {
                        status = "failed";
                    }
                    else
                    {
                        status = outcome.Passed ? "passed" : "failed";
                    }

                    stepResults.Add(StepEntry(
                        i, kind, name, status, stepWatch.ElapsedMilliseconds,
                        outcome.Details ?? new Dictionary<string, object>(),
                        outcome.Passed ? null : outcome.Error));

                    if (outcome.Fatal != null)
                    {
                        fatal = outcome.Fatal;
                        stopping = true;
                    }
                    else if (!outcome.Passed && parsed.StopOnFailure)
                    {
                        stopping = true;
                    }
                }
            }
            finally
            {
                if (parsed.AutoRestore)
                {
                    for (int r = modifiedOrder.Count - 1; r >= 0; r--)
                    {
                        string tag = modifiedOrder[r];
                        string original = snapshots.ContainsKey(tag) ? snapshots[tag] : null;
                        bool restoredOk;
                        string restoreError = null;
                        try
                        {
                            runtime.RuntimeWriteTag(new Dictionary<string, object>
                            {
                                { "tag_name", tag },
                                { "value", original ?? string.Empty }
                            });
                            restoredOk = true;
                        }
                        catch (Exception ex)
                        {
                            restoredOk = false;
                            restoreError = ex.Message;
                        }

                        restoredTags.Add(new Dictionary<string, object>
                        {
                            { "tag", tag },
                            { "original_value", original },
                            { "restored_ok", restoredOk },
                            { "error", restoreError }
                        });
                    }
                }
            }

            suiteWatch.Stop();

            if (fatal != null)
            {
                throw fatal;
            }

            int passedSteps = 0;
            int failedSteps = 0;
            int skippedSteps = 0;
            foreach (object entry in stepResults)
            {
                var dict = entry as Dictionary<string, object>;
                string status = dict != null ? dict["status"] as string : null;
                if (status == "passed") passedSteps++;
                else if (status == "failed") failedSteps++;
                else if (status == "skipped") skippedSteps++;
            }

            var payload = new Dictionary<string, object>
            {
                { "suite_name", parsed.SuiteName },
                { "project_name", parsed.ProjectName },
                { "timestamp_utc", FormatUtc(suiteStartUtc) },
                { "passed", failedSteps == 0 },
                { "total_steps", parsed.Steps.Count },
                { "passed_steps", passedSteps },
                { "failed_steps", failedSteps },
                { "skipped_steps", skippedSteps },
                { "duration_ms", suiteWatch.ElapsedMilliseconds },
                { "auto_restore", parsed.AutoRestore },
                { "stop_on_failure", parsed.StopOnFailure },
                { "steps", stepResults },
                { "restored_tags", restoredTags }
            };

            if (parsed.HasSaveReport)
            {
                payload["saved_reports"] = SaveReports(parsed, suiteStartUtc, payload);
            }

            return ToolResult.Success(payload);
        }

        // ------------------------------------------------------------------
        // Parsing / upfront validation
        // ------------------------------------------------------------------

        private sealed class ParsedSuite
        {
            public string SuiteName;
            public string ProjectName;
            public bool AutoRestore;
            public bool StopOnFailure;
            public List<Dictionary<string, object>> Steps;
            public bool HasSaveReport;
            public string SaveFormat;
            public string SaveOutputDir;
        }

        private sealed class StepOutcome
        {
            public bool Passed;
            public Dictionary<string, object> Details;
            public string Error;
            public ToolException Fatal;

            public static StepOutcome Pass(Dictionary<string, object> details)
            {
                return new StepOutcome { Passed = true, Details = details ?? new Dictionary<string, object>() };
            }

            public static StepOutcome Fail(Dictionary<string, object> details, string error)
            {
                return new StepOutcome
                {
                    Passed = false,
                    Details = details ?? new Dictionary<string, object>(),
                    Error = string.IsNullOrEmpty(error) ? "step failed" : error
                };
            }

            public static StepOutcome FatalOutcome(ToolException fatal, Dictionary<string, object> details, string error)
            {
                return new StepOutcome
                {
                    Passed = false,
                    Details = details ?? new Dictionary<string, object>(),
                    Error = string.IsNullOrEmpty(error) ? fatal.Message : error,
                    Fatal = fatal
                };
            }
        }

        private ParsedSuite ParseAndValidate(IReadOnlyDictionary<string, object> arguments)
        {
            if (arguments == null)
            {
                throw FatValidation("Argument 'suite_name' is required and must be a non-empty string.", "suite_name");
            }

            string suiteName = OptionalTrimmedString(arguments, "suite_name");
            if (string.IsNullOrWhiteSpace(suiteName))
            {
                throw FatValidation("Argument 'suite_name' is required and must be a non-empty string.", "suite_name");
            }

            string projectName = OptionalTrimmedString(arguments, "project_name");
            if (string.IsNullOrWhiteSpace(projectName))
            {
                projectName = null;
            }
            else if (!CitectHostEnvironment.IsSinglePathSegment(projectName))
            {
                throw FatValidation(
                    "Argument 'project_name' must be a single Project name without path separators.",
                    "project_name");
            }

            bool autoRestore = TopologyToolArguments.GetBool(arguments, "auto_restore", true);
            bool stopOnFailure = TopologyToolArguments.GetBool(arguments, "stop_on_failure", true);

            object stepsValue;
            if (!arguments.TryGetValue("steps", out stepsValue) || stepsValue == null || stepsValue is string)
            {
                throw FatValidation("Argument 'steps' is required and must be a non-empty array of step objects.", "steps");
            }

            var stepsEnumerable = stepsValue as IEnumerable;
            if (stepsEnumerable == null)
            {
                throw FatValidation("Argument 'steps' is required and must be a non-empty array of step objects.", "steps");
            }

            var steps = new List<Dictionary<string, object>>();
            int index = 0;
            foreach (object entry in stepsEnumerable)
            {
                Dictionary<string, object> step = TopologyToolArguments.AsDictionary(entry);
                if (step == null)
                {
                    throw FatValidation("Argument 'steps[" + index + "]' must be an object.", "steps");
                }

                steps.Add(step);
                index++;
            }

            if (steps.Count == 0)
            {
                throw FatValidation("Argument 'steps' is required and must be a non-empty array of step objects.", "steps");
            }

            if (steps.Count > MaxSteps)
            {
                throw FatValidation(
                    "Argument 'steps' must contain at most " + MaxSteps + " steps (got " + steps.Count + ").",
                    "steps");
            }

            for (int i = 0; i < steps.Count; i++)
            {
                ValidateStep(steps[i], i);
            }

            // save_report validated before step 0 too (format + destination).
            bool hasSaveReport;
            string saveFormat;
            string saveOutputDir;
            ParseSaveReport(arguments, projectName, out hasSaveReport, out saveFormat, out saveOutputDir);

            // Pre-flight Runtime Write Gate: mutating suites fail closed
            // before step 0 (ADR 0024 / ADR 0012).
            bool hasMutating = false;
            foreach (Dictionary<string, object> step in steps)
            {
                string kind = RequiredKind(step);
                if (kind == "write_tag" || kind == "alarm_action" || kind == "call_cicode")
                {
                    hasMutating = true;
                    break;
                }
            }

            if (hasMutating && (_context == null || !_context.RuntimeWritesAllowed))
            {
                var details = new Dictionary<string, object>
                {
                    { "reason", RuntimeService.ReasonRuntimeWritesDisabled },
                    { "flag", RuntimeService.AllowRuntimeWritesFlag },
                    { "suite_name", suiteName },
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(
                            "runtime_run_fat contains mutating steps but runtime writes are disabled; "
                            + "restart the server with " + RuntimeService.AllowRuntimeWritesFlag + ".",
                            "steps"))
                    }
                };
                throw new ToolException(
                    ToolErrorCode.ValidationFailed,
                    "Runtime writes are disabled: 'runtime_run_fat' suite '" + suiteName + "' contains mutating steps "
                    + "and was refused before step 0 executed. Restart the server with "
                    + RuntimeService.AllowRuntimeWritesFlag + " to enable gated runtime writes.",
                    details);
            }

            return new ParsedSuite
            {
                SuiteName = suiteName,
                ProjectName = projectName,
                AutoRestore = autoRestore,
                StopOnFailure = stopOnFailure,
                Steps = steps,
                HasSaveReport = hasSaveReport,
                SaveFormat = saveFormat,
                SaveOutputDir = saveOutputDir
            };
        }

        private void ParseSaveReport(
            IReadOnlyDictionary<string, object> arguments, string projectName,
            out bool hasSaveReport, out string saveFormat, out string saveOutputDir)
        {
            hasSaveReport = false;
            saveFormat = null;
            saveOutputDir = null;

            object raw;
            if (!arguments.TryGetValue("save_report", out raw) || raw == null)
            {
                return;
            }

            Dictionary<string, object> report = TopologyToolArguments.AsDictionary(raw);
            if (report == null)
            {
                throw FatValidation("Argument 'save_report' must be an object.", "save_report");
            }

            string format = OptionalTrimmedString(report, "format");
            if (string.IsNullOrWhiteSpace(format))
            {
                throw FatValidation("Argument 'save_report.format' is required (json, markdown, or both).", "save_report.format");
            }

            string normalized = format.Trim().ToLowerInvariant();
            if (normalized != "json" && normalized != "markdown" && normalized != "both")
            {
                throw FatValidation(
                    "Argument 'save_report.format' must be one of json, markdown, both (got '" + format + "').",
                    "save_report.format");
            }

            string outputDir = OptionalTrimmedString(report, "output_dir");
            string canonicalDir;
            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                canonicalDir = CanonicalizePath(outputDir, "save_report.output_dir");
            }
            else
            {
                if (outputDir != null)
                {
                    // Present but blank/non-string-shaped input.
                    object ignored;
                    if (report.TryGetValue("output_dir", out ignored) && ignored != null)
                    {
                        throw FatValidation("Argument 'save_report.output_dir' must be a non-empty string path.", "save_report.output_dir");
                    }
                }

                string group = SanitizeSegment(string.IsNullOrWhiteSpace(projectName) ? "default" : projectName);
                canonicalDir = CanonicalizePath(Path.Combine(ResolveBackupsRoot(), "fat-reports", group), "save_report.output_dir");
            }

            ValidateReportDirOutsideProjects(canonicalDir, projectName);

            hasSaveReport = true;
            saveFormat = normalized;
            saveOutputDir = canonicalDir;
        }

        private void ValidateReportDirOutsideProjects(string canonicalOutputDir, string projectName)
        {
            foreach (string forbidden in CollectForbiddenProjectDirs(projectName))
            {
                if (IsSameOrUnder(canonicalOutputDir, forbidden))
                {
                    throw FatValidation(
                        "Argument 'save_report.output_dir' must be outside every registered Project directory; "
                        + "'" + canonicalOutputDir + "' is inside Project directory '" + forbidden + "'.",
                        "save_report.output_dir");
                }
            }
        }

        private List<string> CollectForbiddenProjectDirs(string projectName)
        {
            var roots = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string userRoot = null;
            try
            {
                if (_context != null && _context.HostEnvironment != null)
                {
                    userRoot = _context.HostEnvironment.ResolveUserRoot();
                }
            }
            catch (Exception)
            {
                userRoot = null;
            }

            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                userRoot = CanonicalizePath(userRoot, "user_root");
                if (!string.IsNullOrWhiteSpace(projectName))
                {
                    AddForbidden(roots, seen, Path.Combine(userRoot, projectName));
                }

                try
                {
                    if (Directory.Exists(userRoot))
                    {
                        foreach (string subdir in Directory.GetDirectories(userRoot))
                        {
                            AddForbidden(roots, seen, subdir);
                        }

                        // Also scan MASTER.DBF for registered projects stored
                        // at custom paths outside UserRoot.
                        string masterPath = Directory.GetFiles(userRoot)
                            .FirstOrDefault(f => string.Equals(Path.GetFileName(f), "MASTER.DBF", StringComparison.OrdinalIgnoreCase));
                        if (masterPath != null)
                        {
                            DbfTableFile master = DbfTableFile.ReadFromFile(masterPath);
                            DbfFieldDefinition pathField = master.FindField("PATH");
                            if (pathField != null)
                            {
                                foreach (DbfRecord rec in master.Records)
                                {
                                    if (rec.IsDeleted) continue;
                                    object rawPath;
                                    if (rec.Values != null && rec.Values.TryGetValue(pathField.Name, out rawPath) && rawPath != null)
                                    {
                                        string registeredPath = Convert.ToString(rawPath, CultureInfo.InvariantCulture).Trim();
                                        if (registeredPath.Length > 0)
                                        {
                                            try
                                            {
                                                AddForbidden(roots, seen, registeredPath);
                                            }
                                            catch (Exception)
                                            {
                                                // Ignore malformed legacy MASTER.DBF paths.
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // Best-effort enumeration; the explicit roots above still apply.
                }
            }

            if (!string.IsNullOrWhiteSpace(projectName) && _context != null && _context.HostEnvironment != null)
            {
                try
                {
                    string resolved = _context.HostEnvironment.ResolveProjectDirectory(projectName);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        AddForbidden(roots, seen, resolved);
                    }
                }
                catch (Exception)
                {
                    // Best-effort; UserRoot-based roots above still apply.
                }
            }

            return roots;
        }

        private static void AddForbidden(List<string> roots, HashSet<string> seen, string path)
        {
            string canonical = CanonicalizePath(path, "project_directory");
            if (seen.Add(canonical))
            {
                roots.Add(canonical);
            }
        }

        private string ResolveBackupsRoot()
        {
            if (_context != null && !string.IsNullOrWhiteSpace(_context.BackupsDirectoryOverride))
            {
                return _context.BackupsDirectoryOverride;
            }

            return Path.Combine(
                global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData),
                "CitechMcp", "backups");
        }

        private static void ValidateStep(Dictionary<string, object> step, int index)
        {
            string where = "steps[" + index + "]";
            string kind = RequiredKind(step, where);

            switch (kind)
            {
                case "write_tag":
                {
                    ReadWriteTag(step, where);
                    object value;
                    if (!step.TryGetValue("value", out value) || value == null || !IsScalar(value))
                    {
                        throw FatValidation(
                            "Argument '" + where + ".value' is required and must be a string, number, or boolean written verbatim.",
                            where + ".value");
                    }

                    break;
                }

                case "wait":
                {
                    RequiredIntRange(step, "duration_ms", 0, MaxDurationMs, where + ".duration_ms");
                    break;
                }

                case "assert_tags":
                {
                    List<Dictionary<string, object>> assertions = RequireStepArray(step, "assertions", where);
                    if (assertions.Count == 0)
                    {
                        throw FatValidation("Argument '" + where + ".assertions' must be a non-empty array.", where + ".assertions");
                    }

                    if (assertions.Count > MaxSteps)
                    {
                        throw FatValidation(
                            "Argument '" + where + ".assertions' must contain at most " + MaxSteps + " assertions.",
                            where + ".assertions");
                    }

                    for (int a = 0; a < assertions.Count; a++)
                    {
                        ValidateAssertion(assertions[a], where + ".assertions[" + a + "]");
                    }

                    OptionalPolling(step, where);
                    break;
                }

                case "assert_alarms":
                {
                    Dictionary<string, object> filter;
                    if (TryGetPresent(step, "filter", out object filterRaw))
                    {
                        filter = TopologyToolArguments.AsDictionary(filterRaw);
                        if (filter == null)
                        {
                            throw FatValidation("Argument '" + where + ".filter' must be an object.", where + ".filter");
                        }

                        ValidateAlarmFilter(filter, where + ".filter");
                    }

                    int expectations = 0;
                    object ignored;
                    if (TryGetPresent(step, "min_count", out ignored)) { OptionalIntAtLeast(step, "min_count", 0, where + ".min_count"); expectations++; }
                    if (TryGetPresent(step, "max_count", out ignored)) { OptionalIntAtLeast(step, "max_count", 0, where + ".max_count"); expectations++; }
                    if (TryGetPresent(step, "contains_tag", out ignored)) { RequireNonEmptyString(step, "contains_tag", where + ".contains_tag"); expectations++; }
                    if (TryGetPresent(step, "contains_name", out ignored)) { RequireNonEmptyString(step, "contains_name", where + ".contains_name"); expectations++; }
                    if (TryGetPresent(step, "expected_state", out ignored)) { RequireNonEmptyString(step, "expected_state", where + ".expected_state"); expectations++; }
                    if (expectations == 0)
                    {
                        throw FatValidation(
                            "Argument '" + where + "' (assert_alarms) requires at least one expectation: min_count, max_count, contains_tag, contains_name, or expected_state.",
                            where);
                    }

                    OptionalPolling(step, where);
                    break;
                }

                case "alarm_action":
                {
                    ValidateAlarmActionStep(step, where);
                    break;
                }

                case "assert_trends":
                {
                    RequireNonEmptyString(step, "trend_name", where + ".trend_name");
                    if (TryGetPresent(step, "cluster", out object ignoredCluster)) { OptionalTrimmedString(step, "cluster"); }
                    if (TryGetPresent(step, "start_time", out object ignoredStart)) { OptionalTrimmedString(step, "start_time"); }
                    if (TryGetPresent(step, "end_time", out object ignoredEnd)) { OptionalTrimmedString(step, "end_time"); }
                    if (TryGetPresent(step, "duration_seconds", out object ignoredDur)) { OptionalIntRange(step, "duration_seconds", 1, 86400, 60, where + ".duration_seconds"); }
                    if (TryGetPresent(step, "sample_period_seconds", out object ignoredPeriod)) { OptionalIntRange(step, "sample_period_seconds", 1, 3600, 2, where + ".sample_period_seconds"); }
                    if (TryGetPresent(step, "max_samples", out object ignoredMax)) { OptionalIntAtLeast(step, "max_samples", 1, where + ".max_samples"); }

                    int expectations = 0;
                    if (TryGetPresent(step, "min_valid_samples", out object ignoredMinValid)) { OptionalIntAtLeast(step, "min_valid_samples", 0, where + ".min_valid_samples"); expectations++; }
                    if (TryGetPresent(step, "min_value", out object ignoredMinVal)) { OptionalDouble(step, "min_value", where + ".min_value"); expectations++; }
                    if (TryGetPresent(step, "max_value", out object ignoredMaxVal)) { OptionalDouble(step, "max_value", where + ".max_value"); expectations++; }
                    if (TryGetPresent(step, "must_change", out object ignoredMust)) { TopologyToolArguments.GetBool(step, "must_change", false); expectations++; }
                    if (expectations == 0)
                    {
                        throw FatValidation(
                            "Argument '" + where + "' (assert_trends) requires at least one expectation: min_valid_samples, min_value, max_value, or must_change.",
                            where);
                    }

                    OptionalPolling(step, where);
                    break;
                }

                case "call_cicode":
                {
                    object expression;
                    if (!step.TryGetValue("expression", out expression) || expression == null
                        || !(expression is string) || string.IsNullOrWhiteSpace((string)expression))
                    {
                        throw FatValidation(
                            "Argument '" + where + ".expression' is required and must be a non-empty string.",
                            where + ".expression");
                    }

                    object expected;
                    if (step.TryGetValue("expected_result", out expected) && expected != null && !IsScalar(expected))
                    {
                        throw FatValidation(
                            "Argument '" + where + ".expected_result' must be a string, number, or boolean.",
                            where + ".expected_result");
                    }

                    break;
                }

                default:
                {
                    throw FatValidation(
                        "Argument '" + where + ".kind' must be one of write_tag, wait, assert_tags, assert_alarms, alarm_action, assert_trends, call_cicode (got '" + kind + "').",
                        where + ".kind");
                }
            }

            // Optional display name must be a string when present.
            object nameRaw;
            if (step.TryGetValue("name", out nameRaw) && nameRaw != null && !(nameRaw is string))
            {
                throw FatValidation("Argument '" + where + ".name' must be a string.", where + ".name");
            }
        }

        private static void ValidateAssertion(Dictionary<string, object> assertion, string where)
        {
            RequireNonEmptyString(assertion, "tag", where + ".tag");

            int matchers = 0;
            object raw;
            if (TryGetPresent(assertion, "equals", out raw))
            {
                if (!IsScalar(raw)) throw FatValidation("Argument '" + where + ".equals' must be a string, number, or boolean.", where + ".equals");
                matchers++;
            }

            if (TryGetPresent(assertion, "not_equals", out raw))
            {
                if (!IsScalar(raw)) throw FatValidation("Argument '" + where + ".not_equals' must be a string, number, or boolean.", where + ".not_equals");
                matchers++;
            }

            if (TryGetPresent(assertion, "min", out raw)) { OptionalDouble(assertion, "min", where + ".min"); matchers++; }
            if (TryGetPresent(assertion, "max", out raw)) { OptionalDouble(assertion, "max", where + ".max"); matchers++; }

            bool hasApprox = TryGetPresent(assertion, "approx", out raw);
            if (hasApprox)
            {
                OptionalDouble(assertion, "approx", where + ".approx");
                matchers++;
            }

            if (TryGetPresent(assertion, "tolerance", out raw))
            {
                double tolerance = OptionalDouble(assertion, "tolerance", where + ".tolerance").Value;
                if (tolerance < 0)
                {
                    throw FatValidation("Argument '" + where + ".tolerance' must not be negative.", where + ".tolerance");
                }

                if (!hasApprox)
                {
                    throw FatValidation("Argument '" + where + ".tolerance' requires an 'approx' matcher.", where + ".tolerance");
                }
            }

            if (matchers == 0)
            {
                throw FatValidation(
                    "Argument '" + where + "' requires at least one matcher: equals, not_equals, min, max, or approx.",
                    where);
            }
        }

        private static void ValidateAlarmFilter(Dictionary<string, object> filter, string where)
        {
            if (TryGetPresent(filter, "cluster", out object ignoredCluster)) { OptionalTrimmedString(filter, "cluster"); }
            if (TryGetPresent(filter, "tag", out object ignoredTag)) { OptionalTrimmedString(filter, "tag"); }
            if (TryGetPresent(filter, "name_pattern", out object ignoredName)) { OptionalTrimmedString(filter, "name_pattern"); }

            if (TryGetPresent(filter, "category", out object ignoredCategory))
            {
                OptionalIntAtLeast(filter, "category", 0, where + ".category");
            }

            if (TryGetPresent(filter, "limit", out object ignoredLimit))
            {
                OptionalIntAtLeast(filter, "limit", 0, where + ".limit");
            }

            if (TryGetPresent(filter, "state", out object ignoredState))
            {
                string state = OptionalTrimmedString(filter, "state");
                if (!string.IsNullOrWhiteSpace(state))
                {
                    string normalized = state.Trim().ToLowerInvariant();
                    if (normalized != "all" && normalized != "active" && normalized != "off"
                        && normalized != "on" && normalized != "disabled" && normalized != "unacknowledged")
                    {
                        throw FatValidation(
                            "Argument '" + where + ".state' must be one of all, active, off, on, disabled, unacknowledged.",
                            where + ".state");
                    }
                }
            }
        }

        private static void ValidateAlarmActionStep(Dictionary<string, object> step, string where)
        {
            string action = RequireNonEmptyString(step, "action", where + ".action").ToLowerInvariant();
            if (action != "ack" && action != "disable" && action != "enable" && action != "ack_category" && action != "ack_all")
            {
                throw FatValidation(
                    "Argument '" + where + ".action' must be one of ack, disable, enable, ack_category, ack_all.",
                    where + ".action");
            }

            foreach (string field in new[] { "tag", "alarm_name", "cluster", "comment" })
            {
                if (TryGetPresent(step, field, out object ignored))
                {
                    OptionalTrimmedString(step, field);
                }
            }

            if (TryGetPresent(step, "category", out object ignoredCategory))
            {
                OptionalIntAtLeast(step, "category", 0, where + ".category");
            }

            bool all = false;
            if (TryGetPresent(step, "all", out object ignoredAll))
            {
                all = TopologyToolArguments.GetBool(step, "all", false);
            }

            if (TryGetPresent(step, "end_time_epoch", out object ignoredEnd))
            {
                long endTime = OptionalLong(step, "end_time_epoch", 0, where + ".end_time_epoch");
                if (endTime < 0)
                {
                    throw FatValidation("Argument '" + where + ".end_time_epoch' must not be negative.", where + ".end_time_epoch");
                }
            }

            if (action == "ack_category" && !TryGetPresent(step, "category", out object ignoredCat2))
            {
                throw FatValidation("Argument '" + where + ".category' is required for action 'ack_category'.", where + ".category");
            }

            if (action == "ack_all" && !all)
            {
                throw FatValidation("Argument '" + where + ".all' must be true to confirm action 'ack_all'.", where + ".all");
            }

            if (action == "ack" || action == "disable" || action == "enable")
            {
                string tag = OptionalTrimmedString(step, "tag");
                string alarmName = OptionalTrimmedString(step, "alarm_name");
                if (string.IsNullOrWhiteSpace(tag) && string.IsNullOrWhiteSpace(alarmName))
                {
                    throw FatValidation(
                        "Argument '" + where + ".tag' (or 'alarm_name') is required for action '" + action + "'.",
                        where + ".tag");
                }
            }
        }

        private static void OptionalPolling(Dictionary<string, object> step, string where)
        {
            OptionalIntRange(step, "timeout_ms", 0, MaxPollTimeoutMs, 0, where + ".timeout_ms");
            OptionalIntRange(step, "poll_interval_ms", MinPollIntervalMs, MaxPollIntervalMs, DefaultPollIntervalMs, where + ".poll_interval_ms");
        }

        // ------------------------------------------------------------------
        // Step execution
        // ------------------------------------------------------------------

        private StepOutcome ExecuteStep(
            RuntimeService runtime,
            Dictionary<string, object> step,
            ParsedSuite parsed,
            Dictionary<string, string> snapshots,
            List<string> modifiedOrder,
            HashSet<string> modifiedSet)
        {
            string kind = RequiredKind(step);
            switch (kind)
            {
                case "write_tag":
                    return ExecuteWriteTag(runtime, step, parsed, snapshots, modifiedOrder, modifiedSet);
                case "wait":
                    return ExecuteWait(step);
                case "assert_tags":
                    return ExecuteAssertTags(runtime, step);
                case "assert_alarms":
                    return ExecuteAssertAlarms(runtime, step);
                case "alarm_action":
                    return ExecuteAlarmAction(runtime, step);
                case "assert_trends":
                    return ExecuteAssertTrends(runtime, step);
                case "call_cicode":
                    return ExecuteCallCicode(runtime, step);
                default:
                    return StepOutcome.Fail(new Dictionary<string, object>(), "unknown step kind '" + kind + "'");
            }
        }

        private StepOutcome ExecuteWriteTag(
            RuntimeService runtime,
            Dictionary<string, object> step,
            ParsedSuite parsed,
            Dictionary<string, string> snapshots,
            List<string> modifiedOrder,
            HashSet<string> modifiedSet)
        {
            string tag = ReadWriteTag(step);
            string value = StringifyScalar(step["value"]);
            var details = new Dictionary<string, object>
            {
                { "tag", tag },
                { "value", value }
            };

            if (parsed.AutoRestore && !snapshots.ContainsKey(tag))
            {
                string snapshotError = null;
                try
                {
                    ToolResult read = runtime.RuntimeReadTags(new Dictionary<string, object>
                    {
                        { "tag_names", new List<string> { tag } }
                    });
                    string original;
                    string readError;
                    if (TryGetSnapshotValue(read.Data, tag, out original, out readError))
                    {
                        snapshots[tag] = original ?? string.Empty;
                    }
                    else
                    {
                        snapshotError = readError;
                    }
                }
                catch (ToolException ex)
                {
                    if (IsFatal(ex))
                    {
                        details["original_value"] = null;
                        details["snapshot_error"] = "snapshot read failed for tag '" + tag + "': " + ex.Message;
                        details["snapshot_taken"] = false;
                        return StepOutcome.FatalOutcome(ex, details, ex.Message);
                    }

                    snapshotError = ex.Message;
                }
                catch (Exception ex)
                {
                    snapshotError = ex.Message;
                }

                if (snapshotError != null)
                {
                    string message = "snapshot read failed for tag '" + tag + "': " + snapshotError;
                    details["original_value"] = null;
                    details["snapshot_error"] = message;
                    details["snapshot_taken"] = false;
                    return StepOutcome.Fail(details, message);
                }
            }

            try
            {
                runtime.RuntimeWriteTag(new Dictionary<string, object>
                {
                    { "tag_name", tag },
                    { "value", value }
                });
            }
            catch (ToolException ex)
            {
                details["original_value"] = snapshots.ContainsKey(tag) ? (object)snapshots[tag] : null;
                details["snapshot_taken"] = snapshots.ContainsKey(tag);
                if (IsFatal(ex))
                {
                    return StepOutcome.FatalOutcome(ex, details, ex.Message);
                }

                return StepOutcome.Fail(details, ex.Message);
            }
            catch (Exception ex)
            {
                details["original_value"] = snapshots.ContainsKey(tag) ? (object)snapshots[tag] : null;
                details["snapshot_taken"] = snapshots.ContainsKey(tag);
                return StepOutcome.Fail(details, ex.Message);
            }

            if (parsed.AutoRestore && snapshots.ContainsKey(tag) && modifiedSet.Add(tag))
            {
                modifiedOrder.Add(tag);
            }

            details["value_written"] = value;
            details["original_value"] = snapshots.ContainsKey(tag) ? (object)snapshots[tag] : null;
            details["snapshot_value"] = snapshots.ContainsKey(tag) ? (object)snapshots[tag] : null;
            details["snapshot_taken"] = snapshots.ContainsKey(tag);
            return StepOutcome.Pass(details);
        }

        private StepOutcome ExecuteWait(Dictionary<string, object> step)
        {
            int durationMs = RequiredIntRange(step, "duration_ms", 0, MaxDurationMs, "duration_ms");
            var details = new Dictionary<string, object> { { "duration_ms", durationMs } };
            try
            {
                _sleep(durationMs);
            }
            catch (Exception ex)
            {
                return StepOutcome.Fail(details, ex.Message);
            }

            return StepOutcome.Pass(details);
        }

        private StepOutcome ExecuteAssertTags(RuntimeService runtime, Dictionary<string, object> step)
        {
            List<Dictionary<string, object>> assertions = RequireStepArray(step, "assertions", "assert_tags");
            int timeoutMs = OptionalIntRange(step, "timeout_ms", 0, MaxPollTimeoutMs, 0, "timeout_ms");
            int pollIntervalMs = OptionalIntRange(step, "poll_interval_ms", MinPollIntervalMs, MaxPollIntervalMs, DefaultPollIntervalMs, "poll_interval_ms");

            var uniqueTags = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Dictionary<string, object> assertion in assertions)
            {
                string tag = RequireNonEmptyString(assertion, "tag", "assertions.tag");
                if (seen.Add(tag))
                {
                    uniqueTags.Add(tag);
                }
            }

            int attempts = 0;
            long elapsedVirtualMs = 0;
            List<Dictionary<string, object>> evaluations = new List<Dictionary<string, object>>();

            while (true)
            {
                attempts++;
                ToolResult read = null;
                try
                {
                    read = runtime.RuntimeReadTags(new Dictionary<string, object>
                    {
                        { "tag_names", uniqueTags }
                    });
                }
                catch (ToolException ex)
                {
                    if (IsFatal(ex))
                    {
                        var fatalDetails = new Dictionary<string, object>
                        {
                            { "attempts", attempts },
                            { "assertions", FailedEvaluations(assertions, ex.Message) }
                        };
                        return StepOutcome.FatalOutcome(ex, fatalDetails, ex.Message);
                    }

                    evaluations = FailedEvaluations(assertions, ex.Message);
                    if (TrySleepPoll(pollIntervalMs, timeoutMs, ref elapsedVirtualMs))
                    {
                        continue;
                    }

                    break;
                }
                catch (Exception ex)
                {
                    evaluations = FailedEvaluations(assertions, ex.Message);
                    if (TrySleepPoll(pollIntervalMs, timeoutMs, ref elapsedVirtualMs))
                    {
                        continue;
                    }

                    break;
                }

                evaluations = EvaluateAssertions(assertions, read.Data);
                bool allOk = true;
                foreach (Dictionary<string, object> evaluation in evaluations)
                {
                    if (!(bool)evaluation["ok"])
                    {
                        allOk = false;
                        break;
                    }
                }

                if (allOk)
                {
                    return StepOutcome.Pass(new Dictionary<string, object>
                    {
                        { "attempts", attempts },
                        { "assertions", evaluations }
                    });
                }

                if (!TrySleepPoll(pollIntervalMs, timeoutMs, ref elapsedVirtualMs))
                {
                    break;
                }
            }

            var failDetails = new Dictionary<string, object>
            {
                { "attempts", attempts },
                { "assertions", evaluations },
                { "timeout_ms", timeoutMs }
            };
            return StepOutcome.Fail(failDetails, SummarizeFailures(evaluations));
        }

        private StepOutcome ExecuteAssertAlarms(RuntimeService runtime, Dictionary<string, object> step)
        {
            int timeoutMs = OptionalIntRange(step, "timeout_ms", 0, MaxPollTimeoutMs, 0, "timeout_ms");
            int pollIntervalMs = OptionalIntRange(step, "poll_interval_ms", MinPollIntervalMs, MaxPollIntervalMs, DefaultPollIntervalMs, "poll_interval_ms");

            var filterArgs = new Dictionary<string, object>();
            object filterRaw;
            if (TryGetPresent(step, "filter", out filterRaw))
            {
                Dictionary<string, object> filter = TopologyToolArguments.AsDictionary(filterRaw);
                if (filter != null)
                {
                    foreach (string key in new[] { "cluster", "category", "state", "tag", "name_pattern", "limit" })
                    {
                        object value;
                        if (filter.TryGetValue(key, out value) && value != null)
                        {
                            filterArgs[key] = value;
                        }
                    }
                }
            }

            int attempts = 0;
            long elapsedVirtualMs = 0;
            Dictionary<string, object> lastData = null;
            string lastError = null;
            List<Dictionary<string, object>> evaluations = new List<Dictionary<string, object>>();

            while (true)
            {
                attempts++;
                ToolResult result = null;
                try
                {
                    result = runtime.RuntimeListAlarms(filterArgs);
                }
                catch (ToolException ex)
                {
                    if (IsFatal(ex))
                    {
                        var fatalDetails = new Dictionary<string, object>
                        {
                            { "attempts", attempts },
                            { "error", ex.Message }
                        };
                        return StepOutcome.FatalOutcome(ex, fatalDetails, ex.Message);
                    }

                    lastError = ex.Message;
                    lastData = null;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    lastData = null;
                }

                if (result != null)
                {
                    lastData = TopologyToolArguments.AsDictionary(result.Data);
                    lastError = null;
                    evaluations = EvaluateAlarmExpectations(step, lastData, out bool allOkEarly);
                    if (allOkEarly)
                    {
                        return StepOutcome.Pass(AlarmDetails(attempts, lastData, evaluations));
                    }
                }

                if (!TrySleepPoll(pollIntervalMs, timeoutMs, ref elapsedVirtualMs))
                {
                    break;
                }
            }

            Dictionary<string, object> details = lastData != null
                ? AlarmDetails(attempts, lastData, evaluations)
                : new Dictionary<string, object> { { "attempts", attempts }, { "error", lastError } };
            string error = lastError != null
                ? "assert_alarms failed: " + lastError
                : "assert_alarms failed: " + SummarizeExpectations(evaluations);
            return StepOutcome.Fail(details, error);
        }

        private StepOutcome ExecuteAlarmAction(RuntimeService runtime, Dictionary<string, object> step)
        {
            var args = new Dictionary<string, object>();
            foreach (string key in new[] { "tag", "alarm_name", "cluster", "category", "all", "comment", "end_time_epoch" })
            {
                object value;
                if (step.TryGetValue(key, out value) && value != null)
                {
                    args[key] = value;
                }
            }

            args["action"] = RequireNonEmptyString(step, "action", "action").ToLowerInvariant();

            Dictionary<string, object> details;
            try
            {
                ToolResult result = runtime.RuntimeAlarmAction(args);
                details = TopologyToolArguments.AsDictionary(result.Data) ?? new Dictionary<string, object>();
            }
            catch (ToolException ex)
            {
                details = new Dictionary<string, object> { { "action", args["action"] } };
                if (IsFatal(ex))
                {
                    return StepOutcome.FatalOutcome(ex, details, ex.Message);
                }

                return StepOutcome.Fail(details, ex.Message);
            }
            catch (Exception ex)
            {
                return StepOutcome.Fail(new Dictionary<string, object>(), ex.Message);
            }

            object success;
            if (details.TryGetValue("success", out success) && success is bool && !(bool)success)
            {
                return StepOutcome.Fail(details, "alarm action reported failure (success=false)");
            }

            return StepOutcome.Pass(details);
        }

        private StepOutcome ExecuteAssertTrends(RuntimeService runtime, Dictionary<string, object> step)
        {
            int timeoutMs = OptionalIntRange(step, "timeout_ms", 0, MaxPollTimeoutMs, 0, "timeout_ms");
            int pollIntervalMs = OptionalIntRange(step, "poll_interval_ms", MinPollIntervalMs, MaxPollIntervalMs, DefaultPollIntervalMs, "poll_interval_ms");

            var args = new Dictionary<string, object>();
            foreach (string key in new[] { "trend_name", "cluster", "start_time", "end_time", "duration_seconds", "sample_period_seconds", "max_samples" })
            {
                object value;
                if (step.TryGetValue(key, out value) && value != null)
                {
                    args[key] = value;
                }
            }

            int attempts = 0;
            long elapsedVirtualMs = 0;
            Dictionary<string, object> lastStats = null;
            string lastError = null;
            List<Dictionary<string, object>> evaluations = new List<Dictionary<string, object>>();

            while (true)
            {
                attempts++;
                ToolResult result = null;
                try
                {
                    result = runtime.RuntimeQueryTrends(args);
                }
                catch (ToolException ex)
                {
                    if (IsFatal(ex))
                    {
                        var fatalDetails = new Dictionary<string, object>
                        {
                            { "attempts", attempts },
                            { "error", ex.Message }
                        };
                        return StepOutcome.FatalOutcome(ex, fatalDetails, ex.Message);
                    }

                    lastError = ex.Message;
                    lastStats = null;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                    lastStats = null;
                }

                if (result != null)
                {
                    Dictionary<string, object> data = TopologyToolArguments.AsDictionary(result.Data);
                    object statsRaw;
                    lastStats = data != null && data.TryGetValue("statistics", out statsRaw)
                        ? TopologyToolArguments.AsDictionary(statsRaw)
                        : null;
                    lastError = null;
                    evaluations = EvaluateTrendExpectations(step, lastStats, out bool allOkEarly);
                    if (allOkEarly)
                    {
                        return StepOutcome.Pass(new Dictionary<string, object>
                        {
                            { "attempts", attempts },
                            { "trend_name", args.ContainsKey("trend_name") ? args["trend_name"] : null },
                            { "statistics", lastStats },
                            { "expectations", evaluations }
                        });
                    }
                }

                if (!TrySleepPoll(pollIntervalMs, timeoutMs, ref elapsedVirtualMs))
                {
                    break;
                }
            }

            var details = new Dictionary<string, object>
            {
                { "attempts", attempts },
                { "trend_name", args.ContainsKey("trend_name") ? args["trend_name"] : null },
                { "statistics", lastStats },
                { "expectations", evaluations },
                { "error", lastError }
            };
            string error = lastError != null
                ? "assert_trends failed: " + lastError
                : "assert_trends failed: " + SummarizeExpectations(evaluations);
            return StepOutcome.Fail(details, error);
        }

        private StepOutcome ExecuteCallCicode(RuntimeService runtime, Dictionary<string, object> step)
        {
            string expression = (string)step["expression"];
            var details = new Dictionary<string, object> { { "expression", expression } };

            Dictionary<string, object> data;
            try
            {
                ToolResult result = runtime.RuntimeCallCicode(new Dictionary<string, object>
                {
                    { "expression", expression }
                });
                data = TopologyToolArguments.AsDictionary(result.Data) ?? new Dictionary<string, object>();
            }
            catch (ToolException ex)
            {
                if (IsFatal(ex))
                {
                    return StepOutcome.FatalOutcome(ex, details, ex.Message);
                }

                return StepOutcome.Fail(details, ex.Message);
            }
            catch (Exception ex)
            {
                return StepOutcome.Fail(details, ex.Message);
            }

            foreach (KeyValuePair<string, object> pair in data)
            {
                details[pair.Key] = pair.Value;
            }

            object successRaw;
            bool success = !(data.TryGetValue("success", out successRaw) && successRaw is bool && !(bool)successRaw);
            if (!success)
            {
                return StepOutcome.Fail(details, "ctCicode returned success=false");
            }

            object expectedRaw;
            if (step.TryGetValue("expected_result", out expectedRaw) && expectedRaw != null)
            {
                string expected = StringifyScalar(expectedRaw);
                string actual = data.ContainsKey("result") && data["result"] != null
                    ? Convert.ToString(data["result"], CultureInfo.InvariantCulture).Trim()
                    : string.Empty;
                details["expected_result"] = expected;
                details["actual_result"] = actual;
                if (!ValuesEqual(actual, expected))
                {
                    return StepOutcome.Fail(details,
                        "expected_result mismatch: expected '" + expected + "' but was '" + actual + "'");
                }
            }

            return StepOutcome.Pass(details);
        }

        // ------------------------------------------------------------------
        // Polling helpers
        // ------------------------------------------------------------------

        /// <summary>
        /// Advances virtual elapsed time by one poll interval when another
        /// poll fits inside the timeout. Returns false when the timeout
        /// budget is exhausted (caller then reports the last evaluation).
        /// </summary>
        private bool TrySleepPoll(int pollIntervalMs, int timeoutMs, ref long elapsedVirtualMs)
        {
            if (elapsedVirtualMs >= timeoutMs)
            {
                return false;
            }

            _sleep(pollIntervalMs);
            elapsedVirtualMs += pollIntervalMs;
            return true;
        }

        private static List<Dictionary<string, object>> FailedEvaluations(
            List<Dictionary<string, object>> assertions, string error)
        {
            var evaluations = new List<Dictionary<string, object>>();
            foreach (Dictionary<string, object> assertion in assertions)
            {
                evaluations.Add(new Dictionary<string, object>
                {
                    { "tag", OptionalTrimmedString(assertion, "tag") },
                    { "ok", false },
                    { "actual_value", null },
                    { "error", error }
                });
            }

            return evaluations;
        }

        private static List<Dictionary<string, object>> EvaluateAssertions(
            List<Dictionary<string, object>> assertions, object readData)
        {
            Dictionary<string, Dictionary<string, object>> byTag = ParseReadTagsData(readData);
            var evaluations = new List<Dictionary<string, object>>();

            foreach (Dictionary<string, object> assertion in assertions)
            {
                string tag = RequireNonEmptyString(assertion, "tag", "assertions.tag");
                Dictionary<string, object> entry;
                string actual = null;
                string failure = null;

                if (!byTag.TryGetValue(tag, out entry) || entry == null)
                {
                    failure = "tag '" + tag + "' was not returned by runtime_read_tags";
                }
                else
                {
                    object okRaw;
                    bool ok = entry.TryGetValue("ok", out okRaw) && okRaw is bool && (bool)okRaw;
                    if (!ok)
                    {
                        failure = "tag '" + tag + "' read failed: " + PerTagErrorText(entry);
                    }
                    else
                    {
                        object valueRaw;
                        actual = entry.TryGetValue("value", out valueRaw) && valueRaw != null
                            ? Convert.ToString(valueRaw, CultureInfo.InvariantCulture)
                            : null;
                        failure = EvaluateAssertion(assertion, actual, tag);
                    }
                }

                evaluations.Add(new Dictionary<string, object>
                {
                    { "tag", tag },
                    { "ok", failure == null },
                    { "actual_value", actual },
                    { "error", failure }
                });
            }

            return evaluations;
        }

        private static string EvaluateAssertion(Dictionary<string, object> assertion, string actual, string tag)
        {
            object raw;

            if (TryGetPresent(assertion, "equals", out raw))
            {
                string expected = StringifyScalar(raw);
                if (!ValuesEqual(actual, expected))
                {
                    return "tag '" + tag + "' expected equals '" + expected + "' but was '" + (actual ?? "(null)") + "'";
                }
            }

            if (TryGetPresent(assertion, "not_equals", out raw))
            {
                string expected = StringifyScalar(raw);
                if (ValuesEqual(actual, expected))
                {
                    return "tag '" + tag + "' expected not_equals '" + expected + "' but was '" + (actual ?? "(null)") + "'";
                }
            }

            double actualNumber;
            bool parsed = TryParseDouble(actual, out actualNumber);

            if (TryGetPresent(assertion, "min", out raw))
            {
                double min = OptionalDouble(assertion, "min", "min").Value;
                if (!parsed)
                {
                    return "tag '" + tag + "' value '" + (actual ?? "(null)") + "' is not numeric (min check)";
                }

                if (actualNumber < min)
                {
                    return "tag '" + tag + "' value " + FormatNumber(actualNumber) + " is below min " + FormatNumber(min);
                }
            }

            if (TryGetPresent(assertion, "max", out raw))
            {
                double max = OptionalDouble(assertion, "max", "max").Value;
                if (!parsed)
                {
                    return "tag '" + tag + "' value '" + (actual ?? "(null)") + "' is not numeric (max check)";
                }

                if (actualNumber > max)
                {
                    return "tag '" + tag + "' value " + FormatNumber(actualNumber) + " is above max " + FormatNumber(max);
                }
            }

            if (TryGetPresent(assertion, "approx", out raw))
            {
                double approx = OptionalDouble(assertion, "approx", "approx").Value;
                double tolerance = 0;
                object toleranceRaw;
                if (TryGetPresent(assertion, "tolerance", out toleranceRaw))
                {
                    tolerance = OptionalDouble(assertion, "tolerance", "tolerance").Value;
                }

                if (!parsed)
                {
                    return "tag '" + tag + "' value '" + (actual ?? "(null)") + "' is not numeric (approx check)";
                }

                if (Math.Abs(actualNumber - approx) > tolerance)
                {
                    return "tag '" + tag + "' value " + FormatNumber(actualNumber) + " is not within tolerance "
                        + FormatNumber(tolerance) + " of approx " + FormatNumber(approx);
                }
            }

            return null;
        }

        private static Dictionary<string, object> AlarmDetails(
            int attempts, Dictionary<string, object> data, List<Dictionary<string, object>> evaluations)
        {
            var alarms = new List<object>();
            var alarmTags = new List<object>();
            object counts = null;
            int total = 0;
            if (data != null)
            {
                object alarmsRaw;
                if (data.TryGetValue("alarms", out alarmsRaw) && alarmsRaw is IEnumerable)
                {
                    foreach (object entry in (IEnumerable)alarmsRaw)
                    {
                        alarms.Add(entry);
                        Dictionary<string, object> alarm = TopologyToolArguments.AsDictionary(entry);
                        object tagRaw;
                        if (alarm != null && alarm.TryGetValue("tag", out tagRaw) && tagRaw != null)
                        {
                            alarmTags.Add(Convert.ToString(tagRaw, CultureInfo.InvariantCulture));
                        }
                    }
                }

                object countsRaw;
                if (data.TryGetValue("counts", out countsRaw))
                {
                    counts = countsRaw;
                    Dictionary<string, object> countsDict = TopologyToolArguments.AsDictionary(countsRaw);
                    object totalRaw;
                    if (countsDict != null && countsDict.TryGetValue("total", out totalRaw))
                    {
                        int parsed;
                        if (TopologyToolArguments.TryToInt(totalRaw, out parsed))
                        {
                            total = parsed;
                        }
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "attempts", attempts },
                { "total_count", total },
                { "counts", counts },
                { "alarm_tags", alarmTags },
                { "alarms", alarms },
                { "expectations", evaluations }
            };
        }

        private static List<Dictionary<string, object>> EvaluateAlarmExpectations(
            Dictionary<string, object> step, Dictionary<string, object> data, out bool allOk)
        {
            var evaluations = new List<Dictionary<string, object>>();
            allOk = true;

            var alarms = new List<Dictionary<string, object>>();
            int total = 0;
            if (data != null)
            {
                object alarmsRaw;
                if (data.TryGetValue("alarms", out alarmsRaw) && alarmsRaw is IEnumerable)
                {
                    foreach (object entry in (IEnumerable)alarmsRaw)
                    {
                        Dictionary<string, object> alarm = TopologyToolArguments.AsDictionary(entry);
                        if (alarm != null)
                        {
                            alarms.Add(alarm);
                        }
                    }
                }

                object countsRaw;
                if (data.TryGetValue("counts", out countsRaw))
                {
                    Dictionary<string, object> countsDict = TopologyToolArguments.AsDictionary(countsRaw);
                    object totalRaw;
                    if (countsDict != null && countsDict.TryGetValue("total", out totalRaw))
                    {
                        int parsed;
                        if (TopologyToolArguments.TryToInt(totalRaw, out parsed))
                        {
                            total = parsed;
                        }
                    }
                }
            }

            object raw;
            if (TryGetPresent(step, "min_count", out raw))
            {
                int expected = OptionalIntAtLeast(step, "min_count", 0, "min_count");
                AddExpectation(evaluations, "min_count", total >= expected, expected, total, ref allOk);
            }

            if (TryGetPresent(step, "max_count", out raw))
            {
                int expected = OptionalIntAtLeast(step, "max_count", 0, "max_count");
                AddExpectation(evaluations, "max_count", total <= expected, expected, total, ref allOk);
            }

            string containsTag = null;
            if (TryGetPresent(step, "contains_tag", out raw))
            {
                containsTag = RequireNonEmptyString(step, "contains_tag", "contains_tag");
                bool found = alarms.Any(a => string.Equals(StringField(a, "tag"), containsTag, StringComparison.OrdinalIgnoreCase));
                AddExpectation(evaluations, "contains_tag", found, containsTag, found ? containsTag : null, ref allOk);
            }

            if (TryGetPresent(step, "contains_name", out raw))
            {
                string needle = RequireNonEmptyString(step, "contains_name", "contains_name");
                string matchedName = null;
                foreach (Dictionary<string, object> alarm in alarms)
                {
                    string name = StringField(alarm, "name");
                    if (name != null && name.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        matchedName = name;
                        break;
                    }
                }

                AddExpectation(evaluations, "contains_name", matchedName != null, needle, matchedName, ref allOk);
            }

            if (TryGetPresent(step, "expected_state", out raw))
            {
                string expectedState = RequireNonEmptyString(step, "expected_state", "expected_state");
                string actualState = null;
                if (containsTag != null)
                {
                    Dictionary<string, object> target = alarms.FirstOrDefault(
                        a => string.Equals(StringField(a, "tag"), containsTag, StringComparison.OrdinalIgnoreCase));
                    actualState = target != null ? StringField(target, "state") : null;
                }
                else
                {
                    foreach (Dictionary<string, object> alarm in alarms)
                    {
                        string state = StringField(alarm, "state");
                        if (string.Equals(state, expectedState, StringComparison.OrdinalIgnoreCase))
                        {
                            actualState = state;
                            break;
                        }
                    }
                }

                bool ok = actualState != null && string.Equals(actualState.Trim(), expectedState.Trim(), StringComparison.OrdinalIgnoreCase);
                AddExpectation(evaluations, "expected_state", ok, expectedState, actualState, ref allOk);
            }

            return evaluations;
        }

        private static List<Dictionary<string, object>> EvaluateTrendExpectations(
            Dictionary<string, object> step, Dictionary<string, object> stats, out bool allOk)
        {
            var evaluations = new List<Dictionary<string, object>>();
            allOk = true;

            int validCount = 0;
            double? min = null;
            double? max = null;
            bool changed = false;
            if (stats != null)
            {
                object raw;
                int parsedInt;
                if (stats.TryGetValue("valid_count", out raw) && TopologyToolArguments.TryToInt(raw, out parsedInt))
                {
                    validCount = parsedInt;
                }

                double parsedDouble;
                if (stats.TryGetValue("min", out raw) && raw != null && TryToDouble(raw, out parsedDouble)) min = parsedDouble;
                if (stats.TryGetValue("max", out raw) && raw != null && TryToDouble(raw, out parsedDouble)) max = parsedDouble;
                object changedRaw;
                if (stats.TryGetValue("changed", out changedRaw) && changedRaw is bool) changed = (bool)changedRaw;
            }

            object ignored;
            if (TryGetPresent(step, "min_valid_samples", out ignored))
            {
                int expected = OptionalIntAtLeast(step, "min_valid_samples", 0, "min_valid_samples");
                AddExpectation(evaluations, "min_valid_samples", validCount >= expected, expected, validCount, ref allOk);
            }

            if (TryGetPresent(step, "min_value", out ignored))
            {
                double expected = OptionalDouble(step, "min_value", "min_value").Value;
                bool ok = min.HasValue && min.Value >= expected;
                AddExpectation(evaluations, "min_value", ok, expected, min.HasValue ? (object)min.Value : null, ref allOk);
            }

            if (TryGetPresent(step, "max_value", out ignored))
            {
                double expected = OptionalDouble(step, "max_value", "max_value").Value;
                bool ok = max.HasValue && max.Value <= expected;
                AddExpectation(evaluations, "max_value", ok, expected, max.HasValue ? (object)max.Value : null, ref allOk);
            }

            if (TryGetPresent(step, "must_change", out ignored))
            {
                bool expected = TopologyToolArguments.GetBool(step, "must_change", false);
                AddExpectation(evaluations, "must_change", changed == expected, expected, changed, ref allOk);
            }

            return evaluations;
        }

        private static void AddExpectation(
            List<Dictionary<string, object>> evaluations, string name, bool ok, object expected, object actual, ref bool allOk)
        {
            if (!ok)
            {
                allOk = false;
            }

            evaluations.Add(new Dictionary<string, object>
            {
                { "expectation", name },
                { "ok", ok },
                { "expected", expected },
                { "actual", actual }
            });
        }

        private static Dictionary<string, Dictionary<string, object>> ParseReadTagsData(object data)
        {
            var byTag = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, object> dataDict = TopologyToolArguments.AsDictionary(data);
            if (dataDict == null)
            {
                return byTag;
            }

            object tagsRaw;
            if (!dataDict.TryGetValue("tags", out tagsRaw) || !(tagsRaw is IEnumerable))
            {
                return byTag;
            }

            foreach (object entry in (IEnumerable)tagsRaw)
            {
                Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(entry);
                if (dict == null)
                {
                    continue;
                }

                object nameRaw;
                if (dict.TryGetValue("name", out nameRaw) && nameRaw != null)
                {
                    byTag[Convert.ToString(nameRaw, CultureInfo.InvariantCulture)] = dict;
                }
            }

            return byTag;
        }

        private static bool TryGetSnapshotValue(object data, string tag, out string original, out string error)
        {
            Dictionary<string, Dictionary<string, object>> byTag = ParseReadTagsData(data);
            Dictionary<string, object> entry;
            if (!byTag.TryGetValue(tag, out entry) || entry == null)
            {
                original = null;
                error = "tag '" + tag + "' was not returned by the snapshot read";
                return false;
            }

            object okRaw;
            bool ok = entry.TryGetValue("ok", out okRaw) && okRaw is bool && (bool)okRaw;
            if (!ok)
            {
                original = null;
                error = PerTagErrorText(entry);
                return false;
            }

            object valueRaw;
            original = entry.TryGetValue("value", out valueRaw) && valueRaw != null
                ? Convert.ToString(valueRaw, CultureInfo.InvariantCulture)
                : string.Empty;
            error = null;
            return true;
        }

        private static string PerTagErrorText(Dictionary<string, object> entry)
        {
            object errorRaw;
            if (entry != null && entry.TryGetValue("error", out errorRaw) && errorRaw != null)
            {
                Dictionary<string, object> errorDict = TopologyToolArguments.AsDictionary(errorRaw);
                if (errorDict != null)
                {
                    object messageRaw;
                    if (errorDict.TryGetValue("message", out messageRaw) && messageRaw != null)
                    {
                        return Convert.ToString(messageRaw, CultureInfo.InvariantCulture);
                    }

                    return "tag read failed";
                }

                return Convert.ToString(errorRaw, CultureInfo.InvariantCulture);
            }

            return "tag read failed";
        }

        private static string SummarizeFailures(List<Dictionary<string, object>> evaluations)
        {
            var parts = new List<string>();
            foreach (Dictionary<string, object> evaluation in evaluations)
            {
                object errorRaw;
                if (evaluation.TryGetValue("error", out errorRaw) && errorRaw != null)
                {
                    parts.Add(Convert.ToString(errorRaw, CultureInfo.InvariantCulture));
                }
            }

            return parts.Count == 0 ? "assertions failed" : string.Join("; ", parts.ToArray());
        }

        private static string SummarizeExpectations(List<Dictionary<string, object>> evaluations)
        {
            var parts = new List<string>();
            foreach (Dictionary<string, object> evaluation in evaluations)
            {
                object okRaw;
                bool ok = evaluation.TryGetValue("ok", out okRaw) && okRaw is bool && (bool)okRaw;
                if (!ok)
                {
                    object nameRaw;
                    object expectedRaw;
                    object actualRaw;
                    string name = evaluation.TryGetValue("expectation", out nameRaw) && nameRaw != null
                        ? Convert.ToString(nameRaw, CultureInfo.InvariantCulture) : "?";
                    string expected = evaluation.TryGetValue("expected", out expectedRaw) && expectedRaw != null
                        ? Convert.ToString(expectedRaw, CultureInfo.InvariantCulture) : "(null)";
                    string actual = evaluation.TryGetValue("actual", out actualRaw) && actualRaw != null
                        ? Convert.ToString(actualRaw, CultureInfo.InvariantCulture) : "(null)";
                    parts.Add(name + " expected '" + expected + "' but was '" + actual + "'");
                }
            }

            return parts.Count == 0 ? "expectations failed" : string.Join("; ", parts.ToArray());
        }

        private static bool IsFatal(ToolException ex)
        {
            if (ex == null)
            {
                return false;
            }

            Dictionary<string, object> details = TopologyToolArguments.AsDictionary(ex.Details);
            object reasonRaw;
            if (details != null && details.TryGetValue("reason", out reasonRaw))
            {
                string reason = reasonRaw as string;
                if (reason == RuntimeService.ReasonRuntimeNotRunning
                    || reason == RuntimeService.ReasonCtapiTransportFailed
                    || reason == "ctapi_connect_failed")
                {
                    return true;
                }
            }

            return ex.Code == ToolErrorCode.InternalError
                && ex.Message != null
                && ex.Message.IndexOf("require a CtAPI", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        // ------------------------------------------------------------------
        // Report saving
        // ------------------------------------------------------------------

        private Dictionary<string, object> SaveReports(ParsedSuite parsed, DateTime suiteStartUtc, Dictionary<string, object> payload)
        {
            string dir = parsed.SaveOutputDir;
            Directory.CreateDirectory(dir);

            string stamp = suiteStartUtc.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            string baseName = stamp + "_" + SanitizeSegment(parsed.SuiteName);
            var saved = new Dictionary<string, object>();

            if (parsed.SaveFormat == "json" || parsed.SaveFormat == "both")
            {
                string json = new JavaScriptSerializer().Serialize(payload);
                saved["json"] = WriteAtomicText(dir, baseName + ".json", json);
            }

            if (parsed.SaveFormat == "markdown" || parsed.SaveFormat == "both")
            {
                saved["markdown"] = WriteAtomicText(dir, baseName + ".md", BuildMarkdown(payload));
            }

            return saved;
        }

        private static string WriteAtomicText(string directory, string fileName, string content)
        {
            string destination = Path.Combine(directory, fileName);
            if (File.Exists(destination))
            {
                string stem = Path.GetFileNameWithoutExtension(fileName);
                string extension = Path.GetExtension(fileName);
                int suffix = 2;
                do
                {
                    destination = Path.Combine(directory, stem + "-" + suffix + extension);
                    suffix++;
                }
                while (File.Exists(destination));
            }

            string tempPath = Path.Combine(directory, "." + Path.GetFileName(destination) + ".tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                File.WriteAllText(tempPath, content, new UTF8Encoding(false));
                if (File.Exists(destination))
                {
                    File.Replace(tempPath, destination, null);
                }
                else
                {
                    File.Move(tempPath, destination);
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception)
                {
                    // Best-effort temp cleanup.
                }
            }

            return destination;
        }

        private static string BuildMarkdown(Dictionary<string, object> payload)
        {
            bool passed = payload.ContainsKey("passed") && payload["passed"] is bool && (bool)payload["passed"];
            var builder = new StringBuilder();
            builder.AppendLine("# FAT Suite Report: " + Convert.ToString(payload["suite_name"], CultureInfo.InvariantCulture));
            builder.AppendLine();
            builder.AppendLine("- Suite: " + Convert.ToString(payload["suite_name"], CultureInfo.InvariantCulture));
            builder.AppendLine("- Project: " + Convert.ToString(payload["project_name"], CultureInfo.InvariantCulture));
            builder.AppendLine("- Timestamp (UTC): " + Convert.ToString(payload["timestamp_utc"], CultureInfo.InvariantCulture));
            builder.AppendLine("- Result: " + (passed ? "PASS" : "FAIL"));
            builder.AppendLine("- Duration (ms): " + Convert.ToString(payload["duration_ms"], CultureInfo.InvariantCulture));
            builder.AppendLine(
                "- Steps: " + Convert.ToString(payload["total_steps"], CultureInfo.InvariantCulture) + " total, "
                + Convert.ToString(payload["passed_steps"], CultureInfo.InvariantCulture) + " passed, "
                + Convert.ToString(payload["failed_steps"], CultureInfo.InvariantCulture) + " failed, "
                + Convert.ToString(payload["skipped_steps"], CultureInfo.InvariantCulture) + " skipped");
            builder.AppendLine("- Auto-restore: " + Convert.ToString(payload["auto_restore"], CultureInfo.InvariantCulture).ToLowerInvariant());
            builder.AppendLine();
            builder.AppendLine("## Steps");
            builder.AppendLine();
            builder.AppendLine("| Index | Kind | Name | Status | Duration (ms) | Details / Error |");
            builder.AppendLine("|---:|---|---|---|---:|---|");

            object stepsRaw;
            if (payload.TryGetValue("steps", out stepsRaw) && stepsRaw is IEnumerable)
            {
                foreach (object entry in (IEnumerable)stepsRaw)
                {
                    Dictionary<string, object> step = TopologyToolArguments.AsDictionary(entry);
                    if (step == null)
                    {
                        continue;
                    }

                    string detailCell;
                    object errorRaw;
                    string error = step.TryGetValue("error", out errorRaw) && errorRaw != null
                        ? Convert.ToString(errorRaw, CultureInfo.InvariantCulture)
                        : null;
                    if (!string.IsNullOrEmpty(error))
                    {
                        detailCell = error;
                    }
                    else
                    {
                        object detailsRaw;
                        detailCell = step.TryGetValue("details", out detailsRaw) && detailsRaw != null
                            ? new JavaScriptSerializer().Serialize(detailsRaw)
                            : string.Empty;
                    }

                    builder.AppendLine(
                        "| " + Cell(step, "index") + " | " + Cell(step, "kind") + " | " + Cell(step, "name")
                        + " | " + Cell(step, "status") + " | " + Cell(step, "duration_ms")
                        + " | " + MarkdownCell(detailCell) + " |");
                }
            }

            builder.AppendLine();
            builder.AppendLine("## Restored tags");
            builder.AppendLine();

            object restoredRaw;
            var restored = new List<Dictionary<string, object>>();
            if (payload.TryGetValue("restored_tags", out restoredRaw) && restoredRaw is IEnumerable)
            {
                foreach (object entry in (IEnumerable)restoredRaw)
                {
                    Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(entry);
                    if (dict != null)
                    {
                        restored.Add(dict);
                    }
                }
            }

            if (restored.Count == 0)
            {
                builder.AppendLine("No tags were restored.");
            }
            else
            {
                builder.AppendLine("| Tag | Original value | Restored OK | Error |");
                builder.AppendLine("|---|---|---|---|");
                foreach (Dictionary<string, object> entry in restored)
                {
                    object okRaw;
                    string okText = entry.TryGetValue("restored_ok", out okRaw) && okRaw is bool
                        ? ((bool)okRaw ? "true" : "false") : string.Empty;
                    builder.AppendLine(
                        "| " + Cell(entry, "tag") + " | " + Cell(entry, "original_value")
                        + " | " + okText + " | " + Cell(entry, "error") + " |");
                }
            }

            return builder.ToString();
        }

        private static string Cell(Dictionary<string, object> dict, string key)
        {
            object raw;
            if (!dict.TryGetValue(key, out raw) || raw == null)
            {
                return string.Empty;
            }

            return MarkdownCell(Convert.ToString(raw, CultureInfo.InvariantCulture));
        }

        private static string MarkdownCell(string text)
        {
            if (text == null)
            {
                return string.Empty;
            }

            return text.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Replace("|", "\\|");
        }

        // ------------------------------------------------------------------
        // Argument helpers
        // ------------------------------------------------------------------

        private static ToolException FatValidation(string message, string field)
        {
            return TopologyToolArguments.Validation(
                message,
                TopologyToolArguments.DetailsWithIssues(new Dictionary<string, object>
                {
                    {
                        "issues", TopologyToolArguments.Issues(TopologyToolArguments.Issue(message, field))
                    }
                }));
        }

        private static bool TryGetPresent(IReadOnlyDictionary<string, object> dict, string name, out object value)
        {
            value = null;
            return dict != null && dict.TryGetValue(name, out value) && value != null;
        }

        private static string OptionalTrimmedString(IReadOnlyDictionary<string, object> dict, string name)
        {
            if (dict == null)
            {
                return null;
            }

            object value;
            if (!dict.TryGetValue(name, out value) || value == null)
            {
                return null;
            }

            string text = value as string;
            if (text == null)
            {
                throw FatValidation("Argument '" + name + "' must be a string.", name);
            }

            return text.Trim();
        }

        private static string RequireNonEmptyString(IReadOnlyDictionary<string, object> dict, string name, string field)
        {
            string text = OptionalTrimmedString(dict, name);
            if (string.IsNullOrWhiteSpace(text))
            {
                throw FatValidation("Argument '" + field + "' is required and must be a non-empty string.", field);
            }

            return text;
        }

        private static string RequiredKind(Dictionary<string, object> step)
        {
            return RequiredKind(step, "kind");
        }

        private static string RequiredKind(Dictionary<string, object> step, string field)
        {
            string kind = RequireNonEmptyString(step, "kind", field);
            return kind.Trim().ToLowerInvariant();
        }

        private static string ReadWriteTag(Dictionary<string, object> step)
        {
            return ReadWriteTag(step, "tag");
        }

        private static string ReadWriteTag(Dictionary<string, object> step, string field)
        {
            object raw;
            if (step.TryGetValue("tag", out raw) && raw != null)
            {
                string tag = RequireNonEmptyString(step, "tag", field);
                return tag;
            }

            return RequireNonEmptyString(step, "tag_name", field);
        }

        private static List<Dictionary<string, object>> RequireStepArray(
            Dictionary<string, object> step, string name, string where)
        {
            object raw;
            if (!step.TryGetValue(name, out raw) || raw == null || raw is string)
            {
                throw FatValidation("Argument '" + where + "." + name + "' is required and must be an array of objects.", where + "." + name);
            }

            var enumerable = raw as IEnumerable;
            if (enumerable == null)
            {
                throw FatValidation("Argument '" + where + "." + name + "' is required and must be an array of objects.", where + "." + name);
            }

            var list = new List<Dictionary<string, object>>();
            int i = 0;
            foreach (object entry in enumerable)
            {
                Dictionary<string, object> dict = TopologyToolArguments.AsDictionary(entry);
                if (dict == null)
                {
                    throw FatValidation(
                        "Argument '" + where + "." + name + "[" + i + "]' must be an object.",
                        where + "." + name);
                }

                list.Add(dict);
                i++;
            }

            return list;
        }

        private static int RequiredIntRange(
            Dictionary<string, object> dict, string name, int min, int max, string field)
        {
            object raw;
            if (!dict.TryGetValue(name, out raw) || raw == null)
            {
                throw FatValidation("Argument '" + field + "' is required and must be an integer.", field);
            }

            int value;
            if (!TopologyToolArguments.TryToInt(raw, out value))
            {
                throw FatValidation("Argument '" + field + "' must be an integer.", field);
            }

            if (value < min || value > max)
            {
                throw FatValidation(
                    "Argument '" + field + "' must be between " + min + " and " + max + " (got " + value + ").",
                    field);
            }

            return value;
        }

        private static int OptionalIntRange(
            Dictionary<string, object> dict, string name, int min, int max, int defaultValue, string field)
        {
            object raw;
            if (!dict.TryGetValue(name, out raw) || raw == null)
            {
                return defaultValue;
            }

            int value;
            if (!TopologyToolArguments.TryToInt(raw, out value))
            {
                throw FatValidation("Argument '" + field + "' must be an integer.", field);
            }

            if (value < min || value > max)
            {
                throw FatValidation(
                    "Argument '" + field + "' must be between " + min + " and " + max + " (got " + value + ").",
                    field);
            }

            return value;
        }

        private static int OptionalIntAtLeast(
            IReadOnlyDictionary<string, object> dict, string name, int min, string field)
        {
            object raw;
            int value;
            if (!dict.TryGetValue(name, out raw) || raw == null || !TopologyToolArguments.TryToInt(raw, out value))
            {
                throw FatValidation("Argument '" + field + "' must be an integer.", field);
            }

            if (value < min)
            {
                throw FatValidation("Argument '" + field + "' must be at least " + min + " (got " + value + ").", field);
            }

            return value;
        }

        private static double? OptionalDouble(
            IReadOnlyDictionary<string, object> dict, string name, string field)
        {
            object raw;
            if (!dict.TryGetValue(name, out raw) || raw == null)
            {
                return null;
            }

            double value;
            if (!TryToDouble(raw, out value))
            {
                throw FatValidation("Argument '" + field + "' must be a number.", field);
            }

            return value;
        }

        private static long OptionalLong(
            IReadOnlyDictionary<string, object> dict, string name, long defaultValue, string field)
        {
            object raw;
            if (!dict.TryGetValue(name, out raw) || raw == null)
            {
                return defaultValue;
            }

            long value;
            if (!TryToLong(raw, out value))
            {
                throw FatValidation("Argument '" + field + "' must be an integer.", field);
            }

            return value;
        }

        private static bool TryToLong(object value, out long result)
        {
            result = 0;
            if (value is long)
            {
                result = (long)value;
                return true;
            }

            if (value is int)
            {
                result = (int)value;
                return true;
            }

            if (value is double)
            {
                double d = (double)value;
                if (!double.IsNaN(d) && !double.IsInfinity(d) && d == Math.Truncate(d) && d >= long.MinValue && d <= long.MaxValue)
                {
                    result = (long)d;
                    return true;
                }

                return false;
            }

            string text = value as string;
            return text != null && long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }

        private static bool TryToDouble(object value, out double result)
        {
            result = 0;
            if (value is double)
            {
                result = (double)value;
            }
            else if (value is float)
            {
                result = (float)value;
            }
            else if (value is decimal)
            {
                result = (double)(decimal)value;
            }
            else if (value is long)
            {
                result = (long)value;
            }
            else if (value is int)
            {
                result = (int)value;
            }
            else
            {
                string text = value as string;
                if (text == null || !double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                {
                    return false;
                }
            }

            return !double.IsNaN(result) && !double.IsInfinity(result);
        }

        private static bool TryParseDouble(string text, out double result)
        {
            result = 0;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result)
                && !double.IsNaN(result) && !double.IsInfinity(result);
        }

        private static bool IsScalar(object value)
        {
            return value is string || value is bool || value is int || value is long
                || value is double || value is float || value is decimal;
        }

        private static string StringifyScalar(object value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            string text = value as string;
            if (text != null)
            {
                return text;
            }

            return TopologyToolArguments.Stringify(value);
        }

        private static bool ValuesEqual(string actual, string expected)
        {
            string left = (actual ?? string.Empty).Trim();
            string right = (expected ?? string.Empty).Trim();

            double leftNumber;
            double rightNumber;
            if (TryParseDouble(left, out leftNumber) && TryParseDouble(right, out rightNumber))
            {
                return leftNumber == rightNumber;
            }

            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        private static string StringField(Dictionary<string, object> dict, string key)
        {
            object raw;
            if (dict == null || !dict.TryGetValue(key, out raw) || raw == null)
            {
                return null;
            }

            return Convert.ToString(raw, CultureInfo.InvariantCulture);
        }

        private static string FormatNumber(double value)
        {
            return value.ToString("G17", CultureInfo.InvariantCulture);
        }

        private static string FormatUtc(DateTime utc)
        {
            return utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        private static Dictionary<string, object> StepEntry(
            int index, string kind, string name, string status, long durationMs,
            Dictionary<string, object> details, string error)
        {
            return new Dictionary<string, object>
            {
                { "index", index },
                { "kind", kind },
                { "name", name },
                { "status", status },
                { "duration_ms", durationMs },
                { "details", details },
                { "error", error }
            };
        }

        private static string SanitizeSegment(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "suite";
            }

            var builder = new StringBuilder();
            foreach (char ch in value.Trim())
            {
                if (char.IsLetterOrDigit(ch) || ch == '.' || ch == '_' || ch == '-')
                {
                    builder.Append(ch);
                }
                else
                {
                    builder.Append('-');
                }
            }

            string sanitized = builder.ToString();
            while (sanitized.Contains("--"))
            {
                sanitized = sanitized.Replace("--", "-");
            }

            sanitized = sanitized.Trim('-', '.');
            if (sanitized.Length == 0)
            {
                return "suite";
            }

            if (sanitized.Length > 80)
            {
                sanitized = sanitized.Substring(0, 80).Trim('-', '.');
            }

            return sanitized.Length == 0 ? "suite" : sanitized;
        }

        private static string CanonicalizePath(string path, string field)
        {
            string trimmed = path != null ? path.Trim() : string.Empty;
            if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal)
                || trimmed.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                throw FatValidation(
                    "Argument '" + field + "' must not use Windows device or extended-length path prefixes ('" + path + "').",
                    field);
            }

            try
            {
                string full = Path.GetFullPath(trimmed);
                string root = Path.GetPathRoot(full) ?? string.Empty;
                while (full.Length > root.Length
                    && (full.EndsWith("\\", StringComparison.Ordinal) || full.EndsWith("/", StringComparison.Ordinal)))
                {
                    full = full.Substring(0, full.Length - 1);
                }

                return full;
            }
            catch (Exception)
            {
                throw FatValidation("Argument '" + field + "' must be a valid path (got '" + path + "').", field);
            }
        }

        private static bool IsSameOrUnder(string canonicalCandidate, string canonicalRoot)
        {
            if (string.Equals(canonicalCandidate, canonicalRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string rootWithSeparator = canonicalRoot.EndsWith("\\", StringComparison.Ordinal)
                || canonicalRoot.EndsWith("/", StringComparison.Ordinal)
                ? canonicalRoot
                : canonicalRoot + Path.DirectorySeparatorChar;
            return canonicalCandidate.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
        }
    }
}
