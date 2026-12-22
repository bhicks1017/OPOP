using System.Windows;
using OPOP.Core.Services;

namespace OPOP.Server;

/// <summary>
/// Dialog for configuring NDI input resolution capture settings.
/// Supports auto-detect from source or manual fallback resolution selection.
/// </summary>
public partial class NdiInputResolutionWindow : Window
{
    public int SourceSlot { get; private set; } = 1;
    public bool UseAutoDetect { get; private set; } = true;
    public string ManualResolution { get; private set; } = "640x360";

    private readonly SettingsService _settingsService;

    public NdiInputResolutionWindow()
    {
        InitializeComponent();
        _settingsService = new SettingsService();
        LoadSettings();
    }

    private void LoadSettings()
    {
        // Load saved settings
        var settings = _settingsService.GetSettings();

        if (settings.NdiResolution != null)
        {
            ManualResolution = settings.NdiResolution;
            CmbResolution.SelectedItem = CmbResolution.Items.Cast<object>()
                .FirstOrDefault(item => (item as System.Windows.Controls.ComboBoxItem)?.Tag?.ToString() == ManualResolution);
        }

        // Restore the persisted auto-detect vs. manual-resolution choice
        UseAutoDetect = settings.NdiUseAutoDetect;
        RdbAutoDetect.IsChecked = UseAutoDetect;
        RdbManualResolution.IsChecked = !UseAutoDetect;
        CmbResolution.IsEnabled = !UseAutoDetect;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void BtnApply_Click(object sender, RoutedEventArgs e)
    {
        if (CmbSourceSlot.SelectedIndex < 0)
        {
            MessageBox.Show(this, "Please select a source slot.", "NDI Input Configuration", 
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SourceSlot = CmbSourceSlot.SelectedIndex + 1;
        UseAutoDetect = RdbAutoDetect.IsChecked ?? true;

        if (CmbResolution.SelectedItem is System.Windows.Controls.ComboBoxItem resItem && 
            resItem.Tag is string res)
        {
            ManualResolution = res;
        }

        // Save settings
        var settings = _settingsService.GetSettings();
        settings.NdiResolution = ManualResolution;
        _settingsService.SaveSettings(settings);

        DialogResult = true;
        Close();
    }

    private void RdbAutoDetect_Checked(object sender, RoutedEventArgs e)
    {
        if (CmbResolution != null)
        {
            CmbResolution.IsEnabled = false;
        }
    }

    private void RdbManualResolution_Checked(object sender, RoutedEventArgs e)
    {
        if (CmbResolution != null)
        {
            CmbResolution.IsEnabled = true;
        }
    }
}
