using System;
using System.Diagnostics;
using System.IO;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    /// <summary>
    /// Real RTMP(S) streaming output backed by an ffmpeg subprocess. Raw RGBA frames are piped
    /// into ffmpeg's stdin and encoded to H.264/AAC before being pushed to the configured
    /// RTMP(S) URL. Honors the server's global bitrate/frame-rate output encoding settings.
    /// </summary>
    public sealed class FFmpegRtmpOutput : IOutput, IDisposable
    {
        private readonly string _rtmpUrl;
        private readonly int _videoBitrateKbps;
        private Process? _process;
        private Stream? _stdin;
        private readonly object _sync = new object();

        public string Name { get; }
        public bool IsRunning { get; private set; }

        public FFmpegRtmpOutput(string name, string rtmpUrl, int videoBitrateKbps)
        {
            Name = string.IsNullOrWhiteSpace(name) ? "RTMP Output" : name;
            _rtmpUrl = rtmpUrl ?? string.Empty;
            _videoBitrateKbps = videoBitrateKbps > 0 ? videoBitrateKbps : 2000;
        }

        public void Start(int width, int height, int fps)
        {
            lock (_sync)
            {
                if (IsRunning)
                    return;

                if (string.IsNullOrWhiteSpace(_rtmpUrl))
                    throw new InvalidOperationException("RTMP URL is not configured.");

                string ffmpegPath = FFmpegVideoEditor.FindFFmpegExecutable();
                if (string.IsNullOrEmpty(ffmpegPath))
                    throw new FileNotFoundException("A real FFmpeg build is required to stream to RTMP.");

                int safeFps = fps > 0 ? fps : 30;
                int bufSizeKbps = Math.Max(_videoBitrateKbps * 2, 1000);
                int gop = safeFps * 2;

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                psi.ArgumentList.Add("-y");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("rawvideo");
                psi.ArgumentList.Add("-pixel_format");
                psi.ArgumentList.Add("rgba");
                psi.ArgumentList.Add("-video_size");
                psi.ArgumentList.Add($"{width}x{height}");
                psi.ArgumentList.Add("-framerate");
                psi.ArgumentList.Add(safeFps.ToString());
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add("-");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("lavfi");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add("anullsrc=channel_layout=stereo:sample_rate=44100");
                psi.ArgumentList.Add("-c:v");
                psi.ArgumentList.Add("libx264");
                psi.ArgumentList.Add("-preset");
                psi.ArgumentList.Add("veryfast");
                psi.ArgumentList.Add("-pix_fmt");
                psi.ArgumentList.Add("yuv420p");
                psi.ArgumentList.Add("-b:v");
                psi.ArgumentList.Add($"{_videoBitrateKbps}k");
                psi.ArgumentList.Add("-maxrate");
                psi.ArgumentList.Add($"{_videoBitrateKbps}k");
                psi.ArgumentList.Add("-bufsize");
                psi.ArgumentList.Add($"{bufSizeKbps}k");
                psi.ArgumentList.Add("-g");
                psi.ArgumentList.Add(gop.ToString());
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("128k");
                psi.ArgumentList.Add("-shortest");
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("flv");
                psi.ArgumentList.Add(_rtmpUrl);

                _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _process.Exited += (_, __) => { IsRunning = false; };
                _process.Start();
                _process.BeginOutputReadLine();
                _process.BeginErrorReadLine();
                _stdin = _process.StandardInput.BaseStream;
                IsRunning = true;
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                IsRunning = false;

                try { _stdin?.Flush(); } catch { }
                try { _stdin?.Close(); } catch { }
                _stdin = null;

                if (_process != null)
                {
                    try
                    {
                        if (!_process.HasExited)
                        {
                            if (!_process.WaitForExit(2000))
                                _process.Kill(true);
                        }
                    }
                    catch { }

                    try { _process.Dispose(); } catch { }
                    _process = null;
                }
            }
        }

        public void SendFrame(ReadOnlyMemory<byte> rgbaFrame, int width, int height)
        {
            if (!IsRunning)
                return;

            var stdin = _stdin;
            if (stdin == null)
                return;

            try
            {
                stdin.Write(rgbaFrame.Span);
            }
            catch
            {
                // Broken pipe or process exited; mark not running so callers stop feeding frames.
                IsRunning = false;
            }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
