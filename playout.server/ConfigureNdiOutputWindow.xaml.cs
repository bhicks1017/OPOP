using System.Windows;
using System.Windows.Controls;

namespace OPOP.Server
{
    /// <summary>
    /// Dialog for configuring NDI output settings: name, resolution, and hardware encoding.
    /// </summary>
    public partial class ConfigureNdiOutputWindow : Window
    {
        public string OutputName { get; private set; } = "OPOP Output";
        public string Resolution { get; private set; } = "1280x720";
        public bool UseHardwareEncoding { get; private set; } = false;

        public ConfigureNdiOutputWindow()
        {
            InitializeComponent();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnApply_Click(object sender, RoutedEventArgs e)
        {
            var name = TxtOutputName.Text?.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                MessageBox.Show(this, "Please enter an output name.", "Configure NDI Output", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (CmbResolution.SelectedItem is not ComboBoxItem resItem || resItem.Tag is not string res)
            {
                MessageBox.Show(this, "Please select a resolution.", "Configure NDI Output", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            OutputName = name;
            Resolution = res;
            UseHardwareEncoding = ChkHardwareEncoding.IsChecked ?? false;

            DialogResult = true;
            Close();
        }
    }
}
