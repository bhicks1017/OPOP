using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using OPOP.Core.Models;

using CvVideoCapture = OpenCvSharp.VideoCapture;
using CvVideoCaptureAPIs = OpenCvSharp.VideoCaptureAPIs;

namespace OPOP.Server
{
    /// <summary>
    /// Simple wizard-style dialog for creating a new <see cref="LiveInput"/>.
    /// Lets the user choose the input kind (Website, NDI, or hardware capture)
    /// and provide a name and source location appropriate to that kind.
    /// </summary>
    public partial class AddInputWindow : Window
    {
        public LiveInput? CreatedInput { get; private set; }

        /// <summary>
        /// Gets the selected source slot index (1-8) for this input.
        /// </summary>
        public int SelectedSourceSlot { get; private set; } = 1;

        public AddInputWindow()
        {
            InitializeComponent();
            Loaded += AddInputWindow_Loaded;
            CmbInputType.SelectedIndex = 0;
        }

        private async void AddInputWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await RefreshSourcesForSelectedInputTypeAsync().ConfigureAwait(true);
        }

        private async void CmbInputType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            await RefreshSourcesForSelectedInputTypeAsync().ConfigureAwait(true);
        }

        private async void BtnRefreshSources_Click(object sender, RoutedEventArgs e)
        {
            await RefreshSourcesForSelectedInputTypeAsync().ConfigureAwait(true);
        }

        private async Task RefreshSourcesForSelectedInputTypeAsync()
        {
            if (CmbInputType.SelectedItem is not ComboBoxItem item)
                return;

            BtnRefreshSources.IsEnabled = false;
            try
            {
                switch (item.Tag as string)
                {
                    case "Website":
                        TxtLocationLabel.Text = "Website URL";
                        TxtHint.Text = "Enter the full URL of the website to capture (e.g. https://example.com).";
                        TxtLocation.ItemsSource = null;
                        TxtLocation.Items.Clear();
                        break;
                    case "NDI":
                        TxtLocationLabel.Text = "NDI Source Name";
                        TxtHint.Text = "Searching network for NDI sources...";
                        await TryAutoDiscoverNdiSourceAsync().ConfigureAwait(true);
                        break;
                    case "DeckLink":
                        TxtLocationLabel.Text = "Device / Capture Card";
                        TxtHint.Text = "Searching for capture devices...";
                        await TryAutoDiscoverCaptureSourceAsync().ConfigureAwait(true);
                        break;
                }
            }
            finally
            {
                BtnRefreshSources.IsEnabled = true;
            }
        }

        private async Task TryAutoDiscoverNdiSourceAsync()
        {
            try
            {
                var result = await Task.Run(() =>
                {
                    var ok = OPOP.NDI.NDISourceDiscovery.TryDiscoverSourceNames(out var names, out var diagnostic);
                    return ok
                        ? (Names: names, Diagnostic: diagnostic)
                        : (Names: (IReadOnlyList<string>)Array.Empty<string>(), Diagnostic: diagnostic);
                }).ConfigureAwait(true);

                PopulateDiscoveredSources(result.Names, "NDI");

                if (result.Names.Count == 0)
                {
                    TxtHint.Text = string.IsNullOrWhiteSpace(result.Diagnostic)
                        ? "No NDI sources found. Verify NDI Runtime is installed and Processing.NDI.Lib.x64.dll is available next to the server executable."
                        : result.Diagnostic;
                }
            }
            catch (Exception ex)
            {
                TxtHint.Text = $"NDI source auto-search unavailable: {ex.Message}";
            }
        }

        private async Task TryAutoDiscoverCaptureSourceAsync()
        {
            try
            {
                var sources = await Task.Run(DiscoverCaptureSourceNames).ConfigureAwait(true);
                PopulateDiscoveredSources(sources, "capture");
                if (sources.Count > 0 && sources[0].StartsWith("[WMI:", StringComparison.OrdinalIgnoreCase))
                {
                    TxtHint.Text = "Windows sees capture devices, but OpenCV could not open an index. Try running camera app/OBS Virtual Camera first, then refresh.";
                }
            }
            catch
            {
                TxtHint.Text = "Capture device auto-search unavailable. Enter device name manually.";
            }
        }

        private void PopulateDiscoveredSources(IReadOnlyList<string> sources, string sourceKindLabel)
        {
            TxtLocation.ItemsSource = null;
            TxtLocation.Items.Clear();

            if (sources.Count > 0)
            {
                foreach (var source in sources)
                {
                    TxtLocation.Items.Add(source);
                }

                TxtLocation.SelectedIndex = 0;

                if (string.IsNullOrWhiteSpace(TxtName.Text) && TxtLocation.SelectedItem is string selectedName)
                {
                    TxtName.Text = selectedName;
                }

                TxtHint.Text = $"Found {sources.Count} {sourceKindLabel} source(s). Select one from the list.";
            }
            else
            {
                TxtHint.Text = $"No {sourceKindLabel} sources were auto-detected. Enter source name manually.";
            }
        }

        internal static IReadOnlyList<string> DiscoverCaptureSourceNames()
        {
            var detected = new List<string>();

            for (var index = 0; index < 32; index++)
            {
                var backend = TryOpenCaptureIndex(index);
                if (backend == null)
                    continue;

                detected.Add($"[{index}] Camera index {index} ({backend})");
            }

            if (detected.Count == 0)
            {
                var windowsOnly = DiscoverCaptureDeviceNames();
                for (var i = 0; i < windowsOnly.Count; i++)
                {
                    detected.Add($"[WMI:{i}] {windowsOnly[i]}");
                }
            }

            return detected;
        }

        private static string? TryOpenCaptureIndex(int index)
        {
            foreach (var api in new[] { CvVideoCaptureAPIs.DSHOW, CvVideoCaptureAPIs.MSMF, CvVideoCaptureAPIs.ANY })
            {
                try
                {
                    using var cap = new CvVideoCapture(index, api);
                    if (cap.IsOpened())
                    {
                        return api.ToString();
                    }
                }
                catch
                {
                    // try next backend
                }
            }

            return null;
        }

        private static List<string> DiscoverCaptureDeviceNames()
        {
            var names = new List<string>();
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name, PNPClass, Service FROM Win32_PnPEntity");
                foreach (var result in searcher.Get())
                {
                    try
                    {
                        var name = result["Name"]?.ToString()?.Trim();
                        if (string.IsNullOrWhiteSpace(name))
                            continue;

                        var pnpClass = result["PNPClass"]?.ToString() ?? string.Empty;
                        var service = result["Service"]?.ToString() ?? string.Empty;

                        if (pnpClass.Equals("Image", StringComparison.OrdinalIgnoreCase)
                            || service.IndexOf("usbvideo", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("decklink", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("blackmagic", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("capture", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("camera", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("webcam", StringComparison.OrdinalIgnoreCase) >= 0
                            || name.IndexOf("ndi", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            names.Add(name);
                        }
                    }
                    catch
                    {
                        // ignore malformed rows
                    }
                }
            }
            catch
            {
                // ignored
            }

            return names;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnAdd_Click(object sender, RoutedEventArgs e)
        {
            if (CmbInputType.SelectedItem is not ComboBoxItem item || item.Tag is not string tag)
            {
                MessageBox.Show(this, "Please select an input type.", "Add Input", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var name = TxtName.Text?.Trim();
            var location = TxtLocation.Text?.Trim();

            if (string.IsNullOrWhiteSpace(name))
            {
                MessageBox.Show(this, "Please enter a name for the input.", "Add Input", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(location))
            {
                MessageBox.Show(this, "Please enter a source location for the input.", "Add Input", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SelectedSourceSlot = 1;
            if (CmbSourceSlot.SelectedItem is ComboBoxItem slotItem && slotItem.Tag is string slotText && int.TryParse(slotText, out var slot) && slot >= 1 && slot <= 8)
            {
                SelectedSourceSlot = slot;
            }

            var sourceType = tag switch
            {
                "Website" => LiveSourceType.Other,
                "NDI" => LiveSourceType.NDI,
                "DeckLink" => LiveSourceType.DeckLink,
                _ => LiveSourceType.Other
            };

            CreatedInput = new LiveInput
            {
                Name = name,
                SourceType = sourceType,
                SourceLocation = location,
                SourceSlot = SelectedSourceSlot
            };

            DialogResult = true;
            Close();
        }
    }
}
