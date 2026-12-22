using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;

namespace OPOP.Client
{
    /// <summary>
    /// Simple picker dialog letting the user select a configured live source
    /// and switch to it immediately ("Go Live"), bypassing the current playlist item.
    /// </summary>
    public partial class GoLiveWindow : Window
    {
        public sealed class LiveInputOption
        {
            public string Id { get; init; } = string.Empty;
            public string Name { get; init; } = string.Empty;
        }

        public string? SelectedLiveInputId { get; private set; }
        public string? SelectedLiveInputName { get; private set; }

        public GoLiveWindow(IEnumerable<LiveInputOption> liveInputs)
        {
            InitializeComponent();
            LiveInputsList.ItemsSource = liveInputs;
            if (LiveInputsList.Items.Count > 0)
                LiveInputsList.SelectedIndex = 0;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnGoLive_Click(object sender, RoutedEventArgs e)
        {
            TryAccept();
        }

        private void LiveInputsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            TryAccept();
        }

        private void TryAccept()
        {
            if (LiveInputsList.SelectedItem is LiveInputOption option)
            {
                SelectedLiveInputId = option.Id;
                SelectedLiveInputName = option.Name;
                DialogResult = true;
                Close();
            }
            else
            {
                MessageBox.Show(this, "Please select a live source.", "Go Live", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
