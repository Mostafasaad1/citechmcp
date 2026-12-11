using System;
using System.IO;
using CitechMcp.Core.Logging;
using Xunit;

namespace CitechMcp.Tests
{
    public sealed class LoggerTests : IDisposable
    {
        private readonly string _tempDirectory;

        public LoggerTests()
        {
            _tempDirectory = Path.Combine(Path.GetTempPath(), "CitechMcpTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDirectory);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDirectory))
                {
                    Directory.Delete(_tempDirectory, true);
                }
            }
            catch
            {
                // Best-effort test cleanup only.
            }
        }

        [Fact]
        public void Logger_WritesDailyRollingFileAndMirrorsToStderrSink()
        {
            StringWriter stderr = new StringWriter();
            DateTime fixedNow = new DateTime(2026, 12, 11, 9, 30, 0);
            CitechMcpLogger logger = new CitechMcpLogger(_tempDirectory, stderr, delegate { return fixedNow; });

            logger.Info("foundation skeleton started");
            logger.Error("placeholder failure", new InvalidOperationException("boom"));

            string expectedFile = Path.Combine(_tempDirectory, "citechmcp-20261211.log");
            Assert.True(File.Exists(expectedFile), "Expected daily rolling log file: " + expectedFile);

            string fileText = File.ReadAllText(expectedFile);
            Assert.Contains("foundation skeleton started", fileText);
            Assert.Contains("placeholder failure", fileText);
            Assert.Contains("boom", fileText);

            string stderrText = stderr.ToString();
            Assert.Contains("foundation skeleton started", stderrText);
            Assert.Contains("placeholder failure", stderrText);
        }
    }
}
