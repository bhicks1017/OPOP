using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OPOP.Core.Services
{
    /// <summary>
    /// Utility for locating missing media files by searching common directories and indexed cache.
    /// Helps recover playlists when files have been moved or network paths are unavailable.
    /// </summary>
    public class FileLocator
    {
        private readonly ConcurrentDictionary<string, string> _filenameCache = new();
        private readonly object _searchPathsLock = new object();
        private List<string> _searchPaths = new();

        public FileLocator()
        {
            InitializeDefaultSearchPaths();
        }

        private void LogToFile(string message)
        {
            try
            {
                var logPath = Path.Combine(Path.GetTempPath(), "OPOP", "file-locator.log");
                var logDir = Path.GetDirectoryName(logPath);
                if (logDir != null && !Directory.Exists(logDir))
                    Directory.CreateDirectory(logDir);

                File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}\n");
            }
            catch { }
        }

        /// <summary>
        /// Add a directory to search when locating missing files.
        /// </summary>
        public void AddSearchPath(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return;

            lock (_searchPathsLock)
            {
                var normalized = Path.GetFullPath(directory);
                if (!_searchPaths.Contains(normalized))
                {
                    _searchPaths.Add(normalized);
                }
            }
        }

        /// <summary>
        /// Clear the search paths list.
        /// </summary>
        public void ClearSearchPaths()
        {
            lock (_searchPathsLock)
            {
                _searchPaths.Clear();
                InitializeDefaultSearchPaths();
            }
        }

        /// <summary>
        /// Try to locate a file. Returns the original path if it exists,
        /// otherwise searches for a file with the same name in registered search paths.
        /// </summary>
        public string? TryLocateFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return null;

            // If the file exists at the original path, use it
            if (File.Exists(filePath))
                return filePath;

            var filename = Path.GetFileName(filePath);
            if (string.IsNullOrWhiteSpace(filename))
                return null;

            LogToFile($"TryLocateFile: Searching for {filename}");

            // Check cache first
            if (_filenameCache.TryGetValue(filename, out var cached) && File.Exists(cached))
            {
                LogToFile($"TryLocateFile: Found in cache: {cached}");
                return cached;
            }

            // Search in registered paths
            List<string> searchPaths;
            lock (_searchPathsLock)
            {
                searchPaths = new List<string>(_searchPaths);
            }

            foreach (var dir in searchPaths)
            {
                try
                {
                    var candidate = Path.Combine(dir, filename);
                    if (File.Exists(candidate))
                    {
                        _filenameCache[filename] = candidate;
                        return candidate;
                    }

                    // Search recursively through all subdirectories
                    var found = Directory.EnumerateFiles(dir, filename, SearchOption.AllDirectories)
                        .FirstOrDefault();

                    if (found != null)
                    {
                        _filenameCache[filename] = found;
                        return found;
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip directories we can't access
                }
                catch (System.IO.IOException)
                {
                    // Skip if drive is disconnected or inaccessible
                }
                catch
                {
                    // Skip other errors
                }
            }

            return null;
        }

        /// <summary>
        /// Asynchronously index a directory tree to build a fast lookup cache.
        /// Useful for pre-building the cache when many files are expected.
        /// </summary>
        public async Task IndexDirectoryAsync(string directory, CancellationToken ct = default)
        {
            if (!Directory.Exists(directory))
                return;

            await Task.Run(() =>
            {
                try
                {
                    var di = new DirectoryInfo(directory);
                    foreach (var file in di.EnumerateFiles("*.*", SearchOption.AllDirectories))
                    {
                        if (ct.IsCancellationRequested)
                            break;

                        _filenameCache.TryAdd(file.Name, file.FullName);
                    }
                }
                catch
                {
                    // Ignore indexing errors
                }
            }, ct);
        }

        private void InitializeDefaultSearchPaths()
        {
            // Add server/network drives in search order:
            // F: commercials and telco
            // G & H: most shows/programs
            // I: programs, movies, boundless
            var driveLetters = new[] { "F", "G", "H", "I" };
            foreach (var letter in driveLetters)
            {
                var drivePath = $"{letter}:\\";
                try
                {
                    if (Directory.Exists(drivePath))
                        _searchPaths.Add(drivePath);
                }
                catch
                {
                    // Drive not available
                }
            }

            // Add common media directories
            var userMusic = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
            if (Directory.Exists(userMusic))
                _searchPaths.Add(userMusic);

            var userVideos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (Directory.Exists(userVideos))
                _searchPaths.Add(userVideos);

            var userDocuments = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (Directory.Exists(userDocuments))
                _searchPaths.Add(userDocuments);

            // Add temp/cache directory
            var tempMediaDir = Path.Combine(Path.GetTempPath(), "OPOP", "Media");
            try { Directory.CreateDirectory(tempMediaDir); } catch { }
            if (Directory.Exists(tempMediaDir))
                _searchPaths.Add(tempMediaDir);
        }
    }
}
