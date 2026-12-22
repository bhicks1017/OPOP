using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OPOP.Core.Models
{
    public class PlaylistItem : INotifyPropertyChanged
    {
        private string _id = string.Empty;
        private string _itemId = Guid.NewGuid().ToString();
        private string? _title;
        private double? _durationSeconds;
        private DateTime? _scheduledStart;
        private bool _isLive;
        private string? _liveSourceId;
        private string? _overlayImage;
        private string? _groupId;
        private bool _repeat;
        private bool _skip;
        private bool _needsReview;
        private string? _reviewNote;
        private DayOfWeekFlags _daysOfWeek;
        private TimeSpan? _playTime;
        private double? _inPointSeconds;
        private double? _outPointSeconds;
        private int? _videoSourceWidth;
        private int? _videoSourceHeight;
        private int? _cropX;
        private int? _cropY;
        private int? _cropWidth;
        private int? _cropHeight;
        private int? _outputWidth;
        private int? _outputHeight;
        private DateTime? _actualPlayedAt;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// Unique id for the item (could be file path or stream id)
        /// </summary>
        public string Id
        {
            get => _id;
            set => SetField(ref _id, value);
        }

        /// <summary>
        /// Stable unique identifier for this item, independent of its file path (Id).
        /// Used by ClipGroup.ItemIds and other linkage that must survive file relocation.
        /// </summary>
        public string ItemId
        {
            get => _itemId;
            set => SetField(ref _itemId, value);
        }

        /// <summary>
        /// Human friendly title
        /// </summary>
        public string? Title
        {
            get => _title;
            set => SetField(ref _title, value);
        }

        /// <summary>
        /// Duration in seconds (nullable for live sources)
        /// </summary>
        public double? DurationSeconds
        {
            get => _durationSeconds;
            set
            {
                if (SetField(ref _durationSeconds, value))
                {
                    OnPropertyChanged(nameof(DurationDisplay));
                }
            }
        }

        public int? VideoSourceWidth
        {
            get => _videoSourceWidth;
            set => SetField(ref _videoSourceWidth, value);
        }

        public int? VideoSourceHeight
        {
            get => _videoSourceHeight;
            set => SetField(ref _videoSourceHeight, value);
        }

        public int? CropX
        {
            get => _cropX;
            set => SetField(ref _cropX, value);
        }

        public int? CropY
        {
            get => _cropY;
            set => SetField(ref _cropY, value);
        }

        public int? CropWidth
        {
            get => _cropWidth;
            set => SetField(ref _cropWidth, value);
        }

        public int? CropHeight
        {
            get => _cropHeight;
            set => SetField(ref _cropHeight, value);
        }

        public int? OutputWidth
        {
            get => _outputWidth;
            set => SetField(ref _outputWidth, value);
        }

        public int? OutputHeight
        {
            get => _outputHeight;
            set => SetField(ref _outputHeight, value);
        }

        /// <summary>
        /// Scheduled start time for this clip (optional). Used by scheduler and when importing playlists with timings.
        /// </summary>
        public DateTime? ScheduledStart
        {
            get => _scheduledStart;
            set
            {
                if (SetField(ref _scheduledStart, value))
                {
                    OnPropertyChanged(nameof(ScheduledDisplay));
                    OnPropertyChanged(nameof(EstimatedPlayDisplay));
                }
            }
        }

        /// <summary>
        /// Flag whether this item is a live source (NDI/RTSP) vs file
        /// </summary>
        public bool IsLive
        {
            get => _isLive;
            set => SetField(ref _isLive, value);
        }

        /// <summary>
        /// Id of the LiveInput this item is bound to (when IsLive is true)
        /// </summary>
        public string? LiveSourceId
        {
            get => _liveSourceId;
            set => SetField(ref _liveSourceId, value);
        }

        /// <summary>
        /// Optional path to overlay image for this item
        /// </summary>
        public string? OverlayImage
        {
            get => _overlayImage;
            set => SetField(ref _overlayImage, value);
        }

        /// <summary>
        /// Group id this item belongs to (optional)
        /// </summary>
        public string? GroupId
        {
            get => _groupId;
            set => SetField(ref _groupId, value);
        }

        /// <summary>
        /// Overlays applied specifically to this clip (logo, rating), order by ZIndex
        /// </summary>
        public List<Overlay> Overlays { get; set; } = new List<Overlay>();

        /// <summary>
        /// If true the clip should repeat according to its schedule
        /// </summary>
        public bool Repeat
        {
            get => _repeat;
            set => SetField(ref _repeat, value);
        }

        /// <summary>
        /// If true the clip will be skipped by the scheduler
        /// </summary>
        public bool Skip
        {
            get => _skip;
            set
            {
                if (SetField(ref _skip, value))
                {
                    OnPropertyChanged(nameof(EstimatedPlayDisplay));
                }
            }
        }

        /// <summary>
        /// Set when this item was silently skipped/could not play during unattended
        /// operation (e.g. missing file during auto-advance) so the operator can find
        /// and fix it later instead of it going unnoticed.
        /// </summary>
        public bool NeedsReview
        {
            get => _needsReview;
            set => SetField(ref _needsReview, value);
        }

        /// <summary>
        /// Short human-readable reason NeedsReview was set (e.g. "Missing file during auto-advance").
        /// </summary>
        public string? ReviewNote
        {
            get => _reviewNote;
            set => SetField(ref _reviewNote, value);
        }

        /// <summary>
        /// Days of week mask for scheduled playback (optional)
        /// </summary>
        public DayOfWeekFlags DaysOfWeek
        {
            get => _daysOfWeek;
            set
            {
                if (SetField(ref _daysOfWeek, value))
                {
                    OnPropertyChanged(nameof(ScheduledDisplay));
                    OnPropertyChanged(nameof(EstimatedPlayDisplay));
                }
            }
        }

        /// <summary>
        /// Preferred play time (time of day) for scheduled playback (optional)
        /// </summary>
        public TimeSpan? PlayTime
        {
            get => _playTime;
            set
            {
                if (SetField(ref _playTime, value))
                {
                    OnPropertyChanged(nameof(ScheduledDisplay));
                    OnPropertyChanged(nameof(EstimatedPlayDisplay));
                }
            }
        }

        /// <summary>
        /// Optional non-destructive trim IN point in seconds.
        /// </summary>
        public double? InPointSeconds
        {
            get => _inPointSeconds;
            set
            {
                if (SetField(ref _inPointSeconds, value))
                {
                    OnPropertyChanged(nameof(TrimDisplay));
                }
            }
        }

        /// <summary>
        /// Optional non-destructive trim OUT point in seconds.
        /// </summary>
        public double? OutPointSeconds
        {
            get => _outPointSeconds;
            set
            {
                if (SetField(ref _outPointSeconds, value))
                {
                    OnPropertyChanged(nameof(TrimDisplay));
                }
            }
        }

        /// <summary>
        /// Display string showing the IN/OUT trim points, e.g. "0:01:48 - 0:05:00", or empty if untrimmed.
        /// </summary>
        public string TrimDisplay
        {
            get
            {
                if (!InPointSeconds.HasValue && !OutPointSeconds.HasValue)
                    return string.Empty;

                static string Fmt(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"h\:mm\:ss");

                var inText = Fmt(InPointSeconds ?? 0);
                var outText = OutPointSeconds.HasValue ? Fmt(OutPointSeconds.Value) : "end";
                return $"{inText} - {outText}";
            }
        }

        /// <summary>
        /// Actual wall-clock time this item last started playing (set at runtime by the Client; not persisted as scheduling intent).
        /// </summary>
        public DateTime? ActualPlayedAt
        {
            get => _actualPlayedAt;
            set
            {
                if (SetField(ref _actualPlayedAt, value))
                {
                    OnPropertyChanged(nameof(PlayedAtDisplay));
                }
            }
        }

        /// <summary>
        /// Display string for the actual time this item played, or empty if it has not played yet.
        /// </summary>
        public string PlayedAtDisplay => ActualPlayedAt.HasValue ? ActualPlayedAt.Value.ToString("ddd HH:mm:ss") : string.Empty;

        public string DurationDisplay
        {
            get
            {
                if (!DurationSeconds.HasValue || DurationSeconds.Value < 0)
                    return string.Empty;

                return TimeSpan.FromSeconds(DurationSeconds.Value).ToString(@"hh\:mm\:ss");
            }
        }

        public string ScheduledDisplay
        {
            get
            {
                if (ScheduledStart.HasValue)
                    return ScheduledStart.Value.ToString("yyyy-MM-dd HH:mm:ss");

                if (PlayTime.HasValue)
                {
                    var days = DaysOfWeek == DayOfWeekFlags.None ? "All" : DaysOfWeek.ToString();
                    return $"{days} @ {PlayTime.Value:hh\\:mm\\:ss}";
                }

                return string.Empty;
            }
        }

        public string EstimatedPlayDisplay
        {
            get
            {
                if (Skip)
                    return "Skipped";

                if (ScheduledStart.HasValue)
                {
                    var dt = ScheduledStart.Value;
                    return dt < DateTime.Now
                        ? $"{dt:ddd HH:mm:ss} (past)"
                        : dt.ToString("ddd HH:mm:ss");
                }

                var next = GetNextScheduledOccurrence(DateTime.Now);
                return next.HasValue ? next.Value.ToString("ddd HH:mm:ss") : string.Empty;
            }
        }

        public DateTime? GetNextScheduledOccurrence(DateTime now)
        {
            DateTime? next = null;

            if (ScheduledStart.HasValue)
            {
                next = ScheduledStart.Value;
            }

            if (PlayTime.HasValue)
            {
                for (int i = 0; i < 7; i++)
                {
                    var day = now.Date.AddDays(i);
                    if (!IsScheduledDay(day.DayOfWeek))
                        continue;

                    var candidate = day + PlayTime.Value;
                    if (candidate >= now && (!next.HasValue || candidate < next.Value))
                    {
                        next = candidate;
                    }
                }
            }

            return next;
        }

        private bool IsScheduledDay(DayOfWeek day)
        {
            if (DaysOfWeek == DayOfWeekFlags.None || DaysOfWeek == DayOfWeekFlags.All)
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

            return (DaysOfWeek & dayFlag) != 0;
        }

        public override string ToString() => Title ?? "[No Title]";

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (Equals(field, value))
                return false;

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }
}
