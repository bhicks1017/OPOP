using System;
using System.Runtime.InteropServices;

namespace OPOP.NDI
{
    internal sealed class NDIInputReceiver : IDisposable
    {
        private const string NdiRuntimeDll = "Processing.NDI.Lib.x64.dll";

        private IntPtr _receiverInstance = IntPtr.Zero;
        private bool _runtimeAcquired;
        private NDIlib_video_frame_v2_t _lastVideoFrame;
        private bool _hasVideoFrame;
        private readonly object _captureLock = new object();

        public string? LastError { get; private set; }

        public bool IsConnected => _receiverInstance != IntPtr.Zero;

        public bool Connect(string sourceName)
        {
            lock (_captureLock)
            {
                return ConnectUnsafe(sourceName);
            }
        }

        private bool ConnectUnsafe(string sourceName)
        {
            LastError = null;
            if (string.IsNullOrWhiteSpace(sourceName))
            {
                LastError = "NDI source name is required.";
                return false;
            }

            Disconnect();

            try
            {
                // Ensure the NDI native runtime DLL is loadable. This will try PATH and common install folders.
                if (!NdiRuntimeLoader.TryEnsureLoaded(out var loaderErr))
                {
                    LastError = loaderErr ?? "NDI runtime not available.";
                    return false;
                }

                // Initialize the NDI runtime. Provide helpful diagnostic on failure.
                if (!AcquireRuntime(out var runtimeError))
                {
                    LastError = runtimeError;
                    return false;
                }

                var recvCreate = new NDIlib_recv_create_v3_t
                {
                    source_to_connect_to = default,
                    color_format = 1, // BGRX/BGRA
                    // Request highest-quality/full-bandwidth video from NDI sender.
                    // Using lowest/proxy bandwidth can yield low-res frames (e.g. 640x360),
                    // which then look pixelated when scaled to 1080 output.
                    bandwidth = 100,
                    allow_video_fields = false,
                    p_ndi_recv_name = Marshal.StringToHGlobalAnsi("OPOP NDI Receiver")
                };

                try
                {
                    _receiverInstance = NativeMethods.NDIlib_recv_create_v3(ref recvCreate);
                }
                finally
                {
                    Marshal.FreeHGlobal(recvCreate.p_ndi_recv_name);
                }
                if (_receiverInstance == IntPtr.Zero)
                {
                    LastError = "Failed to create NDI receiver.";
                    Disconnect();
                    return false;
                }

                var source = new NDIlib_source_t
                {
                    p_ndi_name = Marshal.StringToHGlobalAnsi(sourceName.Trim()),
                    p_url_address = IntPtr.Zero
                };

                try
                {
                    NativeMethods.NDIlib_recv_connect(_receiverInstance, ref source);
                }
                catch (Exception ex)
                {
                    LastError = $"NDIlib_recv_connect failed: {ex.GetType().Name}: {ex.Message}";
                    Disconnect();
                    return false;
                }
                finally
                {
                    try { Marshal.FreeHGlobal(source.p_ndi_name); } catch { }
                }

                LastError = $"Connected to NDI source '{sourceName}'.";
                return true;
            }
            catch (DllNotFoundException ex)
            {
                LastError = $"NDI runtime missing: {ex.Message}";
                Disconnect();
                return false;
            }
            catch (EntryPointNotFoundException ex)
            {
                LastError = $"NDI API mismatch (entry point missing): {ex.Message}";
                Disconnect();
                return false;
            }
            catch (Exception ex)
            {
                LastError = $"NDI connect error: {ex.GetType().Name}: {ex.Message}";
                Disconnect();
                return false;
            }
        }

        public bool TryCaptureBgraFrame(out IntPtr data, out int width, out int height, out int stride)
        {
            data = IntPtr.Zero;
            width = 0;
            height = 0;
            stride = 0;

            lock (_captureLock)
            {
                if (_receiverInstance == IntPtr.Zero)
                {
                    LastError = "NDI receiver is not connected.";
                    return false;
                }

                ReleaseLastFrameUnsafe();

                var frame = default(NDIlib_video_frame_v2_t);
                try
                {
                    var frameType = NativeMethods.NDIlib_recv_capture_v3(_receiverInstance, ref frame, IntPtr.Zero, IntPtr.Zero, 250);
                    if (frameType != 1)
                    {
                        LastError = frameType == 0 ? "No NDI frame available yet." : $"NDI frame type {frameType} received.";
                        return false;
                    }

                    if (frame.p_data == IntPtr.Zero || frame.xres <= 0 || frame.yres <= 0 || frame.line_stride_in_bytes <= 0)
                    {
                        LastError = "NDI frame payload was empty.";
                        NativeMethods.NDIlib_recv_free_video_v2(_receiverInstance, ref frame);
                        return false;
                    }

                    _lastVideoFrame = frame;
                    _hasVideoFrame = true;

                    data = frame.p_data;
                    width = frame.xres;
                    height = frame.yres;
                    stride = frame.line_stride_in_bytes;
                    LastError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = $"NDI capture error: {ex.Message}";
                    return false;
                }
            }
        }

        public bool TryCaptureBgraAndAudioFrame(
            out IntPtr videoData, out int width, out int height, out int stride,
            out float[] audioSamples, out int audioChannels, out int audioSampleRate)
        {
            videoData = IntPtr.Zero;
            width = 0;
            height = 0;
            stride = 0;
            audioSamples = Array.Empty<float>();
            audioChannels = 0;
            audioSampleRate = 0;

            lock (_captureLock)
            {
                if (_receiverInstance == IntPtr.Zero)
                {
                    LastError = "NDI receiver is not connected.";
                    return false;
                }

                ReleaseLastFrameUnsafe();

                var frame = default(NDIlib_video_frame_v2_t);
                var audio = default(NDIlib_audio_frame_v3_t);
                var hasAudioFrame = false;
                try
                {
                    // Provide buffers for both video and audio in the same capture call so
                    // neither frame type is silently discarded by the SDK on this poll.
                    var frameType = NativeMethods.NDIlib_recv_capture_v3(_receiverInstance, ref frame, ref audio, IntPtr.Zero, 250);

                    if (frameType == 2)
                    {
                        hasAudioFrame = true;
                        if (audio.sample_rate > 0)
                        {
                            var samples = ConvertToInterleavedFloatSamples(audio);
                            if (samples.Length > 0)
                            {
                                audioSamples = samples;
                                audioChannels = audio.no_channels;
                                audioSampleRate = audio.sample_rate;
                            }
                            else
                            {
                                // Audio frame arrived but conversion failed or was empty.
                                // Keep the previous audio params as fallback to avoid stuttering.
                                // This handles edge cases where NDI sends frame markers but no usable samples.
                                LastError = $"NDI audio frame arrived but samples were empty (FourCC=0x{audio.FourCC:X8}, channels={audio.no_channels}, samples={audio.no_samples}).";
                            }
                        }
                        // Audio-only frame arrived. Even though there's no video this poll,
                        // the audio is valid and has been written to the out parameters.
                        // Return false to signal no video, but the caller can still use the audio.
                        return false;
                    }

                    if (frameType != 1)
                    {
                        LastError = frameType == 0 ? "No NDI frame available yet." : $"NDI frame type {frameType} received.";
                        return false;
                    }

                    if (frame.p_data == IntPtr.Zero || frame.xres <= 0 || frame.yres <= 0 || frame.line_stride_in_bytes <= 0)
                    {
                        LastError = "NDI frame payload was empty.";
                        NativeMethods.NDIlib_recv_free_video_v2(_receiverInstance, ref frame);
                        return false;
                    }

                    _lastVideoFrame = frame;
                    _hasVideoFrame = true;

                    videoData = frame.p_data;
                    width = frame.xres;
                    height = frame.yres;
                    stride = frame.line_stride_in_bytes;
                    LastError = null;
                    return true;
                }
                catch (Exception ex)
                {
                    LastError = $"NDI capture error: {ex.Message}";
                    return false;
                }
                finally
                {
                    if (hasAudioFrame)
                    {
                        try { NativeMethods.NDIlib_recv_free_audio_v3(_receiverInstance, ref audio); } catch { }
                    }
                }
            }
        }

        public bool TryCaptureBgraFrameCopy(out byte[] data, out int width, out int height, out int stride)
        {
            data = Array.Empty<byte>();
            width = 0;
            height = 0;
            stride = 0;

            lock (_captureLock)
            {
                if (!TryCaptureBgraFrame(out var nativeData, out width, out height, out stride))
                    return false;

                var totalBytesLong = (long)stride * height;
                if (nativeData == IntPtr.Zero || totalBytesLong <= 0 || totalBytesLong > int.MaxValue)
                {
                    LastError = "NDI frame size was invalid.";
                    return false;
                }

                var totalBytes = (int)totalBytesLong;
                data = new byte[totalBytes];
                Marshal.Copy(nativeData, data, 0, totalBytes);
                return true;
            }
        }

        public bool TryCaptureAudioFrame(out float[] samples, out int channels, out int sampleRate)
        {
            samples = Array.Empty<float>();
            channels = 0;
            sampleRate = 0;

            lock (_captureLock)
            {
                if (_receiverInstance == IntPtr.Zero)
                {
                    LastError = "NDI receiver is not connected.";
                    return false;
                }

                var audio = default(NDIlib_audio_frame_v3_t);
                var hasAudioFrame = false;
                try
                {
                    var frameType = NativeMethods.NDIlib_recv_capture_v3(_receiverInstance, IntPtr.Zero, ref audio, IntPtr.Zero, 0);
                    if (frameType != 2)
                    {
                        return false;
                    }

                    hasAudioFrame = true;

                    if (audio.sample_rate <= 0)
                    {
                        LastError = "NDI audio sample rate was invalid.";
                        return false;
                    }

                    samples = ConvertToInterleavedFloatSamples(audio);
                    if (samples.Length == 0)
                    {
                        LastError = $"NDI audio payload dimensions were invalid (FourCC=0x{audio.FourCC:X8}, channels={audio.no_channels}, samples={audio.no_samples}, stride={audio.channel_stride_in_bytes}).";
                        return false;
                    }
                    channels = audio.no_channels;
                    sampleRate = audio.sample_rate;
                    LastError = null;
                    return samples.Length > 0;
                }
                catch (Exception ex)
                {
                    LastError = $"NDI audio capture error: {ex.Message}";
                    samples = Array.Empty<float>();
                    channels = 0;
                    sampleRate = 0;
                    return false;
                }
                finally
                {
                    if (hasAudioFrame)
                    {
                        try { NativeMethods.NDIlib_recv_free_audio_v3(_receiverInstance, ref audio); } catch { }
                    }
                }
            }
        }

        private static float[] ConvertToInterleavedFloatSamples(NDIlib_audio_frame_v3_t audio)
        {
            const int FourCC_FLTP = ('F') | ('L' << 8) | ('T' << 16) | ('P' << 24);
            const int FourCC_FLT = ('F') | ('L' << 8) | ('T' << 16) | (' ' << 24);
            const int FourCC_S16P = ('S') | ('1' << 8) | ('6' << 16) | ('P' << 24);
            const int FourCC_S16 = ('S') | ('1' << 8) | ('6' << 16) | (' ' << 24);

            if (audio.p_data == IntPtr.Zero || audio.no_channels <= 0 || audio.no_samples <= 0)
                return Array.Empty<float>();

            var sampleCount = (long)audio.no_samples * audio.no_channels;
            if (sampleCount <= 0 || sampleCount > 64 * 1024 * 1024 / sizeof(float))
                return Array.Empty<float>();

            // Preferred explicit decode by FourCC.
            if (audio.FourCC == FourCC_FLTP)
                return TryReadPlanarFloat(audio, sampleCount);

            if (audio.FourCC == FourCC_FLT)
                return TryReadInterleavedFloat(audio, sampleCount);

            if (audio.FourCC == FourCC_S16P)
                return TryReadPlanarInt16(audio, sampleCount);

            if (audio.FourCC == FourCC_S16)
                return TryReadInterleavedInt16(audio, sampleCount);

            // Unknown/zero FourCC: fall back to robust heuristics.
            // NDI sources in the field sometimes omit or vary FourCC while still providing valid PCM.
            if (audio.channel_stride_in_bytes >= (long)audio.no_samples * sizeof(float))
            {
                var planarFloat = TryReadPlanarFloat(audio, sampleCount);
                if (planarFloat.Length > 0)
                    return planarFloat;

                var planarInt16 = TryReadPlanarInt16(audio, sampleCount);
                if (planarInt16.Length > 0)
                    return planarInt16;
            }

            var interleavedFloat = TryReadInterleavedFloat(audio, sampleCount);
            if (interleavedFloat.Length > 0)
                return interleavedFloat;

            return TryReadInterleavedInt16(audio, sampleCount);
        }

        private static float[] TryReadPlanarFloat(NDIlib_audio_frame_v3_t audio, long sampleCount)
        {
            var channelBytes = (long)audio.no_samples * sizeof(float);
            var bufferBytes = (long)(audio.no_channels - 1) * audio.channel_stride_in_bytes + channelBytes;
            if (audio.channel_stride_in_bytes < 0 ||
                (audio.no_channels > 1 && audio.channel_stride_in_bytes < channelBytes) ||
                bufferBytes <= 0 || bufferBytes > 64 * 1024 * 1024)
            {
                return Array.Empty<float>();
            }

            var samplesPerChannel = audio.no_samples;
            var interleaved = new float[(int)sampleCount];
            var channelSamples = new float[samplesPerChannel];

            for (var channel = 0; channel < audio.no_channels; channel++)
            {
                var channelOffset = checked(channel * audio.channel_stride_in_bytes);
                Marshal.Copy(IntPtr.Add(audio.p_data, channelOffset), channelSamples, 0, samplesPerChannel);
                for (var i = 0; i < samplesPerChannel; i++)
                    interleaved[i * audio.no_channels + channel] = channelSamples[i];
            }

            return interleaved;
        }

        private static float[] TryReadInterleavedFloat(NDIlib_audio_frame_v3_t audio, long sampleCount)
        {
            if (sampleCount <= 0 || sampleCount > int.MaxValue)
                return Array.Empty<float>();

            var interleaved = new float[(int)sampleCount];
            Marshal.Copy(audio.p_data, interleaved, 0, interleaved.Length);
            return interleaved;
        }

        private static float[] TryReadPlanarInt16(NDIlib_audio_frame_v3_t audio, long sampleCount)
        {
            var channelBytes = (long)audio.no_samples * sizeof(short);
            var bufferBytes = (long)(audio.no_channels - 1) * audio.channel_stride_in_bytes + channelBytes;
            if (audio.channel_stride_in_bytes < 0 ||
                (audio.no_channels > 1 && audio.channel_stride_in_bytes < channelBytes) ||
                bufferBytes <= 0 || bufferBytes > 64 * 1024 * 1024)
            {
                return Array.Empty<float>();
            }

            var samplesPerChannel = audio.no_samples;
            var interleaved = new float[(int)sampleCount];
            var channelSamples = new short[samplesPerChannel];

            for (var channel = 0; channel < audio.no_channels; channel++)
            {
                var channelOffset = checked(channel * audio.channel_stride_in_bytes);
                Marshal.Copy(IntPtr.Add(audio.p_data, channelOffset), channelSamples, 0, samplesPerChannel);
                for (var i = 0; i < samplesPerChannel; i++)
                    interleaved[i * audio.no_channels + channel] = channelSamples[i] / 32768f;
            }

            return interleaved;
        }

        private static float[] TryReadInterleavedInt16(NDIlib_audio_frame_v3_t audio, long sampleCount)
        {
            if (sampleCount <= 0 || sampleCount > int.MaxValue)
                return Array.Empty<float>();

            var pcm = new short[(int)sampleCount];
            Marshal.Copy(audio.p_data, pcm, 0, pcm.Length);

            var samples = new float[pcm.Length];
            for (var i = 0; i < pcm.Length; i++)
                samples[i] = pcm[i] / 32768f;

            return samples;
        }

        public void ReleaseLastFrame()
        {
            lock (_captureLock)
            {
                ReleaseLastFrameUnsafe();
            }
        }

        private void ReleaseLastFrameUnsafe()
        {
            if (_receiverInstance == IntPtr.Zero || !_hasVideoFrame)
                return;

            try
            {
                NativeMethods.NDIlib_recv_free_video_v2(_receiverInstance, ref _lastVideoFrame);
            }
            catch
            {
                // ignored
            }
            finally
            {
                _lastVideoFrame = default;
                _hasVideoFrame = false;
            }
        }

        // Finalizer in case Dispose wasn't called.
        ~NDIInputReceiver()
        {
            try { Disconnect(); } catch { }
        }

        public void Disconnect()
        {
            lock (_captureLock)
            {
                ReleaseLastFrameUnsafe();

                if (_receiverInstance != IntPtr.Zero)
                {
                    NativeMethods.NDIlib_recv_destroy(_receiverInstance);
                    _receiverInstance = IntPtr.Zero;
                }
                ReleaseRuntime();
            }
        }

        public void Dispose()
        {
            Disconnect();
            GC.SuppressFinalize(this);
        }

        private bool AcquireRuntime(out string? error)
        {
            if (_runtimeAcquired)
            {
                error = null;
                return true;
            }

            if (!NdiRuntimeContext.TryAcquire(out error))
                return false;

            _runtimeAcquired = true;
            return true;
        }

        private void ReleaseRuntime()
        {
            if (!_runtimeAcquired)
                return;

            _runtimeAcquired = false;
            NdiRuntimeContext.Release();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NDIlib_source_t
        {
            public IntPtr p_ndi_name;
            public IntPtr p_url_address;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NDIlib_recv_create_v3_t
        {
            public NDIlib_source_t source_to_connect_to;
            public int color_format;
            public int bandwidth;
            [MarshalAs(UnmanagedType.I1)] public bool allow_video_fields;
            public IntPtr p_ndi_recv_name;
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
        private struct NDIlib_audio_frame_v3_t
        {
            public int sample_rate;
            public int no_channels;
            public int no_samples;
            public long timecode;
            public int FourCC;
            public IntPtr p_data;
            public int channel_stride_in_bytes;
            public IntPtr p_metadata;
            public long timestamp;
        }

        private static class NativeMethods
        {
            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_initialize")]
            [return: MarshalAs(UnmanagedType.I1)]
            public static extern bool NDIlib_initialize();

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_destroy")]
            public static extern void NDIlib_destroy();

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_recv_create_v3")]
            public static extern IntPtr NDIlib_recv_create_v3(ref NDIlib_recv_create_v3_t p_create_settings);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_recv_destroy")]
            public static extern void NDIlib_recv_destroy(IntPtr p_instance);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_recv_connect")]
            public static extern void NDIlib_recv_connect(IntPtr p_instance, ref NDIlib_source_t p_source);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_recv_capture_v3")]
            public static extern int NDIlib_recv_capture_v3(IntPtr p_instance, ref NDIlib_video_frame_v2_t p_video_data, IntPtr p_audio_data, IntPtr p_metadata_data, uint timeout_in_ms);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_recv_capture_v3")]
            public static extern int NDIlib_recv_capture_v3(IntPtr p_instance, IntPtr p_video_data, ref NDIlib_audio_frame_v3_t p_audio_data, IntPtr p_metadata_data, uint timeout_in_ms);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_recv_capture_v3")]
            public static extern int NDIlib_recv_capture_v3(IntPtr p_instance, ref NDIlib_video_frame_v2_t p_video_data, ref NDIlib_audio_frame_v3_t p_audio_data, IntPtr p_metadata_data, uint timeout_in_ms);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_recv_free_video_v2")]
            public static extern void NDIlib_recv_free_video_v2(IntPtr p_instance, ref NDIlib_video_frame_v2_t p_video_data);

            [DllImport(NdiRuntimeDll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "NDIlib_recv_free_audio_v3")]
            public static extern void NDIlib_recv_free_audio_v3(IntPtr p_instance, ref NDIlib_audio_frame_v3_t p_audio_data);
        }
    }
}
