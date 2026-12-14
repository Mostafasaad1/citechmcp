using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using CitechMcp.Core.Seams;

namespace CitechMcp.Core.Environment
{
    /// <summary>
    /// Production <see cref="ICitectHostEnvironment"/>: resolves the Citect
    /// SCADA 2018 install root and user-data root through four tiers in
    /// precedence order — CLI override, environment variable, Windows
    /// Registry / Citect configuration (<c>citect.ini</c>), standard
    /// derived paths — and probes for running Citect Studio
    /// (<c>CitectIDE.exe</c>) and Graphics Builder (<c>CtDraw32.exe</c>)
    /// processes. Every external input (environment variables, registry,
    /// process list, special-folder roots) is injectable so unit tests
    /// exercise each tier deterministically without touching the real
    /// machine state.
    /// </summary>
    public sealed class CitectHostEnvironment : ICitectHostEnvironment
    {
        public const string CitectHomeEnvironmentVariable = "CITECHMCP_CITECT_HOME";
        public const string UserRootEnvironmentVariable = "CITECHMCP_USER_ROOT";
        public const string CitectHomeCliFlag = "--citect-home";
        public const string UserRootCliFlag = "--user-root";
        public const string ProductFolderName = "Citect SCADA 2018 R2";

        private const string StudioProcessName = "CitectIDE";
        private const string GraphicsBuilderProcessName = "CtDraw32";
        private const string RuntimeProcessName = "Citect32";

        private readonly object _gate = new object();
        private readonly string _cliCitectHome;
        private readonly string _cliUserRoot;
        private readonly Func<string, string> _environmentVariableReader;
        private readonly ICitectRegistryReader _registryReader;
        private readonly Func<string, bool> _processRunningProbe;
        private readonly string _programFilesX86Directory;
        private readonly string _programDataDirectory;

        private bool _resolved;
        private ResolvedPath _citectHome;
        private ResolvedPath _userRoot;
        private CitectRegistryInfo _registryInfo;

        public CitectHostEnvironment(
            string cliCitectHome = null,
            string cliUserRoot = null,
            Func<string, string> environmentVariableReader = null,
            ICitectRegistryReader registryReader = null,
            Func<string, bool> processRunningProbe = null,
            string programFilesX86Directory = null,
            string programDataDirectory = null)
        {
            _cliCitectHome = NormalizeOverride(cliCitectHome);
            _cliUserRoot = NormalizeOverride(cliUserRoot);
            _environmentVariableReader = environmentVariableReader ?? DefaultEnvironmentVariableReader;
            _registryReader = registryReader ?? new WindowsCitectRegistryReader();
            _processRunningProbe = processRunningProbe ?? DefaultProcessProbe;
            _programFilesX86Directory = string.IsNullOrWhiteSpace(programFilesX86Directory)
                ? global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.ProgramFilesX86)
                : programFilesX86Directory;
            _programDataDirectory = string.IsNullOrWhiteSpace(programDataDirectory)
                ? global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.CommonApplicationData)
                : programDataDirectory;
        }

        public string ResolveCitectHome()
        {
            return ResolveCitectHomePath().Path;
        }

        public string ResolveUserRoot()
        {
            return ResolveUserRootPath().Path;
        }

        public ResolvedPath ResolveCitectHomePath()
        {
            EnsureResolved();
            return _citectHome;
        }

        public ResolvedPath ResolveUserRootPath()
        {
            EnsureResolved();
            return _userRoot;
        }

        public string ResolveProjectDirectory(string projectName)
        {
            if (!IsSinglePathSegment(projectName))
            {
                return null;
            }

            string userRoot = ResolveUserRoot();
            if (string.IsNullOrWhiteSpace(userRoot))
            {
                return null;
            }

            string candidate = Path.Combine(userRoot, projectName);
            return Directory.Exists(candidate) ? candidate : null;
        }

        public IReadOnlyList<StarterProject> DiscoverStarterProjects()
        {
            EnsureResolved();

            List<string> candidateDirectories = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string iniStarter = ReadIniValue("CTEDIT", "Starter");
            AddCandidate(candidateDirectories, seen, iniStarter);

            string userRoot = _userRoot != null ? _userRoot.Path : null;
            if (!string.IsNullOrWhiteSpace(userRoot))
            {
                string dataRoot = Path.GetDirectoryName(userRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrWhiteSpace(dataRoot))
                {
                    // The Starter folder is a sibling of the User root,
                    // under the same data root; also scan the data root
                    // itself for archives placed beside it.
                    AddCandidate(candidateDirectories, seen, Path.Combine(dataRoot, "Starter"));
                    AddCandidate(candidateDirectories, seen, dataRoot);
                }
            }

            List<StarterProject> starters = new List<StarterProject>();
            foreach (string directory in candidateDirectories)
            {
                try
                {
                    if (!Directory.Exists(directory))
                    {
                        continue;
                    }

                    foreach (string file in Directory.GetFiles(directory, "*.ctz"))
                    {
                        starters.Add(new StarterProject(Path.GetFileNameWithoutExtension(file), file));
                    }
                }
                catch
                {
                    // Discovery is best-effort; unreadable folders are skipped.
                }
            }

            starters.Sort(delegate (StarterProject left, StarterProject right)
            {
                int byName = string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
                return byName != 0 ? byName : string.Compare(left.FullPath, right.FullPath, StringComparison.OrdinalIgnoreCase);
            });
            return starters;
        }

        public string ResolveCitectVersion()
        {
            EnsureResolved();

            if (!string.IsNullOrWhiteSpace(_registryInfo.DisplayVersion))
            {
                return _registryInfo.DisplayVersion.Trim();
            }

            if (!string.IsNullOrWhiteSpace(_registryInfo.VersionKey))
            {
                return _registryInfo.VersionKey.Trim();
            }

            string home = _citectHome != null ? _citectHome.Path : null;
            if (!string.IsNullOrWhiteSpace(home))
            {
                try
                {
                    string studioExe = Path.Combine(home, "Bin", "CitectIDE", "CitectIDE.exe");
                    if (File.Exists(studioExe))
                    {
                        string fileVersion = FileVersionInfo.GetVersionInfo(studioExe).FileVersion;
                        if (!string.IsNullOrWhiteSpace(fileVersion))
                        {
                            return fileVersion.Trim();
                        }
                    }
                }
                catch
                {
                    // Version discovery is best-effort.
                }
            }

            return null;
        }

        public bool IsCitectStudioRunning()
        {
            return IsProcessRunning(StudioProcessName);
        }

        /// <summary>
        /// Ticket #61: companion-aware Studio probe for the scoped
        /// <c>create_graphics_page(set_as_startup: true)</c> lockout. A bound
        /// Graphics Builder session on Citect SCADA 2018 R2 always carries a
        /// <c>CitectIDE</c> Project Editor companion whose parent is
        /// <c>CtDraw32</c> (live-proven: graceful close, force-kill, and
        /// standalone launches all couple the two processes through the
        /// shared kernel), so that companion alone must not read as an
        /// independent Studio session here. Any <c>CitectIDE</c> whose parent
        /// cannot be proven to be <c>CtDraw32</c> counts as independent
        /// (conservative: lockout still fires).
        /// </summary>
        public bool IsCitectStudioRunningOutsideGraphicsBuilder()
        {
            Process[] studios;
            try
            {
                studios = Process.GetProcessesByName(StudioProcessName);
            }
            catch
            {
                // Fail closed on process-enumeration errors so Studio Lockout
                // can never be bypassed on transient OS/access failures.
                return true;
            }

            try
            {
                foreach (Process studio in studios)
                {
                    string parentName = null;
                    try
                    {
                        int parentProcessId;
                        if (TryGetParentProcessId(studio, out parentProcessId))
                        {
                            try
                            {
                                using (Process parent = Process.GetProcessById(parentProcessId))
                                {
                                    // Guard against PID reuse: a real parent must have started
                                    // no later than its child Studio process. Any StartTime
                                    // access error falls through with parentName = null (fail closed).
                                    if (parent.StartTime <= studio.StartTime)
                                    {
                                        parentName = parent.ProcessName;
                                    }
                                }
                            }
                            catch
                            {
                                parentName = null;
                            }
                        }
                    }
                    catch
                    {
                        parentName = null;
                    }

                    if (!string.Equals(parentName, GraphicsBuilderProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }
            finally
            {
                foreach (Process studio in studios)
                {
                    studio.Dispose();
                }
            }
        }

        private static bool TryGetParentProcessId(Process process, out int parentProcessId)
        {
            parentProcessId = 0;
            try
            {
                var basicInformation = new ProcessBasicInformation();
                int result = NtQueryInformationProcess(
                    process.Handle, 0, ref basicInformation, Marshal.SizeOf(basicInformation), out int returnedLength);
                if (result != 0)
                {
                    return false;
                }

                parentProcessId = basicInformation.InheritedFromUniqueProcessId.ToInt32();
                return parentProcessId > 0;
            }
            catch
            {
                return false;
            }
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(
            IntPtr processHandle,
            int processInformationClass,
            ref ProcessBasicInformation processInformation,
            int processInformationLength,
            out int returnLength);

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2_0;
            public IntPtr Reserved2_1;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
        }

        public bool IsGraphicsBuilderRunning()
        {
            return IsProcessRunning(GraphicsBuilderProcessName);
        }

        public bool IsCitectRuntimeRunning()
        {
            return IsProcessRunning(RuntimeProcessName);
        }

        private void EnsureResolved()
        {
            lock (_gate)
            {
                if (_resolved)
                {
                    return;
                }

                _registryInfo = ReadRegistryInfo();
                _citectHome = ResolveCitectHomeCore();
                _userRoot = ResolveUserRootCore();
                _resolved = true;
            }
        }

        private CitectRegistryInfo ReadRegistryInfo()
        {
            try
            {
                return _registryReader.GetCitectScadaInfo() ?? new CitectRegistryInfo();
            }
            catch
            {
                return new CitectRegistryInfo();
            }
        }

        private ResolvedPath ResolveCitectHomeCore()
        {
            if (!string.IsNullOrWhiteSpace(_cliCitectHome))
            {
                return new ResolvedPath(_cliCitectHome, PathResolutionSource.CliOverride, "CLI override " + CitectHomeCliFlag);
            }

            string fromEnvironment = NormalizeOverride(ReadEnvironmentVariable(CitectHomeEnvironmentVariable));
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                return new ResolvedPath(fromEnvironment, PathResolutionSource.EnvironmentVariable, "environment variable " + CitectHomeEnvironmentVariable);
            }

            if (!string.IsNullOrWhiteSpace(_registryInfo.InstallLocation))
            {
                return new ResolvedPath(
                    TrimTrailingSeparators(_registryInfo.InstallLocation),
                    PathResolutionSource.Registry,
                    "registry Uninstall InstallLocation (Citect SCADA 2018 R2)");
            }

            if (!string.IsNullOrWhiteSpace(_registryInfo.BinFolder))
            {
                string installRoot = Path.GetDirectoryName(TrimTrailingSeparators(_registryInfo.BinFolder));
                if (!string.IsNullOrWhiteSpace(installRoot))
                {
                    return new ResolvedPath(
                        installRoot,
                        PathResolutionSource.Registry,
                        "registry SCADA Installs BinFolder parent");
                }
            }

            if (!string.IsNullOrWhiteSpace(_programFilesX86Directory))
            {
                string standard = Path.Combine(_programFilesX86Directory, "AVEVA", ProductFolderName);
                if (Directory.Exists(standard))
                {
                    return new ResolvedPath(standard, PathResolutionSource.Standard, "standard path under Program Files (x86)");
                }
            }

            return ResolvedPath.NotFound();
        }

        private ResolvedPath ResolveUserRootCore()
        {
            if (!string.IsNullOrWhiteSpace(_cliUserRoot))
            {
                return new ResolvedPath(_cliUserRoot, PathResolutionSource.CliOverride, "CLI override " + UserRootCliFlag);
            }

            string fromEnvironment = NormalizeOverride(ReadEnvironmentVariable(UserRootEnvironmentVariable));
            if (!string.IsNullOrWhiteSpace(fromEnvironment))
            {
                return new ResolvedPath(fromEnvironment, PathResolutionSource.EnvironmentVariable, "environment variable " + UserRootEnvironmentVariable);
            }

            string iniUser = ReadIniValue("CTEDIT", "USER");
            if (!string.IsNullOrWhiteSpace(iniUser))
            {
                return new ResolvedPath(
                    TrimTrailingSeparators(iniUser),
                    PathResolutionSource.Registry,
                    "citect.ini [CTEDIT] USER via registry DefaultINIPath");
            }

            if (!string.IsNullOrWhiteSpace(_registryInfo.DefaultIniPath))
            {
                string configDirectory = Path.GetDirectoryName(_registryInfo.DefaultIniPath);
                string dataRoot = string.IsNullOrWhiteSpace(configDirectory) ? null : Path.GetDirectoryName(configDirectory);
                if (!string.IsNullOrWhiteSpace(dataRoot))
                {
                    return new ResolvedPath(
                        Path.Combine(dataRoot, "User"),
                        PathResolutionSource.Registry,
                        "derived from registry DefaultINIPath (<data root>\\User)");
                }
            }

            if (!string.IsNullOrWhiteSpace(_programDataDirectory))
            {
                string standard = Path.Combine(_programDataDirectory, "AVEVA", ProductFolderName, "User");
                if (Directory.Exists(standard))
                {
                    return new ResolvedPath(standard, PathResolutionSource.Standard, "standard path under ProgramData");
                }
            }

            return ResolvedPath.NotFound();
        }

        private string ReadEnvironmentVariable(string name)
        {
            try
            {
                return _environmentVariableReader(name);
            }
            catch
            {
                return null;
            }
        }

        private string ReadIniValue(string section, string key)
        {
            string iniPath = _registryInfo != null ? _registryInfo.DefaultIniPath : null;
            if (string.IsNullOrWhiteSpace(iniPath))
            {
                return null;
            }

            try
            {
                if (!File.Exists(iniPath))
                {
                    return null;
                }

                string currentSection = null;
                foreach (string rawLine in File.ReadAllLines(iniPath))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#"))
                    {
                        continue;
                    }

                    if (line.StartsWith("[") && line.EndsWith("]"))
                    {
                        currentSection = line.Substring(1, line.Length - 2).Trim();
                        continue;
                    }

                    if (!string.Equals(currentSection, section, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    int equals = line.IndexOf('=');
                    if (equals <= 0)
                    {
                        continue;
                    }

                    string foundKey = line.Substring(0, equals).Trim();
                    if (string.Equals(foundKey, key, StringComparison.OrdinalIgnoreCase))
                    {
                        return line.Substring(equals + 1).Trim();
                    }
                }
            }
            catch
            {
                // Citect configuration is best-effort input.
            }

            return null;
        }

        private bool IsProcessRunning(string processName)
        {
            try
            {
                return _processRunningProbe(processName);
            }
            catch
            {
                return false;
            }
        }

        private static string DefaultEnvironmentVariableReader(string name)
        {
            return global::System.Environment.GetEnvironmentVariable(name);
        }

        private static bool DefaultProcessProbe(string processName)
        {
            Process[] processes = Process.GetProcessesByName(processName);
            try
            {
                return processes.Length > 0;
            }
            finally
            {
                foreach (Process process in processes)
                {
                    process.Dispose();
                }
            }
        }

        private static void AddCandidate(List<string> candidates, HashSet<string> seen, string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !seen.Add(directory))
            {
                return;
            }

            candidates.Add(directory);
        }

        private static string NormalizeOverride(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static string TrimTrailingSeparators(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return path;
            }

            string trimmed = path.Trim();
            while (trimmed.Length > 3
                && (trimmed.EndsWith("\\", StringComparison.Ordinal) || trimmed.EndsWith("/", StringComparison.Ordinal)))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }

            return trimmed;
        }

        internal static bool IsSinglePathSegment(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            string trimmed = value.Trim();
            return trimmed != "." && trimmed != ".."
                && trimmed.IndexOf('\\') < 0
                && trimmed.IndexOf('/') < 0
                && trimmed.IndexOf(':') < 0;
        }
    }
}
