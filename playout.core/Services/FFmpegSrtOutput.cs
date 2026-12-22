using System;
using System.Diagnostics;
using System.IO;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    /// <summary>
    /// SRT (Secure Reliable Transport) streaming output backed by an ffmpeg subprocess.
    /// Raw RGBA frames are piped into ffmpeg's stdin and encoded to H.264/AAC before being
    /// pushed to the configured SRT URL. SRT is ideal for reliable internet streaming with
    /// adaptive bitrate control and congestion awareness.
    /// 
    /// SRT URL format: srt://server.com:4001?mode=publish&latency=1000
    /// </summary>
    public sealed class FFmpegSrtOutput : IOutput, IDisposable
    {
        private readonly string _srtUrl;
        private readonly int _videoBitrateKbps;
        private Process? _process;
        private Stream? _stdin;
        private readonly object _sync = new object();

        public string Name { get; }
        public bool IsRunning { get; private set; }

        public FFmpegSrtOutput(string name, string srtUrl, int videoBitrateKbps)
        {
            Name = string.IsNullOrWhiteSpace(name) ? "SRT Output" : name;
            _srtUrl = srtUrl ?? string.Empty;
            _videoBitrateKbps = videoBitrateKbps > 0 ? videoBitrateKbps : 2000;
        }

        public void Start(int width, int height, int fps)
        {
            lock (_sync)
            {
                if (IsRunning)
                    return;

                if (string.IsNullOrWhiteSpace(_srtUrl))
                    throw new InvalidOperationException("SRT URL is not configured.");

                string ffmpegPath = FFmpegVideoEditor.FindFFmpegExecutable();
                if (string.IsNullOrEmpty(ffmpegPath))
                    throw new FileNotFoundException("FFmpeg is required to stream to SRT.");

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

                // Input: raw RGBA from playout compositor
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

                // Audio: generate silent track (can be extended for actual audio)
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("lavfi");
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add("anullsrc=channel_layout=stereo:sample_rate=44100");

                // Video encoding: H.264 with adaptive bitrate control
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

                // Audio encoding: AAC
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("128k");
                psi.ArgumentList.Add("-shortest");

                // SRT output
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add("mpegts");
                psi.ArgumentList.Add(_srtUrl);

                _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _process.Exited += (_, __) => { IsRunning = false; };
                _process.Start();
                _process.BeginOutputReadLine();

                _stdin = _process.StandardInput.BaseStream;
                IsRunning = true;
            }
        }

        public void Stop()
        {
            lock (_sync)
            {
                if (!IsRunning)
                    return;

                try
                {
                    _stdin?.Dispose();
                    _stdin = null;
                }
                catch { }

                try
                {
                    _process?.Kill();
                }
                catch { }

                _process?.Dispose();
                _process = null;
                IsRunning = false;
            }
        }

        public void SendFrame(ReadOnlyMemory<byte> rgbaFrame, int width, int height)
        {
            if (!IsRunning || _stdin == null)
                return;

            int expectedSize = width * height * 4;
            if (rgbaFrame.Length != expectedSize)
            {
                Debug.WriteLine($"SRT: Frame size mismatch. Expected {expectedSize}, got {rgbaFrame.Length}");
                return;
            }

            try
            {
                lock (_sync)
                {
                    if (_stdin != null && _process?.HasExited == false)
                    {
                        _stdin.Write(rgbaFrame.Span);
                        _stdin.Flush();
                    }
                }
            }
            catch (IOException)
            {
                IsRunning = false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SRT: Error sending frame: {ex.Message}");
                IsRunning = false;
            }
        }

        public void Dispose()
        {
            Stop();
            _stdin?.Dispose();
            _process?.Dispose();
        }
    }
}
