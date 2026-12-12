using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CitechMcp.Core.Environment;
using CitechMcp.Core.Seams;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Resolver precedence tests through the injected seams (fake registry
    /// reader, fake environment reader, fake process probe, temp special
    /// folders): CLI &gt; environment &gt; registry / citect.ini &gt;
    /// standard &gt; not found. The real Windows Registry is never touched.
    /// </summary>
    public sealed class ResolverPrecedenceTests : IDisposable
    {
        private readonly string _root;
        private readonly FakeRegistryReader _registry = new FakeRegistryReader();
        private readonly Dictionary<string, string> _environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public ResolverPrecedenceTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpResolverTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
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
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        private string ProgramFilesX86
        {
            get { return Path.Combine(_root, "ProgramFilesX86"); }
        }

        private string ProgramData
        {
            get { return Path.Combine(_root, "ProgramData"); }
        }

        private CitectHostEnvironment CreateResolver(
            string cliCitectHome = null,
            string cliUserRoot = null,
            Func<string, bool> processProbe = null)
        {
            return new CitectHostEnvironment(
                cliCitectHome,
                cliUserRoot,
                delegate (string name)
                {
                    string value;
                    return _environment.TryGetValue(name, out value) ? value : null;
                },
                _registry,
                processProbe ?? delegate (string name) { return false; },
                ProgramFilesX86,
                ProgramData);
        }

        private string CreateStandardInstall()
        {
            string home = Path.Combine(ProgramFilesX86, "AVEVA", CitectHostEnvironment.ProductFolderName);
            Directory.CreateDirectory(home);
            string user = Path.Combine(ProgramData, "AVEVA", CitectHostEnvironment.ProductFolderName, "User");
            Directory.CreateDirectory(user);
            return home;
        }

        private string WriteCitectIni(string dataRoot, string userValue)
        {
            string configDir = Path.Combine(dataRoot, "Config");
            Directory.CreateDirectory(configDir);
            string iniPath = Path.Combine(configDir, "citect.ini");
            File.WriteAllText(iniPath, "[CTEDIT]\nBIN=" + Path.Combine(dataRoot, "Install", "Bin") + "\nUSER=" + userValue + "\nStarter=" + Path.Combine(dataRoot, "Starter") + "\n");
            return iniPath;
        }

        [Fact]
        public void CliOverridesBeatEnvironmentRegistryAndStandard()
        {
            CreateStandardInstall();
            _environment[CitectHostEnvironment.CitectHomeEnvironmentVariable] = @"C:\env\home";
            _environment[CitectHostEnvironment.UserRootEnvironmentVariable] = @"C:\env\User";
            _registry.Info.InstallLocation = @"D:\reg\home";
            _registry.Info.DefaultIniPath = WriteCitectIni(Path.Combine(_root, "DataRoot"), @"D:\reg\User");

            CitectHostEnvironment resolver = CreateResolver(@"C:\cli\home", @"C:\cli\User");

            ResolvedPath home = resolver.ResolveCitectHomePath();
            Assert.Equal(PathResolutionSource.CliOverride, home.Source);
            Assert.Equal("cli", home.Source.ToWireString());
            Assert.Equal(@"C:\cli\home", home.Path);

            ResolvedPath userRoot = resolver.ResolveUserRootPath();
            Assert.Equal(PathResolutionSource.CliOverride, userRoot.Source);
            Assert.Equal(@"C:\cli\User", userRoot.Path);
            Assert.Contains("--user-root", userRoot.SourceDetail);
        }

        [Fact]
        public void EnvironmentBeatsRegistryAndStandard()
        {
            CreateStandardInstall();
            _environment[CitectHostEnvironment.CitectHomeEnvironmentVariable] = @"C:\env\home";
            _environment[CitectHostEnvironment.UserRootEnvironmentVariable] = @"C:\env\User";
            _registry.Info.InstallLocation = @"D:\reg\home";

            CitectHostEnvironment resolver = CreateResolver();

            Assert.Equal(PathResolutionSource.EnvironmentVariable, resolver.ResolveCitectHomePath().Source);
            Assert.Equal(@"C:\env\home", resolver.ResolveCitectHomePath().Path);
            Assert.Equal("environment", resolver.ResolveCitectHomePath().Source.ToWireString());

            Assert.Equal(PathResolutionSource.EnvironmentVariable, resolver.ResolveUserRootPath().Source);
            Assert.Equal(@"C:\env\User", resolver.ResolveUserRootPath().Path);
        }

        [Fact]
        public void RegistryInstallLocationBeatsStandard_AndTrimsTrailingSeparator()
        {
            CreateStandardInstall();
            _registry.Info.InstallLocation = @"D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2\";
            _registry.Info.DisplayVersion = "8.20.0000";

            CitectHostEnvironment resolver = CreateResolver();

            ResolvedPath home = resolver.ResolveCitectHomePath();
            Assert.Equal(PathResolutionSource.Registry, home.Source);
            Assert.Equal("registry", home.Source.ToWireString());
            Assert.Equal(@"D:\Program Files (x86)\AVEVA\Citect SCADA 2018 R2", home.Path);
            Assert.Equal("8.20.0000", resolver.ResolveCitectVersion());
        }

        [Fact]
        public void RegistryBinFolderParentIsHomeFallback()
        {
            _registry.Info.BinFolder = Path.Combine(_root, "Install", "Bin") + Path.DirectorySeparatorChar;

            CitectHostEnvironment resolver = CreateResolver();

            ResolvedPath home = resolver.ResolveCitectHomePath();
            Assert.Equal(PathResolutionSource.Registry, home.Source);
            Assert.Equal(Path.Combine(_root, "Install"), home.Path);
        }

        [Fact]
        public void RegistryCitectIniUserBeatsDerivedAndStandard()
        {
            CreateStandardInstall();
            string dataRoot = Path.Combine(_root, "DataRoot");
            string iniUser = Path.Combine(_root, "Elsewhere", "User");
            _registry.Info.DefaultIniPath = WriteCitectIni(dataRoot, iniUser);

            CitectHostEnvironment resolver = CreateResolver();

            ResolvedPath userRoot = resolver.ResolveUserRootPath();
            Assert.Equal(PathResolutionSource.Registry, userRoot.Source);
            Assert.Equal(iniUser, userRoot.Path);
            Assert.Contains("[CTEDIT] USER", userRoot.SourceDetail);
        }

        [Fact]
        public void RegistryIniPathDerivesDataRootUserWhenIniHasNoUser()
        {
            string dataRoot = Path.Combine(_root, "DataRoot");
            _registry.Info.DefaultIniPath = Path.Combine(dataRoot, "Config", "citect.ini");

            CitectHostEnvironment resolver = CreateResolver();

            ResolvedPath userRoot = resolver.ResolveUserRootPath();
            Assert.Equal(PathResolutionSource.Registry, userRoot.Source);
            Assert.Equal(Path.Combine(dataRoot, "User"), userRoot.Path);
        }

        [Fact]
        public void StandardPathsUsedWhenRegistryIsEmpty()
        {
            string standardHome = CreateStandardInstall();

            CitectHostEnvironment resolver = CreateResolver();

            Assert.Equal(PathResolutionSource.Standard, resolver.ResolveCitectHomePath().Source);
            Assert.Equal("standard", resolver.ResolveCitectHomePath().Source.ToWireString());
            Assert.Equal(standardHome, resolver.ResolveCitectHomePath().Path);

            Assert.Equal(PathResolutionSource.Standard, resolver.ResolveUserRootPath().Source);
            Assert.Equal(Path.Combine(ProgramData, "AVEVA", CitectHostEnvironment.ProductFolderName, "User"), resolver.ResolveUserRootPath().Path);
        }

        [Fact]
        public void NotFoundWhenNoTierResolves()
        {
            CitectHostEnvironment resolver = CreateResolver();

            Assert.Equal(PathResolutionSource.NotFound, resolver.ResolveCitectHomePath().Source);
            Assert.Null(resolver.ResolveCitectHomePath().Path);
            Assert.Equal("not_found", resolver.ResolveCitectHomePath().Source.ToWireString());
            Assert.Equal(PathResolutionSource.NotFound, resolver.ResolveUserRootPath().Source);
            Assert.Null(resolver.ResolveUserRootPath().Path);
            Assert.Null(resolver.ResolveCitectHome());
            Assert.Null(resolver.ResolveUserRoot());
            Assert.Null(resolver.ResolveCitectVersion());
            Assert.Empty(resolver.DiscoverStarterProjects());
        }

        [Fact]
        public void VersionFallsBackToScadaInstallsKey()
        {
            _registry.Info.VersionKey = "8.20";

            CitectHostEnvironment resolver = CreateResolver();

            Assert.Equal("8.20", resolver.ResolveCitectVersion());
        }

        [Fact]
        public void StarterDiscoveryFindsArchivesBesideUserRoot()
        {
            string dataRoot = Path.Combine(_root, "Data");
            string userRoot = Path.Combine(dataRoot, "User");
            string starterDir = Path.Combine(dataRoot, "Starter");
            Directory.CreateDirectory(userRoot);
            Directory.CreateDirectory(starterDir);
            File.WriteAllText(Path.Combine(starterDir, "Tab_Style_1_HD1080_titlebar.ctz"), "x");
            File.WriteAllText(Path.Combine(starterDir, "SA_Style_1.ctz"), "x");
            File.WriteAllText(Path.Combine(dataRoot, "TopLevel.ctz"), "x");
            File.WriteAllText(Path.Combine(starterDir, "notes.txt"), "x");

            CitectHostEnvironment resolver = CreateResolver(null, userRoot);

            IReadOnlyList<StarterProject> starters = resolver.DiscoverStarterProjects();
            Assert.Equal(new[] { "SA_Style_1", "Tab_Style_1_HD1080_titlebar", "TopLevel" }, starters.Select(s => s.Name).ToArray());
            Assert.Contains(starters, s => s.FullPath.EndsWith("SA_Style_1.ctz", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void ProcessProbesUseInjectedProbe()
        {
            CitectHostEnvironment resolver = CreateResolver(
                processProbe: delegate (string name) { return name == "CitectIDE"; });

            Assert.True(resolver.IsCitectStudioRunning());
            Assert.False(resolver.IsGraphicsBuilderRunning());
            Assert.False(resolver.IsCitectRuntimeRunning());
        }

        [Fact]
        public void RuntimeProbeUsesCitect32ProcessName()
        {
            CitectHostEnvironment resolver = CreateResolver(
                processProbe: delegate (string name) { return name == "Citect32"; });

            Assert.True(resolver.IsCitectRuntimeRunning());
            Assert.False(resolver.IsCitectStudioRunning());
            Assert.False(resolver.IsGraphicsBuilderRunning());
        }

        [Fact]
        public void ResolveProjectDirectoryUsesUserRootAndRejectsTraversal()
        {
            string userRoot = Path.Combine(_root, "Data", "User");
            Directory.CreateDirectory(Path.Combine(userRoot, "ProjA"));

            CitectHostEnvironment resolver = CreateResolver(null, userRoot);

            Assert.Equal(Path.Combine(userRoot, "ProjA"), resolver.ResolveProjectDirectory("ProjA"));
            Assert.Null(resolver.ResolveProjectDirectory("Missing"));
            Assert.Null(resolver.ResolveProjectDirectory("../evil"));
            Assert.Null(resolver.ResolveProjectDirectory("a\\b"));
            Assert.Null(resolver.ResolveProjectDirectory(null));
        }

        private sealed class FakeRegistryReader : ICitectRegistryReader
        {
            public FakeRegistryReader()
            {
                Info = new CitectRegistryInfo();
            }

            public CitectRegistryInfo Info { get; }

            public CitectRegistryInfo GetCitectScadaInfo()
            {
                return Info;
            }
        }
    }
}
