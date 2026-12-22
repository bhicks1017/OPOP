using System;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace OPOP.Core.Services
{
    /// <summary>
    /// Registers/unregisters OPOP executables to launch automatically at Windows login,
    /// via the per-user HKCU Run registry key. Used to support unattended reboot recovery
    /// so the Server and Client come back up on their own after a power loss, without
    /// requiring an operator to be present to manually relaunch them.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static class AutoStartService
    {
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        /// <summary>
        /// Enables or disables auto-start for the given app under the given registry value name,
        /// pointing at the given executable path (quoted to tolerate spaces).
        /// Also manages a Startup folder shortcut as a secondary reliability path.
        /// </summary>
        public static void SetAutoStart(string valueName, string executablePath, bool enabled)
        {
            if (string.IsNullOrWhiteSpace(valueName))
                throw new ArgumentException("Value name is required.", nameof(valueName));

            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

            if (key == null)
                return;

            if (enabled)
            {
                if (string.IsNullOrWhiteSpace(executablePath))
                    throw new ArgumentException("Executable path is required when enabling auto-start.", nameof(executablePath));

                key.SetValue(valueName, $"\"{executablePath}\"", RegistryValueKind.String);
                EnsureStartupShortcut(valueName, executablePath);
            }
            else
            {
                key.DeleteValue(valueName, throwOnMissingValue: false);
                RemoveStartupShortcut(valueName);
            }
        }

        /// <summary>
        /// Returns whether the given auto-start registry value is currently present.
        /// </summary>
        public static bool IsAutoStartEnabled(string valueName)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(valueName) != null || File.Exists(GetStartupShortcutPath(valueName));
            }
            catch
            {
                return false;
            }
        }

        private static string GetStartupShortcutPath(string valueName)
        {
            var startupFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            return Path.Combine(startupFolder, $"{valueName}.lnk");
        }

        private static void EnsureStartupShortcut(string valueName, string executablePath)
        {
            try
            {
                var shortcutPath = GetStartupShortcutPath(valueName);
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null)
                    return;

                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic shortcut = shell.CreateShortcut(shortcutPath);
                shortcut.TargetPath = executablePath;
                shortcut.WorkingDirectory = Path.GetDirectoryName(executablePath) ?? string.Empty;
                shortcut.WindowStyle = 1;
                shortcut.Description = valueName;
                shortcut.Save();
            }
            catch
            {
                // Keep the Run key as the primary path; shortcut is a best-effort backup.
            }
        }

        private static void RemoveStartupShortcut(string valueName)
        {
            try
            {
                var shortcutPath = GetStartupShortcutPath(valueName);
                if (File.Exists(shortcutPath))
                    File.Delete(shortcutPath);
            }
            catch
            {
                // Best effort only.
            }
        }

        /// <summary>
        /// Returns the raw HKCU Run value for diagnostics (quoted executable command),
        /// or null when the value is absent/unreadable.
        /// </summary>
        public static string? GetAutoStartCommand(string valueName)
        {
            if (string.IsNullOrWhiteSpace(valueName))
                return null;

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
                return key?.GetValue(valueName) as string;
            }
            catch
            {
                return null;
            }
        }
    }
}
