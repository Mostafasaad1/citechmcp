using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CitechMcp.Core.Build;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Logging;
using CitechMcp.Core.Seams;

namespace CitechMcp.Server.Build
{
    /// <summary>
    /// Production <see cref="IProjectIndexRebuilder"/> (ADR 0011): launches
    /// the vendor <c>Bin\ReIndex.exe</c> once per table as
    /// <c>ReIndex.exe &lt;iniPath&gt; &lt;dbfFullPath&gt; &lt;keyColumn&gt;</c>
    /// (usage proved live in ticket #17 Phase N: headless console tool,
    /// prints <c>result: 0</c> and exits 0 on success, recreates the
    /// sibling <c>.ndx</c> without touching DBF bytes; exit 5 for an
    /// unknown key column; exit -2 for an invalid INI). Paths are passed
    /// as discrete quoted arguments (no shell involved,
    /// <see cref="ProcessStartInfo.UseShellExecute"/> false); each launch
    /// is this process's own child, bounded by a timeout after which only
    /// that child is killed. Failures are returned as data — pack reports
    /// them as warnings, never errors.
    /// </summary>
    public sealed class VendorReIndexRunner : IProjectIndexRebuilder
    {
        private static readonly TimeSpan PerTableTimeout = TimeSpan.FromSeconds(30);

        private readonly ICitectHostEnvironment _host;
        private readonly ICitechMcpLogger _logger;

        public VendorReIndexRunner(ICitectHostEnvironment host, ICitechMcpLogger logger = null)
        {
            if (host == null) throw new ArgumentNullException(nameof(host));
            _host = host;
            _logger = logger;
        }

        public IndexRebuildResult RebuildIndexes(string projectDirectory, IReadOnlyList<IndexRebuildRequest> requests)
        {
            var result = new IndexRebuildResult();
            if (requests == null || requests.Count == 0)
            {
                return result;
            }

            string exePath = ResolveReIndexExePath();
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                string reason = "ReIndex.exe not found at '" + (exePath ?? "(unresolved install root)") + "'.";
                foreach (IndexRebuildRequest request in requests)
                {
                    result.Failures.Add(new IndexRebuildFailure(request.DbfFileName, reason));
                }

                LogWarning("VendorReIndexRunner: " + reason);
                return result;
            }

            string iniPath = ResolveIniPath();
            if (string.IsNullOrEmpty(iniPath) || !File.Exists(iniPath))
            {
                string reason = "citect.ini not found (registry DefaultINIPath unavailable).";
                foreach (IndexRebuildRequest request in requests)
                {
                    result.Failures.Add(new IndexRebuildFailure(request.DbfFileName, reason));
                }

                LogWarning("VendorReIndexRunner: " + reason);
                return result;
            }

            foreach (IndexRebuildRequest request in requests)
            {
                RebuildOne(exePath, iniPath, projectDirectory, request, result);
            }

            return result;
        }

        private void RebuildOne(
            string exePath,
            string iniPath,
            string projectDirectory,
            IndexRebuildRequest request,
            IndexRebuildResult result)
        {
            string dbfPath = Path.Combine(projectDirectory, request.DbfFileName);
            string ndxPath = Path.ChangeExtension(dbfPath, ".NDX");
            var startInfo = new ProcessStartInfo(exePath)
            {
                Arguments = QuoteArgument(iniPath) + " " + QuoteArgument(dbfPath) + " " + QuoteArgument(request.KeyColumn),
                WorkingDirectory = projectDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            Process process;
            try
            {
                process = Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                result.Failures.Add(new IndexRebuildFailure(
                    request.DbfFileName, "ReIndex.exe launch failed: " + ex.Message));
                return;
            }

            using (process)
            {
                Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
                Task<string> stderrTask = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit((int)PerTableTimeout.TotalMilliseconds))
                {
                    try { process.Kill(); } catch { }
                    try { process.WaitForExit(5000); } catch { }
                    result.Failures.Add(new IndexRebuildFailure(
                        request.DbfFileName,
                        "ReIndex.exe timed out after " + PerTableTimeout.TotalSeconds.ToString("0") + "s (child killed)."));
                    LogWarning("VendorReIndexRunner: timeout rebuilding '" + request.DbfFileName + "'.");
                    return;
                }

                string stdout = SafeRead(stdoutTask);
                string stderr = SafeRead(stderrTask);
                string ndxDisplayName = Path.GetFileName(ndxPath);
                if (process.ExitCode != 0)
                {
                    string detail = FirstNonEmptyLine(stdout) ?? FirstNonEmptyLine(stderr);
                    result.Failures.Add(new IndexRebuildFailure(
                        request.DbfFileName,
                        "ReIndex.exe exited " + process.ExitCode + (detail == null ? string.Empty : ": " + detail)));
                    LogWarning(
                        "VendorReIndexRunner: '" + request.DbfFileName + "' exit " + process.ExitCode
                        + (detail == null ? string.Empty : " (" + detail + ")") + ".");
                    return;
                }

                var ndxInfo = new FileInfo(ndxPath);
                if (!ndxInfo.Exists || ndxInfo.Length == 0)
                {
                    result.Failures.Add(new IndexRebuildFailure(
                        request.DbfFileName,
                        "ReIndex.exe exited 0 but produced no index file '" + ndxDisplayName + "'."));
                    LogWarning(
                        "VendorReIndexRunner: '" + request.DbfFileName + "' produced no " + ndxDisplayName + ".");
                    return;
                }

                result.RebuiltIndexes.Add(ndxDisplayName);
                LogInfo("VendorReIndexRunner: rebuilt '" + ndxDisplayName + "' (" + ndxInfo.Length + " bytes).");
            }
        }

        private string ResolveReIndexExePath()
        {
            string home = null;
            try { home = _host.ResolveCitectHome(); } catch { home = null; }
            return string.IsNullOrEmpty(home) ? null : Path.Combine(home, "Bin", "ReIndex.exe");
        }

        private string ResolveIniPath()
        {
            // Prefer the Config\citect.ini sibling of the active --user-root
            // so isolated temp sessions never touch or depend on the real host
            // registry DefaultINIPath.
            try
            {
                string userRoot = _host.ResolveUserRoot();
                if (!string.IsNullOrWhiteSpace(userRoot))
                {
                    string dataRoot = Path.GetDirectoryName(
                        userRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    string sibling = dataRoot == null
                        ? null
                        : Path.Combine(dataRoot, "Config", "citect.ini");
                    if (sibling != null && File.Exists(sibling))
                    {
                        return sibling;
                    }
                }
            }
            catch
            {
                // Fall through to the registry DefaultINIPath lookup below.
            }

            try
            {
                string fromRegistry = new WindowsCitectRegistryReader().GetCitectScadaInfo().DefaultIniPath;
                if (!string.IsNullOrWhiteSpace(fromRegistry) && File.Exists(fromRegistry))
                {
                    return fromRegistry;
                }
            }
            catch
            {
                // No resolvable ini: caller reports per-table failures.
            }

            return null;
        }

        private static string QuoteArgument(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "\"\"";
            }

            string escaped = value.Replace("\\\"", "\\\\\"").Replace("\"", "\\\"");
            if (escaped.EndsWith("\\", StringComparison.Ordinal))
            {
                escaped += "\\";
            }

            return "\"" + escaped + "\"";
        }

        private static string SafeRead(Task<string> task)
        {
            try { return task.Result; } catch { return null; }
        }

        private static string FirstNonEmptyLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            string first = lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            return first == null ? null : first.Trim();
        }

        private void LogInfo(string message)
        {
            if (_logger != null) _logger.Info(message);
        }

        private void LogWarning(string message)
        {
            if (_logger != null) _logger.Warning(message);
        }
    }
}
