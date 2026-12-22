using System;
using System.Collections.ObjectModel;
using System.Windows;
using OPOP.Core.Models;
using OPOP.Editor;
using EditorPlaylistEditor = OPOP.Editor.PlaylistEditor;

namespace OPOP.PlaylistEditor
{
    public partial class SchedulerWindow : Window
    {
        private EditorPlaylistEditor? _editor;
        private ObservableCollection<SchedulerItem> _items = new();

        public SchedulerWindow()
        {
            InitializeComponent();
            ItemsGrid.ItemsSource = _items;
        }

        public void Initialize(EditorPlaylistEditor editor)
        {
            _editor = editor;
            _items.Clear();

            if (editor?.Playlist?.Items != null)
            {
                foreach (var item in editor.Playlist.Items)
                {
                    _items.Add(new SchedulerItem(item));
                }
            }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (_editor == null)
                return;

            // Apply the scheduled times back to the editor's playlist
            for (int i = 0; i < _items.Count && i < _editor.Playlist.Items.Count; i++)
            {
                var schedulerItem = _items[i];
                var playlistItem = _editor.Playlist.Items[i];

                // Parse the scheduled start time if it's valid
                if (!string.IsNullOrWhiteSpace(schedulerItem.ScheduledStartDisplay))
                {
                    if (TimeSpan.TryParse(schedulerItem.ScheduledStartDisplay, out var ts))
                    {
                        // Store as a DateTime representing the time of day
                        var now = DateTime.Now.Date;
                        playlistItem.ScheduledStart = now.Add(ts);
                    }
                }
                else
                {
                    playlistItem.ScheduledStart = null;
                }
            }

            MessageBox.Show("Playlist scheduled successfully!", "Scheduler", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void BtnClearAll_Click(object sender, RoutedEventArgs e)
        {
            if (MessageBox.Show("Clear all scheduled times?", "Confirm", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                foreach (var item in _items)
                {
                    item.ScheduledStartDisplay = string.Empty;
                }
            }
        }
    }

    /// <summary>
    /// Wrapper for PlaylistItem to support editable scheduled time display
    /// </summary>
    public class SchedulerItem
    {
        private readonly PlaylistItem _item;

        public SchedulerItem(PlaylistItem item)
        {
            _item = item;
        }

        public string Title => _item.Title ?? "[No Title]";

        public string DurationDisplay
        {
            get
            {
                if (_item.DurationSeconds == null || _item.DurationSeconds < 0)
                    return "00:00:00";
                var ts = TimeSpan.FromSeconds(_item.DurationSeconds.Value);
                return ts.ToString(@"hh\:mm\:ss");
            }
        }

        public string ScheduledStartDisplay
        {
            get
            {
                if (_item.ScheduledStart == null)
                    return string.Empty;
                return _item.ScheduledStart.Value.ToString(@"HH\:mm\:ss");
            }
            set
            {
                // Will be applied in BtnSave_Click
            }
        }
    }
}
