using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using OPOP.Core.Models;

namespace OPOP.Core.Services
{
    public static class MissingMediaLocator
    {
        private static readonly string[] DefaultSearchDirectories =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Path.Combine(Path.GetTempPath(), "OPOP", "Media"),
            Path.Combine(Path.GetTempPath(), "OPOP", "IncomingMedia")
        };

        public static string GetPreferredDisplayName(PlaylistItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.Title))
                return item.Title!;

            var filename = Path.GetFileNameWithoutExtension(item.Id);
            return string.IsNullOrWhiteSpace(filename) ? item.Id : filename;
        }

        public static string? TryAutoLocateFile(PlaylistItem item)
        {
            foreach (var dir in DefaultSearchDirectories)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                        continue;

                    var exactFileName = GetExactFileName(item.Id);
                    if (!string.IsNullOrWhiteSpace(exactFileName))
                    {
                        var candidate = Path.Combine(dir, exactFileName);
                        if (File.Exists(candidate))
                            return candidate;
                    }

                    foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    {
                        if (IsPotentialMatch(file, item))
                            return file;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                }
                catch (IOException)
                {
                }
            }

            return null;
        }

        public static Dictionary<string, string> FindMatches(string folder, IEnumerable<PlaylistItem> items)
        {
            var pending = items
                .Where(item => !item.IsLive && !string.IsNullOrWhiteSpace(item.Id))
                .Select(item => new PendingMatch(item))
                .Where(p => p.SearchTokens.Count > 0)
                .ToList();

            var matches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (pending.Count == 0 || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return matches;

            var directories = new Stack<string>();
            directories.Push(folder);

            while (directories.Count > 0 && matches.Count < pending.Count)
            {
                var directory = directories.Pop();

                try
                {
                    foreach (var file in Directory.EnumerateFiles(directory))
                    {
                        var filename = Path.GetFileName(file);
                        var filenameWithoutExtension = Path.GetFileNameWithoutExtension(file);
                        var normalizedFileName = NormalizeName(filename);
                        var normalizedBaseName = NormalizeName(filenameWithoutExtension);

                        foreach (var pendingItem in pending)
                        {
                            if (matches.ContainsKey(pendingItem.Item.Id))
                                continue;

                            if (pendingItem.ExactFileNames.Contains(filename) ||
                                pendingItem.SearchTokens.Contains(normalizedFileName) ||
                                pendingItem.SearchTokens.Contains(normalizedBaseName))
                            {
                                matches[pendingItem.Item.Id] = file;
                            }
                        }
                    }

                    foreach (var subdirectory in Directory.EnumerateDirectories(directory))
                    {
                        directories.Push(subdirectory);
                    }
                }
                catch (UnauthorizedAccessException)
                {
                }
                catch (IOException)
                {
                }
            }

            return matches;
        }

        private static bool IsPotentialMatch(string filePath, PlaylistItem item)
        {
            var filename = Path.GetFileName(filePath);
            var filenameWithoutExtension = Path.GetFileNameWithoutExtension(filePath);
            var searchTokens = BuildSearchTokens(item.Id, item.Title);
            var exactFileNames = BuildExactFileNames(item.Id, item.Title);

            return exactFileNames.Contains(filename) ||
                   searchTokens.Contains(NormalizeName(filename)) ||
                   searchTokens.Contains(NormalizeName(filenameWithoutExtension));
        }

        private static string? GetExactFileName(string? originalPath)
        {
            var fileName = Path.GetFileName(originalPath);
            return string.IsNullOrWhiteSpace(fileName) ? null : fileName;
        }

        private static HashSet<string> BuildExactFileNames(string? originalPath, string? title)
        {
            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var fileName = Path.GetFileName(originalPath);
            if (!string.IsNullOrWhiteSpace(fileName))
                values.Add(fileName);

            if (!string.IsNullOrWhiteSpace(title))
            {
                var trimmed = title.Trim();
                if (Path.HasExtension(trimmed))
                    values.Add(trimmed);
            }

            return values;
        }

        private static HashSet<string> BuildSearchTokens(string? originalPath, string? title)
        {
            var values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            AddToken(values, title);

            var fileName = Path.GetFileName(originalPath);
            var fileBaseName = Path.GetFileNameWithoutExtension(originalPath);
            if (!LooksLikeOpaqueName(fileBaseName))
                AddToken(values, fileBaseName);
            AddToken(values, fileName);

            return values;
        }

        private static void AddToken(HashSet<string> values, string? value)
        {
            var normalized = NormalizeName(value);
            if (!string.IsNullOrWhiteSpace(normalized))
                values.Add(normalized);
        }

        private static string NormalizeName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            var withoutExtension = Path.HasExtension(value) ? Path.GetFileNameWithoutExtension(value) : value;
            var filtered = new string(withoutExtension
                .Trim()
                .ToLowerInvariant()
                .Where(char.IsLetterOrDigit)
                .ToArray());
            return filtered;
        }

        private static bool LooksLikeOpaqueName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length < 12)
                return false;

            int digitCount = value.Count(char.IsDigit);
            int letterCount = value.Count(char.IsLetter);
            return digitCount >= Math.Max(6, letterCount) && !value.Contains(' ');
        }

        private sealed class PendingMatch
        {
            public PendingMatch(PlaylistItem item)
            {
                Item = item;
                SearchTokens = BuildSearchTokens(item.Id, item.Title);
                ExactFileNames = BuildExactFileNames(item.Id, item.Title);
            }

            public PlaylistItem Item { get; }
            public HashSet<string> SearchTokens { get; }
            public HashSet<string> ExactFileNames { get; }
        }
    }
}
