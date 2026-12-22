using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using OPOP.Core.Audio.Aac;
using OPOP.Core.Models;
using OPOP.Core.Services;

namespace OPOP.Server
{
    /// <summary>
    /// Lightweight playback service that uses MediaElement for video decoding.
    /// Extracts frames and sends them to outputs and UI preview.
    /// </summary>
    public class PlaybackService : IDisposable, IPlaybackEngine
    {
        public enum PlayState { Stopped, Playing, Paused }

        public PlayState State { get; private set; } = PlayState.Stopped;
        public bool PlaybackCompleted { get; private set; }
        public bool PlaybackFailed { get; private set; }
        public string? LastPlaybackErrorMessage { get; private set; }
        public Playlist? CurrentPlaylist { get; private set; }
        public int CurrentIndex { get; private set; } = -1;

        public event Action<PlayState>? PlayStateChanged;
        public event Action<System.Windows.Media.Imaging.BitmapSource>? FrameReady;  // Invoked when a new frame is ready for preview

        // --- IPlaybackEngine adapter: lets MainWindow treat this and VlcPlaybackService
        // uniformly via the shared engine-selection surface, without disturbing the
        // existing PlayState-typed members used throughout this file.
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

        private readonly OPOP.Core.Services.OutputManager _outputManager;
        private readonly FileLocator _fileLocator = new FileLocator();
        private static readonly string AudioLogPath = Path.Combine(Path.GetTempPath(), "opop-audio.log");
        private int _startedWidth = 1920;
        private int _startedHeight = 1080;
        private int _startedFps = 30;
        private bool _outputsStarted = false;
        private System.Windows.Controls.MediaElement? _mediaElement;
        private CancellationTokenSource? _playbackCts;
        private Task? _playbackTask;
        private CancellationTokenSource? _audioPumpCts;
        private Task? _audioPumpTask;
        private readonly object _audioSyncLock = new object();
        private long _audioFramesSent;
        private double _audioPumpStartSeconds;
        private DateTime _audioPumpStartedUtc = DateTime.MinValue;
        private DateTime _lastAudioResyncUtc = DateTime.MinValue;
        private int _audioResyncBreachCount;
        private readonly AudioNormalizer _clipAudioNormalizer = new AudioNormalizer();
        private readonly AudioNormalizer _clipAudioPeakNormalizer = new AudioNormalizer();
        private volatile bool _clipAudioNormalizeEnabled = true;
        private volatile bool _forceAudioPathRefresh;
        private readonly object _liveAudioBufferLock = new object();
        private float[] _liveAudioPending = Array.Empty<float>();
        private int _liveAudioPendingSamples;
        private int _liveAudioPendingChannels;
        private int _liveAudioPendingSampleRate;
        private const int LiveAudioChunkFrames = 960;
        private readonly ForgeAudioEngine _forgeAudioEngine = new ForgeAudioEngine();
        // NOTE: Resyncing works by killing the ffmpeg audio pump process and
        // starting a new one at a corrected seek position. That restart itself
        // causes an audible pop/choppy moment, so this should only fire for
        // drift large enough to actually be perceptible/accumulating - not on
        // every small, normal clock difference between the video MediaElement
        // and the real-time-paced ffmpeg audio pump.
        private static readonly TimeSpan AudioResyncCheckInterval = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan AudioResyncStartupGrace = TimeSpan.FromSeconds(8);
        private const double AudioResyncThresholdSeconds = 0.3;
        private const int AudioResyncRequiredConsecutiveBreaches = 2;
        private const int AudioResyncMaxQueuedFramesForRestart = 2048;
        private const double AudioResyncSeekSafetySeconds = 0.06;

        public PlaybackService()
        {
            // create output manager and add default NDI sender if available
            _outputManager = new OPOP.Core.Services.OutputManager();
            // First pass: dynamic compression to tame extreme quiet/loud ranges.
            _clipAudioNormalizer.SetMode(AudioNormalizer.NormalizationMode.DynamicCompression, -6f);
            _clipAudioNormalizer.SetCompressionParams(thresholdDb: -20f, ratio: 4f, attackMs: 5, releaseMs: 100);
            // Second pass: peak normalization to bring the compressed result up to a consistent target level.
            _clipAudioPeakNormalizer.SetMode(AudioNormalizer.NormalizationMode.TypicalAudio, -6f);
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
        }

        /// <summary>
        /// Enable or disable audio normalization/leveling for clip playback audio (PumpAudioAsync).
        /// Mirrors the "Normalize Live" behavior used for live NDI feeds.
        /// </summary>
        public void SetClipAudioNormalizeEnabled(bool enabled)
        {
            _clipAudioNormalizeEnabled = enabled;
            _clipAudioNormalizer.Reset();
            _clipAudioPeakNormalizer.Reset();
        }

        /// <summary>
        /// Add a search path for auto-locating missing media files.
        /// </summary>
        public void AddFileSearchPath(string directory)
        {
            _fileLocator.AddSearchPath(directory);
        }

        /// <summary>
        /// Set the MediaElement instance used for video decoding.
        /// Must be called from the UI thread.
        /// </summary>
        public void SetMediaElement(System.Windows.Controls.MediaElement? mediaElement)
        {
            _mediaElement = mediaElement;
        }

        public void SetPlaylist(Playlist pl)
        {
            CurrentPlaylist = pl;
            CurrentIndex = pl.Items.Count > 0 ? 0 : -1;
        }

        public async Task<bool> PlayAsync()
        {
            if (CurrentPlaylist == null || CurrentIndex < 0 || CurrentIndex >= CurrentPlaylist.Items.Count)
                return false;

            // Always force a clean stop of any in-flight playback before starting the
            // next item. Relying on the State flag alone is unsafe: if a previous
            // playback loop stalls/hangs (e.g. stuck MediaElement, hung decode), State
            // can be left at Playing forever, which would cause every subsequent Play
            // request to silently no-op here while the frozen last frame/audio stays
            // on air indefinitely - exactly the "server says playing but nothing moves"
            // symptom. Cancelling and awaiting the previous loop (with a timeout backstop)
            // guarantees we always transition cleanly to the newly requested item.
            if (_playbackTask != null && !_playbackTask.IsCompleted)
            {
                try { _playbackCts?.Cancel(); } catch { }
                try
                {
                    await Task.WhenAny(_playbackTask, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                }
                catch { }
            }
            StopAudioPump();

            PlaybackCompleted = false;
            PlaybackFailed = false;
            LastPlaybackErrorMessage = null;
            State = PlayState.Playing;
            PlayStateChanged?.Invoke(State);

            // Start playback on a background thread
            _playbackCts = new CancellationTokenSource();
            _playbackTask = PlaybackLoopAsync(CurrentPlaylist.Items[CurrentIndex], _playbackCts.Token);

            return true;
        }

        public Task<bool> PauseAsync()
        {
            if (State != PlayState.Playing) return Task.FromResult(false);
            State = PlayState.Paused;
            PlayStateChanged?.Invoke(State);
            return Task.FromResult(true);
        }

        public Task<bool> StopAsync()
        {
            PlaybackCompleted = false;
            State = PlayState.Stopped;
            PlayStateChanged?.Invoke(State);
            _playbackCts?.Cancel();
            StopAudioPump();
            ResetLiveAudioBuffer();
            return Task.FromResult(true);
        }

        public Task<bool> CueAsync(int index)
        {
            if (CurrentPlaylist == null) return Task.FromResult(false);
            if (index < 0 || index >= CurrentPlaylist.Items.Count) return Task.FromResult(false);
            CurrentIndex = index;
            return Task.FromResult(true);
        }

        /// <summary>
        /// Manually seek the currently-playing (or paused) item to an absolute position,
        /// in response to the Client user dragging the playback scrubber. Moves the video
        /// MediaElement position directly and restarts the audio pump from the same offset
        /// so audio/video stay in sync after the jump.
        /// </summary>
        public async Task<bool> SeekAsync(double positionSeconds)
        {
            if (_mediaElement == null)
                return false;

            if (State != PlayState.Playing && State != PlayState.Paused)
                return false;

            var filePath = CurrentPlaylist != null && CurrentIndex >= 0 && CurrentIndex < CurrentPlaylist.Items.Count
                ? CurrentPlaylist.Items[CurrentIndex].Id
                : null;

            if (string.IsNullOrWhiteSpace(filePath))
                return false;

            var clamped = Math.Max(0, positionSeconds);
            var wasPlaying = State == PlayState.Playing;

            try
            {
                await _mediaElement.Dispatcher.InvokeAsync(() =>
                {
                    _mediaElement.Pause();
                    _mediaElement.Position = TimeSpan.FromSeconds(clamped);
                    if (wasPlaying)
                        _mediaElement.Play();
                });
            }
            catch
            {
                return false;
            }

            // Restart the audio pump at the new offset so it doesn't keep playing from
            // the pre-seek position; this mirrors the resync-after-drift logic already
            // used by TryResyncAudioPumpAsync.
            if (wasPlaying)
            {
                var token = _playbackCts?.Token ?? CancellationToken.None;
                StartAudioPump(filePath, token, clamped);
            }
            else
            {
                StopAudioPump();
            }

            LogAudio($"SeekAsync: manual seek to {clamped:F3}s requested by client.");
            return true;
        }

        public Task<bool> AddClipAsync(string path)
        {
            if (CurrentPlaylist == null)
            {
                CurrentPlaylist = new Playlist { Name = "Server Playlist" };
            }
            CurrentPlaylist.Items.Add(new PlaylistItem { Id = path, Title = System.IO.Path.GetFileName(path) });
            return Task.FromResult(true);
        }

        public void StartOutputs(int width = 1920, int height = 1080, int fps = 30)
        {
            try
            {
                _startedWidth = width;
                _startedHeight = height;
                _startedFps = fps;
                _outputsStarted = true;
                _outputManager.StartAll(width, height, fps);
            }
            catch { }
        }

        public void StopOutputs()
        {
            try
            {
                _outputsStarted = false;
                _outputManager.StopAll();
            }
            catch { }
        }

        public void RefreshAudioPathSilently()
        {
            _forceAudioPathRefresh = true;
            LogAudio("RefreshAudioPathSilently requested.");
        }

        /// <summary>
        /// Add a runtime output (e.g., NDI sender) to the output manager. If outputs have
        /// already been started, Start will be invoked on the output with the current settings.
        /// </summary>
        public void AddOutput(OPOP.Core.Interfaces.IOutput output)
        {
            if (output == null) return;
            try
            {
                _outputManager.AddOutput(output);
                if (_outputsStarted)
                {
                    try { output.Start(_startedWidth, _startedHeight, _startedFps); } catch { }
                }
            }
            catch { }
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
                    _outputManager.FlushAudioQueue();
                    if (_outputsStarted)
                    {
                        _outputManager.StopAll();
                        _outputManager.StartAll(_startedWidth, _startedHeight, _startedFps);
                    }
                }
                catch { }
                ResetLiveAudioBuffer();
                LogAudio("Live audio path refresh applied (queue flush + output restart).");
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

        /// <summary>
        /// Remove a runtime output and dispose it.
        /// </summary>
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

        /// <summary>
        /// Background task that handles actual video playback.
        /// Runs on a thread pool thread to avoid blocking the UI.
        /// </summary>
        private async Task PlaybackLoopAsync(PlaylistItem playlistItem, CancellationToken ct)
        {
            var mediaEnded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var mediaFailedLater = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? mediaFailedLaterMessage = null;
            RoutedEventHandler onMediaEnded = (_, _) => mediaEnded.TrySetResult(true);
            EventHandler<ExceptionRoutedEventArgs> onMediaFailedLater = (_, e) =>
            {
                Debug.WriteLine($"Playback: MediaFailed during playback: {e.ErrorException?.Message}");
                mediaFailedLaterMessage = e.ErrorException?.Message;
                mediaFailedLater.TrySetResult(true);
            };
            var media = _mediaElement;
            var reachedEnd = false;
            var filePath = playlistItem.Id;

            var trimInSeconds = Math.Max(0, playlistItem.InPointSeconds ?? 0);
            var trimOutSeconds = (playlistItem.OutPointSeconds.HasValue && playlistItem.OutPointSeconds.Value > trimInSeconds)
                ? playlistItem.OutPointSeconds.Value
                : (double?)null;
            var requestedDuration = (playlistItem.DurationSeconds.HasValue && playlistItem.DurationSeconds.Value > 0)
                ? playlistItem.DurationSeconds.Value
                : (double?)null;

            double? stopAtSeconds = trimOutSeconds;
            if (!stopAtSeconds.HasValue && requestedDuration.HasValue)
                stopAtSeconds = trimInSeconds + requestedDuration.Value;

            try
            {
                // Try to locate file if it doesn't exist at the original path
                if (!System.IO.File.Exists(filePath))
                {
                    var located = _fileLocator.TryLocateFile(filePath);
                    if (located == null)
                    {
                        Debug.WriteLine($"Playback: File not found and could not be auto-located: {filePath}");
                        PlaybackFailed = true;
                        LastPlaybackErrorMessage = $"File not found: {filePath}";
                        State = PlayState.Stopped;
                        PlayStateChanged?.Invoke(State);
                        return;
                    }
                    Debug.WriteLine($"Playback: Auto-located missing file: {filePath} -> {located}");
                    filePath = located;
                }

                // Ensure .mpg and other incompatible formats are converted to playable .mp4 copies
                // This prevents WPF MediaElement crashes on formats it doesn't natively support
                if (OPOP.Core.Services.FFmpegVideoEditor.IsKnownIncompatibleExtension(filePath))
                {
                    var originalIncompatiblePath = filePath;
                    Debug.WriteLine($"Playback: Incompatible format detected ({Path.GetExtension(filePath)}), ensuring playable copy...");
                    var (playablePath, isCorrupted) = await OPOP.Core.Services.FFmpegVideoEditor.EnsurePlayableCopyWithDiagnosticsAsync(filePath).ConfigureAwait(false);
                    if (isCorrupted)
                    {
                        var corruptMsg = $"Playback: Source file appears corrupted: {filePath}";
                        Debug.WriteLine(corruptMsg);
                        LogAudio(corruptMsg);
                        PlaybackFailed = true;
                        LastPlaybackErrorMessage = $"Source file appears corrupted or damaged: {Path.GetFileName(filePath)}";
                        State = PlayState.Stopped;
                        PlayStateChanged?.Invoke(State);
                        return;
                    }

                    // EnsurePlayableCopyWithDiagnosticsAsync falls back to returning the
                    // original (incompatible) path unchanged when conversion fails for a
                    // reason other than detected corruption (e.g. ffmpeg missing, codec
                    // ffmpeg couldn't handle, or transcode produced no usable output).
                    // Previously this silently fell through to loading the raw incompatible
                    // file into MediaElement, which cannot decode it - playback would appear
                    // to just "not work" with no diagnostic. Fail loudly instead.
                    if (string.Equals(playablePath, originalIncompatiblePath, StringComparison.OrdinalIgnoreCase))
                    {
                        var failMsg = $"Playback: Conversion to compatible format failed for '{originalIncompatiblePath}'. Check that ffmpeg is installed/found and review opop-audio.log for details.";
                        Debug.WriteLine(failMsg);
                        LogAudio(failMsg);
                        PlaybackFailed = true;
                        LastPlaybackErrorMessage = $"Could not convert unsupported format for playback: {Path.GetFileName(originalIncompatiblePath)}";
                        State = PlayState.Stopped;
                        PlayStateChanged?.Invoke(State);
                        return;
                    }

                    filePath = playablePath;
                    var okMsg = $"Playback: Using converted format: {filePath}";
                    Debug.WriteLine(okMsg);
                    LogAudio(okMsg);
                }

                // Load video on UI thread (MediaElement is WPF control)
                if (_mediaElement == null) return;

                var playbackReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                await _mediaElement.Dispatcher.InvokeAsync(() =>
                {
                    var targetSourceUri = new Uri(filePath, UriKind.Absolute);

                    void OnMediaOpened(object? s, RoutedEventArgs e)
                    {
                        if (_mediaElement == null)
                            return;

                        _mediaElement.MediaOpened -= OnMediaOpened;
                        _mediaElement.MediaFailed -= OnMediaFailed;
                        ApplyNonDestructiveVideoTransform(playlistItem);

                        // Seeking to the trim IN point must happen after the media has
                        // actually opened. WPF's MediaElement will silently ignore/ reset
                        // a Position change unless playback is paused first, then resumed
                        // after the seek is applied.
                        if (trimInSeconds > 0)
                        {
                            _mediaElement.Pause();
                            _mediaElement.Position = TimeSpan.FromSeconds(trimInSeconds);
                            LogAudio($"OnMediaOpened: trim-in seek applied to {trimInSeconds:F3}s");

                            // After seeking to the trim point, give the decoder time to 
                            // actually render the frame at the new position. If we resume 
                            // playback and fade in immediately, we'll show a black frame 
                            // because the decoder hasn't yet switched rendering to the 
                            // seeked position. Use a longer delay for trim-in seeks since 
                            // the decoder must both seek AND render at the new position.
                            var mediaElementForFade = _mediaElement;
                            var expectedTrimIn = trimInSeconds;
                            Task.Delay(250, ct).ContinueWith(_ =>
                            {
                                mediaElementForFade.Dispatcher.InvokeAsync(() =>
                                {
                                    // Only resume playback and fade in if we're still supposed to be playing.
                                    if (mediaElementForFade.Source != null && Uri.Compare(mediaElementForFade.Source, targetSourceUri, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
                                    {
                                        // WPF's MediaElement can silently drop/ignore a Position
                                        // write made immediately after Pause() on some decoder
                                        // backends (observed inconsistently across machines/GPUs).
                                        // Verify the seek actually stuck; if not, re-apply it once
                                        // more before resuming playback so the clip doesn't start
                                        // from 0 instead of the trim-in point.
                                        var actual = mediaElementForFade.Position.TotalSeconds;
                                        if (Math.Abs(actual - expectedTrimIn) > 0.25)
                                        {
                                            LogAudio($"OnMediaOpened: trim-in seek verification failed (expected {expectedTrimIn:F3}s, actual {actual:F3}s); re-applying seek.");
                                            mediaElementForFade.Position = TimeSpan.FromSeconds(expectedTrimIn);
                                        }

                                        // Start playback, then immediately restate the trim-in seek.
                                        // Some MediaElement backends momentarily snap back to 0 when
                                        // transitioning from paused/opened state to playing; writing
                                        // Position again after Play() keeps start anchored at IN.
                                        mediaElementForFade.Play();
                                        mediaElementForFade.Position = TimeSpan.FromSeconds(expectedTrimIn);
                                        mediaElementForFade.BeginAnimation(UIElement.OpacityProperty,
                                            new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(250)));

                                        _ = Task.Delay(120, ct).ContinueWith(_2 =>
                                        {
                                            mediaElementForFade.Dispatcher.InvokeAsync(() =>
                                            {
                                                var postPlayActual = mediaElementForFade.Position.TotalSeconds;
                                                if (postPlayActual + 0.25 < expectedTrimIn)
                                                {
                                                    LogAudio($"OnMediaOpened: post-play trim-in drift detected (expected {expectedTrimIn:F3}s, actual {postPlayActual:F3}s); forcing seek.");
                                                    mediaElementForFade.Position = TimeSpan.FromSeconds(expectedTrimIn);
                                                }
                                            });
                                        }, TaskScheduler.Default);
                                    }
                                });
                            }, TaskScheduler.Default);
                        }
                        else
                        {
                            // Even with no trim-in seek, the decoder needs a brief moment after
                            // MediaOpened to actually render the first frame. Starting playback and
                            // fade-in immediately can reveal a still-black MediaElement before any
                            // frame has been decoded, which showed up as a black screen when a
                            // clip began playing fresh (e.g. advancing into the next group).
                            _mediaElement.Play();
                            var mediaElementForFade = _mediaElement;
                            Task.Delay(150, ct).ContinueWith(_ =>
                            {
                                mediaElementForFade.Dispatcher.InvokeAsync(() =>
                                {
                                    mediaElementForFade.BeginAnimation(UIElement.OpacityProperty,
                                        new System.Windows.Media.Animation.DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(250)));
                                });
                            }, TaskScheduler.Default);
                        }

                        playbackReady.TrySetResult(true);
                    }

                    void OnMediaFailed(object? s, ExceptionRoutedEventArgs e)
                    {
                        if (_mediaElement == null)
                            return;

                        _mediaElement.MediaOpened -= OnMediaOpened;
                        _mediaElement.MediaFailed -= OnMediaFailed;
                        playbackReady.TrySetException(new InvalidOperationException(e.ErrorException?.Message ?? "Media failed to open"));
                    }

                    _mediaElement.MediaOpened += OnMediaOpened;
                    _mediaElement.MediaFailed += OnMediaFailed;
                    _mediaElement.MediaEnded += onMediaEnded;
                    _mediaElement.MediaFailed += onMediaFailedLater;

                    // Hide the outgoing clip's last frame immediately so it doesn't linger
                    // while the new source loads.
                    _mediaElement.BeginAnimation(UIElement.OpacityProperty, null);
                    _mediaElement.Opacity = 0.0;
                    ResetVideoTransform();

                    // Transitioning to the same source URI can suppress MediaOpened on some
                    // backends, leaving opacity at 0 (black) while audio continues. Force a
                    // clean source reset so the new segment reliably re-opens and renders.
                    if (_mediaElement.Source != null && Uri.Compare(_mediaElement.Source, targetSourceUri, UriComponents.AbsoluteUri, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        try { _mediaElement.Stop(); } catch { }
                        _mediaElement.Source = null;
                    }

                    _mediaElement.Source = targetSourceUri;
                    // Don't call Play() here if we have a trim point - we'll do it after seeking in MediaOpened
                    if (trimInSeconds <= 0)
                    {
                        _mediaElement.Play();
                    }
                });

                var openedTask = await Task.WhenAny(playbackReady.Task, Task.Delay(TimeSpan.FromSeconds(30), ct));
                if (openedTask == playbackReady.Task)
                {
                    await playbackReady.Task.ConfigureAwait(false);
                }
                else
                {
                    // Some formats can begin rendering before MediaOpened is raised reliably.
                    // Do not hard-stop playback on startup timeout.
                    System.Diagnostics.Debug.WriteLine("Playback warning: MediaOpened wait timed out; continuing playback loop.");
                }

                // Delay audio pump start until startup/trim anchoring is complete enough
                // to avoid audible-only starts (black/no-video) during tight transitions.
                var pendingAudioPumpStart = true;
                var startupRevealDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
                var startupRevealForced = false;

                // MediaElement can occasionally snap back toward 0 right after a trim-in
                // seek is applied during startup. Keep re-asserting the IN point briefly
                // until the playback position has actually advanced past it.
                var trimInStartupAnchored = trimInSeconds <= 0.01;
                var trimInStartupDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
                var trimInStartupRetries = 0;

                // Watchdog: if the reported playback position stops advancing for an
                // extended period (decoder stall / hung MediaElement with no MediaEnded
                // or MediaFailed event), force the loop to end so auto-advance can
                // recover instead of playback appearing to "die" silently.
                var lastStallCheckPosition = TimeSpan.MinValue;
                var lastPositionChangeUtc = DateTime.UtcNow;
                var stalled = false;
                var stallTimeout = TimeSpan.FromSeconds(10);

                // Wait for playback to complete or cancellation
                while (State == PlayState.Playing && !ct.IsCancellationRequested)
                {
                    var playbackSnapshot = await _mediaElement.Dispatcher.InvokeAsync(() =>
                    {
                        var hasSource = _mediaElement.Source != null;
                        var position = _mediaElement.Position;
                        var duration = _mediaElement.NaturalDuration.HasTimeSpan ? _mediaElement.NaturalDuration.TimeSpan : TimeSpan.Zero;
                        return (HasSource: hasSource, Position: position, Duration: duration);
                    });

                    if (playbackSnapshot.HasSource)
                    {
                        if (!startupRevealForced && DateTime.UtcNow <= startupRevealDeadline && playbackSnapshot.Position.TotalSeconds > 0.10)
                        {
                            await _mediaElement.Dispatcher.InvokeAsync(() =>
                            {
                                if (_mediaElement.Opacity < 0.05)
                                {
                                    _mediaElement.BeginAnimation(UIElement.OpacityProperty, null);
                                    _mediaElement.Opacity = 1.0;
                                    LogAudio("Playback startup reveal fallback: forced opacity to 1.0 while media position is advancing.");
                                }
                            });
                            startupRevealForced = true;
                        }

                        // Placeholder preview frame while MediaElement drives decode.
                        // Do not enqueue this synthetic frame to outputs.
                        var frame = GenerateTestFrame(1920, 1080, out _);
                        FrameReady?.Invoke(frame);

                        if (trimInSeconds > 0 && !trimInStartupAnchored)
                        {
                            var currentSeconds = playbackSnapshot.Position.TotalSeconds;
                            if (currentSeconds + 0.15 < trimInSeconds)
                            {
                                if (DateTime.UtcNow <= trimInStartupDeadline && trimInStartupRetries < 8)
                                {
                                    trimInStartupRetries++;
                                    LogAudio($"Playback startup trim anchor: expected {trimInSeconds:F3}s, actual {currentSeconds:F3}s; re-applying trim-in (attempt {trimInStartupRetries}).");
                                    await _mediaElement.Dispatcher.InvokeAsync(() =>
                                    {
                                        if (_mediaElement.Source == new Uri(filePath, UriKind.Absolute))
                                        {
                                            _mediaElement.Pause();
                                            _mediaElement.Position = TimeSpan.FromSeconds(trimInSeconds);
                                            _mediaElement.Play();
                                        }
                                    });
                                    await Task.Delay(40, ct).ConfigureAwait(false);
                                    continue;
                                }

                                // If the decoder refuses to stay pinned even after several retries,
                                // stop trying to fight it forever; fall back to the regular playback
                                // loop so we do not deadlock startup.
                                trimInStartupAnchored = true;
                            }
                            else if (currentSeconds >= trimInSeconds - 0.05)
                            {
                                trimInStartupAnchored = true;
                            }
                        }

                        if (pendingAudioPumpStart)
                        {
                            var startupReady = trimInSeconds <= 0.01 || trimInStartupAnchored || playbackSnapshot.Position.TotalSeconds >= Math.Max(0, trimInSeconds - 0.05);
                            if (startupReady)
                            {
                                var alignedStartSeconds = Math.Max(trimInSeconds, playbackSnapshot.Position.TotalSeconds);
                                StartAudioPump(filePath, ct, alignedStartSeconds);
                                pendingAudioPumpStart = false;
                                LogAudio($"Playback startup: audio pump started after video readiness at {playbackSnapshot.Position.TotalSeconds:F3}s (start={alignedStartSeconds:F3}s, trimIn={trimInSeconds:F3}s).");
                            }
                        }

                        if (!pendingAudioPumpStart)
                            await TryResyncAudioPumpAsync(filePath, ct).ConfigureAwait(false);

                        var now = DateTime.UtcNow;
                        if (playbackSnapshot.Position != lastStallCheckPosition)
                        {
                            lastStallCheckPosition = playbackSnapshot.Position;
                            lastPositionChangeUtc = now;
                        }
                        else if (now - lastPositionChangeUtc > stallTimeout)
                        {
                            Debug.WriteLine($"Playback: stall detected (position frozen at {playbackSnapshot.Position}) for {filePath}");
                            stalled = true;
                            reachedEnd = true;
                            PlaybackFailed = true;
                            LastPlaybackErrorMessage = $"Playback stalled at {playbackSnapshot.Position:hh\\:mm\\:ss} - decoder appears hung.";
                            break;
                        }

                        if (stopAtSeconds.HasValue && playbackSnapshot.Position.TotalSeconds >= stopAtSeconds.Value)
                        {
                            reachedEnd = true;
                            break;
                        }

                        if (mediaEnded.Task.IsCompleted)
                        {
                            reachedEnd = true;
                            break;
                        }

                        if (mediaFailedLater.Task.IsCompleted)
                        {
                            // Media decode failed mid-playback (transient codec/IO error).
                            // Treat as "reached end" so auto-advance can move on instead of
                            // the playback loop silently hanging forever.
                            Debug.WriteLine($"Playback: treating mid-playback MediaFailed as end for {filePath}");
                            reachedEnd = true;
                            PlaybackFailed = true;
                            LastPlaybackErrorMessage = mediaFailedLaterMessage ?? "Media failed during playback.";
                            break;
                        }
                    }

                    await Task.Delay(33, ct).ConfigureAwait(false); // ~30fps
                }

                if (pendingAudioPumpStart)
                {
                    var fallbackStartSeconds = trimInSeconds;
                    try
                    {
                        var currentSeconds = await _mediaElement.Dispatcher.InvokeAsync(() => Math.Max(0, _mediaElement.Position.TotalSeconds));
                        fallbackStartSeconds = Math.Max(trimInSeconds, currentSeconds);
                    }
                    catch { }

                    StartAudioPump(filePath, ct, fallbackStartSeconds);
                    pendingAudioPumpStart = false;
                    LogAudio($"Playback startup: audio pump fallback start after readiness loop exit at {fallbackStartSeconds:F3}s.");
                }

                // Stop playback. Also hide the last rendered frame immediately so it
                // doesn't linger on screen (frozen) during the gap before the next
                // clip starts loading/playing - otherwise the final frame of this
                // clip stays visible until the next PlayAsync call fades a new one in.
                _mediaElement.Dispatcher.Invoke(() =>
                {
                    _mediaElement.Stop();
                    _mediaElement.BeginAnimation(UIElement.OpacityProperty, null);
                    _mediaElement.Opacity = 0.0;
                });

                StopAudioPump();
                // Set PlaybackCompleted before flipping State to Stopped so the two
                // never appear inconsistent to a concurrent status poll (e.g. the
                // Client's PollServerPlaybackStatusAsync). Previously PlaybackCompleted
                // was only assigned in the finally block below, after an await, which
                // left a window where isPlaying=false but playbackCompleted=false and
                // playbackFailed=false - the Client's auto-advance condition never
                // matched, and _wasServerPlaying got reset in that same poll, so
                // free-play playback on files could silently stop advancing.
                //
                // reachedEnd alone (not "&& !ct.IsCancellationRequested") determines
                // completion: if MediaEnded/stall/stop-at-seconds already flipped
                // reachedEnd=true, the clip legitimately finished, and a cancellation
                // token that happens to fire around the same instant (e.g. a concurrent
                // Stop/PlayAsync call racing with natural completion) must not mask
                // that. Previously that race could leave both PlaybackCompleted and
                // PlaybackFailed false forever, which the Client's auto-advance never
                // detects, silently freezing free-play until a human intervened.
                PlaybackCompleted = reachedEnd;
                State = PlayState.Stopped;
                if (reachedEnd)
                {
                    Debug.WriteLine(stalled
                        ? $"Playback reached end (stalled): {filePath}"
                        : $"Playback reached end: {filePath}");
                }
                PlayStateChanged?.Invoke(State);
            }
            catch when (ct.IsCancellationRequested)
            {
                // Cancelled, exit gracefully
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Playback error: {ex.Message}");
                PlaybackFailed = true;
                LastPlaybackErrorMessage = ex.Message;
                if (_mediaElement != null)
                {
                    try
                    {
                        _mediaElement.Dispatcher.Invoke(() =>
                        {
                            try { _mediaElement.Stop(); } catch { }
                        });
                    }
                    catch { }
                }

                State = PlayState.Stopped;
                PlayStateChanged?.Invoke(State);
            }
            finally
            {
                StopAudioPump();
                if (media != null)
                {
                    await media.Dispatcher.InvokeAsync(() =>
                    {
                        media.MediaEnded -= onMediaEnded;
                        media.MediaFailed -= onMediaFailedLater;
                    });
                }
                PlaybackCompleted = reachedEnd;
            }
        }

        private void ResetVideoTransform()
        {
            if (_mediaElement == null)
                return;

            _mediaElement.Stretch = System.Windows.Media.Stretch.Uniform;
            _mediaElement.RenderTransform = System.Windows.Media.Transform.Identity;
            _mediaElement.RenderTransformOrigin = new Point(0, 0);
        }

        private void ApplyNonDestructiveVideoTransform(PlaylistItem item)
        {
            if (_mediaElement == null)
                return;

            ResetVideoTransform();

            if (item.CropWidth is not > 0 || item.CropHeight is not > 0)
                return;

            var sourceWidth = Math.Max(1, _mediaElement.NaturalVideoWidth);
            var sourceHeight = Math.Max(1, _mediaElement.NaturalVideoHeight);
            var cropX = Math.Clamp(item.CropX ?? 0, 0, sourceWidth - 1);
            var cropY = Math.Clamp(item.CropY ?? 0, 0, sourceHeight - 1);
            var cropWidth = Math.Clamp(item.CropWidth.Value, 1, sourceWidth - cropX);
            var cropHeight = Math.Clamp(item.CropHeight.Value, 1, sourceHeight - cropY);

            // Backward-compatibility fallback for older playlists: if crop size was
            // reduced but offsets remained zero, center the crop at playback time so
            // clips don't appear shifted to the right/bottom.
            if (cropX == 0 && cropWidth < sourceWidth)
                cropX = (sourceWidth - cropWidth) / 2;
            if (cropY == 0 && cropHeight < sourceHeight)
                cropY = (sourceHeight - cropHeight) / 2;

            cropX = Math.Clamp(cropX, 0, sourceWidth - 1);
            cropY = Math.Clamp(cropY, 0, sourceHeight - 1);
            cropWidth = Math.Clamp(cropWidth, 1, sourceWidth - cropX);
            cropHeight = Math.Clamp(cropHeight, 1, sourceHeight - cropY);

            var viewportWidth = Math.Max(1.0, _mediaElement.ActualWidth);
            var viewportHeight = Math.Max(1.0, _mediaElement.ActualHeight);

            var scaleX = (double)sourceWidth / cropWidth;
            var scaleY = (double)sourceHeight / cropHeight;
            var offsetX = -cropX * viewportWidth / cropWidth;
            var offsetY = -cropY * viewportHeight / cropHeight;

            _mediaElement.Stretch = System.Windows.Media.Stretch.Fill;
            _mediaElement.RenderTransformOrigin = new Point(0, 0);
            _mediaElement.RenderTransform = new System.Windows.Media.MatrixTransform(
                scaleX, 0, 0, scaleY, offsetX, offsetY);

            if (_mediaElement.Parent is System.Windows.Controls.Panel parent)
                parent.ClipToBounds = true;
        }

        private void StartAudioPump(string filePath, CancellationToken playbackToken, double startSeconds)
        {
            StopAudioPump();

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                LogAudio($"StartAudioPump skipped: file missing '{filePath}'.");
                return;
            }

            Interlocked.Exchange(ref _audioFramesSent, 0);
            _clipAudioNormalizer.Reset();
            _clipAudioPeakNormalizer.Reset();
            lock (_audioSyncLock)
            {
                _audioPumpStartSeconds = Math.Max(0, startSeconds);
            }
            _audioPumpStartedUtc = DateTime.UtcNow;
            _lastAudioResyncUtc = _audioPumpStartedUtc;
            _audioResyncBreachCount = 0;

            LogAudio($"StartAudioPump file='{filePath}', start={startSeconds:F3}s.");
            _audioPumpCts = CancellationTokenSource.CreateLinkedTokenSource(playbackToken);
            _audioPumpTask = Task.Run(() => PumpAudioAsync(filePath, startSeconds, _audioPumpCts.Token), _audioPumpCts.Token);
        }

        private void StopAudioPump()
        {
            try { _audioPumpCts?.Cancel(); } catch { }
            try { _audioPumpTask?.Wait(TimeSpan.FromSeconds(1)); } catch { }
            try { _audioPumpCts?.Dispose(); } catch { }
            _audioPumpCts = null;
            _audioPumpTask = null;
            LogAudio("StopAudioPump.");
        }

        private async Task TryResyncAudioPumpAsync(string filePath, CancellationToken playbackToken)
        {
            if (_mediaElement == null)
                return;

            var now = DateTime.UtcNow;
            if ((now - _lastAudioResyncUtc) < AudioResyncCheckInterval)
                return;

            var mediaSeconds = await _mediaElement.Dispatcher.InvokeAsync(() =>
            {
                if (!_mediaElement.NaturalDuration.HasTimeSpan)
                    return 0.0;
                return Math.Max(0, _mediaElement.Position.TotalSeconds);
            }).Task.ConfigureAwait(false);

            if (mediaSeconds <= 0)
                return;

            double audioStart;
            lock (_audioSyncLock)
            {
                audioStart = _audioPumpStartSeconds;
            }

            var audioFramesEnqueued = Interlocked.Read(ref _audioFramesSent);
            var queuedFrames = _outputManager.GetQueuedAudioFrames();
            var audioFramesPlayedEstimate = Math.Max(0, audioFramesEnqueued - queuedFrames);
            var audioSeconds = audioStart + (audioFramesPlayedEstimate / 48000.0);
            var driftSeconds = audioSeconds - mediaSeconds;

            LogAudio($"Audio sync check: media={mediaSeconds:F3}s enqueuedFrames={audioFramesEnqueued} queuedFrames={queuedFrames} playedEstimateFrames={audioFramesPlayedEstimate} drift={driftSeconds:F3}s.");

            if ((now - _audioPumpStartedUtc) < AudioResyncStartupGrace)
            {
                _audioResyncBreachCount = 0;
                return;
            }

            if (queuedFrames > AudioResyncMaxQueuedFramesForRestart)
            {
                _audioResyncBreachCount = 0;
                LogAudio($"Audio resync skipped: queue still draining ({queuedFrames} frames queued).");
                return;
            }

            if (Math.Abs(driftSeconds) < AudioResyncThresholdSeconds)
            {
                _audioResyncBreachCount = 0;
                return;
            }

            _audioResyncBreachCount++;
            if (_audioResyncBreachCount < AudioResyncRequiredConsecutiveBreaches)
            {
                LogAudio($"Audio resync pending: breach {_audioResyncBreachCount}/{AudioResyncRequiredConsecutiveBreaches} drift={driftSeconds:F3}s.");
                return;
            }

            var restartAt = Math.Max(0, mediaSeconds - AudioResyncSeekSafetySeconds);
            _lastAudioResyncUtc = now;
            _audioResyncBreachCount = 0;
            LogAudio($"Audio resync: drift={driftSeconds:F3}s media={mediaSeconds:F3}s audio={audioSeconds:F3}s restartAt={restartAt:F3}s.");
            StartAudioPump(filePath, playbackToken, restartAt);
        }

        private async Task PumpAudioAsync(string filePath, double startSeconds, CancellationToken ct)
        {
            NativeAudioPumpResult nativeResult;
            try
            {
                nativeResult = await TryPumpAudioNativeAsync(filePath, startSeconds, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                LogAudio($"{_forgeAudioEngine.EngineName} cancelled.");
                return;
            }
            catch (Exception ex)
            {
                LogAudio($"{_forgeAudioEngine.EngineName} threw (falling back to ffmpeg): {ex.Message}");
                nativeResult = NativeAudioPumpResult.NotHandled;
            }

            if (nativeResult.ReachedEndOfStream)
                return;

            if (_forceAudioPathRefresh)
            {
                _forceAudioPathRefresh = false;
                LogAudio("Audio-path silent refresh applied: restarting ffmpeg audio pump from current position.");
                nativeResult = NativeAudioPumpResult.NotHandled;
            }

            // Either the native path never engaged (unsupported container/codec), or it engaged
            // and decoded successfully up to some point mid-file before hitting an unsupported
            // bitstream feature. In both cases hand off to ffmpeg, seeking to resume exactly where
            // native playback left off so there's no audible gap or restart-from-zero glitch.
            var resumeSeconds = nativeResult.LastPlayedSeconds ?? startSeconds;
            if (nativeResult.LastPlayedSeconds.HasValue)
            {
                LogAudio($"{_forgeAudioEngine.EngineName} stopped mid-file at {resumeSeconds:0.###}s; handing off to ffmpeg from that point.");
            }

            await PumpAudioFfmpegAsync(filePath, resumeSeconds, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Outcome of a native audio pump attempt, used to decide whether/where ffmpeg should
        /// take over. <see cref="ReachedEndOfStream"/> means the native decoder successfully
        /// played the file to completion/cancellation and ffmpeg must NOT be started.
        /// <see cref="LastPlayedSeconds"/>, when set, is the exact timestamp (in source file time)
        /// through which native audio was already played, so ffmpeg can resume seamlessly instead
        /// of restarting from the beginning of the clip.
        /// </summary>
        private readonly struct NativeAudioPumpResult
        {
            public bool ReachedEndOfStream { get; init; }
            public double? LastPlayedSeconds { get; init; }

            public static NativeAudioPumpResult NotHandled => new() { ReachedEndOfStream = false, LastPlayedSeconds = null };
            public static NativeAudioPumpResult Completed => new() { ReachedEndOfStream = true, LastPlayedSeconds = null };
            public static NativeAudioPumpResult StoppedAt(double seconds) => new() { ReachedEndOfStream = false, LastPlayedSeconds = seconds };
        }

        /// <summary>
        /// Native, in-house continuous audio decode path: demuxes sequential samples from the
        /// managed MP4/MOV parser via <see cref="UnifiedAVDecoder"/> and decodes them with the
        /// in-house AAC-LC decoder, pacing output using the container's own presentation
        /// timestamps rather than an external ffmpeg process's realtime I/O. This is the first
        /// step toward eliminating the "two independent clocks" audio/video drift architecture.
        ///
        /// Returns false (no audio emitted, or only a partial attempt logged) whenever the file/
        /// track isn't something the native decoder currently supports, so the caller falls back
        /// to the existing, proven ffmpeg pump - this path must never block or break playback.
        /// </summary>
        private async Task<NativeAudioPumpResult> TryPumpAudioNativeAsync(string filePath, double startSeconds, CancellationToken ct)
        {
            // v1.6 Forge increment: native audio is enabled by default, but can be
            // explicitly disabled for emergency rollback by setting:
            //   OPOP_ENABLE_NATIVE_AUDIO=0 (or false)
            // Fallback safety remains unchanged - any unsupported/failed native decode
            // immediately hands off to ffmpeg at the best known resume point.
            var nativeAudioToggle = Environment.GetEnvironmentVariable("OPOP_ENABLE_NATIVE_AUDIO");
            if (string.Equals(nativeAudioToggle, "0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(nativeAudioToggle, "false", StringComparison.OrdinalIgnoreCase))
            {
                LogAudio($"{_forgeAudioEngine.EngineName}: disabled via OPOP_ENABLE_NATIVE_AUDIO={nativeAudioToggle}; using ffmpeg.");
                return NativeAudioPumpResult.NotHandled;
            }

            const int outChannels = 2;
            const int outSampleRate = 48000;

            var context = await _forgeAudioEngine.OpenAsync(filePath, ct).ConfigureAwait(false);
            if (!context.UsesManagedParser)
            {
                LogAudio($"{_forgeAudioEngine.EngineName}: managed parser unavailable for '{filePath}' ({context.ErrorMessage}); using ffmpeg.");
                return NativeAudioPumpResult.NotHandled;
            }

            var audioTrack = context.Tracks.FirstOrDefault(t => t.TrackType == "audio");
            if (audioTrack == null || !string.Equals(audioTrack.CodecName, "mp4a", StringComparison.OrdinalIgnoreCase))
            {
                LogAudio($"{_forgeAudioEngine.EngineName}: no decodable AAC audio track in '{filePath}'; using ffmpeg.");
                return NativeAudioPumpResult.NotHandled;
            }

            var startSampleIndex = await _forgeAudioEngine.FindSyncSampleAtTimeAsync(
                audioTrack.TrackIndex, (ulong)Math.Max(0, startSeconds * 1000.0), ct).ConfigureAwait(false);

            var sampleData = await _forgeAudioEngine.GetSampleAsync(audioTrack.TrackIndex, startSampleIndex, ct).ConfigureAwait(false);
            if (!_forgeAudioEngine.TryDecodeAacSample(audioTrack.TrackIndex, sampleData, out var frame) || frame == null)
            {
                LogAudio($"{_forgeAudioEngine.EngineName}: probe decode failed at start sample {startSampleIndex} for '{filePath}'; using ffmpeg.");
                return NativeAudioPumpResult.NotHandled;
            }

            LogAudio($"{_forgeAudioEngine.EngineName} engaged: file='{filePath}' track={audioTrack.TrackIndex} codec={audioTrack.CodecName} " +
                $"startSample={startSampleIndex}/{audioTrack.SampleCount} srcRate={frame.SampleRate} srcCh={frame.ChannelCount}.");

            var clock = Stopwatch.StartNew();
            long? basePtsMs = null;
            var chunksSent = 0;
            var sampleIndex = startSampleIndex;
            var lastPlayedSeconds = startSeconds;

            while (!ct.IsCancellationRequested)
            {
                basePtsMs ??= (long)sampleData.PresentationTimeMs;
                var targetElapsedMs = (long)sampleData.PresentationTimeMs - basePtsMs.Value;
                var waitMs = targetElapsedMs - clock.ElapsedMilliseconds;
                if (waitMs > 1)
                {
                    try { await Task.Delay((int)Math.Min(waitMs, 250), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }

                var left = ResampleChannelLinear(frame.Left, frame.SampleRate, outSampleRate);
                var right = frame.Right != null ? ResampleChannelLinear(frame.Right, frame.SampleRate, outSampleRate) : null;
                var interleaved = InterleaveStereo(left, right);

                if (_clipAudioNormalizeEnabled)
                {
                    _clipAudioNormalizer.NormalizeBlock(interleaved, outChannels);
                    _clipAudioPeakNormalizer.NormalizeBlock(interleaved, outChannels);
                }

                var accepted = _outputManager.EnqueueAudioFrame(interleaved, outChannels, outSampleRate);
                if (accepted)
                {
                    Interlocked.Add(ref _audioFramesSent, interleaved.Length / outChannels);
                }
                else
                {
                    LogAudio($"{_forgeAudioEngine.EngineName}: chunk dropped at sample {sampleIndex} - output queue full.");
                }
                chunksSent++;

                // Track exactly how far native playback has gotten (in source file time) so that,
                // if decode fails on a later sample, ffmpeg can resume from here instead of the
                // start of the clip - avoiding both a silent gap and a jarring restart-from-zero.
                lastPlayedSeconds = sampleData.PresentationTimeMs / 1000.0 + sampleData.DurationMs / 1000.0;

                sampleIndex++;
                if (sampleIndex >= audioTrack.SampleCount || ct.IsCancellationRequested)
                    break;

                sampleData = await _forgeAudioEngine.GetSampleAsync(audioTrack.TrackIndex, sampleIndex, ct).ConfigureAwait(false);
                if (sampleData.Data.Length == 0)
                    break;

                if (!_forgeAudioEngine.TryDecodeAacSample(audioTrack.TrackIndex, sampleData, out frame) || frame == null)
                {
                    LogAudio($"{_forgeAudioEngine.EngineName}: decode failed mid-stream at sample {sampleIndex} for '{filePath}' " +
                        $"(played through {lastPlayedSeconds:0.###}s); handing off to ffmpeg to resume from there.");
                    LogAudio($"{_forgeAudioEngine.EngineName} finished early. chunksSent={chunksSent}.");
                    return NativeAudioPumpResult.StoppedAt(lastPlayedSeconds);
                }
            }

            if (ct.IsCancellationRequested)
            {
                LogAudio($"{_forgeAudioEngine.EngineName} cancelled. chunksSent={chunksSent}.");
                return NativeAudioPumpResult.Completed;
            }

            LogAudio($"{_forgeAudioEngine.EngineName} finished. chunksSent={chunksSent}.");
            return NativeAudioPumpResult.Completed;
        }

        /// <summary>
        /// Linear-interpolation resample of one PCM channel from the AAC-LC decoder's native
        /// sample rate to the fixed output rate the rest of the pipeline (output manager, drift
        /// calc) assumes. Not broadcast-grade (no anti-aliasing filter), but adequate as the
        /// first functional step of the native path; can be swapped for a proper polyphase
        /// resampler later without touching callers.
        /// </summary>
        private static float[] ResampleChannelLinear(float[] src, int srcRate, int dstRate)
        {
            if (srcRate == dstRate || src.Length == 0)
                return src;

            var ratio = (double)dstRate / srcRate;
            var dstLen = Math.Max(1, (int)Math.Round(src.Length * ratio));
            var dst = new float[dstLen];

            for (var j = 0; j < dstLen; j++)
            {
                var srcPos = j / ratio;
                var i0 = (int)srcPos;
                if (i0 >= src.Length - 1)
                {
                    dst[j] = src[src.Length - 1];
                    continue;
                }

                var frac = srcPos - i0;
                dst[j] = (float)(src[i0] * (1 - frac) + src[i0 + 1] * frac);
            }

            return dst;
        }

        /// <summary>Interleaves one or two PCM channels into stereo; mono is duplicated to both channels.</summary>
        private static float[] InterleaveStereo(float[] left, float[]? right)
        {
            if (right == null)
            {
                var mono = new float[left.Length * 2];
                for (var i = 0; i < left.Length; i++)
                {
                    mono[2 * i] = left[i];
                    mono[2 * i + 1] = left[i];
                }
                return mono;
            }

            var n = Math.Min(left.Length, right.Length);
            var stereo = new float[n * 2];
            for (var i = 0; i < n; i++)
            {
                stereo[2 * i] = left[i];
                stereo[2 * i + 1] = right[i];
            }
            return stereo;
        }

        private async Task PumpAudioFfmpegAsync(string filePath, double startSeconds, CancellationToken ct)
        {
            try
            {
                var ffmpegPath = FindFfmpegPath();
                if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
                {
                    var msg = "Playback audio pump skipped: ffmpeg not found.";
                    Debug.WriteLine(msg);
                    LogAudio(msg);
                    return;
                }

                LogAudio($"PumpAudioAsync using ffmpeg '{ffmpegPath}'.");

                const int channels = 2;
                const int sampleRate = 48000;
                const int framesPerChunk = 1024;
                const int bytesPerSample = 4;
                var bytesPerChunk = framesPerChunk * channels * bytesPerSample;

                var seekArg = Math.Max(0, startSeconds).ToString("0.###", CultureInfo.InvariantCulture);
                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = $"-v error -nostats -ss {seekArg} -re -i \"{filePath}\" -vn -f f32le -acodec pcm_f32le -ac {channels} -ar {sampleRate} pipe:1",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = false,
                    CreateNoWindow = true
                };

                using var process = Process.Start(psi);
                if (process == null)
                {
                    LogAudio("PumpAudioAsync failed: Process.Start returned null.");
                    return;
                }

                using var stream = process.StandardOutput.BaseStream;
                var byteBuffer = new byte[bytesPerChunk];

                var chunksSent = 0;
                while (!ct.IsCancellationRequested)
                {
                    var read = 0;
                    while (read < byteBuffer.Length && !ct.IsCancellationRequested)
                    {
                        var n = await stream.ReadAsync(byteBuffer, read, byteBuffer.Length - read, ct).ConfigureAwait(false);
                        if (n <= 0)
                            break;
                        read += n;
                    }

                    if (read <= 0)
                        break;

                    var sampleCount = read / bytesPerSample;
                    sampleCount -= sampleCount % channels;
                    if (sampleCount <= 0)
                        continue;

                    var samples = new float[sampleCount];
                    Buffer.BlockCopy(byteBuffer, 0, samples, 0, sampleCount * bytesPerSample);
                    if (_clipAudioNormalizeEnabled)
                    {
                        _clipAudioNormalizer.NormalizeBlock(samples, (uint)channels);
                        _clipAudioPeakNormalizer.NormalizeBlock(samples, (uint)channels);
                    }
                    var accepted = _outputManager.EnqueueAudioFrame(samples, channels, sampleRate);
                    if (accepted)
                    {
                        // Only count frames actually accepted into the output queue.
                        // Counting frames merely read from ffmpeg (even if dropped due
                        // to a transient queue backup) made the drift calculation think
                        // audio was further along than what was truly reaching NDI,
                        // which delayed detection and caused a larger, more audible
                        // corrective restart/pop once drift was finally noticed.
                        Interlocked.Add(ref _audioFramesSent, sampleCount / channels);
                    }
                    else
                    {
                        LogAudio($"PumpAudioAsync: audio chunk dropped ({sampleCount / channels} samples/ch) - output queue full.");
                    }
                    chunksSent++;
                }

                try
                {
                    if (!process.HasExited)
                        process.Kill();
                }
                catch { }

                LogAudio($"PumpAudioAsync finished. chunksSent={chunksSent}.");
            }
            catch (OperationCanceledException)
            {
                LogAudio("PumpAudioAsync cancelled.");
            }
            catch (Exception ex)
            {
                var msg = $"Playback audio pump error: {ex.Message}";
                Debug.WriteLine(msg);
                LogAudio(msg);
            }
        }

        private static void LogAudio(string message)
        {
            try
            {
                File.AppendAllText(AudioLogPath, $"{DateTime.UtcNow:O} {message}{Environment.NewLine}");
            }
            catch
            {
            }
        }

        private static string? FindFfmpegPath()
        {
            var explicitPath = Environment.GetEnvironmentVariable("OPOP_FFMPEG_PATH");
            if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            {
                return explicitPath;
            }

            try
            {
                var baseDir = AppContext.BaseDirectory ?? string.Empty;
                var dir = new DirectoryInfo(baseDir);
                for (var i = 0; i < 8 && dir != null; i++)
                {
                    var probe = new[]
                    {
                        Path.Combine(dir.FullName, "ffmpeg.exe"),
                        Path.Combine(dir.FullName, "ffmpeg", "ffmpeg.exe"),
                        Path.Combine(dir.FullName, "bin", "ffmpeg.exe"),
                        Path.Combine(dir.FullName, "ffmpeg-master-latest-win64-gpl-shared", "bin", "ffmpeg.exe"),
                        Path.Combine(dir.FullName, "playout.editor", "ffmpeg", "ffmpeg.exe")
                    };

                    foreach (var candidate in probe)
                    {
                        try
                        {
                            if (File.Exists(candidate))
                                return candidate;
                        }
                        catch { }
                    }

                    dir = dir.Parent;
                }
            }
            catch { }

            // Check VLC installation directory (may have ffmpeg bundled)
            try
            {
                var vlcPaths = new[]
                {
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "VideoLAN", "VLC", "ffmpeg.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ffmpeg", "bin", "ffmpeg.exe"),
                    @"C:\ffmpeg\bin\ffmpeg.exe",
                    @"C:\ffmpeg\ffmpeg.exe"
                };

                foreach (var candidate in vlcPaths)
                {
                    try
                    {
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch { }
                }
            }
            catch { }

            var path = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(path))
            {
                foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        var candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                        if (File.Exists(candidate))
                            return candidate;
                    }
                    catch { }
                }
            }

            return null;
        }

        /// <summary>
        /// Generate a test frame with status information.
        /// In production, this would extract actual frames from MediaElement.
        /// </summary>
        private BitmapSource GenerateTestFrame(int width, int height, out byte[] bgraPixels)
        {
            var bitmap = new WriteableBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            bgraPixels = new byte[width * height * 4];

            // Fill with dark blue background
            for (int i = 0; i < bgraPixels.Length; i += 4)
            {
                bgraPixels[i] = 50;       // B (blue-ish)
                bgraPixels[i + 1] = 100;  // G
                bgraPixels[i + 2] = 200;  // R
                bgraPixels[i + 3] = 255;  // A
            }

            // Draw a simple border and text indication
            // Top border (green if playing)
            byte borderColor = State == PlayState.Playing ? (byte)0 : (byte)100;
            for (int x = 0; x < width; x++)
            {
                int idx = x * 4;
                bgraPixels[idx] = borderColor;      // B
                bgraPixels[idx + 1] = 255;          // G (green)
                bgraPixels[idx + 2] = borderColor;  // R
                bgraPixels[idx + 3] = 255;          // A
            }

            bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, width, height), bgraPixels, width * 4, 0);
            return bitmap;
        }

        private static byte[] ConvertBgraToRgba(byte[] bgra)
        {
            var rgba = new byte[bgra.Length];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                rgba[i + 0] = bgra[i + 2]; // R
                rgba[i + 1] = bgra[i + 1]; // G
                rgba[i + 2] = bgra[i + 0]; // B
                rgba[i + 3] = bgra[i + 3]; // A
            }
            return rgba;
        }

        public void Dispose()
        {
            try { StopOutputs(); } catch { }
            _playbackCts?.Cancel();
            StopAudioPump();
            try { _playbackTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
            _playbackCts?.Dispose();
            _outputManager?.Dispose();
            try { _forgeAudioEngine?.Dispose(); } catch { }
        }
    }
}
