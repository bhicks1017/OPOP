using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;

namespace OPOP.PlaylistEditor
{
    /// <summary>
    /// Picker dialog letting the user select a configured server live source
    /// (instead of typing its name) and specify a duration, to insert into the playlist.
    /// </summary>
    public partial class AddLiveFeedWindow : Window
    {
        public sealed class LiveInputOption
        {
            public string Id { get; init; } = string.Empty;
            public string Name { get; init; } = string.Empty;
        }

        public string? SelectedLiveInputId { get; private set; }
        public string? SelectedLiveInputName { get; private set; }
        public TimeSpan SelectedDuration { get; private set; }

        public AddLiveFeedWindow(IEnumerable<LiveInputOption> liveInputs)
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

        private void BtnAdd_Click(object sender, RoutedEventArgs e)
        {
            TryAccept();
        }

        private void LiveInputsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            TryAccept();
        }

        private void TryAccept()
        {
            if (LiveInputsList.SelectedItem is not LiveInputOption option)
            {
                MessageBox.Show(this, "Please select a live source.", "Add Live Feed", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (!MainWindow.TryParseStrictHhMmSsDuration(DurationTextBox.Text, out var duration) || duration <= TimeSpan.Zero)
            {
                MessageBox.Show(this, "Please enter a valid HH:mm:ss duration greater than 00:00:00.", "Live Duration", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SelectedLiveInputId = option.Id;
            SelectedLiveInputName = option.Name;
            SelectedDuration = duration;
            DialogResult = true;
            Close();
        }
    }
}
