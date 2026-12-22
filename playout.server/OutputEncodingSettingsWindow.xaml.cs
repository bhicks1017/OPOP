using System.Windows;
using System.Windows.Controls;
using OPOP.Core.Models;

namespace OPOP.Server
{
    /// <summary>
    /// Dialog for configuring global output frame rate and video bitrate,
    /// applied to all outputs (NDI, RTMP, etc.) when (re)started.
    /// </summary>
    public partial class OutputEncodingSettingsWindow : Window
    {
        public OutputEncodingSettings Settings { get; private set; }

        public OutputEncodingSettingsWindow(OutputEncodingSettings current)
        {
            InitializeComponent();
            Settings = new OutputEncodingSettings
            {
                Width = current.Width,
                Height = current.Height,
                FrameRate = current.FrameRate,
                VideoBitrateKbps = current.VideoBitrateKbps
            };

            SelectComboBoxByTag(CmbFrameRate, current.FrameRate.ToString());
            if (CmbFrameRate.SelectedIndex < 0)
                CmbFrameRate.SelectedIndex = 2;

            var presetMatch = false;
            foreach (ComboBoxItem item in CmbBitratePreset.Items)
            {
                if (item.Tag is string tag && tag == current.VideoBitrateKbps.ToString())
                {
                    CmbBitratePreset.SelectedItem = item;
                    presetMatch = true;
                    break;
                }
            }
            if (!presetMatch)
            {
                foreach (ComboBoxItem item in CmbBitratePreset.Items)
                {
                    if (item.Tag is string tag && tag == "custom")
                    {
                        CmbBitratePreset.SelectedItem = item;
                        break;
                    }
                }
            }

            TxtCustomBitrate.Text = current.VideoBitrateKbps.ToString();
        }

        private static void SelectComboBoxByTag(ComboBox comboBox, string tag)
        {
            foreach (ComboBoxItem item in comboBox.Items)
            {
                if (item.Tag is string itemTag && itemTag == tag)
                {
                    comboBox.SelectedItem = item;
                    return;
                }
            }
        }

        private void CmbBitratePreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbBitratePreset.SelectedItem is ComboBoxItem item && item.Tag is string tag && tag != "custom")
            {
                TxtCustomBitrate.Text = tag;
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnApply_Click(object sender, RoutedEventArgs e)
        {
            if (CmbFrameRate.SelectedItem is not ComboBoxItem fpsItem || fpsItem.Tag is not string fpsTag || !int.TryParse(fpsTag, out var fps) || fps <= 0)
            {
                MessageBox.Show(this, "Please select a valid frame rate.", "Output Encoding Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!int.TryParse(TxtCustomBitrate.Text, out var bitrate) || bitrate <= 0)
            {
                MessageBox.Show(this, "Please enter a valid bitrate (> 0 kbps).", "Output Encoding Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            Settings.FrameRate = fps;
            Settings.VideoBitrateKbps = bitrate;

            DialogResult = true;
            Close();
        }
    }
}
