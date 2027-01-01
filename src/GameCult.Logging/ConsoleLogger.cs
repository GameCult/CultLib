using System;

namespace GameCult.Logging
{
    /// <summary>
    /// Writes log messages to the process console.
    /// </summary>
    public class ConsoleLogger : ILogger
    {
        private static readonly object ConsoleGate = new();
        private readonly bool _enableDebug;

        /// <summary>
        /// Initializes a new console logger.
        /// </summary>
        /// <param name="enableDebug">Whether <see cref="LogDebug"/> entries are written (also suppressed when <c>NODEV</c> is set).</param>
        public ConsoleLogger(bool enableDebug = true)
        {
            _enableDebug = enableDebug;
        }

        private static void WriteColored(ConsoleColor color, string line)
        {
            lock (ConsoleGate)
            {
                var prev = Console.ForegroundColor;
                try
                {
                    Console.ForegroundColor = color;
                    Console.WriteLine(line);
                }
                finally
                {
                    if (Enum.IsDefined(typeof(ConsoleColor), prev))
                    {
                        Console.ForegroundColor = prev;
                    }
                    else
                    {
                        Console.ResetColor();
                    }
                }
            }
        }

        /// <inheritdoc />
        public void LogInfo(string message)
        {
            lock (ConsoleGate)
            {
                Console.WriteLine($"[INFO] {message}");
            }
        }

        /// <inheritdoc />
        public void LogWarning(string message) => WriteColored(ConsoleColor.Yellow, $"[WARN] {message}");

        /// <inheritdoc />
        public void LogError(string message) => WriteColored(ConsoleColor.Red, $"[ERROR] {message}");

        /// <inheritdoc />
        public void LogDebug(string message)
        {
            if (_enableDebug && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NODEV")))
            {
                lock (ConsoleGate)
                {
                    Console.WriteLine($"[DEBUG] {message}");
                }
            }
        }
    }
}
