using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace GameCult.Hamr
{
    /// <summary>
    /// Probes and invokes <c>ffmpeg</c> to mux captured PNG frames into MP4 clips without
    /// stdout/stderr pipe-buffer deadlocks.
    /// </summary>
    public sealed class FfmpegFrameRecorder
    {
        private readonly int _timeoutMs;

        /// <summary>True if <c>ffmpeg -version</c> succeeded when this recorder was initialized.</summary>
        public bool IsAvailable { get; }

        /// <summary>
        /// Initializes a <see cref="FfmpegFrameRecorder"/> and optionally probes <c>ffmpeg</c> on PATH.
        /// </summary>
        public FfmpegFrameRecorder(bool probeOnInit = true, int timeoutMs = 30_000)
        {
            _timeoutMs = Math.Max(1000, timeoutMs);
            IsAvailable = probeOnInit && ProbeAvailable();
        }

        /// <summary>
        /// Checks whether <c>ffmpeg</c> can be launched cleanly on PATH.
        /// </summary>
        public static bool ProbeAvailable(int timeoutMs = 3000)
        {
            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "ffmpeg",
                        Arguments = "-version",
                        UseShellExecute = false,
                        RedirectStandardOutput = false,
                        RedirectStandardError = false,
                        CreateNoWindow = true
                    }
                };
                if (!proc.Start())
                {
                    return false;
                }
                if (!proc.WaitForExit(timeoutMs))
                {
                    TryKill(proc);
                    return false;
                }
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Encodes <c>f_%04d.png</c> frames inside <paramref name="framesDir"/> into an H.264 MP4 clip at
        /// <paramref name="outClipPath"/>. Returns <c>false</c> gracefully when <c>ffmpeg</c> is unavailable
        /// or no frames exist.
        /// </summary>
        public bool TryMuxFramesToMp4(string framesDir, double fps, string outClipPath, out string? error)
        {
            error = null;
            if (!IsAvailable)
            {
                return false;
            }
            if (string.IsNullOrWhiteSpace(framesDir) || !Directory.Exists(framesDir))
            {
                error = "Frames directory does not exist.";
                return false;
            }
            string firstFrame = Path.Combine(framesDir, "f_0000.png");
            if (!File.Exists(firstFrame))
            {
                return false;
            }

            double clampedFps = double.IsFinite(fps) ? Math.Clamp(fps, 1.0, 120.0) : 10.0;
            string fpsStr = clampedFps.ToString("0.###", CultureInfo.InvariantCulture);
            string inputPattern = Path.Combine(framesDir, "f_%04d.png");
            string? outDir = Path.GetDirectoryName(outClipPath);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            var stderrBuffer = new StringBuilder(512);
            try
            {
                using var proc = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "ffmpeg",
                        Arguments = $"-y -loglevel warning -framerate {fpsStr} -i \"{inputPattern}\" -c:v libx264 -pix_fmt yuv420p -crf 26 -movflags +faststart \"{outClipPath}\"",
                        UseShellExecute = false,
                        // Never redirect both stdout and stderr synchronously; leave stdout unredirected
                        // and drain stderr asynchronously to prevent pipe-buffer deadlocks.
                        RedirectStandardOutput = false,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    }
                };

                proc.ErrorDataReceived += (_, args) =>
                {
                    if (args.Data != null && stderrBuffer.Length < 4096)
                    {
                        stderrBuffer.AppendLine(args.Data);
                    }
                };

                if (!proc.Start())
                {
                    error = "Failed to start ffmpeg process.";
                    return false;
                }

                proc.BeginErrorReadLine();
                if (!proc.WaitForExit(_timeoutMs))
                {
                    TryKill(proc);
                    error = $"ffmpeg timed out after {_timeoutMs}ms for '{outClipPath}'.";
                    return false;
                }

                // Parameterless WaitForExit ensures asynchronous ErrorDataReceived callbacks flush.
                proc.WaitForExit();

                if (proc.ExitCode != 0 || !File.Exists(outClipPath))
                {
                    string stderr = stderrBuffer.ToString().Trim();
                    error = string.IsNullOrEmpty(stderr)
                        ? $"ffmpeg exited with code {proc.ExitCode}."
                        : $"ffmpeg exited with code {proc.ExitCode}: {stderr}";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void TryKill(Process proc)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill();
                }
            }
            catch
            {
            }
        }
    }
}
