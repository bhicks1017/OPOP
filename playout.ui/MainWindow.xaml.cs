using Microsoft.Win32;
using OPOP.Core.Models;
using OPOP.Core.Services;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using OPOP.NDI;
using OPOP.Core.Interfaces;
using OPOP.Editor;

namespace OPOP.UI
{
    public partial class MainWindow : Window
    {
        private OutputManager? _outputManager;
        private IOutput? _ndiOutput;
        private readonly OPOP.Editor.PlaylistEditor _editor;
        private readonly XmlPlaylistParser _xmlParser;
        private Point _dragStartPoint;

        public MainWindow()
        {
            InitializeComponent();
            _editor = new OPOP.Editor.PlaylistEditor();
            // attach an undo/redo service
            _editor.Undo = new OPOP.Core.Services.UndoRedoService();
            // player
            _player = new OPOP.Core.Services.StubPlayer();
            _xmlParser = new XmlPlaylistParser();
            _outputManager = new OutputManager();
            RefreshList();
        }

        private OPOP.Core.Interfaces.IPlayer? _player;

        private void RefreshList()
        {
            PlaylistList.ItemsSource = null;
            PlaylistList.ItemsSource = _editor.Playlist.Items;
        }

        private async void BtnLoadXml_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Filter = "Playlist XML|*.xml|Playlist JSON|*.json|All Files|*.*" };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    var ext = System.IO.Path.GetExtension(dlg.FileName).ToLowerInvariant();
                    if (ext == ".json")
                    {
                        await _editor.LoadAsync(dlg.FileName);
                    }
                    else
                    {
                        var parsed = await _xmlParser.ParseAsync(dlg.FileName);
                        _editor.Create(parsed.Name);
                        foreach (var it in parsed.Items)
                        {
                            _editor.AddItem(it);
                        }
                    }
                    RefreshList();
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error loading playlist: {ex.Message}", "Load Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void BtnStartNdi_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string name = TxtNdiName.Text ?? "Playout NDI";
                int fps = 30; int width = 1280; int height = 720;
                int.TryParse(TxtNdiFps.Text, out fps);
                int.TryParse(TxtNdiWidth.Text, out width);
                int.TryParse(TxtNdiHeight.Text, out height);

                // Create output via plugin loader (falls back to stub)
                _ndiOutput = NDIPluginLoader.CreateSender(name);
                _outputManager ??= new OutputManager();
                _outputManager.AddOutput(_ndiOutput);
                _ndiOutput.Start(width, height, fps);

                TxtNdiStatus.Text = $"Status: running ({_ndiOutput.GetType().Name})";
                BtnStartNdi.IsEnabled = false;
                BtnStopNdi.IsEnabled = true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "NDI start failed");
            }
        }

        private void BtnStopNdi_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_ndiOutput != null)
                {
                    try { _ndiOutput.Stop(); } catch { }
                    try { _ndiOutput.Dispose(); } catch { }
                    _outputManager?.RemoveOutput(_ndiOutput);
                    _ndiOutput = null;
                }
                TxtNdiStatus.Text = "Status: stopped";
                BtnStartNdi.IsEnabled = true;
                BtnStopNdi.IsEnabled = false;
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "NDI stop failed");
            }
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            try
            {
                BtnStopNdi_Click(this, new RoutedEventArgs());
            }
            catch { }
            try { _outputManager?.Dispose(); } catch { }
        }

        private void BtnAdd_Click(object sender, RoutedEventArgs e)
        {
            var id = Guid.NewGuid().ToString();
            _editor.AddItem(new PlaylistItem { Id = id, Title = "New Clip" });
            RefreshList();
        }

        private void PlaylistList_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            _dragStartPoint = e.GetPosition(null);
        }

        private void PlaylistList_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            Point mousePos = e.GetPosition(null);
            Vector diff = _dragStartPoint - mousePos;
            if (e.LeftButton == System.Windows.Input.MouseButtonState.Pressed &&
                (Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance || Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance))
            {
                // Get the dragged ListBoxItem
                var listBox = PlaylistList;
                var listBoxItem = FindAncestor<System.Windows.Controls.ListBoxItem>((DependencyObject)e.OriginalSource);

                if (listBoxItem == null) return;
                var item = (PlaylistItem)listBox.ItemContainerGenerator.ItemFromContainer(listBoxItem);
                if (item == null) return;

                // Initialize the drag-and-drop operation
                DataObject dragData = new DataObject("playlistItem", item.Id);
                DragDrop.DoDragDrop(listBoxItem, dragData, DragDropEffects.Move);
            }
        }

        private void PlaylistList_Drop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent("playlistItem")) return;
            string id = (string)e.Data.GetData("playlistItem");
            var listBox = PlaylistList;
            var target = FindAncestor<System.Windows.Controls.ListBoxItem>((DependencyObject)e.OriginalSource);
            var item = _editor.Playlist.Items.FirstOrDefault(i => i.Id == id);
            int removeIndex = item != null ? _editor.Playlist.Items.IndexOf(item) : -1;
            if (removeIndex < 0) return;
            var moving = _editor.Playlist.Items[removeIndex];
            int insertIndex = _editor.Playlist.Items.Count - 1;
            if (target != null)
            {
                var targetItem = (PlaylistItem)listBox.ItemContainerGenerator.ItemFromContainer(target);
                insertIndex = _editor.Playlist.Items.IndexOf(targetItem);
            }
            if (removeIndex < insertIndex) insertIndex++;
            _editor.Playlist.Items.RemoveAt(removeIndex);
            _editor.Playlist.Items.Insert(insertIndex, moving);
            RefreshList();
        }

        private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T)
                    return (T)current;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private void BtnEditSelected_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistList.SelectedItem is PlaylistItem it)
            {
                var win = new VideoEditorWindow(it, _editor);
                win.Owner = this;
                win.ShowDialog();
                RefreshList();
            }
        }

        private void BtnApplyEdit_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistList.SelectedItem is PlaylistItem it)
            {
                var cmd = new OPOP.Core.Services.Commands.EditItemCommand(it, TxtEditTitle.Text, TxtEditOverlay.Text);
                _editor.Undo?.Execute(cmd);
                RefreshList();
            }
        }

        private void BtnClearEdit_Click(object sender, RoutedEventArgs e)
        {
            TxtEditTitle.Text = string.Empty;
            TxtEditOverlay.Text = string.Empty;
        }

        private void BtnApplyOverlay_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistList.SelectedItem is PlaylistItem it)
            {
                double x = 0, y = 0, scale = 1, opacity = 1;
                double.TryParse(TxtOverlayX.Text, out x);
                double.TryParse(TxtOverlayY.Text, out y);
                double.TryParse(TxtOverlayScale.Text, out scale);
                opacity = SliderOverlayOpacity.Value;

                // If item has existing overlay use first, otherwise add new
                var ov = it.Overlays.Count > 0 ? it.Overlays[0] : new OPOP.Core.Models.Overlay();
                ov.ImagePath = TxtEditOverlay.Text ?? ov.ImagePath;
                ov.X = x;
                ov.Y = y;
                ov.Scale = scale;
                ov.Opacity = opacity;
                ov.Visible = true;
                if (it.Overlays.Count == 0) it.Overlays.Add(ov);
                RefreshList();
            }
        }

        private void BtnUndo_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _editor.Undo?.Undo();
                RefreshList();
            }
            catch { }
        }

        private void BtnRedo_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _editor.Undo?.Redo();
                RefreshList();
            }
            catch { }
        }

        private async void BtnCue_Click(object sender, RoutedEventArgs e)
        {
            if (_player == null) return;
            if (PlaylistList.SelectedItem is PlaylistItem it)
            {
                await _player.CueAsync(it.Id, it.DurationSeconds.HasValue ? 0 : (double?)0);
            }
        }

        private async void BtnPlay_Click(object sender, RoutedEventArgs e)
        {
            if (_player == null) return;
            if (PlaylistList.SelectedItem is PlaylistItem it)
            {
                await _player.PlayAsync(it.Id);
            }
        }

        private async void BtnPause_Click(object sender, RoutedEventArgs e)
        {
            if (_player == null) return;
            await _player.PauseAsync();
        }

        private async void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            if (_player == null) return;
            await _player.StopAsync();
        }

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistList.SelectedItem is PlaylistItem it)
            {
                _editor.CopyItem(it.ItemId);
            }
        }

        private void BtnCut_Click(object sender, RoutedEventArgs e)
        {
            if (PlaylistList.SelectedItem is PlaylistItem it)
            {
                _editor.CutItem(it.ItemId);
                RefreshList();
            }
        }

        private void BtnPaste_Click(object sender, RoutedEventArgs e)
        {
            _editor.PasteItem();
            RefreshList();
        }

        private async void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog { Filter = "Playlist JSON|*.json|Playlist XML|*.xml|All Files|*.*", FileName = _editor.Playlist.Name + ".json" };
            if (dlg.ShowDialog() == true)
            {
                var ext = System.IO.Path.GetExtension(dlg.FileName).ToLowerInvariant();
                if (ext == ".xml")
                {
                    await _editor.SaveXmlAsync(dlg.FileName);
                }
                else
                {
                    await _editor.SaveAsync(dlg.FileName);
                }
                MessageBox.Show(this, "Saved playlist.", "Saved");
            }
        }

        private void BtnCreateGroup_Click(object sender, RoutedEventArgs e)
        {
            var name = "Group " + (_editor.Playlist.Groups.Count + 1);
            var g = _editor.CreateGroup(name);
            RefreshGroups();
            GroupsList.SelectedItem = g;
        }

        private void BtnAddToGroup_Click(object sender, RoutedEventArgs e)
        {
            if (GroupsList.SelectedItem is OPOP.Core.Models.ClipGroup g && PlaylistList.SelectedItem is PlaylistItem it)
            {
                _editor.AddItemToGroup(g.Id, it.ItemId);
                RefreshGroups();
                RefreshList();
            }
        }

        private void BtnRemoveFromGroup_Click(object sender, RoutedEventArgs e)
        {
            if (GroupsList.SelectedItem is OPOP.Core.Models.ClipGroup g && PlaylistList.SelectedItem is PlaylistItem it)
            {
                _editor.RemoveItemFromGroup(g.Id, it.ItemId);
                RefreshGroups();
                RefreshList();
            }
        }

        private void BtnToggleStacked_Click(object sender, RoutedEventArgs e)
        {
            if (GroupsList.SelectedItem is OPOP.Core.Models.ClipGroup g)
            {
                _editor.ToggleGroupStacked(g.Id);
                RefreshGroups();
            }
        }

        private void RefreshGroups()
        {
            GroupsList.ItemsSource = null;
            GroupsList.ItemsSource = _editor.Playlist.Groups;
        }

        private void BtnOpenEditor_Click(object sender, RoutedEventArgs e)
        {
            var win = new VideoEditorWindow();
            win.Owner = this;
            win.ShowDialog();
        }
    }
}
