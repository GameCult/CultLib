using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace GameCult.Logging
{
    /// <summary>
    /// Appends timestamped log entries to a file on disk.
    /// </summary>
    public class FileLogger : ILogger
    {
        private static readonly object PathGatesLock = new();
        private static readonly Dictionary<string, WeakReference<object>> PathGates = new(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
        private static int _pruneThreshold = 64;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private const int MaxWriteAttempts = 10;

        private readonly string _fullPath;
        private readonly string? _directory;
        private readonly bool _enableDebug;
        private readonly object _gate;

        /// <summary>
        /// Initializes a new file-backed logger.
        /// </summary>
        /// <param name="logPath">The path to the log file to append to.</param>
        /// <param name="enableDebug">Whether <see cref="LogDebug"/> entries are written.</param>
        public FileLogger(string logPath = "server.log", bool enableDebug = false)
        {
            if (string.IsNullOrWhiteSpace(logPath))
            {
                throw new ArgumentException("Log path must be non-empty.", nameof(logPath));
            }

            _fullPath = Path.GetFullPath(logPath);
            _enableDebug = enableDebug;
            _directory = Path.GetDirectoryName(_fullPath);
            _gate = AcquireGate(_fullPath);
            EnsureParentDirectory();
        }

        private static object AcquireGate(string fullPath)
        {
            lock (PathGatesLock)
            {
                if (PathGates.TryGetValue(fullPath, out var existing) && existing.TryGetTarget(out var gate))
                {
                    return gate;
                }

                if (PathGates.Count >= _pruneThreshold)
                {
                    PruneDeadGates();
                }

                gate = new object();
                PathGates[fullPath] = new WeakReference<object>(gate);
                return gate;
            }
        }

        private static void PruneDeadGates()
        {
            List<string>? dead = null;
            foreach (var pair in PathGates)
            {
                if (!pair.Value.TryGetTarget(out _))
                {
                    dead ??= new List<string>();
                    dead.Add(pair.Key);
                }
            }

            if (dead != null)
            {
                foreach (var key in dead)
                {
                    PathGates.Remove(key);
                }
            }

            _pruneThreshold = Math.Max(64, PathGates.Count * 2);
        }

        private void EnsureParentDirectory()
        {
            if (!string.IsNullOrEmpty(_directory))
            {
                Directory.CreateDirectory(_directory);
            }
        }

        private void WriteLine(string line)
        {
            using var stream = new FileStream(
                _fullPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            using var writer = new StreamWriter(stream, Utf8NoBom);
            writer.Write(line);
        }

        private void Append(string level, string message)
        {
            var line = $"[{DateTimeOffset.UtcNow:O}] [{level}] {message}\n";
            lock (_gate)
            {
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        WriteLine(line);
                        break;
                    }
                    catch (DirectoryNotFoundException) when (attempt < MaxWriteAttempts)
                    {
                        EnsureParentDirectory();
                    }
                    catch (IOException) when (attempt < MaxWriteAttempts)
                    {
                        Thread.Sleep(10);
                    }
                }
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
