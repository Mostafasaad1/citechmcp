using System.IO;
using CitechMcp.Server;
using Xunit;

namespace CitechMcp.Tests
{
    /// <summary>
    /// Server CLI parsing (<c>Program.ParseArguments</c>, ticket #30):
    /// the <c>--allow-runtime-writes</c> Runtime Write Gate flag is
    /// parsed once (bare flag enables, explicit
    /// <c>=true</c>/<c>=false</c> honoured, invalid values are usage
    /// errors), defaults disabled when absent, composes with the
    /// pre-existing <c>--citect-home</c>/<c>--user-root</c> handling,
    /// unknown arguments still exit with the usage error, and
    /// <c>--help</c> documents the gate flag. The writer overload keeps
    /// these proofs off the real console. Offline only — no server
    /// transport is started.
    /// </summary>
    public sealed class ProgramArgumentTests
    {
        private static int Parse(string[] args, out string citectHome, out string userRoot, out bool allowRuntimeWrites, out string output)
        {
            var writer = new StringWriter();
            int result = Program.ParseArguments(args, out citectHome, out userRoot, out allowRuntimeWrites, writer);
            output = writer.ToString();
            return result;
        }

        [Fact]
        public void GateFlagAbsentDefaultsToDisabled()
        {
            int result = Parse(new string[0], out string home, out string userRoot, out bool allow, out string output);

            Assert.Equal(0, result);
            Assert.False(allow);
            Assert.Null(home);
            Assert.Null(userRoot);
            Assert.Equal(string.Empty, output);
        }

        [Fact]
        public void GateFlagPresentBareEnablesWrites()
        {
            int result = Parse(new[] { "--allow-runtime-writes" }, out _, out _, out bool allow, out _);

            Assert.Equal(0, result);
            Assert.True(allow);
        }

        [Fact]
        public void GateFlagExplicitValuesAreHonoured()
        {
            Assert.Equal(0, Parse(new[] { "--allow-runtime-writes=true" }, out _, out _, out bool enabled, out _));
            Assert.True(enabled);

            Assert.Equal(0, Parse(new[] { "--allow-runtime-writes=false" }, out _, out _, out bool disabled, out _));
            Assert.False(disabled);
        }

        [Fact]
        public void GateFlagInvalidBooleanValueIsUsageError()
        {
            int result = Parse(new[] { "--allow-runtime-writes=banana" }, out _, out _, out bool allow, out string output);

            Assert.Equal(Program.ExitUsageError, result);
            Assert.False(allow);
            Assert.Contains("--allow-runtime-writes", output);
        }

        [Fact]
        public void GateFlagComposesWithHomeAndUserRootOverrides()
        {
            int result = Parse(
                new[] { "--citect-home", "C:\\Citect", "--user-root=C:\\Users", "--allow-runtime-writes" },
                out string home, out string userRoot, out bool allow, out _);

            Assert.Equal(0, result);
            Assert.Equal("C:\\Citect", home);
            Assert.Equal("C:\\Users", userRoot);
            Assert.True(allow);
        }

        [Fact]
        public void UnknownArgumentStillErrorsWithUsage()
        {
            int result = Parse(new[] { "--bogus-flag" }, out _, out _, out bool allow, out string output);

            Assert.Equal(Program.ExitUsageError, result);
            Assert.False(allow);
            Assert.Contains("Unknown argument '--bogus-flag'", output);
            Assert.Contains("--allow-runtime-writes", output);
        }

        [Fact]
        public void UnknownArgumentAfterGateFlagStillErrors()
        {
            int result = Parse(new[] { "--allow-runtime-writes", "leftover" }, out _, out _, out _, out string output);

            Assert.Equal(Program.ExitUsageError, result);
            Assert.Contains("Unknown argument 'leftover'", output);
        }

        [Fact]
        public void MissingHomeValueStillErrors()
        {
            int result = Parse(new[] { "--citect-home" }, out _, out _, out _, out string output);

            Assert.Equal(Program.ExitUsageError, result);
            Assert.Contains("Missing value for --citect-home", output);
        }

        [Fact]
        public void HelpDocumentsTheGateFlag()
        {
            int result = Parse(new[] { "--help" }, out _, out _, out bool allow, out string output);

            Assert.Equal(Program.ExitHandled, result);
            Assert.False(allow);
            Assert.Contains("Usage:", output);
            Assert.Contains("--allow-runtime-writes", output);
            Assert.Contains("runtime_write_tag", output);
            Assert.Contains("runtime_call_cicode", output);
        }
    }
}
