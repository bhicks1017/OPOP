using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using OPOP.Core.Interfaces;

namespace OPOP.NDI
{
    /// <summary>
    /// NDI sender implementation backed by the native NDI runtime DLL.
    /// Input frames are RGBA and are converted to BGRA before send.
    /// </summary>
    public class NDISender : IOutput, IOutputAudio
    {
        private const string NdiRuntimeDll = "Processing.NDI.Lib.x64.dll";
        private const long NdiSendTimecodeSynthesize = long.MaxValue;
        private const int FourCC_BGRA = ('B') | ('G' << 8) | ('R' << 16) | ('A' << 24);

        private readonly object _lock = new object();
        private readonly object _videoLock = new object();
        private readonly object _audioLock = new object();
        private IntPtr _senderInstance = IntPtr.Zero;
        private bool _runtimeAcquired;
        private byte[]? _bgraBuffer;
        private float[]? _audioBuffer;
        private IntPtr _videoNativeBuffer = IntPtr.Zero;
        private int _videoNativeBufferSize;
        private IntPtr _audioNativeBuffer = IntPtr.Zero;
        private int _audioNativeBufferSize;
        private int _width;
        private int _height;
        private int _fps;

        public string Name { get; }
        public bool IsRunning => _senderInstance != IntPtr.Zero;

        public NDISender(string name = "NDI Output")
        {
            Name = string.IsNullOrWhiteSpace(name) ? "NDI Output" : name.Trim();
        }

        public void Start(int width, int height, int fps)
        {
            lock (_lock)
            {
                if (IsRunning)
                    return;

                _width = Math.Max(1, width);
                _height = Math.Max(1, height);
                _fps = Math.Max(1, fps);

                if (!NdiRuntimeLoader.TryEnsureLoaded(out var loadErr))
                    throw new InvalidOperationException(loadErr ?? "NDI runtime not available.");

                if (!NdiRuntimeContext.TryAcquire(out var runtimeError))
                    throw new InvalidOperationException(runtimeError ?? "NDI initialization failed.");

                _runtimeAcquired = true;

                var createSettings = new NDIlib_send_create_t
                {
                    p_ndi_name = Marshal.StringToHGlobalAnsi(Name),
                    p_groups = IntPtr.Zero,
                    clock_video = true,
                    // Audio timing is already paced in real time by our own audio pump
                    // (ffmpeg -re). Letting NDI also clock/block on audio here caused it
                    // to contend with video pacing and produced choppy/popping/repeating
                    // audio over the network even though local playback stayed smooth.
                    clock_audio = false
                };

                try
                {
                    _senderInstance = NativeMethods.NDIlib_send_create(ref createSettings);
                }
                finally
                {
                    if (createSettings.p_ndi_name != IntPtr.Zero)
                        Marshal.FreeHGlobal(createSettings.p_ndi_name);
                }

                if (_senderInstance == IntPtr.Zero)
                {
                    CleanupUnsafe();
                    throw new InvalidOperationException("Failed to create NDI sender instance.");
                }
            }
        }

        public void Stop()
        {
            lock (_lock)
            lock (_videoLock)
            lock (_audioLock)
            {
                CleanupUnsafe();
            }
        }

        public void SendFrame(ReadOnlyMemory<byte> rgbaFrame, int width, int height)
        {
            lock (_videoLock)
            {
                if (!IsRunning)
                    return;

                if (width <= 0 || height <= 0)
                    return;

                var expectedLong = (long)width * height * 4;
                if (expectedLong <= 0 || expectedLong > int.MaxValue)
                    return;

                var expected = (int)expectedLong;
                if (rgbaFrame.Length < expected)
                    return;

                _width = width;
                _height = height;

                if (_bgraBuffer == null || _bgraBuffer.Length != expected)
                    _bgraBuffer = new byte[expected];

                var src = rgbaFrame.Span;
                var dst = _bgraBuffer.AsSpan();
                for (int i = 0; i < expected; i += 4)
                {
                    dst[i + 0] = src[i + 2]; // B
                    dst[i + 1] = src[i + 1]; // G
                    dst[i + 2] = src[i + 0]; // R
                    dst[i + 3] = src[i + 3]; // A
                }

                EnsureVideoNativeBufferCapacity(expected);
                Marshal.Copy(_bgraBuffer, 0, _videoNativeBuffer, expected);

                var frame = new NDIlib_video_frame_v2_t
                {
                    xres = width,
                    yres = height,
                    FourCC = FourCC_BGRA,
                    frame_rate_N = _fps * 1000,
                    frame_rate_D = 1000,
                    picture_aspect_ratio = width / (float)height,
                    frame_format_type = 1,
                    timecode = NdiSendTimecodeSynthesize,
                    p_data = _videoNativeBuffer,
                    line_stride_in_bytes = width * 4,
                    p_metadata = IntPtr.Zero,
                    timestamp = 0
                };

                NativeMethods.NDIlib_send_send_video_v2(_senderInstance, ref frame);
            }
        }

        public void SendAudioFrame(ReadOnlyMemory<float> audioSamples, int channels, int sampleRate)
        {
            lock (_audioLock)
            {
                if (!IsRunning)
                {
                    LogAudio("SendAudioFrame called but IsRunning=false");
                    return;
                }

                if (channels <= 0 || sampleRate <= 0 || audioSamples.IsEmpty)
                {
                    LogAudio($"SendAudioFrame rejected: channels={channels}, sampleRate={sampleRate}, empty={audioSamples.IsEmpty}");
                    return;
                }

                if (audioSamples.Length % channels != 0)
                {
                    LogAudio($"SendAudioFrame: samples length {audioSamples.Length} not divisible by channels {channels}");
                    return;
                }

                var samplesPerChannel = audioSamples.Length / channels;
                LogAudio($"SendAudioFrame: {samplesPerChannel} samples/ch, {channels} ch, {sampleRate} Hz, total samples={audioSamples.Length}");

                if (_audioBuffer == null || _audioBuffer.Length != audioSamples.Length)
                    _audioBuffer = new float[audioSamples.Length];

                var src = audioSamples.Span;
                var dst = _audioBuffer.AsSpan();

                for (int sampleIndex = 0; sampleIndex < samplesPerChannel; sampleIndex++)
                {
                    var srcBase = sampleIndex * channels;
                    for (int channelIndex = 0; channelIndex < channels; channelIndex++)
                    {
                        var dstIndex = channelIndex * samplesPerChannel + sampleIndex;
                        dst[dstIndex] = src[srcBase + channelIndex];
                    }
                }

                var audioBytes = checked(_audioBuffer.Length * sizeof(float));
                EnsureAudioNativeBufferCapacity(audioBytes);
                Marshal.Copy(_audioBuffer, 0, _audioNativeBuffer, _audioBuffer.Length);

                try
                {
                    var frame = new NDIlib_audio_frame_v2_t
                    {
                        sample_rate = sampleRate,
                        no_channels = channels,
                        no_samples = samplesPerChannel,
                        timecode = NdiSendTimecodeSynthesize,
                        p_data = _audioNativeBuffer,
                        channel_stride_in_bytes = samplesPerChannel * sizeof(float),
                        p_metadata = IntPtr.Zero,
                        timestamp = 0
                    };

                    NativeMethods.NDIlib_send_send_audio_v2(_senderInstance, ref frame);
                    LogAudio($"Audio frame sent successfully");
                }
                catch (Exception ex)
                {
                    LogAudio($"SendAudioFrame exception: {ex.Message}");
                }
            }
        }

        public void Dispose()
        {
            lock (_lock)
            lock (_videoLock)
            lock (_audioLock)
            {
                CleanupUnsafe();
            }
        }

        private void LogAudio(string message)
        {
            try
            {
                var logPath = Path.Combine(Path.GetTempPath(), "OPOP", "ndi-audio.log");
                var logDir = Path.GetDirectoryName(logPath);
                if (logDir != null && !Directory.Exists(logDir))
                    Directory.CreateDirectory(logDir);

                File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}\n");
            }
            catch { }
        }

        private void CleanupUnsafe()
        {
            if (_senderInstance != IntPtr.Zero)
            {
                try { NativeMethods.NDIlib_send_destroy(_senderInstance); } catch { }
                _senderInstance = IntPtr.Zero;
            }

            if (_videoNativeBuffer != IntPtr.Zero)
            {
                try { Marshal.FreeHGlobal(_videoNativeBuffer); } catch { }
                _videoNativeBuffer = IntPtr.Zero;
                _videoNativeBufferSize = 0;
            }

            if (_audioNativeBuffer != IntPtr.Zero)
            {
                try { Marshal.FreeHGlobal(_audioNativeBuffer); } catch { }
                _audioNativeBuffer = IntPtr.Zero;
                _audioNativeBufferSize = 0;
            }

            _bgraBuffer = null;
            _audioBuffer = null;

            if (_runtimeAcquired)
            {
                _runtimeAcquired = false;
                NdiRuntimeContext.Release();
            }
        }

        private void EnsureVideoNativeBufferCapacity(int requiredBytes)
        {
            if (requiredBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(requiredBytes));

            if (_videoNativeBuffer != IntPtr.Zero && _videoNativeBufferSize >= requiredBytes)
                return;

            if (_videoNativeBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_videoNativeBuffer);
                _videoNativeBuffer = IntPtr.Zero;
                _videoNativeBufferSize = 0;
            }

            _videoNativeBuffer = Marshal.AllocHGlobal(requiredBytes);
            _videoNativeBufferSize = requiredBytes;
        }

        private void EnsureAudioNativeBufferCapacity(int requiredBytes)
        {
            if (requiredBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(requiredBytes));

            if (_audioNativeBuffer != IntPtr.Zero && _audioNativeBufferSize >= requiredBytes)
                return;

            if (_audioNativeBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_audioNativeBuffer);
                _audioNativeBuffer = IntPtr.Zero;
                _audioNativeBufferSize = 0;
            }

            _audioNativeBuffer = Marshal.AllocHGlobal(requiredBytes);
            _audioNativeBufferSize = requiredBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NDIlib_send_create_t
        {
            public IntPtr p_ndi_name;
            public IntPtr p_groups;
            [MarshalAs(UnmanagedType.I1)] public bool clock_video;
            [MarshalAs(UnmanagedType.I1)] public bool clock_audio;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NDIlib_video_frame_v2_t
        {
            public int xres;
            public int yres;
            public int FourCC;
            public int frame_rate_N;
            public int frame_rate_D;
            public float picture_aspect_ratio;
            public int frame_format_type;
            public long timecode;
            public IntPtr p_data;
            public int line_stride_in_bytes;
            public IntPtr p_metadata;
            public long timestamp;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NDIlib_audio_frame_v2_t
        {
            public int sample_rate;
            public int no_channels;
            public int no_samples;
            public long timecode;
            public IntPtr p_data;
            public int channel_stride_in_bytes;
            public IntPtr p_metadata;
            public long timestamp;
        }

        private static class NativeMethods
        {
            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_send_create")]
            public static extern IntPtr NDIlib_send_create(ref NDIlib_send_create_t p_create_settings);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_send_destroy")]
            public static extern void NDIlib_send_destroy(IntPtr p_instance);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_send_send_video_v2")]
            public static extern void NDIlib_send_send_video_v2(IntPtr p_instance, ref NDIlib_video_frame_v2_t p_video_data);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_send_send_audio_v2")]
            public static extern void NDIlib_send_send_audio_v2(IntPtr p_instance, ref NDIlib_audio_frame_v2_t p_audio_data);
        }
    }
}
