using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using OPOP.Core.Interfaces;
using OPOP.Core.Models;

namespace OPOP.Core.Services
{
    /// <summary>
    /// XmlPlaylistParser implements a resilient, heuristic XML importer for many playlist formats
    /// (including common broadcast playout XML variants such as Magic Soft exports).
    /// It attempts to locate per-item nodes and extract file/url, title and duration where available.
    /// </summary>
    public class XmlPlaylistParser : IPlaylistParser
    {
        private static readonly string[] ItemNodeNames = new[] { "item", "clip", "entry", "media", "file", "track" };
        private static readonly string[] PathElementNames = new[] { "path", "url", "src", "file", "location", "filename", "fileName", "FileName" };
        private static readonly string[] TitleElementNames = new[] { "title", "name", "label" };
        private static readonly string[] DurationElementNames = new[] { "duration", "length", "time" };

        public Task<Playlist> ParseAsync(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentNullException(nameof(filePath));
            if (!File.Exists(filePath)) throw new FileNotFoundException("Playlist file not found", filePath);

            var doc = XDocument.Load(filePath);
            var root = doc.Root;
            var playlist = new Playlist { Name = Path.GetFileNameWithoutExtension(filePath) };

            if (root == null) return Task.FromResult(playlist);

            // Try to find item nodes by common names; if none found, try all descendants and heuristically pick those with path-like content
            var items = root.Descendants()
                            .Where(e => ItemNodeNames.Contains(e.Name.LocalName, StringComparer.OrdinalIgnoreCase))
                            .ToList();

            if (!items.Any())
            {
                // fallback: group descendants by parent elements that contain path-like children
                items = root.Descendants()
                            .Where(e => e.Elements().Any(ch => PathElementNames.Contains(ch.Name.LocalName, StringComparer.OrdinalIgnoreCase)))
                            .ToList();
            }

            if (!items.Any())
            {
                // last resort: any element that contains text with a path-like token (e.g., ".mp4", ".m3u8", "rtsp://", "ndi:")
                items = root.Descendants()
                            .Where(e => e.Value != null && (e.Value.Contains(".mp4", StringComparison.OrdinalIgnoreCase)
                                                          || e.Value.Contains(".mov", StringComparison.OrdinalIgnoreCase)
                                                          || e.Value.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
                                                          || e.Value.Contains("rtsp:", StringComparison.OrdinalIgnoreCase)
                                                          || e.Value.Contains("ndi:", StringComparison.OrdinalIgnoreCase)))
                            .ToList();
            }

            string[] StartElementNames = new[] { "start", "start_time", "playstart", "startTime", "time", "scheduled_start" };

            foreach (var node in items)
            {
                try
                {
                    // locate path/url element or attribute
                    string? path = null;

                    // attributes first
                    foreach (var attr in node.Attributes())
                    {
                        if (PathElementNames.Contains(attr.Name.LocalName, StringComparer.OrdinalIgnoreCase))
                        {
                            path = attr.Value.Trim();
                            break;
                        }
                    }

                    if (path == null)
                    {
                        var descendantPath = node.Descendants().FirstOrDefault(d => PathElementNames.Contains(d.Name.LocalName, StringComparer.OrdinalIgnoreCase));
                        if (descendantPath != null) path = descendantPath.Value.Trim();
                    }

                    // also consider direct text content if looks like a path
                    if (path == null)
                    {
                        var text = node.Value?.Trim();
                        if (!string.IsNullOrEmpty(text) && (text.Contains(".mp4", StringComparison.OrdinalIgnoreCase)
                            || text.Contains(".mov", StringComparison.OrdinalIgnoreCase)
                            || text.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
                            || text.Contains("rtsp:", StringComparison.OrdinalIgnoreCase)
                            || text.Contains("ndi:", StringComparison.OrdinalIgnoreCase)))
                        {
                            path = text;
                        }
                    }

                    if (path == null) continue; // skip nodes without path

                    // title
                    string? title = null;
                    var titleElem = node.Descendants().FirstOrDefault(d => TitleElementNames.Contains(d.Name.LocalName, StringComparer.OrdinalIgnoreCase));
                    if (titleElem != null) title = titleElem.Value.Trim();

                    // duration
                    double? duration = null;
                    var durElem = node.Descendants().FirstOrDefault(d => DurationElementNames.Contains(d.Name.LocalName, StringComparer.OrdinalIgnoreCase));
                    if (durElem != null)
                    {
                        if (double.TryParse(durElem.Value.Trim(), out var d)) duration = d;
                    }

                    // attempt to read scheduled start/time
                    DateTime? scheduledStart = null;
                    var startElem = node.Descendants().FirstOrDefault(d => StartElementNames.Contains(d.Name.LocalName, StringComparer.OrdinalIgnoreCase));
                    if (startElem != null)
                    {
                        var txt = startElem.Value.Trim();
                        if (DateTime.TryParse(txt, out var dt)) scheduledStart = dt;
                        else
                        {
                            // try hh:mm format for today
                            if (TimeSpan.TryParse(txt, out var ts))
                            {
                                var today = DateTime.Today.Add(ts);
                                scheduledStart = today;
                            }
                        }
                    }

                    // heuristic: if path contains rtsp or ndi treat as live
                    bool isLive = path.StartsWith("rtsp:", StringComparison.OrdinalIgnoreCase)
                                  || path.StartsWith("ndi:", StringComparison.OrdinalIgnoreCase)
                                  || path.IndexOf("://", StringComparison.OrdinalIgnoreCase) >= 0 && path.EndsWith("/stream", StringComparison.OrdinalIgnoreCase);

                    var item = new PlaylistItem
                    {
                        Id = path,
                        Title = title ?? Path.GetFileName(path),
                        DurationSeconds = duration,
                        IsLive = isLive,
                        ScheduledStart = scheduledStart
                    };
                    playlist.Items.Add(item);
                }
                catch
                {
                    // ignore individual item parse errors but continue
                }
            }

            return Task.FromResult(playlist);
        }
    }
}
