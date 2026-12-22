using NAudio.Wave;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace OPOP.Editor
{
    /// <summary>
    /// Extracts and analyzes audio directly from video files using FFmpeg.
    /// Provides real-time left/right channel level measurements.
    /// </summary>
    public class AudioLevelAnalyzer : IDisposable
    {
        private Process? _ffmpegProcess;
        private BinaryReader? _audioStream;
        private bool _isCapturing = false;
        private bool _isPaused = false;
        private double _currentPosition = 0;
        private string? _videoPath;
        private DateTime _lastUiEmitUtc = DateTime.MinValue;
        private static readonly TimeSpan EmitInterval = TimeSpan.FromMilliseconds(33);

        public event EventHandler<AudioLevelChangedEventArgs>? LevelsChanged;

        public bool IsCapturing => _isCapturing;

        public void Dispose()
        {
            StopCapture();
        }

        public AudioLevelAnalyzer()
        {
        }

        public void StartCapture(string videoPath, double startTimeSeconds = 0)
        {
            try
            {
                if (_isCapturing)
                    StopCapture();

                _videoPath = videoPath;
                _currentPosition = startTimeSeconds;
                _isPaused = false;
                _isCapturing = true;
                _lastUiEmitUtc = DateTime.MinValue;

                // Start FFmpeg to extract audio
                StartFFmpegAudioExtraction(startTimeSeconds);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Audio] Audio capture failed: {ex.Message}");
                _isCapturing = false;
            }
        }

        public void UpdatePosition(double timeSeconds)
        {
            _currentPosition = timeSeconds;
        }

        public void PauseCapture()
        {
            _isPaused = true;
        }

        public void ResumeCapture()
        {
            _isPaused = false;
        }

        public void PeekAudio(string videoPath, double timeSeconds)
        {
            // One-shot audio analysis at a specific position (for scrubbing/stopped playback)
            try
            {
                _ = Task.Run(() =>
                {
                    try
                    {
                        string? ffmpegPath = FindFFmpeg();
                        if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(ffmpegPath))
                            return;

                        // Read just a small chunk of audio at this position
                        string args = $"-v error -nostats -ss {timeSeconds:F2} -i \"{videoPath}\" -f s16le -acodec pcm_s16le -ac 2 -ar 44100 -t 0.05 pipe:1";

                        var psi = new ProcessStartInfo
                        {
                            FileName = ffmpegPath,
                            Arguments = args,
                            UseShellExecute = false,
                            RedirectStandardOutput = true,
                            RedirectStandardError = false,
                            CreateNoWindow = true
                        };

                        using (var process = Process.Start(psi))
                        {
                            if (process != null)
                            {
                                byte[] buffer = new byte[4096];
                                using (var stream = new BinaryReader(process.StandardOutput.BaseStream))
                                {
                                    int bytesRead = stream.Read(buffer, 0, buffer.Length);
                                    if (bytesRead > 0)
                                    {
                                        AnalyzeBuffer(buffer, bytesRead);
                                    }
                                }
                                process.WaitForExit(2000);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[Audio] PeekAudio failed: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Audio] PeekAudio scheduling failed: {ex.Message}");
            }
        }

        public void StopCapture()
        {
            _isCapturing = false;
            _isPaused = false;

            try
            {
                if (_ffmpegProcess != null)
                {
                    if (!_ffmpegProcess.HasExited)
                    {
                        _ffmpegProcess.Kill();
                        _ffmpegProcess.WaitForExit(2000);
                    }
                    _ffmpegProcess.Dispose();
                    _ffmpegProcess = null;
                }

                _audioStream?.Dispose();
                _audioStream = null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Audio] StopCapture cleanup error: {ex.Message}");
            }
        }

        private void StartFFmpegAudioExtraction(double startTimeSeconds)
        {
            try
            {
                // Find FFmpeg
                string? ffmpegPath = FindFFmpeg();
                if (string.IsNullOrEmpty(ffmpegPath) || !File.Exists(ffmpegPath))
                {
                    System.Diagnostics.Debug.WriteLine($"[Audio] FFmpeg not found or does not exist at: {ffmpegPath ?? "null"}");
                    _isCapturing = false;
                    return;
                }

                System.Diagnostics.Debug.WriteLine($"[Audio] Using FFmpeg: {ffmpegPath}");
                System.Diagnostics.Debug.WriteLine($"[Audio] Video file: {_videoPath}");
                System.Diagnostics.Debug.WriteLine($"[Audio] Start time: {startTimeSeconds}s");

                // FFmpeg command to extract PCM audio at 44.1kHz, 16-bit, stereo.
                // -re keeps read speed near real-time so meter updates stay in sync with playback.
                string args = $"-v error -nostats -re -ss {startTimeSeconds:F2} -i \"{_videoPath}\" -f s16le -acodec pcm_s16le -ac 2 -ar 44100 pipe:1";

                System.Diagnostics.Debug.WriteLine($"[Audio] FFmpeg command: {ffmpegPath} {args}");

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = args,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = false,
                    CreateNoWindow = true
                };

                _ffmpegProcess = new Process { StartInfo = psi };

                try
                {
                    bool started = _ffmpegProcess.Start();
                    System.Diagnostics.Debug.WriteLine($"[Audio] FFmpeg process started: {started}, PID: {_ffmpegProcess.Id}");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Audio] Failed to start process: {ex.Message}");
                    _isCapturing = false;
                    return;
                }

                // Start reading audio in a background task
                _ = Task.Run(() => ReadAndAnalyzeAudio());
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Audio] FFmpeg extraction setup failed: {ex.Message}\n{ex.StackTrace}");
                _isCapturing = false;
            }
        }

        private void ReadAndAnalyzeAudio()
        {
            try
            {
                System.Diagnostics.Debug.WriteLine("[Audio] ReadAndAnalyzeAudio started");

                if (_ffmpegProcess == null)
                {
                    System.Diagnostics.Debug.WriteLine("[Audio] FFmpeg process is null");
                    return;
                }

                if (_ffmpegProcess.HasExited)
                {
                    System.Diagnostics.Debug.WriteLine($"[Audio] FFmpeg process has already exited with code: {_ffmpegProcess.ExitCode}");
                    return;
                }

                if (_ffmpegProcess.StandardOutput.BaseStream == null)
                {
                    System.Diagnostics.Debug.WriteLine("[Audio] FFmpeg output stream is null");
                    return;
                }

                _audioStream = new BinaryReader(_ffmpegProcess.StandardOutput.BaseStream);

                System.Diagnostics.Debug.WriteLine("[Audio] Starting to read audio stream");

                // Read and analyze audio buffers
                byte[] buffer = new byte[4096]; // ~46ms at 44.1kHz stereo 16-bit
                int bytesRead = 0;
                int bufferCount = 0;
                int totalBytesRead = 0;

                while (_isCapturing)
                {
                    try
                    {
                        bytesRead = _audioStream.Read(buffer, 0, buffer.Length);
                        if (bytesRead <= 0)
                        {
                            System.Diagnostics.Debug.WriteLine($"[Audio] Read returned {bytesRead}, stream ended");
                            break;
                        }

                        totalBytesRead += bytesRead;
                        bufferCount++;

                        if (!_isPaused)
                        {
                            AnalyzeBuffer(buffer, bytesRead);
                        }
                    }
                    catch (IOException ioEx)
                    {
                        System.Diagnostics.Debug.WriteLine($"[Audio] IOException while reading stream: {ioEx.Message}");
                        break;
                    }
                }

                System.Diagnostics.Debug.WriteLine($"[Audio] Audio stream ended: {bufferCount} buffers read, total {totalBytesRead} bytes");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Audio] Audio analysis failed: {ex.Message}\n{ex.StackTrace}");
            }
            finally
            {
                _isCapturing = false;
            }
        }

        private void AnalyzeBuffer(byte[] buffer, int bytesRecorded)
        {
            if (bytesRecorded < 4)
            {
                return;
            }

            float maxLeft = 0f;
            float maxRight = 0f;

            // Process 16-bit PCM audio (2 bytes per sample, stereo = 4 bytes per sample pair)
            for (int i = 0; i < bytesRecorded - 3; i += 4)
            {
                short leftSample = (short)(buffer[i] | (buffer[i + 1] << 8));
                float leftNormalized = Math.Abs((int)leftSample) / 32768f;
                if (leftNormalized > maxLeft)
                    maxLeft = leftNormalized;

                short rightSample = (short)(buffer[i + 2] | (buffer[i + 3] << 8));
                float rightNormalized = Math.Abs((int)rightSample) / 32768f;
                if (rightNormalized > maxRight)
                    maxRight = rightNormalized;
            }

            float leftLevel = AmplitudeToDb(maxLeft);
            float rightLevel = AmplitudeToDb(maxRight);

            DateTime now = DateTime.UtcNow;
            if (now - _lastUiEmitUtc < EmitInterval)
                return;

            _lastUiEmitUtc = now;
            LevelsChanged?.Invoke(this, new AudioLevelChangedEventArgs(leftLevel, rightLevel));
        }

        private float AmplitudeToDb(float amplitude)
        {
            if (amplitude <= 0)
                return -100f;

            float db = 20f * (float)Math.Log10(amplitude);
            return Math.Max(-100f, Math.Min(0f, db));
        }

        private string? FindFFmpeg()
        {
            System.Diagnostics.Debug.WriteLine("[Audio] Searching for FFmpeg...");

            string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string projectDirectory = Path.GetFullPath(Path.Combine(baseDirectory, "..", "..", ".."));
            string workspaceRoot = Path.GetFullPath(Path.Combine(projectDirectory, ".."));

            string[] ffmpegPaths = new[]
            {

                // Workspace relative
                Path.Combine(workspaceRoot, "ffmpeg", "ffmpeg.exe"),
                Path.Combine(workspaceRoot, "ffmpeg", "bin", "ffmpeg.exe"),
                Path.Combine(workspaceRoot, "ffmpeg-master-latest-win64-gpl-shared", "bin", "ffmpeg.exe"),

                // Project relative
                Path.Combine(projectDirectory, "ffmpeg", "ffmpeg.exe"),
                Path.Combine(projectDirectory, "ffmpeg", "bin", "ffmpeg.exe"),

                // Output directory
                Path.Combine(baseDirectory, "ffmpeg.exe"),

                // Common installation paths
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin", "ffmpeg.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "ffmpeg", "bin", "ffmpeg.exe")
            };

            foreach (var path in ffmpegPaths)
            {
                try
                {
                    string fullPath = Path.GetFullPath(path);
                    System.Diagnostics.Debug.WriteLine($"[Audio] Checking path: {fullPath}");
                    if (File.Exists(fullPath))
                    {
                        System.Diagnostics.Debug.WriteLine($"[Audio] Found FFmpeg at: {fullPath}");
                        return fullPath;
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Audio] Error checking path: {ex.Message}");
                }
            }

            System.Diagnostics.Debug.WriteLine("[Audio] Searching PATH using 'where ffmpeg'...");
            try
            {
                using var result = Process.Start(new ProcessStartInfo
                {
                    FileName = "where",
                    Arguments = "ffmpeg",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    CreateNoWindow = true
                });

                if (result != null)
                {
                    string output = result.StandardOutput.ReadToEnd();
                    result.WaitForExit();

                    string[] lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length > 0)
                    {
                        string ffmpegPath = lines[0].Trim();
                        System.Diagnostics.Debug.WriteLine($"[Audio] Found FFmpeg in PATH: {ffmpegPath}");
                        return ffmpegPath;
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Audio] Error searching PATH: {ex.Message}");
            }

            System.Diagnostics.Debug.WriteLine("[Audio] FFmpeg not found in any location");
            return null;
        }
    }

    public class AudioLevelChangedEventArgs : EventArgs
    {
        public float LeftLevel { get; }
        public float RightLevel { get; }

        public AudioLevelChangedEventArgs(float leftLevel, float rightLevel)
        {
            LeftLevel = leftLevel;
            RightLevel = rightLevel;
        }
    }
}
