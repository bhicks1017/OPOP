using System.Windows;
using System.Windows.Controls;

namespace OPOP.Server
{
    /// <summary>
    /// Dialog for configuring RTMP(S) output settings: protocol, server URL, stream key, and video bitrate.
    /// </summary>
    public partial class ConfigureRtmpOutputWindow : Window
    {
        public string Protocol { get; private set; } = "rtmp";
        public string ServerUrl { get; private set; } = "";
        public string StreamKey { get; private set; } = "";
        public int VideoBitratekbps { get; private set; } = 2000;
        public bool TestConnectionAfter { get; private set; } = false;

        public ConfigureRtmpOutputWindow()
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
            // Validate protocol
            Protocol = RdoRtmps.IsChecked == true ? "rtmps" : "rtmp";

            // Validate server URL
            var url = TxtServerUrl.Text?.Trim();
            if (string.IsNullOrWhiteSpace(url))
            {
                MessageBox.Show(this, "Please enter a server URL.", "Configure RTMP(S) Output", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ServerUrl = url;

            // Validate stream key
            var key = PbStreamKey.Password?.Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                MessageBox.Show(this, "Please enter a stream key.", "Configure RTMP(S) Output", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            StreamKey = key;

            // Validate bitrate
            if (!int.TryParse(TxtCustomBitrate.Text, out int bitrate) || bitrate <= 0)
            {
                MessageBox.Show(this, "Please enter a valid bitrate (> 0 kbps).", "Configure RTMP(S) Output", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            VideoBitratekbps = bitrate;

            TestConnectionAfter = ChkTestConnection.IsChecked ?? false;

            DialogResult = true;
            Close();
        }
    }
}
