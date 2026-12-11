using System;
using CitechMcp.Core.Logging;
using Microsoft.Extensions.Logging;

namespace CitechMcp.Server
{
    /// <summary>
    /// Bridges the MCP SDK's <see cref="ILoggerFactory"/> to the Core daily
    /// logger, so SDK diagnostics land on stderr / the rolling log file and
    /// never on stdout (which carries only protocol frames).
    /// </summary>
    internal sealed class SdkLoggerFactory : ILoggerFactory
    {
        private readonly ICitechMcpLogger _logger;

        public SdkLoggerFactory(ICitechMcpLogger logger)
        {
            _logger = logger;
        }

        public void AddProvider(ILoggerProvider provider)
        {
            // Providers are not needed: the factory bridges directly to the Core logger.
        }

        public ILogger CreateLogger(string categoryName)
        {
            return new SdkLogger(_logger, categoryName ?? string.Empty);
        }

        public void Dispose()
        {
        }

        private sealed class SdkLogger : ILogger
        {
            private readonly ICitechMcpLogger _logger;
            private readonly string _categoryName;

            public SdkLogger(ICitechMcpLogger logger, string categoryName)
            {
                _logger = logger;
                _categoryName = categoryName;
            }

            public IDisposable BeginScope<TState>(TState state)
            {
                return NullScope.Instance;
            }

            public bool IsEnabled(LogLevel logLevel)
            {
                return true;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                if (_logger == null)
                {
                    return;
                }

                string message;
                try
                {
                    message = formatter != null ? formatter(state, exception) : (state == null ? string.Empty : state.ToString());
                }
                catch
                {
                    message = state == null ? string.Empty : state.ToString();
                }

                string line = "[" + _categoryName + "] " + (message ?? string.Empty);
                switch (logLevel)
                {
                    case LogLevel.Warning:
                        _logger.Warning(line);
                        break;
                    case LogLevel.Error:
                    case LogLevel.Critical:
                        _logger.Error(line, exception);
                        break;
                    default:
                        _logger.Info(line);
                        break;
                }
            }

            private sealed class NullScope : IDisposable
            {
                public static readonly NullScope Instance = new NullScope();

                public void Dispose()
                {
                }
            }
        }
    }
}
