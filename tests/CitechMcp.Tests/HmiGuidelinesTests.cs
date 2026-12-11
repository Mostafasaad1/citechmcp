using System;
using System.IO;
using CitechMcp.Core.Environment;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Ticket #16 audit tests for the <c>hmi-guidelines</c> resource:
    /// URI parsing rejects traversal-ish spellings (dot segments,
    /// separators, percent-encoded separators/dots, trailing-dot
    /// normalization tricks) while plain and percent-encoded-space
    /// names resolve; reads and listing are advertise-only-when-the-
    /// file-exists against a real temp user root.
    /// </summary>
    public sealed class HmiGuidelinesTests : IDisposable
    {
        private readonly string _root;
        private readonly string _userRoot;

        public HmiGuidelinesTests()
        {
            _root = Path.Combine(Path.GetTempPath(), "CitechMcpGuidelineUnitTests-" + Guid.NewGuid().ToString("N"));
            _userRoot = Path.Combine(_root, "User");
            Directory.CreateDirectory(Path.Combine(_userRoot, "ProjA"));
            Directory.CreateDirectory(Path.Combine(_userRoot, "ProjB"));
            File.WriteAllText(Path.Combine(_userRoot, "ProjA", "hmi-guidelines.md"), "# A guidelines\n");
            // A guidelines file one level above the user root: traversal
            // attempts must never reach it.
            File.WriteAllText(Path.Combine(_root, "hmi-guidelines.md"), "# secret\n");
            File.WriteAllText(Path.Combine(_userRoot, "hmi-guidelines.md"), "# user-root level\n");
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

        [Theory]
        [InlineData("citech://projects/ProjA/hmi-guidelines", "ProjA")]
        [InlineData("citech://projects/My%20Proj/hmi-guidelines", "My Proj")]
        public void ValidUrisParse(string uri, string expectedProject)
        {
            string projectName;
            Assert.True(HmiGuidelines.TryParseProjectName(uri, out projectName));
            Assert.Equal(expectedProject, projectName);
        }

        [Theory]
        [InlineData("citech://projects/../ProjA/hmi-guidelines")]
        [InlineData("citech://projects/..\\ProjA/hmi-guidelines")]
        [InlineData("citech://projects/%2e%2e%2fProjA/hmi-guidelines")]
        [InlineData("citech://projects/%2E%2E%5CProjA/hmi-guidelines")]
        [InlineData("citech://projects/%2e%2e/hmi-guidelines")]
        [InlineData("citech://projects/ProjA./hmi-guidelines")]
        [InlineData("citech://projects//hmi-guidelines")]
        [InlineData("citech://projects/ProjA/hmi-guidelines/extra")]
        [InlineData("citech://projects/ProjA/other")]
        [InlineData("https://projects/ProjA/hmi-guidelines")]
        [InlineData("")]
        [InlineData(null)]
        public void TraversalOrMalformedUrisAreRejected(string uri)
        {
            string projectName;
            Assert.False(HmiGuidelines.TryParseProjectName(uri, out projectName));
        }

        [Fact]
        public void ListingAdvertisesOnlyProjectsWithGuidelinesFile()
        {
            var listed = HmiGuidelines.ListProjectsWithGuidelines(_userRoot);

            Assert.Equal(new[] { "ProjA" }, listed);
        }

        [Fact]
        public void ReadReturnsContentOnlyForPresentFile()
        {
            string content;
            Assert.True(HmiGuidelines.TryReadGuidelines(_userRoot, "ProjA", out content));
            Assert.Equal("# A guidelines\n", content);

            Assert.False(HmiGuidelines.TryReadGuidelines(_userRoot, "ProjB", out content));
            Assert.Null(content);
        }

        [Theory]
        [InlineData("..")]
        [InlineData("../ProjA")]
        [InlineData("..\\ProjA")]
        [InlineData("ProjA.")]
        public void ReadRejectsTraversalProjectNames(string projectName)
        {
            string content;
            Assert.False(HmiGuidelines.TryReadGuidelines(_userRoot, projectName, out content));
        }
    }
}
