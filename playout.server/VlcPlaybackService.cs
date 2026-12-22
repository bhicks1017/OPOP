using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using LibVLCSharp.Shared;
using OPOP.Core.Models;
using OPOP.Core.Services;

namespace OPOP.Server
{
    /// <summary>
    /// Unified A/V playback engine backed by LibVLC. Unlike <see cref="PlaybackService"/>
    /// (WPF MediaElement for video + a separately-piped ffmpeg subprocess for audio),
    /// this engine decodes and renders both audio and video from a single LibVLC
    /// MediaPlayer/demux pipeline, eliminating the "two independent clocks" drift
    /// problem described in the project's Unified A/V Clock backlog item.
    ///
    /// This class mirrors the public surface of <see cref="PlaybackService"/> so callers
    /// (MainWindow) can select between engines via a settings toggle without large
    /// call-site rewrites.
    /// </summary>
    public class VlcPlaybackService : IDisposable, IPlaybackEngine
    {
        public enum PlayState { Stopped, Playing, Paused }

        public PlayState State { get; private set; } = PlayState.Stopped;
        public bool PlaybackCompleted { get; private set; }

        // --- IPlaybackEngine adapter: lets MainWindow treat this and PlaybackService
        // uniformly via the shared engine-selection surface.
        PlaybackEngineState IPlaybackEngine.State => (PlaybackEngineState)(int)State;
        event Action<PlaybackEngineState>? IPlaybackEngine.PlayStateChanged
        {
            add
            {
                if (value == null) return;
                void Handler(PlayState s) => value((PlaybackEngineState)(int)s);
                _engineStateHandlers[value] = Handler;
                PlayStateChanged += Handler;
            }
            remove
            {
                if (value == null) return;
                if (_engineStateHandlers.TryGetValue(value, out var handler))
                {
                    PlayStateChanged -= handler;
                    _engineStateHandlers.Remove(value);
                }
            }
        }
        private readonly System.Collections.Generic.Dictionary<Action<PlaybackEngineState>, Action<PlayState>> _engineStateHandlers = new();

        event Action<float, float>? IPlaybackEngine.AudioLevelChanged
        {
            add { if (value != null) _outputManager.AudioLevelChanged += value; }
            remove { if (value != null) _outputManager.AudioLevelChanged -= value; }
        }

        public bool PlaybackFailed { get; private set; }
        public string? LastPlaybackErrorMessage { get; private set; }
        public Playlist? CurrentPlaylist { get; private set; }
        public int CurrentIndex { get; private set; } = -1;

        public event Action<PlayState>? PlayStateChanged;

        private readonly LibVLC _libVlc;
        private readonly MediaPlayer _mediaPlayer;
        private readonly FileLocator _fileLocator = new FileLocator();
        private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "opop-vlc.log");

        private double _trimInSeconds;
        private double? _stopAtSeconds;
        private bool _seekedToTrimIn;
        private int _trimInSeekRetryCount;
        private CancellationTokenSource? _watchdogCts;
        private Media? _currentMedia;

        // Serializes Play/Stop/Dispose transitions against each other. Playout
        // transitions clips back-to-back (Stop() immediately followed by Play()
        // for the next item), which otherwise lets a native LibVLC audio-thread
        // callback for the outgoing clip's audio session (AudioSetupCallback/
        // AudioCleanupCallback) race against the managed side tearing down or
        // recreating native state on the next clip. That race is consistent with
        // the native crashes observed in AudioSetupCallback.
        private readonly object _transitionLock = new object();
        private volatile bool _isDisposed;

        // --- Unified audio path: LibVLC raw PCM audio callbacks feed the same
        // AudioNormalizer pipeline PlaybackService uses for clip audio (normalize ->
        // OutputManager.EnqueueAudioFrame), so the normalization/leveling behavior is
        // preserved while audio is decoded from the same single LibVLC clock as video,
        // instead of a separately-piped ffmpeg subprocess.
        private readonly OPOP.Core.Services.OutputManager _outputManager;
        private readonly AudioNormalizer _clipAudioNormalizer = new AudioNormalizer();
        private readonly AudioNormalizer _clipAudioPeakNormalizer = new AudioNormalizer();
        private volatile bool _clipAudioNormalizeEnabled = true;
        private const uint AudioChannels = 2;
        private const uint AudioSampleRate = 48000;
        private readonly MediaPlayer.LibVLCAudioSetupCb _audioSetupCb;
        private readonly MediaPlayer.LibVLCAudioCleanupCb _audioCleanupCb;
        private readonly MediaPlayer.LibVLCAudioPlayCb _audioPlayCb;
        private volatile bool _forceAudioPathRefresh;
        private readonly object _liveAudioBufferLock = new object();
        private float[] _liveAudioPending = Array.Empty<float>();
        private int _liveAudioPendingSamples;
        private int _liveAudioPendingChannels;
        private int _liveAudioPendingSampleRate;
        private const int LiveAudioChunkFrames = 960;

        static VlcPlaybackService()
        {
            // Must be called once before any LibVLC/MediaPlayer instances are created.
            LibVLCSharp.Shared.Core.Initialize();
        }

        public VlcPlaybackService()
        {
            _libVlc = new LibVLC(enableDebugLogs: false);
            _mediaPlayer = new MediaPlayer(_libVlc);
            _mediaPlayer.EndReached += OnEndReached;
            _mediaPlayer.EncounteredError += OnEncounteredError;
            _mediaPlayer.TimeChanged += OnTimeChanged;

            _outputManager = new OPOP.Core.Services.OutputManager();
            try
            {
                var ndi = OPOP.NDI.NDIPluginLoader.CreateSender("OPOP Program Output");
                if (ndi != null)
                {
                    _outputManager.AddOutput(ndi);
                }
            }
            catch
            {
                // ignore plugin loader failures
            }

            // Same two-stage approach as PlaybackService: dynamic compression first to
            // tame extreme quiet/loud ranges, then peak normalization to a consistent
            // target level.
            _clipAudioNormalizer.SetMode(AudioNormalizer.NormalizationMode.DynamicCompression, -6f);
            _clipAudioNormalizer.SetCompressionParams(thresholdDb: -20f, ratio: 4f, attackMs: 5, releaseMs: 100);
            _clipAudioPeakNormalizer.SetMode(AudioNormalizer.NormalizationMode.TypicalAudio, -6f);

            _audioSetupCb = AudioSetupCallback;
            _audioCleanupCb = AudioCleanupCallback;
            _audioPlayCb = AudioPlayCallback;
            _mediaPlayer.SetAudioFormatCallback(_audioSetupCb, _audioCleanupCb);
            _mediaPlayer.SetAudioCallbacks(_audioPlayCb, null, null, null, null);
        }

        /// <summary>
        /// Enable or disable audio normalization/leveling for unified-engine playback audio.
        /// Mirrors PlaybackService.SetClipAudioNormalizeEnabled so MainWindow's toggle works
        /// regardless of which engine is active.
        /// </summary>
        public void SetClipAudioNormalizeEnabled(bool enabled)
        {
            _clipAudioNormalizeEnabled = enabled;
            _clipAudioNormalizer.Reset();
            _clipAudioPeakNormalizer.Reset();
        }

        private int AudioSetupCallback(ref IntPtr opaque, ref IntPtr format, ref uint rate, ref uint channels)
        {
            // Guard against native LibVLC audio threads invoking this callback
            // concurrently with/after Dispose() tearing down the MediaPlayer. The
            // transition lock in Dispose()/PlayAsync()/StopAsync() only serializes
            // managed entry points; a native callback that was already in-flight
            // can still land here right as teardown completes, so this also checks
            // the format pointer itself before writing to it.
            if (_isDisposed)
                return -1;

            // Force a known fixed PCM format so the normalization/output pipeline
            // doesn't have to handle arbitrary source formats.
            //
            // IMPORTANT: libvlc_audio_setup_cb's native signature is
            // `int (*)(void **opaque, char *format, unsigned *rate, unsigned *channels)`.
            // `format` (like `rate`/`channels`) is a single-level pointer - LibVLC passes
            // the address of its own 4-byte fourcc buffer, and the by-ref parameter here
            // is bound directly to that native memory (same as `ref uint rate`).
            // Treating `format`'s *value* as a destination pointer (e.g. via
            // Marshal.Copy(..., format, ...)) is wrong: that value is just whatever 8
            // bytes happen to live in the native 4-byte slot, reinterpreted as a garbage
            // address, and writing through it corrupts unrelated memory - this was the
            // actual cause of the native AudioSetupCallback crashes, not a buffer-overrun
            // from an extra byte.
            //
            // Writing via Unsafe.As<IntPtr, uint> instead targets the storage location
            // backing the `ref IntPtr format` parameter itself (the real native buffer),
            // and only touches the first 4 bytes of it.
            uint fourcc = System.Text.Encoding.ASCII.GetBytes("FL32") is { Length: 4 } formatBytes
                ? BitConverter.ToUInt32(formatBytes, 0)
                : 0;
            System.Runtime.CompilerServices.Unsafe.As<IntPtr, uint>(ref format) = fourcc;
            rate = AudioSampleRate;
            channels = AudioChannels;
            return 0;
        }

        private void AudioCleanupCallback(IntPtr opaque)
        {
        }

        private void AudioPlayCallback(IntPtr data, IntPtr samples, uint count, long pts)
        {
            if (_isDisposed || samples == IntPtr.Zero)
                return;

            try
            {
                int sampleCount = (int)count * (int)AudioChannels;
                if (sampleCount <= 0)
                    return;

                var buffer = new float[sampleCount];
                Marshal.Copy(samples, buffer, 0, sampleCount);

                if (_clipAudioNormalizeEnabled)
                {
                    _clipAudioNormalizer.NormalizeBlock(buffer, AudioChannels);
                    _clipAudioPeakNormalizer.NormalizeBlock(buffer, AudioChannels);
                }

                _outputManager.EnqueueAudioFrame(buffer, (int)AudioChannels, (int)AudioSampleRate);
            }
            catch (Exception ex)
            {
                Log($"AudioPlayCallback error: {ex.Message}");
            }
        }

        private void Log(string message)
        {
            try { File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}"); } catch { }
        }

        /// <summary>
        /// Bind the WPF VideoView's MediaPlayer to this service's single MediaPlayer instance.
        /// Must be called from the UI thread once the VideoView is loaded.
        /// </summary>
        public void AttachVideoView(LibVLCSharp.WPF.VideoView videoView)
        {
            videoView.MediaPlayer = _mediaPlayer;
        }

        public void SetPlaylist(Playlist pl)
        {
            CurrentPlaylist = pl;
            CurrentIndex = pl.Items.Count > 0 ? 0 : -1;
        }

        public Task<bool> CueAsync(int index)
        {
            if (CurrentPlaylist == null) return Task.FromResult(false);
            if (index < 0 || index >= CurrentPlaylist.Items.Count) return Task.FromResult(false);
            CurrentIndex = index;
            return Task.FromResult(true);
        }

        public Task<bool> AddClipAsync(string path)
        {
            CurrentPlaylist ??= new Playlist { Name = "Server Playlist" };
            CurrentPlaylist.Items.Add(new PlaylistItem { Id = path, Title = Path.GetFileName(path) });
            return Task.FromResult(true);
        }

        public async Task<bool> PlayAsync()
        {
            if (CurrentPlaylist == null || CurrentIndex < 0 || CurrentIndex >= CurrentPlaylist.Items.Count)
                return false;

            var playlistItem = CurrentPlaylist.Items[CurrentIndex];
            var filePath = playlistItem.Id;

            if (!File.Exists(filePath))
            {
                var located = _fileLocator.TryLocateFile(filePath);
                if (located == null)
                {
                    PlaybackFailed = true;
                    LastPlaybackErrorMessage = $"File not found: {filePath}";
                    State = PlayState.Stopped;
                    PlayStateChanged?.Invoke(State);
                    return false;
                }
                filePath = located;
            }

            StopWatchdog();

            bool opened;
            // Serialize against StopAsync/Dispose: MediaPlayer.Stop() is documented as
            // synchronous (blocks until native VLC threads are joined), but without this
            // lock, a concurrent Play()/Dispose() call from another thread (e.g. the
            // watchdog or an overlapping IPC command) can interleave with Stop()/Play()
            // here and race against native audio-thread callbacks (AudioSetupCallback)
            // still tearing down or setting up audio for this MediaPlayer.
            lock (_transitionLock)
            {
                if (_isDisposed) return false;

                try { _mediaPlayer.Stop(); } catch { }

                PlaybackCompleted = false;
                PlaybackFailed = false;
                LastPlaybackErrorMessage = null;
                _seekedToTrimIn = false;
                _trimInSeekRetryCount = 0;
                _clipAudioNormalizer.Reset();
                _clipAudioPeakNormalizer.Reset();

                _trimInSeconds = Math.Max(0, playlistItem.InPointSeconds ?? 0);
                var trimOutSeconds = (playlistItem.OutPointSeconds.HasValue && playlistItem.OutPointSeconds.Value > _trimInSeconds)
                    ? playlistItem.OutPointSeconds.Value
                    : (double?)null;
                var requestedDuration = (playlistItem.DurationSeconds.HasValue && playlistItem.DurationSeconds.Value > 0)
                    ? playlistItem.DurationSeconds.Value
                    : (double?)null;

                _stopAtSeconds = trimOutSeconds;
                if (!_stopAtSeconds.HasValue && requestedDuration.HasValue)
                    _stopAtSeconds = _trimInSeconds + requestedDuration.Value;

                // IMPORTANT: do not dispose this Media the instant Play() returns. Play()
                // only kicks off async opening/demuxing on native LibVLC threads, and
                // callbacks like AudioSetupCallback can still be invoked afterward while
                // the media is being parsed/opened. Disposing immediately (previously via
                // "using") was a use-after-free race that crashed the native audio thread,
                // especially on short clips/commercials played back-to-back in quick
                // succession. Instead, hold a reference and only dispose the *previous*
                // media once a new one has successfully replaced it (or on Stop/Dispose).
                var media = new Media(_libVlc, new Uri(filePath));
                opened = _mediaPlayer.Play(media);
                var previousMedia = Interlocked.Exchange(ref _currentMedia, media);
                try { previousMedia?.Dispose(); } catch { }
            }

            if (!opened)
            {
                PlaybackFailed = true;
                LastPlaybackErrorMessage = $"LibVLC failed to open: {filePath}";
                State = PlayState.Stopped;
                PlayStateChanged?.Invoke(State);
                return false;
            }

            State = PlayState.Playing;
            PlayStateChanged?.Invoke(State);
            Log($"PlayAsync: {filePath} trimIn={_trimInSeconds:F3}s stopAt={_stopAtSeconds}");

            StartWatchdog();
            await Task.CompletedTask;
            return true;
        }

        public Task<bool> PauseAsync()
        {
            if (State != PlayState.Playing) return Task.FromResult(false);
            _mediaPlayer.Pause();
            State = PlayState.Paused;
            PlayStateChanged?.Invoke(State);
            return Task.FromResult(true);
        }

        public Task<bool> StopAsync()
        {
            StopWatchdog();
            PlaybackCompleted = false;
            State = PlayState.Stopped;
            PlayStateChanged?.Invoke(State);
            lock (_transitionLock)
            {
                if (_isDisposed) return Task.FromResult(false);
                try { _mediaPlayer.Stop(); } catch { }
            }
            ResetLiveAudioBuffer();
            return Task.FromResult(true);
        }

        public Task<bool> SeekAsync(double positionSeconds)
        {
            if (State != PlayState.Playing && State != PlayState.Paused)
                return Task.FromResult(false);

            try
            {
                _mediaPlayer.Time = (long)(Math.Max(0, positionSeconds) * 1000);
                return Task.FromResult(true);
            }
            catch
            {
                return Task.FromResult(false);
            }
        }

        public TimeSpan Position => TimeSpan.FromMilliseconds(_mediaPlayer.Time > 0 ? _mediaPlayer.Time : 0);
        public TimeSpan Duration => TimeSpan.FromMilliseconds(_mediaPlayer.Length > 0 ? _mediaPlayer.Length : 0);

        private void OnTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
        {
            // Apply the trim IN seek once, right after playback actually starts moving,
            // mirroring PlaybackService's "seek after MediaOpened" behavior since LibVLC
            // also ignores/za position changes issued before the stream is actually playing.
            if (!_seekedToTrimIn && _trimInSeconds > 0.01 && e.Time > 0)
            {
                _seekedToTrimIn = true;
                try
                {
                    _mediaPlayer.Time = (long)(_trimInSeconds * 1000);
                    if (Math.Abs(_mediaPlayer.Time / 1000.0 - _trimInSeconds) > 0.05)
                    {
                        Log($"OnTimeChanged: trim-in seek verification failed, requested={_trimInSeconds:F3}s actual={_mediaPlayer.Time / 1000.0:F3}s");
                        // LibVLC can silently ignore a Time write issued too early in the
                        // stream's startup sequence (observed inconsistently across
                        // machines). Re-arm verification so the next TimeChanged event
                        // gets one more chance to confirm/re-apply the seek instead of
                        // permanently playing from 0.
                        _seekedToTrimIn = false;
                        _trimInSeekRetryCount++;
                        if (_trimInSeekRetryCount > 10)
                        {
                            // Give up after enough attempts to avoid an infinite retry loop
                            // if the backend just never honors this seek for this media.
                            Log("OnTimeChanged: trim-in seek giving up after repeated failures.");
                            _seekedToTrimIn = true;
                        }
                    }
                    else
                    {
                        _trimInSeekRetryCount = 0;
                    }
                }
                catch { }
                return;
            }

            if (_stopAtSeconds.HasValue && e.Time >= _stopAtSeconds.Value * 1000)
            {
                Log($"OnTimeChanged: reached stopAt={_stopAtSeconds.Value:F3}s, stopping.");
                PlaybackCompleted = true;
                State = PlayState.Stopped;
                PlayStateChanged?.Invoke(State);
                try { _mediaPlayer.Stop(); } catch { }
            }
        }

        private void OnEndReached(object? sender, EventArgs e)
        {
            Log("OnEndReached");
            PlaybackCompleted = true;
            State = PlayState.Stopped;
            PlayStateChanged?.Invoke(State);
        }

        private void OnEncounteredError(object? sender, EventArgs e)
        {
            Log("OnEncounteredError");
            PlaybackFailed = true;
            LastPlaybackErrorMessage = "LibVLC encountered a playback error.";
            State = PlayState.Stopped;
            PlayStateChanged?.Invoke(State);
        }

        /// <summary>
        /// Lightweight stall watchdog: if LibVLC reports "playing" but position hasn't
        /// advanced for a while, treat it as failed so Client auto-advance/Auto Schedule
        /// resilience logic can recover, matching the existing PlaybackService behavior.
        /// </summary>
        private void StartWatchdog()
        {
            _watchdogCts = new CancellationTokenSource();
            var token = _watchdogCts.Token;
            _ = Task.Run(async () =>
            {
                long lastTime = -1;
                var stallCount = 0;
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
                    }
                    catch (TaskCanceledException) { break; }

                    if (State != PlayState.Playing)
                        continue;

                    var currentTime = _mediaPlayer.Time;
                    if (currentTime == lastTime)
                    {
                        stallCount++;
                        if (stallCount >= 4) // ~8s of no progress while "playing"
                        {
                            Log("Watchdog: playback stalled, marking failed.");
                            PlaybackFailed = true;
                            LastPlaybackErrorMessage = "Playback stalled (no progress).";
                            State = PlayState.Stopped;
                            PlayStateChanged?.Invoke(State);
                            break;
                        }
                    }
                    else
                    {
                        stallCount = 0;
                        lastTime = currentTime;
                    }
                }
            }, token);
        }

        private void StopWatchdog()
        {
            try { _watchdogCts?.Cancel(); } catch { }
            _watchdogCts = null;
        }

        public void Dispose()
        {
            StopWatchdog();
            lock (_transitionLock)
            {
                if (_isDisposed) return;
                _isDisposed = true;

                try { _mediaPlayer.EndReached -= OnEndReached; } catch { }
                try { _mediaPlayer.EncounteredError -= OnEncounteredError; } catch { }
                try { _mediaPlayer.TimeChanged -= OnTimeChanged; } catch { }
                try { _mediaPlayer.Stop(); } catch { }
                try { _mediaPlayer.Dispose(); } catch { }
                try { _libVlc.Dispose(); } catch { }
                try { _outputManager.Dispose(); } catch { }
                try { Interlocked.Exchange(ref _currentMedia, null)?.Dispose(); } catch { }
            }
        }

        /// <summary>
        /// Start output pipeline (NDI/etc.) sized for the composite output, mirroring
        /// PlaybackService.StartOutputs so MainWindow's engine-selection wiring can
        /// call the same shape of API on either engine.
        /// </summary>
        public void StartOutputs(int width = 1920, int height = 1080, int fps = 30)
        {
            try { _outputManager.StartAll(width, height, fps); } catch { }
        }

        public void StopOutputs()
        {
            try { _outputManager.StopAll(); } catch { }
        }

        public void RefreshAudioPathSilently()
        {
            _forceAudioPathRefresh = true;
        }

        public void AddOutput(OPOP.Core.Interfaces.IOutput output)
        {
            try { _outputManager.AddOutput(output); } catch { }
        }

        public void RemoveOutput(OPOP.Core.Interfaces.IOutput output)
        {
            if (output == null) return;
            try
            {
                try { output.Stop(); } catch { }
                _outputManager.RemoveOutput(output);
                try { output.Dispose(); } catch { }
            }
            catch { }
        }

        public void EnqueueFrame(ReadOnlyMemory<byte> rgba, int width, int height)
        {
            try { _outputManager.EnqueueFrame(rgba, width, height); } catch { }
        }

        public void EnqueueAudioFrame(ReadOnlyMemory<float> samples, int channels, int sampleRate)
        {
            try { _outputManager.EnqueueAudioFrame(samples, channels, sampleRate); } catch { }
        }

        public void EnqueueLiveAudio(ReadOnlyMemory<float> samples, int channels, int sampleRate)
        {
            if (channels <= 0 || sampleRate <= 0 || samples.IsEmpty)
                return;
            if (_forceAudioPathRefresh)
            {
                _forceAudioPathRefresh = false;
                try
                {
                    _outputManager.StopAll();
                    _outputManager.StartAll(1920, 1080, 30);
                }
                catch { }
                ResetLiveAudioBuffer();
            }

            EnqueueLiveAudioBuffered(samples.Span, channels, sampleRate);
        }

        private void EnqueueLiveAudioBuffered(ReadOnlySpan<float> samples, int channels, int sampleRate)
        {
            if (samples.Length == 0)
                return;

            System.Collections.Generic.List<float[]> chunksToSend = new();
            int chunkSamples = Math.Max(1, LiveAudioChunkFrames * channels);

            lock (_liveAudioBufferLock)
            {
                if (_liveAudioPendingChannels != channels || _liveAudioPendingSampleRate != sampleRate)
                {
                    _liveAudioPendingSamples = 0;
                    _liveAudioPendingChannels = channels;
                    _liveAudioPendingSampleRate = sampleRate;
                }

                int required = _liveAudioPendingSamples + samples.Length;
                if (_liveAudioPending.Length < required)
                {
                    var newSize = Math.Max(required, Math.Max(chunkSamples * 4, _liveAudioPending.Length == 0 ? required : _liveAudioPending.Length * 2));
                    Array.Resize(ref _liveAudioPending, newSize);
                }

                samples.CopyTo(_liveAudioPending.AsSpan(_liveAudioPendingSamples));
                _liveAudioPendingSamples += samples.Length;

                while (_liveAudioPendingSamples >= chunkSamples)
                {
                    var chunk = new float[chunkSamples];
                    Array.Copy(_liveAudioPending, 0, chunk, 0, chunkSamples);
                    chunksToSend.Add(chunk);

                    _liveAudioPendingSamples -= chunkSamples;
                    if (_liveAudioPendingSamples > 0)
                    {
                        Array.Copy(_liveAudioPending, chunkSamples, _liveAudioPending, 0, _liveAudioPendingSamples);
                    }
                }
            }

            foreach (var chunk in chunksToSend)
            {
                try { _outputManager.EnqueueLiveAudioFrame(chunk, channels, sampleRate); } catch { }
            }
        }

        private void ResetLiveAudioBuffer()
        {
            lock (_liveAudioBufferLock)
            {
                _liveAudioPendingSamples = 0;
                _liveAudioPendingChannels = 0;
                _liveAudioPendingSampleRate = 0;
            }
        }
    }
}
