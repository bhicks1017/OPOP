using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace OPOP.Core.Services;

/// <summary>
/// Centralized settings persistence service for OPOP application.
/// Handles JSON-based storage of user preferences (normalize state, NDI resolution, server config, etc.)
/// with thread-safe read/write operations and fallback defaults.
/// </summary>
public class SettingsService
{
    private readonly string _appDataPath;
    private readonly string _settingsPath;
    private readonly object _lockObj = new object();
    private AppSettings _cachedSettings;

    /// <summary>
    /// Full path to the persisted settings file (%APPDATA%\OPOP\app_settings.json).
    /// Exposed for diagnostics so app startup checks can report exactly where settings
    /// are being read/written.
    /// </summary>
    public string SettingsFilePath => _settingsPath;

    public SettingsService(string appName = "OPOP")
    {
        _appDataPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), appName);
        _settingsPath = Path.Combine(_appDataPath, "app_settings.json");

        // Ensure app data directory exists
        if (!Directory.Exists(_appDataPath))
        {
            Directory.CreateDirectory(_appDataPath);
        }

        // Load settings on initialization
        _cachedSettings = LoadSettingsInternal();
    }

    /// <summary>
    /// Gets the current cached settings. Thread-safe.
    /// </summary>
    public AppSettings GetSettings()
    {
        lock (_lockObj)
        {
            return _cachedSettings ?? new AppSettings();
        }
    }

    /// <summary>
    /// Saves settings to JSON file. Thread-safe.
    /// </summary>
    public bool SaveSettings(AppSettings settings)
    {
        if (settings == null)
            return false;

        try
        {
            lock (_lockObj)
            {
                var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
                });

                File.WriteAllText(_settingsPath, json);
                _cachedSettings = settings;
                return true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error saving settings: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Gets a specific setting value by key. Returns default if not found.
    /// </summary>
    public T GetSetting<T>(string key, T defaultValue)
    {
        try
        {
            lock (_lockObj)
            {
                var settings = _cachedSettings ?? new AppSettings();

                // Use reflection to get property by key
                var prop = typeof(AppSettings).GetProperty(key, System.Reflection.BindingFlags.IgnoreCase | System.Reflection.BindingFlags.Public);
                if (prop != null && prop.CanRead)
                {
                    var value = prop.GetValue(settings);
                    if (value is T typedValue)
                        return typedValue;
                }

                return defaultValue;
            }
        }
        catch
        {
            return defaultValue;
        }
    }

    /// <summary>
    /// Sets a specific setting value by key.
    /// </summary>
    public bool SetSetting<T>(string key, T value)
    {
        try
        {
            lock (_lockObj)
            {
                var settings = _cachedSettings ?? new AppSettings();

                var prop = typeof(AppSettings).GetProperty(key, System.Reflection.BindingFlags.IgnoreCase | System.Reflection.BindingFlags.Public);
                if (prop != null && prop.CanWrite)
                {
                    prop.SetValue(settings, value);
                    return SaveSettings(settings);
                }

                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Reloads settings from file, discarding cache.
    /// </summary>
    public AppSettings ReloadSettings()
    {
        lock (_lockObj)
        {
            _cachedSettings = LoadSettingsInternal();
            return _cachedSettings ?? new AppSettings();
        }
    }

    private AppSettings LoadSettingsInternal()
    {
        try
        {
            if (!File.Exists(_settingsPath))
                return new AppSettings();

            var json = File.ReadAllText(_settingsPath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json);
            return settings ?? new AppSettings();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error loading settings: {ex.Message}");
            return new AppSettings();
        }
    }
}

/// <summary>
/// Application settings model. Stores all user preferences.
/// Serialized to/from JSON in %APPDATA%\OPOP\app_settings.json
/// </summary>
public class AppSettings
{
    /// <summary>
    /// Normalize audio checkbox state (ON/OFF)
    /// </summary>
    [JsonPropertyName("normalizeEnabled")]
    public bool NormalizeEnabled { get; set; } = false;

    /// <summary>
    /// Normalize audio level percentage (0-100)
    /// </summary>
    [JsonPropertyName("normalizeLevel")]
    public int NormalizeLevel { get; set; } = 75;

    /// <summary>
    /// NDI input resolution setting (e.g., "1280x720", "1920x1080")
    /// </summary>
    [JsonPropertyName("ndiResolution")]
    public string NdiResolution { get; set; } = "1280x720";

    /// <summary>
    /// When true, NDI inputs are captured/displayed at the source's native resolution
    /// (no rescaling). When false, inputs are rescaled to <see cref="NdiResolution"/>.
    /// </summary>
    [JsonPropertyName("ndiUseAutoDetect")]
    public bool NdiUseAutoDetect { get; set; } = true;

    /// <summary>
    /// Enable dynamic compression for extreme audio ranges
    /// </summary>
    [JsonPropertyName("dynamicCompressionEnabled")]
    public bool DynamicCompressionEnabled { get; set; } = true;

    /// <summary>
    /// Normalize clip/video playback audio checkbox state (ON/OFF)
    /// </summary>
    [JsonPropertyName("clipNormalizeEnabled")]
    public bool ClipNormalizeEnabled { get; set; } = true;

    /// <summary>
    /// Dynamic compression threshold (in dB, e.g., 10 = detect changes > 10dB as extreme)
    /// </summary>
    [JsonPropertyName("compressionThreshold")]
    public int CompressionThreshold { get; set; } = 10;

    /// <summary>
    /// Attack time for dynamic compression (in milliseconds)
    /// </summary>
    [JsonPropertyName("compressionAttackMs")]
    public int CompressionAttackMs { get; set; } = 50;

    /// <summary>
    /// Release time for dynamic compression (in milliseconds)
    /// </summary>
    [JsonPropertyName("compressionReleaseMs")]
    public int CompressionReleaseMs { get; set; } = 200;

    /// <summary>
    /// Last checked for application updates (UTC)
    /// </summary>
    [JsonPropertyName("lastUpdateCheck")]
    public DateTime? LastUpdateCheck { get; set; }

    /// <summary>
    /// Path to last opened playlist in Client.
    /// </summary>
    [JsonPropertyName("lastPlaylistPath")]
    public string? LastPlaylistPath { get; set; }

    /// <summary>
    /// Path to last opened/saved playlist in Playlist Editor.
    /// Kept separate from <see cref="LastPlaylistPath"/> so editor and client can
    /// restore independently without overwriting each other's state.
    /// </summary>
    [JsonPropertyName("playlistEditorLastPlaylistPath")]
    public string? PlaylistEditorLastPlaylistPath { get; set; }

    /// <summary>
    /// Enable Auto Schedule on Client startup
    /// </summary>
    [JsonPropertyName("autoScheduleEnabled")]
    public bool AutoScheduleEnabled { get; set; } = true;

    /// <summary>
    /// Enable optional file thumbnails in media picker
    /// </summary>
    [JsonPropertyName("enableThumbnails")]
    public bool EnableThumbnails { get; set; } = true;

    /// <summary>
    /// Legacy/shared launch-on-startup key retained for backward compatibility.
    /// </summary>
    [JsonPropertyName("launchOnWindowsStartup")]
    public bool LaunchOnWindowsStartup { get; set; } = true;

    /// <summary>
    /// Launch Client automatically at Windows login.
    /// </summary>
    [JsonPropertyName("clientLaunchOnWindowsStartup")]
    public bool? ClientLaunchOnWindowsStartup { get; set; } = true;

    /// <summary>
    /// Launch Server automatically at Windows login.
    /// </summary>
    [JsonPropertyName("serverLaunchOnWindowsStartup")]
    public bool? ServerLaunchOnWindowsStartup { get; set; } = true;

    /// <summary>
    /// Server window position (serialized as "X,Y,Width,Height")
    /// </summary>
    [JsonPropertyName("serverWindowState")]
    public string? ServerWindowState { get; set; }

    /// <summary>
    /// Client window position (serialized as "X,Y,Width,Height")
    /// </summary>
    [JsonPropertyName("clientWindowState")]
    public string? ClientWindowState { get; set; }

    /// <summary>
    /// Use the LibVLC-based unified A/V playback engine instead of the legacy
    /// WPF MediaElement + ffmpeg-piped-audio engine. Defaults to false so the
    /// existing, proven playback path remains the default until the new engine
    /// has been validated in real broadcast use.
    /// </summary>
    [JsonPropertyName("useLibVlcEngine")]
    public bool UseLibVlcEngine { get; set; } = false;

    /// <summary>
    /// Optional logo path shown during scheduled-gap hold mode.
    /// </summary>
    [JsonPropertyName("holdScreenLogoPath")]
    public string? HoldScreenLogoPath { get; set; }

    /// <summary>
    /// Optional text shown during scheduled-gap hold mode.
    /// </summary>
    [JsonPropertyName("holdScreenText")]
    public string HoldScreenText { get; set; } = string.Empty;

    [JsonPropertyName("holdScreenShowBranding")]
    public bool HoldScreenShowBranding { get; set; } = false;

    /// <summary>
    /// Custom user preferences (extensible)
    /// </summary>
    [JsonPropertyName("customSettings")]
    public System.Collections.Generic.Dictionary<string, object> CustomSettings { get; set; } = new();
}
