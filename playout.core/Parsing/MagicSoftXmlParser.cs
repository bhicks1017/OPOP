using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using OPOP.Core.Models;

namespace OPOP.Core.Parsing
{
    public static class MagicSoftXmlParser
    {
        /// <summary>
        /// Loads a MagicSoft .ch1_xml playlist and converts it to an OPOP Playlist.
        /// Supports multiple MagicSoft XML schema versions and variations.
        /// </summary>
        public static Playlist LoadFromMagicSoft(string filePath)
        {
            XDocument doc;
            try
            {
                doc = XDocument.Load(filePath);
            }
            catch (Exception ex)
            {
                throw new Exception($"Unable to parse MagicSoft XML file '{filePath}': {ex.Message}. " +
                    "Verify the file is well-formed XML and not corrupted/truncated.", ex);
            }

            var root = doc.Root;

            if (root == null)
                throw new Exception($"Invalid MagicSoft XML in '{filePath}': Missing root element.");

            var playlist = new Playlist
            {
                Name = System.IO.Path.GetFileNameWithoutExtension(filePath)
            };

            // Try multiple MagicSoft schema variations:
            // 1. Direct <item> children (MagicSoft v1)
            // 2. <item> anywhere in tree (MagicSoft v2+)
            // 3. <clip> elements (alternative naming)
            // 4. <video> elements (another variant)
            // 5. Items inside <channel> or <chanel> (typo in some versions)
            // 6. Items inside <group> or <group_list>

            var itemElements = FindItems(root);

            foreach (var itemElem in itemElements)
            {
                var playlistItem = ParseItem(itemElem);
                if (playlistItem != null)
                {
                    playlist.Items.Add(playlistItem);
                }
            }

            if (playlist.Items.Count == 0)
            {
                throw new Exception($"No playlist items found in '{filePath}'. Root element was '{root.Name.LocalName}'. " +
                    "Checked for: item/clip/video/media/asset elements and PlaylistDB rows (case/namespace-insensitive), including channel/group/playlist containers. " +
                    "This MagicSoft file may use an unsupported schema/version.");
            }

            return playlist;
        }

        private static IEnumerable<XElement> FindItems(XElement root)
        {
            var items = new List<XElement>();

            // Namespace/case-insensitive matching by LocalName.
            bool IsNamed(XElement e, string name) =>
                string.Equals(e.Name.LocalName, name, StringComparison.OrdinalIgnoreCase);

            // Strategy 1-4: Common item element names anywhere in document.
            items.AddRange(root.Descendants().Where(e =>
                IsNamed(e, "item") ||
                IsNamed(e, "clip") ||
                IsNamed(e, "video") ||
                IsNamed(e, "media") ||
                IsNamed(e, "asset")));

            // Strategy 5-6: Items nested in known container types.
            var containers = root.Descendants().Where(e =>
                IsNamed(e, "channel") ||
                IsNamed(e, "chanel") ||
                IsNamed(e, "track") ||
                IsNamed(e, "group") ||
                IsNamed(e, "group_list") ||
                IsNamed(e, "playlist"));

            foreach (var container in containers)
            {
                items.AddRange(container.Elements().Where(e =>
                    IsNamed(e, "item") ||
                    IsNamed(e, "clip") ||
                    IsNamed(e, "video") ||
                    IsNamed(e, "media") ||
                    IsNamed(e, "asset")));
            }

            // Strategy 7: MagicSoft DataSet rows in <PlaylistDB>.
            items.AddRange(root.Descendants().Where(e => IsNamed(e, "PlaylistDB")));

            // Return deduplicated list (remove duplicates by comparing element identity)
            return items.Distinct(new XElementComparer());
        }

        private static PlaylistItem? ParseItem(XElement itemElem)
        {
            try
            {
                string? GetChildValue(XElement parent, params string[] names)
                {
                    foreach (var child in parent.Elements())
                    {
                        foreach (var name in names)
                        {
                            if (string.Equals(child.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
                            {
                                var value = child.Value?.Trim();
                                if (!string.IsNullOrWhiteSpace(value))
                                    return value;
                            }
                        }
                    }

                    return null;
                }

                string? GetAttributeValue(XElement parent, params string[] names)
                {
                    foreach (var attr in parent.Attributes())
                    {
                        foreach (var name in names)
                        {
                            if (string.Equals(attr.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
                            {
                                var value = attr.Value?.Trim();
                                if (!string.IsNullOrWhiteSpace(value))
                                    return value;
                            }
                        }
                    }

                    return null;
                }

                // Try common title names, including MagicSoft Dataset variants.
                var title = GetAttributeValue(itemElem, "title", "name")
                    ?? GetChildValue(itemElem, "title", "name", "TITLE", "EVENT_NAME", "ITEM_NAME");

                // Try common path/file names, including MagicSoft Dataset variants.
                var path = GetAttributeValue(itemElem, "path", "file", "filepath", "source", "src")
                    ?? GetChildValue(itemElem, "path", "file", "filepath", "source", "src", "CLIP_PATH", "MEDIA_PATH", "FILE_PATH");

                var itemType = GetChildValue(itemElem, "ITEM_TYPE");

                // Ignore grouping/folder rows that don't represent playable clips.
                if (!string.IsNullOrWhiteSpace(itemType) &&
                    (itemType.Equals("group", StringComparison.OrdinalIgnoreCase)
                    || itemType.Equals("folder", StringComparison.OrdinalIgnoreCase)
                    || itemType.Equals("container", StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }

                // If no meaningful title and path, skip
                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(path))
                    return null;

                var normalizedPath = (path ?? string.Empty).Trim();
                var resolvedTitle = !string.IsNullOrWhiteSpace(title)
                    ? title.Trim()
                    : System.IO.Path.GetFileNameWithoutExtension(normalizedPath);

                var playlistItem = new PlaylistItem
                {
                    Title = resolvedTitle,
                    Id = !string.IsNullOrWhiteSpace(normalizedPath) ? normalizedPath : Guid.NewGuid().ToString()
                };

                static bool TryParseMagicTimecodeSeconds(string raw, out double seconds)
                {
                    seconds = 0;
                    if (string.IsNullOrWhiteSpace(raw))
                        return false;

                    // MagicSoft .ch1_xml commonly uses colon/semicolon-delimited marker
                    // formats that represent minute/second/frame-style values rather than
                    // TimeSpan "hours:minutes:seconds". Parse these first so values like
                    // "23:48:50" are treated as ~23m48.50s, not 23h48m50s.
                    var normalized = raw.Trim().Replace(';', ':');
                    var parts = normalized.Split(':');
                    if (parts.Length != 3 && parts.Length != 4)
                        return false;

                    if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p0) ||
                        !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p1) ||
                        !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p2))
                    {
                        return false;
                    }

                    // Use centisecond precision for the trailing field. This matches
                    // observed .ch1_xml values and avoids inflating durations into hours.
                    var fraction = Math.Max(0, p2) / 100d;

                    if (parts.Length == 3)
                    {
                        seconds = Math.Max(0, p0) * 60d + Math.Max(0, p1) + fraction;
                        return true;
                    }

                    if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p3))
                        return false;

                    var fraction4 = Math.Max(0, p3) / 100d;
                    seconds = Math.Max(0, p0) * 3600d + Math.Max(0, p1) * 60d + Math.Max(0, p2) + fraction4;
                    return true;
                }

                static double? ParseMarkerSeconds(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        return null;

                    var trimmed = raw.Trim();

                    if (double.TryParse(trimmed, NumberStyles.Any, CultureInfo.InvariantCulture, out var numeric))
                    {
                        // MagicSoft marker fields are typically milliseconds.
                        if (numeric > 10000)
                            numeric /= 1000d;
                        return Math.Max(0, numeric);
                    }

                    if (TryParseMagicTimecodeSeconds(trimmed, out var tcSeconds))
                        return tcSeconds;

                    if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out var tsInv))
                        return Math.Max(0, tsInv.TotalSeconds);

                    if (TimeSpan.TryParse(trimmed, CultureInfo.CurrentCulture, out var tsCur))
                        return Math.Max(0, tsCur.TotalSeconds);

                    return null;
                }

                static TimeSpan? ParseWallClockTime(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        return null;

                    var trimmed = raw.Trim();

                    if (TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out var tsInv))
                        return tsInv;

                    if (TimeSpan.TryParse(trimmed, CultureInfo.CurrentCulture, out var tsCur))
                        return tsCur;

                    if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dtInv))
                        return dtInv.TimeOfDay;

                    if (DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var dtCur))
                        return dtCur.TimeOfDay;

                    return null;
                }

                static DateTime? ParseScheduledDate(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        return null;

                    var trimmed = raw.Trim();
                    if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dtInv))
                        return dtInv.Date;

                    if (DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var dtCur))
                        return dtCur.Date;

                    return null;
                }

                static DateTime? ParseScheduledDateTime(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw))
                        return null;

                    var trimmed = raw.Trim();
                    if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dtInv))
                        return dtInv;

                    if (DateTime.TryParse(trimmed, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var dtCur))
                        return dtCur;

                    return null;
                }

                var markInStr = GetAttributeValue(itemElem, "mark_in", "inpoint", "trimin")
                    ?? GetChildValue(itemElem, "MARK_IN", "mark_in", "InPoint", "IN_POINT", "TRIM_IN");
                var markOutStr = GetAttributeValue(itemElem, "mark_out", "outpoint", "trimout")
                    ?? GetChildValue(itemElem, "MARK_OUT", "mark_out", "OutPoint", "OUT_POINT", "TRIM_OUT");

                var markInSec = ParseMarkerSeconds(markInStr);
                var markOutSec = ParseMarkerSeconds(markOutStr);

                if (markInSec.HasValue)
                    playlistItem.InPointSeconds = markInSec.Value;

                if (markOutSec.HasValue)
                    playlistItem.OutPointSeconds = markOutSec.Value;

                if (playlistItem.InPointSeconds.HasValue && playlistItem.OutPointSeconds.HasValue &&
                    playlistItem.OutPointSeconds.Value <= playlistItem.InPointSeconds.Value)
                {
                    playlistItem.OutPointSeconds = null;
                }

                // If explicit trim markers are valid, they are authoritative for segment duration.
                if (playlistItem.InPointSeconds.HasValue && playlistItem.OutPointSeconds.HasValue)
                {
                    var segmentDuration = playlistItem.OutPointSeconds.Value - playlistItem.InPointSeconds.Value;
                    if (segmentDuration > 0)
                    {
                        playlistItem.DurationSeconds = segmentDuration;
                    }
                }

                // Try common duration names and MagicSoft time fields.
                var durationStr = GetAttributeValue(itemElem, "duration", "length", "time")
                    ?? GetChildValue(itemElem, "duration", "length", "time", "TOTAL_DURATION");

                if (!playlistItem.DurationSeconds.HasValue)
                {
                    if (double.TryParse(durationStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var duration))
                    {
                        // MagicSoft durations are often stored in milliseconds.
                        if (duration > 10000)
                        {
                            duration /= 1000d;
                        }

                        playlistItem.DurationSeconds = duration;
                    }
                    else if (ParseMarkerSeconds(durationStr) is double parsedDuration)
                    {
                        playlistItem.DurationSeconds = parsedDuration;
                    }
                    else if (playlistItem.InPointSeconds.HasValue && playlistItem.OutPointSeconds.HasValue)
                    {
                        var computedDuration = playlistItem.OutPointSeconds.Value - playlistItem.InPointSeconds.Value;
                        if (computedDuration > 0)
                            playlistItem.DurationSeconds = computedDuration;
                    }
                }

                // Try common MagicSoft schedule/date/time fields.
                var scheduledDateTimeStr = GetAttributeValue(itemElem, "scheduled_start", "start", "starttime", "play_at")
                    ?? GetChildValue(itemElem,
                        "scheduled_start", "SCHEDULED_START",
                        "start", "START",
                        "starttime", "START_TIME",
                        "play_at", "PLAY_AT",
                        "estimated_play", "ESTIMATED_PLAY",
                        "scheduled", "SCHEDULED");

                var scheduledDateStr = GetAttributeValue(itemElem, "date", "play_date", "schedule_date")
                    ?? GetChildValue(itemElem,
                        "date", "DATE",
                        "play_date", "PLAY_DATE",
                        "air_date", "AIR_DATE",
                        "schedule_date", "SCHEDULE_DATE");

                var scheduledTimeStr = GetAttributeValue(itemElem, "time", "play_time", "schedule_time")
                    ?? GetChildValue(itemElem,
                        "time", "TIME",
                        "play_time", "PLAY_TIME",
                        "air_time", "AIR_TIME",
                        "schedule_time", "SCHEDULE_TIME",
                        "estimated_play", "ESTIMATED_PLAY",
                        "scheduled", "SCHEDULED");

                var scheduledAt = ParseScheduledDateTime(scheduledDateTimeStr);
                if (scheduledAt.HasValue)
                {
                    playlistItem.ScheduledStart = scheduledAt.Value;
                    playlistItem.PlayTime = null;
                }
                else
                {
                    var scheduledDate = ParseScheduledDate(scheduledDateStr);
                    var scheduledTime = ParseWallClockTime(scheduledTimeStr);

                    if (scheduledDate.HasValue && scheduledTime.HasValue)
                    {
                        playlistItem.ScheduledStart = scheduledDate.Value.Date + scheduledTime.Value;
                        playlistItem.PlayTime = null;
                    }
                    else if (scheduledTime.HasValue)
                    {
                        // Time-only schedules are common in imported .ch1_xml playlists.
                        // Keep as PlayTime so OPOP can evaluate against today's wall clock.
                        playlistItem.PlayTime = scheduledTime.Value;
                    }
                }

                // Try isLive attribute/element
                var isLiveStr = GetAttributeValue(itemElem, "isLive", "live")
                    ?? GetChildValue(itemElem, "isLive", "live");

                if (bool.TryParse(isLiveStr, out var isLive))
                {
                    playlistItem.IsLive = isLive;
                }

                return playlistItem;
            }
            catch
            {
                return null; // Skip malformed items
            }
        }

        /// <summary>
        /// Compares XElements by object identity to deduplicate.
        /// </summary>
        private class XElementComparer : IEqualityComparer<XElement>
        {
            public bool Equals(XElement? x, XElement? y) => ReferenceEquals(x, y);
            public int GetHashCode(XElement obj) => obj.GetHashCode();
        }
    }
}
