using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using CitechMcp.Core.Runtime;
using CitechMcp.Core.Seams;
using CitechMcp.Server.Runtime;
using CitechMcp.Tests.Fakes;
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
        private readonly Dictionary<int, DateTime> _startTimes = new Dictionary<int, DateTime>();
        private int _nextPid = 4100;
        private int _startSequence;

        private DateTime NextStartTime()
        {
            // Distinct, well-separated start times so identity
            // matching (1s tolerance) is deterministic in tests.
            return new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                .AddSeconds(10 * _startSequence++);
        }

        private void SetLive(int pid, string processName)
        {
            _live[pid] = processName;
            _startTimes[pid] = NextStartTime();
        }

        private void RemoveLive(int pid)
        {
            _live.Remove(pid);
            _startTimes.Remove(pid);
        }

        /// <summary>
        /// Simulates Windows PID recycling: the pid now belongs to a
        /// different process (new name and/or a far-later start time)
        /// than the identity captured at ownership time.
        /// </summary>
        public void RecycleLiveProcess(int pid, string newProcessName)
        {
            _live[pid] = newProcessName;
            DateTime captured;
            DateTime basis = _startTimes.TryGetValue(pid, out captured)
                ? captured
                : new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            _startTimes[pid] = basis.AddHours(1);
        }

        public List<LaunchRecord> Launches { get; } = new List<LaunchRecord>();

        public List<int> CloseRequests { get; } = new List<int>();

        public List<int> KillRequests { get; } = new List<int>();

        public bool SpawnOnLaunch { get; set; } = true;

        public bool ExitImmediatelyOnLaunch { get; set; }

        public bool GracefulCloses { get; set; } = true;

        public int? LaunchedPid { get; private set; }

        public void AddLiveProcess(string processName, int pid)
        {
            SetLive(pid, processName);
        }

        public IReadOnlyList<RuntimeServerProcess> ProbeLive()
        {
            var servers = new List<RuntimeServerProcess>();
            foreach (KeyValuePair<int, string> entry in _live.OrderBy(pair => pair.Key))
            {
                if (string.Equals(entry.Value, OwnedProcessIdentity.BackEndHostProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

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
                SetLive(pid, "Citect32");
                SetLive(_nextPid++, "RuntimeManager");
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
                RemoveLive(pid);
            }

            return true;
        }

        public void Kill(int pid)
        {
            KillRequests.Add(pid);
            RemoveLive(pid);
        }

        public OwnedProcessIdentity TryCaptureIdentity(int pid)
        {
            string name;
            if (!_live.TryGetValue(pid, out name))
            {
                return null;
            }

            DateTime start;
            DateTime? startUtc = _startTimes.TryGetValue(pid, out start) ? (DateTime?)start : null;
            return new OwnedProcessIdentity(pid, name, startUtc);
        }

        public bool IsRunning(OwnedProcessIdentity identity)
        {
            if (identity == null)
            {
                return false;
            }

            string name;
            if (!_live.TryGetValue(identity.Pid, out name))
            {
                return false;
            }

            DateTime start;
            DateTime? startUtc = _startTimes.TryGetValue(identity.Pid, out start) ? (DateTime?)start : null;
            return identity.Matches(name, startUtc);
        }

        public bool RequestCloseMainWindow(OwnedProcessIdentity identity)
        {
            if (!IsRunning(identity))
            {
                return false;
            }

            CloseRequests.Add(identity.Pid);
            if (GracefulCloses)
            {
                RemoveLive(identity.Pid);
            }

            return true;
        }

        public void Kill(OwnedProcessIdentity identity)
        {
            if (!IsRunning(identity))
            {
                return;
            }

            KillRequests.Add(identity.Pid);
            RemoveLive(identity.Pid);
        }
    }

    /// <summary>
    /// File-backed <see cref="ICitectIniStore"/> fake over a real temp ini
    /// file, with one-shot write-failure injection (restore-on-failure
    /// proofs) and a write counter (switch=false byte-identical proofs).
    /// </summary>
    internal sealed class FakeCitectIniStore : ICitectIniStore
    {
        private readonly string _iniPath;

        public FakeCitectIniStore(string iniPath)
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
            FakeCitectIniStore iniStore,
            TimeSpan? startPollTimeout = null,
            IDemoModeModalHandler demoModeHandler = null,
            Func<IReadOnlyList<RuntimeServerProcess>> helperProcessProbe = null)
        {
            var options = new RuntimeLifecycleOptions
            {
                ProcessRunner = runner,
                IniStore = iniStore,
                DemoModeModalHandler = demoModeHandler,
                HelperProcessProbe = helperProcessProbe,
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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(Path.Combine(_root, "Config", "missing.ini"));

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath) { FailNextWrite = true };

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
            var iniStore = new FakeCitectIniStore(_iniPath);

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
        public void ResolveDefaultIniPath_CliOverrideUsesSiblingIniNotRegistry()
        {
            string overrideRoot = Path.Combine(_root, "override-cli");
            string overrideUserRoot = Path.Combine(overrideRoot, "User");
            string siblingIni = Path.Combine(overrideRoot, "Config", "citect.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(siblingIni));
            File.WriteAllBytes(siblingIni, _originalIniBytes);

            string registryIni = Path.Combine(_root, "registry-cli", "Config", "citect.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(registryIni));
            File.WriteAllBytes(registryIni, _originalIniBytes);

            var host = new FakeCitectHostEnvironment
            {
                UserRoot = overrideUserRoot,
                UserRootSource = PathResolutionSource.CliOverride
            };

            string resolved = CtApiRuntimeAdapter.ResolveDefaultIniPath(
                host, delegate { return registryIni; });

            Assert.Equal(siblingIni, resolved);
        }

        [Fact]
        public void ResolveDefaultIniPath_EnvironmentOverrideMissingSiblingReturnsNullNotRegistry()
        {
            string overrideRoot = Path.Combine(_root, "override-env");
            string overrideUserRoot = Path.Combine(overrideRoot, "User");
            Directory.CreateDirectory(overrideUserRoot);
            // Deliberately NO <overrideRoot>\Config\citect.ini sibling.

            string registryIni = Path.Combine(_root, "registry-env", "Config", "citect.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(registryIni));
            File.WriteAllBytes(registryIni, _originalIniBytes);

            var host = new FakeCitectHostEnvironment
            {
                UserRoot = overrideUserRoot,
                UserRootSource = PathResolutionSource.EnvironmentVariable
            };

            string resolved = CtApiRuntimeAdapter.ResolveDefaultIniPath(
                host, delegate { return registryIni; });

            Assert.Null(resolved);
        }

        [Fact]
        public void ResolveDefaultIniPath_RegistryUsedWhenNoOverride()
        {
            string registryIni = Path.Combine(_root, "registry-plain", "citect.ini");
            Directory.CreateDirectory(Path.GetDirectoryName(registryIni));
            File.WriteAllBytes(registryIni, _originalIniBytes);

            var host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(_root, "plain", "User"),
                UserRootSource = PathResolutionSource.Registry
            };

            string resolved = CtApiRuntimeAdapter.ResolveDefaultIniPath(
                host, delegate { return registryIni; });

            Assert.Equal(registryIni, resolved);
        }

        [Fact]
        public void Utf8BomIniWithCtEditOnFirstLineParsesAndSwitchPreservesBom()
        {
            // [CtEdit] is the very first line, behind a UTF-8 BOM:
            // DecodeIniBytes must strip U+FEFF or the section parser
            // misses it (ctedit_section_missing), and the switch
            // rewrite must preserve the BOM byte-for-byte.
            byte[] bomLessText = Encoding.UTF8.GetBytes(MakeIniText(_otherProjectDirectory));
            var bomBytes = new byte[3 + bomLessText.Length];
            bomBytes[0] = 0xEF;
            bomBytes[1] = 0xBB;
            bomBytes[2] = 0xBF;
            Buffer.BlockCopy(bomLessText, 0, bomBytes, 3, bomLessText.Length);
            File.WriteAllBytes(_iniPath, bomBytes);

            Assert.StartsWith("[CtEdit]", CtApiRuntimeAdapter.DecodeIniBytes(bomBytes));

            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeCitectIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult result = adapter.StartRuntime(StartRequest(switchActiveProject: true));

                Assert.Equal(RuntimeStartOutcome.Started, result.Outcome);
                Assert.True(result.IniSwitched);
                Assert.Single(result.Backups);
                Assert.True(BytesEqual(bomBytes, File.ReadAllBytes(result.Backups[0])));
            }

            byte[] rewritten = File.ReadAllBytes(_iniPath);
            Assert.True(rewritten.Length > 3);
            Assert.Equal(0xEF, rewritten[0]);
            Assert.Equal(0xBB, rewritten[1]);
            Assert.Equal(0xBF, rewritten[2]);
            Assert.Equal(
                MakeIniText(_projectDirectory),
                Encoding.UTF8.GetString(rewritten, 3, rewritten.Length - 3));
        }

        [Fact]
        public void StopRecycledPidDifferentProcessNameTreatedAsExitedAndUntouched()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeCitectIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult started = adapter.StartRuntime(StartRequest(switchActiveProject: false));
                Assert.Equal(RuntimeStartOutcome.Started, started.Outcome);
                List<int> owned = new List<int>(started.Pids);
                Assert.Equal(2, owned.Count);

                // Owned processes exit; Windows recycles both PIDs
                // for an unrelated process.
                foreach (int pid in owned)
                {
                    runner.RecycleLiveProcess(pid, "Notepad");
                }

                RuntimeStopResult stopped = adapter.StopRuntime(null);

                Assert.Equal(RuntimeStopOutcome.Stopped, stopped.Outcome);
                Assert.Equal(owned, stopped.Pids);
                Assert.Empty(runner.CloseRequests);
                Assert.Empty(runner.KillRequests);
                foreach (int pid in owned)
                {
                    Assert.True(runner.IsRunning(pid), "Foreign recycled process must be untouched.");
                }

                Assert.False(adapter.HasSessionOwnership);
            }
        }

        [Fact]
        public void StopRecycledPidDifferentStartTimeTreatedAsExitedAndUntouched()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeCitectIniStore(_iniPath);

            using (CtApiRuntimeAdapter adapter = CreateAdapter(new FakeNativeCtApi(), runner, iniStore))
            {
                RuntimeStartResult started = adapter.StartRuntime(StartRequest(switchActiveProject: false));
                Assert.Equal(RuntimeStartOutcome.Started, started.Outcome);
                List<int> owned = new List<int>(started.Pids);
                Assert.Equal(2, owned.Count);

                // Same process names, but the PIDs now belong to
                // later-started instances (different start times).
                var namesByPid = new Dictionary<int, string>();
                foreach (RuntimeServerProcess server in runner.ProbeLive())
                {
                    namesByPid[server.ProcessId] = server.ProcessName;
                }

                foreach (int pid in owned)
                {
                    runner.RecycleLiveProcess(pid, namesByPid[pid]);
                }

                RuntimeStopResult stopped = adapter.StopRuntime(null);

                Assert.Equal(RuntimeStopOutcome.Stopped, stopped.Outcome);
                Assert.Equal(owned, stopped.Pids);
                Assert.Empty(runner.CloseRequests);
                Assert.Empty(runner.KillRequests);
                foreach (int pid in owned)
                {
                    Assert.True(runner.IsRunning(pid), "Recycled process must be untouched.");
                }

                Assert.False(adapter.HasSessionOwnership);
            }
        }

        [Fact]
        public void FileCitectIniStoreAtomicWriteRoundtripsBytesWithoutTempLeftovers()
        {
            string directory = Path.Combine(_root, "atomic");
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, "citect.ini");
            var store = new FileCitectIniStore(delegate { return target; });

            store.WriteAllBytesAtomic(target, _originalIniBytes);
            Assert.True(BytesEqual(_originalIniBytes, File.ReadAllBytes(target)));

            byte[] replacement = Encoding.Default.GetBytes(MakeIniText(_projectDirectory));
            store.WriteAllBytesAtomic(target, replacement);
            Assert.True(BytesEqual(replacement, File.ReadAllBytes(target)));
            Assert.Empty(Directory.GetFiles(directory, "*.citechmcp-tmp-*"));
        }

        private sealed class ConcurrentDemoModeHandler : IDemoModeModalHandler
        {
            private readonly System.Threading.ManualResetEventSlim _modalAppeared;
            private readonly System.Threading.ManualResetEventSlim _modalDismissed;
            private int _dismissed;

            public ConcurrentDemoModeHandler(
                System.Threading.ManualResetEventSlim modalAppeared,
                System.Threading.ManualResetEventSlim modalDismissed)
            {
                _modalAppeared = modalAppeared;
                _modalDismissed = modalDismissed;
            }

            public DemoModeModalHandlingResult InspectAndHandle(IReadOnlyList<int> ownedPids)
            {
                if (_modalAppeared.IsSet && System.Threading.Interlocked.CompareExchange(ref _dismissed, 1, 0) == 0)
                {
                    _modalDismissed.Set();
                    return new DemoModeModalHandlingResult { DemoModeAccepted = true };
                }

                return new DemoModeModalHandlingResult();
            }
        }

        [Fact]
        public void StartWithAcceptDemoModeDismissesModalConcurrentlyWhileCtOpenBlocks()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeCitectIniStore(_iniPath);
            var modalAppeared = new System.Threading.ManualResetEventSlim(false);
            var modalDismissed = new System.Threading.ManualResetEventSlim(false);
            var handler = new ConcurrentDemoModeHandler(modalAppeared, modalDismissed);
            var native = new FakeNativeCtApi
            {
                OnCtOpen = delegate
                {
                    // Simulate cold startup: Demo Mode modal appears AFTER ctOpen starts
                    // blocking, and ctOpen only succeeds once the modal is clicked.
                    modalAppeared.Set();
                    if (!modalDismissed.Wait(2000))
                    {
                        throw new TimeoutException("Concurrent Demo Mode watcher did not dismiss modal during blocking ctOpen.");
                    }
                }
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(
                native, runner, iniStore,
                startPollTimeout: TimeSpan.FromSeconds(5),
                demoModeHandler: handler))
            {
                var request = StartRequest(switchActiveProject: false);
                request.AcceptDemoMode = true;
                RuntimeStartResult started = adapter.StartRuntime(request);

                Assert.Equal(RuntimeStartOutcome.Started, started.Outcome);
                Assert.True(started.DemoModeAccepted);
                Assert.True(modalDismissed.IsSet);
            }
        }

        [Fact]
        public void StopTerminatesOwnedBackEndHostHelperWhileLeavingBaselineHelperUntouched()
        {
            RewriteIni(_projectDirectory);
            var runner = new FakeRuntimeProcessRunner();
            var iniStore = new FakeCitectIniStore(_iniPath);
            const int foreignHelperPid = 7001;
            const int ownedHelperPid = 7002;
            runner.AddLiveProcess(OwnedProcessIdentity.BackEndHostProcessName, foreignHelperPid);
            bool ownedHelperSpawned = false;

            Func<IReadOnlyList<RuntimeServerProcess>> helperProbe = delegate
            {
                var helpers = new List<RuntimeServerProcess>();
                if (runner.IsRunning(foreignHelperPid))
                {
                    helpers.Add(new RuntimeServerProcess { ProcessId = foreignHelperPid, ProcessName = OwnedProcessIdentity.BackEndHostProcessName });
                }

                if (ownedHelperSpawned && runner.IsRunning(ownedHelperPid))
                {
                    helpers.Add(new RuntimeServerProcess { ProcessId = ownedHelperPid, ProcessName = OwnedProcessIdentity.BackEndHostProcessName });
                }

                return helpers;
            };

            var native = new FakeNativeCtApi
            {
                OnCtOpen = delegate
                {
                    if (!ownedHelperSpawned)
                    {
                        ownedHelperSpawned = true;
                        runner.AddLiveProcess(OwnedProcessIdentity.BackEndHostProcessName, ownedHelperPid);
                    }
                }
            };

            using (CtApiRuntimeAdapter adapter = CreateAdapter(
                native, runner, iniStore, helperProcessProbe: helperProbe))
            {
                RuntimeStartResult started = adapter.StartRuntime(StartRequest(switchActiveProject: false));
                Assert.Equal(RuntimeStartOutcome.Started, started.Outcome);
                Assert.True(runner.IsRunning(ownedHelperPid));
                Assert.True(runner.IsRunning(foreignHelperPid));

                RuntimeStopResult stopped = adapter.StopRuntime(null);

                Assert.Equal(RuntimeStopOutcome.Stopped, stopped.Outcome);
                Assert.False(runner.IsRunning(ownedHelperPid), "Session-spawned BackEndHost must be stopped.");
                Assert.True(runner.IsRunning(foreignHelperPid), "Pre-existing baseline BackEndHost must stay untouched.");
            }
        }
    }
}
