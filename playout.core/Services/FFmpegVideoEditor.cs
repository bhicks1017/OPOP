using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    public class FFmpegVideoEditor : IVideoEditor
    {
        private readonly string? _ffmpegPath;
        private readonly string? _vlcPath;

        public FFmpegVideoEditor()
        {
            _ffmpegPath = FindFFmpeg();
            _vlcPath = FindVlc();

            if (string.IsNullOrEmpty(_ffmpegPath) && string.IsNullOrEmpty(_vlcPath))
                throw new FileNotFoundException(
                    "No working FFmpeg found. The bundled ffmpeg.exe is too small to be a real build. Install FFmpeg or keep VLC installed for trimming.");
        }

        /// <summary>
        /// Probe media duration in seconds using ffprobe when available, otherwise ffmpeg metadata.
        /// </summary>
        public static async Task<double?> GetDurationSecondsAsync(string inputPath)
        {
            if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
                return null;

            try
            {
                string? ffmpegPath = FindFFmpeg();
                if (string.IsNullOrEmpty(ffmpegPath))
                    return null;

                string? ffprobePath = Path.Combine(Path.GetDirectoryName(ffmpegPath) ?? string.Empty, "ffprobe.exe");
                if (!File.Exists(ffprobePath))
                    ffprobePath = FindInPath("ffprobe.exe");

                if (!string.IsNullOrEmpty(ffprobePath) && File.Exists(ffprobePath))
                {
                    var ffprobeOut = await RunProcessCaptureAsync(
                        ffprobePath,
                        new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", inputPath });

                    var firstLine = ffprobeOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (firstLine != null &&
                        double.TryParse(firstLine.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double probed) &&
                        probed > 0)
                    {
                        return probed;
                    }
                }

                // Fallback: parse Duration: HH:MM:SS.xx from ffmpeg -i stderr
                var ffmpegMeta = await RunProcessCaptureAsync(ffmpegPath, new[] { "-hide_banner", "-i", inputPath });
                var match = Regex.Match(ffmpegMeta, @"Duration:\s*(?<h>\d+):(?<m>\d+):(?<s>\d+(?:\.\d+)?)");
                if (match.Success)
                {
                    double hours = double.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
                    double minutes = double.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture);
                    double seconds = double.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture);
                    double total = hours * 3600 + minutes * 60 + seconds;
                    if (total > 0)
                        return total;
                }
            }
            catch
            {
                return null;
            }

            return null;
        }

        /// <summary>
        /// File extensions known to be unreliable or unsupported by WPF MediaElement on a
        /// clean Windows install (no built-in MPEG-1/2 Program Stream decoder, etc.).
        /// Files with these extensions are transcoded to an H.264/AAC .mp4 copy before
        /// being handed to the playback engine.
        /// </summary>
        private static readonly HashSet<string> IncompatiblePlaybackExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".mpg", ".mpeg", ".vob", ".dat", ".m2v", ".mp2", ".m2ts", ".mts"
        };

        public static bool IsKnownIncompatibleExtension(string filePath)
        {
            var ext = Path.GetExtension(filePath);
            return !string.IsNullOrEmpty(ext) && IncompatiblePlaybackExtensions.Contains(ext);
        }

        /// <summary>
        /// Phrases ffmpeg/ffprobe emit on stderr/stdout when the source media itself is
        /// damaged/truncated (e.g. from a failing drive), as opposed to a missing tool or
        /// an unsupported-but-intact format. Used to give users an accurate diagnosis
        /// instead of a generic "conversion failed" message.
        /// </summary>
        private static readonly string[] CorruptionIndicators =
        {
            "moov atom not found",
            "invalid data found when processing input",
            "error while decoding",
            "corrupt",
            "invalid nal",
            "truncated",
            "end of file",
            "could not find codec parameters",
            "header missing",
            "partial file"
        };

        /// <summary>
        /// Best-effort check of ffmpeg/ffprobe log output to determine whether a failure
        /// looks like damaged/corrupted source media rather than a missing tool, unsupported
        /// format, or other transient error.
        /// </summary>
        public static bool LooksLikeCorruptedMedia(string? toolOutput)
        {
            if (string.IsNullOrWhiteSpace(toolOutput))
                return false;

            foreach (var indicator in CorruptionIndicators)
            {
                if (toolOutput.Contains(indicator, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// If <paramref name="inputPath"/> has a file extension known to play unreliably in
        /// WPF MediaElement (e.g. .mpg), transcodes it to an H.264/AAC .mp4 copy using the
        /// bundled/system ffmpeg and returns the path to the compatible copy. If the file is
        /// already a compatible format, ffmpeg can't be found, or transcoding fails, the
        /// original path is returned unchanged so callers can fall back to prior behavior.
        /// A previously produced compatible copy is reused instead of re-transcoding.
        /// </summary>
        public static async Task<string> EnsurePlayableCopyAsync(string inputPath, Action<string>? statusCallback = null)
        {
            var (path, _) = await EnsurePlayableCopyWithDiagnosticsAsync(inputPath, statusCallback);
            return path;
        }

        /// <summary>
        /// Same as <see cref="EnsurePlayableCopyAsync(string, Action{string}?)"/> but also reports
        /// whether a failed conversion looked like damaged/corrupted source media (as opposed to
        /// a missing ffmpeg install or other failure).
        /// </summary>
        public static async Task<(string path, bool isLikelyCorrupted)> EnsurePlayableCopyWithDiagnosticsAsync(string inputPath, Action<string>? statusCallback = null)
        {
            bool isLikelyCorrupted = false;

            if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
                return (inputPath, isLikelyCorrupted);

            if (!IsKnownIncompatibleExtension(inputPath))
                return (inputPath, isLikelyCorrupted);

            string compatPath = Path.Combine(
                Path.GetDirectoryName(inputPath) ?? Path.GetTempPath(),
                Path.GetFileNameWithoutExtension(inputPath) + "_compat.mp4");

            // Reuse an existing compatible copy if it's already there and non-empty.
            if (File.Exists(compatPath) && new FileInfo(compatPath).Length > 64)
                return (compatPath, isLikelyCorrupted);

            string? ffmpegPath = FindFFmpeg();
            if (string.IsNullOrEmpty(ffmpegPath))
            {
                LogConversionDiagnostic($"EnsurePlayableCopy: ffmpeg not found; cannot convert '{inputPath}'.");
                return (inputPath, isLikelyCorrupted);
            }

            try
            {
                statusCallback?.Invoke($"Converting {Path.GetFileName(inputPath)} for playback compatibility...");

                var args = new[]
                {
                    "-y", "-i", inputPath,
                    "-vf", "format=yuv420p",
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "20",
                    "-c:a", "aac", "-b:a", "192k",
                    "-movflags", "+faststart",
                    "-map", "0:v:0?", "-map", "0:a:0?",
                    compatPath
                };

                string log = await RunProcessCaptureAsync(ffmpegPath, args, timeoutMs: 600000);

                if (File.Exists(compatPath) && new FileInfo(compatPath).Length > 64)
                    return (compatPath, isLikelyCorrupted);

                // ffmpeg ran and exited without throwing but produced no usable output -
                // check its log for signs the source file itself is damaged.
                isLikelyCorrupted = LooksLikeCorruptedMedia(log);
                LogConversionDiagnostic($"EnsurePlayableCopy: ffmpeg produced no usable output for '{inputPath}'. isLikelyCorrupted={isLikelyCorrupted}. ffmpeg output:{Environment.NewLine}{log}");
            }
            catch (Exception ex)
            {
                // Fall through and return the original path; playback will fail as before.
                isLikelyCorrupted = LooksLikeCorruptedMedia(ex.Message);
                LogConversionDiagnostic($"EnsurePlayableCopy: exception converting '{inputPath}': {ex}");
            }

            try { if (File.Exists(compatPath)) File.Delete(compatPath); } catch { }
            return (inputPath, isLikelyCorrupted);
        }

        private static readonly string ConversionLogPath = Path.Combine(Path.GetTempPath(), "opop-conversion.log");

        private static void LogConversionDiagnostic(string message)
        {
            try
            {
                File.AppendAllText(ConversionLogPath, $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }

        private static async Task<string> RunProcessCaptureAsync(string fileName, IEnumerable<string> args, int timeoutMs = 8000)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = new Process { StartInfo = psi };
            proc.Start();

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            var waitTask = proc.WaitForExitAsync();

            await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask, waitTask), Task.Delay(timeoutMs));
            if (!proc.HasExited)
            {
                try { proc.Kill(true); } catch { }
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            return string.IsNullOrWhiteSpace(stdout) ? stderr : stdout + Environment.NewLine + stderr;
        }

        private static bool IsRealFFmpeg(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length <= 0)
                    return false;

                // Modern FFmpeg "shared" builds ship a small ffmpeg.exe that dynamically links
                // to avcodec/avformat/etc DLLs, so file size alone is not a reliable signal.
                // Verify it actually runs and reports itself as ffmpeg.
                var psi = new ProcessStartInfo
                {
                    FileName = path,
                    ArgumentList = { "-version" },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return false;

                string output = proc.StandardOutput.ReadToEnd();
                string error = proc.StandardError.ReadToEnd();
                if (!proc.WaitForExit(5000))
                {
                    try { proc.Kill(true); } catch { }
                    return false;
                }

                var combined = output + error;
                return proc.ExitCode == 0 && combined.Contains("ffmpeg version", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static string FindFFmpeg()
        {
            foreach (var candidate in EnumerateFFmpegCandidates())
            {
                if (IsRealFFmpeg(candidate))
                    return candidate;
            }

            return string.Empty;
        }

        /// <summary>
        /// Public accessor so other services (e.g. RTMP streaming output) can locate the
        /// same verified ffmpeg executable used for trim/stretch operations.
        /// </summary>
        public static string FindFFmpegExecutable() => FindFFmpeg();

        private static IEnumerable<string> EnumerateFFmpegCandidates()
        {
            string? pathFfmpeg = FindInPath("ffmpeg.exe");
            if (!string.IsNullOrEmpty(pathFfmpeg))
                yield return pathFfmpeg;

            string[] extra =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin", "ffmpeg.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ffmpeg", "bin", "ffmpeg.exe"),
                @"C:\ffmpeg\bin\ffmpeg.exe",
                @"C:\ffmpeg\ffmpeg.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "ffmpeg.exe")
            };

            foreach (var extraPath in extra)
            {
                if (!string.IsNullOrEmpty(extraPath))
                    yield return extraPath;
            }

            DirectoryInfo? dir = null;
            try { dir = new DirectoryInfo(AppContext.BaseDirectory); } catch { }

            while (dir != null)
            {
                yield return Path.Combine(dir.FullName, "ffmpeg", "ffmpeg.exe");
                yield return Path.Combine(dir.FullName, "ffmpeg.exe");

                // Bundled "shared" build layout: ffmpeg/ffmpeg.exe/<pkg-name>/bin/ffmpeg.exe
                string ffmpegDir = Path.Combine(dir.FullName, "ffmpeg", "ffmpeg.exe");
                if (Directory.Exists(ffmpegDir))
                {
                    foreach (var subDir in SafeEnumerateDirectories(ffmpegDir))
                    {
                        yield return Path.Combine(subDir, "bin", "ffmpeg.exe");
                    }
                }

                dir = dir.Parent;
            }
        }

        private static IEnumerable<string> SafeEnumerateDirectories(string path)
        {
            try
            {
                return Directory.EnumerateDirectories(path);
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        private static string FindVlc()
        {
            string[] candidates =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC", "vlc.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "VideoLAN", "VLC", "vlc.exe"),
                @"C:\Program Files\VideoLAN\VLC\vlc.exe",
                @"C:\Program Files (x86)\VideoLAN\VLC\vlc.exe"
            };

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }

            string pathVlc = FindInPath("vlc.exe");
            return File.Exists(pathVlc) ? pathVlc : string.Empty;
        }

        private static string GetSolutionRoot()
        {
            try
            {
                var dir = new DirectoryInfo(AppContext.BaseDirectory);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "playout.slnx")) ||
                        File.Exists(Path.Combine(dir.FullName, "playout.sln")))
                    {
                        return dir.FullName;
                    }

                    dir = dir.Parent;
                }
            }
            catch { }
            return string.Empty;
        }

        private static string FindInPath(string exeName)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] paths = pathEnv.Split(Path.PathSeparator);

            foreach (string path in paths)
            {
                string fullPath = Path.Combine(path, exeName);
                if (File.Exists(fullPath))
                    return fullPath;
            }

            return string.Empty;
        }

        private async Task<string> RunToolAsync(string fileName, IEnumerable<string> args, string outputPath, int timeoutMs = 600000)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = new Process { StartInfo = psi };
            var log = new StringBuilder();
            proc.OutputDataReceived += (_, e) => { if (e.Data != null) log.AppendLine(e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (e.Data != null) log.AppendLine(e.Data); };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var completed = await Task.WhenAny(proc.WaitForExitAsync(), Task.Delay(timeoutMs));
            if (!proc.HasExited)
            {
                try { proc.Kill(true); } catch { }
                throw new Exception("Video tool timed out.\n" + log);
            }

            if (proc.ExitCode != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length < 64)
                throw new Exception("Failed to produce output file.\n" + log);

            return outputPath;
        }

        private Task<string> RunFFmpegAsync(IEnumerable<string> args, string outputPath)
        {
            if (string.IsNullOrEmpty(_ffmpegPath))
                throw new FileNotFoundException("A real FFmpeg build is required for this operation.");

            return RunToolAsync(_ffmpegPath, args, outputPath);
        }

        // Build output folder and filename based on your required structure
        private (string folder, string filePath) BuildOutputPath(string inputPath, string suffix)
        {
            string nameNoExt = SanitizeFileName(Path.GetFileNameWithoutExtension(inputPath));
            string ext = string.IsNullOrWhiteSpace(Path.GetExtension(inputPath)) ? ".mp4" : Path.GetExtension(inputPath);
            string fileName = $"{nameNoExt}_{suffix}{ext}";

            string[] folderCandidates =
            {
                Path.Combine(Path.GetDirectoryName(inputPath) ?? Path.GetTempPath(), nameNoExt),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OPOP", "clips", nameNoExt),
                Path.Combine(Path.GetTempPath(), "OPOP", nameNoExt),
                Path.Combine(Path.GetTempPath(), "OPOP", Guid.NewGuid().ToString("N"))
            };

            Exception? lastError = null;
            foreach (var folder in folderCandidates)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    string probe = Path.Combine(folder, ".write_test");
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                    return (folder, Path.Combine(folder, fileName));
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }

            throw new Exception("Could not create a writable output folder for the clipped file.", lastError);
        }

        private static string SanitizeFileName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');

            // Windows disallows file/folder names with trailing spaces or dots -
            // the OS silently strips them, which can make Directory.CreateDirectory
            // / File.WriteAllText target a different path than the one just created
            // (or fail outright), surfacing as "Could not create a writable output
            // folder" for source files like "Title .mp4" (trailing space before ext).
            name = name.Trim().TrimEnd('.', ' ');

            return string.IsNullOrWhiteSpace(name) ? "clip" : name;
        }

        // FRAME-ACCURATE RE-ENCODE TRIM
        public async Task<string> TrimAsync(string inputPath, double startSeconds, double durationSeconds)
        {
            if (startSeconds < 0)
                startSeconds = 0;
            if (durationSeconds <= 0)
                throw new ArgumentException("Duration must be greater than zero.");

            double endSeconds = startSeconds + durationSeconds;
            var (_, outFile) = BuildOutputPath(inputPath, $"trim_{startSeconds:F3}_{endSeconds:F3}");
            if (!string.Equals(Path.GetExtension(outFile), ".mp4", StringComparison.OrdinalIgnoreCase))
                outFile = Path.ChangeExtension(outFile, ".mp4");

            if (File.Exists(outFile))
                File.Delete(outFile);

            var attempts = new List<string[]>();
            string toolUsed = "";

            if (!string.IsNullOrEmpty(_ffmpegPath))
            {
                toolUsed = $"FFmpeg ({_ffmpegPath})";
                string start = startSeconds.ToString("F3", CultureInfo.InvariantCulture);
                string duration = durationSeconds.ToString("F3", CultureInfo.InvariantCulture);

                attempts.Add(new[]
                {
                    "-y", "-ss", start, "-i", inputPath, "-t", duration,
                    "-vf", "format=yuv420p",
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "20",
                    "-g", "60", "-keyint_min", "60",
                    "-c:a", "aac", "-b:a", "192k",
                    "-movflags", "+faststart",
                    "-map", "0:v:0?", "-map", "0:a:0?",
                    outFile
                });
                attempts.Add(new[]
                {
                    "-y", "-i", inputPath,
                    "-ss", start, "-t", duration,
                    "-vf", "format=yuv420p",
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "20",
                    "-g", "60", "-keyint_min", "60",
                    "-c:a", "aac", "-b:a", "192k",
                    "-movflags", "+faststart",
                    "-map", "0:v:0?", "-map", "0:a:0?",
                    outFile
                });
                attempts.Add(new[]
                {
                    "-y", "-ss", start, "-i", inputPath, "-t", duration,
                    "-c", "copy", "-avoid_negative_ts", "make_zero",
                    "-map", "0:v:0?", "-map", "0:a:0?",
                    outFile
                });
            }

            Exception? lastError = null;
            foreach (var args in attempts)
            {
                try
                {
                    return await RunFFmpegAsync(args, outFile);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    try { if (File.Exists(outFile)) File.Delete(outFile); } catch { }
                }
            }

            if (!string.IsNullOrEmpty(_vlcPath))
            {
                toolUsed = $"VLC ({_vlcPath})";
                try
                {
                    return await TrimWithVlcAsync(inputPath, startSeconds, endSeconds, outFile);
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
            }
            else
            {
                toolUsed = "VLC (not found)";
            }

            string errorMsg = $"Failed using {toolUsed}.";
            if (lastError != null)
                errorMsg += $"\n{lastError.Message}";

            if (LooksLikeCorruptedMedia(lastError?.Message))
                errorMsg = $"\"{Path.GetFileName(inputPath)}\" appears to be corrupted or truncated and could not be processed.\n{errorMsg}";

            throw new Exception(errorMsg);
        }

        private Task<string> TrimWithVlcAsync(string inputPath, double startSeconds, double endSeconds, string outFile)
        {
            if (string.IsNullOrEmpty(_vlcPath))
                throw new FileNotFoundException("VLC not found.");

            string dst = outFile.Replace("\\", "/");
            var args = new[]
            {
                "-I", "dummy",
                "--play-and-exit",
                "--no-video-title-show",
                $"--start-time={startSeconds.ToString("F3", CultureInfo.InvariantCulture)}",
                $"--stop-time={endSeconds.ToString("F3", CultureInfo.InvariantCulture)}",
                $"--sout=#standard{{access=file,mux=mp4,dst={dst}}}",
                inputPath,
                "vlc://quit"
            };

            return RunToolAsync(_vlcPath, args, outFile, timeoutMs: 600000);
        }

        // STRETCH / SCALE USING FFmpeg SCALE FILTER
        public async Task<string> StretchToFitAsync(string inputPath, int width, int height, bool preserveAspectRatio = true)
        {
            string scale = preserveAspectRatio
                ? $"scale={width}:{height}:force_original_aspect_ratio=decrease"
                : $"scale={width}:{height}";

            var (_, outFile) = BuildOutputPath(
                inputPath,
                $"stretch_{width}x{height}"
            );

            if (File.Exists(outFile))
                File.Delete(outFile);

            return await RunFFmpegAsync(new[]
            {
                "-y", "-i", inputPath,
                "-vf", scale,
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "23",
                "-c:a", "aac", "-b:a", "192k",
                outFile
            }, outFile);
        }

        public async Task<string> CropAndStretchAsync(
            string inputPath,
            int cropX,
            int cropY,
            int cropWidth,
            int cropHeight,
            int targetWidth,
            int targetHeight)
        {
            if (cropWidth <= 0 || cropHeight <= 0)
                throw new ArgumentException("Crop width/height must be greater than zero.");
            if (targetWidth <= 0 || targetHeight <= 0)
                throw new ArgumentException("Target width/height must be greater than zero.");

            var (_, outFile) = BuildOutputPath(
                inputPath,
                $"crop_{cropX}_{cropY}_{cropWidth}x{cropHeight}_to_{targetWidth}x{targetHeight}"
            );

            if (File.Exists(outFile))
                File.Delete(outFile);

            var filter = string.Format(
                CultureInfo.InvariantCulture,
                "crop={0}:{1}:{2}:{3},scale={4}:{5}",
                cropWidth,
                cropHeight,
                cropX,
                cropY,
                targetWidth,
                targetHeight);

            return await RunFFmpegAsync(new[]
            {
                "-y", "-i", inputPath,
                "-vf", filter,
                "-c:v", "libx264", "-preset", "veryfast", "-crf", "23",
                "-c:a", "aac", "-b:a", "192k",
                outFile
            }, outFile);
        }

        // CONCAT USING FFmpeg CONCAT DEMUXER (real concatenation)
        public async Task<string> ConcatAsync(string[] inputPaths)
        {
            if (inputPaths == null || inputPaths.Length == 0)
                throw new ArgumentException("No input files provided for concatenation.");

            string firstPath = inputPaths[0];

            var (folder, outFile) = BuildOutputPath(
                firstPath,
                "concat"
            );

            if (File.Exists(outFile))
                File.Delete(outFile);

            // Build concat list file in temp
            string listFile = Path.Combine(folder, "concat_list.txt");
            using (var sw = new StreamWriter(listFile))
            {
                foreach (var path in inputPaths)
                    sw.WriteLine($"file '{path.Replace("\\", "/")}'");
            }

            return await RunFFmpegAsync(new[]
            {
                "-y", "-f", "concat", "-safe", "0", "-i", listFile,
                "-c", "copy",
                outFile
            }, outFile);
        }
    }
}