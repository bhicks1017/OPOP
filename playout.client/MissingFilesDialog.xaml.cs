using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Forms;
using OPOP.Core.Models;
using OPOP.Core.Services;
using MessageBox = System.Windows.MessageBox;

namespace OPOP.Client
{
    public partial class MissingFilesDialog : Window
    {
        public class MissingFileItem
        {
            public PlaylistItem PlaylistItem { get; set; } = null!;
            public string Filename { get; set; } = "";
            public string OriginalPath { get; set; } = "";
            public string Status { get; set; } = "";
            public string LocatedPath { get; set; } = "";
        }

        public ObservableCollection<MissingFileItem> MissingFiles { get; set; } = new();
        public ObservableCollection<string> FoundMatches { get; set; } = new();
        public string SelectedFolderPath { get; set; } = "";
        public Dictionary<string, string> FileMatches { get; set; } = new();
        public bool ApplyAndSaveRequested { get; private set; }

        private List<PlaylistItem> _playlistItems;

        public MissingFilesDialog(List<PlaylistItem> playlistItems)
        {
            InitializeComponent();
            DataContext = this;
            _playlistItems = playlistItems;

            // Find all missing files
            foreach (var item in playlistItems)
            {
                if (!item.IsLive && !string.IsNullOrWhiteSpace(item.Id) && !File.Exists(item.Id))
                {
                    var filename = Path.GetFileName(item.Id);
                    MissingFiles.Add(new MissingFileItem
                    {
                        PlaylistItem = item,
                        Filename = string.IsNullOrWhiteSpace(item.Title) ? filename : item.Title!,
                        OriginalPath = item.Id,
                        Status = "Missing",
                        LocatedPath = ""
                    });
                }
            }
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "Select a folder to search for missing media files";
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK)
                {
                    SelectedFolderPath = dialog.SelectedPath;
                    OnPropertyChanged(nameof(SelectedFolderPath));
                }
            }
        }

        private async void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(SelectedFolderPath) || !Directory.Exists(SelectedFolderPath))
            {
                MessageBox.Show("Please select a valid folder.", "Invalid Folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var folder = SelectedFolderPath;
            var pendingItems = MissingFiles
                .Where(file => file.Status != "Found")
                .Select(file => file.PlaylistItem)
                .ToList();

            SearchButton.IsEnabled = false;
            SearchButton.Content = "Searching...";

            var matches = await System.Threading.Tasks.Task.Run(() => MissingMediaLocator.FindMatches(folder, pendingItems));

            foreach (var missingFile in MissingFiles.Where(file => file.Status != "Found"))
            {
                if (!matches.TryGetValue(missingFile.OriginalPath, out var matchPath))
                    continue;

                missingFile.LocatedPath = matchPath;
                missingFile.Status = "Found";
                FileMatches[missingFile.OriginalPath] = matchPath;
                FoundMatches.Add($"✓ {missingFile.Filename} → {matchPath}");
            }

            SearchButton.Content = "Search in Folder";
            SearchButton.IsEnabled = true;
            MissingFilesGrid.Items.Refresh();
        }

        private void ApplyMatches()
        {
            foreach (var item in _playlistItems)
            {
                if (FileMatches.TryGetValue(item.Id, out var newPath))
                {
                    item.Id = newPath;
                    item.DurationSeconds = null;
                }
            }
        }

        private void ApplyButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button applyButton)
                applyButton.IsEnabled = false;

            if (FileMatches.Count == 0)
            {
                MessageBox.Show("No files have been located yet.", "No Matches", MessageBoxButton.OK, MessageBoxImage.Information);
                if (sender is System.Windows.Controls.Button reEnable)
                    reEnable.IsEnabled = true;
                return;
            }

            ApplyMatches();
            ApplyAndSaveRequested = false;
            TrySetDialogResult(true);
        }

        private void ApplyAndSaveButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Button applyAndSaveButton)
                applyAndSaveButton.IsEnabled = false;

            if (FileMatches.Count == 0)
            {
                MessageBox.Show("No files have been located yet.", "No Matches", MessageBoxButton.OK, MessageBoxImage.Information);
                if (sender is System.Windows.Controls.Button reEnable)
                    reEnable.IsEnabled = true;
                return;
            }

            ApplyMatches();
            ApplyAndSaveRequested = true;
            TrySetDialogResult(true);
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            TrySetDialogResult(false);
        }

        private void TrySetDialogResult(bool result)
        {
            // Guard against duplicate invocation (e.g. a queued click event firing again
            // after the dialog has already been closed), which throws
            // "DialogResult can be set only after Window is created and shown as dialog".
            if (!IsLoaded)
                return;

            try
            {
                DialogResult = result;
            }
            catch (InvalidOperationException)
            {
                // Dialog was already closed or was not shown modally; ignore.
            }
        }

        private void OnPropertyChanged(string propertyName)
        {
            // Simple property change notification
        }
    }
}
