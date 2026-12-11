using System;
using System.IO;
using System.Text;

namespace CitechMcp.Core.Logging
{
    /// <summary>
    /// Daily rolling file logger. Writes one file per day named
    /// <c>citechmcp-YYYYMMDD.log</c> under
    /// <c>%LOCALAPPDATA%\CitechMcp\logs\</c> by default, and mirrors each
    /// line to an optional stderr sink (a <see cref="TextWriter"/> supplied
    /// by the Server host, typically <see cref="Console.Error"/>).
    /// Logging failures never throw into callers.
    /// </summary>
    public sealed class CitechMcpLogger : ICitechMcpLogger
    {
        private readonly object _gate = new object();
        private readonly string _logDirectory;
        private readonly TextWriter _stderrSink;
        private readonly Func<DateTime> _clock;

        public CitechMcpLogger(string logDirectory, TextWriter stderrSink = null, Func<DateTime> clock = null)
        {
            if (string.IsNullOrWhiteSpace(logDirectory))
            {
                throw new ArgumentException("Log directory is required.", nameof(logDirectory));
            }

            _logDirectory = logDirectory;
            _stderrSink = stderrSink;
            _clock = clock ?? delegate { return DateTime.Now; };
        }

        public static string DefaultLogDirectory
        {
            get
            {
                string localAppData = global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData);
                return Path.Combine(localAppData, "CitechMcp", "logs");
            }
        }

        public static CitechMcpLogger CreateDefault(TextWriter stderrSink)
        {
            return new CitechMcpLogger(DefaultLogDirectory, stderrSink);
        }

        public string GetLogFilePath(DateTime timestamp)
        {
            return Path.Combine(_logDirectory, "citechmcp-" + timestamp.ToString("yyyyMMdd") + ".log");
        }

        public void Info(string message)
        {
            Write("INFO", message, null);
        }

        public void Warning(string message)
        {
            Write("WARN", message, null);
        }

        public void Error(string message, Exception exception = null)
        {
            Write("ERROR", message, exception);
        }

        private void Write(string level, string message, Exception exception)
        {
            DateTime now = _clock();
            string line = now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + level + "] " + (message ?? string.Empty);
            if (exception != null)
            {
                line += " | " + exception.GetType().Name + ": " + exception.Message;
            }

            lock (_gate)
            {
                try
                {
                    Directory.CreateDirectory(_logDirectory);
                    File.AppendAllText(GetLogFilePath(now), line + global::System.Environment.NewLine, Encoding.UTF8);
                }
                catch
                {
                    // A logging failure must never crash tool dispatch.
                }

                if (_stderrSink != null)
                {
                    try
                    {
                        _stderrSink.WriteLine(line);
                        _stderrSink.Flush();
                    }
                    catch
                    {
                        // A logging failure must never crash tool dispatch.
                    }
                }
            }
        }
    }
}
