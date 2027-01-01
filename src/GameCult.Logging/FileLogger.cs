using System;
using System.IO;

namespace GameCult.Logging
{
    /// <summary>
    /// Appends timestamped log entries to a file on disk.
    /// </summary>
    public class FileLogger : ILogger
    {
        private readonly string _logPath;
        private readonly bool _enableDebug;
        private readonly object _gate = new();

        /// <summary>
        /// Initializes a new file-backed logger.
        /// </summary>
        /// <param name="logPath">The path to the log file to append to.</param>
        /// <param name="enableDebug">Whether <see cref="LogDebug"/> entries are written.</param>
        public FileLogger(string logPath = "server.log", bool enableDebug = false)
        {
            _logPath = logPath;
            _enableDebug = enableDebug;
            EnsureParentDirectory();
        }

        private void EnsureParentDirectory()
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(_logPath));
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        private void Append(string level, string message)
        {
            lock (_gate)
            {
                EnsureParentDirectory();
                File.AppendAllText(_logPath, $"[{DateTimeOffset.UtcNow:O}] [{level}] {message}\n");
            }
        }

        /// <inheritdoc />
        public void LogInfo(string message) => Append("INFO", message);

        /// <inheritdoc />
        public void LogWarning(string message) => Append("WARN", message);

        /// <inheritdoc />
        public void LogError(string message) => Append("ERROR", message);

        /// <inheritdoc />
        public void LogDebug(string message)
        {
            if (_enableDebug)
            {
                Append("DEBUG", message);
            }
        }
    }
}
