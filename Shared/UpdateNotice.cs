using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace OPOP.Core.Services;

// Linked into the two WPF hosts so the media core remains independent of WPF.
internal sealed class UpdateNotice
{
    readonly Window owner;
    readonly Button notice;
    readonly DispatcherTimer timer = new();
    readonly UpdateCheckService service;
    Task<ReleaseInfo?>? pending;
    ReleaseInfo? available;
    bool closed;

    internal UpdateNotice(Window window, Button button, UpdateCheckService? checker = null)
    {
        owner = window;
        notice = button;
        service = checker ?? new UpdateCheckService("bhicks1017/OPOP");
        notice.Click += (_, _) => { if (available != null) Open(available); };
        timer.Tick += async (_, _) => await CheckAsync();
        owner.ContentRendered += OnReady;
        owner.Closed += (_, _) => { closed = true; timer.Stop(); };
    }

    async void OnReady(object? sender, EventArgs e)
    {
        owner.ContentRendered -= OnReady;
        await CheckAsync();
    }

    internal async Task CheckAsync(bool manual = false)
    {
        if (closed) return;
        timer.Stop();
        var delay = TimeSpan.FromDays(1);
        try
        {
            var check = pending ??= service.CheckForUpdateAsync(manual);
            var release = await check;
            if (closed) return;
            available = release;
            notice.Visibility = release == null ? Visibility.Collapsed : Visibility.Visible;
            if (release != null) {
                notice.Content = $"Update available · OPOP {release.Version}";
                notice.ToolTip = $"Installed {UpdateCheckService.GetCurrentVersion()}. Open release notes on GitHub.";
            }
            if (!manual) return;
            if (release == null)
                MessageBox.Show(owner, $"OPOP {UpdateCheckService.GetCurrentVersion()}\nNo newer stable release was found.", "Check for updates", MessageBoxButton.OK, MessageBoxImage.Information);
            else if (MessageBox.Show(owner, $"Installed version: {UpdateCheckService.GetCurrentVersion()}\nAvailable version: {release.Version}\n\nOpen the release on GitHub?", "OPOP update available", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                Open(release);
        }
        catch (Exception ex)
        {
            delay = TimeSpan.FromHours(1);
            Debug.WriteLine(ex);
            if (manual && !closed)
                MessageBox.Show(owner, "Could not verify updates with GitHub. Please try again later.\n\n" + ex.Message, "Update check failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            pending = null;
            if (!closed) { timer.Interval = delay; timer.Start(); }
        }
    }

    void Open(ReleaseInfo release)
    {
        try { Process.Start(new ProcessStartInfo(release.ReleaseUrl) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(owner, release.ReleaseUrl + "\n\n" + ex.Message, "Could not open browser"); }
    }
}
