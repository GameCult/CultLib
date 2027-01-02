using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GameCult.Hamr
{
    /// <summary>
    /// Probes and invokes <c>ffmpeg</c> to mux captured PNG frames into MP4 clips without
    /// stdout/stderr pipe-buffer deadlocks.
    /// </summary>
    public sealed class FfmpegFrameRecorder
    {
        private readonly int _timeoutMs;
        private readonly object _probeLock = new object();
        private volatile bool _probed;
        private volatile bool _isAvailable;

        /// <summary>True if <c>ffmpeg -version</c> succeeded when probed.</summary>
        public bool IsAvailable => _isAvailable;

        /// <summary>True once <c>ffmpeg</c> availability has been probed (at init or lazily via <see cref="EnsureProbed"/>).</summary>
        public bool HasProbed => _probed;

        /// <summary>
        /// Initializes a <see cref="FfmpegFrameRecorder"/> and optionally probes <c>ffmpeg</c> on PATH.
        /// When <paramref name="probeOnInit"/> is false, probing is deferred until <see cref="EnsureProbed"/> is called.
        /// </summary>
        public FfmpegFrameRecorder(bool probeOnInit = true, int timeoutMs = 30_000)
        {
            _timeoutMs = Math.Max(1000, timeoutMs);
            if (probeOnInit)
            {
                EnsureProbed();
            }
        }

        /// <summary>
        /// Probes <c>ffmpeg</c> availability on demand if it was not probed at construction time.
        /// </summary>
        public bool EnsureProbed()
        {
            if (!_probed)
            {
                lock (_probeLock)
                {
                    if (!_probed)
                    {
                        _isAvailable = ProbeAvailable();
                        _probed = true;
                    }
                }
            }
            return _isAvailable;
        }

        /// <summary>
        /// Checks whether <c>ffmpeg</c> can be launched cleanly on PATH.
        /// </summary>
        public static bool ProbeAvailable(int timeoutMs = 3000)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "ffmpeg",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-version");
                using var proc = new Process { StartInfo = psi };
                proc.OutputDataReceived += (_, _) => { };
                proc.ErrorDataReceived += (_, _) => { };
                if (!proc.Start())
                {
                    return false;
                }
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                if (!proc.WaitForExit(timeoutMs))
                {
                    TryKill(proc);
                    return false;
                }
                proc.WaitForExit();
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Builds the <see cref="ProcessStartInfo"/> used to invoke <c>ffmpeg</c> via <c>ArgumentList</c>.
        /// </summary>
        public static ProcessStartInfo BuildMuxStartInfo(string framesDir, double fps, string outClipPath)
        {
            double clampedFps = double.IsFinite(fps) ? Math.Clamp(fps, 1.0, 120.0) : 10.0;
            string fpsStr = clampedFps.ToString("0.###", CultureInfo.InvariantCulture);
            bool hasPercentInDir = !string.IsNullOrEmpty(framesDir) && framesDir.IndexOf('%') >= 0;
            string inputPattern = hasPercentInDir ? "f_%04d.png" : Path.Combine(framesDir, "f_%04d.png");
            string resolvedOutClipPath = hasPercentInDir ? Path.GetFullPath(outClipPath) : outClipPath;

            var psi = new ProcessStartInfo
            {
                FileName = "ffmpeg",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            if (hasPercentInDir)
            {
                psi.WorkingDirectory = Path.GetFullPath(framesDir);
            }
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("warning");
            psi.ArgumentList.Add("-framerate");
            psi.ArgumentList.Add(fpsStr);
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(inputPattern);
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("pad=ceil(iw/2)*2:ceil(ih/2)*2");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("libx264");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            psi.ArgumentList.Add("-crf");
            psi.ArgumentList.Add("26");
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
            psi.ArgumentList.Add(resolvedOutClipPath);
            return psi;
        }

        /// <summary>
        /// Encodes <c>f_%04d.png</c> frames inside <paramref name="framesDir"/> into an H.264 MP4 clip at
        /// <paramref name="outClipPath"/>. Returns <c>false</c> gracefully when <c>ffmpeg</c> is unavailable
        /// or no frames exist.
        /// </summary>
        public bool TryMuxFramesToMp4(string framesDir, double fps, string outClipPath, out string? error)
        {
            error = null;
            if (!EnsureProbed())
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

            string? outDir = Path.GetDirectoryName(outClipPath);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            string tmpClipPath = string.IsNullOrEmpty(outDir)
                ? Path.GetFileNameWithoutExtension(outClipPath) + ".tmp.mp4"
                : Path.Combine(outDir, Path.GetFileNameWithoutExtension(outClipPath) + ".tmp.mp4");

            var stderrBuffer = new StringBuilder(512);
            try
            {
                if (File.Exists(tmpClipPath))
                {
                    File.Delete(tmpClipPath);
                }

                using var proc = new Process
                {
                    StartInfo = BuildMuxStartInfo(framesDir, fps, tmpClipPath)
                };

                proc.OutputDataReceived += (_, _) => { };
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

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                if (!proc.WaitForExit(_timeoutMs))
                {
                    TryKill(proc);
                    TryDeleteFile(tmpClipPath);
                    error = $"ffmpeg timed out after {_timeoutMs}ms for '{outClipPath}'.";
                    return false;
                }

                // Parameterless WaitForExit ensures asynchronous stdout/stderr callbacks flush.
                proc.WaitForExit();

                if (proc.ExitCode != 0 || !File.Exists(tmpClipPath))
                {
                    TryDeleteFile(tmpClipPath);
                    string stderr = stderrBuffer.ToString().Trim();
                    error = string.IsNullOrEmpty(stderr)
                        ? $"ffmpeg exited with code {proc.ExitCode}."
                        : $"ffmpeg exited with code {proc.ExitCode}: {stderr}";
                    return false;
                }

                const int maxAttempts = 6;
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(outClipPath))
                        {
                            File.Replace(tmpClipPath, outClipPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                        }
                        else
                        {
                            try
                            {
                                File.Move(tmpClipPath, outClipPath);
                            }
                            catch (IOException) when (File.Exists(outClipPath))
                            {
                                File.Replace(tmpClipPath, outClipPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                            }
                        }
                        return true;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        if (attempt + 1 >= maxAttempts)
                        {
                            throw;
                        }
                        Thread.Sleep(10);
                    }
                }
            }
            catch (Exception ex)
            {
                TryDeleteFile(tmpClipPath);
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
                    proc.WaitForExit(1000);
                }
            }
            catch
            {
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }
}
