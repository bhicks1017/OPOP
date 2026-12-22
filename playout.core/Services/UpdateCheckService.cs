using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace OPOP.Core.Services;

/// <summary>
/// Service for checking GitHub Releases RSS feed for application updates.
/// Manages version comparison, check throttling (once per month), and user preferences.
/// </summary>
public class UpdateCheckService
{
    private readonly string _appDataPath;
    private readonly string _settingsPath;
    private readonly HttpClient _httpClient;
    private readonly string _githubRssUrl;
    private const int MonthsToThrottle = 1;

    public UpdateCheckService(string githubRepository, string appName = "OPOP")
    {
        _githubRssUrl = $"https://github.com/{githubRepository}/releases.atom";
        _appDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), appName);
        _settingsPath = Path.Combine(_appDataPath, "update_settings.json");
        _httpClient = new HttpClient();
        _httpClient.Timeout = TimeSpan.FromSeconds(10);

        // Ensure app data directory exists
        if (!Directory.Exists(_appDataPath))
        {
            Directory.CreateDirectory(_appDataPath);
        }
    }

    /// <summary>
    /// Gets the current application version from assembly.
    /// </summary>
    public static string GetCurrentVersion()
    {
        var version = Assembly.GetExecutingAssembly().GetName().Version;
        return version?.ToString() ?? "0.0.0.0";
    }

    /// <summary>
    /// Checks if an update is available. Respects the one-month throttle.
    /// </summary>
    public async Task<ReleaseInfo?> CheckForUpdateAsync(bool forceCheck = false)
    {
        try
        {
            var settings = LoadSettings();

            // Check throttle: skip if last check was within the configured period
            if (!forceCheck && settings.LastCheckTime.HasValue)
            {
                var timeSinceLastCheck = DateTime.UtcNow - settings.LastCheckTime.Value;
                if (timeSinceLastCheck.TotalDays < 30)
                {
                    return null; // Throttled; don't check yet
                }
            }

            // Fetch latest release from RSS feed
            var releaseInfo = await FetchLatestReleaseAsync();
            if (releaseInfo == null)
            {
                return null;
            }

            // Update last check time
            settings.LastCheckTime = DateTime.UtcNow;
            SaveSettings(settings);

            // Compare versions
            var currentVersion = GetCurrentVersion();
            if (IsNewerVersion(releaseInfo.Version, currentVersion))
            {
                return releaseInfo;
            }

            return null; // No new update available
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"UpdateCheckService error: {ex.Message}");
            return null; // Silently fail; don't interrupt user
        }
    }

    /// <summary>
    /// Fetches the latest release from the GitHub RSS feed.
    /// </summary>
    private async Task<ReleaseInfo?> FetchLatestReleaseAsync()
    {
        try
        {
            var response = await _httpClient.GetAsync(_githubRssUrl);
            response.EnsureSuccessStatusCode();

            var xmlContent = await response.Content.ReadAsStringAsync();
            var doc = XDocument.Parse(xmlContent);

            // Parse the Atom feed
            // Atom namespace: http://www.w3.org/2005/Atom
            var ns = XNamespace.Get("http://www.w3.org/2005/Atom");
            var firstEntry = doc.Root?.Element(ns + "entry");

            if (firstEntry == null)
            {
                return null;
            }

            var title = firstEntry.Element(ns + "title")?.Value ?? "";
            var link = firstEntry.Element(ns + "link")?.Attribute("href")?.Value ?? "";
            var published = firstEntry.Element(ns + "published")?.Value ?? "";
            var summary = firstEntry.Element(ns + "summary")?.Value ?? "";

            // Extract version from title (typically "v1.5.0" or "Release 1.5.0")
            var version = ExtractVersionFromTitle(title);

            if (string.IsNullOrEmpty(version))
            {
                return null;
            }

            return new ReleaseInfo
            {
                Version = version,
                Title = title,
                ReleaseUrl = link,
                PublishedDate = DateTime.Parse(published),
                ReleaseNotes = summary
            };
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to fetch latest release: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Extracts semantic version from release title (e.g., "v1.5.0" -> "1.5.0").
    /// </summary>
    private static string ExtractVersionFromTitle(string title)
    {
        // Remove common prefixes and extract version numbers
        var cleaned = title.Replace("v", "").Replace("release", "", StringComparison.OrdinalIgnoreCase).Trim();

        // Extract version pattern (e.g., "1.5.0" or "1.5.0-beta")
        var versionMatch = System.Text.RegularExpressions.Regex.Match(cleaned, @"^(\d+\.\d+\.\d+(?:\.\d+)?(?:-\w+)?)");
        return versionMatch.Success ? versionMatch.Groups[1].Value : "";
    }

    /// <summary>
    /// Compares two version strings and returns true if newVersion is greater than currentVersion.
    /// </summary>
    private static bool IsNewerVersion(string newVersion, string currentVersion)
    {
        try
        {
            var newVer = NormalizeVersion(newVersion);
            var currentVer = NormalizeVersion(currentVersion);
            return new Version(newVer) > new Version(currentVer);
        }
        catch
        {
            // If parsing fails, assume no update
            return false;
        }
    }

    /// <summary>
    /// Normalizes version strings to a comparable format (e.g., "1.5" -> "1.5.0.0").
    /// </summary>
    private static string NormalizeVersion(string version)
    {
        // Remove pre-release tags for comparison
        var basePart = version.Split('-', '+')[0];
        var parts = basePart.Split('.');

        // Ensure we have 4 parts for Version comparison
        while (parts.Length < 4)
        {
            basePart += ".0";
            parts = basePart.Split('.');
        }

        return string.Join(".", parts[..4]); // Take first 4 parts
    }

    /// <summary>
    /// Gets the update check settings (last check time, enabled flag, etc.).
    /// </summary>
    private UpdateCheckSettings LoadSettings()
    {
        if (!File.Exists(_settingsPath))
        {
            return new UpdateCheckSettings { Enabled = true };
        }

        try
        {
            var json = File.ReadAllText(_settingsPath);
            var settings = JsonSerializer.Deserialize<UpdateCheckSettings>(json);
            return settings ?? new UpdateCheckSettings { Enabled = true };
        }
        catch
        {
            return new UpdateCheckSettings { Enabled = true };
        }
    }

    /// <summary>
    /// Saves update check settings to local storage.
    /// </summary>
    private void SaveSettings(UpdateCheckSettings settings)
    {
        try
        {
            var options = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.Serialize(settings, options);
            File.WriteAllText(_settingsPath, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to save settings: {ex.Message}");
        }
    }

    /// <summary>
    /// Enables automatic update checking.
    /// </summary>
    public void EnableUpdateCheck()
    {
        var settings = LoadSettings();
        settings.Enabled = true;
        SaveSettings(settings);
    }

    /// <summary>
    /// Disables automatic update checking.
    /// </summary>
    public void DisableUpdateCheck()
    {
        var settings = LoadSettings();
        settings.Enabled = false;
        SaveSettings(settings);
    }

    /// <summary>
    /// Checks if automatic update checking is enabled.
    /// </summary>
    public bool IsUpdateCheckEnabled()
    {
        return LoadSettings().Enabled;
    }
}

/// <summary>
/// Information about a GitHub release.
/// </summary>
public class ReleaseInfo
{
    public string Version { get; set; } = "";
    public string Title { get; set; } = "";
    public string ReleaseUrl { get; set; } = "";
    public DateTime PublishedDate { get; set; }
    public string ReleaseNotes { get; set; } = "";
}

/// <summary>
/// Persisted settings for update checking.
/// </summary>
internal class UpdateCheckSettings
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("lastCheckTime")]
    public DateTime? LastCheckTime { get; set; }

    [JsonPropertyName("dismissed")]
    public bool Dismissed { get; set; } = false;
}
