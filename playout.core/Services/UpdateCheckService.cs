using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace OPOP.Core.Services;

public class UpdateCheckService
{
    private readonly string _settingsPath;
    private readonly HttpClient _client;
    private readonly string _repository;
    private static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(12) };

    public UpdateCheckService(string githubRepository, string appName = "OPOP", HttpClient? client = null)
    {
        if (!Regex.IsMatch(githubRepository, @"\A[\w.-]+/[\w.-]+\z"))
            throw new ArgumentException("Invalid repository name.");
        _repository = githubRepository;
        _client = client ?? Shared;
        _settingsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), appName, "update_settings.json");
    }

    public static string GetCurrentVersion() =>
        (typeof(UpdateCheckService).Assembly.GetName().Version ?? new Version(0,0,0)).ToString(3);

    public async Task<ReleaseInfo?> CheckForUpdateAsync(bool forceCheck = false)
    {
        if (!forceCheck && !IsUpdateCheckEnabled()) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{_repository}/releases?per_page=100");
        request.Headers.UserAgent.ParseAdd("OPOP/" + GetCurrentVersion());
        using var response = await _client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return SelectUpdate(json, GetCurrentVersion(), _repository);
    }

    internal static ReleaseInfo? SelectUpdate(string json, string installed, string repository)
    {
        using var doc = JsonDocument.Parse(json);
        var current = Normalize(installed);
        ReleaseInfo? best = null;
        bool stable = false, parsed = false;
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.GetProperty("draft").GetBoolean() || item.GetProperty("prerelease").GetBoolean()) continue;
            var tag = item.GetProperty("tag_name").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(tag)) throw new InvalidDataException("Missing GitHub release tag.");
            var title = item.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "";
            stable = true;
            // Prefer the tag even if the release notes mention other versions.
            var match = VersionIn(tag);
            if (!match.Success) match = VersionIn(title);
            if (!match.Success || !Version.TryParse(match.Value, out _)) continue;
            if (Regex.IsMatch(tag + " " + title, @"(?i)(?:^|[\s._-])(preview|alpha|beta|rc|nightly|pre-?release)\d*(?:$|[\s._-])"))
                continue;
            parsed = true;
            var next = Normalize(match.Value);
            if (next <= current) continue;
            current = next;
            best = new ReleaseInfo {
                Title = title, Version = match.Value,
                ReleaseUrl = $"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tag)}"
            };
        }
        if (stable && !parsed) throw new InvalidDataException("No recognizable stable release version.");
        return best;
    }

    private static Match VersionIn(string text) =>
        Regex.Match(text, @"(?<![\d.])\d+\.\d+\.\d+(?:\.\d+)?(?![\d.])");

    private static Version Normalize(string value)
    {
        var v = Version.Parse(value);
        return new Version(v.Major,v.Minor,Math.Max(0,v.Build),Math.Max(0,v.Revision));
    }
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
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!); File.WriteAllText(_settingsPath, json);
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

