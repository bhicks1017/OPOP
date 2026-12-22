using System.Windows;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using System.Threading;
using System.Reflection;
using OPOP.Core.Models;
using OPOP.Core.Services;
using OpenCvSharp;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace OPOP.Server
{
    public partial class MainWindow : System.Windows.Window
    {
        // last frame timestamp per live slot (Stopwatch ticks)
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> LastFrameTimestampBySlot = new System.Collections.Concurrent.ConcurrentDictionary<int, long>();
        public ObservableCollection<InputViewModel> Inputs { get; } = new ObservableCollection<InputViewModel>();
        public ObservableCollection<InputViewModel> Outputs { get; } = new ObservableCollection<InputViewModel>();

        private OPOP.Core.IPC.NamedPipeIpcServer? _ipcServer;
        private OPOP.Core.IPC.NamedPipeIpcServer? _liveStatusIpcServer;
        private IPlaybackEngine? _playback;
        private readonly LiveInputManager _liveInputManager = new LiveInputManager();
        private string _currentPlayingTitle = "No media playing";
        private string? _nextPlayingTitleHint;
        private bool _isPlaying = false;
        private bool _isHoldScreenActive;
        private readonly string _incomingMediaDirectory = Path.Combine(Path.GetTempPath(), "OPOP", "IncomingMedia");
        private readonly string _outputsConfigPath = Path.Combine(AppContext.BaseDirectory, "outputs.json");
        private readonly string _outputEncodingConfigPath = Path.Combine(AppContext.BaseDirectory, "output_encoding.json");
        private OPOP.Core.Models.OutputEncodingSettings _outputEncodingSettings = new OPOP.Core.Models.OutputEncodingSettings();
        private readonly DispatcherTimer _playbackUiTimer = new DispatcherTimer();
        private readonly DispatcherTimer _outputSendTimer = new DispatcherTimer();
        private readonly Dictionary<string, CancellationTokenSource> _captureCtsByInputId = new();
        private volatile bool _isShuttingDown;
        private readonly Dictionary<string, Task> _captureTaskByInputId = new();
        private double _liveAudioGain = 1.0;
        private bool _liveAudioNormalizeEnabled = true;
        private bool _clipAudioNormalizeEnabled = true;
        private double _liveAudioTargetPeak = 0.25;
        private readonly Dictionary<int, BitmapSource> _latestLiveFrameBySlot = new();
        private string? _activeProgramLiveInputId;
        private int _activeProgramLiveSlot = -1;
        private DateTime _lastActiveLiveSignalUtc = DateTime.MinValue;
        private DateTime _activeProgramLiveStartedUtc = DateTime.MinValue;
        private double? _activeProgramLiveDurationSeconds;
        private static readonly TimeSpan LiveSignalLossTimeout = TimeSpan.FromSeconds(10);
        private int _canvasSourceCount = 4;
        private Stretch _livePreviewStretch = Stretch.UniformToFill;
        private readonly Dictionary<InputViewModel, OPOP.Core.Interfaces.IOutput> _outputsByVm = new();
        private readonly Dictionary<string, DateTime> _ndiAudioSeenByInputId = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _ndiAudioStatusByInputId = new(StringComparer.Ordinal);
        private UpdateCheckService? _updateCheckService;
        private string? _ndiTargetResolution = null;  // Persisted NDI input resolution preference (e.g., "1280x720")
        private bool _ndiUseAutoDetect = true;  // If true, use source native resolution; if false, rescale to _ndiTargetResolution

        public MainWindow()
        {            Title = $"OPOP Server {InputViewModel.GetDisplayVersion()}";
            InitializeComponent();
            InputsList.ItemsSource = Inputs;
            OutputsList.ItemsSource = Outputs;
            Outputs.CollectionChanged += Outputs_CollectionChanged;

            // Load previously configured inputs.
            foreach (var live in _liveInputManager.Inputs)
            {
                Inputs.Add(new InputViewModel
                {
                    Name = live.Name,
                    Level = 0,
                    Enabled = true,
                    LiveInputId = live.Id,
                    SourceType = live.SourceType,
                    SourceLocation = live.SourceLocation,
                    SourceSlot = Math.Clamp(live.SourceSlot, 1, 8)
                });
            }

            LoadSavedOutputs();
            LoadOutputEncodingSettings();

            // Load NDI input resolution preference from persisted settings
            try
            {
                var settingsService = new SettingsService();
                var settings = EnsureServerStartupDefaults(settingsService);
                _ndiTargetResolution = settings.NdiResolution ?? "1280x720";
                _ndiUseAutoDetect = settings.NdiUseAutoDetect;
                System.Diagnostics.Debug.WriteLine($"NDI Resolution Settings: target={_ndiTargetResolution}, autoDetect={_ndiUseAutoDetect}");

                var launchOnStartup = settings.ServerLaunchOnWindowsStartup ?? settings.LaunchOnWindowsStartup;
                ChkLaunchOnStartup.IsChecked = launchOnStartup;
                ApplyAutoStartSetting(settings);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to load NDI resolution settings: {ex.Message}");
                _ndiTargetResolution = "1280x720";
            }

            // start playback engine: unified LibVLC engine when enabled via settings,
            // otherwise the legacy MediaElement + ffmpeg-audio engine.
            bool useLibVlc = false;
            try
            {
                var engineSettingsService = new SettingsService();
                useLibVlc = engineSettingsService.GetSettings().UseLibVlcEngine;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to load UseLibVlcEngine setting: {ex.Message}");
            }

            if (useLibVlc)
            {
                var vlc = new VlcPlaybackService();
                vlc.AttachVideoView(VlcVideoView);
                VlcVideoView.Visibility = Visibility.Visible;
                VideoPlayer.Visibility = Visibility.Collapsed;
                _playback = vlc;
            }
            else
            {
                var legacy = new PlaybackService();
                legacy.SetMediaElement(VideoPlayer);  // Pass the MediaElement to PlaybackService
                VideoPlayer.Visibility = Visibility.Visible;
                VlcVideoView.Visibility = Visibility.Collapsed;
                _playback = legacy;
            }

            // Force the legacy clip engine for now. The LibVLC VideoView renders through a
            // native surface that does not flow into the existing WPF composite capture path,
            // so clips can appear in the server UI while producing no program video output.
            // The legacy PlaybackService continues to feed both clip video and clip audio into
            // the established output pipeline, while live NDI remains on its current working path.
            if (_playback is VlcPlaybackService)
            {
                try { _playback.Dispose(); } catch { }
                var legacy = new PlaybackService();
                legacy.SetMediaElement(VideoPlayer);
                VideoPlayer.Visibility = Visibility.Visible;
                VlcVideoView.Visibility = Visibility.Collapsed;
                _playback = legacy;
            }
            VideoPlayer.IsMuted = ChkMuteMonitor.IsChecked == true;
            VideoPlayer.Volume = Math.Clamp(SldMonitorVolume.Value / 100.0, 0.0, 1.0);
            TxtMonitorVolume.Text = $"{Math.Round(SldMonitorVolume.Value):0}%";
            if (Math.Abs(SldLiveAudioGain.Value - 100.0) < 0.001)
                SldLiveAudioGain.Value = 100.0;
            TxtLiveAudioGain.Text = $"{Math.Round(SldLiveAudioGain.Value):0}%";
            _liveAudioGain = Math.Clamp(SldLiveAudioGain.Value / 100.0, 0.0, 2.0);

            _playback.AudioLevelChanged += OnProgramAudioLevelChanged;

            // Load persisted normalize setting, or default to true
            try
            {
                var settingsService = new SettingsService();
                _liveAudioNormalizeEnabled = settingsService.GetSetting("NormalizeEnabled", true);
                ChkLiveNormalize.IsChecked = _liveAudioNormalizeEnabled;
                _clipAudioNormalizeEnabled = settingsService.GetSetting("ClipNormalizeEnabled", true);
                ChkClipNormalize.IsChecked = _clipAudioNormalizeEnabled;
                _playback.SetClipAudioNormalizeEnabled(_clipAudioNormalizeEnabled);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to load normalize setting: {ex.Message}");
                _liveAudioNormalizeEnabled = true;
                ChkLiveNormalize.IsChecked = true;
                _clipAudioNormalizeEnabled = true;
                ChkClipNormalize.IsChecked = true;
                _playback.SetClipAudioNormalizeEnabled(true);
            }

            // Ensure any existing outputs that are enabled are created in the playback service BEFORE starting outputs
            foreach (var o in Outputs)
            {
                HookOutputViewModel(o);
            }

            _playback.StartOutputs(_outputEncodingSettings.Width, _outputEncodingSettings.Height, _outputEncodingSettings.FrameRate);

            _playbackUiTimer.Interval = TimeSpan.FromMilliseconds(200);
            _playbackUiTimer.Tick += PlaybackUiTimer_Tick;
            _playbackUiTimer.Start();

            _outputSendTimer.Interval = TimeSpan.FromMilliseconds(33);
            _outputSendTimer.Tick += OutputSendTimer_Tick;
            _outputSendTimer.Start();

            CmbCanvasSources.SelectedIndex = 3;
            CmbPreviewFit.SelectedIndex = 0;
            ApplyCanvasSourceCount(4);
            ApplyLivePreviewStretch();
            try
            {
                HydrateLiveCaptureInputs();
            }
            catch (Exception ex)
            {
                // Surface unexpected errors during live input hydration and log for diagnosis.
                try
                {
                    var logPath = Path.Combine(Path.GetTempPath(), "opop-startup.log");
                    File.AppendAllText(logPath, $"{DateTime.UtcNow:O} HydrateLiveCaptureInputs exception: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}\n\n");
                }
                catch { }
            }

            // Always run diagnostics to enumerate available capture devices and NDI sources
            // so a missing hardware/input can be diagnosed in the startup log. Keep helpers local.
            try
            {
                void EnumerateAndLogCaptureDevices()
                {
                    try
                    {
                        var logPath = Path.Combine(Path.GetTempPath(), "opop-startup.log");
                        File.AppendAllText(logPath, $"{DateTime.UtcNow:O} Enumerating capture devices...\n");
                        var devices = AddInputWindow.DiscoverCaptureSourceNames();
                        File.AppendAllText(logPath, $"{DateTime.UtcNow:O} Found {devices.Count} capture device entries.\n");
                    }
                    catch { }
                }

                void TryDetectNdiSources()
                {
                    try
                    {
                        var logPath = Path.Combine(Path.GetTempPath(), "opop-startup.log");
                        File.AppendAllText(logPath, $"{DateTime.UtcNow:O} Detecting NDI sources...\n");
                        var ok = OPOP.NDI.NDISourceDiscovery.TryDiscoverSourceNames(out var names, out var diag);
                        File.AppendAllText(logPath, $"{DateTime.UtcNow:O} NDI discovery ok={ok}. diag={diag}\n");
                        if (ok && names != null)
                        {
                            foreach (var n in names)
                                File.AppendAllText(logPath, $"NDI: {n}\n");
                        }
                    }
                    catch { }
                }

                EnumerateAndLogCaptureDevices();
                TryDetectNdiSources();
            }
            catch { }

            Directory.CreateDirectory(_incomingMediaDirectory);

            // start IPC servers
            _ipcServer = new OPOP.Core.IPC.NamedPipeIpcServer("PlayoutPipe");
            _ipcServer.OnCommandAsync = OnIpcCommandAsync;
            _ipcServer.ClientConnectionChanged += OnClientConnectionChanged;
            _ = Task.Run(() => _ipcServer.StartAsync());

            _liveStatusIpcServer = new OPOP.Core.IPC.NamedPipeIpcServer("PlayoutPipe.Live");
            _liveStatusIpcServer.OnCommandAsync = OnIpcCommandAsync;
            _ = Task.Run(() => _liveStatusIpcServer.StartAsync());

            // Initialize update check service
            _updateCheckService = new UpdateCheckService("bhicks1017/OPOP");
            _ = CheckForUpdatesAsync(); // Fire and forget, no await needed

            // Update status displays
            UpdateStatusDisplays();
        }

        private OPOP.Core.Services.AppSettings EnsureServerStartupDefaults(SettingsService settingsService)
        {
            var settings = settingsService.GetSettings();
            var changed = false;

            if (!settings.ServerLaunchOnWindowsStartup.HasValue)
            {
                settings.ServerLaunchOnWindowsStartup = true;
                changed = true;
            }

            if (settings.ServerLaunchOnWindowsStartup == true && !settings.LaunchOnWindowsStartup)
            {
                settings.LaunchOnWindowsStartup = true;
                changed = true;
            }

            if (changed)
            {
                settingsService.SaveSettings(settings);
            }

            return settings;
        }

        /// <summary>
        /// Syncs the Windows HKCU Run registry entry for this server with the persisted
        /// LaunchOnWindowsStartup setting, so an unattended reboot/power loss will relaunch
        /// the server automatically when enabled.
        /// </summary>
        private void ApplyAutoStartSetting(OPOP.Core.Services.AppSettings settings)
        {
            try
            {
                var launchOnStartup = settings.ServerLaunchOnWindowsStartup ?? settings.LaunchOnWindowsStartup;
                var exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(exePath))
                    return;

                OPOP.Core.Services.AutoStartService.SetAutoStart("OPOP.Server", exePath, launchOnStartup);
                ValidateAutoStartRegistration(launchOnStartup, exePath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AUTO-START] Failed to apply setting: {ex.Message}");
            }
        }

        private void ValidateAutoStartRegistration(bool shouldBeEnabled, string exePath)
        {
            try
            {
                var isEnabled = OPOP.Core.Services.AutoStartService.IsAutoStartEnabled("OPOP.Server");
                var rawCommand = OPOP.Core.Services.AutoStartService.GetAutoStartCommand("OPOP.Server");
                var expectedCommand = $"\"{exePath}\"";
                var commandMatches = string.Equals(rawCommand, expectedCommand, StringComparison.OrdinalIgnoreCase);

                if (!shouldBeEnabled)
                {
                    if (isEnabled)
                    {
                        Debug.WriteLine($"[AUTO-START] Drift detected: setting disabled but HKCU Run entry exists. Value='{rawCommand}'.");
                    }
                    return;
                }

                if (!isEnabled || !commandMatches)
                {
                    Debug.WriteLine($"[AUTO-START] Drift detected: expected '{expectedCommand}', actual '{rawCommand ?? "<missing>"}'. Settings file: new SettingsService().SettingsFilePath");
                    TxtIpcStatus.Text = "Startup registration check failed. Use Repair Startup to re-register.";
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AUTO-START] Validation failed: {ex.Message}");
            }
        }

        private void RepairStartupRegistration()
        {
            try
            {
                var settingsService = new SettingsService();
                var settings = settingsService.GetSettings();
                var launchOnStartup = settings.ServerLaunchOnWindowsStartup ?? settings.LaunchOnWindowsStartup;
                var exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(exePath))
                    return;

                OPOP.Core.Services.AutoStartService.SetAutoStart("OPOP.Server", exePath, launchOnStartup);
                ValidateAutoStartRegistration(launchOnStartup, exePath);
                TxtIpcStatus.Text = launchOnStartup ? "Startup repaired." : "Startup is disabled.";
            }
            catch (Exception ex)
            {
                TxtIpcStatus.Text = $"Startup repair failed: {ex.Message}";
            }
        }

        private void UpdateNowPlaying(string title, bool isPlaying, bool isLiveProgram = false)
        {
            Dispatcher.Invoke(() =>
            {
                _currentPlayingTitle = title;
                _isPlaying = isPlaying;
                TxtNowPlaying.Text = title;
                TxtPlaybackStatus.Text = isPlaying ? "● PLAYING" : "● STOPPED";
                TxtPlaybackStatus.Foreground = isPlaying ? new SolidColorBrush(Color.FromRgb(0, 255, 0)) : new SolidColorBrush(Color.FromRgb(255, 68, 68));

                if (isPlaying)
                {
                    if (isLiveProgram)
                    {
                        CompositePreview.Visibility = Visibility.Visible;
                        if (_activeProgramLiveSlot > 0 && _latestLiveFrameBySlot.TryGetValue(_activeProgramLiveSlot, out var liveFrame))
                        {
                            CompositePreview.Source = liveFrame;
                            TxtCompositeStatus.Visibility = Visibility.Collapsed;
                        }
                        else
                        {
                            CompositePreview.Source = null;
                            TxtCompositeStatus.Text = "Waiting for live source...";
                            TxtCompositeStatus.Visibility = Visibility.Visible;
                        }
                    }
                    else
                    {
                        TxtCompositeStatus.Visibility = Visibility.Collapsed;
                        CompositePreview.Visibility = Visibility.Collapsed;
                    }
                }
                else
                {
                    CompositePreview.Visibility = Visibility.Visible;
                }

                UpdatePlayingNext();
            });
        }

        private void UpdatePlayingNext()
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(_nextPlayingTitleHint))
                {
                    TxtPlayingNext.Text = _nextPlayingTitleHint;
                    return;
                }

                var playlist = _playback?.CurrentPlaylist;
                var index = _playback?.CurrentIndex ?? -1;

                if (playlist == null || index < 0 || index + 1 >= playlist.Items.Count)
                {
                    TxtPlayingNext.Text = "--";
                    return;
                }

                var nextItem = playlist.Items[index + 1];
                TxtPlayingNext.Text = nextItem.Title ?? Path.GetFileName(nextItem.Id);
            }
            catch
            {
                TxtPlayingNext.Text = "--";
            }
        }

        private DateTime _lastProgramMeterUiUpdateUtc = DateTime.MinValue;

        private void OnProgramAudioLevelChanged(float peakLeft, float peakRight)
        {
            // Throttle UI updates - audio callbacks fire far more often than the
            // meter visually needs to refresh, and Dispatcher.Invoke on every block
            // would add needless UI-thread pressure.
            var now = DateTime.UtcNow;
            if ((now - _lastProgramMeterUiUpdateUtc).TotalMilliseconds < 50)
                return;
            _lastProgramMeterUiUpdateUtc = now;

            var leftPercent = Math.Clamp((20.0 * Math.Log10(Math.Max(peakLeft, 0.000001f)) + 60.0) * (100.0 / 60.0), 0, 100);
            var rightPercent = Math.Clamp((20.0 * Math.Log10(Math.Max(peakRight, 0.000001f)) + 60.0) * (100.0 / 60.0), 0, 100);

            Dispatcher.BeginInvoke(() =>
            {
                PgmMeterLeft.Value = leftPercent;
                PgmMeterRight.Value = rightPercent;
            });
        }

        private void ClearActiveLiveProgram()
        {
            _activeProgramLiveInputId = null;
            _activeProgramLiveSlot = -1;
            _lastActiveLiveSignalUtc = DateTime.MinValue;
            _activeProgramLiveStartedUtc = DateTime.MinValue;
            _activeProgramLiveDurationSeconds = null;
        }

        private bool TryResolveLiveInputForPlayback(PlaylistItem playlistItem, out LiveInput liveInput)
        {
            liveInput = null!;

            var liveId = string.IsNullOrWhiteSpace(playlistItem.LiveSourceId)
                ? playlistItem.Id
                : playlistItem.LiveSourceId;

            if (string.IsNullOrWhiteSpace(liveId))
                return false;

            var existingInput = _liveInputManager.Inputs.FirstOrDefault(i => string.Equals(i.Id, liveId, StringComparison.Ordinal));
            if (existingInput != null)
            {
                liveInput = existingInput;
                return true;
            }

            var vm = Inputs.FirstOrDefault(i => string.Equals(i.LiveInputId, liveId, StringComparison.Ordinal));

            // Fallback: the playlist item's LiveSourceId no longer matches any configured input
            // (e.g. an older playlist saved before a duplicate re-add changed the input's Id).
            // Try to recover by matching on the item's title against a configured input's name,
            // so the live source still resolves instead of failing with "Live input not found".
            if (vm == null && !string.IsNullOrWhiteSpace(playlistItem.Title))
            {
                vm = Inputs.FirstOrDefault(i => string.Equals(i.Name?.Trim(), playlistItem.Title!.Trim(), StringComparison.OrdinalIgnoreCase));
            }

            if (vm == null)
                return false;

            liveInput = new LiveInput
            {
                Id = vm.LiveInputId ?? liveId,
                Name = vm.Name,
                SourceType = vm.SourceType,
                SourceLocation = vm.SourceLocation,
                SourceSlot = Math.Clamp(vm.SourceSlot, 1, 8)
            };

            return true;
        }

        private async Task<OPOP.Core.IPC.IpcResponse> PlayLiveInputAsync(PlaylistItem playlistItem)
        {
            if (!TryResolveLiveInputForPlayback(playlistItem, out var liveInput))
                return new OPOP.Core.IPC.IpcResponse(false, "Live input not found");

            if (_playback != null)
            {
                _playback.RefreshAudioPathSilently();
                await _playback.StopAsync().ConfigureAwait(false);
            }

            _activeProgramLiveInputId = liveInput.Id;
            _activeProgramLiveSlot = Math.Clamp(liveInput.SourceSlot, 1, 8);
            _lastActiveLiveSignalUtc = DateTime.UtcNow;
            _activeProgramLiveStartedUtc = DateTime.UtcNow;
            _activeProgramLiveDurationSeconds = playlistItem.DurationSeconds.HasValue && playlistItem.DurationSeconds.Value > 0
                ? playlistItem.DurationSeconds.Value
                : null;

            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    VideoPlayer.Stop();
                    VideoPlayer.Source = null;
                }
                catch
                {
                }

                CompositePreview.Visibility = Visibility.Visible;
                if (_latestLiveFrameBySlot.TryGetValue(_activeProgramLiveSlot, out var frame))
                {
                    CompositePreview.Source = frame;
                    TxtCompositeStatus.Visibility = Visibility.Collapsed;
                }
                else
                {
                    CompositePreview.Source = null;
                    TxtCompositeStatus.Text = $"LIVE: {liveInput.Name}";
                    TxtCompositeStatus.Visibility = Visibility.Visible;
                }
            }));

            UpdateNowPlaying(playlistItem.Title ?? liveInput.Name, true, isLiveProgram: true);
            return new OPOP.Core.IPC.IpcResponse(true, $"Live source switched to slot {_activeProgramLiveSlot}");
        }

        private void UpdatePreviewFrame(BitmapSource frame)
        {
            Dispatcher.Invoke(() =>
            {
                CompositePreview.Source = frame;
                TxtCompositeStatus.Visibility = Visibility.Collapsed;
            });
        }

        private void OutputSendTimer_Tick(object? sender, EventArgs e)
        {
            if (_isShuttingDown)
                return;

            TrySendCompositeFrameToOutputs();
        }

        private void TrySendCompositeFrameToOutputs()
        {
            if (_isShuttingDown || _playback == null || _outputsByVm.Count == 0)
                return;

            try
            {
                var outputFrame = CreateOutputWatermarkedFrame();
                var bgra = outputFrame.Format == PixelFormats.Bgra32
                    ? outputFrame
                    : new FormatConvertedBitmap(outputFrame, PixelFormats.Bgra32, null, 0);

                var width = Math.Max(1, bgra.PixelWidth);
                var height = Math.Max(1, bgra.PixelHeight);
                var stride = width * 4;
                var bgraBytes = new byte[stride * height];
                bgra.CopyPixels(bgraBytes, stride, 0);

                var rgba = ConvertBgraToRgba(bgraBytes);
                _playback.EnqueueFrame(rgba, width, height);
            }
            catch
            {
                // keep preview/output path resilient
            }
        }

        private BitmapSource CreateOutputWatermarkedFrame()
        {
            if (_isShuttingDown || !IsLoaded || CompositeOutputSurface == null)
                throw new InvalidOperationException("Composite output surface is not available during shutdown.");

            var (targetWidth, targetHeight) = ResolveConfiguredOutputResolution();
            var surfaceWidth = Math.Max(1, (int)Math.Round(CompositeOutputSurface.ActualWidth));
            var surfaceHeight = Math.Max(1, (int)Math.Round(CompositeOutputSurface.ActualHeight));

            if (surfaceWidth <= 1 || surfaceHeight <= 1)
                throw new InvalidOperationException("Composite output surface has no renderable size.");

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var surfaceBrush = new VisualBrush(CompositeOutputSurface)
                {
                    Stretch = Stretch.Fill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center
                };

                dc.DrawRectangle(surfaceBrush, null, new System.Windows.Rect(0, 0, targetWidth, targetHeight));
            }

            var rtb = new RenderTargetBitmap(targetWidth, targetHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        private (int Width, int Height) ResolveConfiguredOutputResolution()
        {
            foreach (var vm in Outputs)
            {
                if (!vm.Enabled || vm.SourceType != LiveSourceType.NDI)
                    continue;

                if (TryParseResolution(vm.SourceLocation, out var width, out var height))
                    return (width, height);
            }

            return (1920, 1080);
        }

        private static bool TryParseResolution(string? value, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (string.IsNullOrWhiteSpace(value))
                return false;

            var match = Regex.Match(value, "^(\\d+)x(\\d+)$", RegexOptions.IgnoreCase);
            if (!match.Success)
                return false;

            if (!int.TryParse(match.Groups[1].Value, out width) || !int.TryParse(match.Groups[2].Value, out height))
                return false;

            width = Math.Max(1, width);
            height = Math.Max(1, height);
            return true;
        }

        private static string FormatTimeSpan(TimeSpan value)
        {
            if (value < TimeSpan.Zero)
                value = TimeSpan.Zero;
            return value.ToString(@"hh\:mm\:ss");
        }

        private void PlaybackUiTimer_Tick(object? sender, EventArgs e)
        {
            try
            {
                if (_activeProgramLiveSlot > 0)
                {
                    TxtPlaybackPosition.Text = "00:00:00";
                    TxtPlaybackDuration.Text = "00:00:00";
                    CompositePreview.Visibility = Visibility.Visible;

                    if (_isPlaying && !_latestLiveFrameBySlot.ContainsKey(_activeProgramLiveSlot))
                    {
                        TxtCompositeStatus.Text = "Waiting for live source...";
                        TxtCompositeStatus.Visibility = Visibility.Visible;
                    }

                    return;
                }

                if (VideoPlayer.Source == null)
                {
                    TxtPlaybackPosition.Text = "00:00:00";
                    TxtPlaybackDuration.Text = "00:00:00";
                    return;
                }

                var pos = VideoPlayer.Position;
                var dur = VideoPlayer.NaturalDuration.HasTimeSpan ? VideoPlayer.NaturalDuration.TimeSpan : TimeSpan.Zero;

                TxtPlaybackPosition.Text = FormatTimeSpan(pos);
                TxtPlaybackDuration.Text = FormatTimeSpan(dur);

                if (_isPlaying)
                {
                    TxtCompositeStatus.Visibility = Visibility.Collapsed;
                    CompositePreview.Visibility = Visibility.Collapsed;
                }

                UpdatePlayingNext();
            }
            catch
            {
                // Keep UI timer resilient.
            }
        }

        private void UpdateLivePreview(int channelIndex, BitmapSource frame, string status)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                _latestLiveFrameBySlot[Math.Clamp(channelIndex, 1, 8)] = frame;

                switch (channelIndex)
                {
                    case 1:
                        LivePreview1.Source = frame;
                        TxtLive1Status.Text = status;
                        TxtLive1Audio.Text = GetSlotAudioText(1);
                        break;
                    case 2:
                        LivePreview2.Source = frame;
                        TxtLive2Status.Text = status;
                        TxtLive2Audio.Text = GetSlotAudioText(2);
                        break;
                    case 3:
                        LivePreview3.Source = frame;
                        TxtLive3Status.Text = status;
                        TxtLive3Audio.Text = GetSlotAudioText(3);
                        break;
                    case 4:
                        LivePreview4.Source = frame;
                        TxtLive4Status.Text = status;
                        TxtLive4Audio.Text = GetSlotAudioText(4);
                        break;
                    case 5:
                        LivePreview5.Source = frame;
                        TxtLive5Status.Text = status;
                        TxtLive5Audio.Text = GetSlotAudioText(5);
                        break;
                    case 6:
                        LivePreview6.Source = frame;
                        TxtLive6Status.Text = status;
                        TxtLive6Audio.Text = GetSlotAudioText(6);
                        break;
                    case 7:
                        LivePreview7.Source = frame;
                        TxtLive7Status.Text = status;
                        TxtLive7Audio.Text = GetSlotAudioText(7);
                        break;
                    case 8:
                        LivePreview8.Source = frame;
                        TxtLive8Status.Text = status;
                        TxtLive8Audio.Text = GetSlotAudioText(8);
                        break;
                }

                if (_isPlaying && _activeProgramLiveSlot == channelIndex)
                {
                    CompositePreview.Source = frame;
                    CompositePreview.Visibility = Visibility.Visible;
                    TxtCompositeStatus.Visibility = Visibility.Collapsed;
                }
            }));
        }

        private void CmbCanvasSources_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (CmbCanvasSources.SelectedItem is System.Windows.Controls.ComboBoxItem item
                && int.TryParse(item.Content?.ToString(), out var count))
            {
                ApplyCanvasSourceCount(count);
            }
        }

        private void CmbPreviewFit_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (CmbPreviewFit.SelectedItem is not System.Windows.Controls.ComboBoxItem item)
                return;

            _livePreviewStretch = string.Equals(item.Content?.ToString(), "Letterbox", StringComparison.OrdinalIgnoreCase)
                ? Stretch.Uniform
                : Stretch.UniformToFill;

            ApplyLivePreviewStretch();
        }

        private void ChkMuteMonitor_Checked(object sender, RoutedEventArgs e)
        {
            VideoPlayer.IsMuted = ChkMuteMonitor.IsChecked == true;
        }

        private void SldMonitorVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // Guard against ValueChanged firing during InitializeComponent when controls
            // like TxtMonitorVolume may not yet be assigned.
            if (TxtMonitorVolume == null)
                return;

            var volumePercent = Math.Round(SldMonitorVolume.Value);
            TxtMonitorVolume.Text = $"{volumePercent:0}%";
            VideoPlayer.Volume = Math.Clamp(SldMonitorVolume.Value / 100.0, 0.0, 1.0);
        }

        private void ChkLiveNormalize_Checked(object sender, RoutedEventArgs e)
        {
            _liveAudioNormalizeEnabled = ChkLiveNormalize.IsChecked == true;

            // Persist the normalize setting
            try
            {
                var settingsService = new SettingsService();
                settingsService.SetSetting("NormalizeEnabled", _liveAudioNormalizeEnabled);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save normalize setting: {ex.Message}");
            }
        }

        private void ChkClipNormalize_Checked(object sender, RoutedEventArgs e)
        {
            _clipAudioNormalizeEnabled = ChkClipNormalize.IsChecked == true;
            _playback?.SetClipAudioNormalizeEnabled(_clipAudioNormalizeEnabled);

            // Persist the normalize setting
            try
            {
                var settingsService = new SettingsService();
                settingsService.SetSetting("ClipNormalizeEnabled", _clipAudioNormalizeEnabled);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save clip normalize setting: {ex.Message}");
            }
        }

        private void ChkLaunchOnStartup_Checked(object sender, RoutedEventArgs e)
        {
            var enabled = ChkLaunchOnStartup.IsChecked == true;

            try
            {
                var settingsService = new SettingsService();
                settingsService.SetSetting("ServerLaunchOnWindowsStartup", enabled);
                ApplyAutoStartSetting(settingsService.GetSettings());
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to save launch-on-startup setting: {ex.Message}");
            }
        }

        private void BtnRepairStartup_Click(object sender, RoutedEventArgs e)
        {
            RepairStartupRegistration();
        }

        private void SldLiveAudioGain_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtLiveAudioGain == null)
                return;

            var gainPercent = Math.Round(SldLiveAudioGain.Value);
            TxtLiveAudioGain.Text = $"{gainPercent:0}%";
            _liveAudioGain = Math.Clamp(SldLiveAudioGain.Value / 100.0, 0.0, 2.0);
        }

        private void ApplyCanvasSourceCount(int count)
        {
            _canvasSourceCount = Math.Clamp(count, 1, 8);
            LivePreviewGrid.Columns = _canvasSourceCount <= 4 ? _canvasSourceCount : 4;
            LivePreviewGrid.Rows = _canvasSourceCount <= 4 ? 1 : 2;

            LiveSlot1.Visibility = _canvasSourceCount >= 1 ? Visibility.Visible : Visibility.Collapsed;
            LiveSlot2.Visibility = _canvasSourceCount >= 2 ? Visibility.Visible : Visibility.Collapsed;
            LiveSlot3.Visibility = _canvasSourceCount >= 3 ? Visibility.Visible : Visibility.Collapsed;
            LiveSlot4.Visibility = _canvasSourceCount >= 4 ? Visibility.Visible : Visibility.Collapsed;
            LiveSlot5.Visibility = _canvasSourceCount >= 5 ? Visibility.Visible : Visibility.Collapsed;
            LiveSlot6.Visibility = _canvasSourceCount >= 6 ? Visibility.Visible : Visibility.Collapsed;
            LiveSlot7.Visibility = _canvasSourceCount >= 7 ? Visibility.Visible : Visibility.Collapsed;
            LiveSlot8.Visibility = _canvasSourceCount >= 8 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ApplyLivePreviewStretch()
        {
            LivePreview1.Stretch = _livePreviewStretch;
            LivePreview2.Stretch = _livePreviewStretch;
            LivePreview3.Stretch = _livePreviewStretch;
            LivePreview4.Stretch = _livePreviewStretch;
            LivePreview5.Stretch = _livePreviewStretch;
            LivePreview6.Stretch = _livePreviewStretch;
            LivePreview7.Stretch = _livePreviewStretch;
            LivePreview8.Stretch = _livePreviewStretch;
        }

        private void SetNdiAudioStatus(InputViewModel? vm, bool hasAudio, int meterLevel = 0, string? detail = null)
        {
            if (vm == null || string.IsNullOrWhiteSpace(vm.LiveInputId))
                return;

            var clampedLevel = Math.Clamp(meterLevel, 0, 100);
            var status = hasAudio ? (string.IsNullOrWhiteSpace(detail) ? "Audio: present" : $"Audio: {detail}") : "Audio: none";
            lock (_ndiAudioStatusByInputId)
            {
                _ndiAudioStatusByInputId[vm.LiveInputId] = status;
                if (hasAudio)
                    _ndiAudioSeenByInputId[vm.LiveInputId] = DateTime.UtcNow;
            }

            vm.NdiAudioStatus = status;
            vm.Level = clampedLevel;
            UpdateLiveAudioTile(Math.Clamp(vm.SourceSlot, 1, 8), status, clampedLevel);
        }

        private string GetNdiAudioStatus(string? liveInputId)
        {
            if (string.IsNullOrWhiteSpace(liveInputId))
                return string.Empty;

            lock (_ndiAudioStatusByInputId)
            {
                if (_ndiAudioStatusByInputId.TryGetValue(liveInputId, out var status))
                    return status;

                if (_ndiAudioSeenByInputId.TryGetValue(liveInputId, out var seenAt))
                {
                    var age = DateTime.UtcNow - seenAt;
                    if (age < TimeSpan.FromSeconds(2))
                        return "Audio: present";
                }
            }

            return "Audio: waiting";
        }

        private void UpdateLiveAudioTile(int slot, string statusText, int meterLevel)
        {
            var slotClamped = Math.Clamp(slot, 1, 8);
            var text = string.IsNullOrWhiteSpace(statusText) ? "Audio: waiting" : statusText;
            var level = Math.Clamp(meterLevel, 0, 100);

            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                switch (slotClamped)
                {
                    case 1:
                        TxtLive1Audio.Text = text;
                        LiveMeter1.Value = level;
                        break;
                    case 2:
                        TxtLive2Audio.Text = text;
                        LiveMeter2.Value = level;
                        break;
                    case 3:
                        TxtLive3Audio.Text = text;
                        LiveMeter3.Value = level;
                        break;
                    case 4:
                        TxtLive4Audio.Text = text;
                        LiveMeter4.Value = level;
                        break;
                    case 5:
                        TxtLive5Audio.Text = text;
                        LiveMeter5.Value = level;
                        break;
                    case 6:
                        TxtLive6Audio.Text = text;
                        LiveMeter6.Value = level;
                        break;
                    case 7:
                        TxtLive7Audio.Text = text;
                        LiveMeter7.Value = level;
                        break;
                    case 8:
                        TxtLive8Audio.Text = text;
                        LiveMeter8.Value = level;
                        break;
                }
            }));
        }

        private string GetSlotAudioText(int slot)
        {
            var vm = Inputs.FirstOrDefault(i => i.SourceSlot == slot && i.Enabled);
            if (vm == null)
                return "Audio: waiting";

            return string.IsNullOrWhiteSpace(vm.NdiAudioStatus)
                ? "Audio: waiting"
                : vm.NdiAudioStatus;
        }

        private void HydrateLiveCaptureInputs()
        {
            foreach (var vm in Inputs)
            {
                if (string.IsNullOrWhiteSpace(vm.LiveInputId))
                    continue;

                if (vm.SourceType is LiveSourceType.DeckLink or LiveSourceType.Webcam or LiveSourceType.NDI)
                {
                    if (vm.SourceType == LiveSourceType.NDI)
                        SetNdiAudioStatus(vm, false, 0);
                    StartCaptureStream(vm);
                }
            }
        }

        private void StartCaptureStream(InputViewModel vm)
        {
            if (string.IsNullOrWhiteSpace(vm.LiveInputId))
                return;

            StopCaptureStream(vm.LiveInputId);

            var cts = new CancellationTokenSource();
            _captureCtsByInputId[vm.LiveInputId] = cts;
            _captureTaskByInputId[vm.LiveInputId] = Task.Run(() => CaptureLoop(vm, cts.Token), cts.Token);
        }

        private void StopCaptureStream(string inputId)
        {
            if (_captureCtsByInputId.Remove(inputId, out var cts))
            {
                try { cts.Cancel(); } catch { }
                cts.Dispose();
            }

            _captureTaskByInputId.Remove(inputId);
        }

        private void StopAllCaptureStreams()
        {
            foreach (var id in _captureCtsByInputId.Keys.ToArray())
            {
                StopCaptureStream(id);
            }
        }

        private async Task CaptureLoop(InputViewModel vm, CancellationToken ct)
        {
            if (vm.SourceType == LiveSourceType.NDI)
            {
                await CaptureNdiLoop(vm, ct).ConfigureAwait(false);
                return;
            }

            var cameraIndex = ResolveCaptureDeviceIndex(vm);
            if (cameraIndex < 0)
            {
                ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, "Invalid camera index");
                return;
            }

            var (capture, backend) = TryOpenCaptureDevice(cameraIndex);
            if (capture == null || !capture.IsOpened())
            {
                ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, $"Cannot open camera [{cameraIndex}]");
                return;
            }

            using (capture)
            {
                using var frame = new Mat();
                while (!ct.IsCancellationRequested)
                {
                    if (!capture.Read(frame) || frame.Empty())
                    {
                        await Task.Delay(50, ct).ContinueWith(_ => { });
                        continue;
                    }


                    var bitmap = OpenCvSharp.WpfExtensions.BitmapSourceConverter.ToBitmapSource(frame);
                    bitmap.Freeze();
                    UpdateLivePreview(Math.Clamp(vm.SourceSlot, 1, 8), bitmap, $"Capture live [{cameraIndex}] {backend}");
                }
            }
        }

        private async Task CaptureNdiLoop(InputViewModel vm, CancellationToken ct)
        {
            // Keep trying to connect and receive frames until cancelled.
            var attempt = 0;
            // limit preview updates to a reasonable FPS to avoid overwhelming the UI
            const double TargetFps = 29.97; // user requested ~29.97
            var minFrameIntervalMs = 1000.0 / TargetFps;
            const int AudioTimeoutMs = 500; // if no audio for 500ms, mark as "none" (forgiving for interleaved frames)
            while (!ct.IsCancellationRequested)
            {
                using var receiver = new OPOP.NDI.NDIInputReceiver();

                // Try to connect with a few quick retries and exponential backoff.
                var connected = false;
                attempt = 0;
                while (!ct.IsCancellationRequested && attempt < 6 && !connected)
                {
                    try
                    {
                        if (receiver.Connect(vm.SourceLocation))
                        {
                            connected = true;
                            ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, receiver.LastError ?? $"NDI connected to {vm.SourceLocation}");
                            break;
                        }
                        else
                        {
                            // show diagnostic on the slot
                            ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, receiver.LastError ?? "NDI connect failed");
                        }
                    }
                    catch (Exception ex)
                    {
                        ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, $"NDI connect exception: {ex.Message}");
                    }

                    attempt++;
                    var backoff = Math.Min(2000, 250 * (1 << attempt));
                    try { await Task.Delay(backoff, ct).ConfigureAwait(false); } catch { }
                }

                if (ct.IsCancellationRequested)
                    break;

                if (!connected)
                {
                    // give a longer pause before trying to recreate receiver
                    try { await Task.Delay(3000, ct).ConfigureAwait(false); } catch { }
                    continue;
                }

                // Receive loop
                var hasReceivedVideoFrame = false;
                var lastAudioTimestamp = DateTime.UtcNow; // assume we want audio at the start of each connection
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        if (!receiver.TryCaptureBgraAndAudioFrame(
                                out var data, out var width, out var height, out var stride,
                                out var ndiSamples, out var ndiChannels, out var ndiSampleRate))
                        {
                            // Even when no video frame arrived this poll, an audio frame may have
                            // been captured and should still be forwarded to program output.
                            // Update the timestamp whenever we get ANY response from NDI (even if no audio samples this poll),
                            // to prevent the timeout from firing repeatedly and causing status to flicker.
                            lastAudioTimestamp = DateTime.UtcNow;

                            if (ndiSamples.Length > 0)
                            {
                                var isActiveProgramSourceNoVideo = !string.IsNullOrWhiteSpace(_activeProgramLiveInputId)
                                    && string.Equals(vm.LiveInputId, _activeProgramLiveInputId, StringComparison.Ordinal);

                                var meterLevelNoVideo = ComputeAudioMeter(ndiSamples);
                                SetNdiAudioStatus(vm, true, meterLevelNoVideo, $"present ({ndiChannels} ch @ {ndiSampleRate} Hz)");

                                if (isActiveProgramSourceNoVideo)
                                {
                                    _lastActiveLiveSignalUtc = DateTime.UtcNow;
                                    ApplyLiveOutputProcessing(ndiSamples);
                                    _playback?.EnqueueLiveAudio(ndiSamples, ndiChannels, ndiSampleRate);
                                }
                            }

                            // Only replace the preview with the static placeholder if we have never
                            // received a real video frame yet on this connection. Once video is
                            // flowing, an audio-only poll should not blank out the live picture.
                            if (!hasReceivedVideoFrame)
                            {
                                var err = receiver.LastError ?? "Waiting for NDI frame...";
                                ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, err);
                            }
                            try { await Task.Delay(5, ct).ConfigureAwait(false); } catch { }
                            continue;
                        }

                        hasReceivedVideoFrame = true;

                        if (!string.IsNullOrWhiteSpace(_activeProgramLiveInputId)
                            && string.Equals(vm.LiveInputId, _activeProgramLiveInputId, StringComparison.Ordinal))
                        {
                            _lastActiveLiveSignalUtc = DateTime.UtcNow;
                        }

                        // simple FPS limiter: skip updating UI if frames arrive faster than target
                        // store last frame time per vm.SourceSlot using a static small map to avoid adding state to receiver
                        var slotKey = vm.SourceSlot;
                        var now = Stopwatch.GetTimestamp();
                        // Use a static dictionary keyed by slot to persist last update timestamp
                        // Lazily create storage
                        if (!LastFrameTimestampBySlot.TryGetValue(slotKey, out var lastTs))
                        {
                            lastTs = 0L;
                        }
                        var elapsedMs = lastTs == 0 ? double.PositiveInfinity : (now - lastTs) * 1000.0 / Stopwatch.Frequency;

                        // Audio must be forwarded every poll regardless of the video FPS throttle,
                        // otherwise program audio would be dropped whenever a video frame is skipped.
                        var isActiveProgramSource = !string.IsNullOrWhiteSpace(_activeProgramLiveInputId)
                            && string.Equals(vm.LiveInputId, _activeProgramLiveInputId, StringComparison.Ordinal);

                        if (ndiSamples.Length > 0)
                        {
                            lastAudioTimestamp = DateTime.UtcNow;
                            var meterLevel = ComputeAudioMeter(ndiSamples);
                            SetNdiAudioStatus(vm, true, meterLevel, $"present ({ndiChannels} ch @ {ndiSampleRate} Hz)");

                            if (isActiveProgramSource)
                            {
                                _lastActiveLiveSignalUtc = DateTime.UtcNow;
                                ApplyLiveOutputProcessing(ndiSamples);
                                _playback?.EnqueueLiveAudio(ndiSamples, ndiChannels, ndiSampleRate);
                            }
                        }
                        else if ((DateTime.UtcNow - lastAudioTimestamp).TotalMilliseconds > AudioTimeoutMs)
                        {
                            // Only mark as "no audio" if we truly haven't seen audio for N ms.
                            // Do not mark as absent just because this video frame had no audio payload.
                            SetNdiAudioStatus(vm, false, 0);
                        }

                        if (elapsedMs < minFrameIntervalMs)
                        {
                            // too soon; release frame and yield
                            try { receiver.ReleaseLastFrame(); } catch { }
                            try { await Task.Delay(1, ct).ConfigureAwait(false); } catch { }
                            continue;
                        }

                        var safeStride = Math.Abs(stride);
                        var bufferSize = safeStride * height;
                        if (data == IntPtr.Zero || width <= 0 || height <= 0 || safeStride <= 0 || bufferSize <= 0)
                        {
                            ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, "NDI invalid frame");
                            try { await Task.Delay(10, ct).ConfigureAwait(false); } catch { }
                            continue;
                        }

                        var rawPixels = new byte[bufferSize];
                        Marshal.Copy(data, rawPixels, 0, bufferSize);

                        // NDI may supply either 3 bytes-per-pixel (BGR24) or 4 bytes-per-pixel (BGRX/BGRA).
                        // Normalize to 4bpp BGRA for WPF BitmapSource to avoid stride/format mismatches.
                        var reportedBpp = safeStride / Math.Max(1, width);
                        byte[] pixels;
                        var outputStride = width * 4;

                        if (reportedBpp == 4)
                        {
                            // Already 4 bytes per pixel (BGRA/BGRX) - if stride equals width*4 we can use directly.
                            if (safeStride == outputStride)
                            {
                                pixels = rawPixels;
                            }
                            else
                            {
                                // stride padding present: repack each row to contiguous width*4 stride
                                pixels = new byte[outputStride * height];
                                for (int row = 0; row < height; row++)
                                {
                                    Buffer.BlockCopy(rawPixels, row * safeStride, pixels, row * outputStride, Math.Min(outputStride, safeStride));
                                }
                            }
                        }
                        else if (reportedBpp == 3)
                        {
                            // Convert BGR24 -> BGRA32 (set alpha to 255)
                            pixels = new byte[outputStride * height];
                            for (int row = 0; row < height; row++)
                            {
                                var srcRow = row * safeStride;
                                var dstRow = row * outputStride;
                                for (int x = 0; x < width; x++)
                                {
                                    var s = srcRow + x * 3;
                                    var d = dstRow + x * 4;
                                    pixels[d + 0] = rawPixels[s + 0]; // B
                                    pixels[d + 1] = rawPixels[s + 1]; // G
                                    pixels[d + 2] = rawPixels[s + 2]; // R
                                    pixels[d + 3] = 255; // A
                                }
                            }
                        }
                        else if (reportedBpp == 2)
                        {
                            // Common NDI receive format (UYVY 4:2:2). Convert UYVY -> BGRA32.
                            pixels = ConvertUyvyToBgra(rawPixels, width, height, safeStride, outputStride);
                        }
                        else
                        {
                            ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, $"NDI unsupported pixel depth: {reportedBpp} bpp (stride={safeStride})");
                            try { receiver.ReleaseLastFrame(); } catch { }
                            try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { }
                            continue;
                        }

                        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, outputStride);
                        bmp.Freeze();

                        // Apply NDI resolution rescaling if configured and different from captured resolution
                        var displayBmp = ApplyNdiResolutionScaling(bmp, width, height);

                        UpdateLivePreview(Math.Clamp(vm.SourceSlot, 1, 8), displayBmp, $"NDI live {width}x{height}");

                        // record timestamp of this display update
                        LastFrameTimestampBySlot[slotKey] = now;
                    }
                    catch (Exception ex)
                    {
                        ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, $"NDI receive error: {ex.Message}");
                        break; // recreate receiver
                    }
                    finally
                    {
                        try { receiver.ReleaseLastFrame(); } catch { }
                    }
                }

                // if we exit the receive loop, disconnect and retry after a short pause
                try { receiver.Disconnect(); } catch { }
                try { await Task.Delay(1000, ct).ConfigureAwait(false); } catch { }
            }
        }

        private static int ComputeAudioMeter(ReadOnlySpan<float> samples)
        {
            if (samples.Length == 0)
                return 0;

            var peak = 0.0f;
            for (var i = 0; i < samples.Length; i++)
            {
                var v = Math.Abs(samples[i]);
                if (v > peak)
                    peak = v;
            }

            if (peak <= 0)
                return 0;

            var db = 20.0 * Math.Log10(peak);
            return (int)Math.Clamp(Math.Round((db + 60.0) * (100.0 / 60.0)), 0, 100);
        }

        private void ApplyLiveOutputProcessing(float[] samples)
        {
            if (samples == null || samples.Length == 0)
                return;

            var gain = _liveAudioGain;
            if (Math.Abs(gain - 1.0) > 0.0001)
            {
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = (float)(samples[i] * gain);
            }

            if (_liveAudioNormalizeEnabled)
            {
                var peak = 0.0f;
                for (var i = 0; i < samples.Length; i++)
                {
                    var v = Math.Abs(samples[i]);
                    if (v > peak)
                        peak = v;
                }

                if (peak > 0.00001f && peak > _liveAudioTargetPeak)
                {
                    var norm = _liveAudioTargetPeak / peak;
                    for (var i = 0; i < samples.Length; i++)
                        samples[i] = (float)(samples[i] * norm);
                }
            }

            for (var i = 0; i < samples.Length; i++)
                samples[i] = (float)Math.Clamp(samples[i], -0.98f, 0.98f);
        }

        /// <summary>
        /// Apply NDI resolution scaling if configured target resolution differs from captured.
        /// Uses auto-detect mode (no scaling) or manual resolution mode (rescale to target).
        /// </summary>
        private BitmapSource ApplyNdiResolutionScaling(BitmapSource capturedBmp, int capturedWidth, int capturedHeight)
        {
            // Auto-detect mode: use source native resolution as-is
            if (_ndiUseAutoDetect || string.IsNullOrWhiteSpace(_ndiTargetResolution))
            {
                return capturedBmp;
            }

            // Manual resolution mode: parse target and rescale if different
            try
            {
                if (!ParseResolutionString(_ndiTargetResolution, out int targetWidth, out int targetHeight))
                {
                    System.Diagnostics.Debug.WriteLine($"Invalid NDI target resolution format: {_ndiTargetResolution}");
                    return capturedBmp;
                }

                // If captured resolution matches target, no rescaling needed
                if (capturedWidth == targetWidth && capturedHeight == targetHeight)
                {
                    return capturedBmp;
                }

                // Rescale captured frame to target resolution using OpenCV
                var capturedStride = capturedBmp.PixelWidth * 4;
                var capturedPixels = new byte[capturedStride * capturedBmp.PixelHeight];
                capturedBmp.CopyPixels(capturedPixels, capturedStride, 0);

                using var srcMat = new Mat(capturedHeight, capturedWidth, MatType.CV_8UC4);
                Marshal.Copy(capturedPixels, 0, srcMat.Data, capturedPixels.Length);

                using var dstMat = new Mat();
                Cv2.Resize(srcMat, dstMat, new OpenCvSharp.Size(targetWidth, targetHeight), interpolation: InterpolationFlags.Linear);

                var rescaledStride = targetWidth * 4;
                var rescaledPixels = new byte[rescaledStride * targetHeight];
                Marshal.Copy(dstMat.Data, rescaledPixels, 0, rescaledPixels.Length);

                var rescaledBmp = BitmapSource.Create(targetWidth, targetHeight, 96, 96, PixelFormats.Bgra32, null, rescaledPixels, rescaledStride);
                rescaledBmp.Freeze();

                System.Diagnostics.Debug.WriteLine($"NDI resolution scaled: {capturedWidth}x{capturedHeight} → {targetWidth}x{targetHeight}");
                return rescaledBmp;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"NDI resolution scaling failed: {ex.Message}");
                return capturedBmp;
            }
        }

        /// <summary>
        /// Parse resolution string like "1280x720" into width and height.
        /// </summary>
        private static bool ParseResolutionString(string resolutionStr, out int width, out int height)
        {
            width = 0;
            height = 0;

            if (string.IsNullOrWhiteSpace(resolutionStr))
                return false;

            var parts = resolutionStr.Split('x', 'X');
            if (parts.Length != 2)
                return false;

            return int.TryParse(parts[0], out width) && int.TryParse(parts[1], out height)
                && width > 0 && height > 0;
        }

        private static byte[] ConvertUyvyToBgra(byte[] src, int width, int height, int srcStride, int dstStride)
        {
            var dst = new byte[dstStride * height];
            for (int y = 0; y < height; y++)
            {
                var srcRow = y * srcStride;
                var dstRow = y * dstStride;

                var x = 0;
                for (; x + 1 < width; x += 2)
                {
                    var s = srcRow + (x / 2) * 4;
                    if (s + 3 >= src.Length)
                        break;

                    var u = src[s + 0] - 128;
                    var y0 = src[s + 1] - 16;
                    var v = src[s + 2] - 128;
                    var y1 = src[s + 3] - 16;

                    var d0 = dstRow + x * 4;
                    var d1 = dstRow + (x + 1) * 4;

                    WriteBgraPixel(dst, d0, y0, u, v);
                    WriteBgraPixel(dst, d1, y1, u, v);
                }

                // odd width fallback (rare)
                if (x < width)
                {
                    var s = srcRow + (x / 2) * 4;
                    if (s + 2 < src.Length)
                    {
                        var u = src[s + 0] - 128;
                        var y0 = src[s + 1] - 16;
                        var v = src[s + 2] - 128;
                        var d0 = dstRow + x * 4;
                        WriteBgraPixel(dst, d0, y0, u, v);
                    }
                }
            }

            return dst;
        }

        private static void WriteBgraPixel(byte[] dst, int offset, int y, int u, int v)
        {
            var c = Math.Max(0, y);
            var r = (298 * c + 409 * v + 128) >> 8;
            var g = (298 * c - 100 * u - 208 * v + 128) >> 8;
            var b = (298 * c + 516 * u + 128) >> 8;

            dst[offset + 0] = (byte)Math.Clamp(b, 0, 255);
            dst[offset + 1] = (byte)Math.Clamp(g, 0, 255);
            dst[offset + 2] = (byte)Math.Clamp(r, 0, 255);
            dst[offset + 3] = 255;
        }

        private static byte[] ConvertBgraToRgba(byte[] bgra)
        {
            var rgba = new byte[bgra.Length];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                rgba[i + 0] = bgra[i + 2];
                rgba[i + 1] = bgra[i + 1];
                rgba[i + 2] = bgra[i + 0];
                rgba[i + 3] = bgra[i + 3];
            }
            return rgba;
        }

        private int ResolveCaptureDeviceIndex(InputViewModel vm)
        {
            if (vm.SourceType is LiveSourceType.DeckLink or LiveSourceType.Webcam)
            {
                return ParseCameraIndex(vm.SourceLocation, allowLooseDigits: true);
            }

            return -1;
        }

        private static int ParseCameraIndex(string sourceLocation, bool allowLooseDigits)
        {
            if (string.IsNullOrWhiteSpace(sourceLocation))
                return -1;

            var match = Regex.Match(sourceLocation, "^\\[(\\d+)\\]");
            if (match.Success && int.TryParse(match.Groups[1].Value, out var indexed))
                return indexed;

            if (!allowLooseDigits)
                return -1;

            var digits = Regex.Match(sourceLocation, "(\\d+)");
            if (digits.Success && int.TryParse(digits.Groups[1].Value, out var fallback))
                return fallback;

            return -1;
        }

        private static (VideoCapture? Capture, string Backend) TryOpenCaptureDevice(int cameraIndex)
        {
            foreach (var api in new[] { VideoCaptureAPIs.DSHOW, VideoCaptureAPIs.MSMF, VideoCaptureAPIs.ANY })
            {
                try
                {
                    var cap = new VideoCapture(cameraIndex, api);
                    if (cap.IsOpened())
                    {
                        return (cap, api.ToString());
                    }

                    cap.Open(cameraIndex, api);
                    if (cap.IsOpened())
                    {
                        return (cap, api.ToString());
                    }

                    cap.Dispose();
                }
                catch
                {
                    // try next backend
                }
            }

            return (null, "none");
        }

        private void OnClientConnectionChanged(bool connected)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TxtClientStatus.Text = connected ? "Connected" : "Not connected";
                TxtClientStatus.Foreground = connected ? new SolidColorBrush(Color.FromRgb(0, 255, 0)) : new SolidColorBrush(Color.FromRgb(255, 68, 68));
            }));
        }

        private void UpdateStatusDisplays()
        {
            Dispatcher.Invoke(() =>
            {
                TxtServerStatus.Text = "Running";
                TxtIpcStatus.Text = _ipcServer != null ? "Listening" : "Not started";
                var activeOutputs = _outputsByVm.Count;
                TxtOutputCount.Text = _playback != null ? $"{activeOutputs} active" : "0 active";
            });
        }

        private void Outputs_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems != null)
            {
                foreach (var it in e.NewItems)
                {
                    if (it is InputViewModel vm)
                    {
                        HookOutputViewModel(vm);
                    }
                }
            }

            if (e.OldItems != null)
            {
                foreach (var it in e.OldItems)
                {
                    if (it is InputViewModel vm)
                    {
                        UnhookOutputViewModel(vm);
                    }
                }
            }
        }

        private void HookOutputViewModel(InputViewModel vm)
        {
            if (vm == null) return;
            vm.PropertyChanged -= OutputVm_PropertyChanged;
            vm.PropertyChanged += OutputVm_PropertyChanged;
            // If enabled at startup, ensure an output instance exists
            if (vm.Enabled)
            {
                // Defer enabling until playback service exists
                if (_playback != null)
                {
                    TryEnableOutputVm(vm);
                }
            }
        }

        private void UnhookOutputViewModel(InputViewModel vm)
        {
            if (vm == null) return;
            vm.PropertyChanged -= OutputVm_PropertyChanged;
            if (_outputsByVm.TryGetValue(vm, out var outInst))
            {
                if (_playback != null)
                {
                    try { _playback.RemoveOutput(outInst); } catch { }
                }
                _outputsByVm.Remove(vm);
            }
        }

        private void OutputVm_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (sender is not InputViewModel vm) return;
            if (e.PropertyName == nameof(InputViewModel.Enabled))
            {
                if (vm.Enabled)
                    TryEnableOutputVm(vm);
                else
                    TryDisableOutputVm(vm);
            }
        }

        private bool EnsureFfmpegAvailableForEncodedOutput(InputViewModel vm)
        {
            string ffmpegPath = FFmpegVideoEditor.FindFFmpegExecutable();
            if (!string.IsNullOrWhiteSpace(ffmpegPath))
                return true;

            var outputLabel = vm.SourceType == LiveSourceType.SRT ? "SRT" : "RTMP";
            var message =
                $"{outputLabel} output requires FFmpeg and no compatible ffmpeg.exe was found.\n\n" +
                "Install an LGPL-compatible FFmpeg runtime, then restart OPOP Server.\n\n" +
                "Expected locations include PATH, C:\\ffmpeg\\bin\\ffmpeg.exe, or Program Files\\ffmpeg\\bin\\ffmpeg.exe.";

            vm.Enabled = false;
            ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, message);
            MessageBox.Show(this, message, $"{outputLabel} Output Requires FFmpeg", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }

        private void TryEnableOutputVm(InputViewModel vm)
        {
            if (vm == null || _playback == null) return;
            if (_outputsByVm.ContainsKey(vm)) return; // already enabled

            try
            {
                OPOP.Core.Interfaces.IOutput? output = null;

                if (vm.SourceType == LiveSourceType.NDI)
                {
                    output = OPOP.NDI.NDIPluginLoader.CreateSender(vm.Name ?? "Program Output");
                }
                else if (vm.SourceType == LiveSourceType.RTMP)
                {
                    if (!EnsureFfmpegAvailableForEncodedOutput(vm))
                        return;

                    var pushUrl = string.IsNullOrWhiteSpace(vm.StreamKey)
                        ? vm.SourceLocation
                        : $"{vm.SourceLocation}/{vm.StreamKey}";
                    int bitrateKbps = vm.VideoBitrateKbps > 0 ? vm.VideoBitrateKbps : _outputEncodingSettings.VideoBitrateKbps;
                    output = new OPOP.Core.Services.FFmpegRtmpOutput(vm.Name ?? "RTMP Output", pushUrl, bitrateKbps);
                }
                else if (vm.SourceType == LiveSourceType.SRT)
                {
                    if (!EnsureFfmpegAvailableForEncodedOutput(vm))
                        return;

                    var srtUrl = string.IsNullOrWhiteSpace(vm.StreamKey)
                        ? vm.SourceLocation
                        : $"{vm.SourceLocation}?streamid={vm.StreamKey}";
                    int bitrateKbps = vm.VideoBitrateKbps > 0 ? vm.VideoBitrateKbps : _outputEncodingSettings.VideoBitrateKbps;
                    output = new OPOP.Core.Services.FFmpegSrtOutput(vm.Name ?? "SRT Output", srtUrl, bitrateKbps);
                }

                if (output != null)
                {
                    _playback.AddOutput(output);
                    _outputsByVm[vm] = output;
                    UpdateStatusDisplays();
                }
            }
            catch (Exception ex)
            {
                ApplyStaticPreviewForInput(vm.SourceSlot, vm.Name, vm.SourceLocation, $"Output create error: {ex.Message}");
            }
        }

        private void TryDisableOutputVm(InputViewModel vm)
        {
            if (vm == null || _playback == null) return;
            if (!_outputsByVm.TryGetValue(vm, out var output)) return;
            try
            {
                _playback.RemoveOutput(output);
            }
            catch { }
            _outputsByVm.Remove(vm);
            UpdateStatusDisplays();
        }

        private void ShutdownRuntimeOutputs()
        {
            if (_playback == null)
                return;

            foreach (var vm in _outputsByVm.Keys.ToArray())
            {
                vm.PropertyChanged -= OutputVm_PropertyChanged;
            }

            foreach (var output in _outputsByVm.Values.Distinct().ToArray())
            {
                try { _playback.RemoveOutput(output); } catch { }
            }

            _outputsByVm.Clear();
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            _isShuttingDown = true;

            try { _playbackUiTimer.Stop(); } catch { }
            try { _outputSendTimer.Stop(); } catch { }

            base.OnClosing(e);
        }

        protected override void OnClosed(System.EventArgs e)
        {
            _isShuttingDown = true;

            try { Outputs.CollectionChanged -= Outputs_CollectionChanged; } catch { }
            try { _playbackUiTimer.Stop(); } catch { }
            try { _outputSendTimer.Stop(); } catch { }
            try { StopAllCaptureStreams(); } catch { }
            try { _ipcServer?.Dispose(); } catch { }
            try { _liveStatusIpcServer?.Dispose(); } catch { }
            try { ShutdownRuntimeOutputs(); } catch { }
            try { _playback?.StopOutputs(); } catch { }
            try { _playback?.Dispose(); } catch { }
            _playback = null;

            base.OnClosed(e);
        }

        private bool TryParseIncomingPlaylistItem(JsonElement payload, out PlaylistItem? playlistItem, out string? errorMessage)
        {
            playlistItem = null;
            errorMessage = null;

            try
            {
                if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("item", out var itemElement) && itemElement.ValueKind == JsonValueKind.Object)
                {
                    _nextPlayingTitleHint = payload.TryGetProperty("nextTitle", out var nextTitleElement) && nextTitleElement.ValueKind == JsonValueKind.String
                        ? nextTitleElement.GetString()
                        : null;

                    playlistItem = JsonSerializer.Deserialize<PlaylistItem>(itemElement.GetRawText());

                    if (playlistItem == null)
                    {
                        errorMessage = "Invalid item payload";
                        return false;
                    }

                    if (payload.TryGetProperty("dataBase64", out var dataElement) && dataElement.ValueKind == JsonValueKind.String)
                    {
                        var base64 = dataElement.GetString();
                        if (string.IsNullOrWhiteSpace(base64))
                        {
                            errorMessage = "Empty media data payload";
                            return false;
                        }

                        byte[] mediaBytes;
                        try
                        {
                            mediaBytes = Convert.FromBase64String(base64);
                        }
                        catch (FormatException)
                        {
                            errorMessage = "Invalid media data format";
                            return false;
                        }

                        var originalFileName = payload.TryGetProperty("fileName", out var fileNameElement) && fileNameElement.ValueKind == JsonValueKind.String
                            ? fileNameElement.GetString()
                            : null;

                        var safeName = string.IsNullOrWhiteSpace(originalFileName)
                            ? "incoming.bin"
                            : Path.GetFileName(originalFileName);

                        var extension = Path.GetExtension(safeName);
                        if (string.IsNullOrWhiteSpace(extension))
                            extension = ".bin";

                        var materializedPath = Path.Combine(_incomingMediaDirectory, $"{Guid.NewGuid():N}{extension}");
                        File.WriteAllBytes(materializedPath, mediaBytes);
                        playlistItem.Id = materializedPath;

                        if (string.IsNullOrWhiteSpace(playlistItem.Title))
                            playlistItem.Title = Path.GetFileNameWithoutExtension(safeName);
                    }

                    return true;
                }

                _nextPlayingTitleHint = null;
                playlistItem = JsonSerializer.Deserialize<PlaylistItem>(payload.GetRawText());
                if (playlistItem == null)
                {
                    errorMessage = "Invalid item payload";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        private async Task<JsonElement> BuildPlaybackStatusPayloadAsync()
        {
            var snapshot = await Dispatcher.InvokeAsync(() =>
            {
                var position = VideoPlayer.Position;
                var duration = VideoPlayer.NaturalDuration.HasTimeSpan ? VideoPlayer.NaturalDuration.TimeSpan : TimeSpan.Zero;

                var liveSignalLost = _activeProgramLiveSlot > 0 && _isPlaying && _lastActiveLiveSignalUtc != DateTime.MinValue
                    && DateTime.UtcNow - _lastActiveLiveSignalUtc > LiveSignalLossTimeout;

                var liveDurationReached = _activeProgramLiveSlot > 0
                    && _isPlaying
                    && _activeProgramLiveStartedUtc != DateTime.MinValue
                    && _activeProgramLiveDurationSeconds.HasValue
                    && _activeProgramLiveDurationSeconds.Value > 0
                    && DateTime.UtcNow >= _activeProgramLiveStartedUtc.AddSeconds(_activeProgramLiveDurationSeconds.Value);

                return new
                {
                    isPlaying = _activeProgramLiveSlot > 0
                        ? (_isPlaying && !liveSignalLost && !liveDurationReached)
                        : _playback?.State == PlaybackEngineState.Playing,
                    playbackCompleted = (_activeProgramLiveSlot > 0 && liveDurationReached)
                        || (_activeProgramLiveSlot <= 0 && _playback?.PlaybackCompleted == true),
                    playbackFailed = (_activeProgramLiveSlot <= 0 && _playback?.PlaybackFailed == true) || liveSignalLost,
                    playbackErrorMessage = _activeProgramLiveSlot > 0
                        ? (liveSignalLost ? "Live source signal lost" : null)
                        : _playback?.LastPlaybackErrorMessage,
                    title = _currentPlayingTitle,
                    positionSeconds = Math.Max(0, position.TotalSeconds),
                    durationSeconds = Math.Max(0, duration.TotalSeconds),
                    liveInputs = _liveInputManager.Inputs
                        .Select(i => new { id = i.Id, name = i.Name })
                        .ToList()
                };
            });

            return JsonSerializer.SerializeToElement(snapshot);
        }

        private async Task<OPOP.Core.IPC.IpcResponse> OnIpcCommandAsync(OPOP.Core.IPC.IpcCommand cmd)
        {
            // handle basic commands for demo: Play/Pause/Stop/Cue/AddClip
            switch (cmd.Type)
            {
                case OPOP.Core.IPC.IpcCommandType.Play:
                    if (_playback != null)
                    {
                        try
                        {
                            if (cmd.Payload.HasValue)
                            {
                                if (!TryParseIncomingPlaylistItem(cmd.Payload.Value, out var playlistItem, out var parseError))
                                    return new OPOP.Core.IPC.IpcResponse(false, $"Play payload error: {parseError}");

                                if (playlistItem != null && !string.IsNullOrWhiteSpace(playlistItem.Id))
                                {
                                    if (playlistItem.IsLive)
                                        return await PlayLiveInputAsync(playlistItem).ConfigureAwait(false);

                                    if (_activeProgramLiveSlot > 0)
                                        _playback.RefreshAudioPathSilently();
                                    ClearActiveLiveProgram();
                                    var pl = new OPOP.Core.Models.Playlist { Name = "Server Playback" };
                                    pl.Items.Add(playlistItem);
                                    _playback.SetPlaylist(pl);
                                    await _playback.CueAsync(0).ConfigureAwait(false);

                                    var ok = await _playback.PlayAsync().ConfigureAwait(false);
                                    if (ok)
                                    {
                                        _isHoldScreenActive = false;
                                        UpdateNowPlaying(playlistItem.Title ?? Path.GetFileName(playlistItem.Id), true);
                                    }
                                    return new OPOP.Core.IPC.IpcResponse(ok, ok ? "Play started" : "Play failed");
                                }
                            }

                            ClearActiveLiveProgram();
                            var ok2 = await _playback.PlayAsync().ConfigureAwait(false);
                            if (ok2)
                                _isHoldScreenActive = false;
                            return new OPOP.Core.IPC.IpcResponse(ok2, ok2 ? "Play started" : "Play failed");
                        }
                        catch (Exception ex)
                        {
                            return new OPOP.Core.IPC.IpcResponse(false, $"Play error: {ex.Message}");
                        }
                    }
                    return new OPOP.Core.IPC.IpcResponse(false, "Playback service not available");
                case OPOP.Core.IPC.IpcCommandType.Pause:
                    if (_playback != null)
                    {
                        var ok = _activeProgramLiveSlot > 0
                            ? true
                            : await _playback.PauseAsync().ConfigureAwait(false);

                        if (ok)
                        {
                            ClearActiveLiveProgram();
                            _nextPlayingTitleHint = null;
                            UpdateNowPlaying(_currentPlayingTitle, false);
                        }

                        return new OPOP.Core.IPC.IpcResponse(ok, ok ? "Paused" : "Pause failed");
                    }
                    return new OPOP.Core.IPC.IpcResponse(false, "Playback service not available");
                case OPOP.Core.IPC.IpcCommandType.Stop:
                    if (_playback != null)
                    {
                        var ok = await _playback.StopAsync().ConfigureAwait(false);
                        if (ok)
                        {
                            ClearActiveLiveProgram();
                            _nextPlayingTitleHint = null;

                            var holdRequested = false;
                            var holdText = string.Empty;
                            var holdLogoPath = string.Empty;
                            var showBranding = false;

                            if (cmd.Payload.HasValue && cmd.Payload.Value.ValueKind == JsonValueKind.Object)
                            {
                                var payload = cmd.Payload.Value;
                                if (payload.TryGetProperty("hold", out var holdEl) && holdEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                    holdRequested = holdEl.GetBoolean();

                                if (payload.TryGetProperty("holdText", out var holdTextEl) && holdTextEl.ValueKind == JsonValueKind.String)
                                {
                                    var text = holdTextEl.GetString();
                                    if (!string.IsNullOrWhiteSpace(text))
                                        holdText = text;
                                }

                                if (payload.TryGetProperty("holdLogoPath", out var holdLogoEl) && holdLogoEl.ValueKind == JsonValueKind.String)
                                {
                                    holdLogoPath = holdLogoEl.GetString() ?? string.Empty;
                                }

                                if (payload.TryGetProperty("showBranding", out var brandingEl) && brandingEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                    showBranding = brandingEl.GetBoolean();
                            }

                            _isHoldScreenActive = holdRequested;
                            UpdateNowPlaying(holdRequested ? "Holding for schedule" : "No media playing", false);

                            _ = Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (holdRequested)
                                {
                                    var frame = CreateHoldSlateFrame(1920, 1080, holdText, holdLogoPath, showBranding);
                                    CompositePreview.Source = frame;
                                    CompositePreview.Visibility = Visibility.Visible;
                                    TxtCompositeStatus.Text = string.Empty;
                                    TxtCompositeStatus.Visibility = Visibility.Collapsed;
                                }
                                else
                                {
                                    TxtCompositeStatus.Text = "No signal";
                                    TxtCompositeStatus.Visibility = Visibility.Visible;
                                    CompositePreview.Source = null;
                                }

                                VideoPlayer.Stop();
                                VideoPlayer.Source = null;
                            }));
                        }
                        return new OPOP.Core.IPC.IpcResponse(ok, ok ? "Stopped" : "Stop failed");
                    }
                    return new OPOP.Core.IPC.IpcResponse(false, "Playback service not available");
                case OPOP.Core.IPC.IpcCommandType.Cue:
                    if (_playback != null)
                    {
                        try
                        {
                            if (cmd.Payload.HasValue)
                            {
                                var payload = cmd.Payload.Value;
                                if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("index", out var idx) && idx.ValueKind == JsonValueKind.Number)
                                {
                                    ClearActiveLiveProgram();
                                    var i = idx.GetInt32();
                                    var ok = await _playback.CueAsync(i).ConfigureAwait(false);
                                    return new OPOP.Core.IPC.IpcResponse(ok, ok ? "Cued" : "Cue failed");
                                }

                                if (TryParseIncomingPlaylistItem(payload, out var cueItem, out var cueError) && cueItem != null && !string.IsNullOrWhiteSpace(cueItem.Id))
                                {
                                    ClearActiveLiveProgram();
                                    var pl = new OPOP.Core.Models.Playlist { Name = "Server Cue" };
                                    pl.Items.Add(cueItem);
                                    _playback.SetPlaylist(pl);
                                    var ok = await _playback.CueAsync(0).ConfigureAwait(false);
                                    if (ok)
                                    {
                                        UpdateNowPlaying(cueItem.Title ?? Path.GetFileName(cueItem.Id), false);
                                    }
                                    return new OPOP.Core.IPC.IpcResponse(ok, ok ? "Cued" : "Cue failed");
                                }

                                return new OPOP.Core.IPC.IpcResponse(false, $"Invalid Cue payload: {cueError}");
                            }
                        }
                        catch (Exception ex)
                        {
                            return new OPOP.Core.IPC.IpcResponse(false, $"Cue error: {ex.Message}");
                        }

                        return new OPOP.Core.IPC.IpcResponse(false, "Invalid Cue payload");
                    }
                    return new OPOP.Core.IPC.IpcResponse(false, "Playback service not available");
                case OPOP.Core.IPC.IpcCommandType.Seek:
                    if (_playback != null)
                    {
                        try
                        {
                            if (cmd.Payload.HasValue)
                            {
                                var payload = cmd.Payload.Value;
                                if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("positionSeconds", out var posEl) && posEl.ValueKind == JsonValueKind.Number)
                                {
                                    var ok = await _playback.SeekAsync(posEl.GetDouble()).ConfigureAwait(false);
                                    return new OPOP.Core.IPC.IpcResponse(ok, ok ? "Seeked" : "Seek failed");
                                }
                            }

                            return new OPOP.Core.IPC.IpcResponse(false, "Invalid Seek payload");
                        }
                        catch (Exception ex)
                        {
                            return new OPOP.Core.IPC.IpcResponse(false, $"Seek error: {ex.Message}");
                        }
                    }
                    return new OPOP.Core.IPC.IpcResponse(false, "Playback service not available");
                case OPOP.Core.IPC.IpcCommandType.AddClip:
                    // payload expected: { path: string }
                    try
                    {
                        if (cmd.Payload.HasValue && cmd.Payload.Value.ValueKind == System.Text.Json.JsonValueKind.Object)
                        {
                            if (cmd.Payload.Value.TryGetProperty("path", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String)
                            {
                                var path = p.GetString();
                                // Add clip to playback service playlist
                                if (!string.IsNullOrEmpty(path) && _playback != null)
                                {
                                    await _playback.AddClipAsync(path).ConfigureAwait(false);
                                }
                                return new OPOP.Core.IPC.IpcResponse(true, "AddClip accepted", cmd.Payload);
                            }
                        }
                    }
                    catch { }
                    return new OPOP.Core.IPC.IpcResponse(false, "Invalid AddClip payload");
                case OPOP.Core.IPC.IpcCommandType.Ping:
                    return new OPOP.Core.IPC.IpcResponse(true, "Pong");
                case OPOP.Core.IPC.IpcCommandType.PlaybackStatus:
                    try
                    {
                        var payload = await BuildPlaybackStatusPayloadAsync().ConfigureAwait(false);
                        return new OPOP.Core.IPC.IpcResponse(true, "Playback status", payload);
                    }
                    catch (Exception ex)
                    {
                        return new OPOP.Core.IPC.IpcResponse(false, $"Playback status error: {ex.Message}");
                    }
                default:
                    return new OPOP.Core.IPC.IpcResponse(false, "Unknown command");
            }
        }

        // ===== Input / Output toolbar =====
        private void BtnSaveInputs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _liveInputManager.Inputs.Clear();
                foreach (var input in Inputs)
                {
                    _liveInputManager.Inputs.Add(new LiveInput
                    {
                        Id = string.IsNullOrWhiteSpace(input.LiveInputId) ? Guid.NewGuid().ToString() : input.LiveInputId!,
                        Name = input.Name,
                        SourceType = input.SourceType,
                        SourceLocation = input.SourceLocation,
                        SourceSlot = Math.Clamp(input.SourceSlot, 1, 8)
                    });
                }

                _liveInputManager.Save();
                MessageBox.Show(this, "Inputs saved.", "Save Inputs", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to save inputs: {ex.Message}", "Save Inputs", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnSaveOutputs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                SaveOutputs();
                MessageBox.Show(this, "Outputs saved.", "Save Outputs", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to save outputs: {ex.Message}", "Save Outputs", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void LoadSavedOutputs()
        {
            try
            {
                if (!File.Exists(_outputsConfigPath))
                    return;

                var json = File.ReadAllText(_outputsConfigPath);
                var saved = JsonSerializer.Deserialize<List<SavedOutputConfig>>(json) ?? new List<SavedOutputConfig>();
                foreach (var output in saved)
                {
                    Outputs.Add(new InputViewModel
                    {
                        Name = string.IsNullOrWhiteSpace(output.Name) ? "Output" : output.Name,
                        Level = 0,
                        Enabled = output.Enabled,
                        SourceType = output.SourceType,
                        SourceLocation = output.SourceLocation ?? string.Empty,
                        SourceSlot = Math.Clamp(output.SourceSlot, 1, 8),
                        StreamKey = output.StreamKey ?? string.Empty,
                        VideoBitrateKbps = output.VideoBitrateKbps
                    });
                }
            }
            catch
            {
                // ignore load errors and start with blank outputs
            }
        }

        private void SaveOutputs()
        {
            var saved = Outputs.Select(output => new SavedOutputConfig
            {
                Name = output.Name,
                Enabled = output.Enabled,
                SourceType = output.SourceType,
                SourceLocation = output.SourceLocation,
                SourceSlot = Math.Clamp(output.SourceSlot, 1, 8),
                StreamKey = output.StreamKey,
                VideoBitrateKbps = output.VideoBitrateKbps
            }).ToList();

            var json = JsonSerializer.Serialize(saved, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_outputsConfigPath, json);
        }

        private void LoadOutputEncodingSettings()
        {
            try
            {
                if (!File.Exists(_outputEncodingConfigPath))
                    return;

                var json = File.ReadAllText(_outputEncodingConfigPath);
                var loaded = JsonSerializer.Deserialize<OPOP.Core.Models.OutputEncodingSettings>(json);
                if (loaded != null)
                    _outputEncodingSettings = loaded;
            }
            catch
            {
                // ignore load errors and keep defaults
            }
        }

        private void SaveOutputEncodingSettings()
        {
            try
            {
                var json = JsonSerializer.Serialize(_outputEncodingSettings, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(_outputEncodingConfigPath, json);
            }
            catch
            {
                // ignore save errors
            }
        }

        private void MenuConfigureOutputEncoding_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OutputEncodingSettingsWindow(_outputEncodingSettings) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                _outputEncodingSettings = dlg.Settings;
                SaveOutputEncodingSettings();

                if (_playback != null)
                {
                    _playback.StopOutputs();
                    _playback.StartOutputs(_outputEncodingSettings.Width, _outputEncodingSettings.Height, _outputEncodingSettings.FrameRate);
                }

                MessageBox.Show(this,
                    $"Applied: {_outputEncodingSettings.FrameRate} fps, {_outputEncodingSettings.VideoBitrateKbps} kbps.\nNote: bitrate is honored by encoder-backed outputs (e.g. RTMP); NDI sends uncompressed frames.",
                    "Output Encoding Settings", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void MenuAddInput_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new AddInputWindow { Owner = this };
            if (dlg.ShowDialog() == true && dlg.CreatedInput != null)
            {
                _liveInputManager.Add(dlg.CreatedInput);
                Inputs.Add(new InputViewModel
                {
                    Name = dlg.CreatedInput.Name,
                    Level = 0,
                    Enabled = true,
                    LiveInputId = dlg.CreatedInput.Id,
                    SourceType = dlg.CreatedInput.SourceType,
                    SourceLocation = dlg.CreatedInput.SourceLocation,
                    SourceSlot = Math.Clamp(dlg.CreatedInput.SourceSlot, 1, 8)
                });

                if (dlg.CreatedInput.SourceType == LiveSourceType.DeckLink
                    || dlg.CreatedInput.SourceType == LiveSourceType.Webcam
                    || dlg.CreatedInput.SourceType == LiveSourceType.NDI)
                {
                    var vm = Inputs.LastOrDefault(x => x.LiveInputId == dlg.CreatedInput.Id);
                    if (vm != null)
                        {
                            StartCaptureStream(vm);
                        }
                }
                UpdateStatusDisplays();
            }
        }

        private void MenuRemoveInput_Click(object sender, RoutedEventArgs e)
        {
            if (InputsList.SelectedItem is not InputViewModel selected)
            {
                MessageBox.Show(this, "Select an input in the list to remove.", "Remove Input", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            RemoveInputViewModel(selected);
        }

        private void BtnRemoveInput_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Button btn || btn.Tag is not InputViewModel vm)
            {
                MessageBox.Show(this, "Could not resolve input to remove.", "Remove Input", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var result = MessageBox.Show(this, $"Remove input '{vm.Name}'?", "Remove Input", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
                return;

            RemoveInputViewModel(vm);
        }

        private void RemoveInputViewModel(InputViewModel selected)
        {
            if (!string.IsNullOrEmpty(selected.LiveInputId))
            {
                StopCaptureStream(selected.LiveInputId);
                _liveInputManager.Remove(selected.LiveInputId);
            }

            Inputs.Remove(selected);
            ClearLivePreviewSlot(selected.SourceSlot);
            UpdateStatusDisplays();
        }

        private void BtnRemoveOutput_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not System.Windows.Controls.Button btn || btn.Tag is not InputViewModel vm)
            {
                MessageBox.Show(this, "Could not resolve output to remove.", "Remove Output", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var result = MessageBox.Show(this, $"Remove output '{vm.Name}'?", "Remove Output", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (result != MessageBoxResult.Yes)
                return;

            Outputs.Remove(vm);
            UpdateStatusDisplays();
        }

        private void MenuConfigureNdiInputResolution_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new NdiInputResolutionWindow { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                _ndiUseAutoDetect = dlg.UseAutoDetect;
                _ndiTargetResolution = dlg.ManualResolution;

                try
                {
                    var settingsService = new SettingsService();
                    var settings = settingsService.GetSettings();
                    settings.NdiUseAutoDetect = _ndiUseAutoDetect;
                    settings.NdiResolution = _ndiTargetResolution;
                    settingsService.SaveSettings(settings);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to save NDI resolution settings: {ex.Message}");
                }
            }
        }

        private void MenuConfigureNdiOutput_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new ConfigureNdiOutputWindow { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                var baseName = string.IsNullOrWhiteSpace(dlg.OutputName) ? "NDI Output" : dlg.OutputName.Trim();
                var displayName = $"NDI: {baseName}";

                var existing = Outputs.FirstOrDefault(o => string.Equals(o.Name, displayName, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.SourceType = LiveSourceType.NDI;
                    existing.SourceLocation = dlg.Resolution;
                    existing.Enabled = true;
                }
                else
                {
                    Outputs.Add(new InputViewModel
                    {
                        Name = displayName,
                        Level = 0,
                        Enabled = true,
                        SourceType = LiveSourceType.NDI,
                        SourceLocation = dlg.Resolution
                    });
                }

                UpdateStatusDisplays();
            }
        }

        private void MenuConfigureRtmpOutput_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new ConfigureRtmpOutputWindow { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                var displayName = $"RTMP: {dlg.ServerUrl}";
                var serverUrl = dlg.ServerUrl.TrimEnd('/');
                var location = $"{dlg.Protocol}://{serverUrl}";

                var existing = Outputs.FirstOrDefault(o => string.Equals(o.Name, displayName, StringComparison.OrdinalIgnoreCase));
                if (existing != null)
                {
                    existing.SourceType = LiveSourceType.RTMP;
                    existing.SourceLocation = location;
                    existing.StreamKey = dlg.StreamKey;
                    existing.VideoBitrateKbps = dlg.VideoBitratekbps;
                    existing.Enabled = true;

                    // Re-create the running output so the new URL/stream key/bitrate take effect.
                    if (_outputsByVm.ContainsKey(existing))
                    {
                        TryDisableOutputVm(existing);
                        TryEnableOutputVm(existing);
                    }
                }
                else
                {
                    Outputs.Add(new InputViewModel
                    {
                        Name = displayName,
                        Level = 0,
                        Enabled = true,
                        SourceType = LiveSourceType.RTMP,
                        SourceLocation = location,
                        StreamKey = dlg.StreamKey,
                        VideoBitrateKbps = dlg.VideoBitratekbps
                    });
                }

                UpdateStatusDisplays();
            }
        }

        private void ApplyStaticPreviewForInput(int sourceSlot, string inputName, string sourceLocation, string status)
        {
            var slot = Math.Clamp(sourceSlot, 1, 8);
            var frame = CreateSourceTagFrame(640, 360, inputName, sourceLocation, status);
            UpdateLivePreview(slot, frame, status);
        }

        private void ClearLivePreviewSlot(int sourceSlot)
        {
            var slot = Math.Clamp(sourceSlot, 1, 8);
            Dispatcher.Invoke(() =>
            {
                switch (slot)
                {
                    case 1:
                        LivePreview1.Source = null;
                        TxtLive1Status.Text = "No source";
                        TxtLive1Audio.Text = "Audio: waiting";
                        LiveMeter1.Value = 0;
                        break;
                    case 2:
                        LivePreview2.Source = null;
                        TxtLive2Status.Text = "No source";
                        TxtLive2Audio.Text = "Audio: waiting";
                        LiveMeter2.Value = 0;
                        break;
                    case 3:
                        LivePreview3.Source = null;
                        TxtLive3Status.Text = "No source";
                        TxtLive3Audio.Text = "Audio: waiting";
                        LiveMeter3.Value = 0;
                        break;
                    case 4:
                        LivePreview4.Source = null;
                        TxtLive4Status.Text = "No source";
                        TxtLive4Audio.Text = "Audio: waiting";
                        LiveMeter4.Value = 0;
                        break;
                    case 5:
                        LivePreview5.Source = null;
                        TxtLive5Status.Text = "No source";
                        TxtLive5Audio.Text = "Audio: waiting";
                        LiveMeter5.Value = 0;
                        break;
                    case 6:
                        LivePreview6.Source = null;
                        TxtLive6Status.Text = "No source";
                        TxtLive6Audio.Text = "Audio: waiting";
                        LiveMeter6.Value = 0;
                        break;
                    case 7:
                        LivePreview7.Source = null;
                        TxtLive7Status.Text = "No source";
                        TxtLive7Audio.Text = "Audio: waiting";
                        LiveMeter7.Value = 0;
                        break;
                    case 8:
                        LivePreview8.Source = null;
                        TxtLive8Status.Text = "No source";
                        TxtLive8Audio.Text = "Audio: waiting";
                        LiveMeter8.Value = 0;
                        break;
                }

            });
        }

        private BitmapSource CreateSourceTagFrame(int width, int height, string title, string sourceLocation, string status)
        {
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(28, 28, 28)), null, new System.Windows.Rect(0, 0, width, height));
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(255, 70, 130, 180)), null, new System.Windows.Rect(0, 0, width, 52));

                var titleText = string.IsNullOrWhiteSpace(title) ? "Live Input" : title;
                if (titleText.Length > 28)
                {
                    titleText = titleText.Substring(0, 28) + "...";
                }

                var sourceText = string.IsNullOrWhiteSpace(sourceLocation) ? "(no source)" : sourceLocation;
                if (sourceText.Length > 36)
                {
                    sourceText = sourceText.Substring(0, 36) + "...";
                }

                var statusText = string.IsNullOrWhiteSpace(status) ? "No signal" : status;
                if (statusText.Length > 30)
                {
                    statusText = statusText.Substring(0, 30) + "...";
                }

                DrawText(dc, titleText, 20, FontWeights.Bold, Brushes.White, 12, 12);
                DrawText(dc, statusText, 18, FontWeights.Bold, Brushes.Orange, 12, 66);
                DrawText(dc, sourceText, 15, FontWeights.SemiBold, Brushes.Gainsboro, 12, 96);
            }

            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        private BitmapSource CreateHoldSlateFrame(int width, int height, string holdText, string? holdLogoPath, bool showBranding)
        {

            var imageUri = !string.IsNullOrWhiteSpace(holdLogoPath) && File.Exists(holdLogoPath)
                ? new Uri(Path.GetFullPath(holdLogoPath), UriKind.Absolute)
                : null;

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.Black, null, new System.Windows.Rect(0, 0, width, height));
                if (showBranding)
                {
                    var hasText = !string.IsNullOrWhiteSpace(holdText);
                    var imageHeight = hasText ? height * 0.8 : height;
                    if (imageUri != null)
                    {
                        try
                        {
                            var bitmap = new BitmapImage();
                            bitmap.BeginInit();
                            bitmap.CacheOption = BitmapCacheOption.OnLoad;
                            bitmap.UriSource = imageUri;
                            bitmap.EndInit();
                            bitmap.Freeze();
                            var scale = Math.Min((double)width / bitmap.PixelWidth, imageHeight / bitmap.PixelHeight);
                            var w = bitmap.PixelWidth * scale;
                            var h = bitmap.PixelHeight * scale;
                            dc.DrawImage(bitmap, new System.Windows.Rect((width - w) / 2, (imageHeight - h) / 2, w, h));
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[HOLD] Branding image could not be loaded: {ex.Message}");
                        }
                    }
                    if (hasText)
                    {
                        var text = new FormattedText(holdText, System.Globalization.CultureInfo.CurrentCulture,
                            FlowDirection.LeftToRight, new Typeface("Segoe UI"), 48, Brushes.White, 1.0)
                        {
                            MaxTextWidth = width * 0.9,
                            MaxTextHeight = height * 0.18,
                            TextAlignment = TextAlignment.Center,
                            Trimming = TextTrimming.CharacterEllipsis
                        };
                        dc.DrawText(text, new System.Windows.Point(width * 0.05, height * 0.82));
                    }
                }
            }
            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        private static void DrawText(DrawingContext dc, string text, double fontSize, FontWeight weight, Brush color, double x, double y)
        {
            var formattedText = new FormattedText(
                text,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, weight, FontStretches.Normal),
                fontSize,
                color,
                1.0);

            dc.DrawText(formattedText, new System.Windows.Point(x, y));
        }

        // ===== Update checking =====
        private async void MenuCheckForUpdates_Click(object sender, RoutedEventArgs e)
        {
            await CheckForUpdatesAsync(forceCheck: true);
        }

        private async Task CheckForUpdatesAsync(bool forceCheck = false)
        {
            if (_updateCheckService == null)
                return;

            try
            {
                var release = await _updateCheckService.CheckForUpdateAsync(forceCheck);
                if (release != null)
                {
                    var result = MessageBox.Show(
                        this,
                        $"A new version is available:\n\nCurrent: {UpdateCheckService.GetCurrentVersion()}\nAvailable: {release.Version}\n\nWould you like to download it?",
                        "Update Available",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);

                    if (result == MessageBoxResult.Yes)
                    {
                        // Open GitHub Releases page
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = release.ReleaseUrl,
                            UseShellExecute = true
                        });
                    }
                }
                else if (forceCheck)
                {
                    MessageBox.Show(this, "You are running the latest version.", "No Update Available", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Update check failed: {ex.Message}");
                if (forceCheck)
                {
                    MessageBox.Show(this, $"Failed to check for updates: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }

    internal sealed class PlaceholderOutput : OPOP.Core.Interfaces.IOutput
    {
        public string Name { get; }
        public bool IsRunning { get; private set; }

        public PlaceholderOutput(string name)
        {
            Name = name;
        }

        public void Start(int width, int height, int fps)
        {
            IsRunning = true;
        }

        public void Stop()
        {
            IsRunning = false;
        }

        public void SendFrame(ReadOnlyMemory<byte> rgbaFrame, int width, int height)
        {
            if (!IsRunning)
                return;
        }

        public void Dispose()
        {
            Stop();
        }
    }

    internal sealed class SavedOutputConfig
    {
        public string Name { get; set; } = string.Empty;
        public bool Enabled { get; set; }
        public LiveSourceType SourceType { get; set; } = LiveSourceType.NDI;
        public string SourceLocation { get; set; } = string.Empty;
        public int SourceSlot { get; set; } = 1;
        public string StreamKey { get; set; } = string.Empty;
        public int VideoBitrateKbps { get; set; } = 0;
    }

    public class InputViewModel
    {
        private int _level;
        private bool _enabled;
        private string _name = string.Empty;
        private string? _liveInputId;
        private LiveSourceType _sourceType = LiveSourceType.Other;
        private string _sourceLocation = string.Empty;
        private int _sourceSlot = 1;
        private string _streamKey = string.Empty;
        private int _videoBitrateKbps = 0;

        public string Name
        {
            get => _name;
            set => SetProperty(ref _name, value ?? string.Empty, nameof(Name));
        }

        public string? LiveInputId
        {
            get => _liveInputId;
            set => SetProperty(ref _liveInputId, value, nameof(LiveInputId));
        }

        public LiveSourceType SourceType
        {
            get => _sourceType;
            set => SetProperty(ref _sourceType, value, nameof(SourceType), nameof(OutputDetails));
        }

        public string SourceLocation
        {
            get => _sourceLocation;
            set => SetProperty(ref _sourceLocation, value ?? string.Empty, nameof(SourceLocation), nameof(OutputDetails));
        }

        public int SourceSlot
        {
            get => _sourceSlot;
            set => SetProperty(ref _sourceSlot, value, nameof(SourceSlot));
        }

        /// <summary>
        /// Stream key for RTMP(S) outputs. Not shown in <see cref="OutputDetails"/>.
        /// </summary>
        public string StreamKey
        {
            get => _streamKey;
            set => SetProperty(ref _streamKey, value ?? string.Empty, nameof(StreamKey));
        }

        /// <summary>
        /// Per-output bitrate override (kbps) for RTMP(S). 0 means use the global output encoding setting.
        /// </summary>
        public int VideoBitrateKbps
        {
            get => _videoBitrateKbps;
            set => SetProperty(ref _videoBitrateKbps, value, nameof(VideoBitrateKbps));
        }

        public string OutputDetails => string.IsNullOrWhiteSpace(SourceLocation)
            ? SourceType.ToString()
            : SourceLocation;

        public int Level { get => _level; set => SetProperty(ref _level, value, nameof(Level)); }
        public string NdiAudioStatus
        {
            get => _ndiAudioStatus;
            set => SetProperty(ref _ndiAudioStatus, value ?? string.Empty, nameof(NdiAudioStatus));
        }
        public bool Enabled { get => _enabled; set => SetProperty(ref _enabled, value, nameof(Enabled)); }

        private string _ndiAudioStatus = "Audio: waiting";

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public static string GetDisplayVersion()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version == null ? string.Empty : $"v{version.Major}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";
        }

        private void SetProperty<T>(ref T field, T value, string propertyName, params string[] additionalPropertyNames)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;

            field = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
            foreach (var additionalPropertyName in additionalPropertyNames)
            {
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(additionalPropertyName));
            }
        }
    }
}
