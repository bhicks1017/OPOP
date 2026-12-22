using Microsoft.Win32;
using OPOP.Core.Interfaces;
using OPOP.Core.Services;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace OPOP.Editor
{
    public partial class VideoEditorWindow : Window
    {
        private readonly IVideoEditor _editor = new FFmpegVideoEditor();
        private readonly OPOP.Core.Models.PlaylistItem? _item;
        private readonly OPOP.Editor.PlaylistEditor? _editorHost;
        private DispatcherTimer? _positionTimer;
        private AudioLevelAnalyzer? _audioAnalyzer;
        private bool _isPlaying = false;
        private bool _isDraggingSlider = false;
        private bool _isUpdatingMarkerTextFields = false;
        private bool _isUpdatingSliderFromTimer = false;
        private double _startMarkerSeconds = 0;
        private double _stopMarkerSeconds = 0;
        private double _videoDurationSeconds = 0;
        private double _playbackSpeed = 1.0;
        private bool _hasExistingMarkers = false;
        private bool _hasUnsavedChanges = false;
        private double _lastSavedStartMarkerSeconds = 0;
        private double _lastSavedStopMarkerSeconds = 0;
        private string _lastSavedFilePath = string.Empty;
        private int _lastSavedOutputWidth = 1920;
        private int _lastSavedOutputHeight = 1080;
        private int _lastSavedCropX = 0;
        private int _lastSavedCropY = 0;
        private int _lastSavedCropWidth = 1920;
        private int _lastSavedCropHeight = 1080;
        private bool _savedStateInitialized = false;
        private const double FrameRate = 29.97; // Default frame rate, adjustable if needed

        private int _sourceVideoWidth = 1920;
        private int _sourceVideoHeight = 1080;
        private bool _isInitializingComponent = true;
        private bool _isUpdatingCropFields = false;
        private bool _isDraggingCropRect = false;
        private Point _cropDragStartPoint;
        private Rect _cropDragStartRect;

        // Cached meter heights for fast updates
        private double _meterLeftHeight = 200;
        private double _meterRightHeight = 200;

        // Throttle audio meter updates to avoid UI freezing
        private long _lastMeterUpdateTicks = 0;
        private const long MeterUpdateIntervalTicks = 166666; // ~16ms (60 FPS)

        public VideoEditorWindow()
        {
            InitializeComponent();
            _isInitializingComponent = false;
            InitializeVideoPlayer();

            Closing += VideoEditorWindow_Closing;
            Closed += VideoEditorWindow_Closed;
        }

        public VideoEditorWindow(OPOP.Core.Models.PlaylistItem item, OPOP.Editor.PlaylistEditor editorHost) : this()
        {
            _item = item;
            _editorHost = editorHost;

            // Restore previously saved trim markers, if present, so reopening an edited clip
            // does not strip out existing IN/OUT points.
            if (item.InPointSeconds.HasValue || item.OutPointSeconds.HasValue)
            {
                _hasExistingMarkers = true;
                _startMarkerSeconds = Math.Max(0, item.InPointSeconds ?? 0);
                _stopMarkerSeconds = item.OutPointSeconds ?? (item.DurationSeconds ?? 10);
            }

            // populate fields from the item
            TxtInput.Text = item.Id ?? string.Empty;
            TxtStart.Text = SecondsToTimeString(_startMarkerSeconds);
            var initialDuration = _hasExistingMarkers
                ? Math.Max(0.1, _stopMarkerSeconds - _startMarkerSeconds)
                : (item.DurationSeconds ?? 10);
            TxtDuration.Text = SecondsToTimeString(initialDuration);

            if (item.VideoSourceWidth is > 0)
                _sourceVideoWidth = item.VideoSourceWidth.Value;
            if (item.VideoSourceHeight is > 0)
                _sourceVideoHeight = item.VideoSourceHeight.Value;

            TxtWidth.Text = (item.OutputWidth ?? 1920).ToString();
            TxtHeight.Text = (item.OutputHeight ?? 1080).ToString();
            SetCropFields(
                item.CropX ?? 0,
                item.CropY ?? 0,
                item.CropWidth ?? _sourceVideoWidth,
                item.CropHeight ?? _sourceVideoHeight,
                markUnsaved: false);

            // Load video if path exists
            if (!string.IsNullOrEmpty(item.Id) && File.Exists(item.Id))
            {
                LoadVideo(item.Id);
            }
        }

        private void InitializeVideoPlayer()
        {
            VideoPreview.MediaOpened += VideoPreview_MediaOpened;
            VideoPreview.MediaEnded += VideoPreview_MediaEnded;

            _positionTimer = new DispatcherTimer();
            _positionTimer.Interval = TimeSpan.FromMilliseconds(100);
            _positionTimer.Tick += PositionTimer_Tick;

            // Initialize audio level analyzer
            _audioAnalyzer = new AudioLevelAnalyzer();
            _audioAnalyzer.LevelsChanged += AudioAnalyzer_LevelsChanged;
            System.Diagnostics.Debug.WriteLine("[UI] AudioLevelAnalyzer initialized");

            // Cache meter heights after layout
            Dispatcher.BeginInvoke(new Action(() => CacheMeterHeights()), DispatcherPriority.Loaded);
        }

        private async void LoadVideo(string path)
        {
            try
            {
                // Ensure the file exists before attempting to load
                if (!File.Exists(path))
                {
                    TxtStatus.Text = $"Error: File not found: {path}";
                    return;
                }

                UnloadPreview();

                // WPF MediaElement can't reliably play some formats (e.g. .mpg/.mpeg) on a
                // clean Windows install. Transcode to a playable H.264/AAC copy first so the
                // editor's preview/scrub/trim workflow works the same as it does for the
                // Client's compatibility handling.
                var playablePath = path;
                if (FFmpegVideoEditor.IsKnownIncompatibleExtension(path))
                {
                    TxtStatus.Text = $"Converting {Path.GetFileName(path)} for playback compatibility...";
                    var (convertedPath, isLikelyCorrupted) = await FFmpegVideoEditor.EnsurePlayableCopyWithDiagnosticsAsync(path, status => TxtStatus.Text = status).ConfigureAwait(true);
                    playablePath = convertedPath;

                    // EnsurePlayableCopyAsync silently falls back to the original path if
                    // ffmpeg can't be found or the transcode fails. Loading that original
                    // path into MediaElement would just silently fail to play with no clear
                    // explanation, so surface an explicit error instead of pretending the
                    // load succeeded.
                    if (string.Equals(playablePath, path, StringComparison.OrdinalIgnoreCase))
                    {
                        if (isLikelyCorrupted)
                        {
                            TxtStatus.Text = $"Error: \"{Path.GetFileName(path)}\" appears to be corrupted or truncated.";
                            MessageBox.Show(this,
                                $"\"{Path.GetFileName(path)}\" appears to be damaged/corrupted or truncated (ffmpeg could not read valid video data from it), " +
                                "rather than simply being an unsupported format. This is usually caused by an incomplete copy, a failing drive, or a file " +
                                "that was interrupted while being written. Try re-copying or restoring this file from its original source and try again.",
                                "Corrupted Source File", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                        else
                        {
                            TxtStatus.Text = $"Error: Could not convert {Path.GetFileName(path)} for playback. Ensure ffmpeg is installed/bundled.";
                            MessageBox.Show(this,
                                $"\"{Path.GetFileName(path)}\" is in a format (.mpg/.mpeg/etc.) that this editor's preview can't play directly, " +
                                "and it could not be automatically converted for playback (ffmpeg was not found or the conversion failed). " +
                                "Verify ffmpeg is available and try again.",
                                "Playback Compatibility Error", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                        return;
                    }
                }

                // Convert to proper file URI for MediaElement
                // MediaElement requires file:// URIs, not raw file paths
                var fileUri = new Uri(Path.GetFullPath(playablePath));
                VideoPreview.Source = fileUri;
                VideoPreview.Play();
                VideoPreview.Pause(); // Load but don't auto-play
                TxtStatus.Text = $"Loaded: {Path.GetFileName(path)}";
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"Error loading video: {ex.Message}";
            }
        }

        private void UnloadPreview()
        {
            try
            {
                PauseForEditing();
                VideoPreview.Stop();
                VideoPreview.Close();
                VideoPreview.Source = null;
            }
            catch
            {
            }
        }

        private void VideoPreview_MediaOpened(object sender, RoutedEventArgs e)
        {
            if (VideoPreview.NaturalDuration.HasTimeSpan)
            {
                _videoDurationSeconds = VideoPreview.NaturalDuration.TimeSpan.TotalSeconds;

                if (_hasExistingMarkers)
                {
                    // Preserve previously saved markers; just clamp them to the actual media duration.
                    _startMarkerSeconds = Math.Clamp(_startMarkerSeconds, 0, _videoDurationSeconds);
                    _stopMarkerSeconds = Math.Clamp(_stopMarkerSeconds, _startMarkerSeconds, _videoDurationSeconds);
                }
                else
                {
                    _startMarkerSeconds = 0;
                    _stopMarkerSeconds = _videoDurationSeconds;
                }

                TimelineSlider.Maximum = _videoDurationSeconds;

                // If reopening a clip with previously saved IN/OUT markers, start the
                // preview at the restored IN marker instead of always snapping back to
                // 0. Previously this unconditionally reset Position/Slider to zero here,
                // which overwrote the marker-seek that had just been applied above,
                // causing the player to visually jump to the marker and then
                // immediately snap back to the beginning of the clip.
                double initialPosition = _hasExistingMarkers ? _startMarkerSeconds : 0;
                TimelineSlider.Value = initialPosition;
                VideoPreview.Position = TimeSpan.FromSeconds(initialPosition);

                TxtPosition.Text = FormatTime(TimeSpan.FromSeconds(initialPosition));
                TxtDurationDisplay.Text = FormatTime(TimeSpan.FromSeconds(_videoDurationSeconds));
                TxtStart.Text = SecondsToTimeString(_startMarkerSeconds);
                TxtDuration.Text = SecondsToTimeString(_stopMarkerSeconds - _startMarkerSeconds);
                TxtOut.Text = SecondsToTimeString(_stopMarkerSeconds);

                // Keep playlist duration in sync with the real media length.
                if (_item != null &&
                    (!_item.DurationSeconds.HasValue ||
                     Math.Abs(_item.DurationSeconds.Value - 10.0) < 0.05 ||
                     _item.DurationSeconds.Value <= 0 ||
                     Math.Abs(_item.DurationSeconds.Value - _videoDurationSeconds) > 0.5))
                {
                    _item.DurationSeconds = _videoDurationSeconds;
                }

                _sourceVideoWidth = Math.Max(1, VideoPreview.NaturalVideoWidth);
                _sourceVideoHeight = Math.Max(1, VideoPreview.NaturalVideoHeight);

                if (!int.TryParse(TxtWidth.Text, out var outputWidth) || outputWidth <= 0)
                    TxtWidth.Text = _sourceVideoWidth.ToString();
                if (!int.TryParse(TxtHeight.Text, out var outputHeight) || outputHeight <= 0)
                    TxtHeight.Text = _sourceVideoHeight.ToString();

                if (!TryGetCropValues(out _, out _, out var cropWidth, out var cropHeight) || cropWidth <= 0 || cropHeight <= 0)
                    SetCropFields(0, 0, _sourceVideoWidth, _sourceVideoHeight, markUnsaved: false);

                ApplyCropFieldsToOverlay();
                UpdateMarkerPositions();

                if (!_savedStateInitialized)
                {
                    CaptureSavedEditorState();
                    _savedStateInitialized = true;
                    _hasUnsavedChanges = false;
                }
            }
        }

        private bool TryGetCropValues(out int cropX, out int cropY, out int cropWidth, out int cropHeight)
        {
            cropX = 0;
            cropY = 0;
            cropWidth = 0;
            cropHeight = 0;

            return int.TryParse(TxtCropX.Text, out cropX)
                && int.TryParse(TxtCropY.Text, out cropY)
                && int.TryParse(TxtCropWidth.Text, out cropWidth)
                && int.TryParse(TxtCropHeight.Text, out cropHeight);
        }

        private bool TryGetOutputSize(out int width, out int height)
        {
            width = 0;
            height = 0;

            return int.TryParse(TxtWidth.Text, out width)
                && width > 0
                && int.TryParse(TxtHeight.Text, out height)
                && height > 0;
        }

        private void ClampCropToSource(ref int x, ref int y, ref int width, ref int height)
        {
            var maxWidth = Math.Max(1, _sourceVideoWidth);
            var maxHeight = Math.Max(1, _sourceVideoHeight);

            x = Math.Clamp(x, 0, maxWidth - 1);
            y = Math.Clamp(y, 0, maxHeight - 1);
            width = Math.Clamp(width, 1, maxWidth - x);
            height = Math.Clamp(height, 1, maxHeight - y);
        }

        private bool TryGetProgramCanvasRect(out Rect canvasRect)
        {
            canvasRect = Rect.Empty;
            var canvasWidth = CropOverlayCanvas.ActualWidth;
            var canvasHeight = CropOverlayCanvas.ActualHeight;
            if (canvasWidth <= 0 || canvasHeight <= 0)
                return false;

            canvasRect = new Rect(0, 0, canvasWidth, canvasHeight);
            return true;
        }

        private void SetCropFields(int x, int y, int width, int height, bool markUnsaved)
        {
            ClampCropToSource(ref x, ref y, ref width, ref height);
            _isUpdatingCropFields = true;
            try
            {
                TxtCropX.Text = x.ToString();
                TxtCropY.Text = y.ToString();
                TxtCropWidth.Text = width.ToString();
                TxtCropHeight.Text = height.ToString();
            }
            finally
            {
                _isUpdatingCropFields = false;
            }

            if (markUnsaved)
                _hasUnsavedChanges = true;
        }

        private void ApplyCropFieldsToOverlay()
        {
            if (!TryGetProgramCanvasRect(out var canvasRect))
                return;

            if (!TryGetCropValues(out var cropX, out var cropY, out var cropWidth, out var cropHeight) || cropWidth <= 0 || cropHeight <= 0)
            {
                cropX = 0;
                cropY = 0;
                cropWidth = _sourceVideoWidth;
                cropHeight = _sourceVideoHeight;
                SetCropFields(cropX, cropY, cropWidth, cropHeight, markUnsaved: false);
            }

            ClampCropToSource(ref cropX, ref cropY, ref cropWidth, ref cropHeight);

            var scaleX = canvasRect.Width / _sourceVideoWidth;
            var scaleY = canvasRect.Height / _sourceVideoHeight;

            var left = canvasRect.Left + cropX * scaleX;
            var top = canvasRect.Top + cropY * scaleY;
            var width = Math.Max(1, cropWidth * scaleX);
            var height = Math.Max(1, cropHeight * scaleY);

            Canvas.SetLeft(CropSelectionRect, left);
            Canvas.SetTop(CropSelectionRect, top);
            CropSelectionRect.Width = width;
            CropSelectionRect.Height = height;
            UpdateCropHandlePositions();
        }

        private void UpdateCropFieldsFromOverlay(bool markUnsaved)
        {
            if (!TryGetProgramCanvasRect(out var canvasRect))
                return;

            var left = Canvas.GetLeft(CropSelectionRect);
            var top = Canvas.GetTop(CropSelectionRect);
            var width = CropSelectionRect.Width;
            var height = CropSelectionRect.Height;

            left = Math.Clamp(left, canvasRect.Left, canvasRect.Right - 1);
            top = Math.Clamp(top, canvasRect.Top, canvasRect.Bottom - 1);
            width = Math.Clamp(width, 1, canvasRect.Right - left);
            height = Math.Clamp(height, 1, canvasRect.Bottom - top);

            var scaleX = _sourceVideoWidth / canvasRect.Width;
            var scaleY = _sourceVideoHeight / canvasRect.Height;

            var cropX = (int)Math.Round((left - canvasRect.Left) * scaleX);
            var cropY = (int)Math.Round((top - canvasRect.Top) * scaleY);
            var cropWidth = (int)Math.Round(width * scaleX);
            var cropHeight = (int)Math.Round(height * scaleY);

            SetCropFields(cropX, cropY, cropWidth, cropHeight, markUnsaved);
            ApplyCropFieldsToOverlay();
        }

        private void UpdateCropHandlePositions()
        {
            var left = Canvas.GetLeft(CropSelectionRect);
            var top = Canvas.GetTop(CropSelectionRect);
            var right = left + CropSelectionRect.Width;
            var bottom = top + CropSelectionRect.Height;
            var centerX = left + CropSelectionRect.Width / 2.0;
            var centerY = top + CropSelectionRect.Height / 2.0;
            const double half = 12.0;

            Canvas.SetLeft(CropHandleTopLeft, left - half);
            Canvas.SetTop(CropHandleTopLeft, top - half);

            Canvas.SetLeft(CropHandleTopCenter, centerX - half);
            Canvas.SetTop(CropHandleTopCenter, top - half);

            Canvas.SetLeft(CropHandleTopRight, right - half);
            Canvas.SetTop(CropHandleTopRight, top - half);

            Canvas.SetLeft(CropHandleMiddleLeft, left - half);
            Canvas.SetTop(CropHandleMiddleLeft, centerY - half);

            Canvas.SetLeft(CropHandleMiddleRight, right - half);
            Canvas.SetTop(CropHandleMiddleRight, centerY - half);

            Canvas.SetLeft(CropHandleBottomLeft, left - half);
            Canvas.SetTop(CropHandleBottomLeft, bottom - half);

            Canvas.SetLeft(CropHandleBottomCenter, centerX - half);
            Canvas.SetTop(CropHandleBottomCenter, bottom - half);

            Canvas.SetLeft(CropHandleBottomRight, right - half);
            Canvas.SetTop(CropHandleBottomRight, bottom - half);
        }

        private void CaptureSavedEditorState()
        {
            _lastSavedStartMarkerSeconds = _startMarkerSeconds;
            _lastSavedStopMarkerSeconds = _stopMarkerSeconds;
            _lastSavedFilePath = TxtInput.Text?.Trim() ?? string.Empty;

            if (TryGetOutputSize(out var outputWidth, out var outputHeight))
            {
                _lastSavedOutputWidth = outputWidth;
                _lastSavedOutputHeight = outputHeight;
            }

            if (TryGetCropValues(out var cropX, out var cropY, out var cropWidth, out var cropHeight))
            {
                ClampCropToSource(ref cropX, ref cropY, ref cropWidth, ref cropHeight);
                _lastSavedCropX = cropX;
                _lastSavedCropY = cropY;
                _lastSavedCropWidth = cropWidth;
                _lastSavedCropHeight = cropHeight;
            }
        }

        private bool HasPendingUnsavedChanges()
        {
            if (!_hasUnsavedChanges)
                return false;

            if (Math.Abs(_startMarkerSeconds - _lastSavedStartMarkerSeconds) > 0.001 ||
                Math.Abs(_stopMarkerSeconds - _lastSavedStopMarkerSeconds) > 0.001)
                return true;

            if (!string.Equals(TxtInput.Text?.Trim(), _lastSavedFilePath, StringComparison.OrdinalIgnoreCase))
                return true;

            if (TryGetOutputSize(out var outputWidth, out var outputHeight) &&
                (outputWidth != _lastSavedOutputWidth || outputHeight != _lastSavedOutputHeight))
                return true;

            if (TryGetCropValues(out var cropX, out var cropY, out var cropWidth, out var cropHeight))
            {
                ClampCropToSource(ref cropX, ref cropY, ref cropWidth, ref cropHeight);
                if (cropX != _lastSavedCropX || cropY != _lastSavedCropY ||
                    cropWidth != _lastSavedCropWidth || cropHeight != _lastSavedCropHeight)
                    return true;
            }

            return true;
        }

        private void CropOverlayCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            ApplyCropFieldsToOverlay();
        }

        private void CropField_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isInitializingComponent || _isUpdatingCropFields)
                return;

            if (TryGetCropValues(out var cropX, out var cropY, out var cropWidth, out var cropHeight) && cropWidth > 0 && cropHeight > 0)
            {
                ClampCropToSource(ref cropX, ref cropY, ref cropWidth, ref cropHeight);
                SetCropFields(cropX, cropY, cropWidth, cropHeight, markUnsaved: true);
                ApplyCropFieldsToOverlay();
            }

            _hasUnsavedChanges = true;
        }

        private void CropOverlayCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is Thumb)
                return;

            var point = e.GetPosition(CropOverlayCanvas);
            var rect = new Rect(Canvas.GetLeft(CropSelectionRect), Canvas.GetTop(CropSelectionRect), CropSelectionRect.Width, CropSelectionRect.Height);
            if (!rect.Contains(point))
                return;

            _isDraggingCropRect = true;
            _cropDragStartPoint = point;
            _cropDragStartRect = rect;
            CropOverlayCanvas.CaptureMouse();
            e.Handled = true;
        }

        private void CropOverlayCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDraggingCropRect)
                return;

            if (!TryGetProgramCanvasRect(out var canvasRect))
                return;

            var point = e.GetPosition(CropOverlayCanvas);
            var delta = point - _cropDragStartPoint;

            var newLeft = _cropDragStartRect.Left + delta.X;
            var newTop = _cropDragStartRect.Top + delta.Y;

            newLeft = Math.Clamp(newLeft, canvasRect.Left, canvasRect.Right - _cropDragStartRect.Width);
            newTop = Math.Clamp(newTop, canvasRect.Top, canvasRect.Bottom - _cropDragStartRect.Height);

            Canvas.SetLeft(CropSelectionRect, newLeft);
            Canvas.SetTop(CropSelectionRect, newTop);
            UpdateCropHandlePositions();
            UpdateCropFieldsFromOverlay(markUnsaved: true);
        }

        private void CropOverlayCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDraggingCropRect)
                return;

            _isDraggingCropRect = false;
            CropOverlayCanvas.ReleaseMouseCapture();
            UpdateCropFieldsFromOverlay(markUnsaved: true);
        }

        private void CropHandle_DragDelta(object sender, DragDeltaEventArgs e)
        {
            if (sender is not FrameworkElement handle)
                return;
            if (!TryGetProgramCanvasRect(out var canvasRect))
                return;

            var left = Canvas.GetLeft(CropSelectionRect);
            var top = Canvas.GetTop(CropSelectionRect);
            var right = left + CropSelectionRect.Width;
            var bottom = top + CropSelectionRect.Height;

            if (handle == CropHandleTopLeft || handle == CropHandleMiddleLeft || handle == CropHandleBottomLeft)
                left = Math.Clamp(left + e.HorizontalChange, canvasRect.Left, right - 8);
            if (handle == CropHandleTopRight || handle == CropHandleMiddleRight || handle == CropHandleBottomRight)
                right = Math.Clamp(right + e.HorizontalChange, left + 8, canvasRect.Right);
            if (handle == CropHandleTopLeft || handle == CropHandleTopCenter || handle == CropHandleTopRight)
                top = Math.Clamp(top + e.VerticalChange, canvasRect.Top, bottom - 8);
            if (handle == CropHandleBottomLeft || handle == CropHandleBottomCenter || handle == CropHandleBottomRight)
                bottom = Math.Clamp(bottom + e.VerticalChange, top + 8, canvasRect.Bottom);

            Canvas.SetLeft(CropSelectionRect, left);
            Canvas.SetTop(CropSelectionRect, top);
            CropSelectionRect.Width = Math.Max(8, right - left);
            CropSelectionRect.Height = Math.Max(8, bottom - top);

            UpdateCropHandlePositions();
            UpdateCropFieldsFromOverlay(markUnsaved: true);
        }

        private void VideoPreview_MediaEnded(object sender, RoutedEventArgs e)
        {
            _isPlaying = false;
            BtnPlayPause.Content = "Play";
            _positionTimer?.Stop();
        }

        private void PositionTimer_Tick(object? sender, EventArgs e)
        {
            if (_isDraggingSlider || !VideoPreview.NaturalDuration.HasTimeSpan || !_isPlaying)
                return;

            var currentPos = VideoPreview.Position.TotalSeconds;

            if (_playbackSpeed < 0)
            {
                // MediaElement does not support negative SpeedRatio; simulate reverse scrubbing.
                var reverseStep = Math.Abs(_playbackSpeed) * (_positionTimer?.Interval.TotalSeconds ?? 0.1);
                var newPos = currentPos - reverseStep;
                if (newPos <= _startMarkerSeconds)
                {
                    newPos = _startMarkerSeconds;
                    StopPlaybackAt(newPos);
                }
                else
                {
                    VideoPreview.Pause();
                    VideoPreview.Position = TimeSpan.FromSeconds(newPos);
                    SetTimelinePosition(newPos, seekMedia: false);
                }

                return;
            }

            // Keep the native decoder playing continuously; only mirror position into the UI.
            if (VideoPreview.SpeedRatio != _playbackSpeed && _playbackSpeed > 0)
                VideoPreview.SpeedRatio = _playbackSpeed;

            SetTimelinePosition(currentPos, seekMedia: false);

            // Sync audio analyzer position for accurate metering
            _audioAnalyzer?.UpdatePosition(currentPos);

            // Auto-stop at stop marker
            if (_stopMarkerSeconds > 0 && currentPos >= _stopMarkerSeconds)
            {
                StopPlaybackAt(_stopMarkerSeconds);
            }
        }

        private void SetTimelinePosition(double seconds, bool seekMedia)
        {
            _isUpdatingSliderFromTimer = true;
            try
            {
                if (Math.Abs(TimelineSlider.Value - seconds) > 0.001)
                    TimelineSlider.Value = seconds;

                if (seekMedia)
                    VideoPreview.Position = TimeSpan.FromSeconds(seconds);

                TxtPosition.Text = FormatTime(TimeSpan.FromSeconds(seconds));
            }
            finally
            {
                _isUpdatingSliderFromTimer = false;
            }
        }

        private void StopPlaybackAt(double seconds)
        {
            VideoPreview.Pause();
            VideoPreview.Position = TimeSpan.FromSeconds(seconds);
            SetTimelinePosition(seconds, seekMedia: false);
            _isPlaying = false;
            BtnPlayPause.Content = "▶ Play";
            _positionTimer?.Stop();
            _playbackSpeed = 1.0;
            VideoPreview.SpeedRatio = 1.0;
            UpdateSpeedButtons();
        }

        private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
        {
            if (_isPlaying)
            {
                PauseForEditing();
                return;
            }

            // Save current position before playing
            double currentPosition = VideoPreview.Position.TotalSeconds;

            // Only reset to start if we're at the very end, otherwise keep current position
            if (VideoPreview.NaturalDuration.HasTimeSpan &&
                currentPosition >= VideoPreview.NaturalDuration.TimeSpan.TotalSeconds - 0.1)
            {
                currentPosition = _startMarkerSeconds;
                VideoPreview.Position = TimeSpan.FromSeconds(currentPosition);
            }

            if (_playbackSpeed < 0)
            {
                // Reverse is timer-driven; MediaElement cannot play at negative speed.
                VideoPreview.SpeedRatio = 1.0;
                VideoPreview.Pause();
            }
            else
            {
                VideoPreview.SpeedRatio = _playbackSpeed <= 0 ? 1.0 : _playbackSpeed;
                VideoPreview.Play();

                // MediaElement.Play() can mess with position, so restore it immediately
                if (Math.Abs(VideoPreview.Position.TotalSeconds - currentPosition) > 0.1)
                {
                    VideoPreview.Position = TimeSpan.FromSeconds(currentPosition);
                }
            }

            _isPlaying = true;
            BtnPlayPause.Content = "⏸ Pause";
            _positionTimer?.Start();

            System.Diagnostics.Debug.WriteLine($"[UI] Play pressed - position: {currentPosition}s");

            // Start audio capture from the current video position
            string? activeVideoPath = GetActiveVideoPath();
            if (!string.IsNullOrWhiteSpace(activeVideoPath))
            {
                System.Diagnostics.Debug.WriteLine($"[UI] Starting audio capture at position: {currentPosition}s, path: {activeVideoPath}");
                _audioAnalyzer?.StartCapture(activeVideoPath, currentPosition);
            }
            else
            {
                System.Diagnostics.Debug.WriteLine("[UI] Audio capture not started: no active video file path found");
            }
        }

        private void BtnVideoStop_Click(object sender, RoutedEventArgs e)
        {
            VideoPreview.Stop();
            VideoPreview.Position = TimeSpan.FromSeconds(_startMarkerSeconds);
            _isPlaying = false;
            BtnPlayPause.Content = "▶ Play";
            _positionTimer?.Stop();
            StopAudioCaptureSafely();
            TimelineSlider.Value = _startMarkerSeconds;
            _playbackSpeed = 1.0;
            VideoPreview.SpeedRatio = 1.0;
            UpdateSpeedButtons();
        }

        private void TimelineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // Ignore programmatic updates from the position timer so speed playback keeps running.
            if (_isUpdatingSliderFromTimer)
                return;

            // User scrubbing: pause first so seek is deterministic.
            if (_isPlaying)
                PauseForEditing();

            _isDraggingSlider = true;
            VideoPreview.Position = TimeSpan.FromSeconds(TimelineSlider.Value);
            TxtPosition.Text = FormatTime(TimeSpan.FromSeconds(TimelineSlider.Value));

            // Peek at audio at this position when scrubbing
            string? activeVideoPath = GetActiveVideoPath();
            if (!_isPlaying && !string.IsNullOrWhiteSpace(activeVideoPath))
            {
                System.Diagnostics.Debug.WriteLine($"[UI] Scrubbing to position: {TimelineSlider.Value}, path: {activeVideoPath}");
                _audioAnalyzer?.PeekAudio(activeVideoPath, TimelineSlider.Value);
            }

            Dispatcher.BeginInvoke(new Action(() => { _isDraggingSlider = false; }), DispatcherPriority.ApplicationIdle);
        }

        private void BtnSetStartMarker_Click(object sender, RoutedEventArgs e)
        {
            var currentPos = Math.Clamp(TimelineSlider.Value, 0, _videoDurationSeconds);
            _startMarkerSeconds = currentPos;
            TxtStart.Text = SecondsToTimeString(_startMarkerSeconds);
            if (ParseTimeString(TxtDuration.Text, out double duration))
            {
                _stopMarkerSeconds = Math.Min(_videoDurationSeconds, _startMarkerSeconds + duration);
                TxtOut.Text = SecondsToTimeString(_stopMarkerSeconds);
            }
            SetTimelinePosition(currentPos, seekMedia: true);
            UpdateMarkerPositions();
            TxtStatus.Text = $"IN point set at {FormatTime(TimeSpan.FromSeconds(_startMarkerSeconds))}";
        }

        private string? GetActiveVideoPath()
        {
            if (!string.IsNullOrWhiteSpace(TxtInput.Text) && File.Exists(TxtInput.Text))
            {
                return TxtInput.Text;
            }

            if (VideoPreview.Source != null && VideoPreview.Source.IsFile)
            {
                string localPath = VideoPreview.Source.LocalPath;
                if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
                {
                    return localPath;
                }
            }

            if (_item != null && !string.IsNullOrWhiteSpace(_item.Id) && File.Exists(_item.Id))
            {
                return _item.Id;
            }

            return null;
        }

        private void BtnSetStopMarker_Click(object sender, RoutedEventArgs e)
        {
            var currentPos = Math.Clamp(TimelineSlider.Value, 0, _videoDurationSeconds);
            _stopMarkerSeconds = Math.Max(_startMarkerSeconds, currentPos);
            var duration = _stopMarkerSeconds - _startMarkerSeconds;
            TxtDuration.Text = SecondsToTimeString(duration);
            TxtOut.Text = SecondsToTimeString(_stopMarkerSeconds);
            SetTimelinePosition(currentPos, seekMedia: true);
            UpdateMarkerPositions();
            TxtStatus.Text = $"OUT point set at {FormatTime(TimeSpan.FromSeconds(_stopMarkerSeconds))}";
        }

        private void BtnClearMarkers_Click(object sender, RoutedEventArgs e)
        {
            _startMarkerSeconds = 0;
            _stopMarkerSeconds = _videoDurationSeconds;
            TxtStart.Text = SecondsToTimeString(0);
            TxtDuration.Text = SecondsToTimeString(_videoDurationSeconds);
            TxtOut.Text = SecondsToTimeString(_stopMarkerSeconds);
            UpdateMarkerPositions();
            TxtStatus.Text = "Markers cleared";
        }

        private void TxtStart_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_isUpdatingMarkerTextFields)
                return;

            if (ParseTimeString(TxtStart.Text, out double start))
            {
                _startMarkerSeconds = Math.Clamp(start, 0, _videoDurationSeconds > 0 ? _videoDurationSeconds : start);
                if (ParseTimeString(TxtDuration.Text, out double duration))
                {
                    _stopMarkerSeconds = _startMarkerSeconds + duration;
                    _isUpdatingMarkerTextFields = true;
                    TxtOut.Text = SecondsToTimeString(_stopMarkerSeconds);
                    _isUpdatingMarkerTextFields = false;
                }
                _hasUnsavedChanges = true;
                UpdateMarkerPositions();
            }
        }

        private void TxtDuration_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_isUpdatingMarkerTextFields)
                return;

            if (ParseTimeString(TxtStart.Text, out double start) && 
                ParseTimeString(TxtDuration.Text, out double duration))
            {
                _stopMarkerSeconds = start + duration;
                _isUpdatingMarkerTextFields = true;
                TxtOut.Text = SecondsToTimeString(_stopMarkerSeconds);
                _isUpdatingMarkerTextFields = false;
                _hasUnsavedChanges = true;
                UpdateMarkerPositions();
            }
        }

        private void TxtOut_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_isUpdatingMarkerTextFields)
                return;

            if (ParseTimeString(TxtOut.Text, out double outSeconds))
            {
                var clampedOut = _videoDurationSeconds > 0
                    ? Math.Clamp(outSeconds, 0, _videoDurationSeconds)
                    : Math.Max(0, outSeconds);

                if (clampedOut <= _startMarkerSeconds)
                    return;

                _stopMarkerSeconds = clampedOut;
                var duration = _stopMarkerSeconds - _startMarkerSeconds;

                _isUpdatingMarkerTextFields = true;
                TxtDuration.Text = SecondsToTimeString(duration);
                _isUpdatingMarkerTextFields = false;

                _hasUnsavedChanges = true;
                UpdateMarkerPositions();
            }
        }

        private void UpdateMarkerPositions()
        {
            if (_videoDurationSeconds > 0)
            {
                var sliderWidth = TimelineSlider.ActualWidth - 20; // Account for thumb width
                var startPos = (_startMarkerSeconds / _videoDurationSeconds) * sliderWidth;
                var stopPos = (_stopMarkerSeconds / _videoDurationSeconds) * sliderWidth;

                Canvas.SetLeft(StartMarker, startPos);
                Canvas.SetLeft(StartMarkerText, startPos - 10);
                Canvas.SetLeft(StopMarker, stopPos);
                Canvas.SetLeft(StopMarkerText, stopPos - 10);
            }
        }

        private string FormatTime(TimeSpan time)
        {
            return time.ToString(@"hh\:mm\:ss\.ff");
        }

        /// <summary>
        /// Parse HH:MM:SS, MM:SS, or SS format to total seconds
        /// </summary>
        private bool ParseTimeString(string timeStr, out double totalSeconds)
        {
            totalSeconds = 0;
            if (string.IsNullOrWhiteSpace(timeStr))
                return false;

            var parts = timeStr.Trim().Split(':');
            try
            {
                if (parts.Length == 1)
                {
                    // Just seconds
                    return double.TryParse(parts[0], out totalSeconds);
                }
                else if (parts.Length == 2)
                {
                    // MM:SS
                    if (!int.TryParse(parts[0], out int minutes) || 
                        !double.TryParse(parts[1], out double seconds))
                        return false;
                    totalSeconds = minutes * 60 + seconds;
                    return true;
                }
                else if (parts.Length == 3)
                {
                    // HH:MM:SS
                    if (!int.TryParse(parts[0], out int hours) ||
                        !int.TryParse(parts[1], out int minutes) ||
                        !double.TryParse(parts[2], out double seconds))
                        return false;
                    totalSeconds = hours * 3600 + minutes * 60 + seconds;
                    return true;
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        /// <summary>
        /// Convert seconds to HH:MM:SS format
        /// </summary>
        private string SecondsToTimeString(double seconds)
        {
            return FormatTime(TimeSpan.FromSeconds(seconds));
        }

        private void BtnBrowse_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Video Files|*.mp4;*.mov;*.mkv;*.ts;*.avi;*.wmv;*.mpg;*.mpeg|All Files|*.*" };
            if (dlg.ShowDialog() == true)
            {
                TxtInput.Text = dlg.FileName;
                LoadVideo(dlg.FileName);
            }
        }

        private async void BtnTrim_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var outPath = await TrimCurrentSelectionAsync(updatePlaylist: true);
                if (!string.IsNullOrEmpty(outPath))
                    TxtStatus.Text = $"Trimmed and saved to playlist -> {Path.GetFileName(outPath)}";
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"Trim error: {ex.Message}";
                MessageBox.Show(
                    this,
                    ex.Message + (ex.InnerException != null ? $"\n\nDetails:\n{ex.InnerException.Message}" : ""),
                    "Trim failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error
                );
            }
        }

        private void BtnResetCrop_Click(object sender, RoutedEventArgs e)
        {
            SetCropFields(0, 0, _sourceVideoWidth, _sourceVideoHeight, markUnsaved: true);
            ApplyCropFieldsToOverlay();
            TxtStatus.Text = "Crop reset to full frame.";
        }

        private void BtnApplyCropStretch_Click(object sender, RoutedEventArgs e)
        {
            var input = TxtInput.Text;
            if (string.IsNullOrWhiteSpace(input) || !File.Exists(input))
            {
                MessageBox.Show(this, "Invalid input file");
                return;
            }

            if (!TryGetOutputSize(out var targetWidth, out var targetHeight))
            {
                MessageBox.Show(this, "Output width/height must be valid positive numbers.", "Invalid Output", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!TryGetCropValues(out var cropX, out var cropY, out var cropWidth, out var cropHeight) || cropWidth <= 0 || cropHeight <= 0)
            {
                MessageBox.Show(this, "Crop X/Y/W/H must be valid numbers and crop width/height must be greater than zero.", "Invalid Crop", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ClampCropToSource(ref cropX, ref cropY, ref cropWidth, ref cropHeight);

            // Default to a centered crop box when only width/height are effectively
            // changed and offsets are still at zero. This avoids one-sided (right-only)
            // trims when operators expect symmetric left/right crop behavior.
            if (cropX == 0 && cropWidth < _sourceVideoWidth)
                cropX = (_sourceVideoWidth - cropWidth) / 2;
            if (cropY == 0 && cropHeight < _sourceVideoHeight)
                cropY = (_sourceVideoHeight - cropHeight) / 2;

            ClampCropToSource(ref cropX, ref cropY, ref cropWidth, ref cropHeight);
            SetCropFields(cropX, cropY, cropWidth, cropHeight, markUnsaved: false);

            if (_item == null || _editorHost == null)
            {
                MessageBox.Show(this, "Open this video from the Playlist Editor to save non-destructive crop/stretch settings.", "Cannot Save", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ApplyTransformToItem(_item, targetWidth, targetHeight, cropX, cropY, cropWidth, cropHeight);
            CaptureSavedEditorState();
            _savedStateInitialized = true;
            _hasUnsavedChanges = false;
            TxtStatus.Text = $"Saved non-destructive crop/stretch to playlist ({cropWidth}x{cropHeight} -> {targetWidth}x{targetHeight}).";
        }

        private void TimelineSlider_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdateMarkerPositions();

            // Also cache meter heights when layout changes
            CacheMeterHeights();
        }

        private void CacheMeterHeights()
        {
            try
            {
                var meterGridLeft = AudioMeterLeft.Parent as Grid;
                var meterTrackLeft = meterGridLeft?.Parent as Border;

                if (meterTrackLeft?.ActualHeight > 0)
                {
                    _meterLeftHeight = Math.Max(0, meterTrackLeft.ActualHeight
                        - meterTrackLeft.BorderThickness.Top
                        - meterTrackLeft.BorderThickness.Bottom);
                }

                var meterGridRight = AudioMeterRight.Parent as Grid;
                var meterTrackRight = meterGridRight?.Parent as Border;

                if (meterTrackRight?.ActualHeight > 0)
                {
                    _meterRightHeight = Math.Max(0, meterTrackRight.ActualHeight
                        - meterTrackRight.BorderThickness.Top
                        - meterTrackRight.BorderThickness.Bottom);
                }
            }
            catch { }
        }

        // ===== New Advanced Playback Controls =====

        private void PauseForEditing()
        {
            if (_isPlaying)
            {
                VideoPreview.Pause();
                _isPlaying = false;
                BtnPlayPause.Content = "▶ Play";
                _positionTimer?.Stop();
                StopAudioCaptureSafely();
            }

            _playbackSpeed = 1.0;
            VideoPreview.SpeedRatio = 1.0;
            UpdateSpeedButtons();
        }

        private void SetPlaybackSpeed(double speed)
        {
            if (VideoPreview.Source == null)
                return;

            _playbackSpeed = speed;
            UpdateSpeedButtons();

            // Preserve the current scrubber position; MediaElement.Play() can otherwise
            // reset to the start when resuming from a paused state with a changed SpeedRatio.
            var resumePosition = Math.Clamp(TimelineSlider.Value, 0, _videoDurationSeconds);

            // Restart from IN if we are already at/after OUT so speed buttons can keep playing.
            if (_stopMarkerSeconds > 0 && resumePosition >= _stopMarkerSeconds - 0.05)
                resumePosition = _startMarkerSeconds;

            VideoPreview.Position = TimeSpan.FromSeconds(resumePosition);
            SetTimelinePosition(resumePosition, seekMedia: false);

            if (_playbackSpeed < 0)
            {
                // Negative SpeedRatio is unsupported; keep paused and reverse via the timer.
                // WPF's MediaElement does not reliably commit a Position seek while the
                // media is paused - without a brief Play() the seek is silently dropped and
                // playback appears to jump back to 0 (or the last real position) instead of
                // resuming from where the scrubber was. Nudge with Play()/Pause() to force
                // the seek to actually apply before settling into the reverse loop.
                VideoPreview.SpeedRatio = 1.0;
                VideoPreview.Play();
                VideoPreview.Position = TimeSpan.FromSeconds(resumePosition);
                VideoPreview.Pause();
                _isPlaying = true;
                BtnPlayPause.Content = "⏸ Pause";
                _positionTimer?.Start();
                return;
            }

            VideoPreview.SpeedRatio = _playbackSpeed;
            VideoPreview.Play();
            VideoPreview.Position = TimeSpan.FromSeconds(resumePosition);
            _isPlaying = true;
            BtnPlayPause.Content = "⏸ Pause";
            _positionTimer?.Start();
        }

        private void UpdateSpeedButtons()
        {
            BtnPlayReverse2x.FontWeight = _playbackSpeed == -2.0 ? FontWeights.Bold : FontWeights.Normal;
            BtnPlayForward1x.FontWeight = _playbackSpeed == 1.0 ? FontWeights.Bold : FontWeights.Normal;
            BtnPlayForward2x.FontWeight = _playbackSpeed == 2.0 ? FontWeights.Bold : FontWeights.Normal;
            BtnPlayForward3x.FontWeight = _playbackSpeed == 3.0 ? FontWeights.Bold : FontWeights.Normal;
        }

        private void StepByFrames(int frameCount)
        {
            PauseForEditing();
            if (_videoDurationSeconds <= 0)
                return;

            var frameTime = 1.0 / FrameRate;
            var currentPos = Math.Clamp(TimelineSlider.Value, 0, _videoDurationSeconds);
            var newPosition = Math.Clamp(currentPos + (frameCount * frameTime), 0, _videoDurationSeconds);

            if (Math.Abs(newPosition - currentPos) <= 0.0001)
                return;

            SetTimelinePosition(newPosition, seekMedia: VideoPreview.Source != null);
        }

        private void BtnFrameForward_Click(object sender, RoutedEventArgs e)
        {
            StepByFrames(10);
        }

        private void BtnFrameBack_Click(object sender, RoutedEventArgs e)
        {
            StepByFrames(-10);
        }

        private void BtnFrameForwardSingle_Click(object sender, RoutedEventArgs e)
        {
            StepByFrames(1);
        }

        private void BtnFrameBackSingle_Click(object sender, RoutedEventArgs e)
        {
            StepByFrames(-1);
        }

        private void BtnJumpToStart_Click(object sender, RoutedEventArgs e)
        {
            if (VideoPreview.Source != null)
            {
                VideoPreview.Position = TimeSpan.Zero;
                TimelineSlider.Value = 0;
                TxtPosition.Text = FormatTime(TimeSpan.Zero);
            }
        }

        private void BtnJumpToEnd_Click(object sender, RoutedEventArgs e)
        {
            if (VideoPreview.Source != null && VideoPreview.NaturalDuration.HasTimeSpan)
            {
                VideoPreview.Position = TimeSpan.FromSeconds(_videoDurationSeconds);
                TimelineSlider.Value = _videoDurationSeconds;
                TxtPosition.Text = FormatTime(TimeSpan.FromSeconds(_videoDurationSeconds));
            }
        }

        private void BtnJumpToIn_Click(object sender, RoutedEventArgs e)
        {
            if (_videoDurationSeconds <= 0)
                return;

            var target = Math.Clamp(_startMarkerSeconds, 0, _videoDurationSeconds);
            SetTimelinePosition(target, seekMedia: VideoPreview.Source != null);
        }

        private void BtnJumpToOut_Click(object sender, RoutedEventArgs e)
        {
            if (_videoDurationSeconds <= 0)
                return;

            var target = _stopMarkerSeconds > 0
                ? Math.Clamp(_stopMarkerSeconds, 0, _videoDurationSeconds)
                : Math.Clamp(TimelineSlider.Value, 0, _videoDurationSeconds);

            SetTimelinePosition(target, seekMedia: VideoPreview.Source != null);
        }

        private void BtnPlayReverse2x_Click(object sender, RoutedEventArgs e)
        {
            SetPlaybackSpeed(-2.0);
        }

        private void BtnPlayForward1x_Click(object sender, RoutedEventArgs e)
        {
            SetPlaybackSpeed(1.0);
        }

        private void BtnPlayForward2x_Click(object sender, RoutedEventArgs e)
        {
            SetPlaybackSpeed(2.0);
        }

        private void BtnPlayForward3x_Click(object sender, RoutedEventArgs e)
        {
            SetPlaybackSpeed(3.0);
        }

        private void BtnSaveToPlaylist_Click(object sender, RoutedEventArgs e)
        {
            if (_editorHost == null)
            {
                MessageBox.Show(this, "No playlist editor is open. Please open this video from the Playlist Editor.", "Cannot Save", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var filePath = TxtInput.Text;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                MessageBox.Show(this, "Please select a valid video file first.", "Invalid File", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                var inPoint = Math.Max(0, _startMarkerSeconds);
                var outPoint = _stopMarkerSeconds > inPoint ? _stopMarkerSeconds : _videoDurationSeconds;
                var duration = Math.Max(0.1, outPoint - inPoint);

                ApplyToPlaylist(filePath, duration, inPoint, outPoint);
                TxtStatus.Text = $"✓ Saved non-destructive trim and crop/stretch to playlist: {Path.GetFileName(filePath)}";

                // Reset unsaved changes tracking
                CaptureSavedEditorState();
                _savedStateInitialized = true;
                _hasUnsavedChanges = false;
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Error: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Save failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async Task<string?> TrimCurrentSelectionAsync(bool updatePlaylist)
        {
            var input = TxtInput.Text;
            if (string.IsNullOrWhiteSpace(input) || !File.Exists(input))
            {
                MessageBox.Show(this, "Invalid input file");
                return null;
            }

            if (!ParseTimeString(TxtStart.Text, out double start))
                start = _startMarkerSeconds;
            if (!ParseTimeString(TxtDuration.Text, out double dur))
            {
                dur = (_stopMarkerSeconds > _startMarkerSeconds)
                    ? (_stopMarkerSeconds - _startMarkerSeconds)
                    : Math.Max(0.1, _videoDurationSeconds);
            }

            if (dur <= 0)
            {
                MessageBox.Show(this, "Duration must be greater than zero.", "Invalid duration", MessageBoxButton.OK, MessageBoxImage.Warning);
                return null;
            }

            PauseForEditing();
            TxtStatus.Text = "Trimming...";
            UnloadPreview();
            await Task.Delay(150);

            var outPath = await _editor.TrimAsync(input, start, dur);
            if (string.IsNullOrWhiteSpace(outPath) || !File.Exists(outPath))
                throw new InvalidOperationException("Trim completed but output file was not created.");

            // Point the editor at the clipped file so subsequent saves/previews use it.
            TxtInput.Text = outPath;
            LoadVideo(outPath);

            if (updatePlaylist)
                ApplyToPlaylist(outPath, dur, 0, dur);

            return outPath;
        }

        private void ApplyToPlaylist(string filePath, double durationSeconds, double inPointSeconds, double outPointSeconds)
        {
            if (_editorHost == null)
                return;

            var safeIn = Math.Max(0, inPointSeconds);
            var safeOut = outPointSeconds > safeIn ? outPointSeconds : safeIn + Math.Max(0.1, durationSeconds);
            var safeDuration = Math.Max(0.1, durationSeconds);

            if (_item != null)
            {
                _item.Id = filePath;
                _item.Title = Path.GetFileNameWithoutExtension(filePath);
                _item.DurationSeconds = safeDuration;
                _item.InPointSeconds = safeIn;
                _item.OutPointSeconds = safeOut;
                ApplyCurrentTransformToItem(_item);
            }
            else
            {
                var newItem = new OPOP.Core.Models.PlaylistItem
                {
                    Id = filePath,
                    Title = Path.GetFileNameWithoutExtension(filePath),
                    DurationSeconds = safeDuration,
                    InPointSeconds = safeIn,
                    OutPointSeconds = safeOut
                };
                ApplyCurrentTransformToItem(newItem);
                _editorHost.AddPlaylistItem(newItem);
            }
        }

        private void ApplyCurrentTransformToItem(OPOP.Core.Models.PlaylistItem item)
        {
            if (!TryGetOutputSize(out var outputWidth, out var outputHeight) ||
                !TryGetCropValues(out var cropX, out var cropY, out var cropWidth, out var cropHeight))
            {
                return;
            }

            ClampCropToSource(ref cropX, ref cropY, ref cropWidth, ref cropHeight);
            ApplyTransformToItem(item, outputWidth, outputHeight, cropX, cropY, cropWidth, cropHeight);
        }

        private void ApplyTransformToItem(
            OPOP.Core.Models.PlaylistItem item,
            int outputWidth,
            int outputHeight,
            int cropX,
            int cropY,
            int cropWidth,
            int cropHeight)
        {
            item.VideoSourceWidth = _sourceVideoWidth;
            item.VideoSourceHeight = _sourceVideoHeight;
            item.CropX = cropX;
            item.CropY = cropY;
            item.CropWidth = cropWidth;
            item.CropHeight = cropHeight;
            item.OutputWidth = outputWidth;
            item.OutputHeight = outputHeight;
        }

        private void UpdateAudioLevels()
        {
            // Audio levels are now updated via AudioAnalyzer_LevelsChanged callback
            // This keeps the levels active during playback
        }

        private void AudioAnalyzer_LevelsChanged(object? sender, AudioLevelChangedEventArgs e)
        {
            // Throttle updates to avoid UI freezing - only update every ~16ms
            long currentTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            if (currentTicks - _lastMeterUpdateTicks < MeterUpdateIntervalTicks)
                return;

            _lastMeterUpdateTicks = currentTicks;

            // Marshal all UI updates to the dispatcher thread
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TxtStatus.Text = $"Audio: L={e.LeftLevel:F1}dB R={e.RightLevel:F1}dB";
                SetAudioMeterLevel(AudioMeterLeft, AudioLevelLeftText, e.LeftLevel);
                SetAudioMeterLevel(AudioMeterRight, AudioLevelRightText, e.RightLevel);
            }), DispatcherPriority.Background);
        }

        private void VideoEditorWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            _positionTimer?.Stop();
            StopAudioCaptureSafely();

            // Check for unsaved changes and prompt user
            if (HasPendingUnsavedChanges())
            {
                var result = MessageBox.Show(
                    "You have unsaved trim/crop/stretch changes. Save to playlist before closing?",
                    "Unsaved Changes",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (result == MessageBoxResult.Yes)
                {
                    // Save and continue closing
                    BtnSaveToPlaylist_Click(null, null);
                }
                else if (result == MessageBoxResult.Cancel)
                {
                    // Cancel close
                    e.Cancel = true;
                }
                // If No, continue closing without saving
            }
        }

        private void VideoEditorWindow_Closed(object? sender, EventArgs e)
        {
            try
            {
                if (_audioAnalyzer != null)
                {
                    _audioAnalyzer.LevelsChanged -= AudioAnalyzer_LevelsChanged;
                    _audioAnalyzer.Dispose();
                    _audioAnalyzer = null;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UI] Error during analyzer disposal: {ex.Message}");
            }
        }

        private void StopAudioCaptureSafely()
        {
            try
            {
                _audioAnalyzer?.StopCapture();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[UI] Error stopping audio capture: {ex.Message}");
            }
        }

        private double GenerateAudioLevel(long ticks, int seed)
        {
            // No longer needed - using real audio from NAudio
            return -100;
        }

        private void SetAudioMeterLevel(System.Windows.Shapes.Rectangle meter, TextBlock levelLabel, float dB)
        {
            if (meter == null || levelLabel == null)
                return;

            // Match the adjacent -60 to 0 dBFS scale.
            double filledPercent = Math.Clamp((dB + 60.0) * (100.0 / 60.0), 0, 100);

            // Use cached meter height instead of traversing visual tree
            double maxMeterHeight = (meter == AudioMeterLeft) ? _meterLeftHeight : _meterRightHeight;
            if (maxMeterHeight <= 0)
                maxMeterHeight = 200; // Fallback

            meter.Height = maxMeterHeight * (filledPercent / 100.0);
            levelLabel.Text = $"{dB:F1}";
        }
    }
}
