using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Seams;
using CitechMcp.Server.Runtime;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Recording fake over the internal process seam
    /// (<see cref="IRuntimeProcessRunner"/>): launch argv/working-directory
    /// recording, scripted live pid sets (launched Citect32 + delegated
    /// RuntimeManager, immediate-exit refusal, foreign processes), and
    /// close/kill recording. Graceful close removes live pids unless
    /// <see cref="GracefulCloses"/> is false (hung-process scenario).
    /// </summary>
    internal sealed class FakeRuntimeProcessRunner : IRuntimeProcessRunner
    {
        internal sealed class LaunchRecord
        {
            public string FileName { get; set; }

            public string Arguments { get; set; }

            public string WorkingDirectory { get; set; }
        }

        private readonly Dictionary<int, string> _live = new Dictionary<int, string>();
        private int _nextPid = 4100;

        public List<LaunchRecord> Launches { get; } = new List<LaunchRecord>();

        public List<int> CloseRequests { get; } = new List<int>();

        public List<int> KillRequests { get; } = new List<int>();

        public bool SpawnOnLaunch { get; set; } = true;

        public bool ExitImmediatelyOnLaunch { get; set; }

        public bool GracefulCloses { get; set; } = true;

        public int? LaunchedPid { get; private set; }

        public void AddLiveProcess(string processName, int pid)
        {
            _live[pid] = processName;
        }

        public IReadOnlyList<RuntimeServerProcess> ProbeLive()
        {
            var servers = new List<RuntimeServerProcess>();
            foreach (KeyValuePair<int, string> entry in _live.OrderBy(pair => pair.Key))
            {
                servers.Add(new RuntimeServerProcess
                {
                    ProcessName = entry.Value,
                    ProcessId = entry.Key,
                    WindowTitle = entry.Value == "Citect32" ? "PumpDemo" : null
                });
            }

            return servers;
        }

        public int Launch(string fileName, string arguments, string workingDirectory)
        {
            Launches.Add(new LaunchRecord
            {
                FileName = fileName,
                Arguments = arguments,
                WorkingDirectory = workingDirectory
            });
            int pid = _nextPid++;
            LaunchedPid = pid;
            if (ExitImmediatelyOnLaunch)
            {
                return pid;
            }

            if (SpawnOnLaunch)
            {
                _live[pid] = "Citect32";
                _live[_nextPid++] = "RuntimeManager";
            }

            return pid;
        }

        public bool IsRunning(int pid)
        {
            return _live.ContainsKey(pid);
        }

        public bool RequestCloseMainWindow(int pid)
        {
            CloseRequests.Add(pid);
            if (!_live.ContainsKey(pid))
            {
                return false;
            }

            if (GracefulCloses)
            {
                _live.Remove(pid);
            }

            return true;
        }

        public void Kill(int pid)
        {
            KillRequests.Add(pid);
            _live.Remove(pid);
        }
    }

    /// <summary>
    /// File-backed <see cref="IRuntimeIniStore"/> fake over a real temp ini
    /// file, with one-shot write-failure injection (restore-on-failure
    /// proofs) and a write counter (switch=false byte-identical proofs).
    /// </summary>
    internal sealed class FakeRuntimeIniStore : IRuntimeIniStore
    {
        private readonly string _iniPath;

        public FakeRuntimeIniStore(string iniPath)
        {
            _iniPath = iniPath;
        }

        public bool FailNextWrite { get; set; }

        public int WriteCount { get; private set; }

        public string ResolveIniPath()
        {
            return _iniPath;
        }

        public bool Exists(string path)
        {
            return path != null && File.Exists(path);
        }

        public byte[] ReadAllBytes(string path)
        {
            return File.ReadAllBytes(path);
        }

        public void WriteAllBytesAtomic(string path, byte[] bytes)
        {
            WriteCount++;
            if (FailNextWrite)
            {
                FailNextWrite = false;
                throw new IOException("fake ini write failure");
            }

            File.WriteAllBytes(path, bytes);
        }
    }

    /// <summary>
    /// Ticket #31 adapter proofs: the production
    /// <see cref="CtApiRuntimeAdapter"/> lifecycle lane over
    /// <see cref="FakeNativeCtApi"/> (connect outcomes) +
    /// <see cref="FakeRuntimeProcessRunner"/> (scripted process sets) +
    /// temp ini/project fixtures on disk. Covers already-running
    /// refusal, preflight blockers, byte-identical switch=false ini,
    /// backup-first RUN-only switch, launch success/refusal shapes with
    /// ownership recording, graceful/force stop of owned PIDs only,
    /// foreign/not-running/mismatch refusals, second-stop cleanliness,
    /// and ini-write-failure restore. No real Citect process is ever
    /// launched or touched (the one seeded "foreign" pid is fake-process
    /// bookkeeping only).
    /// </summary>
    public sealed class RuntimeLifecycleAdapterTests : IDisposable
    {
        private const string ProjectName = "PumpDemoLive";
        private const string FakeExePath = @"C:\FakeCitect\Bin\Citect32.exe";

        private readonly string _root;
        private readonly string _projectDirectory;
        private readonly string _otherProjectDirectory;
        private readonly string _iniPath;
        private readonly string _backupsRoot;
        private readonly byte[] _originalIniBytes;
        private readonly string _originalIniText;

        public RuntimeLifecycleAdapterTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpRuntimeLifecycleTests-" + Guid.NewGuid().ToString("N"));
            _projectDirectory = Path.Combine(_root, "User", ProjectName);
            _otherProjectDirectory = Path.Combine(_root, "User", "OtherProject");
            Directory.CreateDirectory(_projectDirectory);
            Directory.CreateDirectory(_otherProjectDirectory);

            // Compiled-artifact signal: a .dbf table with its rebuilt .ndx.
            File.WriteAllBytes(Path.Combine(_projectDirectory, "tag.dbf"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(_projectDirectory, "tag.ndx"), new byte[] { 4, 5, 6 });

            _iniPath = Path.Combine(_root, "Config", "citect.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(_iniPath));
            _originalIniText = MakeIniText(_otherProjectDirectory);
            _originalIniBytes = Encoding.Default.GetBytes(_originalIniText);
            File.WriteAllBytes(_iniPath, _originalIniBytes);

            _backupsRoot = Path.Combine(_root, "backups");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_root))
                {
                    Directory.Delete(_root, true);
                }
            }
            catch (Exception)
            {
                // Best-effort temp cleanup.
            }
        }

        private string MakeIniText(string runValue)
        {
            return "[CtEdit]\r\n"
                + "USER=" + Path.Combine(_root, "User") + "\r\n"
                + "RUN=" + runValue + "\r\n"
                + "LASTDATABASE=OtherProject\r\n"
                + "[Other]\r\n"
                + "Key=Value\r\n";
        }

        private void RewriteIni(string runValue)
        {
            File.WriteAllBytes(_iniPath, Encoding.Default.GetBytes(MakeIniText(runValue)));
        }

        private string ReadIniText()
        {
            return Encoding.Default.GetString(File.ReadAllBytes(_iniPath));
        }

        private CtApiRuntimeAdapter CreateAdapter(
            FakeNativeCtApi native,
            FakeRuntimeProcessRunner runner,
            FakeRuntimeIniStore iniStore,
            TimeSpan? startPollTimeout = null)
        {
            var options = new RuntimeLifecycleOptions
            {
                ProcessRunner = runner,
                IniStore = iniStore,
                BackupsRootProvider = delegate { return _backupsRoot; },
                Citect32ExePathProvider = delegate { return FakeExePath; },
                StartPollTimeout = startPollTimeout ?? TimeSpan.FromMilliseconds(400),
                StartPollInterval = TimeSpan.FromMilliseconds(10),
                StopGracefulTimeout = TimeSpan.FromMilliseconds(250),
                StopForceTimeout = TimeSpan.FromMilliseconds(250),
                StopPollInterval = TimeSpan.FromMilliseconds(10)
            };
            return new CtApiRuntimeAdapter(
                null, null, native, null, runner.ProbeLive, null, false, options);
        }

        private RuntimeStartRequest StartRequest(bool switchActiveProject)
        {
            return new RuntimeStartRequest
            {
                ProjectName = ProjectName,
                ProjectDirectory = _projectDirectory,
                SwitchActiveProject = switchActiveProject
            };
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            return left != null && right != null && left.SequenceEqual(right);
        }

        [Fact]
        public void AlreadyRunningRefusesWithZeroLaunchesAndIniUntouched()
        {
            var runner = new FakeRuntimeProcessRunner();
            runner.AddLiveProcess("Citect32", 7777);
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.AlreadyRunning, result.Outcome);
                Assert.Equal(new List<int> { 7777 }, result.Pids);
            }

            Assert.Empty(runner.Launches);
            Assert.Equal(0, iniStore.WriteCount);
            Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(_iniPath)));
            Assert.False(Directory.Exists(Path.Combine(_backupsRoot, ProjectName)));
        }

        [Fact]
        public void PreflightMissingIniBlocksWithoutMutationOrLaunch()
        {
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(Path.Combine(_root, "Config", "missing.ini"));

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.PreflightFailed, result.Outcome);
                Assert.Contains("ini_not_found", result.Blockers);
            }

            Assert.Empty(runner.Launches);
            Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(_iniPath)));
        }

        [Fact]
        public void PreflightUncompiledBlocksWithoutMutationOrLaunch()
        {
            File.Delete(Path.Combine(_projectDirectory, "tag.ndx"));
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.PreflightFailed, result.Outcome);
                Assert.Contains("project_not_compiled", result.Blockers);
                Assert.Equal(0, result.IndexFileCount);
                Assert.Equal(1, result.DatabaseFileCount);
                Assert.Equal(_otherProjectDirectory, result.IniRunValue);
                Assert.Equal("OtherProject", result.IniLastDatabaseValue);
            }

            Assert.Empty(runner.Launches);
            Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(_iniPath)));
        }

        [Fact]
        public void PreflightRunMismatchWithSwitchFalseBlocksAndNeverWritesIni()
        {
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: false));

                Assert.Equal(RuntimeStartOutcome.PreflightFailed, result.Outcome);
                Assert.Contains("ini_run_mismatch", result.Blockers);
                Assert.False(result.IniSwitched);
            }

            Assert.Empty(runner.Launches);
            Assert.Equal(0, iniStore.WriteCount);
            Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(_iniPath)));
        }

        [Fact]
        public void SwitchFalseLaunchAttemptLeavesIniByteIdentical()
        {
            RewriteIni(_projectDirectory);
            byte[] before = File.ReadAllBytes(_iniPath);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: false));

                Assert.Equal(RuntimeStartOutcome.Started, result.Outcome);
                Assert.False(result.IniSwitched);
                Assert.Empty(result.Backups);
            }

            Assert.Single(runner.Launches);
            Assert.Equal(FakeExePath, runner.Launches[0].FileName);
            Assert.Equal("-i\"" + _iniPath + "\"", runner.Launches[0].Arguments);
            Assert.Equal(0, iniStore.WriteCount);
            Assert.True(BytesEqual(before, File.ReadAllBytes(_iniPath)));
        }

        [Fact]
        public void SwitchTrueBacksUpFirstThenMutatesOnlyRunKey()
        {
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.Started, result.Outcome);
                Assert.True(result.IniSwitched);
                Assert.Single(result.Backups);

                string backupPath = result.Backups[0];
                Assert.StartsWith(Path.Combine(_backupsRoot, ProjectName), backupPath);
                Assert.StartsWith("citect.ini.", Path.GetFileName(backupPath));
                Assert.True(File.Exists(backupPath));
                Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(backupPath)));

                // Only the RUN value changed; LASTDATABASE and every other
                // line are byte-identical to the fixture.
                Assert.Equal(MakeIniText(_projectDirectory), ReadIniText());
            }
        }

        [Fact]
        public void LaunchSuccessRecordsSessionOwnership()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: false));

                Assert.Equal(RuntimeStartOutcome.Started, result.Outcome);
                Assert.Equal(runner.LaunchedPid, result.LaunchedPid);
                Assert.Equal(2, result.Pids.Count);
                Assert.Contains(runner.LaunchedPid.Value, result.Pids);
                Assert.Equal(ProjectName, adapter.SessionProjectName);
                Assert.Equal(result.Pids, adapter.SessionPids);
                Assert.True(adapter.HasSessionOwnership);
            }
        }

        [Fact]
        public void LaunchRefusalNoConnectReportsIniSwitchedAndKeepsLingeringPidsOwned()
        {
            var native = new FakeNativeCtApi { OpenGle = RuntimeCtApiErrors.ErrorFileNotFound };
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(native, runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.LaunchFailed, result.Outcome);
                Assert.True(result.IniSwitched);
                Assert.Single(result.Backups);
                Assert.Equal(runner.LaunchedPid, result.LaunchedPid);
                Assert.Equal(2, result.Pids.Count);
                Assert.Equal(2, result.ObservedProcesses.Count);
                Assert.Contains("gle=2", result.LastError);
                Assert.Equal(MakeIniText(_projectDirectory), ReadIniText());

                // Lingering session processes are owned and stoppable.
                Assert.Equal(result.Pids, adapter.SessionPids);
                RuntimeStopResult stopResult = adapter.StopRuntime(null);
                Assert.Equal(RuntimeStopOutcome.Stopped, stopResult.Outcome);
                Assert.False(adapter.HasSessionOwnership);
            }

            Assert.Equal(new HashSet<int>(runner.CloseRequests).Count, runner.CloseRequests.Count);
            Assert.Empty(runner.KillRequests);
        }

        [Fact]
        public void LaunchRefusalLaunchedProcessExitsWithoutRuntimeProcesses()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner { ExitImmediatelyOnLaunch = true };
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: false));

                Assert.Equal(RuntimeStartOutcome.LaunchFailed, result.Outcome);
                Assert.Empty(result.Pids);
                Assert.Empty(result.ObservedProcesses);
                Assert.Contains("exited without", result.LastError);
                Assert.False(adapter.HasSessionOwnership);
            }

            Assert.Single(runner.Launches);
        }

        [Fact]
        public void IniWriteFailureRestoresOriginalBytesAndLaunchesNothing()
        {
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath) { FailNextWrite = true };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.IniSwitchFailed, result.Outcome);
                Assert.True(result.IniRestored);
                Assert.False(result.IniSwitched);
                Assert.Single(result.Backups);
                Assert.True(File.Exists(result.Backups[0]));
                Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(result.Backups[0])));
            }

            Assert.Empty(runner.Launches);
            Assert.True(iniStore.WriteCount >= 2);
            Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(_iniPath)));
        }

        [Fact]
        public void StopOwnedGracefulClosesOnlyOwnedPidsForeignUntouched()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult started = adapter.StartRuntime(StartRequest(switchActiveProject: false));
                Assert.Equal(RuntimeStartOutcome.Started, started.Outcome);
                List<int> owned = new List<int>(started.Pids);

                runner.AddLiveProcess("Citect32", 9999);
                RuntimeStopResult stopped = adapter.StopRuntime(ProjectName);

                Assert.Equal(RuntimeStopOutcome.Stopped, stopped.Outcome);
                Assert.Equal(owned, stopped.Pids);
                Assert.Equal(new HashSet<int>(owned), new HashSet<int>(runner.CloseRequests));
                Assert.Empty(runner.KillRequests);
                Assert.True(runner.IsRunning(9999));
                Assert.False(adapter.HasSessionOwnership);
            }
        }

        [Fact]
        public void StopOwnedHungForceKillsOnlyOwnedPids()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner { GracefulCloses = false };
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult started = adapter.StartRuntime(StartRequest(switchActiveProject: false));
                Assert.Equal(RuntimeStartOutcome.Started, started.Outcome);
                List<int> owned = new List<int>(started.Pids);

                runner.AddLiveProcess("RuntimeManager", 9999);
                RuntimeStopResult stopped = adapter.StopRuntime(null);

                Assert.Equal(RuntimeStopOutcome.Stopped, stopped.Outcome);
                Assert.Equal(new HashSet<int>(owned), new HashSet<int>(runner.KillRequests));
                Assert.True(runner.IsRunning(9999));
                Assert.False(adapter.HasSessionOwnership);
            }
        }

        [Fact]
        public void StopForeignRuntimeRefusedNotOwnedAndUntouched()
        {
            var runner = new FakeRuntimeProcessRunner();
            runner.AddLiveProcess("Citect32", 8888);
            runner.AddLiveProcess("RuntimeManager", 8889);
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStopResult result = adapter.StopRuntime(null);

                Assert.Equal(RuntimeStopOutcome.NotOwned, result.Outcome);
                Assert.Equal(2, result.ObservedProcesses.Count);
            }

            Assert.Empty(runner.CloseRequests);
            Assert.Empty(runner.KillRequests);
            Assert.True(runner.IsRunning(8888));
            Assert.True(runner.IsRunning(8889));
        }

        [Fact]
        public void StopNoneRunningIsNotRunning()
        {
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStopResult result = adapter.StopRuntime(null);

                Assert.Equal(RuntimeStopOutcome.NotRunning, result.Outcome);
                Assert.Empty(result.Pids);
            }

            Assert.Empty(runner.CloseRequests);
            Assert.Empty(runner.KillRequests);
        }

        [Fact]
        public void StopProjectMismatchRefusesAndRetainsOwnership()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult started = adapter.StartRuntime(StartRequest(switchActiveProject: false));
                Assert.Equal(RuntimeStartOutcome.Started, started.Outcome);

                RuntimeStopResult result = adapter.StopRuntime("OtherProject");

                Assert.Equal(RuntimeStopOutcome.ProjectMismatch, result.Outcome);
                Assert.Equal(ProjectName, result.OwnedProjectName);
                Assert.True(adapter.HasSessionOwnership);
            }

            Assert.Empty(runner.CloseRequests);
            Assert.Empty(runner.KillRequests);
        }

        [Fact]
        public void SecondStopAfterSuccessIsCleanNotRunningWithNoKillAttempt()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                Assert.Equal(
                    RuntimeStartOutcome.Started,
                    adapter.StartRuntime(StartRequest(switchActiveProject: false)).Outcome);
                Assert.Equal(RuntimeStopOutcome.Stopped, adapter.StopRuntime(null).Outcome);

                runner.CloseRequests.Clear();
                runner.KillRequests.Clear();
                RuntimeStopResult second = adapter.StopRuntime(null);

                Assert.Equal(RuntimeStopOutcome.NotRunning, second.Outcome);
                Assert.Empty(runner.CloseRequests);
                Assert.Empty(runner.KillRequests);
            }
        }

        [Fact]
        public void SwitchTrueInsertsRunWhenKeyAbsentUnderExistingCtEditSection()
        {
            string textWithoutRun = "[CtEdit]\r\n"
                + "USER=" + Path.Combine(_root, "User") + "\r\n"
                + "LASTDATABASE=OtherProject\r\n";
            File.WriteAllBytes(_iniPath, Encoding.Default.GetBytes(textWithoutRun));
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.Started, result.Outcome);
                Assert.True(result.IniSwitched);
                string expected = "[CtEdit]\r\n"
                    + "RUN=" + _projectDirectory + "\r\n"
                    + "USER=" + Path.Combine(_root, "User") + "\r\n"
                    + "LASTDATABASE=OtherProject\r\n";
                Assert.Equal(expected, ReadIniText());
            }
        }

        [Fact]
        public void PreflightMissingCtEditSectionBlocksEvenWithSwitch()
        {
            File.WriteAllBytes(_iniPath, Encoding.Default.GetBytes("[Other]\r\nKey=Value\r\n"));
            byte[] before = File.ReadAllBytes(_iniPath);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeRuntimeIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.PreflightFailed, result.Outcome);
                Assert.Contains("ctedit_section_missing", result.Blockers);
            }

            Assert.Empty(runner.Launches);
            Assert.Equal(0, iniStore.WriteCount);
            Assert.True(BytesEqual(before, File.ReadAllBytes(_iniPath)));
        }

        [Fact]
        public void FileIniStoreAtomicWriteRoundtripsBytesWithoutTempLeftovers()
        {
            string directory = Path.Combine(_root, "atomic");
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, "citect.ini");
            var store = new FileRuntimeIniStore(delegate { return target; });

            store.WriteAllBytesAtomic(target, _originalIniBytes);
            Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(target)));

            byte[] replacement = Encoding.Default.GetBytes(MakeIniText(_projectDirectory));
            store.WriteAllBytesAtomic(target, replacement);
            Assert.True(BytesEqual(replacement, File.ReadAllBytes(target)));
            Assert.Empty(Directory.GetFiles(directory, "*.citechmcp-tmp-*"));
        }
    }
}
