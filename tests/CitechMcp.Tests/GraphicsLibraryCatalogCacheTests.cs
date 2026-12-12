using System.Collections.Generic;
using CitechMcp.Core.Graphics;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Offline unit tests for <see cref="GraphicsLibraryCatalogCache"/>
    /// fingerprint eviction (Low #5 regression).
    /// </summary>
    public sealed class GraphicsLibraryCatalogCacheTests
    {
        [Fact]
        public void PutWithNewFingerprintEvictsSupersededFingerprintForSameProject()
        {
            var cache = new GraphicsLibraryCatalogCache();
            var first = new GraphicsLibraryCatalog
            {
                ProjectName = "MainProj",
                Fingerprint = "fp-old",
                Entries = new List<GraphicsCatalogEntry>(),
                ChainProjects = new List<string> { "MainProj" },
                Warnings = new List<string>()
            };
            string firstKey = GraphicsLibraryCatalogCache.KeyFor(first.ProjectName, first.Fingerprint);
            cache.Put(firstKey, first);
            Assert.Equal(1, cache.Count);
            Assert.Same(first, cache.TryGet(firstKey));

            var second = new GraphicsLibraryCatalog
            {
                ProjectName = "mainproj",
                Fingerprint = "fp-new",
                Entries = new List<GraphicsCatalogEntry>(),
                ChainProjects = new List<string> { "MainProj" },
                Warnings = new List<string>()
            };
            string secondKey = GraphicsLibraryCatalogCache.KeyFor(second.ProjectName, second.Fingerprint);
            cache.Put(secondKey, second);

            Assert.Equal(1, cache.Count);
            Assert.Null(cache.TryGet(firstKey));
            Assert.Same(second, cache.TryGet(secondKey));

            // A different Project's catalog is not evicted.
            var other = new GraphicsLibraryCatalog
            {
                ProjectName = "OtherProj",
                Fingerprint = "fp-other",
                Entries = new List<GraphicsCatalogEntry>(),
                ChainProjects = new List<string> { "OtherProj" },
                Warnings = new List<string>()
            };
            string otherKey = GraphicsLibraryCatalogCache.KeyFor(other.ProjectName, other.Fingerprint);
            cache.Put(otherKey, other);
            Assert.Equal(2, cache.Count);
            Assert.Same(second, cache.TryGet(secondKey));
            Assert.Same(other, cache.TryGet(otherKey));
        }
    }
}
