using System;
using System.IO;
using System.Text;
using CitechMcp.Core.Seams;
using CitechMcp.Core.Tools;
using CitechMcp.Server.Runtime;
using CitechMcp.Tests.Fakes;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #37 offline proofs for the shared Core <c>citect.ini</c> seam:
    /// <see cref="FileCitectIniStore"/> atomic writes, the
    /// <c>--user-root</c> / <c>CITECHMCP_USER_ROOT</c>-isolated
    /// <see cref="CitectIniPathResolver"/>, the UTF-8 BOM-safe
    /// <see cref="CitectIniCodec"/>, and <see cref="ToolContext.CitectIniStore"/>
    /// wiring (constructor default, test injection, and production
    /// composition). Everything runs against temp directories only; the
    /// registry tier is always injected (or short-circuited by a CLI/env
    /// override), so no real Citect file or registry entry is ever touched.
    /// </summary>
    public sealed class CitectIniStoreTests : IDisposable
    {
        private readonly string _root;

        public CitectIniStoreTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpIniStoreTests-" + Guid.NewGuid().ToString("N"));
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
            catch (Exception)
            {
                // Best-effort temp cleanup.
            }
        }

        private static bool BytesEqual(byte[] left, byte[] right)
        {
            return left != null && right != null && left.Length == right.Length
                && System.Linq.Enumerable.SequenceEqual(left, right);
        }

        private string WriteIni(string directory, byte[] bytes)
        {
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "citect.ini");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private static byte[] BomBytes(string text)
        {
            byte[] textBytes = Encoding.UTF8.GetBytes(text);
            var result = new byte[3 + textBytes.Length];
            result[0] = 0xEF;
            result[1] = 0xBB;
            result[2] = 0xBF;
            Buffer.BlockCopy(textBytes, 0, result, 3, textBytes.Length);
            return result;
        }

        // ------------------------------------------------------------------
        // FileCitectIniStore
        // ------------------------------------------------------------------

        [Fact]
        public void FileStoreAtomicWriteCreatesNewFileAndRoundtripsWithoutTempLeftovers()
        {
            string directory = Path.Combine(_root, "atomic-new");
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, "citect.ini");
            byte[] bytes = Encoding.Default.GetBytes("[CtEdit]\r\nRUN=C:\\Demo\r\n");
            var store = new FileCitectIniStore(delegate { return target; });

            store.WriteAllBytesAtomic(target, bytes);

            Assert.True(store.Exists(target));
            Assert.True(BytesEqual(bytes, File.ReadAllBytes(target)));
            Assert.True(BytesEqual(bytes, store.ReadAllBytes(target)));
            Assert.Equal(target, store.ResolveIniPath());
            Assert.Empty(Directory.GetFiles(directory, "*.citechmcp-tmp-*"));
        }

        [Fact]
        public void FileStoreAtomicWriteReplacesExistingFileWithoutTempLeftovers()
        {
            string directory = Path.Combine(_root, "atomic-replace");
            byte[] original = Encoding.Default.GetBytes("[CtEdit]\r\nRUN=C:\\Old\r\n");
            string target = WriteIni(directory, original);
            byte[] replacement = Encoding.Default.GetBytes("[CtEdit]\r\nRUN=C:\\New\r\n");
            var store = new FileCitectIniStore(delegate { return target; });

            store.WriteAllBytesAtomic(target, replacement);

            Assert.True(BytesEqual(replacement, File.ReadAllBytes(target)));
            Assert.Empty(Directory.GetFiles(directory, "*.citechmcp-tmp-*"));
        }

        [Fact]
        public void FileStoreExistsReturnsFalseForNullWhitespaceAndMissingPaths()
        {
            var store = new FileCitectIniStore(delegate { return null; });

            Assert.False(store.Exists(null));
            Assert.False(store.Exists(string.Empty));
            Assert.False(store.Exists("   "));
            Assert.False(store.Exists(Path.Combine(_root, "missing", "citect.ini")));
            Assert.Null(store.ResolveIniPath());
        }

        [Fact]
        public void FileStoreWithNullResolverResolvesToNull()
        {
            var store = new FileCitectIniStore((Func<string>)null);

            Assert.Null(store.ResolveIniPath());
        }

        // ------------------------------------------------------------------
        // CitectIniPathResolver (--user-root / CITECHMCP_USER_ROOT isolation)
        // ------------------------------------------------------------------

        [Fact]
        public void ResolverCliOverrideUsesSiblingIniNotRegistry()
        {
            string overrideRoot = Path.Combine(_root, "override-cli");
            string siblingIni = WriteIni(Path.Combine(overrideRoot, "Config"), new byte[] { 1 });
            string registryIni = WriteIni(Path.Combine(_root, "registry-cli", "Config"), new byte[] { 2 });
            var host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(overrideRoot, "User"),
                UserRootSource = PathResolutionSource.CliOverride
            };

            string resolved = CitectIniPathResolver.ResolveDefaultIniPath(
                host, delegate { return registryIni; });

            Assert.Equal(siblingIni, resolved);
        }

        [Fact]
        public void ResolverEnvironmentOverrideMissingSiblingReturnsNullNotRegistry()
        {
            string overrideRoot = Path.Combine(_root, "override-env");
            Directory.CreateDirectory(Path.Combine(overrideRoot, "User"));
            // Deliberately NO <overrideRoot>\Config\citect.ini sibling.
            string registryIni = WriteIni(Path.Combine(_root, "registry-env", "Config"), new byte[] { 2 });
            var host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(overrideRoot, "User"),
                UserRootSource = PathResolutionSource.EnvironmentVariable
            };

            string resolved = CitectIniPathResolver.ResolveDefaultIniPath(
                host, delegate { return registryIni; });

            Assert.Null(resolved);
        }

        [Fact]
        public void ResolverRegistryUsedWhenNoOverride()
        {
            string registryIni = WriteIni(Path.Combine(_root, "registry-plain"), new byte[] { 3 });
            var host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(_root, "plain", "User"),
                UserRootSource = PathResolutionSource.Registry
            };

            string resolved = CitectIniPathResolver.ResolveDefaultIniPath(
                host, delegate { return registryIni; });

            Assert.Equal(registryIni, resolved);
        }

        [Fact]
        public void ResolverFallsBackToSiblingWhenRegistryIniMissingAndNoOverride()
        {
            string dataRoot = Path.Combine(_root, "plain-sibling");
            string siblingIni = WriteIni(Path.Combine(dataRoot, "Config"), new byte[] { 4 });
            string missingRegistryIni = Path.Combine(_root, "no-such-registry", "citect.ini");
            var host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(dataRoot, "User"),
                UserRootSource = PathResolutionSource.Registry
            };

            string resolved = CitectIniPathResolver.ResolveDefaultIniPath(
                host, delegate { return missingRegistryIni; });

            Assert.Equal(siblingIni, resolved);
        }

        [Fact]
        public void SiblingIniPathDerivationAndBlankHandling()
        {
            string userRoot = Path.Combine(_root, "data", "User");
            string expected = Path.Combine(_root, "data", "Config", "citect.ini");

            Assert.Equal(expected, CitectIniPathResolver.SiblingIniPath(userRoot));
            Assert.Equal(expected, CitectIniPathResolver.SiblingIniPath(userRoot + Path.DirectorySeparatorChar));
            Assert.Null(CitectIniPathResolver.SiblingIniPath(null));
            Assert.Null(CitectIniPathResolver.SiblingIniPath(string.Empty));
            Assert.Null(CitectIniPathResolver.SiblingIniPath("   "));
        }

        [Fact]
        public void FileStoreWithCliOverrideHostResolvesSiblingIniNotRegistry()
        {
            string overrideRoot = Path.Combine(_root, "store-cli");
            byte[] iniBytes = Encoding.Default.GetBytes("[CtEdit]\r\nRUN=C:\\Demo\r\n");
            string siblingIni = WriteIni(Path.Combine(overrideRoot, "Config"), iniBytes);
            string registryIni = WriteIni(Path.Combine(_root, "store-registry-cli", "Config"), new byte[] { 9 });
            var host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(overrideRoot, "User"),
                UserRootSource = PathResolutionSource.CliOverride
            };

            // Host-only production ctor: the CLI override short-circuits
            // before the registry tier, so this never reads the real registry.
            var productionStore = new FileCitectIniStore(host);
            Assert.Equal(siblingIni, productionStore.ResolveIniPath());
            Assert.True(productionStore.Exists(siblingIni));
            Assert.True(BytesEqual(iniBytes, productionStore.ReadAllBytes(siblingIni)));

            // Injectable-registry ctor: same isolation with a fake registry ini.
            var injectingStore = new FileCitectIniStore(host, delegate { return registryIni; });
            Assert.Equal(siblingIni, injectingStore.ResolveIniPath());
        }

        // ------------------------------------------------------------------
        // CitectIniCodec (UTF-8 BOM round-trip)
        // ------------------------------------------------------------------

        [Fact]
        public void CodecDecodeStripsUtf8BomSoFirstSectionHeaderParses()
        {
            byte[] bomBytes = BomBytes("[CtEdit]\r\nRUN=C:\\Demo\r\n");

            string decoded = CitectIniCodec.DecodeIniBytes(bomBytes);

            Assert.StartsWith("[CtEdit]", decoded);
            Assert.Equal('[', decoded[0]);
            Assert.Equal("[CtEdit]\r\nRUN=C:\\Demo\r\n", decoded);
            Assert.True(CitectIniCodec.HasUtf8Bom(bomBytes));
        }

        [Fact]
        public void CodecEncodePreservesUtf8BomByteForByteAndRoundtrips()
        {
            byte[] original = BomBytes("[CtEdit]\r\nRUN=C:\\Old\r\n");
            string newText = "[CtEdit]\r\nRUN=C:\\New caf\u00E9\r\n";

            byte[] encoded = CitectIniCodec.EncodeIniBytes(newText, original);

            Assert.True(encoded.Length > 3);
            Assert.Equal(0xEF, encoded[0]);
            Assert.Equal(0xBB, encoded[1]);
            Assert.Equal(0xBF, encoded[2]);
            Assert.Equal(newText, CitectIniCodec.DecodeIniBytes(encoded));
        }

        [Fact]
        public void CodecNonBomRoundTripUsesDefaultEncodingWithoutAddingBom()
        {
            string text = "[CtEdit]\r\nRUN=C:\\Demo\r\n";
            byte[] original = Encoding.Default.GetBytes(text);

            byte[] encoded = CitectIniCodec.EncodeIniBytes(text, original);

            Assert.True(BytesEqual(original, encoded));
            Assert.False(CitectIniCodec.HasUtf8Bom(encoded));
            Assert.Equal(text, CitectIniCodec.DecodeIniBytes(encoded));
        }

        [Fact]
        public void CodecEncodeNullTextWithNonBomBytesReturnsEmptyWithoutThrowing()
        {
            byte[] nonBomBytes = Encoding.Default.GetBytes("[CtEdit]\r\nRUN=C:\\Demo\r\n");

            byte[] encoded = CitectIniCodec.EncodeIniBytes(null, nonBomBytes);

            Assert.NotNull(encoded);
            Assert.Empty(encoded);
        }

        [Fact]
        public void CodecDecodeNullAndEmptyReturnEmptyAndHasUtf8BomGuardsShortInputs()
        {
            Assert.Equal(string.Empty, CitectIniCodec.DecodeIniBytes(null));
            Assert.Equal(string.Empty, CitectIniCodec.DecodeIniBytes(new byte[0]));
            Assert.False(CitectIniCodec.HasUtf8Bom(null));
            Assert.False(CitectIniCodec.HasUtf8Bom(new byte[0]));
            Assert.False(CitectIniCodec.HasUtf8Bom(new byte[] { 0xEF, 0xBB }));
            Assert.False(CitectIniCodec.HasUtf8Bom(Encoding.Default.GetBytes("[CtEdit]")));
            Assert.True(CitectIniCodec.HasUtf8Bom(new byte[] { 0xEF, 0xBB, 0xBF }));
        }

        // ------------------------------------------------------------------
        // ToolContext wiring + adapter options seam
        // ------------------------------------------------------------------

        [Fact]
        public void ToolContextDefaultsToFileStoreResolvingCliIsolatedSiblingIni()
        {
            string overrideRoot = Path.Combine(_root, "ctx-cli");
            string siblingIni = WriteIni(Path.Combine(overrideRoot, "Config"), new byte[] { 5 });
            var host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(overrideRoot, "User"),
                UserRootSource = PathResolutionSource.CliOverride
            };

            var context = new ToolContext(host, null, null);

            Assert.NotNull(context.CitectIniStore);
            Assert.IsType<FileCitectIniStore>(context.CitectIniStore);
            Assert.Equal(siblingIni, context.CitectIniStore.ResolveIniPath());
        }

        [Fact]
        public void ToolContextWithNullHostDefaultsCleanlyWithoutResolving()
        {
            var context = new ToolContext(null, null, null);

            Assert.NotNull(context.CitectIniStore);
            Assert.IsType<FileCitectIniStore>(context.CitectIniStore);
            Assert.Null(context.CitectIniStore.ResolveIniPath());
        }

        [Fact]
        public void ToolContextCitectIniStoreIsSettableForTestInjection()
        {
            string iniPath = WriteIni(Path.Combine(_root, "injectable", "Config"), new byte[] { 6 });
            var fake = new FakeCitectIniStore(iniPath);
            var context = new ToolContext(new FakeCitectHostEnvironment(), null, null);

            context.CitectIniStore = fake;

            Assert.Same(fake, context.CitectIniStore);
            Assert.Equal(iniPath, context.CitectIniStore.ResolveIniPath());
        }

        [Fact]
        public void ProductionCompositionWiresFileStoreOnToolContext()
        {
            string overrideRoot = Path.Combine(_root, "composition-cli");
            string siblingIni = WriteIni(Path.Combine(overrideRoot, "Config"), new byte[] { 7 });
            var host = new FakeCitectHostEnvironment
            {
                UserRoot = Path.Combine(overrideRoot, "User"),
                UserRootSource = PathResolutionSource.CliOverride
            };

            ToolContext context = CitechMcp.Server.ProductionComposition.CreateToolContext(
                host, new FakeGraphicsBuilderBridge(), null);

            Assert.NotNull(context.CitectIniStore);
            Assert.IsType<FileCitectIniStore>(context.CitectIniStore);
            Assert.Equal(siblingIni, context.CitectIniStore.ResolveIniPath());
            Assert.NotNull(context.RuntimeBridge);
        }

        [Fact]
        public void RuntimeLifecycleOptionsIniStoreAcceptsSharedCoreSeam()
        {
            string iniPath = WriteIni(Path.Combine(_root, "options", "Config"), new byte[] { 8 });
            var fake = new FakeCitectIniStore(iniPath);
            var options = new RuntimeLifecycleOptions { IniStore = fake };

            Assert.Same(fake, options.IniStore);
            Assert.IsAssignableFrom<ICitectIniStore>(options.IniStore);
        }
    }
}
