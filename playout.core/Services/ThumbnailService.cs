using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace OPOP.Core.Services
{
    /// <summary>
    /// Generates and caches small preview thumbnails for media files using ffmpeg.
    /// Thumbnails are cached on disk keyed by source path + last-write-time so they
    /// are regenerated automatically if the source file changes.
    /// </summary>
    public static class ThumbnailService
    {
        private static readonly string CacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OPOP", "ThumbnailCache");

        /// <summary>
        /// Returns the cached thumbnail path for the given media file if it already exists,
        /// without generating one. Returns null if no cached thumbnail is present.
        /// </summary>
        public static string? GetCachedThumbnailPath(string sourcePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                    return null;

                var cachePath = BuildCachePath(sourcePath);
                return File.Exists(cachePath) ? cachePath : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Generates (if needed) and returns the thumbnail path for the given media file.
        /// Safe to call repeatedly; will reuse the cached copy when the source is unchanged.
        /// </summary>
        public static async Task<string?> GetOrCreateThumbnailAsync(string sourcePath)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                    return null;

                var cachePath = BuildCachePath(sourcePath);
                if (File.Exists(cachePath))
                    return cachePath;

                var ffmpegPath = FFmpegVideoEditor.FindFFmpegExecutable();
                if (string.IsNullOrEmpty(ffmpegPath))
                    return null;

                Directory.CreateDirectory(CacheDir);

                var tempPath = cachePath + ".tmp";
                var args = $"-y -ss 00:00:01 -i \"{sourcePath}\" -frames:v 1 -vf \"scale=160:-1\" \"{tempPath}\"";

                var psi = new ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var proc = Process.Start(psi);
                if (proc == null)
                    return null;

                var waitTask = proc.WaitForExitAsync();
                var completed = await Task.WhenAny(waitTask, Task.Delay(TimeSpan.FromSeconds(10)));
                if (completed != waitTask)
                {
                    try { proc.Kill(true); } catch { /* best effort */ }
                    return null;
                }

                if (!File.Exists(tempPath))
                    return null;

                File.Move(tempPath, cachePath, overwrite: true);
                return cachePath;
            }
            catch
            {
                return null;
            }
        }

        private static string BuildCachePath(string sourcePath)
        {
            string key;
            try
            {
                var lastWrite = File.GetLastWriteTimeUtc(sourcePath).Ticks;
                key = $"{sourcePath}|{lastWrite}";
            }
            catch
            {
                key = sourcePath;
            }

            using var sha = SHA256.Create();
            var hashBytes = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
            var hash = Convert.ToHexString(hashBytes);
            return Path.Combine(CacheDir, hash + ".jpg");
        }
    }
}
