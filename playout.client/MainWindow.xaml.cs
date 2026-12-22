using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media;
using Microsoft.Win32;
using OPOP.Core.IPC;
using OPOP.Core.Models;
using OPOP.Core.Services;
using OPOP.Editor;

namespace OPOP.Client
{
    public partial class MainWindow : Window
    {
        public sealed class PlaylistTreeRow
        {
            public bool IsGroup { get; init; }
            public ClipGroup? Group { get; init; }
            public PlaylistItem? Item { get; init; }
            public string? ParentGroupId { get; init; }
            public int Depth { get; init; }
            public int SequenceIndex { get; init; }
            public double? GroupTotalDurationSeconds { get; init; }
            public System.Windows.Media.ImageSource? ThumbnailSource { get; set; }

            public string SequenceDisplay => IsGroup ? string.Empty : SequenceIndex.ToString();

            public string DisplayTitle
            {
                get
                {
                    var indent = new string(' ', Math.Max(0, Depth) * 4);
                    if (IsGroup)
                        return $"{indent}{(Group?.IsExpanded == true ? "▼" : "▶")} {Group?.Name ?? "(group)"}";

                    var reviewMark = Item?.NeedsReview == true ? "⚠ " : string.Empty;
                    return $"{indent}{reviewMark}{Item?.Title ?? "[No Title]"}";
                }
            }

            public string DurationDisplay
            {
                get
                {
                    if (IsGroup)
                    {
                        // Display group total duration
                        if (GroupTotalDurationSeconds.HasValue && GroupTotalDurationSeconds >= 0)
                        {
                            var ts = TimeSpan.FromSeconds(GroupTotalDurationSeconds.Value);
                            return ts.ToString(@"hh\:mm\:ss");
                        }
                        return "00:00:00";
                    }
                    return Item?.DurationDisplay ?? string.Empty;
                }
            }

            public string TypeDisplay => IsGroup ? "Group" : (Item?.IsLive == true ? "Live" : "File");
            public string ScheduledDisplay => IsGroup
                ? FormatScheduled(Group?.DaysOfWeek ?? DayOfWeekFlags.None, Group?.PlayTime)
                : Item?.ScheduledDisplay ?? string.Empty;
            public string EstimatedPlayDisplay => IsGroup ? string.Empty : Item?.EstimatedPlayDisplay ?? string.Empty;
            public string PlayedAtDisplay => IsGroup ? string.Empty : Item?.PlayedAtDisplay ?? string.Empty;
            public string TrimDisplay => IsGroup ? string.Empty : Item?.TrimDisplay ?? string.Empty;
            public string WillPlayAtDisplay { get; init; } = string.Empty;
            public string ReviewDisplay => !IsGroup && Item?.NeedsReview == true ? (Item.ReviewNote ?? "Needs review") : string.Empty;
        }

        private PlaylistEditor? _editor;
        private string? _currentFilePath;
        private readonly DispatcherTimer _clockTimer = new DispatcherTimer();
        private readonly DispatcherTimer _serverStatusTimer = new DispatcherTimer();
        private readonly DispatcherTimer _scheduleTimer = new DispatcherTimer();
        private readonly DispatcherTimer _crashSafeAutosaveTimer = new DispatcherTimer();
        private readonly ObservableCollection<PlaylistTreeRow> _playlistTreeRows = new();
        private bool _isUpdatingSliderFromServer = false;
        private bool _isUserScrubbingSlider = false;
        private readonly MediaPlayer _durationProbePlayer = new MediaPlayer();
        private Point _dragStartPoint;
        private DateTime _dragMouseDownAtUtc;
        private static readonly TimeSpan DragIntentDelay = TimeSpan.FromMilliseconds(140);
        private bool _isScheduleDispatchInProgress;
        private string? _lastScheduledKey;
        private readonly Dictionary<string, string> _liveInputNamesById = new(StringComparer.Ordinal);
        private bool _wasServerPlaying;
        private bool _isAutoAdvancing;
        private bool _isPollingPlayback;
        private bool _isStartingPlayback;
        private int _playbackCommandVersion;
        private PlaylistItem? _playingItem;
        private double _lastPolledPositionSeconds = -1;
        private DateTime _lastPositionChangeUtc = DateTime.MinValue;
        private static readonly TimeSpan ClientStallTimeout = TimeSpan.FromSeconds(15);
        private readonly HashSet<string> _conflictPromptedKeys = new(StringComparer.Ordinal);
        private bool _isCheckingScheduleConflict;
        private UpdateCheckService? _updateCheckService;
        private bool _suppressConnectErrorDialogs;
        private readonly OPOP.Core.Services.SettingsService _settingsService = new();

        /// <summary>
        /// Fallback autosave location used when the operator builds/edits a playlist in the
        /// client without ever doing an explicit File &gt; Save. Without this, closing the
        /// client discarded unsaved playlist state entirely, since LastPlaylistPath is only
        /// set by the explicit Load/Save/Save As handlers.
        /// </summary>
        private static readonly string AutoSavePlaylistPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OPOP", "client_autosave_playlist.json");

        public MainWindow()
        {
            Title = $"OPOP Client {GetDisplayVersion()}";
            InitializeComponent();

            CommandBindings.Add(new CommandBinding(ApplicationCommands.Cut, (s, e) => BtnCut_Click(s, e)));
            CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (s, e) => BtnCopy_Click(s, e)));
            CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (s, e) => BtnPaste_Click(s, e)));
            var pasteAbove = new RoutedCommand();
            CommandBindings.Add(new CommandBinding(pasteAbove, (s, e) => PasteSelection(true)));
            InputBindings.Add(new KeyBinding(pasteAbove, Key.V, ModifierKeys.Control | ModifierKeys.Shift));
            CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, (s, e) => BtnDelete_Click(s, e)));

            InputBindings.Add(new KeyBinding(ApplicationCommands.Cut, Key.X, ModifierKeys.Control));
            InputBindings.Add(new KeyBinding(ApplicationCommands.Copy, Key.C, ModifierKeys.Control));
            InputBindings.Add(new KeyBinding(ApplicationCommands.Paste, Key.V, ModifierKeys.Control));
            _editor = new PlaylistEditor();
            _editor.Create("Untitled Playlist");
            PlaylistView.ItemsSource = _playlistTreeRows;
            RefreshPlaylistView();
            _clockTimer.Interval = TimeSpan.FromSeconds(1);
            _clockTimer.Tick += (_, _) =>
            {
                ClockText.Text = DateTime.Now.ToString("HH:mm:ss");
                PlaylistView.Items.Refresh();
            };
            _clockTimer.Start();

            _serverStatusTimer.Interval = TimeSpan.FromMilliseconds(250);
            _serverStatusTimer.Tick += async (_, _) => await PollServerPlaybackStatusAsync().ConfigureAwait(true);

            _scheduleTimer.Interval = TimeSpan.FromSeconds(1);
            _scheduleTimer.Tick += ScheduleTimer_Tick;
            _scheduleTimer.Start();

            _crashSafeAutosaveTimer.Interval = TimeSpan.FromSeconds(10);
            _crashSafeAutosaveTimer.Tick += (_, _) => SaveCrashSafeSnapshot();
            // Intentionally not started here - started after RestoreLastSessionAsync
            // completes, so it cannot fire mid-restore and overwrite the crash-safe
            // snapshot with a still-loading/blank playlist (which would permanently
            // destroy the previous session's snapshot on the very next launch).

            _durationProbePlayer.MediaOpened += DurationProbePlayer_MediaOpened;
            _durationProbePlayer.MediaFailed += DurationProbePlayer_MediaFailed;

            // Initialize update check service
            _updateCheckService = new UpdateCheckService("bhicks1017/OPOP");
            _ = CheckForUpdatesAsync(); // Fire and forget, no await needed

            UpdateStatusBar();
            var startupSettings = EnsureClientStartupDefaults();
            var launchOnStartup = startupSettings.ClientLaunchOnWindowsStartup ?? startupSettings.LaunchOnWindowsStartup;
            ChkLaunchOnStartup.IsChecked = launchOnStartup;
            ApplyAutoStartSetting();

            _ = RestoreLastSessionAsync().ContinueWith(_ =>
            {
                Dispatcher.Invoke(() => _crashSafeAutosaveTimer.Start());
            }, TaskScheduler.Default);
        }

        private AppSettings EnsureClientStartupDefaults()
        {
            var settings = _settingsService.GetSettings();
            var changed = false;

            if (!settings.ClientLaunchOnWindowsStartup.HasValue)
            {
                settings.ClientLaunchOnWindowsStartup = true;
                changed = true;
            }

            if (settings.ClientLaunchOnWindowsStartup == true && !settings.LaunchOnWindowsStartup)
            {
                settings.LaunchOnWindowsStartup = true;
                changed = true;
            }

            if (changed)
            {
                _settingsService.SaveSettings(settings);
            }

            return settings;
        }

        /// <summary>
        /// Syncs the Windows HKCU Run registry entry for this client with the persisted
        /// LaunchOnWindowsStartup setting, so toggling the setting takes effect immediately
        /// and a reboot will relaunch the client automatically when enabled.
        /// </summary>
        private void ApplyAutoStartSetting()
        {
            try
            {
                var settings = _settingsService.GetSettings();
                var launchOnStartup = settings.ClientLaunchOnWindowsStartup ?? settings.LaunchOnWindowsStartup;
                var exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(exePath))
                    return;

                OPOP.Core.Services.AutoStartService.SetAutoStart("OPOP.Client", exePath, launchOnStartup);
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
                var isEnabled = OPOP.Core.Services.AutoStartService.IsAutoStartEnabled("OPOP.Client");
                var rawCommand = OPOP.Core.Services.AutoStartService.GetAutoStartCommand("OPOP.Client");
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
                    Debug.WriteLine($"[AUTO-START] Drift detected: expected '{expectedCommand}', actual '{rawCommand ?? "<missing>"}'. Settings file: {_settingsService.SettingsFilePath}");
                    StatusText.Text = "Startup registration check failed. Use Repair Startup to re-register.";
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AUTO-START] Validation failed: {ex.Message}");
            }
        }

        private void BtnRepairStartup_Click(object sender, RoutedEventArgs e)
        {
            RepairStartupRegistration();
        }

        private void RepairStartupRegistration()
        {
            try
            {
                var settings = _settingsService.GetSettings();
                var launchOnStartup = settings.ClientLaunchOnWindowsStartup ?? settings.LaunchOnWindowsStartup;
                var exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(exePath))
                    return;

                OPOP.Core.Services.AutoStartService.SetAutoStart("OPOP.Client", exePath, launchOnStartup);
                ValidateAutoStartRegistration(launchOnStartup, exePath);
                StatusText.Text = launchOnStartup ? "Startup repaired." : "Startup is disabled.";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Startup repair failed: {ex.Message}";
            }
        }

        private async Task RestoreLastSessionAsync()
        {
            try
            {
                var settings = _settingsService.GetSettings();

                if (File.Exists(AutoSavePlaylistPath))
                {
                    // Prefer the crash-safe autosave snapshot first. This survives hard power
                    // loss where clean shutdown handlers never run.
                    await _editor!.LoadAsync(AutoSavePlaylistPath).ConfigureAwait(true);
                    NormalizePlaylistGroupMembership(_editor.Playlist);
                    _lastScheduledKey = null;
                    RefreshPlaylistView();
                    StatusText.Text = "Restored crash-safe session snapshot";
                    UpdateStatusBar();
                    await AutoLocateMissingFiles();
                }
                else if (!string.IsNullOrWhiteSpace(settings.PlaylistEditorLastPlaylistPath) && File.Exists(settings.PlaylistEditorLastPlaylistPath))
                {
                    await _editor!.LoadAsync(settings.PlaylistEditorLastPlaylistPath).ConfigureAwait(true);
                    NormalizePlaylistGroupMembership(_editor.Playlist);
                    _currentFilePath = settings.PlaylistEditorLastPlaylistPath;
                    _lastScheduledKey = null;
                    RefreshPlaylistView();
                    StatusText.Text = $"Restored last playlist: {Path.GetFileName(settings.PlaylistEditorLastPlaylistPath)}";
                    UpdateStatusBar();
                    await AutoLocateMissingFiles();
                }
                else if (!string.IsNullOrWhiteSpace(settings.LastPlaylistPath) && File.Exists(settings.LastPlaylistPath))
                {
                    await _editor!.LoadAsync(settings.LastPlaylistPath).ConfigureAwait(true);
                    NormalizePlaylistGroupMembership(_editor.Playlist);
                    _currentFilePath = settings.LastPlaylistPath;
                    _lastScheduledKey = null;
                    RefreshPlaylistView();
                    StatusText.Text = $"Restored last playlist: {Path.GetFileName(settings.LastPlaylistPath)}";
                    UpdateStatusBar();
                    await AutoLocateMissingFiles();
                }

                if (settings.AutoScheduleEnabled)
                {
                    ChkAutoSchedule.IsChecked = true;
                }

                _ = AutoConnectOnStartupAsync();
                _ = ReconcileWallClockOnStartupAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[RESTORE-SESSION] Failed to restore last session: {ex.Message}");
            }
        }

        private async Task AutoConnectOnStartupAsync()
        {
            try
            {
                // Give the Server a moment to finish starting up if both were launched together
                // (e.g. after an unattended reboot via Windows startup entries).
                await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(true);

                if (_ipcClient?.IsConnected == true)
                    return;

                string pipeName = ServerPipeBox.Text.Trim();
                if (string.IsNullOrWhiteSpace(pipeName))
                    return;

                // Unattended reboot resilience: keep trying quietly for ~30 seconds so
                // operators don't need to manually click Connect after startup.
                var deadline = DateTime.UtcNow.AddSeconds(30);
                var attempt = 0;
                _suppressConnectErrorDialogs = true;
                try
                {
                    while (_ipcClient?.IsConnected != true && DateTime.UtcNow < deadline)
                    {
                        attempt++;
                        StatusText.Text = $"Auto-connecting to '{pipeName}' (attempt {attempt})...";
                        await ConnectToPipeAsync(pipeName).ConfigureAwait(true);

                        if (_ipcClient?.IsConnected == true)
                        {
                            StatusText.Text = $"Auto-connected to '{pipeName}'";
                            return;
                        }

                        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
                    }
                }
                finally
                {
                    _suppressConnectErrorDialogs = false;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[AUTO-CONNECT] Failed: {ex.Message}");
            }
        }

        /// <summary>
        /// After a Client restart (or unattended reboot recovery), figures out what should
        /// currently be airing based on wall-clock time against the restored playlist's
        /// schedule, and resumes playback at the correct item and offset instead of leaving
        /// the station silent or restarting from the top. Mirrors the resilience philosophy
        /// of Auto Schedule, but applied to the Client process itself being relaunched.
        /// </summary>
        private async Task ReconcileWallClockOnStartupAsync()
        {
            try
            {
                var settings = _settingsService.GetSettings();
                if (!settings.AutoScheduleEnabled || _editor?.Playlist == null)
                    return;

                // Wait for auto-connect to establish the IPC pipe before trying to issue
                // playback commands; also gives the server a moment to finish starting.
                for (var i = 0; i < 40 && _ipcClient?.IsConnected != true; i++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
                }

                if (_ipcClient?.IsConnected != true)
                    return;

                var now = DateTime.Now;
                var (item, offsetSeconds) = FindWallClockResumePoint(now);
                if (item == null)
                    return;

                var started = await StartPlaylistItemAsync(item, updateStatus: true, silentMissingFile: true, resumeOffsetSeconds: offsetSeconds).ConfigureAwait(true);
                if (started)
                {
                    var resumeSpan = TimeSpan.FromSeconds(offsetSeconds);
                    StatusText.Text = offsetSeconds > 1
                        ? $"Resumed in progress: {item.Title} (+{resumeSpan.Minutes:D2}:{resumeSpan.Seconds:D2})"
                        : $"Resumed: {item.Title}";
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[WALLCLOCK-RESUME] Failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Determines which scheduled item (if any) should currently be airing at the given
        /// wall-clock time, and how far into it we currently are, by scanning one-time and
        /// recurring schedule times in the restored playlist. Returns (null, 0) if nothing
        /// is currently due (operator should remain stopped/idle rather than guessing).
        /// </summary>
        private (PlaylistItem? Item, double OffsetSeconds) FindWallClockResumePoint(DateTime now)
        {
            if (_editor?.Playlist == null)
                return (null, 0);

            PlaylistItem? bestItem = null;
            double bestOffset = 0;
            DateTime bestStart = DateTime.MinValue;

            foreach (var item in _editor.Playlist.Items)
            {
                if (item.Skip || item.IsLive)
                    continue;

                var duration = item.DurationSeconds ?? 0;
                if (duration <= 0)
                    continue;

                DateTime? start = null;
                if (item.ScheduledStart.HasValue)
                {
                    var candidate = item.ScheduledStart.Value;
                    if (candidate <= now && candidate.AddSeconds(duration) > now)
                        start = candidate;
                }

                if (start == null && item.PlayTime.HasValue && IsScheduledDay(item, now.DayOfWeek))
                {
                    var candidate = now.Date + item.PlayTime.Value;
                    if (candidate <= now && candidate.AddSeconds(duration) > now)
                        start = candidate;
                }

                if (start == null)
                    continue;

                // Prefer the most recently-started item in case multiple schedule windows overlap.
                if (start.Value > bestStart)
                {
                    bestStart = start.Value;
                    bestItem = item;
                    bestOffset = (now - start.Value).TotalSeconds;
                }
            }

            return (bestItem, Math.Max(0, bestOffset));
        }

        // ===== File operations =====
        private async void MenuLoadPlaylist_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Playlist JSON|*.json|All Files|*.*", Multiselect = true };
            if (dlg.ShowDialog() != true) return;

            try
            {
                // Loading the first file replaces the current playlist (existing behavior).
                // Additional selected files are appended/flattened onto it, the same way
                // multiple video files can be added at once, instead of only allowing one
                // playlist file to be opened at a time.
                await _editor!.LoadAsync(dlg.FileNames[0]).ConfigureAwait(true);
                NormalizePlaylistGroupMembership(_editor.Playlist);
                _currentFilePath = dlg.FileNames.Length == 1 ? dlg.FileNames[0] : null;
                if (_currentFilePath != null)
                {
                    _settingsService.SetSetting("LastPlaylistPath", _currentFilePath);
                    _settingsService.SetSetting("PlaylistEditorLastPlaylistPath", _currentFilePath);
                }

                for (var i = 1; i < dlg.FileNames.Length; i++)
                {
                    var json = await File.ReadAllTextAsync(dlg.FileNames[i]).ConfigureAwait(true);
                    var additional = OPOP.Core.Models.PlaylistSerializer.FromJson(json);
                    MergePlaylistInto(_editor.Playlist, additional);
                }

                NormalizePlaylistGroupMembership(_editor.Playlist);
                _lastScheduledKey = null;
                RefreshPlaylistView();
                StatusText.Text = dlg.FileNames.Length == 1
                    ? $"Loaded: {Path.GetFileName(dlg.FileNames[0])}"
                    : $"Loaded {dlg.FileNames.Length} playlists (combined)";
                UpdateStatusBar();

                // Auto-locate missing files silently
                await AutoLocateMissingFiles();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Error loading playlist: {ex.Message}", "Load Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Appends all items and groups from <paramref name="source"/> onto the end of
        /// <paramref name="target"/>, regenerating item/group ids so they can't collide
        /// with anything already in the target playlist.
        /// </summary>
        private static void MergePlaylistInto(Playlist target, Playlist source)
        {
            if (source?.Items == null)
                return;

            var groupIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var group in source.Groups ?? new List<ClipGroup>())
            {
                groupIdMap[group.Id] = Guid.NewGuid().ToString();
            }

            var itemIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in source.Items)
            {
                var oldItemId = item.ItemId;
                item.ItemId = Guid.NewGuid().ToString();
                itemIdMap[oldItemId] = item.ItemId;
                target.Items.Add(item);
            }

            foreach (var group in source.Groups ?? new List<ClipGroup>())
            {
                group.Id = groupIdMap[group.Id];
                if (!string.IsNullOrWhiteSpace(group.ParentGroupId) && groupIdMap.TryGetValue(group.ParentGroupId!, out var mappedParent))
                {
                    group.ParentGroupId = mappedParent;
                }
                else
                {
                    group.ParentGroupId = null;
                }

                group.ChildGroupIds = group.ChildGroupIds
                    .Where(id => groupIdMap.ContainsKey(id))
                    .Select(id => groupIdMap[id])
                    .ToList();

                group.ItemIds = group.ItemIds
                    .Where(id => itemIdMap.ContainsKey(id))
                    .Select(id => itemIdMap[id])
                    .ToList();

                target.Groups.Add(group);
            }
        }

        private async Task AutoLocateMissingFiles()
        {
            var playlistItems = _editor?.Playlist?.Items;
            if (playlistItems == null || playlistItems.Count == 0)
                return;

            var missingItems = playlistItems
                .Where(item => !item.IsLive && !string.IsNullOrWhiteSpace(item.Id) && !File.Exists(item.Id))
                .ToList();

            if (missingItems.Count == 0)
                return;

            StatusText.Text = $"Searching for {missingItems.Count} missing file(s)...";

            var matches = await Task.Run(() =>
            {
                var locatedFiles = new List<KeyValuePair<PlaylistItem, string>>();
                foreach (var item in missingItems)
                {
                    var located = MissingMediaLocator.TryAutoLocateFile(item);
                    if (!string.IsNullOrWhiteSpace(located) && File.Exists(located))
                    {
                        locatedFiles.Add(new KeyValuePair<PlaylistItem, string>(item, located));
                    }
                }

                return locatedFiles;
            });

            foreach (var match in matches)
            {
                var located = match.Value;
                if (OPOP.Core.Services.FFmpegVideoEditor.IsKnownIncompatibleExtension(located))
                {
                    try
                    {
                        located = await OPOP.Core.Services.FFmpegVideoEditor.EnsurePlayableCopyAsync(located).ConfigureAwait(true);
                    }
                    catch
                    {
                        // Fall back to the located path as-is; playback may fail but nothing else is broken.
                    }
                }

                match.Key.Id = located;
                // The previous file's duration is stale once the item is relinked to a
                // different file on disk - clear it and re-probe so the playlist shows
                // the newly located file's actual duration instead of the old one.
                match.Key.DurationSeconds = null;
                _ = ProbeDurationAsync(match.Key);
                Debug.WriteLine($"[AUTO-LOCATE] Found: {match.Value}");
            }

            RefreshPlaylistView();
            StatusText.Text = $"Auto-located {matches.Count} file(s). {CountMissingFiles()} still missing.";
        }

        private int CountMissingFiles()
        {
            var playlistItems = _editor?.Playlist?.Items;
            if (playlistItems == null || playlistItems.Count == 0)
                return 0;

            return playlistItems
                .Count(i => !i.IsLive && !string.IsNullOrWhiteSpace(i.Id) && !File.Exists(i.Id));
        }

        /// <summary>
        /// Re-probes the duration for a single playlist item after it has been relinked to a
        /// newly located file. Run after any modal dialog closes so the ffmpeg/ffprobe discovery
        /// (which is synchronous up to its first await) never blocks a dialog's UI thread.
        /// </summary>
        private async Task ProbeDurationForItemAsync(PlaylistItem item)
        {
            var path = item.Id;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return;

            try
            {
                var probed = await OPOP.Core.Services.FFmpegVideoEditor.GetDurationSecondsAsync(path).ConfigureAwait(true);
                if (probed.HasValue && probed.Value > 0.05)
                {
                    item.DurationSeconds = probed.Value;
                    RefreshPlaylistView();
                    return;
                }
            }
            catch
            {
                // Fall through to MediaPlayer probe below.
            }

            try
            {
                var player = new System.Windows.Media.MediaPlayer();
                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                player.MediaOpened += (_, __) =>
                {
                    if (player.NaturalDuration.HasTimeSpan)
                        item.DurationSeconds = player.NaturalDuration.TimeSpan.TotalSeconds;
                    try { player.Close(); } catch { }
                    tcs.TrySetResult(true);
                };
                player.MediaFailed += (_, __) =>
                {
                    try { player.Close(); } catch { }
                    tcs.TrySetResult(false);
                };

                player.Open(new Uri(path, UriKind.Absolute));
                await Task.WhenAny(tcs.Task, Task.Delay(5000)).ConfigureAwait(true);
                RefreshPlaylistView();
            }
            catch
            {
                // Ignore probe failures; duration stays unknown.
            }
        }

        private void MenuCheckMissingFiles_Click(object sender, RoutedEventArgs e)
        {
            var playlistItems = _editor?.Playlist?.Items;
            if (playlistItems == null || playlistItems.Count == 0)
            {
                MessageBox.Show(this, "No playlist loaded.", "No Playlist", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var stillMissing = playlistItems
                .Where(i => !i.IsLive && !string.IsNullOrWhiteSpace(i.Id) && !File.Exists(i.Id))
                .ToList();

            if (stillMissing.Count == 0)
            {
                MessageBox.Show(this, "All files in the playlist are available.", "All Found", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // Show the OBS-style missing files dialog
            var missingDialog = new MissingFilesDialog(stillMissing);
            if (missingDialog.ShowDialog() == true)
            {
                // User found matching files, refresh the view
                RefreshPlaylistView();

                // Duration probing is deferred until after the dialog closes so the
                // Apply button doesn't have to wait on synchronous ffmpeg discovery
                // on the UI thread before the dialog can close.
                foreach (var located in playlistItems.Where(i => !i.IsLive && !string.IsNullOrWhiteSpace(i.Id) && File.Exists(i.Id) && i.DurationSeconds == null))
                {
                    _ = ProbeDurationForItemAsync(located);
                }

                if (missingDialog.ApplyAndSaveRequested)
                {
                    if (!string.IsNullOrWhiteSpace(_currentFilePath))
                    {
                        try
                        {
                            _editor?.SaveAsync(_currentFilePath).GetAwaiter().GetResult();
                            StatusText.Text = $"Applied and saved {missingDialog.FileMatches.Count} match(es). {CountMissingFiles()} remaining.";
                        }
                        catch (Exception ex)
                        {
                            MessageBox.Show(this, $"Failed to save playlist after applying matches: {ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
                            StatusText.Text = $"Applied {missingDialog.FileMatches.Count} match(es) but save failed.";
                        }
                    }
                    else
                    {
                        var saveDialog = new SaveFileDialog { Filter = "Playlist JSON|*.json", DefaultExt = ".json" };
                        if (saveDialog.ShowDialog() == true)
                        {
                            _currentFilePath = saveDialog.FileName;
                            try
                            {
                                _editor?.SaveAsync(_currentFilePath).GetAwaiter().GetResult();
                                StatusText.Text = $"Applied and saved {missingDialog.FileMatches.Count} match(es). {CountMissingFiles()} remaining.";
                            }
                            catch (Exception ex)
                            {
                                MessageBox.Show(this, $"Failed to save playlist after applying matches: {ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
                                StatusText.Text = $"Applied {missingDialog.FileMatches.Count} match(es) but save failed.";
                            }
                        }
                        else
                        {
                            StatusText.Text = $"Applied {missingDialog.FileMatches.Count} match(es). Save was cancelled.";
                        }
                    }
                }
                else
                {
                    StatusText.Text = $"Located {missingDialog.FileMatches.Count} missing file(s). {CountMissingFiles()} remaining.";
                }
            }
        }

        private async void MenuSavePlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_currentFilePath))
            {
                var dlg = new SaveFileDialog { Filter = "Playlist JSON|*.json", DefaultExt = ".json" };
                if (dlg.ShowDialog() != true) return;
                _currentFilePath = dlg.FileName;
            }

            await SavePlaylistToCurrentFileAsync().ConfigureAwait(true);
        }

        private async void MenuSaveAsPlaylist_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "Playlist JSON|*.json",
                DefaultExt = ".json",
                FileName = string.IsNullOrEmpty(_currentFilePath) ? string.Empty : Path.GetFileName(_currentFilePath),
                InitialDirectory = string.IsNullOrEmpty(_currentFilePath) ? string.Empty : Path.GetDirectoryName(_currentFilePath)
            };
            if (dlg.ShowDialog() != true) return;

            _currentFilePath = dlg.FileName;
            await SavePlaylistToCurrentFileAsync().ConfigureAwait(true);
        }

        private async Task SavePlaylistToCurrentFileAsync()
        {
            try
            {
                await _editor!.SaveAsync(_currentFilePath).ConfigureAwait(true);
                RefreshPlaylistView();
                StatusText.Text = $"Saved: {Path.GetFileName(_currentFilePath)}";
                _settingsService.SetSetting("LastPlaylistPath", _currentFilePath);
                _settingsService.SetSetting("PlaylistEditorLastPlaylistPath", _currentFilePath);
                SaveCrashSafeSnapshot();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Error saving playlist: {ex.Message}", "Save Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        // ===== Edit operations =====
        private static string FormatScheduled(DayOfWeekFlags dayFlags, TimeSpan? time)
        {
            if (dayFlags == DayOfWeekFlags.None && time == null)
                return string.Empty;

            string dayText = dayFlags == DayOfWeekFlags.None ? "No Day" : dayFlags.ToString();
            string timeText = time?.ToString(@"hh\:mm\:ss") ?? "--:--:--";
            return $"{dayText} {timeText}";
        }

        private void RefreshPlaylistView()
        {
            _playlistTreeRows.Clear();

            if (_editor?.Playlist == null)
                return;

            NormalizePlaylistGroupMembership(_editor.Playlist);
            int sequence = 0;
            var groupsById = _editor.Playlist.Groups.ToDictionary(g => g.Id, g => g, StringComparer.Ordinal);
            var rootGroups = _editor.Playlist.Groups
                .Where(g => string.IsNullOrWhiteSpace(g.ParentGroupId) || !groupsById.ContainsKey(g.ParentGroupId!))
                .ToList();

            var cursor = ComputeWillPlayCursorStart();

            foreach (var group in rootGroups)
            {
                AddGroupRows(group, null, 0, ref sequence, groupsById, ref cursor);
            }

            foreach (var item in _editor.Playlist.Items.Where(i => string.IsNullOrWhiteSpace(i.GroupId)))
            {
                sequence++;
                _playlistTreeRows.Add(CreateItemRow(item, null, 0, sequence, ref cursor));
            }

            PlaylistView.Items.Refresh();
            LoadPlaylistThumbnails();
        }

        /// <summary>
        /// Loads cached thumbnails synchronously (fast path) and kicks off background
        /// generation for any rows missing a cached thumbnail, respecting the
        /// EnableThumbnails setting.
        /// </summary>
        private void LoadPlaylistThumbnails()
        {
            if (!_settingsService.GetSettings().EnableThumbnails)
                return;

            foreach (var row in _playlistTreeRows)
            {
                if (row.IsGroup || row.Item == null || row.Item.IsLive)
                    continue;

                var sourcePath = row.Item.Id;
                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                    continue;

                var cached = OPOP.Core.Services.ThumbnailService.GetCachedThumbnailPath(sourcePath);
                if (cached != null)
                {
                    row.ThumbnailSource = LoadThumbnailImage(cached);
                    continue;
                }

                _ = GenerateAndApplyThumbnailAsync(row, sourcePath);
            }

            PlaylistView.Items.Refresh();
        }

        private async Task GenerateAndApplyThumbnailAsync(PlaylistTreeRow row, string sourcePath)
        {
            var thumbPath = await OPOP.Core.Services.ThumbnailService.GetOrCreateThumbnailAsync(sourcePath);
            if (thumbPath == null)
                return;

            await Dispatcher.InvokeAsync(() =>
            {
                row.ThumbnailSource = LoadThumbnailImage(thumbPath);
                PlaylistView.Items.Refresh();
            });
        }

        private static System.Windows.Media.Imaging.BitmapImage? LoadThumbnailImage(string path)
        {
            try
            {
                var bitmap = new System.Windows.Media.Imaging.BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                bitmap.UriSource = new Uri(path, UriKind.Absolute);
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Determine the wall-clock anchor to project "will play" times from: if something is
        /// currently playing, project from its estimated end time; otherwise, project from now.
        /// </summary>
        private DateTime ComputeWillPlayCursorStart()
        {
            if (_playingItem != null && _playingItem.ActualPlayedAt.HasValue)
            {
                var remaining = _playingItem.DurationSeconds ?? 0;
                return _playingItem.ActualPlayedAt.Value.AddSeconds(remaining);
            }

            return DateTime.Now;
        }

        /// <summary>
        /// Builds the full item playback order (root items + all group items, in group/ItemIds
        /// order) regardless of whether groups are collapsed in the UI tree. Auto-advance must
        /// use this instead of `_playlistTreeRows`, since collapsed groups omit their child rows
        /// from that collection entirely and would otherwise cause auto-advance to lose track of
        /// the currently playing item and stop free-play once a collapsed group finished.
        /// </summary>
        private List<PlaylistItem> BuildFlatPlaybackOrder()
        {
            var items = new List<PlaylistItem>();
            if (_editor?.Playlist == null)
                return items;

            var groupsById = _editor.Playlist.Groups.ToDictionary(g => g.Id, g => g, StringComparer.Ordinal);
            var rootGroups = _editor.Playlist.Groups
                .Where(g => string.IsNullOrWhiteSpace(g.ParentGroupId) || !groupsById.ContainsKey(g.ParentGroupId!))
                .ToList();

            void AddGroupItems(ClipGroup group)
            {
                foreach (var childGroupId in group.ChildGroupIds)
                {
                    if (groupsById.TryGetValue(childGroupId, out var childGroup))
                        AddGroupItems(childGroup);
                }

                var availableById = _editor!.Playlist.Items
                    .Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal))
                    .GroupBy(i => i.ItemId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => new Queue<PlaylistItem>(g), StringComparer.Ordinal);
                var renderedItems = new HashSet<PlaylistItem>();

                foreach (var itemId in group.ItemIds)
                {
                    if (string.IsNullOrWhiteSpace(itemId))
                        continue;

                    if (!availableById.TryGetValue(itemId, out var queue) || queue.Count == 0)
                        continue;

                    var item = queue.Dequeue();
                    if (!renderedItems.Add(item))
                        continue;

                    items.Add(item);
                }

                foreach (var item in _editor.Playlist.Items.Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal)))
                {
                    if (!renderedItems.Add(item))
                        continue;

                    items.Add(item);
                }
            }

            foreach (var group in rootGroups)
            {
                AddGroupItems(group);
            }

            foreach (var item in _editor.Playlist.Items.Where(i => string.IsNullOrWhiteSpace(i.GroupId)))
            {
                items.Add(item);
            }

            return items;
        }

        private void AddGroupRows(ClipGroup group, string? parentGroupId, int depth, ref int sequence, Dictionary<string, ClipGroup> groupsById, ref DateTime cursor)
        {
            _playlistTreeRows.Add(new PlaylistTreeRow
            {
                IsGroup = true,
                Group = group,
                ParentGroupId = parentGroupId,
                Depth = depth,
                GroupTotalDurationSeconds = CalculateGroupTotalDuration(group)
            });

            if (!group.IsExpanded)
                return;

            foreach (var childGroupId in group.ChildGroupIds)
            {
                if (groupsById.TryGetValue(childGroupId, out var childGroup))
                    AddGroupRows(childGroup, group.Id, depth + 1, ref sequence, groupsById, ref cursor);
            }

            var availableById = _editor!.Playlist.Items
                .Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal))
                .GroupBy(i => i.ItemId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new Queue<PlaylistItem>(g), StringComparer.Ordinal);
            var renderedItems = new HashSet<PlaylistItem>();

            foreach (var itemId in group.ItemIds)
            {
                if (string.IsNullOrWhiteSpace(itemId))
                    continue;

                if (!availableById.TryGetValue(itemId, out var queue) || queue.Count == 0)
                    continue;

                var item = queue.Dequeue();
                if (!renderedItems.Add(item))
                    continue;

                sequence++;
                _playlistTreeRows.Add(CreateItemRow(item, group.Id, depth + 1, sequence, ref cursor));
            }

            foreach (var item in _editor.Playlist.Items.Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal)))
            {
                if (!renderedItems.Add(item))
                    continue;

                sequence++;
                _playlistTreeRows.Add(CreateItemRow(item, group.Id, depth + 1, sequence, ref cursor));
            }
        }

        private static PlaylistTreeRow CreateItemRow(PlaylistItem item, string? parentGroupId, int depth, int sequence, ref DateTime cursor)
        {
            string willPlayAtDisplay = string.Empty;
            if (!item.Skip)
            {
                willPlayAtDisplay = cursor.ToString("ddd HH:mm:ss");
                cursor = cursor.AddSeconds(item.DurationSeconds ?? 0);
            }

            return new PlaylistTreeRow
            {
                IsGroup = false,
                Item = item,
                ParentGroupId = parentGroupId,
                Depth = depth,
                SequenceIndex = sequence,
                WillPlayAtDisplay = willPlayAtDisplay
            };
        }

        private static void NormalizePlaylistGroupMembership(Playlist playlist)
        {
            if (playlist.Groups.Count == 0 || playlist.Items.Count == 0)
                return;

            var groupsById = playlist.Groups.ToDictionary(g => g.Id, g => g, StringComparer.Ordinal);
            var allItemIds = new HashSet<string>(playlist.Items.Select(i => i.ItemId), StringComparer.Ordinal);

            foreach (var group in playlist.Groups)
            {
                group.ChildGroupIds = group.ChildGroupIds
                    .Where(childId => !string.IsNullOrWhiteSpace(childId) && groupsById.ContainsKey(childId))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();

                group.ItemIds = group.ItemIds
                    .Where(itemId => !string.IsNullOrWhiteSpace(itemId) && allItemIds.Contains(itemId))
                    .ToList();
            }

            var remainingByGroup = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            foreach (var group in playlist.Groups)
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var itemId in group.ItemIds)
                {
                    counts[itemId] = counts.TryGetValue(itemId, out var count) ? count + 1 : 1;
                }

                remainingByGroup[group.Id] = counts;
            }

            var seenByGroup = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);

            bool TryConsume(string groupId, string itemId)
            {
                if (!remainingByGroup.TryGetValue(groupId, out var remaining))
                    return false;

                if (!remaining.TryGetValue(itemId, out var count) || count <= 0)
                    return false;

                remaining[itemId] = count - 1;
                return true;
            }

            foreach (var item in playlist.Items)
            {
                string? assignedGroupId = null;

                if (!string.IsNullOrWhiteSpace(item.GroupId) && groupsById.ContainsKey(item.GroupId!) && TryConsume(item.GroupId!, item.ItemId))
                {
                    assignedGroupId = item.GroupId;
                }
                else
                {
                    foreach (var group in playlist.Groups)
                    {
                        if (TryConsume(group.Id, item.ItemId))
                        {
                            assignedGroupId = group.Id;
                            break;
                        }
                    }
                }

                if (assignedGroupId == null)
                {
                    if (!string.IsNullOrWhiteSpace(item.GroupId) && groupsById.ContainsKey(item.GroupId!))
                        assignedGroupId = item.GroupId;
                }

                item.GroupId = assignedGroupId;

                if (string.IsNullOrWhiteSpace(assignedGroupId))
                    continue;

                if (!seenByGroup.TryGetValue(assignedGroupId!, out var seenCounts))
                {
                    seenCounts = new Dictionary<string, int>(StringComparer.Ordinal);
                    seenByGroup[assignedGroupId!] = seenCounts;
                }

                var seenCount = seenCounts.TryGetValue(item.ItemId, out var currentSeen) ? currentSeen + 1 : 1;
                seenCounts[item.ItemId] = seenCount;

                var existingCount = groupsById[assignedGroupId!].ItemIds.Count(id => string.Equals(id, item.ItemId, StringComparison.Ordinal));
                if (seenCount > existingCount)
                    groupsById[assignedGroupId!].ItemIds.Add(item.ItemId);
            }
        }

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            var selectedItems = PlaylistView.SelectedItems.OfType<PlaylistTreeRow>()
                .Where(r => !r.IsGroup && r.Item != null)
                .Select(r => r.Item!)
                .ToList();
            if (selectedItems.Count == 0)
                return;

            // Copy should carry only the explicitly selected clips, not their source
            // group tree. This keeps cross-app paste (Client -> Playlist Editor)
            // from unexpectedly recreating container groups.
            SharedPlaylistClipboard.SetItems(selectedItems);

            StatusText.Text = selectedItems.Count == 1 ? "Item copied" : $"Copied {selectedItems.Count} items";
        }

        private int GetInsertIndexAfterSelection()
        {
            if (_editor == null)
                return 0;

            if (PlaylistView.SelectedItem is PlaylistTreeRow { IsGroup: false, Item: not null } selectedRow)
            {
                var selectedIndex = _editor.Playlist.Items.IndexOf(selectedRow.Item);
                if (selectedIndex >= 0)
                    return selectedIndex + 1;
            }

            return _editor.Playlist.Items.Count;
        }

        /// <summary>
        /// Determine which group (if any) newly added/pasted items should be placed into,
        /// based on the current selection: selecting a group targets that group directly;
        /// selecting an item inside a group targets that item's group and inserts right
        /// after it; selecting an ungrouped item or nothing targets no group.
        /// </summary>
        private string? GetTargetGroupIdForSelection(out string? afterItemIdInGroup)
        {
            afterItemIdInGroup = null;
            if (PlaylistView.SelectedItem is not PlaylistTreeRow row)
                return null;

            if (row.IsGroup && row.Group != null)
                return row.Group.Id;

            if (!row.IsGroup && row.Item != null && !string.IsNullOrWhiteSpace(row.ParentGroupId))
            {
                afterItemIdInGroup = row.Item.ItemId;
                return row.ParentGroupId;
            }

            return null;
        }

        private void AddItemToGroupIfNeeded(PlaylistItem item, string? groupId, string? afterItemIdInGroup)
        {
            if (_editor == null || string.IsNullOrWhiteSpace(groupId))
                return;

            _editor.AddItemToGroup(groupId, item.ItemId);
            var group = _editor.Playlist.Groups.FirstOrDefault(g => g.Id == groupId);
            if (group == null)
                return;

            // AddItemToGroup appends to the end; reposition right after the reference
            // item (if any) so newly added/pasted items land where the operator expects
            // instead of always trailing at the bottom of the group.
            group.ItemIds.Remove(item.ItemId);
            var insertAt = group.ItemIds.Count;
            if (!string.IsNullOrWhiteSpace(afterItemIdInGroup))
            {
                var idx = group.ItemIds.IndexOf(afterItemIdInGroup!);
                if (idx >= 0)
                    insertAt = idx + 1;
            }
            group.ItemIds.Insert(insertAt, item.ItemId);
        }

        private void BtnPaste_Click(object sender, RoutedEventArgs e)
        {
            PasteSelection(false);
        }

        private void PasteSelection(bool before)
        {
            if (_editor == null)
                return;
            var selectedItem = (PlaylistView.SelectedItem as PlaylistTreeRow)?.Item;
            var insertIndex = GetInsertIndexAfterSelection();
            if (before && selectedItem != null)
                insertIndex = Math.Max(0, _editor.Playlist.Items.IndexOf(selectedItem));
            var groupData = SharedPlaylistClipboard.GetGroupData();
            if (groupData != null && groupData.Groups.Count > 0 && groupData.RootGroupIds.Count > 0)
            {
                var editor = _editor!;
                var groupIdMap = groupData.Groups.ToDictionary(g => g.Id, _ => Guid.NewGuid().ToString(), StringComparer.Ordinal);
                var itemIdMapQueue = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
                var itemNewIdByIndex = new List<string>(groupData.Items.Count);
                foreach (var srcItem in groupData.Items)
                {
                    var newId = Guid.NewGuid().ToString();
                    itemNewIdByIndex.Add(newId);
                    if (!itemIdMapQueue.TryGetValue(srcItem.ItemId, out var queue))
                    {
                        queue = new Queue<string>();
                        itemIdMapQueue[srcItem.ItemId] = queue;
                    }
                    queue.Enqueue(newId);
                }

                var clonedGroupsByOldId = new Dictionary<string, ClipGroup>(StringComparer.Ordinal);
                foreach (var srcGroup in groupData.Groups)
                {
                    var clone = new ClipGroup
                    {
                        Id = groupIdMap[srcGroup.Id],
                        Name = srcGroup.Name,
                        ParentGroupId = srcGroup.ParentGroupId,
                        ChildGroupIds = srcGroup.ChildGroupIds.ToList(),
                        ItemIds = srcGroup.ItemIds.ToList(),
                        IsExpanded = srcGroup.IsExpanded,
                        IsStacked = srcGroup.IsStacked,
                        Enabled = srcGroup.Enabled,
                        DaysOfWeek = srcGroup.DaysOfWeek,
                        PlayTime = srcGroup.PlayTime
                    };

                    clonedGroupsByOldId[srcGroup.Id] = clone;
                }

                var sourceItemIndexesByGroupId = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                for (int i = 0; i < groupData.Items.Count; i++)
                {
                    var sourceGroupId = groupData.Items[i].GroupId;
                    if (string.IsNullOrWhiteSpace(sourceGroupId))
                        continue;

                    if (!sourceItemIndexesByGroupId.TryGetValue(sourceGroupId!, out var indexes))
                    {
                        indexes = new List<int>();
                        sourceItemIndexesByGroupId[sourceGroupId!] = indexes;
                    }

                    indexes.Add(i);
                }

                foreach (var srcGroup in groupData.Groups)
                {
                    var clone = clonedGroupsByOldId[srcGroup.Id];

                    if (!string.IsNullOrWhiteSpace(srcGroup.ParentGroupId) && groupIdMap.TryGetValue(srcGroup.ParentGroupId, out var mappedParentId))
                        clone.ParentGroupId = mappedParentId;
                    else
                        clone.ParentGroupId = null;

                    clone.ChildGroupIds = srcGroup.ChildGroupIds
                        .Where(groupIdMap.ContainsKey)
                        .Select(id => groupIdMap[id])
                        .ToList();

                    clone.ItemIds = sourceItemIndexesByGroupId.TryGetValue(srcGroup.Id, out var sourceIndexes)
                        ? sourceIndexes.Select(index => itemNewIdByIndex[index]).ToList()
                        : new List<string>();
                }

                foreach (var srcGroup in groupData.Groups)
                {
                    editor.Playlist.Groups.Add(clonedGroupsByOldId[srcGroup.Id]);
                }

                var ownerGroupIdByNewItemId = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var group in clonedGroupsByOldId.Values)
                {
                    foreach (var itemId in group.ItemIds)
                    {
                        if (!ownerGroupIdByNewItemId.ContainsKey(itemId))
                            ownerGroupIdByNewItemId[itemId] = group.Id;
                    }
                }

                var pastedItems = new List<PlaylistItem>();
                for (int itemIndex = 0; itemIndex < groupData.Items.Count; itemIndex++)
                {
                    var srcItem = groupData.Items[itemIndex];
                    var newItemId = itemNewIdByIndex[itemIndex];
                    if (itemIdMapQueue.TryGetValue(srcItem.ItemId, out var queue) && queue.Count > 0)
                        queue.Dequeue();

                    var clone = new PlaylistItem
                    {
                        Id = srcItem.Id,
                        ItemId = newItemId,
                        Title = srcItem.Title,
                        DurationSeconds = srcItem.DurationSeconds,
                        ScheduledStart = srcItem.ScheduledStart,
                        IsLive = srcItem.IsLive,
                        LiveSourceId = srcItem.LiveSourceId,
                        OverlayImage = srcItem.OverlayImage,
                        GroupId = ownerGroupIdByNewItemId.TryGetValue(newItemId, out var ownerGroupId)
                            ? ownerGroupId
                            : (string.IsNullOrWhiteSpace(srcItem.GroupId) ? null : (groupIdMap.TryGetValue(srcItem.GroupId!, out var mappedGroupId) ? mappedGroupId : null)),
                        Repeat = srcItem.Repeat,
                        Skip = srcItem.Skip,
                        DaysOfWeek = srcItem.DaysOfWeek,
                        PlayTime = srcItem.PlayTime,
                        InPointSeconds = srcItem.InPointSeconds,
                        OutPointSeconds = srcItem.OutPointSeconds,
                        VideoSourceWidth = srcItem.VideoSourceWidth,
                        VideoSourceHeight = srcItem.VideoSourceHeight,
                        CropX = srcItem.CropX,
                        CropY = srcItem.CropY,
                        CropWidth = srcItem.CropWidth,
                        CropHeight = srcItem.CropHeight,
                        OutputWidth = srcItem.OutputWidth,
                        OutputHeight = srcItem.OutputHeight,
                        Overlays = srcItem.Overlays?.ToList() ?? new List<Overlay>()
                    };

                    pastedItems.Add(clone);
                }

                for (int i = pastedItems.Count - 1; i >= 0; i--)
                {
                    var cmd = new OPOP.Core.Services.Commands.AddItemCommand(editor.Playlist, pastedItems[i], insertIndex);
                    editor.Undo.Execute(cmd);
                }

                RefreshPlaylistView();
                var itemWord = groupData.Items.Count == 1 ? "item" : "items";
                var groupWord = groupData.Groups.Count == 1 ? "group" : "groups";
                StatusText.Text = $"Pasted {groupData.Items.Count} {itemWord} and {groupData.Groups.Count} {groupWord}";
            }
            else
            {
                var pastedItems = SharedPlaylistClipboard.GetItems();
                if (pastedItems.Count == 0)
                {
                    _editor!.PasteItem(insertIndex);
                    StatusText.Text = "Item pasted";
                }
                else
                {
                    var targetGroupId = GetTargetGroupIdForSelection(out var afterItemIdInGroup);
                    foreach (var item in pastedItems)
                    {
                        item.ItemId = Guid.NewGuid().ToString();
                        item.GroupId = null;
                        var cmd = new OPOP.Core.Services.Commands.AddItemCommand(_editor.Playlist, item, insertIndex++);
                        _editor.Undo.Execute(cmd);
                        AddItemToGroupIfNeeded(item, targetGroupId, afterItemIdInGroup);
                        if (before && selectedItem != null && targetGroupId != null)
                        {
                            var group = _editor.Playlist.Groups.First(g => g.Id == targetGroupId);
                            group.ItemIds.Remove(item.ItemId);
                            group.ItemIds.Insert(Math.Max(0, group.ItemIds.IndexOf(selectedItem.ItemId)), item.ItemId);
                        }
                        afterItemIdInGroup = item.ItemId;
                    }

                    StatusText.Text = pastedItems.Count == 1 ? "Item pasted" : $"Pasted {pastedItems.Count} items";
                }
            }

            RefreshPlaylistView();
            UpdateStatusBar();
        }

        private OPOP.Editor.SharedPlaylistClipboard.GroupClipboardData? BuildGroupClipboardDataForItems(List<PlaylistItem> selectedItems)
        {
            var editor = _editor;
            if (editor == null || selectedItems.Count == 0 || editor.Playlist.Groups.Count == 0)
                return null;

            var groupsById = editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
            var requiredGroupIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in selectedItems)
            {
                var currentGroupId = item.GroupId;
                while (!string.IsNullOrWhiteSpace(currentGroupId))
                {
                    if (!requiredGroupIds.Add(currentGroupId!))
                        break;

                    if (!groupsById.TryGetValue(currentGroupId!, out var currentGroup))
                        break;

                    currentGroupId = currentGroup.ParentGroupId;
                }
            }

            if (requiredGroupIds.Count == 0)
                return null;

            var orderedGroups = new List<ClipGroup>();
            var seenOrderedGroupIds = new HashSet<string>(StringComparer.Ordinal);
            void AppendGroupRecursive(string groupId)
            {
                if (string.IsNullOrWhiteSpace(groupId) || !requiredGroupIds.Contains(groupId) || !seenOrderedGroupIds.Add(groupId))
                    return;

                if (!groupsById.TryGetValue(groupId, out var group))
                    return;

                orderedGroups.Add(group);
                foreach (var childGroupId in group.ChildGroupIds)
                {
                    AppendGroupRecursive(childGroupId);
                }
            }

            var requiredRootGroupIdsInOrder = editor.Playlist.Groups
                .Where(g => requiredGroupIds.Contains(g.Id) && (string.IsNullOrWhiteSpace(g.ParentGroupId) || !requiredGroupIds.Contains(g.ParentGroupId!)))
                .Select(g => g.Id)
                .ToList();

            foreach (var rootGroupId in requiredRootGroupIdsInOrder)
            {
                AppendGroupRecursive(rootGroupId);
            }

            foreach (var group in editor.Playlist.Groups)
            {
                AppendGroupRecursive(group.Id);
            }

            if (orderedGroups.Count == 0)
                return null;

            var rootGroupIds = orderedGroups
                .Where(g => string.IsNullOrWhiteSpace(g.ParentGroupId) || !requiredGroupIds.Contains(g.ParentGroupId!))
                .Select(g => g.Id)
                .ToList();

            if (rootGroupIds.Count == 0)
                rootGroupIds.Add(orderedGroups[0].Id);

            var selectedItemsByGroupAndId = selectedItems
                .Where(i => !string.IsNullOrWhiteSpace(i.GroupId))
                .GroupBy(i => $"{i.GroupId}|{i.ItemId}", StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new Queue<PlaylistItem>(g), StringComparer.Ordinal);
            var selectedItemsById = selectedItems
                .GroupBy(i => i.ItemId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => new Queue<PlaylistItem>(g), StringComparer.Ordinal);

            var orderedItems = new List<PlaylistItem>();
            var seen = new HashSet<PlaylistItem>();
            foreach (var group in orderedGroups)
            {
                foreach (var itemId in group.ItemIds)
                {
                    PlaylistItem? item = null;
                    var groupKey = $"{group.Id}|{itemId}";
                    if (selectedItemsByGroupAndId.TryGetValue(groupKey, out var byGroupQueue) && byGroupQueue.Count > 0)
                        item = byGroupQueue.Dequeue();
                    else if (selectedItemsById.TryGetValue(itemId, out var byIdQueue) && byIdQueue.Count > 0)
                        item = byIdQueue.Dequeue();

                    if (item == null || !seen.Add(item))
                        continue;

                    var clone = JsonSerializer.Deserialize<PlaylistItem>(JsonSerializer.Serialize(item));
                    if (clone == null)
                        continue;

                    clone.GroupId = group.Id;
                    orderedItems.Add(clone);
                }
            }

            foreach (var item in selectedItems)
            {
                if (!seen.Add(item))
                    continue;

                var clone = JsonSerializer.Deserialize<PlaylistItem>(JsonSerializer.Serialize(item));
                if (clone == null)
                    continue;

                orderedItems.Add(clone);
            }

            return new OPOP.Editor.SharedPlaylistClipboard.GroupClipboardData
            {
                Items = orderedItems,
                Groups = orderedGroups,
                RootGroupIds = rootGroupIds
            };
        }

        private void BtnCut_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistView.SelectedItem is PlaylistTreeRow row)
            {
                if (row.IsGroup && row.Group != null)
                {
                    _editor!.RemoveGroup(row.Group.Id);
                    RefreshPlaylistView();
                    StatusText.Text = $"Removed group: {row.Group.Name}";
                }
                else if (row.Item != null)
                {
                    _editor!.CutItem(row.Item.ItemId);
                    RefreshPlaylistView();
                    StatusText.Text = "Item cut";
                }

                UpdateStatusBar();
            }
        }

        private void BtnDelete_Click(object sender, RoutedEventArgs e)
        {
            var selectedRows = PlaylistView.SelectedItems.OfType<PlaylistTreeRow>().ToList();
            var selectedGroups = selectedRows.Where(r => r.IsGroup && r.Group != null).Select(r => r.Group!).Distinct().ToList();
            var selectedItems = selectedRows.Where(r => !r.IsGroup && r.Item != null).Select(r => r.Item!).Distinct().ToList();

            // Use DeleteGroupAndContents (recursive delete of the group tree) instead of
            // RemoveGroup (which only ungroups/detaches and leaves items behind). This also
            // avoids RemoveGroup's full-playlist item scan per group, which made deleting many
            // selected groups/clips at once noticeably slow on larger playlists.
            foreach (var group in selectedGroups)
                _editor!.DeleteGroupAndContents(group.Id);

            foreach (var item in selectedItems)
                _editor!.RemoveItem(item.ItemId);

            RefreshPlaylistView();
            var deletedCount = selectedGroups.Count + selectedItems.Count;
            StatusText.Text = deletedCount > 0 ? $"Deleted {deletedCount} row(s)" : "Nothing selected";
            UpdateStatusBar();
        }

        private void SetDurationMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistView.SelectedItem is not PlaylistTreeRow row || row.Item == null)
            {
                StatusText.Text = "Select an item first";
                return;
            }

            var item = row.Item;

            if (!item.IsLive && string.IsNullOrWhiteSpace(item.OverlayImage))
            {
                StatusText.Text = "Duration edit here is for live inputs and cards";
                return;
            }

            var isCard = !string.IsNullOrWhiteSpace(item.OverlayImage);
            var defaultSeconds = isCard ? Math.Clamp(item.DurationSeconds ?? 5, 1, 15) : Math.Max(1, item.DurationSeconds ?? 10);
            var defaultDuration = TimeSpan.FromSeconds(defaultSeconds).ToString(@"hh\:mm\:ss");
            var input = Microsoft.VisualBasic.Interaction.InputBox(
                isCard ? "Enter duration (HH:mm:ss, 1-15 seconds):" : "Enter duration (HH:mm:ss):",
                "Set Duration",
                defaultDuration);

            if (!TryParseStrictHhMmSsDuration(input, out var duration) || duration <= TimeSpan.Zero)
            {
                StatusText.Text = "Invalid duration. Use HH:mm:ss (example: 00:00:10).";
                return;
            }

            var seconds = duration.TotalSeconds;
            if (isCard)
                seconds = Math.Clamp(seconds, 1, 15);

            item.DurationSeconds = seconds;
            RefreshPlaylistView();
            StatusText.Text = $"Duration set to {TimeSpan.FromSeconds(seconds):hh\\:mm\\:ss} for {item.Title}";
        }

        private static bool TryParseStrictHhMmSsDuration(string? input, out TimeSpan duration)
        {
            duration = TimeSpan.Zero;
            if (string.IsNullOrWhiteSpace(input))
                return false;

            var text = input.Trim();
            var parts = text.Split(':');
            if (parts.Length != 3)
                return false;

            if (parts[0].Length != 2 || parts[1].Length != 2 || parts[2].Length != 2)
                return false;

            if (!int.TryParse(parts[0], out var hours) ||
                !int.TryParse(parts[1], out var minutes) ||
                !int.TryParse(parts[2], out var seconds))
                return false;

            if (hours < 0 || minutes is < 0 or > 59 || seconds is < 0 or > 59)
                return false;

            duration = new TimeSpan(hours, minutes, seconds);
            return true;
        }

        // ===== Playback controls =====
        private async void BtnPlay_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistView.SelectedItem is PlaylistTreeRow row && row.Item != null)
            {
                await StartPlaylistItemAsync(row.Item, updateStatus: true).ConfigureAwait(true);
            }
        }

        private async void BtnPause_Click(object sender, RoutedEventArgs e)
        {
            _wasServerPlaying = false;
            _playbackCommandVersion++;
            try
            {
                var success = await SendCommandAsync(IpcCommandType.Pause, null).ConfigureAwait(true);
                if (success)
                    StatusText.Text = "Paused";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Pause error: {ex.Message}";
            }
        }

        private async void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            _wasServerPlaying = false;
            _playbackCommandVersion++;
            try
            {
                var success = await SendCommandAsync(IpcCommandType.Stop, null).ConfigureAwait(true);
                if (success)
                {
                    NowPlayingText.Text = "(none)";
                    StatusText.Text = "Stopped";
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Stop error: {ex.Message}";
            }
        }

        private async void BtnCue_Click(object sender, RoutedEventArgs e)
        {
            var currentIndex = PlaylistView.SelectedIndex;
            if (currentIndex < 0)
                return;

            for (var nextIndex = currentIndex + 1; nextIndex < _playlistTreeRows.Count; nextIndex++)
            {
                if (_playlistTreeRows[nextIndex].Item is not PlaylistItem item)
                    continue;

                PlaylistView.SelectedIndex = nextIndex;
                if (!EnsureFileAvailable(item))
                    return;

                try
                {
                    var payload = BuildPlaybackPayload(item);
                    var success = await SendCommandAsync(IpcCommandType.Cue, payload).ConfigureAwait(true);
                    if (success)
                    {
                        NextUpText.Text = item.Title;
                        StatusText.Text = $"Cued: {item.Title}";
                    }
                }
                catch (Exception ex)
                {
                    StatusText.Text = $"Cue error: {ex.Message}";
                }

                return;
            }
        }

        private async void BtnGoLive_Click(object sender, RoutedEventArgs e)
        {
            if (_liveInputNamesById.Count == 0)
            {
                StatusText.Text = "No live sources configured on server yet.";
                return;
            }

            var options = _liveInputNamesById
                .Select(kvp => new GoLiveWindow.LiveInputOption { Id = kvp.Key, Name = kvp.Value })
                .OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var dlg = new GoLiveWindow(options) { Owner = this };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.SelectedLiveInputId))
                return;

            var liveItem = new PlaylistItem
            {
                Id = dlg.SelectedLiveInputId!,
                Title = dlg.SelectedLiveInputName ?? "Live",
                IsLive = true,
                LiveSourceId = dlg.SelectedLiveInputId
            };

            _isStartingPlayback = true;
            var commandVersion = ++_playbackCommandVersion;
            _wasServerPlaying = false;
            try
            {
                var payload = BuildPlaybackPayload(liveItem);
                var success = await SendCommandAsync(IpcCommandType.Play, payload).ConfigureAwait(true);
                if (commandVersion != _playbackCommandVersion)
                    return;

                if (success)
                {
                    _playingItem = null;
                    NowPlayingText.Text = liveItem.Title;
                    _wasServerPlaying = true;
                    StatusText.Text = $"Live: {liveItem.Title}";
                }
                else
                {
                    StatusText.Text = "Go Live failed";
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Go Live error: {ex.Message}";
            }
            finally
            {
                _isStartingPlayback = false;
            }
        }

        private async void BtnRunSchedule_Click(object sender, RoutedEventArgs e)
        {
            if (_editor == null)
                return;

            var now = DateTime.Now;
            var candidate = _editor.Playlist.Items
                .Where(i => !i.Skip)
                .Select(i => new { Item = i, At = i.GetNextScheduledOccurrence(now) })
                .Where(x => x.At.HasValue)
                .OrderBy(x => x.At!.Value)
                .FirstOrDefault();

            if (candidate?.At == null)
            {
                StatusText.Text = "No scheduled item found.";
                return;
            }

            await PlayItemFromScheduleAsync(candidate.Item, candidate.At.Value, "Manual schedule run").ConfigureAwait(true);
        }

        private void BtnSchedule_Click(object sender, RoutedEventArgs e)
        {
            if (_editor == null)
                return;

            if (PlaylistView.SelectedItem is not PlaylistTreeRow { IsGroup: false, Item: not null } scheduleRow)
            {
                StatusText.Text = "Select an item to schedule.";
                return;
            }

            var item = scheduleRow.Item;

            try
            {
                var current = item.ScheduledStart?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty;
                var onceInput = Microsoft.VisualBasic.Interaction.InputBox(
                    "Schedule options:\n- Enter full date/time (yyyy-MM-dd HH:mm:ss) for one-time run\n- Leave blank to use recurring mode",
                    "Schedule Item",
                    current);

                if (!string.IsNullOrWhiteSpace(onceInput))
                {
                    if (DateTime.TryParse(onceInput, out var oneTime))
                    {
                        item.ScheduledStart = oneTime;
                        item.PlayTime = null;
                        item.DaysOfWeek = DayOfWeekFlags.None;
                        _lastScheduledKey = null;
                        PlaylistView.Items.Refresh();
                        StatusText.Text = $"Scheduled once: {item.Title} @ {oneTime:yyyy-MM-dd HH:mm:ss}";
                    }
                    else
                    {
                        StatusText.Text = "Invalid date/time format.";
                    }
                    return;
                }

                var dayInput = Microsoft.VisualBasic.Interaction.InputBox(
                    "Recurring days (Sun,Mon,Tue,Wed,Thu,Fri,Sat or All):",
                    "Schedule Item",
                    item.DaysOfWeek == DayOfWeekFlags.None ? "All" : item.DaysOfWeek.ToString());

                if (string.IsNullOrWhiteSpace(dayInput))
                {
                    StatusText.Text = "Schedule canceled.";
                    return;
                }

                if (!TryParseDayFlags(dayInput, out var dayFlags))
                {
                    StatusText.Text = "Invalid day list.";
                    return;
                }

                var defaultTime = item.PlayTime?.ToString(@"hh\:mm\:ss") ?? "08:00:00";
                var timeInput = Microsoft.VisualBasic.Interaction.InputBox(
                    "Recurring time (HH:mm:ss):",
                    "Schedule Item",
                    defaultTime);

                if (!TimeSpan.TryParse(timeInput, out var runTime))
                {
                    StatusText.Text = "Invalid time format.";
                    return;
                }

                item.ScheduledStart = null;
                item.DaysOfWeek = dayFlags;
                item.PlayTime = runTime;
                _lastScheduledKey = null;
                PlaylistView.Items.Refresh();
                StatusText.Text = $"Scheduled recurring: {item.Title} ({dayFlags}) @ {runTime:hh\\:mm\\:ss}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Schedule error: {ex.Message}";
            }
        }

        private void BtnRemoveSchedule_Click(object sender, RoutedEventArgs e)
        {
            if (_editor == null)
                return;

            if (PlaylistView.SelectedItem is not PlaylistTreeRow { IsGroup: false, Item: not null } removeRow)
            {
                StatusText.Text = "Select an item to remove schedule from.";
                return;
            }

            var item = removeRow.Item;
            item.ScheduledStart = null;
            item.PlayTime = null;
            item.DaysOfWeek = DayOfWeekFlags.None;
            _lastScheduledKey = null;
            RefreshPlaylistView();
            StatusText.Text = $"Schedule removed: {item.Title}";
        }

        private async void ChkAutoSchedule_Checked(object sender, RoutedEventArgs e)
        {
            _lastScheduledKey = null;
            StatusText.Text = "Auto Schedule enabled";
            _settingsService.SetSetting("AutoScheduleEnabled", true);
            await RunAutoScheduleAsync().ConfigureAwait(true);
        }

        private void ChkAutoSchedule_Unchecked(object sender, RoutedEventArgs e)
        {
            StatusText.Text = "Auto Schedule disabled";
            _settingsService.SetSetting("AutoScheduleEnabled", false);
        }

        private void ChkLaunchOnStartup_Checked(object sender, RoutedEventArgs e)
        {
            var enabled = ChkLaunchOnStartup.IsChecked == true;
            _settingsService.SetSetting("ClientLaunchOnWindowsStartup", enabled);
            ApplyAutoStartSetting();
        }

        private void BtnHoldBranding_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var settings = _settingsService.GetSettings();
                var outputChoice = MessageBox.Show(this,
                    "Show branding during scheduled gaps?\n\nYes = Branding\nNo = Black output",
                    "Hold Output", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (outputChoice == MessageBoxResult.Cancel)
                    return;
                if (outputChoice == MessageBoxResult.No)
                {
                    var previous = settings.HoldScreenShowBranding;
                    settings.HoldScreenShowBranding = false;
                    if (_settingsService.SaveSettings(settings))
                        StatusText.Text = "Hold output saved: black.";
                    else
                    {
                        settings.HoldScreenShowBranding = previous;
                        StatusText.Text = "Failed to save hold output settings.";
                    }
                    return;
                }

                var holdTextInput = Microsoft.VisualBasic.Interaction.InputBox(
                    "Hold screen text (leave blank for image-only branding):",
                    "Hold Branding",
                    settings.HoldScreenText ?? string.Empty);

                if (holdTextInput == null)
                {
                    StatusText.Text = "Hold branding canceled.";
                    return;
                }

                var normalizedText = holdTextInput.Trim();

                string? normalizedLogo = settings.HoldScreenLogoPath;

                var logoChoice = MessageBox.Show(
                    this,
                    "Choose a logo image for the hold screen?\n\nYes = Browse image\nNo = Use text-only hold screen",
                    "Hold Branding",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (logoChoice == MessageBoxResult.Cancel)
                {
                    StatusText.Text = "Hold branding canceled.";
                    return;
                }

                if (logoChoice == MessageBoxResult.No)
                {
                    normalizedLogo = null;
                }
                else
                {
                    var dlg = new OpenFileDialog
                    {
                        Title = "Select Hold Screen Logo",
                        Filter = "Image Files|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|All Files|*.*",
                        CheckFileExists = true,
                        Multiselect = false
                    };

                    if (!string.IsNullOrWhiteSpace(settings.HoldScreenLogoPath))
                    {
                        try
                        {
                            var existing = Environment.ExpandEnvironmentVariables(settings.HoldScreenLogoPath);
                            if (File.Exists(existing))
                            {
                                dlg.InitialDirectory = Path.GetDirectoryName(existing);
                                dlg.FileName = Path.GetFileName(existing);
                            }
                        }
                        catch
                        {
                            // ignore invalid stored path
                        }
                    }

                    if (dlg.ShowDialog() != true)
                    {
                        StatusText.Text = "Hold branding canceled.";
                        return;
                    }

                    normalizedLogo = dlg.FileName;
                }

                settings.HoldScreenText = normalizedText;
                settings.HoldScreenLogoPath = normalizedLogo;
                settings.HoldScreenShowBranding = true;

                if (_settingsService.SaveSettings(settings))
                {
                    StatusText.Text = string.IsNullOrWhiteSpace(normalizedLogo)
                        ? "Hold branding saved (text only)."
                        : "Hold branding saved (text + logo).";
                }
                else
                {
                    StatusText.Text = "Failed to save hold branding settings.";
                }
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Hold branding error: {ex.Message}";
            }
        }

        private void ScheduleTimer_Tick(object? sender, EventArgs e)
        {
            if (ChkAutoSchedule.IsChecked != true)
                return;

            _ = RunAutoScheduleAsync();
        }

        private async Task RunAutoScheduleAsync()
        {
            if (_isScheduleDispatchInProgress || _editor == null)
                return;

            _isScheduleDispatchInProgress = true;
            try
            {
                var now = DateTime.Now;

                await CheckForScheduleConflictAsync(now).ConfigureAwait(true);

                var candidate = FindScheduledItemDueNow(now);
                if (candidate.Item == null || candidate.At == null)
                    return;

                var key = BuildScheduleKey(candidate.Item, candidate.At.Value);
                if (string.Equals(_lastScheduledKey, key, StringComparison.Ordinal))
                    return;

                if (candidate.At.Value > now)
                    return;

                var started = await PlayItemFromScheduleAsync(candidate.Item, candidate.At.Value, "Auto schedule run").ConfigureAwait(true);
                if (started)
                {
                    _lastScheduledKey = key;
                    if (candidate.Item.ScheduledStart.HasValue)
                    {
                        candidate.Item.ScheduledStart = null;
                    }
                    PlaylistView.Items.Refresh();
                }
            }
            finally
            {
                _isScheduleDispatchInProgress = false;
            }
        }

        /// <summary>
        /// Look ahead for a hard-scheduled item (ScheduledStart) that would arrive before the
        /// currently playing item is projected to finish, and prompt the operator to resolve
        /// the conflict (cut now, skip ahead, or leave a gap).
        /// </summary>
        private async Task CheckForScheduleConflictAsync(DateTime now)
        {
            if (_isCheckingScheduleConflict || _editor == null || _playingItem == null || !_playingItem.ActualPlayedAt.HasValue)
                return;

            var currentDuration = _playingItem.DurationSeconds ?? 0;
            if (currentDuration <= 0)
                return;

            var projectedEnd = _playingItem.ActualPlayedAt.Value.AddSeconds(currentDuration);

            // Only look at items that have a genuine hard-scheduled time coming up soon (within 3 minutes)
            // but not so close that the normal due-window dispatch would already handle it.
            var upcoming = _editor.Playlist.Items
                .Where(i => !i.Skip && !ReferenceEquals(i, _playingItem) && i.ScheduledStart.HasValue)
                .Select(i => new { Item = i, At = i.ScheduledStart!.Value })
                .Where(x => x.At > now.AddSeconds(3) && x.At <= now.AddMinutes(3))
                .OrderBy(x => x.At)
                .FirstOrDefault();

            if (upcoming == null)
                return;

            if (upcoming.At >= projectedEnd)
                return; // No conflict: current item will finish before the scheduled item is due.

            var overlap = projectedEnd - upcoming.At;
            var conflictKey = $"{upcoming.Item.ItemId}|{upcoming.At:O}";
            if (_conflictPromptedKeys.Contains(conflictKey))
                return;

            _isCheckingScheduleConflict = true;
            try
            {
                _conflictPromptedKeys.Add(conflictKey);

                var dlg = new ScheduleConflictWindow(_playingItem.Title ?? "[No Title]", upcoming.Item.Title ?? "[No Title]", upcoming.At, overlap)
                {
                    Owner = this
                };

                var result = dlg.ShowDialog();
                if (result != true)
                    return;

                switch (dlg.Choice)
                {
                    case ScheduleConflictChoice.CutNow:
                        await StartPlaylistItemAsync(upcoming.Item, updateStatus: true).ConfigureAwait(true);
                        StatusText.Text = $"Cut to scheduled item: {upcoming.Item.Title}";
                        break;

                    case ScheduleConflictChoice.SkipAhead:
                        var items = _editor.Playlist.Items;
                        var currentIndex = items.IndexOf(_playingItem);
                        var targetIndex = items.IndexOf(upcoming.Item);
                        if (currentIndex >= 0 && targetIndex > currentIndex)
                        {
                            for (var i = currentIndex + 1; i < targetIndex; i++)
                            {
                                items[i].Skip = true;
                            }
                            PlaylistView.Items.Refresh();
                            StatusText.Text = $"Skipping ahead to: {upcoming.Item.Title}";
                        }
                        break;

                    case ScheduleConflictChoice.LeaveGap:
                    default:
                        StatusText.Text = $"Leaving a gap before: {upcoming.Item.Title}";
                        break;
                }
            }
            finally
            {
                _isCheckingScheduleConflict = false;
            }
        }

        private (PlaylistItem? Item, DateTime? At) FindScheduledItemDueNow(DateTime now)
        {
            if (_editor == null)
                return (null, null);

            var windowStart = now.AddSeconds(-2);
            var windowEnd = now;

            var due = _editor.Playlist.Items
                .Where(i => !i.Skip)
                .Select(i => new { Item = i, At = GetDueScheduleTime(i, now, windowStart, windowEnd) })
                .Where(x => x.At.HasValue)
                .OrderBy(x => x.At!.Value)
                .FirstOrDefault();

            // Group-level scheduling: a group can carry its own PlayTime/DaysOfWeek
            // independent of any individual item's schedule. When a group's schedule
            // is due, the group's first eligible item should be the one dispatched;
            // free-play/auto-advance then naturally carries on through the rest of
            // the group and into subsequent groups until the next scheduled time.
            var groupDue = _editor.Playlist.Groups
                .Where(g => g.Enabled && g.PlayTime.HasValue)
                .Select(g => new { Group = g, At = GetDueGroupScheduleTime(g, now, windowStart, windowEnd) })
                .Where(x => x.At.HasValue)
                .Select(x => new { Item = FindFirstEligibleGroupItem(x.Group), At = x.At })
                .Where(x => x.Item != null)
                .OrderBy(x => x.At!.Value)
                .FirstOrDefault();

            if (groupDue != null && (due == null || groupDue.At!.Value < due.At!.Value))
                return (groupDue.Item, groupDue.At);

            return due == null ? (null, null) : (due.Item, due.At);
        }

        private DateTime? GetDueGroupScheduleTime(ClipGroup group, DateTime now, DateTime windowStart, DateTime windowEnd)
        {
            if (!group.PlayTime.HasValue || !IsScheduledDay(group.DaysOfWeek, now.DayOfWeek))
                return null;

            var recurring = now.Date + group.PlayTime.Value;
            if (recurring >= windowStart && recurring <= windowEnd)
                return recurring;

            if (recurring < windowStart && recurring >= now.AddSeconds(-30))
                return recurring;

            return null;
        }

        /// <summary>
        /// Finds the first playable item belonging to the given group (including
        /// items in its nested child groups, in playback order), skipping any
        /// item flagged Skip or sitting inside a disabled child group.
        /// </summary>
        private PlaylistItem? FindFirstEligibleGroupItem(ClipGroup group)
        {
            if (_editor?.Playlist == null)
                return null;

            var flatOrder = BuildFlatPlaybackOrder();
            var groupsById = _editor.Playlist.Groups.ToDictionary(g => g.Id, g => g, StringComparer.Ordinal);

            // Collect this group's id plus every nested descendant group id so we can
            // recognize which flattened items belong under it.
            var descendantGroupIds = new HashSet<string>(StringComparer.Ordinal) { group.Id };
            var stack = new Stack<string>();
            stack.Push(group.Id);
            while (stack.Count > 0)
            {
                var id = stack.Pop();
                if (!groupsById.TryGetValue(id, out var g))
                    continue;

                foreach (var childId in g.ChildGroupIds)
                {
                    if (descendantGroupIds.Add(childId))
                        stack.Push(childId);
                }
            }

            bool IsInDisabledGroup(PlaylistItem candidate)
            {
                var groupId = candidate.GroupId;
                while (!string.IsNullOrWhiteSpace(groupId) && groupsById.TryGetValue(groupId!, out var g))
                {
                    if (!g.Enabled)
                        return true;
                    groupId = g.ParentGroupId;
                }
                return false;
            }

            foreach (var item in flatOrder)
            {
                if (item.Skip || string.IsNullOrWhiteSpace(item.GroupId) || !descendantGroupIds.Contains(item.GroupId!))
                    continue;

                if (IsInDisabledGroup(item))
                    continue;

                return item;
            }

            return null;
        }

        private DateTime? GetNextScheduleGateTime(PlaylistItem item, DateTime now, Dictionary<string, ClipGroup> groupsById)
        {
            DateTime? gate = item.GetNextScheduledOccurrence(now);

            var currentGroups = new HashSet<string>(StringComparer.Ordinal);
            var currentGroupId = _playingItem?.GroupId;
            while (!string.IsNullOrWhiteSpace(currentGroupId) && currentGroups.Add(currentGroupId) &&
                   groupsById.TryGetValue(currentGroupId, out var currentGroup))
                currentGroupId = currentGroup.ParentGroupId;

            var groupId = item.GroupId;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (!string.IsNullOrWhiteSpace(groupId) && visited.Add(groupId) && groupsById.TryGetValue(groupId, out var group))
            {
                if (!currentGroups.Contains(groupId))
                {
                    var groupNext = GetNextScheduledOccurrence(group, now);
                    if (groupNext.HasValue && (!gate.HasValue || groupNext.Value > gate.Value))
                        gate = groupNext;
                }
                groupId = group.ParentGroupId;
            }

            return gate;
        }

        private DateTime? GetNextScheduledOccurrence(ClipGroup group, DateTime now)
        {
            if (!group.PlayTime.HasValue)
                return null;

            for (var i = 0; i < 7; i++)
            {
                var day = now.Date.AddDays(i);
                if (!IsScheduledDay(group.DaysOfWeek, day.DayOfWeek))
                    continue;

                var candidate = day + group.PlayTime.Value;
                if (candidate >= now)
                    return candidate;
            }

            return null;
        }

        private DateTime? GetDueScheduleTime(PlaylistItem item, DateTime now, DateTime windowStart, DateTime windowEnd)
        {
            if (item.ScheduledStart.HasValue)
            {
                var oneTime = item.ScheduledStart.Value;
                if (oneTime >= windowStart && oneTime <= windowEnd)
                    return oneTime;

                if (oneTime < windowStart)
                    return oneTime;
            }

            if (item.PlayTime.HasValue && IsScheduledDay(item, now.DayOfWeek))
            {
                var recurring = now.Date + item.PlayTime.Value;
                if (recurring >= windowStart && recurring <= windowEnd)
                    return recurring;

                if (recurring < windowStart && recurring >= now.AddSeconds(-30))
                    return recurring;
            }

            return null;
        }

        private async Task<bool> PlayItemFromScheduleAsync(PlaylistItem item, DateTime scheduledAt, string mode)
        {
            var success = await StartPlaylistItemAsync(item, updateStatus: false).ConfigureAwait(true);
            if (success)
            {
                StatusText.Text = $"{mode}: {item.Title} @ {scheduledAt:HH:mm:ss}";
            }

            return success;
        }

        private async Task SendHoldForScheduledGapAsync(PlaylistItem scheduledItem, DateTime scheduledAt)
        {
            var settings = _settingsService.GetSettings();
            var holdText = settings.HoldScreenText;

            var payload = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["hold"] = true,
                ["showBranding"] = settings.HoldScreenShowBranding,
                ["holdText"] = holdText,
                ["holdLogoPath"] = string.IsNullOrWhiteSpace(settings.HoldScreenLogoPath) ? null : settings.HoldScreenLogoPath,
                ["scheduledAt"] = scheduledAt
            });

            var stopped = await SendCommandAsync(IpcCommandType.Stop, payload).ConfigureAwait(true);
            if (!stopped)
                return;

            _playingItem = null;
            _wasServerPlaying = false;
            var nextTitle = string.IsNullOrWhiteSpace(scheduledItem.Title)
                ? Path.GetFileName(scheduledItem.Id)
                : scheduledItem.Title;

            NowPlayingText.Text = "(hold)";
            NextUpText.Text = string.IsNullOrWhiteSpace(nextTitle)
                ? $"Scheduled @ {scheduledAt:HH:mm:ss}"
                : $"{nextTitle} @ {scheduledAt:HH:mm:ss}";
            StatusText.Text = $"Holding for scheduled start @ {scheduledAt:HH:mm:ss}";
        }

        private async Task<bool> StartPlaylistItemAsync(PlaylistItem item, bool updateStatus, bool silentMissingFile = false, double resumeOffsetSeconds = 0)
        {
            if (_isStartingPlayback || !EnsureFileAvailable(item, silentMissingFile))
                return false;

            _isStartingPlayback = true;
            var commandVersion = ++_playbackCommandVersion;
            _wasServerPlaying = false;
            try
            {
                var payload = resumeOffsetSeconds > 1
                    ? BuildPlaybackPayload(CloneItemWithResumeOffset(item, resumeOffsetSeconds))
                    : BuildPlaybackPayload(item);
                var success = await SendCommandAsync(IpcCommandType.Play, payload).ConfigureAwait(true);
                if (commandVersion != _playbackCommandVersion)
                    return false;
                if (success)
                {
                    _playingItem = item;
                    item.ActualPlayedAt = DateTime.Now;
                    var selectedRow = _playlistTreeRows.FirstOrDefault(r => ReferenceEquals(r.Item, item));
                    if (selectedRow != null)
                    {
                        PlaylistView.SelectedItem = selectedRow;
                        PlaylistView.ScrollIntoView(selectedRow);
                    }
                    NowPlayingText.Text = item.Title;
                    _wasServerPlaying = true;
                    if (updateStatus)
                    {
                        StatusText.Text = $"Playing: {item.Title}";
                    }

                    UpdateNextUpText(item);
                }

                return success;
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Play error: {ex.Message}";
                return false;
            }
            finally
            {
                _isStartingPlayback = false;
            }
        }

        /// <summary>
        /// Updates the "Next" up-next display to show the item that will play after
        /// the given currently-playing item, based on the operator-visible playback order.
        /// </summary>
        private void UpdateNextUpText(PlaylistItem currentItem)
        {
            var items = BuildFlatPlaybackOrder();
            var currentIndex = items.FindIndex(item =>
                string.Equals(item.Id, currentItem.Id, StringComparison.Ordinal) &&
                string.Equals(item.GroupId, currentItem.GroupId, StringComparison.Ordinal));

            if (currentIndex < 0)
                currentIndex = items.IndexOf(currentItem);

            NextUpText.Text = currentIndex >= 0 && currentIndex < items.Count - 1
                ? items[currentIndex + 1].Title
                : "(none)";
        }

        private async Task TryAutoAdvanceAsync()
        {
            if (_editor == null || _isAutoAdvancing)
                return;

            _isAutoAdvancing = true;
            try
            {
                // Auto-advance must follow the same order the operator sees/plays from
                // (group order + each group's own ItemIds order), not the raw, unordered
                // Playlist.Items collection. Using the raw list could jump into an
                // unrelated later group instead of the next item in playback order.
                // This must NOT be derived from `_playlistTreeRows`, since collapsed
                // groups omit their child rows from that collection entirely, which
                // would cause auto-advance to lose track of the playing item and stop
                // once a collapsed group finished.
                var items = BuildFlatPlaybackOrder();
                if (items.Count == 0)
                    return;

                var currentIndex = _playingItem == null ? -1 : items.IndexOf(_playingItem);

                // Fallback: if _playingItem identity doesn't match (e.g. playlist was reloaded),
                // try to find it by matching Id + GroupId (semantic equality).
                // This allows free-play to continue through unscheduled filler groups
                // even after playlist reload, file reprobing, or other state changes.
                if (currentIndex < 0 && _playingItem != null)
                {
                    currentIndex = items.FindIndex(item =>
                        string.Equals(item.Id, _playingItem.Id, StringComparison.Ordinal) &&
                        string.Equals(item.GroupId, _playingItem.GroupId, StringComparison.Ordinal));
                }

                if (currentIndex < 0)
                    return;

                // Groups can be individually disabled (e.g. from the Playlist Editor).
                // Auto-advance must respect that the same way manual scheduling does,
                // otherwise a disabled group's content could still air unexpectedly.
                var groupsById = _editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
                bool IsInDisabledGroup(PlaylistItem candidate)
                {
                    var groupId = candidate.GroupId;
                    while (!string.IsNullOrWhiteSpace(groupId) && groupsById.TryGetValue(groupId!, out var group))
                    {
                        if (!group.Enabled)
                            return true;
                        groupId = group.ParentGroupId;
                    }
                    return false;
                }

                var now = DateTime.Now;

                // Try each subsequent item in turn. A single failure (missing file,
                // transient IPC error, etc.) must not permanently halt free-play
                // auto-advance; skip the bad item and keep moving forward.
                for (var i = currentIndex + 1; i < items.Count; i++)
                {
                    var nextItem = items[i];
                    if (nextItem.Skip)
                        continue;

                    if (IsInDisabledGroup(nextItem))
                        continue;

                    var gateAt = GetNextScheduleGateTime(nextItem, now, groupsById);
                    if (gateAt.HasValue && gateAt.Value > now)
                    {
                        await SendHoldForScheduledGapAsync(nextItem, gateAt.Value).ConfigureAwait(true);
                        return;
                    }

                    bool started;
                    try
                    {
                        started = await StartPlaylistItemAsync(nextItem, updateStatus: false, silentMissingFile: true).ConfigureAwait(true);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"[AUTO-ADVANCE] Error starting \"{nextItem.Title}\": {ex.Message}");
                        started = false;
                    }

                    if (started)
                    {
                        NextUpText.Text = i < items.Count - 1 ? items[i + 1].Title : "(none)";
                        StatusText.Text = $"Auto-advanced: {nextItem.Title}";
                        return;
                    }

                    // Flag unattended, silently-skipped items (e.g. missing file) so the
                    // operator can find and fix them later instead of it going unnoticed.
                    nextItem.NeedsReview = true;
                    nextItem.ReviewNote = $"Skipped during auto-advance @ {DateTime.Now:yyyy-MM-dd HH:mm:ss} (file unavailable)";

                    StatusText.Text = $"Auto-advance: skipped unavailable item \"{nextItem.Title}\" (flagged for review)";
                    // Continue the loop to try the next item instead of stopping playback.
                }

                NextUpText.Text = "(none)";
                NowPlayingText.Text = "(none)";
                StatusText.Text = "Playlist finished";
            }
            finally
            {
                _isAutoAdvancing = false;
            }
        }


        private DateTime? GetPlayTimeScheduleForDay(PlaylistItem item, DateTime date)
        {
            if (!item.PlayTime.HasValue)
                return null;

            if (!IsScheduledDay(item, date.DayOfWeek))
                return null;

            return date + item.PlayTime.Value;
        }

        private bool IsScheduledDay(PlaylistItem item, DayOfWeek day)
            => IsScheduledDay(item.DaysOfWeek, day);

        private bool IsScheduledDay(DayOfWeekFlags daysOfWeek, DayOfWeek day)
        {
            if (daysOfWeek == DayOfWeekFlags.None || daysOfWeek == DayOfWeekFlags.All)
                return true;

            var dayFlag = day switch
            {
                DayOfWeek.Sunday => DayOfWeekFlags.Sunday,
                DayOfWeek.Monday => DayOfWeekFlags.Monday,
                DayOfWeek.Tuesday => DayOfWeekFlags.Tuesday,
                DayOfWeek.Wednesday => DayOfWeekFlags.Wednesday,
                DayOfWeek.Thursday => DayOfWeekFlags.Thursday,
                DayOfWeek.Friday => DayOfWeekFlags.Friday,
                _ => DayOfWeekFlags.Saturday
            };

            return (daysOfWeek & dayFlag) != 0;
        }

        private static bool TryParseDayFlags(string input, out DayOfWeekFlags flags)
        {
            flags = DayOfWeekFlags.None;
            if (string.IsNullOrWhiteSpace(input))
                return false;

            var normalized = input.Trim();
            if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
            {
                flags = DayOfWeekFlags.All;
                return true;
            }

            foreach (var token in normalized.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var day = token.Trim().ToLowerInvariant();
                flags |= day switch
                {
                    "sun" or "sunday" => DayOfWeekFlags.Sunday,
                    "mon" or "monday" => DayOfWeekFlags.Monday,
                    "tue" or "tues" or "tuesday" => DayOfWeekFlags.Tuesday,
                    "wed" or "wednesday" => DayOfWeekFlags.Wednesday,
                    "thu" or "thur" or "thurs" or "thursday" => DayOfWeekFlags.Thursday,
                    "fri" or "friday" => DayOfWeekFlags.Friday,
                    "sat" or "saturday" => DayOfWeekFlags.Saturday,
                    _ => DayOfWeekFlags.None
                };
            }

            return flags != DayOfWeekFlags.None;
        }

        private static string BuildScheduleKey(PlaylistItem item, DateTime scheduledAt)
            => $"{item.Id}|{scheduledAt:yyyy-MM-ddTHH:mm:ss}";

        /// <summary>
        /// Checks whether the media file backing a playlist item still exists on disk.
        /// If it is missing (e.g. the playlist was moved to a different machine), prompts
        /// the user with a Yes/No dialog asking whether they want to locate the file now.
        /// Returns true if playback should proceed (file exists, or user relocated it),
        /// false if playback should be cancelled.
        /// </summary>
        private void MenuMarkReviewed_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistView.SelectedItem is not PlaylistTreeRow row || row.IsGroup || row.Item == null)
                return;

            row.Item.NeedsReview = false;
            row.Item.ReviewNote = null;
            RefreshPlaylistView();
            StatusText.Text = $"Marked reviewed: {row.Item.Title}";
        }

        private void NowPlayingText_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_playingItem == null)
                return;

            var row = _playlistTreeRows.FirstOrDefault(r => ReferenceEquals(r.Item, _playingItem));
            if (row == null)
                return;

            PlaylistView.SelectedItem = row;
            PlaylistView.ScrollIntoView(row);
        }

        private bool EnsureFileAvailable(PlaylistItem item, bool silent = false)
        {
            if (item.IsLive) return true; // live sources are not file-backed
            if (string.IsNullOrWhiteSpace(item.Id)) return true;
            if (File.Exists(item.Id)) return true;

            Debug.WriteLine($"[ENSURE-FILE] File missing: {item.Id} for {item.Title}");

            // Try to auto-locate the file first
            var located = MissingMediaLocator.TryAutoLocateFile(item);
            if (located != null && File.Exists(located))
            {
                Debug.WriteLine($"[ENSURE-FILE] Auto-located: {located}");
                item.Id = located;
                RefreshPlaylistView();
                StatusText.Text = $"Auto-located: {item.Title} → {located}";
                return true;
            }

            Debug.WriteLine("[ENSURE-FILE] Auto-locate failed");

            if (silent)
            {
                // Unattended paths (e.g. auto-advance during free play) must never block
                // on a modal dialog waiting for operator input; just report unavailable
                // so the caller can move on to the next item instead of stalling playback.
                Debug.WriteLine("[ENSURE-FILE] Silent mode: skipping missing file without prompting.");
                StatusText.Text = $"Missing file, skipped: {item.Title}";
                return false;
            }

            Debug.WriteLine("[ENSURE-FILE] Auto-locate failed, showing dialog");

            var result = MessageBox.Show(this,
                $"The file for \"{item.Title}\" could not be found:\n{item.Id}\n\nWould you like to locate it now?",
                "Missing Media File",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes) return false;

            var dlg = new OpenFileDialog
            {
                Title = $"Locate file for \"{item.Title}\"",
                Filter = "Video Files|*.mp4;*.mov;*.mkv;*.ts;*.avi;*.wmv;*.mpg;*.mpeg|All Files|*.*"
            };

            if (dlg.ShowDialog() != true) return false;

            item.Id = dlg.FileName;
            PlaylistView.Items.Refresh();
            StatusText.Text = $"Relinked: {item.Title} -> {dlg.FileName}";
            return true;
        }

        /// <summary>
        /// Creates a shallow payload-only copy of an item with its InPointSeconds advanced by
        /// the given resume offset, so wall-clock reconciliation can resume mid-item without
        /// mutating the operator's actual trim settings in the loaded playlist.
        /// </summary>
        private static PlaylistItem CloneItemWithResumeOffset(PlaylistItem item, double resumeOffsetSeconds)
        {
            var existingIn = item.InPointSeconds ?? 0;
            var clone = new PlaylistItem
            {
                Id = item.Id,
                ItemId = item.ItemId,
                Title = item.Title,
                DurationSeconds = item.DurationSeconds,
                IsLive = item.IsLive,
                LiveSourceId = item.LiveSourceId,
                GroupId = item.GroupId,
                InPointSeconds = existingIn + resumeOffsetSeconds,
                OutPointSeconds = item.OutPointSeconds,
                VideoSourceWidth = item.VideoSourceWidth,
                VideoSourceHeight = item.VideoSourceHeight,
                CropX = item.CropX,
                CropY = item.CropY,
                CropWidth = item.CropWidth,
                CropHeight = item.CropHeight,
                OutputWidth = item.OutputWidth,
                OutputHeight = item.OutputHeight
            };
            return clone;
        }

        private string? GetNextTitleHint(PlaylistItem item)
        {
            var items = BuildFlatPlaybackOrder();
            if (items.Count == 0)
                return null;

            var currentIndex = items.FindIndex(candidate =>
                string.Equals(candidate.Id, item.Id, StringComparison.Ordinal) &&
                string.Equals(candidate.GroupId, item.GroupId, StringComparison.Ordinal));

            if (currentIndex < 0)
                currentIndex = items.IndexOf(item);

            if (currentIndex < 0 || currentIndex + 1 >= items.Count)
                return null;

            var nextItem = items[currentIndex + 1];
            return string.IsNullOrWhiteSpace(nextItem.Title)
                ? Path.GetFileName(nextItem.Id)
                : nextItem.Title;
        }

        private JsonElement BuildPlaybackPayload(PlaylistItem item)
        {
            ArgumentNullException.ThrowIfNull(item);

            var nextTitleHint = GetNextTitleHint(item);

            if (item.IsLive || string.IsNullOrWhiteSpace(item.Id) || !File.Exists(item.Id))
            {
                var directPayload = new Dictionary<string, object?>
                {
                    ["item"] = item,
                    ["nextTitle"] = nextTitleHint
                };
                return JsonSerializer.SerializeToElement(directPayload);
            }

            var fileInfo = new FileInfo(item.Id);
            const long maxInlineBytes = 64L * 1024L * 1024L;

            if (fileInfo.Length > maxInlineBytes)
            {
                // Fallback for large media: send path-only payload and let server open directly.
                // This avoids large in-memory base64 transfer stalls/crashes.
                StatusText.Text = $"Large file ({fileInfo.Length / (1024 * 1024)} MB). Using direct server path mode.";
                var directPayload = new Dictionary<string, object?>
                {
                    ["item"] = item,
                    ["nextTitle"] = nextTitleHint
                };
                return JsonSerializer.SerializeToElement(directPayload);
            }

            byte[] mediaBytes = File.ReadAllBytes(item.Id);
            var payload = new Dictionary<string, object?>
            {
                ["item"] = item,
                ["nextTitle"] = nextTitleHint,
                ["fileName"] = Path.GetFileName(item.Id),
                ["contentType"] = "application/octet-stream",
                ["dataBase64"] = Convert.ToBase64String(mediaBytes)
            };

            return JsonSerializer.SerializeToElement(payload);
        }

        // ===== Selection / interaction =====
        private void PlaylistView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (PlaylistView.SelectedItem is PlaylistTreeRow row)
            {
                if (row.IsGroup && row.Group != null)
                    StatusText.Text = $"Selected group: {row.Group.Name}";
                else if (row.Item != null)
                    StatusText.Text = $"Selected: {row.Item.Title}";
            }
        }

        private void PlaylistView_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (PlaylistView.SelectedItem is not PlaylistTreeRow row)
                return;

            if (row.IsGroup && row.Group != null)
            {
                row.Group.IsExpanded = !row.Group.IsExpanded;
                RefreshPlaylistView();
                return;
            }

            if (row.Item != null)
            {
                BtnPlay_Click(sender, e);
            }
        }

        private void PlaylistView_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete)
            {
                BtnDelete_Click(sender, e);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Enter && PlaylistView.SelectedItem is PlaylistTreeRow row && row.IsGroup && row.Group != null)
            {
                row.Group.IsExpanded = !row.Group.IsExpanded;
                RefreshPlaylistView();
                e.Handled = true;
            }
        }

        // ===== Drag and drop reordering =====
        private PlaylistTreeRow? _dragRow;
        private List<PlaylistTreeRow> _dragRows = new();
        private ScrollViewer? _playlistScrollViewer;

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null)
                return null;

            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed)
                    return typed;

                var descendent = FindVisualChild<T>(child);
                if (descendent != null)
                    return descendent;
            }

            return null;
        }

        private void PlaylistView_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragStartPoint = e.GetPosition(PlaylistView);
            _dragMouseDownAtUtc = DateTime.UtcNow;
            var item = ItemsControl.ContainerFromElement(PlaylistView, e.OriginalSource as DependencyObject) as ListViewItem;
            _dragRow = item?.Content as PlaylistTreeRow;

            if (_dragRow == null)
            {
                _dragRows.Clear();
                return;
            }

            if (PlaylistView.SelectedItems.Contains(_dragRow))
            {
                _dragRows = PlaylistView.SelectedItems.OfType<PlaylistTreeRow>().ToList();
                if (_dragRows.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
                {
                    e.Handled = true;
                }
            }
            else
            {
                _dragRows = new List<PlaylistTreeRow> { _dragRow };
            }
        }

        private void PlaylistView_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragRows.Count == 0)
                return;

            if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != ModifierKeys.None)
                return;

            if ((DateTime.UtcNow - _dragMouseDownAtUtc) < DragIntentDelay)
                return;

            var current = e.GetPosition(PlaylistView);
            if (Math.Abs(current.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(current.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            var dataObject = new DataObject();
            dataObject.SetData(typeof(List<PlaylistTreeRow>), _dragRows.ToList());

            // Also attach a serialized JSON payload so the drag can be dropped onto a
            // separate running instance of the app (e.g. the Playlist Editor), where the
            // in-process PlaylistTreeRow/ClipGroup object references above cannot marshal.
            if (_editor != null)
            {
                var draggedItems = _dragRows
                    .Where(r => !r.IsGroup && r.Item != null)
                    .Select(r => r.Item!)
                    .Where(i => _editor.Playlist.Items.Contains(i))
                    .Distinct()
                    .ToList();
                var draggedGroupSelected = _dragRows.Any(r => r.IsGroup && r.Group != null);
                var draggedGroupData = draggedGroupSelected
                    ? BuildGroupClipboardDataForItems(draggedItems.Count > 0 ? draggedItems : ResolveGroupOnlyDragItems())
                    : null;

                if (draggedItems.Count > 0 || draggedGroupData != null)
                {
                    var json = SharedPlaylistClipboard.PackDragPayload(draggedItems, draggedGroupData);
                    dataObject.SetData(SharedPlaylistClipboard.DragGroupFormat, json);
                }
            }

            DragDrop.DoDragDrop(PlaylistView, dataObject, DragDropEffects.Move);
        }

        /// <summary>
        /// When only whole groups (no loose items) are being dragged, gathers all items
        /// contained within those groups (and their descendants) so the cross-process drag
        /// payload includes the group's full contents, mirroring the Playlist Editor.
        /// </summary>
        private List<PlaylistItem> ResolveGroupOnlyDragItems()
        {
            if (_editor == null)
                return new List<PlaylistItem>();

            var draggedGroupIds = new HashSet<string>(
                _dragRows.Where(r => r.IsGroup && r.Group != null).Select(r => r.Group!.Id),
                StringComparer.Ordinal);

            if (draggedGroupIds.Count == 0)
                return new List<PlaylistItem>();

            var groupsById = _editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
            var allDescendantGroupIds = new HashSet<string>(draggedGroupIds, StringComparer.Ordinal);
            var queue = new Queue<string>(draggedGroupIds);
            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (!groupsById.TryGetValue(id, out var group))
                    continue;

                foreach (var childId in group.ChildGroupIds)
                {
                    if (allDescendantGroupIds.Add(childId))
                        queue.Enqueue(childId);
                }
            }

            return _editor.Playlist.Items
                .Where(i => !string.IsNullOrWhiteSpace(i.GroupId) && allDescendantGroupIds.Contains(i.GroupId!))
                .ToList();
        }

        private void PlaylistView_DragOver(object sender, DragEventArgs e)
        {
            if (!SharedPlaylistClipboard.SafeGetDataPresent(e.Data, typeof(List<PlaylistTreeRow>)) && !SharedPlaylistClipboard.SafeGetDataPresent(e.Data, typeof(PlaylistTreeRow)) &&
                !e.Data.GetDataPresent(SharedPlaylistClipboard.DragGroupFormat))
            {
                e.Effects = DragDropEffects.None;
                DropTargetText.Text = string.Empty;
                return;
            }

            _playlistScrollViewer ??= FindVisualChild<ScrollViewer>(PlaylistView);
            if (_playlistScrollViewer != null)
            {
                var pos = e.GetPosition(PlaylistView);
                const double edge = 24;
                if (pos.Y < edge)
                    _playlistScrollViewer.LineUp();
                else if (pos.Y > PlaylistView.ActualHeight - edge)
                    _playlistScrollViewer.LineDown();
            }

            // Cross-process drag (from another running instance): no in-process rows are
            // available, so derive counts from the serialized JSON payload instead.
            int rowCount;
            if (_dragRows.Count > 0)
            {
                rowCount = _dragRows.Count;
            }
            else
            {
                var crossProcessJson = e.Data.GetData(SharedPlaylistClipboard.DragGroupFormat) as string;
                var crossProcessData = SharedPlaylistClipboard.UnpackDragPayload(crossProcessJson);
                var movingGroupCount = crossProcessData?.RootGroupIds.Count ?? 0;
                var movingItemCount = crossProcessData != null && movingGroupCount == 0 ? crossProcessData.Items.Count : 0;
                rowCount = Math.Max(1, movingGroupCount + movingItemCount);
            }

            e.Effects = DragDropEffects.Move;
            var targetItem = ItemsControl.ContainerFromElement(PlaylistView, e.OriginalSource as DependencyObject) as ListViewItem;
            if (targetItem?.Content is PlaylistTreeRow targetRow)
            {
                if (targetRow.IsGroup && targetRow.Group != null && targetItem != null)
                {
                    var groupPosition = e.GetPosition(targetItem);
                    var zone = groupPosition.Y / Math.Max(targetItem.ActualHeight, 1);
                    var label = targetRow.Group.Name;
                    if (zone < 0.25)
                    {
                        DropTargetText.Text = rowCount > 1
                            ? $"Drop {rowCount} rows before group: {label}"
                            : $"Drop before group: {label}";
                    }
                    else if (zone > 0.75)
                    {
                        DropTargetText.Text = rowCount > 1
                            ? $"Drop {rowCount} rows after group: {label}"
                            : $"Drop after group: {label}";
                    }
                    else
                    {
                        DropTargetText.Text = rowCount > 1
                            ? $"Drop {rowCount} rows into group: {label}"
                            : $"Drop into group: {label}";
                    }
                }
                else
                {
                    var label = targetRow.Item?.Title;
                    DropTargetText.Text = rowCount > 1
                        ? $"Drop {rowCount} rows before: {label}"
                        : $"Drop before: {label}";
                }
            }
            else
            {
                DropTargetText.Text = rowCount > 1 ? $"Drop {rowCount} rows at end" : "Drop at end";
            }

            e.Handled = true;
        }

        private void PlaylistView_DragLeave(object sender, DragEventArgs e)
        {
            DropTargetText.Text = string.Empty;
        }

        private void PlaylistView_Drop(object sender, DragEventArgs e)
        {
            if (_editor == null)
                return;

            var draggedRows = SharedPlaylistClipboard.SafeGetData(e.Data, typeof(List<PlaylistTreeRow>)) as List<PlaylistTreeRow>;
            if (draggedRows == null || draggedRows.Count == 0)
            {
                var single = SharedPlaylistClipboard.SafeGetData(e.Data, typeof(PlaylistTreeRow)) as PlaylistTreeRow ?? _dragRow;
                draggedRows = single == null ? new List<PlaylistTreeRow>() : new List<PlaylistTreeRow> { single };
            }

            List<ClipGroup> movingGroups;
            List<PlaylistItem> movingItems;

            if (draggedRows.Count > 0)
            {
                movingGroups = draggedRows
                    .Where(r => r.IsGroup && r.Group != null && _editor.Playlist.Groups.Contains(r.Group))
                    .Select(r => r.Group!)
                    .Distinct()
                    .ToList();

                movingItems = draggedRows
                    .Where(r => !r.IsGroup && r.Item != null)
                    .Select(r => r.Item!)
                    .Where(i => _editor.Playlist.Items.Contains(i))
                    .Distinct()
                    .ToList();
            }
            else
            {
                // Cross-process drop: rehydrate the JSON payload built by the source instance's
                // drag-start handler, since the original PlaylistTreeRow/ClipGroup/PlaylistItem
                // object references cannot marshal between processes.
                var crossProcessJson = e.Data.GetData(SharedPlaylistClipboard.DragGroupFormat) as string;
                var crossProcessData = SharedPlaylistClipboard.UnpackDragPayload(crossProcessJson);
                if (crossProcessData == null || (crossProcessData.Items.Count == 0 && crossProcessData.Groups.Count == 0))
                {
                    DropTargetText.Text = string.Empty;
                    return;
                }

                // Fresh IDs avoid collisions with anything already present in this instance's playlist.
                SharedPlaylistClipboard.RemapIds(crossProcessData);

                var incomingRootGroupIds = new HashSet<string>(crossProcessData.RootGroupIds, StringComparer.Ordinal);
                foreach (var incomingGroup in crossProcessData.Groups)
                {
                    // A group's parent may not have made the trip (e.g. only a nested group was
                    // dragged); treat any group whose parent isn't also in this payload as a root.
                    if (!string.IsNullOrWhiteSpace(incomingGroup.ParentGroupId) &&
                        !crossProcessData.Groups.Any(g => g.Id == incomingGroup.ParentGroupId))
                    {
                        incomingGroup.ParentGroupId = null;
                        incomingRootGroupIds.Add(incomingGroup.Id);
                    }

                    _editor.Playlist.Groups.Add(incomingGroup);
                }

                foreach (var incomingItem in crossProcessData.Items)
                {
                    _editor.Playlist.Items.Add(incomingItem);
                }

                movingGroups = crossProcessData.Groups.Where(g => incomingRootGroupIds.Contains(g.Id)).ToList();
                movingItems = crossProcessData.Items.Where(i => string.IsNullOrWhiteSpace(i.GroupId)).ToList();
            }

            if (movingGroups.Count == 0 && movingItems.Count == 0)
                return;

            var targetContainer = ItemsControl.ContainerFromElement(PlaylistView, e.OriginalSource as DependencyObject) as ListViewItem;
            var targetRow = targetContainer?.Content as PlaylistTreeRow;
            var targetItem = targetRow?.Item;
            var targetGroup = targetRow?.Group;

            if (targetItem != null && movingItems.Contains(targetItem))
            {
                DropTargetText.Text = string.Empty;
                _dragRow = null;
                _dragRows.Clear();
                return;
            }

            if (targetGroup != null && movingGroups.Contains(targetGroup))
            {
                DropTargetText.Text = string.Empty;
                _dragRow = null;
                _dragRows.Clear();
                return;
            }

            bool IsDescendantOf(string candidateDescendantId, string ancestorId)
            {
                var groupsById = _editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
                var current = candidateDescendantId;
                while (!string.IsNullOrWhiteSpace(current))
                {
                    if (string.Equals(current, ancestorId, StringComparison.Ordinal))
                        return true;

                    if (!groupsById.TryGetValue(current, out var group) || string.IsNullOrWhiteSpace(group.ParentGroupId))
                        break;

                    current = group.ParentGroupId!;
                }

                return false;
            }

            string? targetParentGroupId;
            string? anchorGroupId = null;
            bool anchorInsertAfter = false;
            bool nestIntoTargetGroup = false;

            if (targetRow is { IsGroup: true, Group: not null })
            {
                double zone = 0.5;
                if (targetContainer != null)
                {
                    var groupDropPosition = e.GetPosition(targetContainer);
                    zone = groupDropPosition.Y / Math.Max(targetContainer.ActualHeight, 1);
                }

                if (movingGroups.Count == 0)
                {
                    nestIntoTargetGroup = true;
                    targetParentGroupId = targetRow.Group.Id;
                }
                else if (zone < 0.25)
                {
                    anchorGroupId = targetRow.Group.Id;
                    anchorInsertAfter = false;
                    targetParentGroupId = targetRow.Group.ParentGroupId;
                }
                else if (zone > 0.75)
                {
                    anchorGroupId = targetRow.Group.Id;
                    anchorInsertAfter = true;
                    targetParentGroupId = targetRow.Group.ParentGroupId;
                }
                else
                {
                    nestIntoTargetGroup = true;
                    targetParentGroupId = targetRow.Group.Id;
                }
            }
            else if (targetRow is { IsGroup: false, ParentGroupId: not null })
            {
                targetParentGroupId = targetRow.ParentGroupId;
            }
            else
            {
                targetParentGroupId = null;
            }

            static void ReorderWithAnchor<T>(List<T> list, List<T> moving, T? anchor, bool insertAfter, bool appendToEnd)
            {
                if (moving.Count == 0)
                    return;

                var orderedMoving = moving.OrderBy(x => list.IndexOf(x)).ToList();
                int anchorIndex;
                if (appendToEnd || anchor == null)
                {
                    anchorIndex = list.Count;
                }
                else
                {
                    anchorIndex = list.IndexOf(anchor);
                    if (anchorIndex < 0)
                        anchorIndex = list.Count;
                    if (insertAfter)
                        anchorIndex++;
                }

                var removedBeforeAnchor = orderedMoving.Count(x =>
                {
                    var idx = list.IndexOf(x);
                    return idx >= 0 && idx < anchorIndex;
                });

                foreach (var x in orderedMoving)
                {
                    list.Remove(x);
                }

                var insertIndex = Math.Max(0, anchorIndex - removedBeforeAnchor);
                for (int i = 0; i < orderedMoving.Count; i++)
                {
                    list.Insert(Math.Min(insertIndex + i, list.Count), orderedMoving[i]);
                }
            }

            var reparentedGroups = new List<ClipGroup>();
            foreach (var movingGroup in movingGroups)
            {
                if (!string.IsNullOrWhiteSpace(targetParentGroupId) && IsDescendantOf(targetParentGroupId!, movingGroup.Id))
                    continue;

                if (!string.IsNullOrWhiteSpace(movingGroup.ParentGroupId))
                {
                    var oldParent = _editor.Playlist.Groups.FirstOrDefault(g => g.Id == movingGroup.ParentGroupId);
                    oldParent?.ChildGroupIds.Remove(movingGroup.Id);
                }

                movingGroup.ParentGroupId = targetParentGroupId;
                reparentedGroups.Add(movingGroup);
            }

            if (reparentedGroups.Count > 0)
            {
                if (string.IsNullOrWhiteSpace(targetParentGroupId))
                {
                    var rootList = _editor.Playlist.Groups;
                    ClipGroup? rootAnchor = !string.IsNullOrWhiteSpace(anchorGroupId)
                        ? rootList.FirstOrDefault(g => g.Id == anchorGroupId)
                        : null;
                    ReorderWithAnchor(rootList, reparentedGroups, rootAnchor, anchorInsertAfter, appendToEnd: rootAnchor == null);
                }
                else
                {
                    var newParent = _editor.Playlist.Groups.FirstOrDefault(g => g.Id == targetParentGroupId);
                    if (newParent != null)
                    {
                        foreach (var g in reparentedGroups)
                        {
                            if (!newParent.ChildGroupIds.Contains(g.Id))
                                newParent.ChildGroupIds.Add(g.Id);
                        }

                        var movingIds = reparentedGroups.Select(g => g.Id).ToList();
                        string? childAnchorId = !nestIntoTargetGroup && !string.IsNullOrWhiteSpace(anchorGroupId)
                            ? anchorGroupId
                            : null;
                        ReorderWithAnchor(newParent.ChildGroupIds, movingIds, childAnchorId, anchorInsertAfter, appendToEnd: childAnchorId == null);
                    }
                }
            }

            foreach (var movingItem in movingItems)
            {
                movingItem.GroupId = targetParentGroupId;
            }

            if (movingItems.Count > 0)
            {
                var items = _editor.Playlist.Items;
                var targetIndex = targetItem != null ? items.IndexOf(targetItem) : items.Count;
                if (targetItem == null && targetParentGroupId != null)
                {
                    var firstInGroup = items.IndexOf(items.FirstOrDefault(i => i.GroupId == targetParentGroupId && !movingItems.Contains(i))!);
                    if (firstInGroup >= 0)
                        targetIndex = firstInGroup;
                }
                if (targetContainer != null && targetItem != null)
                {
                    var position = e.GetPosition(targetContainer);
                    if (position.Y > targetContainer.ActualHeight / 2)
                        targetIndex++;
                }

                var movingIndexes = movingItems.Select(i => items.IndexOf(i)).Where(i => i >= 0).OrderBy(i => i).ToList();
                if (movingIndexes.Count > 0)
                {
                    var removedBeforeTarget = movingIndexes.Count(i => i < targetIndex);
                    var insertIndex = Math.Max(0, targetIndex - removedBeforeTarget);
                    var orderedMoving = movingItems.OrderBy(i => items.IndexOf(i)).ToList();

                    foreach (var movingItem in orderedMoving)
                    {
                        items.Remove(movingItem);
                    }

                    for (int i = 0; i < orderedMoving.Count; i++)
                    {
                        items.Insert(insertIndex + i, orderedMoving[i]);
                    }
                }
            }

            foreach (var group in _editor.Playlist.Groups)
            {
                group.ItemIds.Clear();
            }

            foreach (var playlistItem in _editor.Playlist.Items.Where(i => !string.IsNullOrWhiteSpace(i.GroupId)))
            {
                if (_editor.Playlist.Groups.FirstOrDefault(g => g.Id == playlistItem.GroupId) is ClipGroup parentGroup && !parentGroup.ItemIds.Contains(playlistItem.ItemId))
                {
                    parentGroup.ItemIds.Add(playlistItem.ItemId);
                }
            }

            RefreshPlaylistView();
            PlaylistView.SelectedItems.Clear();
            var refreshedRows = _playlistTreeRows
                .Where(r => (r.Group != null && movingGroups.Contains(r.Group)) || (r.Item != null && movingItems.Contains(r.Item)))
                .ToList();

            foreach (var refreshedRow in refreshedRows)
            {
                PlaylistView.SelectedItems.Add(refreshedRow);
            }

            if (refreshedRows.Count > 0)
                PlaylistView.ScrollIntoView(refreshedRows[0]);

            var movedRowCount = movingGroups.Count + movingItems.Count;
            StatusText.Text = movedRowCount == 1 ? "Moved 1 row" : $"Moved {movedRowCount} rows";

            DropTargetText.Text = string.Empty;
            _dragRow = null;
            _dragRows.Clear();
        }

        private void PlaybackSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isUpdatingSliderFromServer)
                return;

            var position = TimeSpan.FromSeconds(e.NewValue);
            PositionText.Text = position.ToString(@"hh\:mm\:ss");
        }

        private void PlaybackSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Marks the start of a manual scrub so the server-polling loop
            // (PollServerPlaybackStatusAsync) does not fight the user by
            // overwriting PlaybackSlider.Value mid-drag.
            _isUserScrubbingSlider = true;
        }

        private async void PlaybackSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isUserScrubbingSlider)
                return;

            _isUserScrubbingSlider = false;

            if (_playingItem == null)
                return;

            var targetSeconds = PlaybackSlider.Value;
            var payload = JsonSerializer.SerializeToElement(new { positionSeconds = targetSeconds });
            var success = await SendCommandAsync(IpcCommandType.Seek, payload).ConfigureAwait(true);
            if (success)
            {
                PositionText.Text = TimeSpan.FromSeconds(targetSeconds).ToString(@"hh\:mm\:ss");
                StatusText.Text = $"Seeked to {PositionText.Text}";
            }
        }

        // ===== Video management =====
        private async void BtnAddVideo_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog 
            { 
                Filter = "Video Files|*.mp4;*.mov;*.mkv;*.ts;*.avi;*.wmv;*.mpg;*.mpeg|All Files|*.*",
                Title = "Add Video File(s)",
                Multiselect = true
            };

            if (dlg.ShowDialog() == true)
            {
                var targetGroupId = GetTargetGroupIdForSelection(out var afterItemIdInGroup);

                foreach (var sourcePath in dlg.FileNames)
                {
                    var item = new PlaylistItem
                    {
                        Id = sourcePath,
                        Title = Path.GetFileNameWithoutExtension(sourcePath),
                        DurationSeconds = null,
                        IsLive = false
                    };

                    _editor?.AddItem(item);
                    AddItemToGroupIfNeeded(item, targetGroupId, afterItemIdInGroup);
                    afterItemIdInGroup = item.ItemId;

                    if (OPOP.Core.Services.FFmpegVideoEditor.IsKnownIncompatibleExtension(sourcePath))
                    {
                        StatusText.Text = $"Converting {item.Title} for playback compatibility...";
                        try
                        {
                            var playablePath = await OPOP.Core.Services.FFmpegVideoEditor.EnsurePlayableCopyAsync(sourcePath).ConfigureAwait(true);
                            item.Id = playablePath;
                        }
                        catch
                        {
                            // Fall back to the original file; playback may fail but nothing else is broken.
                        }
                    }

                    await ProbeDurationAsync(item).ConfigureAwait(true);
                }

                RefreshPlaylistView();
                UpdateStatusBar();
                StatusText.Text = dlg.FileNames.Length == 1
                    ? "Added 1 video"
                    : $"Added {dlg.FileNames.Length} videos";
            }
        }

        private PlaylistItem? _durationProbePendingItem;
        private TaskCompletionSource<bool>? _durationProbeTcs;

        private async Task ProbeDurationAsync(PlaylistItem item)
        {
            if (string.IsNullOrWhiteSpace(item.Id) || !File.Exists(item.Id))
                return;

            try
            {
                _durationProbePendingItem = item;
                _durationProbeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                _durationProbePlayer.Open(new Uri(item.Id, UriKind.Absolute));
                var completed = await Task.WhenAny(_durationProbeTcs.Task, Task.Delay(5000)).ConfigureAwait(true);
                if (completed != _durationProbeTcs.Task)
                {
                    _durationProbePlayer.Close();
                    return;
                }

                RefreshPlaylistView();
            }
            catch
            {
                // Ignore probe failures; duration stays unknown.
            }
            finally
            {
                _durationProbePendingItem = null;
                _durationProbeTcs = null;
            }
        }

        private void DurationProbePlayer_MediaOpened(object? sender, EventArgs e)
        {
            if (_durationProbePendingItem != null && _durationProbePlayer.NaturalDuration.HasTimeSpan)
            {
                _durationProbePendingItem.DurationSeconds = _durationProbePlayer.NaturalDuration.TimeSpan.TotalSeconds;
            }

            _durationProbePlayer.Close();
            _durationProbeTcs?.TrySetResult(true);
        }

        private void DurationProbePlayer_MediaFailed(object? sender, ExceptionEventArgs e)
        {
            _durationProbePlayer.Close();
            _durationProbeTcs?.TrySetResult(false);
        }

        private void BtnEditVideo_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistView.SelectedItem is PlaylistTreeRow row && row.Item != null)
            {
                var item = row.Item;
                string? newTitle = Microsoft.VisualBasic.Interaction.InputBox("Enter new title:", "Edit Video", item.Title ?? string.Empty);
                if (!string.IsNullOrEmpty(newTitle))
                {
                    item.Title = newTitle;
                    RefreshPlaylistView();
                    StatusText.Text = $"Updated: {item.Title}";
                }
            }
            else
            {
                StatusText.Text = "Select a video to edit";
            }
        }

        private void BtnRemoveVideo_Click(object sender, RoutedEventArgs e)
        {
            var selectedRows = PlaylistView.SelectedItems.OfType<PlaylistTreeRow>().ToList();
            if (selectedRows.Count == 0 && PlaylistView.SelectedItem is PlaylistTreeRow singleRow)
            {
                selectedRows.Add(singleRow);
            }

            if (selectedRows.Count == 0)
            {
                StatusText.Text = "Select a row to remove";
                return;
            }

            // Use the same removal semantics as Delete so grouped items can be removed
            // in place without forcing a full ungroup first.
            BtnDelete_Click(sender, e);
        }

        /// <summary>
        /// Calculate the total duration of all non-skipped items in a group.
        /// </summary>
        private double CalculateGroupTotalDuration(ClipGroup group)
        {
            double total = 0;

            // Get all items belonging to this group
            var groupItems = _editor?.Playlist.Items
                .Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal))
                .ToList() ?? new List<PlaylistItem>();

            foreach (var item in groupItems)
            {
                if (!item.Skip)
                {
                    total += item.DurationSeconds ?? 0;
                }
            }

            return total;
        }

        private void UpdateStatusBar()
        {
            var itemCount = _editor?.Playlist.Items.Count ?? 0;
            var groupCount = _editor?.Playlist.Groups.Count ?? 0;
            StatusItemCount.Text = $"{itemCount} items | {groupCount} groups";
        }

        // ===== Server connection =====
        private NamedPipeIpcClient? _ipcClient;

        private void SetConnectionUi(bool isConnected, string pipeName)
        {
            ConnectionStatusText.Text = isConnected ? "Connected" : "Disconnected";
            ConnectionStatusText.Foreground = isConnected ? System.Windows.Media.Brushes.Green : System.Windows.Media.Brushes.Red;
            StatusText.Text = isConnected
                ? $"Connected to server pipe '{pipeName}'"
                : "Disconnected from server";
            BtnConnect.Content = isConnected ? "Disconnect" : "Connect";
        }

        private async void BtnConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_ipcClient?.IsConnected ?? false)
            {
                _serverStatusTimer.Stop();
                _ipcClient.Disconnect();
                _ipcClient.Dispose();
                _ipcClient = null;
                SetConnectionUi(false, ServerPipeBox.Text.Trim());
                return;
            }

            string pipeName = ServerPipeBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(pipeName))
            {
                MessageBox.Show(this, "Enter a pipe name (example: PlayoutPipe).", "Connection Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            await ConnectToPipeAsync(pipeName).ConfigureAwait(true);
        }

        private async Task ConnectToPipeAsync(string pipeName)
        {
            try
            {
                BtnConnect.IsEnabled = false;
                StatusText.Text = $"Connecting to '{pipeName}'...";

                if (_ipcClient != null)
                {
                    _ipcClient.Dispose();
                }

                _ipcClient = new NamedPipeIpcClient(pipeName);
                _ipcClient.ConnectionStatusChanged += (isConnected) =>
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!isConnected)
                        {
                            SetConnectionUi(false, pipeName);
                        }
                    }));
                };

                await _ipcClient.ConnectAsync(timeoutMs: 8000).ConfigureAwait(true);

                IpcResponse? pingResponse = null;
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    pingResponse = await _ipcClient.SendAsync(new IpcCommand(IpcCommandType.Ping), timeoutMs: 9000).ConfigureAwait(true);
                    if (pingResponse?.Success == true)
                        break;

                    if (attempt < 3)
                        await Task.Delay(350).ConfigureAwait(true);
                }

                if (pingResponse == null || !pingResponse.Success)
                {
                    _serverStatusTimer.Stop();
                    _ipcClient.Disconnect();
                    SetConnectionUi(false, pipeName);
                    if (!_suppressConnectErrorDialogs)
                    {
                        var reason = pingResponse?.Message ?? "no response (timeout while waiting for server handshake)";
                        MessageBox.Show(this,
                            $"Connected to pipe '{pipeName}', but handshake failed ({reason}). Ensure server/client builds match and restart both apps.",
                            "Handshake Failed",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    }
                    return;
                }

                SetConnectionUi(true, pipeName);
                _serverStatusTimer.Start();
            }
            catch (Exception ex)
            {
                _serverStatusTimer.Stop();
                SetConnectionUi(false, ServerPipeBox.Text.Trim());
                if (!_suppressConnectErrorDialogs)
                {
                    MessageBox.Show(this, $"Error connecting to server: {ex.Message}", "Connection Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
            finally
            {
                BtnConnect.IsEnabled = true;
            }
        }

        private async Task PollServerPlaybackStatusAsync()
        {
            if (_ipcClient == null || !_ipcClient.IsConnected || _isPollingPlayback || _isStartingPlayback)
                return;

            _isPollingPlayback = true;
            var commandVersion = _playbackCommandVersion;
            try
            {
                var response = await _ipcClient.SendAsync(new IpcCommand(IpcCommandType.PlaybackStatus), timeoutMs: 1500).ConfigureAwait(true);
                if (commandVersion != _playbackCommandVersion)
                    return;
                if (response == null || !response.Success || !response.Payload.HasValue || response.Payload.Value.ValueKind != JsonValueKind.Object)
                    return;

                var payload = response.Payload.Value;

                string title = payload.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String
                    ? (titleEl.GetString() ?? "(none)")
                    : "(none)";

                bool isPlaying = payload.TryGetProperty("isPlaying", out var playingEl) &&
                                 (playingEl.ValueKind == JsonValueKind.True || playingEl.ValueKind == JsonValueKind.False) &&
                                 playingEl.GetBoolean();

                double durationSeconds = payload.TryGetProperty("durationSeconds", out var durEl) && durEl.ValueKind == JsonValueKind.Number
                    ? Math.Max(0, durEl.GetDouble())
                    : 0;

                double positionSeconds = payload.TryGetProperty("positionSeconds", out var posEl) && posEl.ValueKind == JsonValueKind.Number
                    ? Math.Max(0, posEl.GetDouble())
                    : 0;

                if (isPlaying)
                {
                    NowPlayingText.Text = title;
                }
                else if (NowPlayingText.Text == string.Empty)
                {
                    NowPlayingText.Text = "(none)";
                }

                var completed = payload.TryGetProperty("playbackCompleted", out var completedEl) &&
                                completedEl.ValueKind == JsonValueKind.True;
                var failed = payload.TryGetProperty("playbackFailed", out var failedEl) &&
                             failedEl.ValueKind == JsonValueKind.True;
                string? failureMessage = payload.TryGetProperty("playbackErrorMessage", out var errMsgEl) && errMsgEl.ValueKind == JsonValueKind.String
                    ? errMsgEl.GetString()
                    : null;

                if (_wasServerPlaying && !isPlaying && (completed || failed))
                {
                    _wasServerPlaying = false;
                    _lastPolledPositionSeconds = -1;
                    _lastPositionChangeUtc = DateTime.MinValue;

                    if (failed && _playingItem != null)
                    {
                        _playingItem.NeedsReview = true;
                        _playingItem.ReviewNote = $"Playback error @ {DateTime.Now:yyyy-MM-dd HH:mm:ss}: {failureMessage ?? "Unknown playback failure"}";
                        StatusText.Text = $"Playback problem with \"{_playingItem.Title}\" - skipped and flagged for review.";
                        RefreshPlaylistView();
                    }

                    await TryAutoAdvanceAsync().ConfigureAwait(true);
                    return;
                }

                // Timed live item auto-advance: when a live source has a configured
                // duration/time limit, treat expiry as completion and move to the next
                // playlist item even if the server still reports live is playing.
                if (isPlaying && _playingItem?.IsLive == true && _playingItem.ActualPlayedAt.HasValue)
                {
                    var liveDuration = _playingItem.DurationSeconds ?? 0;
                    if (liveDuration > 0)
                    {
                        var liveEndsAt = _playingItem.ActualPlayedAt.Value.AddSeconds(liveDuration);
                        if (DateTime.Now >= liveEndsAt)
                        {
                            _lastPolledPositionSeconds = -1;
                            _lastPositionChangeUtc = DateTime.MinValue;
                            _wasServerPlaying = false;
                            StatusText.Text = $"Live time limit reached; advancing from \"{_playingItem.Title}\".";
                            await TryAutoAdvanceAsync().ConfigureAwait(true);
                            return;
                        }
                    }
                }

                // Watchdog for a hung Server-side playback loop: the Server can report
                // isPlaying=true indefinitely if its playback loop stalls without ever
                // reaching cleanup (e.g. position frozen exactly at/near duration with
                // no MediaEnded/MediaFailed event firing). In that case the normal
                // "just completed" transition above never happens, so the Client would
                // otherwise wait forever with a dead picture/audio on air. Detect a
                // frozen reported position while still "playing" and force our own
                // auto-advance instead of waiting on the Server to notice.
                // NOTE: Live sources do not have advancing playback position, so skip
                // this watchdog for live items to avoid false-positive stall detection.
                if (isPlaying && _playingItem != null && !_playingItem.IsLive)
                {
                    if (Math.Abs(positionSeconds - _lastPolledPositionSeconds) > 0.05)
                    {
                        _lastPolledPositionSeconds = positionSeconds;
                        _lastPositionChangeUtc = DateTime.UtcNow;
                    }
                    else if (_lastPositionChangeUtc != DateTime.MinValue &&
                             DateTime.UtcNow - _lastPositionChangeUtc > ClientStallTimeout)
                    {
                        _lastPolledPositionSeconds = -1;
                        _lastPositionChangeUtc = DateTime.MinValue;
                        _wasServerPlaying = false;
                        StatusText.Text = "Playback stalled on server; advancing to next item.";
                        Debug.WriteLine($"[STALL-WATCHDOG] Server position frozen at {positionSeconds:F2}s while isPlaying=true; forcing auto-advance.");
                        await TryAutoAdvanceAsync().ConfigureAwait(true);
                        return;
                    }
                }
                else
                {
                    _lastPolledPositionSeconds = -1;
                    _lastPositionChangeUtc = DateTime.MinValue;
                }

                _wasServerPlaying = isPlaying;
                DurationText.Text = TimeSpan.FromSeconds(durationSeconds).ToString(@"hh\:mm\:ss");
                PositionText.Text = TimeSpan.FromSeconds(positionSeconds).ToString(@"hh\:mm\:ss");

                if (payload.TryGetProperty("liveInputs", out var liveInputsEl) && liveInputsEl.ValueKind == JsonValueKind.Array)
                {
                    bool changed = false;
                    foreach (var liveEl in liveInputsEl.EnumerateArray())
                    {
                        if (liveEl.ValueKind != JsonValueKind.Object)
                            continue;

                        if (!liveEl.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                            continue;

                        if (!liveEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
                            continue;

                        var id = idEl.GetString();
                        var name = nameEl.GetString();
                        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
                            continue;

                        if (!_liveInputNamesById.TryGetValue(id!, out var existing) || !string.Equals(existing, name, StringComparison.Ordinal))
                        {
                            _liveInputNamesById[id!] = name!;
                            changed = true;
                        }
                    }

                    if (changed && _editor != null)
                    {
                        foreach (var item in _editor.Playlist.Items.Where(i => i.IsLive && !string.IsNullOrWhiteSpace(i.Id)))
                        {
                            if (_liveInputNamesById.TryGetValue(item.Id, out var liveName) && !string.Equals(item.Title, liveName, StringComparison.Ordinal))
                            {
                                item.Title = liveName;
                            }
                        }

                        PlaylistView.Items.Refresh();
                    }
                }

                _isUpdatingSliderFromServer = true;
                if (!_isUserScrubbingSlider)
                {
                    PlaybackSlider.Maximum = durationSeconds <= 0 ? 1 : durationSeconds;
                    PlaybackSlider.Value = Math.Min(PlaybackSlider.Maximum, positionSeconds);
                }
                _isUpdatingSliderFromServer = false;
            }
            catch
            {
                // Keep polling resilient; connection state is handled elsewhere.
                _isUpdatingSliderFromServer = false;
            }
            finally
            {
                _isPollingPlayback = false;
            }
        }

        private void SaveCrashSafeSnapshot()
        {
            try
            {
                if (_editor == null)
                    return;

                // Guard against clobbering an existing non-empty snapshot with an
                // effectively empty/untitled playlist (e.g. if restore hasn't finished,
                // failed silently, or the editor was momentarily reset). Without this,
                // the autosave timer could permanently destroy a valid prior session
                // snapshot by overwriting it with a blank playlist.
                var hasContent = _editor.Playlist?.Items?.Count > 0 || _editor.Playlist?.Groups?.Count > 0;
                if (!hasContent && File.Exists(AutoSavePlaylistPath))
                {
                    Debug.WriteLine("[CRASH-SAFE-AUTOSAVE] Skipped: playlist is empty but an existing snapshot is present.");
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(AutoSavePlaylistPath)!);
                _editor.SaveAsync(AutoSavePlaylistPath).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CRASH-SAFE-AUTOSAVE] Failed: {ex.Message}");
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            try { _scheduleTimer.Stop(); } catch { }
            try { _serverStatusTimer.Stop(); } catch { }
            try { _clockTimer.Stop(); } catch { }
            try { _crashSafeAutosaveTimer.Stop(); } catch { }
            try
            {
                // Always snapshot the current playlist on close, even if the operator never
                // did an explicit File > Save, so the next launch can restore it instead of
                // opening blank. If the user did explicitly save to a file, that file is kept
                // up to date too so RestoreLastSessionAsync's primary path reflects it.
                if (_editor != null)
                {
                    var targetPath = !string.IsNullOrWhiteSpace(_currentFilePath) ? _currentFilePath : AutoSavePlaylistPath;
                    Directory.CreateDirectory(Path.GetDirectoryName(AutoSavePlaylistPath)!);
                    _editor.SaveAsync(targetPath).GetAwaiter().GetResult();
                    SaveCrashSafeSnapshot();
                }
            }
            catch { }
            try
            {
                if (_ipcClient != null)
                {
                    _ipcClient.Disconnect();
                    _ipcClient.Dispose();
                    _ipcClient = null;
                }
            }
            catch { }

            base.OnClosed(e);
        }

        private static string GetDisplayVersion()
        {
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            return version == null ? string.Empty : $"v{version.Major}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";
        }

        private async Task<bool> SendCommandAsync(IpcCommandType commandType, JsonElement? payload)
        {
            try
            {
                if (_ipcClient == null || !_ipcClient.IsConnected)
                {
                    StatusText.Text = "Not connected to server. Click 'Connect' first.";
                    return false;
                }

                var response = await _ipcClient.SendAsync(new IpcCommand(commandType, payload), timeoutMs: 5000).ConfigureAwait(true);
                if (response == null || !response.Success)
                {
                    if (_ipcClient != null && !_ipcClient.IsConnected)
                    {
                        SetConnectionUi(false, ServerPipeBox.Text.Trim());
                    }

                    StatusText.Text = $"IPC command failed: {response?.Message ?? "no response"}";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                StatusText.Text = $"IPC Error: {ex.Message}";
                ConnectionStatusText.Text = "Disconnected";
                ConnectionStatusText.Foreground = System.Windows.Media.Brushes.Red;
                return false;
            }
        }

        // ===== Update checking =====
        private async void BtnCheckUpdates_Click(object sender, RoutedEventArgs e)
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
}
