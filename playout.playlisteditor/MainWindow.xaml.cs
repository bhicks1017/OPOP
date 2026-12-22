using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using OPOP.Core.IPC;
using OPOP.Core.Models;
using OPOP.Core.Services;
using OPOP.Editor;
using EditorPlaylistEditor = OPOP.Editor.PlaylistEditor;

namespace OPOP.PlaylistEditor
{
	public partial class MainWindow : Window
	{
		public sealed class PlaylistTreeRow
		{
			public bool IsGroup { get; init; }
			public ClipGroup? Group { get; init; }
			public PlaylistItem? Item { get; init; }
			public string? ParentGroupId { get; init; }
			public int Depth { get; init; }
			public int SequenceIndex { get; init; }
			public bool IsExpanded { get; init; }
			public string DisplayTitle { get; init; } = string.Empty;
			public double? MarkInSeconds { get; init; }
			public double? MarkOutSeconds { get; init; }
			public double? DurationSeconds { get; init; }
			public double? GroupTotalDurationSeconds { get; init; }
			public string ScheduledDisplay { get; init; } = string.Empty;
			public double? WillPlaySeconds { get; init; }
			public string WillPlayAtDisplay { get; init; } = string.Empty;

			public string TrimDisplay
			{
				get
				{
					if (!MarkInSeconds.HasValue && !MarkOutSeconds.HasValue)
						return string.Empty;

					static string Fmt(double seconds) => TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"h\:mm\:ss");

					var inText = Fmt(MarkInSeconds ?? 0);
					var outText = MarkOutSeconds.HasValue ? Fmt(MarkOutSeconds.Value) : "end";
					return $"{inText} - {outText}";
				}
			}
		}

		private sealed class AutomationState
		{
			public PlaylistItem? Item { get; set; }
			public DateTime StartUtc { get; set; }
			public DateTime EndUtc { get; set; }
			public OPOP.Editor.VideoEditorWindow? PlaybackWindow { get; set; }
		}

		private sealed class DueScheduleCandidate
		{
			public PlaylistTreeRow Row { get; init; } = null!;
			public string TriggerKey { get; init; } = string.Empty;
		}

		private sealed class SessionTabSnapshot
		{
			public string Name { get; set; } = "Untitled";
			public string? FilePath { get; set; }
			public Playlist Playlist { get; set; } = new Playlist();
		}

		private sealed class SessionSnapshot
		{
			public DateTime SavedUtc { get; set; }
			public int OwnerProcessId { get; set; }
			public long OwnerStartTicks { get; set; }
			public int SelectedTabIndex { get; set; }
			public List<SessionTabSnapshot> Tabs { get; set; } = new List<SessionTabSnapshot>();
		}

		private Dictionary<TabItem, EditorPlaylistEditor> _tabEditors = new();
		private Dictionary<TabItem, string?> _tabFilePaths = new();
		private Dictionary<TabItem, TextBlock> _tabHeaderTextBlocks = new();
		private Dictionary<TabItem, ObservableCollection<PlaylistTreeRow>> _tabTreeRows = new();
		private Dictionary<TabItem, ListView> _tabListViews = new();
		private readonly Dictionary<TabItem, HashSet<string>> _expandedGroupIdsByTab = new();
		private readonly Dictionary<ListView, ScrollViewer> _scrollViewerByListView = new();
		private List<PlaylistTreeRow> _draggedRows = new();
		private ListView? _dragSource;
		private Point _mouseDownPoint;
		private DateTime _dragMouseDownAtUtc;
		private static readonly TimeSpan DragIntentDelay = TimeSpan.FromMilliseconds(140);
		private PlaylistTreeRow? _lastSelectedRow;
		private System.Windows.Threading.DispatcherTimer? _automationTimer;
		private bool _automationEnabled;
		private readonly Dictionary<TabItem, HashSet<string>> _automationTriggeredKeysByTab = new();
		private readonly Dictionary<TabItem, AutomationState> _automationStateByTab = new();
		private readonly System.Windows.Threading.DispatcherTimer _liveInputPollTimer = new System.Windows.Threading.DispatcherTimer();
		private readonly Dictionary<string, string> _liveInputNamesById = new(StringComparer.Ordinal);
		private static readonly TimeSpan LiveInputPollBaseInterval = TimeSpan.FromSeconds(2);
		private static readonly TimeSpan LiveInputPollMaxInterval = TimeSpan.FromSeconds(15);
		private const string LiveStatusPipeName = "PlayoutPipe.Live";
		private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff"
		};
		private int _liveInputPollFailureCount;
		private bool _liveInputPollInFlight;
		private readonly OPOP.Core.Services.SettingsService _settingsService = new();
		private readonly System.Windows.Threading.DispatcherTimer _sessionSnapshotTimer = new System.Windows.Threading.DispatcherTimer();
		private bool _isRestoringSessionSnapshot;
		private static readonly string SessionDirectory = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OPOP", "PlaylistEditor");
		private readonly string SessionSnapshotPath = Path.Combine(SessionDirectory, $"session-snapshot-{Guid.NewGuid():N}.json");
		private readonly List<string> _restoredSnapshotPaths = new();

		public MainWindow()
		{
			InitializeComponent();
			CreateNewTab("Untitled");

			if (!TryPromptAndRestoreSessionSnapshot())
			{
				RestoreLastSessionPlaylist();
			}
			InitializeAutomationTimer();
			InitializeLiveInputPolling();
			InitializeSessionSnapshotTimer();

			// Keyboard shortcuts
			CommandBindings.Add(new CommandBinding(ApplicationCommands.New, (s, e) => MenuNew_Click(s, e)));
			CommandBindings.Add(new CommandBinding(ApplicationCommands.Open, (s, e) => MenuOpen_Click(s, e)));
			CommandBindings.Add(new CommandBinding(ApplicationCommands.Save, (s, e) => MenuSave_Click(s, e)));
			CommandBindings.Add(new CommandBinding(ApplicationCommands.Cut, (s, e) => MenuCut_Click(s, e)));
			CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (s, e) => MenuCopy_Click(s, e)));
			CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (s, e) => MenuPaste_Click(s, e)));
			var pasteAbove = new RoutedCommand();
			CommandBindings.Add(new CommandBinding(pasteAbove, (s, e) => PasteSelection(true)));
			InputBindings.Add(new KeyBinding(pasteAbove, Key.V, ModifierKeys.Control | ModifierKeys.Shift));
			CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, (s, e) => MenuDelete_Click(s, e)));
			CommandBindings.Add(new CommandBinding(ApplicationCommands.Undo, (s, e) => MenuUndo_Click(s, e)));
			CommandBindings.Add(new CommandBinding(ApplicationCommands.Redo, (s, e) => MenuRedo_Click(s, e)));

			Closing += MainWindow_Closing;
		}

		private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
		{
			var result = MessageBox.Show(this, "Are you sure you want to close the Playlist Editor?", "Close Playlist Editor",
				MessageBoxButton.YesNo, MessageBoxImage.Question);

			if (result == MessageBoxResult.No)
			{
				e.Cancel = true;
				return;
			}

			var saveResult = MessageBox.Show(this, "Save changes to all open playlists before closing?", "Save Playlists",
				MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

			if (saveResult == MessageBoxResult.Cancel)
			{
				e.Cancel = true;
				return;
			}

			if (saveResult == MessageBoxResult.Yes)
			{
				var previousSelection = PlaylistTabs.SelectedItem;
				foreach (var tab in _tabEditors.Keys.ToList())
				{
					PlaylistTabs.SelectedItem = tab;
					MenuSave_Click(tab, new RoutedEventArgs());
				}
				PlaylistTabs.SelectedItem = previousSelection;
			}

			TrySaveSessionSnapshot();
			StopAutomation();
			_liveInputPollTimer.Stop();
			_sessionSnapshotTimer.Stop();
		}

		private void CreateNewTab(string name, Playlist? playlist = null)
		{
			var editor = new EditorPlaylistEditor();
			if (playlist != null)
				editor.SetPlaylist(playlist);
			else
				editor.Create(name);

			// Create ListView with GridView
			var listView = new ListView
			{
				Margin = new Thickness(5),
				SelectionMode = SelectionMode.Extended
			};

			var gridView = new GridView();

			// Title column with tree-style indentation and expand/collapse glyph
			var titleTemplate = new DataTemplate();
			var titlePanelFactory = new FrameworkElementFactory(typeof(StackPanel));
			titlePanelFactory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

			var indentFactory = new FrameworkElementFactory(typeof(Border));
			indentFactory.SetBinding(Border.WidthProperty, new Binding("Depth")
			{
				Converter = new DepthToIndentConverter()
			});
			titlePanelFactory.AppendChild(indentFactory);

			var glyphFactory = new FrameworkElementFactory(typeof(TextBlock));
			glyphFactory.SetBinding(TextBlock.TextProperty, new Binding(".")
			{
				Converter = new GroupGlyphConverter()
			});
			glyphFactory.SetValue(TextBlock.MarginProperty, new Thickness(0, 0, 6, 0));
			titlePanelFactory.AppendChild(glyphFactory);

			var titleTextFactory = new FrameworkElementFactory(typeof(TextBlock));
			titleTextFactory.SetBinding(TextBlock.TextProperty, new Binding("DisplayTitle"));
			titlePanelFactory.AppendChild(titleTextFactory);

			titleTemplate.VisualTree = titlePanelFactory;
			gridView.Columns.Add(new GridViewColumn
			{
				Header = "Title",
				Width = 320,
				CellTemplate = titleTemplate
			});

			var markInTemplate = new DataTemplate();
			var markInFactory = new FrameworkElementFactory(typeof(TextBlock));
			markInFactory.SetBinding(TextBlock.TextProperty, new Binding("MarkInSeconds")
			{
				Converter = new TimeSecondsConverter()
			});
			markInTemplate.VisualTree = markInFactory;
			gridView.Columns.Add(new GridViewColumn
			{
				Header = "Marked In",
				Width = 95,
				CellTemplate = markInTemplate
			});

			var markOutTemplate = new DataTemplate();
			var markOutFactory = new FrameworkElementFactory(typeof(TextBlock));
			markOutFactory.SetBinding(TextBlock.TextProperty, new Binding("MarkOutSeconds")
			{
				Converter = new TimeSecondsConverter()
			});
			markOutTemplate.VisualTree = markOutFactory;
			gridView.Columns.Add(new GridViewColumn
			{
				Header = "Marked Out",
				Width = 95,
				CellTemplate = markOutTemplate
			});

			var durationTemplate = new DataTemplate();
			var durationFactory = new FrameworkElementFactory(typeof(TextBlock));
			// Bind to GroupTotalDurationSeconds if IsGroup=true, else to DurationSeconds
			durationFactory.SetBinding(TextBlock.TextProperty, new Binding(".")
			{
				Converter = new DurationDisplayConverter()
			});
			durationTemplate.VisualTree = durationFactory;
			gridView.Columns.Add(new GridViewColumn
			{
				Header = "Duration",
				Width = 95,
				CellTemplate = durationTemplate
			});

				// Estimated Play: cumulative time up to this item
				var estimatedPlayTemplate = new DataTemplate();
				var estimatedPlayFactory = new FrameworkElementFactory(typeof(TextBlock));
				estimatedPlayFactory.SetBinding(TextBlock.TextProperty, new Binding("WillPlaySeconds")
				{
					Converter = new TimeSecondsConverter()
				});
				estimatedPlayTemplate.VisualTree = estimatedPlayFactory;
				gridView.Columns.Add(new GridViewColumn
				{
					Header = "Estimated Play",
					Width = 110,
					CellTemplate = estimatedPlayTemplate
				});

				gridView.Columns.Add(new GridViewColumn
				{
					Header = "Scheduled",
					Width = 190,
					DisplayMemberBinding = new Binding("ScheduledDisplay")
				});

			var willPlayTemplate = new DataTemplate();
			var willPlayFactory = new FrameworkElementFactory(typeof(TextBlock));
			willPlayFactory.SetBinding(TextBlock.TextProperty, new Binding("WillPlaySeconds")
			{
				Converter = new TimeSecondsConverter()
			});
			willPlayTemplate.VisualTree = willPlayFactory;
			gridView.Columns.Add(new GridViewColumn
			{
				Header = "Will Play",
				Width = 95,
				CellTemplate = willPlayTemplate
			});

			gridView.Columns.Add(new GridViewColumn
			{
				Header = "Will Play At",
				Width = 120,
				DisplayMemberBinding = new Binding("WillPlayAtDisplay")
			});

			listView.View = gridView;

			// initialize tree rows for this tab
			var treeRows = new ObservableCollection<PlaylistTreeRow>();
			listView.ItemsSource = treeRows;

			var tabContentGrid = new Grid();
			tabContentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
			tabContentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

			var dropTargetText = new TextBlock
			{
				Margin = new Thickness(8, 4, 8, 6),
				Foreground = Brushes.DodgerBlue,
				FontWeight = FontWeights.SemiBold,
				Text = string.Empty
			};
			Grid.SetRow(dropTargetText, 0);
			tabContentGrid.Children.Add(dropTargetText);

			ListViewItem? highlightedDropItem = null;
			void ClearDropHighlight()
			{
				if (highlightedDropItem == null)
					return;

				highlightedDropItem.ClearValue(Control.BorderThicknessProperty);
				highlightedDropItem.ClearValue(Control.BorderBrushProperty);
				highlightedDropItem.ClearValue(Control.BackgroundProperty);
				highlightedDropItem = null;
			}

			void ApplyDropHighlight(ListViewItem? item, Thickness borderThickness, bool highlightZone)
			{
				if (!ReferenceEquals(highlightedDropItem, item))
					ClearDropHighlight();

				if (item == null)
					return;

				highlightedDropItem = item;
				item.BorderBrush = Brushes.DodgerBlue;
				item.BorderThickness = borderThickness;
				item.Background = highlightZone ? new SolidColorBrush(Color.FromArgb(40, 30, 144, 255)) : Brushes.Transparent;
			}

			Grid.SetRow(listView, 1);
			tabContentGrid.Children.Add(listView);

			// Events
			listView.SelectionChanged += (s, e) => UpdateStatusBar();
			listView.MouseDoubleClick += (s, e) =>
			{
				if (listView.SelectedItem is PlaylistTreeRow row)
				{
					if (row.IsGroup && row.Group != null)
					{
						row.Group.IsExpanded = !row.Group.IsExpanded;
						if (PlaylistTabs.SelectedItem is TabItem selectedTab)
						{
							if (!_expandedGroupIdsByTab.TryGetValue(selectedTab, out var expandedIds))
							{
								expandedIds = new HashSet<string>(StringComparer.Ordinal);
								_expandedGroupIdsByTab[selectedTab] = expandedIds;
							}

							if (row.Group.IsExpanded)
								expandedIds.Add(row.Group.Id);
							else
								expandedIds.Remove(row.Group.Id);

							RefreshTreeRowsForTab(selectedTab);
						}
						return;
					}

					if (!row.IsGroup && row.Item != null)
						MenuVideoEditor_Click(s, e);
				}
			};

			// Drag and drop for reordering
			listView.PreviewMouseLeftButtonDown += (s, e) =>
			{
				_mouseDownPoint = e.GetPosition(listView);
				_dragMouseDownAtUtc = DateTime.UtcNow;
				_dragSource = listView;

				var item = ItemsControl.ContainerFromElement(listView, e.OriginalSource as DependencyObject) as ListViewItem;
				var clickedRow = item?.Content as PlaylistTreeRow;
				_lastSelectedRow = clickedRow;

				if (clickedRow == null)
				{
					_draggedRows.Clear();
					return;
				}

				if (listView.SelectedItems.Contains(clickedRow))
				{
					_draggedRows = listView.SelectedItems
						.OfType<PlaylistTreeRow>()
						.Where(r => (r.IsGroup && r.Group != null) || (!r.IsGroup && r.Item != null))
						.ToList();

					if (_draggedRows.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
					{
						e.Handled = true;
					}
				}
				else
				{
					_draggedRows = (clickedRow.IsGroup && clickedRow.Group != null) || (!clickedRow.IsGroup && clickedRow.Item != null)
						? new List<PlaylistTreeRow> { clickedRow }
						: new List<PlaylistTreeRow>();
				}
			};

			listView.PreviewMouseMove += (s, e) =>
			{
				if (e.LeftButton != MouseButtonState.Pressed || _draggedRows.Count == 0)
					return;

				if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != ModifierKeys.None)
					return;

				if ((DateTime.UtcNow - _dragMouseDownAtUtc) < DragIntentDelay)
					return;

				var current = e.GetPosition(listView);
				if (Math.Abs(current.X - _mouseDownPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
					Math.Abs(current.Y - _mouseDownPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
					return;

				var dataObject = new DataObject();
				dataObject.SetData(typeof(List<PlaylistTreeRow>), _draggedRows.ToList());

				// Also attach a serialized JSON payload so the drag can be dropped onto a
				// separate running instance of the app (a different OS process), where the
				// in-process PlaylistTreeRow/ClipGroup object references above cannot marshal.
				var currentEditor = GetCurrentEditor();
				if (currentEditor != null)
				{
					var draggedItems = ResolveCopyItems(currentEditor, _draggedRows);
					var draggedGroupSelected = _draggedRows.Any(r => r.IsGroup && r.Group != null);
					var draggedGroupData = draggedGroupSelected
						? BuildGroupClipboardData(currentEditor, _draggedRows, draggedItems)
						: null;

					if (draggedItems.Count > 0 || draggedGroupData != null)
					{
						var json = SharedPlaylistClipboard.PackDragPayload(draggedItems, draggedGroupData);
						dataObject.SetData(SharedPlaylistClipboard.DragGroupFormat, json);
					}
				}

				DragDrop.DoDragDrop(listView, dataObject, DragDropEffects.Move);
			};

			listView.PreviewMouseLeftButtonUp += (s, e) =>
			{
				_draggedRows.Clear();
				_dragSource = null;
				ClearDropHighlight();
			};

			listView.AllowDrop = true;
			listView.DragEnter += (s, e) =>
			{
				if (SharedPlaylistClipboard.SafeGetDataPresent(e.Data, typeof(List<PlaylistTreeRow>)) || SharedPlaylistClipboard.SafeGetDataPresent(e.Data, typeof(PlaylistTreeRow)) ||
					e.Data.GetDataPresent(SharedPlaylistClipboard.DragGroupFormat))
				{
					e.Effects = DragDropEffects.Move;
				}
				else
				{
					e.Effects = DragDropEffects.None;
				}
			};

			listView.DragOver += (s, e) =>
			{
				if (!_scrollViewerByListView.TryGetValue(listView, out var scrollViewer))
				{
					scrollViewer = FindVisualChild<ScrollViewer>(listView);
					if (scrollViewer != null)
						_scrollViewerByListView[listView] = scrollViewer;
				}

				if (scrollViewer != null)
				{
					var pointer = e.GetPosition(listView);
					const double edge = 24;
					if (pointer.Y < edge)
						scrollViewer.LineUp();
					else if (pointer.Y > listView.ActualHeight - edge)
						scrollViewer.LineDown();
				}

				var draggedRows = SharedPlaylistClipboard.SafeGetData(e.Data, typeof(List<PlaylistTreeRow>)) as List<PlaylistTreeRow>;
				if (draggedRows == null || draggedRows.Count == 0)
				{
					var single = SharedPlaylistClipboard.SafeGetData(e.Data, typeof(PlaylistTreeRow)) as PlaylistTreeRow;
					draggedRows = single == null ? new List<PlaylistTreeRow>() : new List<PlaylistTreeRow> { single };
				}

				// Cross-process drag (from another running instance): no in-process rows are
				// available, so derive counts from the serialized JSON payload instead.
				int movingGroupCount;
				int movingItemCount;
				if (draggedRows.Count > 0)
				{
					movingGroupCount = draggedRows.Count(r => r.IsGroup && r.Group != null);
					movingItemCount = draggedRows.Count(r => !r.IsGroup && r.Item != null);
				}
				else
				{
					var crossProcessJson = e.Data.GetData(SharedPlaylistClipboard.DragGroupFormat) as string;
					var crossProcessData = SharedPlaylistClipboard.UnpackDragPayload(crossProcessJson);
					movingGroupCount = crossProcessData?.RootGroupIds.Count ?? 0;
					movingItemCount = crossProcessData != null && movingGroupCount == 0 ? crossProcessData.Items.Count : 0;
				}

				var movingCount = movingGroupCount + movingItemCount;
				if (movingCount == 0)
				{
					e.Effects = DragDropEffects.None;
					dropTargetText.Text = string.Empty;
					ClearDropHighlight();
					return;
				}

				e.Effects = DragDropEffects.Move;
				var targetItem = ItemsControl.ContainerFromElement(listView, e.OriginalSource as DependencyObject) as ListViewItem;
				if (targetItem?.Content is PlaylistTreeRow targetRow)
				{
					if (targetRow.IsGroup && targetRow.Group != null)
					{
						var groupPosition = e.GetPosition(targetItem);
						var zone = groupPosition.Y / Math.Max(targetItem.ActualHeight, 1);
						if (zone < 0.25)
						{
							dropTargetText.Text = movingCount > 1
								? $"Drop {movingCount} rows before group: {targetRow.DisplayTitle}"
								: $"Drop before group: {targetRow.DisplayTitle}";
							ApplyDropHighlight(targetItem, new Thickness(0, 2, 0, 0), false);
						}
						else if (zone > 0.75)
						{
							dropTargetText.Text = movingCount > 1
								? $"Drop {movingCount} rows after group: {targetRow.DisplayTitle}"
								: $"Drop after group: {targetRow.DisplayTitle}";
							ApplyDropHighlight(targetItem, new Thickness(0, 0, 0, 2), false);
						}
						else
						{
							dropTargetText.Text = movingCount > 1
								? $"Drop {movingCount} rows into group: {targetRow.DisplayTitle}"
								: $"Drop into group: {targetRow.DisplayTitle}";
							ApplyDropHighlight(targetItem, new Thickness(2), true);
						}
					}
					else if (targetRow.Item != null)
					{
						if (movingGroupCount > 0 && movingItemCount == 0)
						{
							var parentLabel = string.IsNullOrWhiteSpace(targetRow.ParentGroupId)
								? "root"
								: (GetCurrentEditor()?.Playlist.Groups.FirstOrDefault(g => g.Id == targetRow.ParentGroupId)?.Name ?? "group");
							dropTargetText.Text = movingGroupCount > 1
								? $"Drop {movingGroupCount} groups into level: {parentLabel}"
								: $"Drop group into level: {parentLabel}";
							ApplyDropHighlight(targetItem, new Thickness(0, 2, 0, 2), false);
						}
						else
						{
							var position = e.GetPosition(targetItem);
							bool insertAfter = position.Y > targetItem.ActualHeight / 2;
							dropTargetText.Text = movingCount > 1
								? $"Drop {movingCount} rows {(insertAfter ? "after" : "before")}: {targetRow.DisplayTitle}"
								: $"Drop {(insertAfter ? "after" : "before")}: {targetRow.DisplayTitle}";
							ApplyDropHighlight(targetItem, insertAfter ? new Thickness(0, 0, 0, 2) : new Thickness(0, 2, 0, 0), false);
						}
					}
					else
					{
						dropTargetText.Text = movingCount > 1 ? $"Drop {movingCount} rows at end" : "Drop at end";
						ClearDropHighlight();
					}
				}
				else
				{
					dropTargetText.Text = movingCount > 1 ? $"Drop {movingCount} rows at end" : "Drop at end";
					ClearDropHighlight();
				}

				e.Handled = true;
			};

			listView.DragLeave += (s, e) =>
			{
				dropTargetText.Text = string.Empty;
				ClearDropHighlight();
			};

			listView.Drop += (s, e) =>
			{
				ClearDropHighlight();

				var editor = GetCurrentEditor();
				if (editor == null)
					return;

				var draggedRows = SharedPlaylistClipboard.SafeGetData(e.Data, typeof(List<PlaylistTreeRow>)) as List<PlaylistTreeRow>;
				if (draggedRows == null || draggedRows.Count == 0)
				{
					var single = SharedPlaylistClipboard.SafeGetData(e.Data, typeof(PlaylistTreeRow)) as PlaylistTreeRow;
					draggedRows = single == null ? new List<PlaylistTreeRow>() : new List<PlaylistTreeRow> { single };
				}

				List<ClipGroup> movingGroups;
				List<PlaylistItem> movingItems;

				if (draggedRows.Count > 0)
				{
					movingGroups = draggedRows
						.Where(r => r.IsGroup && r.Group != null && editor.Playlist.Groups.Contains(r.Group))
						.Select(r => r.Group!)
						.Distinct()
						.ToList();

					movingItems = draggedRows
						.Where(r => !r.IsGroup && r.Item != null && editor.Playlist.Items.Contains(r.Item))
						.Select(r => r.Item!)
						.Distinct()
						.ToList();
				}
				else
				{
					// Cross-process drop: rehydrate the JSON payload built by the source instance's
					// drag-start handler, since the original PlaylistTreeRow/ClipGroup/PlaylistItem
					// object references cannot marshal between processes.
					var crossProcessJson = e.Data.GetData(SharedPlaylistClipboard.DragGroupFormat) as string;
					var crossProcessData = SharedPlaylistClipboard.UnpackDragPayload(crossProcessJson);
					if (crossProcessData == null || (crossProcessData.Items.Count == 0 && crossProcessData.Groups.Count == 0))
					{
						dropTargetText.Text = string.Empty;
						return;
					}

					// Fresh IDs avoid collisions with anything already present in this instance's playlist.
					SharedPlaylistClipboard.RemapIds(crossProcessData);

					var incomingRootGroupIds = new HashSet<string>(crossProcessData.RootGroupIds, StringComparer.Ordinal);
					foreach (var incomingGroup in crossProcessData.Groups)
					{
						// A group's parent may not have made the trip (e.g. only a nested group was
						// dragged); treat any group whose parent isn't also in this payload as a root.
						if (!string.IsNullOrWhiteSpace(incomingGroup.ParentGroupId) &&
							!crossProcessData.Groups.Any(g => g.Id == incomingGroup.ParentGroupId))
						{
							incomingGroup.ParentGroupId = null;
							incomingRootGroupIds.Add(incomingGroup.Id);
						}

						editor.Playlist.Groups.Add(incomingGroup);
					}

					foreach (var incomingItem in crossProcessData.Items)
					{
						editor.Playlist.Items.Add(incomingItem);
					}

					movingGroups = crossProcessData.Groups.Where(g => incomingRootGroupIds.Contains(g.Id)).ToList();
					movingItems = crossProcessData.Items.Where(i => string.IsNullOrWhiteSpace(i.GroupId)).ToList();
				}

				if (movingGroups.Count == 0 && movingItems.Count == 0)
				{
					dropTargetText.Text = string.Empty;
					return;
				}

				var targetContainer = ItemsControl.ContainerFromElement(listView, e.OriginalSource as DependencyObject) as ListViewItem;
				var targetRow = targetContainer?.Content as PlaylistTreeRow;
				var targetItem = targetRow?.Item;
				var targetGroup = targetRow?.Group;

				if (targetItem != null && movingItems.Contains(targetItem))
				{
					dropTargetText.Text = string.Empty;
					_draggedRows.Clear();
					_dragSource = null;
					return;
				}

				if (targetGroup != null && movingGroups.Contains(targetGroup))
				{
					dropTargetText.Text = string.Empty;
					_draggedRows.Clear();
					_dragSource = null;
					return;
				}

				bool IsDescendantOf(string candidateDescendantId, string ancestorId)
				{
					var groupsById = editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
					var current = candidateDescendantId;
					while (!string.IsNullOrWhiteSpace(current))
					{
						if (string.Equals(current, ancestorId, StringComparison.Ordinal))
							return true;

						if (!groupsById.TryGetValue(current, out var group) || string.IsNullOrWhiteSpace(group.ParentGroupId))
							break;

						current = group.ParentGroupId!;
					}

					return false;
				}

				string? targetParentGroupId;
				string? anchorGroupId = null;
				bool anchorInsertAfter = false;
				bool nestIntoTargetGroup = false;

				if (targetRow is { IsGroup: true, Group: not null })
				{
					double zone = 0.5;
					if (targetContainer != null)
					{
						var groupDropPosition = e.GetPosition(targetContainer);
						zone = groupDropPosition.Y / Math.Max(targetContainer.ActualHeight, 1);
					}

					if (movingGroups.Count == 0)
					{
						nestIntoTargetGroup = true;
						targetParentGroupId = targetRow.Group.Id;
					}
					else if (zone < 0.25)
					{
						anchorGroupId = targetRow.Group.Id;
						anchorInsertAfter = false;
						targetParentGroupId = targetRow.Group.ParentGroupId;
					}
					else if (zone > 0.75)
					{
						anchorGroupId = targetRow.Group.Id;
						anchorInsertAfter = true;
						targetParentGroupId = targetRow.Group.ParentGroupId;
					}
					else
					{
						nestIntoTargetGroup = true;
						targetParentGroupId = targetRow.Group.Id;
					}
				}
				else if (targetRow is { IsGroup: false, ParentGroupId: not null })
				{
					targetParentGroupId = targetRow.ParentGroupId;
				}
				else
				{
					targetParentGroupId = null;
				}

				static void ReorderWithAnchor<T>(List<T> list, List<T> moving, T? anchor, bool insertAfter, bool appendToEnd)
				{
					if (moving.Count == 0)
						return;

					var orderedMoving = moving.OrderBy(x => list.IndexOf(x)).ToList();
					int anchorIndex;
					if (appendToEnd || anchor == null)
					{
						anchorIndex = list.Count;
					}
					else
					{
						anchorIndex = list.IndexOf(anchor);
						if (anchorIndex < 0)
							anchorIndex = list.Count;
						if (insertAfter)
							anchorIndex++;
					}

					var removedBeforeAnchor = orderedMoving.Count(x =>
					{
						var idx = list.IndexOf(x);
						return idx >= 0 && idx < anchorIndex;
					});

					foreach (var x in orderedMoving)
					{
						list.Remove(x);
					}

					var insertIndex = Math.Max(0, anchorIndex - removedBeforeAnchor);
					for (int i = 0; i < orderedMoving.Count; i++)
					{
						list.Insert(Math.Min(insertIndex + i, list.Count), orderedMoving[i]);
					}
				}

				var reparentedGroups = new List<ClipGroup>();
				foreach (var movingGroup in movingGroups)
				{
					if (!string.IsNullOrWhiteSpace(targetParentGroupId) && IsDescendantOf(targetParentGroupId!, movingGroup.Id))
						continue;

					if (!string.IsNullOrWhiteSpace(movingGroup.ParentGroupId))
					{
						var oldParent = editor.Playlist.Groups.FirstOrDefault(g => g.Id == movingGroup.ParentGroupId);
						oldParent?.ChildGroupIds.Remove(movingGroup.Id);
					}

					movingGroup.ParentGroupId = targetParentGroupId;
					reparentedGroups.Add(movingGroup);
				}

				if (reparentedGroups.Count > 0)
				{
					if (string.IsNullOrWhiteSpace(targetParentGroupId))
					{
						var rootList = editor.Playlist.Groups;
						ClipGroup? rootAnchor = !string.IsNullOrWhiteSpace(anchorGroupId)
							? rootList.FirstOrDefault(g => g.Id == anchorGroupId)
							: null;
						ReorderWithAnchor(rootList, reparentedGroups, rootAnchor, anchorInsertAfter, appendToEnd: rootAnchor == null);
					}
					else
					{
						var newParent = editor.Playlist.Groups.FirstOrDefault(g => g.Id == targetParentGroupId);
						if (newParent != null)
						{
							foreach (var g in reparentedGroups)
							{
								if (!newParent.ChildGroupIds.Contains(g.Id))
									newParent.ChildGroupIds.Add(g.Id);
							}

							var movingIds = reparentedGroups.Select(g => g.Id).ToList();
							string? childAnchorId = !nestIntoTargetGroup && !string.IsNullOrWhiteSpace(anchorGroupId)
								? anchorGroupId
								: null;
							ReorderWithAnchor(newParent.ChildGroupIds, movingIds, childAnchorId, anchorInsertAfter, appendToEnd: childAnchorId == null);
						}
					}
				}

				foreach (var movingItem in movingItems)
				{
					movingItem.GroupId = targetParentGroupId;
				}

				if (movingItems.Count > 0)
				{
					var items = editor.Playlist.Items;
					var targetIndex = targetItem != null ? items.IndexOf(targetItem) : items.Count;
					if (targetItem == null && targetParentGroupId != null)
					{
						var firstInGroup = items.IndexOf(items.FirstOrDefault(i => i.GroupId == targetParentGroupId && !movingItems.Contains(i))!);
						if (firstInGroup >= 0)
							targetIndex = firstInGroup;
					}
					if (targetContainer != null && targetItem != null)
					{
						var position = e.GetPosition(targetContainer);
						if (position.Y > targetContainer.ActualHeight / 2)
							targetIndex++;
					}

					var movingIndexes = movingItems.Select(i => items.IndexOf(i)).Where(i => i >= 0).OrderBy(i => i).ToList();
					if (movingIndexes.Count > 0)
					{
						var removedBeforeTarget = movingIndexes.Count(i => i < targetIndex);
						var insertIndex = Math.Max(0, targetIndex - removedBeforeTarget);
						var orderedMoving = movingItems.OrderBy(i => items.IndexOf(i)).ToList();

						foreach (var movingItem in orderedMoving)
						{
							items.Remove(movingItem);
						}

						for (int i = 0; i < orderedMoving.Count; i++)
						{
							items.Insert(insertIndex + i, orderedMoving[i]);
						}
					}
				}

				foreach (var group in editor.Playlist.Groups)
				{
					group.ItemIds.Clear();
				}

				foreach (var playlistItem in editor.Playlist.Items.Where(i => !string.IsNullOrWhiteSpace(i.GroupId)))
				{
					if (editor.Playlist.Groups.FirstOrDefault(g => g.Id == playlistItem.GroupId) is ClipGroup parentGroup && !parentGroup.ItemIds.Contains(playlistItem.ItemId))
					{
						parentGroup.ItemIds.Add(playlistItem.ItemId);
					}
				}

				if (PlaylistTabs.SelectedItem is TabItem tab)
				{
					RefreshTreeRowsForTab(tab);
					if (_tabListViews.TryGetValue(tab, out var activeListView))
					{
						activeListView.SelectedItems.Clear();
						var refreshedRows = activeListView.Items
							.OfType<PlaylistTreeRow>()
							.Where(r => (r.Group != null && movingGroups.Contains(r.Group)) || (r.Item != null && movingItems.Contains(r.Item)))
							.ToList();

						foreach (var refreshedRow in refreshedRows)
						{
							activeListView.SelectedItems.Add(refreshedRow);
						}

						if (refreshedRows.Count > 0)
							activeListView.ScrollIntoView(refreshedRows[0]);
					}
				}

				UpdateStatusBar();
				var movedRowCount = movingGroups.Count + movingItems.Count;
				StatusText.Text = movedRowCount == 1 ? "Moved 1 row" : $"Moved {movedRowCount} rows";

				dropTargetText.Text = string.Empty;
				_draggedRows.Clear();
				_dragSource = null;
			};

			// Context menu
			var contextMenu = new ContextMenu();
			contextMenu.Items.Add(new MenuItem { Header = "Cu_t", InputGestureText = "Ctrl+X", Command = ApplicationCommands.Cut });
			contextMenu.Items.Add(new MenuItem { Header = "_Copy", InputGestureText = "Ctrl+C", Command = ApplicationCommands.Copy });
			contextMenu.Items.Add(new MenuItem { Header = "_Paste", InputGestureText = "Ctrl+V", Command = ApplicationCommands.Paste });
			contextMenu.Items.Add(new Separator());
			var deleteMenuItem = new MenuItem { Header = "_Delete", InputGestureText = "Del" };
			deleteMenuItem.Click += MenuDelete_Click;
			contextMenu.Items.Add(deleteMenuItem);
			contextMenu.Items.Add(new Separator());
			var setDurationMenuItem = new MenuItem { Header = "Set _Duration..." };
			setDurationMenuItem.Click += SetDurationMenuItem_Click;
			contextMenu.Items.Add(setDurationMenuItem);
			contextMenu.Items.Add(new Separator());
			var groupMenuItem = new MenuItem { Header = "_Group Selected" };
			groupMenuItem.Click += MenuGroupSelected_Click;
			contextMenu.Items.Add(groupMenuItem);
			var ungroupMenuItem = new MenuItem { Header = "_Ungroup" };
			ungroupMenuItem.Click += MenuUngroup_Click;
			contextMenu.Items.Add(ungroupMenuItem);
			var renameGroupMenuItem = new MenuItem { Header = "_Rename Group" };
			renameGroupMenuItem.Click += MenuRenameGroup_Click;
			contextMenu.Items.Add(renameGroupMenuItem);
			listView.ContextMenu = contextMenu;

			// Command bindings for ListView
			listView.CommandBindings.Add(new CommandBinding(ApplicationCommands.Delete, (s, e) => MenuDelete_Click(s, e)));
			listView.CommandBindings.Add(new CommandBinding(ApplicationCommands.Cut, (s, e) => MenuCut_Click(s, e)));
			listView.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (s, e) => MenuCopy_Click(s, e)));
			listView.CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (s, e) => MenuPaste_Click(s, e)));

			// Create tab
			var tab = new TabItem { Content = tabContentGrid };

			var headerPanel = new StackPanel { Orientation = Orientation.Horizontal };
			var headerText = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
			var closeButton = new Button
			{
				Content = "✕",
				Width = 18,
				Height = 18,
				Padding = new Thickness(0),
				FontSize = 10,
				VerticalAlignment = VerticalAlignment.Center,
				ToolTip = "Close Tab"
			};
			closeButton.Click += (s, e) => CloseTab(tab);
			headerPanel.Children.Add(headerText);
			headerPanel.Children.Add(closeButton);
			tab.Header = headerPanel;

			_tabEditors[tab] = editor;
			_tabFilePaths[tab] = null;
			_tabHeaderTextBlocks[tab] = headerText;
			_tabTreeRows[tab] = treeRows;
			_tabListViews[tab] = listView;
			_expandedGroupIdsByTab[tab] = new HashSet<string>(StringComparer.Ordinal);

			PlaylistTabs.Items.Add(tab);
			PlaylistTabs.SelectedItem = tab;
			RefreshTreeRowsForTab(tab);
			UpdateStatusBar();
		}

		private void CloseTab(TabItem tab)
		{
			if (!_tabEditors.ContainsKey(tab)) return;

			var result = MessageBox.Show("Save changes before closing?", "Close Tab",
				MessageBoxButton.YesNoCancel, MessageBoxImage.Question);

			if (result == MessageBoxResult.Cancel)
				return;

			if (result == MessageBoxResult.Yes)
			{
				PlaylistTabs.SelectedItem = tab;
				MenuSave_Click(tab, new RoutedEventArgs());
			}

			PlaylistTabs.Items.Remove(tab);
			_tabEditors.Remove(tab);
			_tabFilePaths.Remove(tab);
			_tabHeaderTextBlocks.Remove(tab);
			_tabTreeRows.Remove(tab);
			_tabListViews.Remove(tab);
			_expandedGroupIdsByTab.Remove(tab);
			_automationTriggeredKeysByTab.Remove(tab);
			if (_automationStateByTab.TryGetValue(tab, out var automationState))
			{
				automationState.PlaybackWindow?.Close();
				_automationStateByTab.Remove(tab);
			}

			if (PlaylistTabs.Items.Count == 0)
				CreateNewTab("Untitled");
		}

		private EditorPlaylistEditor? GetCurrentEditor()
		{
			if (PlaylistTabs.SelectedItem is TabItem tab && _tabEditors.TryGetValue(tab, out var editor))
				return editor;
			return null;
		}

		private ListView? GetCurrentListView()
		{
			if (PlaylistTabs.SelectedItem is TabItem tab && _tabListViews.TryGetValue(tab, out var listView))
				return listView;
			return null;
		}

		private void SetTabHeaderText(TabItem tab, string text)
		{
			if (_tabHeaderTextBlocks.TryGetValue(tab, out var textBlock))
				textBlock.Text = text;
		}

		private void InitializeSessionSnapshotTimer()
		{
			_sessionSnapshotTimer.Interval = TimeSpan.FromSeconds(10);
			_sessionSnapshotTimer.Tick += (_, __) => TrySaveSessionSnapshot();
			_sessionSnapshotTimer.Start();
			TrySaveSessionSnapshot();
		}

		private bool TryPromptAndRestoreSessionSnapshot()
		{
			try
			{
				if (!Directory.Exists(SessionDirectory))
					return false;
				var recovered = new List<(string Path, SessionSnapshot Snapshot)>();
				foreach (var path in Directory.GetFiles(SessionDirectory, "session-snapshot*.json"))
				{
					try
					{
						var saved = JsonSerializer.Deserialize<SessionSnapshot>(File.ReadAllText(path));
						if (saved == null || saved.Tabs.Count == 0)
							continue;
						var active = false;
						if (saved.OwnerProcessId > 0)
						{
							try
							{
								using var owner = System.Diagnostics.Process.GetProcessById(saved.OwnerProcessId);
								active = !owner.HasExited && owner.StartTime.ToUniversalTime().Ticks == saved.OwnerStartTicks;
							}
							catch (ArgumentException) { }
						}
						if (!active)
							recovered.Add((path, saved));
					}
					catch (Exception ex)
					{
						System.Diagnostics.Debug.WriteLine($"[PLAYLIST-EDITOR] Ignoring unreadable session {path}: {ex.Message}");
					}
				}
				if (recovered.Count == 0)
					return false;
				recovered = recovered.OrderBy(x => x.Snapshot.SavedUtc).ToList();
				var snapshot = new SessionSnapshot
				{
					Tabs = recovered.SelectMany(x => x.Snapshot.Tabs).ToList(),
					SelectedTabIndex = recovered.Last().Snapshot.SelectedTabIndex + recovered.Take(recovered.Count - 1).Sum(x => x.Snapshot.Tabs.Count)
				};

				var prompt = MessageBox.Show(this,
					"A previous Playlist Editor session was found. Restore it now?",
					"Restore Previous Session",
					MessageBoxButton.YesNo,
					MessageBoxImage.Question);
				if (prompt != MessageBoxResult.Yes)
					return false;

				_isRestoringSessionSnapshot = true;
				try
				{
					// Remove the initial placeholder tab before rehydrating snapshot tabs.
					if (PlaylistTabs.Items.Count > 0 && PlaylistTabs.Items[0] is TabItem firstTab)
					{
						_tabEditors.Remove(firstTab);
						_tabFilePaths.Remove(firstTab);
						_tabHeaderTextBlocks.Remove(firstTab);
						_tabTreeRows.Remove(firstTab);
						_tabListViews.Remove(firstTab);
						_expandedGroupIdsByTab.Remove(firstTab);
						PlaylistTabs.Items.Remove(firstTab);
					}

					foreach (var tabSnapshot in snapshot.Tabs)
					{
						CreateNewTab(tabSnapshot.Name, tabSnapshot.Playlist ?? new Playlist { Name = tabSnapshot.Name });
						if (PlaylistTabs.SelectedItem is TabItem restoredTab)
						{
							_tabFilePaths[restoredTab] = tabSnapshot.FilePath;
							SetTabHeaderText(restoredTab, tabSnapshot.Name);
							RefreshTreeRowsForTab(restoredTab);
						}
					}

					if (PlaylistTabs.Items.Count > 0)
					{
						var selectedIndex = Math.Clamp(snapshot.SelectedTabIndex, 0, PlaylistTabs.Items.Count - 1);
						PlaylistTabs.SelectedIndex = selectedIndex;
					}

					_restoredSnapshotPaths.AddRange(recovered.Select(x => x.Path));
					StatusText.Text = "Restored previous editor sessions";
					UpdateStatusBar();
					return true;
				}
				finally
				{
					_isRestoringSessionSnapshot = false;
				}
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"[PLAYLIST-EDITOR] Session restore prompt failed: {ex.Message}");
				return false;
			}
		}

		private void TrySaveSessionSnapshot()
		{
			if (_isRestoringSessionSnapshot)
				return;

			try
			{
				var snapshot = new SessionSnapshot
				{
					SavedUtc = DateTime.UtcNow,
					OwnerProcessId = Environment.ProcessId,
					OwnerStartTicks = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks,
					SelectedTabIndex = PlaylistTabs.SelectedIndex,
					Tabs = new List<SessionTabSnapshot>()
				};

				foreach (var tab in _tabEditors.Keys)
				{
					var editor = _tabEditors[tab];
					var tabName = _tabHeaderTextBlocks.TryGetValue(tab, out var header)
						? header.Text
						: (editor.Playlist.Name ?? "Untitled");

					snapshot.Tabs.Add(new SessionTabSnapshot
					{
						Name = string.IsNullOrWhiteSpace(tabName) ? "Untitled" : tabName,
						FilePath = _tabFilePaths.TryGetValue(tab, out var path) ? path : null,
						Playlist = editor.Playlist
					});
				}

				var dir = Path.GetDirectoryName(SessionSnapshotPath);
				if (!string.IsNullOrWhiteSpace(dir))
					Directory.CreateDirectory(dir);

				var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
				var tempPath = SessionSnapshotPath + ".tmp";
				using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
				{
					var bytes = System.Text.Encoding.UTF8.GetBytes(json);
					stream.Write(bytes);
					stream.Flush(true);
				}
				File.Move(tempPath, SessionSnapshotPath, true);
				foreach (var restoredPath in _restoredSnapshotPaths)
					File.Delete(restoredPath);
				_restoredSnapshotPaths.Clear();
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"[PLAYLIST-EDITOR] Session snapshot save failed: {ex.Message}");
			}
		}

		private void InitializeAutomationTimer()
		{
			_automationTimer = new System.Windows.Threading.DispatcherTimer
			{
				Interval = TimeSpan.FromSeconds(1)
			};
			_automationTimer.Tick += AutomationTimer_Tick;
			_automationEnabled = true;
			_automationTimer.Start();
		}

		private void InitializeLiveInputPolling()
		{
			_liveInputPollTimer.Interval = TimeSpan.FromMilliseconds(Random.Shared.Next(300, 1200));
			_liveInputPollTimer.Tick += LiveInputPollTimer_Tick;
			_liveInputPollTimer.Start();
		}

		private async void LiveInputPollTimer_Tick(object? sender, EventArgs e)
		{
			if (_liveInputPollInFlight)
				return;

			_liveInputPollInFlight = true;
			try
			{
				var success = await PollLiveInputsAsync().ConfigureAwait(true);
				UpdateLiveInputPollInterval(success);
			}
			finally
			{
				_liveInputPollInFlight = false;
			}
		}

		private void UpdateLiveInputPollInterval(bool success)
		{
			if (success)
			{
				_liveInputPollFailureCount = 0;
				_liveInputPollTimer.Interval = LiveInputPollBaseInterval;
				return;
			}

			_liveInputPollFailureCount = Math.Min(_liveInputPollFailureCount + 1, 5);
			var multiplier = 1 << (_liveInputPollFailureCount - 1);
			var baseDelayMs = (int)LiveInputPollBaseInterval.TotalMilliseconds;
			var maxDelayMs = (int)LiveInputPollMaxInterval.TotalMilliseconds;
			var delayMs = Math.Min(baseDelayMs * multiplier, maxDelayMs);
			var jitterMs = Random.Shared.Next(100, 450);
			_liveInputPollTimer.Interval = TimeSpan.FromMilliseconds(Math.Min(delayMs + jitterMs, maxDelayMs));
		}

		private async Task<bool> PollLiveInputsAsync()
		{
			try
			{
				using var pollClient = new NamedPipeIpcClient(LiveStatusPipeName);
				await pollClient.ConnectAsync(timeoutMs: 1200).ConfigureAwait(true);

				if (!pollClient.IsConnected)
					return false;

				var response = await pollClient.SendAsync(new IpcCommand(IpcCommandType.PlaybackStatus), timeoutMs: 1200).ConfigureAwait(true);
				if (response == null || !response.Success || !response.Payload.HasValue || response.Payload.Value.ValueKind != JsonValueKind.Object)
					return false;

				var payload = response.Payload.Value;
				if (!payload.TryGetProperty("liveInputs", out var liveInputsEl) || liveInputsEl.ValueKind != JsonValueKind.Array)
					return true;

				bool changed = false;
				foreach (var liveEl in liveInputsEl.EnumerateArray())
				{
					if (liveEl.ValueKind != JsonValueKind.Object)
						continue;

					if (!liveEl.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
						continue;

					if (!liveEl.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
						continue;

					var id = idEl.GetString();
					var name = nameEl.GetString();
					if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
						continue;

					if (!_liveInputNamesById.TryGetValue(id!, out var existing) || !string.Equals(existing, name, StringComparison.Ordinal))
					{
						_liveInputNamesById[id!] = name!;
						changed = true;
					}
				}

				if (!changed)
					return true;

				foreach (var tab in _tabEditors.Keys.ToList())
				{
					if (!_tabEditors.TryGetValue(tab, out var editor))
						continue;

					bool editorChanged = false;
					foreach (var item in editor.Playlist.Items.Where(i => i.IsLive && !string.IsNullOrWhiteSpace(i.Id)))
					{
						if (_liveInputNamesById.TryGetValue(item.Id, out var liveName) && !string.Equals(item.Title, liveName, StringComparison.Ordinal))
						{
							item.Title = liveName;
							editorChanged = true;
						}
					}

					if (editorChanged)
						RefreshTreeRowsForTab(tab);
				}

				return true;
			}
			catch
			{
				// Keep polling resilient; user can still add manual live feeds if server is unavailable.
				return false;
			}
		}

		private void StartAutomation()
		{
			if (_automationEnabled)
				return;

			if (PlaylistTabs.SelectedItem is not TabItem tab || !_tabEditors.TryGetValue(tab, out var editor) || editor.Playlist.Items.Count == 0)
			{
				StatusText.Text = "Add playlist items before starting automation";
				return;
			}

			_automationEnabled = true;
			_automationTimer?.Start();
			StatusText.Text = "Scheduling automation started";
			UpdateStatusBar();
		}

		private void StopAutomation()
		{
			if (!_automationEnabled)
				return;

			_automationEnabled = false;
			_automationTimer?.Stop();
			CloseAllAutomationPlaybackWindows();
			StatusText.Text = "Scheduling automation stopped";
			UpdateStatusBar();
		}

		private void MenuStartAutomation_Click(object sender, RoutedEventArgs e)
		{
			StartAutomation();
		}

		private void MenuStopAutomation_Click(object sender, RoutedEventArgs e)
		{
			StopAutomation();
		}

		private void AutomationTimer_Tick(object? sender, EventArgs e)
		{
			if (!_automationEnabled)
				return;

			if (PlaylistTabs.SelectedItem is not TabItem tab || !_tabEditors.TryGetValue(tab, out var editor))
				return;

			if (IsAutomationPlaybackActive(tab))
			{
				UpdateStatusBar();
				return;
			}

			var now = DateTime.Now;
			var dueCandidate = GetDueCandidate(editor, tab, now);
			if (dueCandidate == null)
			{
				UpdateStatusBar();
				return;
			}

			if (dueCandidate.Row.Item == null)
				return;

			PlayScheduledItem(tab, editor, dueCandidate.Row, dueCandidate.TriggerKey);
			UpdateStatusBar();
		}

		private DueScheduleCandidate? GetDueCandidate(EditorPlaylistEditor editor, TabItem tab, DateTime now)
		{
			if (!_tabTreeRows.TryGetValue(tab, out var rows))
				return null;

			if (!_automationTriggeredKeysByTab.TryGetValue(tab, out var triggered))
			{
				triggered = new HashSet<string>(StringComparer.Ordinal);
				_automationTriggeredKeysByTab[tab] = triggered;
			}

			var dueRows = rows
				.Where(r => !r.IsGroup && r.Item != null && IsGroupScheduleAllowed(editor, r.Item!))
				.OrderBy(r => r.SequenceIndex)
				.ToList();

			foreach (var row in dueRows)
			{
				var item = row.Item!;
				if (!IsScheduledForNow(item, now, out var scheduleKey))
					continue;

				if (triggered.Contains(scheduleKey))
					continue;

				triggered.Add(scheduleKey);
				return new DueScheduleCandidate
				{
					Row = row,
					TriggerKey = scheduleKey
				};
			}

			return null;
		}

		private void PlayScheduledItem(TabItem tab, EditorPlaylistEditor editor, PlaylistTreeRow row, string triggerKey)
		{
			ArgumentNullException.ThrowIfNull(row);
			ArgumentNullException.ThrowIfNull(row.Item);

			if (string.IsNullOrWhiteSpace(row.Item.Id) || !File.Exists(row.Item.Id))
			{
				StatusText.Text = $"Automation skipped missing media: {row.Item.Title}";
				return;
			}

			if (!string.IsNullOrWhiteSpace(triggerKey))
			{
				System.Diagnostics.Debug.WriteLine($"[Automation] Triggered {triggerKey} for '{row.Item.Title}'");
			}

			if (_automationStateByTab.TryGetValue(tab, out var previous))
			{
				previous.PlaybackWindow?.Close();
				_automationStateByTab.Remove(tab);
			}

			double durationSeconds = row.DurationSeconds ?? row.Item.DurationSeconds ?? 0;
			if (durationSeconds <= 0)
				durationSeconds = 1;

			var playbackWindow = new OPOP.Editor.VideoEditorWindow(row.Item, editor);
			playbackWindow.Owner = this;
			playbackWindow.Show();
			playbackWindow.Loaded += (_, __) => TryAutoPlayVideoWindow(playbackWindow);

			var state = new AutomationState
			{
				Item = row.Item,
				StartUtc = DateTime.UtcNow,
				EndUtc = DateTime.UtcNow.AddSeconds(durationSeconds),
				PlaybackWindow = playbackWindow
			};
			_automationStateByTab[tab] = state;

			playbackWindow.Closed += (_, __) =>
			{
				if (_automationStateByTab.TryGetValue(tab, out var currentState) && currentState.PlaybackWindow == playbackWindow)
				{
					_automationStateByTab.Remove(tab);
					UpdateStatusBar();
				}
			};

			StatusText.Text = $"Automation playing: {row.Item.Title}";
		}

		private static void TryAutoPlayVideoWindow(OPOP.Editor.VideoEditorWindow playbackWindow)
		{
			ArgumentNullException.ThrowIfNull(playbackWindow);

			if (playbackWindow.FindName("BtnPlayPause") is not Button button)
				return;

			button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
		}

		private bool IsAutomationPlaybackActive(TabItem tab)
		{
			if (!_automationStateByTab.TryGetValue(tab, out var state))
				return false;

			if (state.PlaybackWindow == null)
				return DateTime.UtcNow < state.EndUtc;

			if (!state.PlaybackWindow.IsVisible)
			{
				_automationStateByTab.Remove(tab);
				return false;
			}

			return true;
		}

		private void CloseAllAutomationPlaybackWindows()
		{
			foreach (var state in _automationStateByTab.Values)
			{
				state.PlaybackWindow?.Close();
			}

			_automationStateByTab.Clear();
		}

		private bool IsGroupScheduleAllowed(EditorPlaylistEditor editor, PlaylistItem item)
		{
			if (string.IsNullOrWhiteSpace(item.GroupId))
				return true;

			var groupsById = editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
			var now = DateTime.Now;
			var currentGroupId = item.GroupId;
			while (!string.IsNullOrWhiteSpace(currentGroupId))
			{
				if (!groupsById.TryGetValue(currentGroupId!, out var group))
					break;

				if (!group.Enabled)
					return false;

				if (group.DaysOfWeek != DayOfWeekFlags.None)
				{
					var dayFlag = ToDayFlag(now.DayOfWeek);
					if ((group.DaysOfWeek & dayFlag) == 0)
						return false;
				}

				if (group.PlayTime.HasValue)
				{
					var t = group.PlayTime.Value;
					if (t.Hours != now.Hour || t.Minutes != now.Minute || t.Seconds != now.Second)
						return false;
				}

				currentGroupId = group.ParentGroupId;
			}

			return true;
		}

		private static bool IsScheduledForNow(PlaylistItem item, DateTime now, out string scheduleKey)
		{
			scheduleKey = string.Empty;

			if (item.Skip)
				return false;

			if (item.ScheduledStart.HasValue)
			{
				var scheduled = item.ScheduledStart.Value;
				if (scheduled.Date == now.Date && scheduled.Hour == now.Hour && scheduled.Minute == now.Minute && scheduled.Second == now.Second)
				{
					scheduleKey = $"item:{item.Id}:datetime:{scheduled:yyyyMMddHHmmss}";
					return true;
				}
			}

			if (item.PlayTime.HasValue)
			{
				if (item.DaysOfWeek != DayOfWeekFlags.None)
				{
					var dayFlag = ToDayFlag(now.DayOfWeek);
					if ((item.DaysOfWeek & dayFlag) == 0)
						return false;
				}

				var playTime = item.PlayTime.Value;
				if (playTime.Hours == now.Hour && playTime.Minutes == now.Minute && playTime.Seconds == now.Second)
				{
					scheduleKey = $"item:{item.Id}:recurring:{now:yyyyMMddHHmmss}";
					return true;
				}
			}

			return false;
		}

		private static DayOfWeekFlags ToDayFlag(DayOfWeek day)
		{
			return day switch
			{
				DayOfWeek.Sunday => DayOfWeekFlags.Sunday,
				DayOfWeek.Monday => DayOfWeekFlags.Monday,
				DayOfWeek.Tuesday => DayOfWeekFlags.Tuesday,
				DayOfWeek.Wednesday => DayOfWeekFlags.Wednesday,
				DayOfWeek.Thursday => DayOfWeekFlags.Thursday,
				DayOfWeek.Friday => DayOfWeekFlags.Friday,
				DayOfWeek.Saturday => DayOfWeekFlags.Saturday,
				_ => DayOfWeekFlags.None
			};
		}

		private string GetNextScheduledDisplay(TabItem tab, DateTime now)
		{
			if (!_tabTreeRows.TryGetValue(tab, out var rows))
				return string.Empty;

			DateTime? best = null;
			string bestTitle = string.Empty;

			foreach (var row in rows.Where(r => !r.IsGroup && r.Item != null))
			{
				var item = row.Item!;
				DateTime? candidate = null;

				if (item.ScheduledStart.HasValue)
				{
					candidate = item.ScheduledStart.Value;
					if (candidate < now)
						candidate = candidate.Value.AddDays(1);
				}
				else if (item.PlayTime.HasValue)
				{
					candidate = now.Date.Add(item.PlayTime.Value);
					if (candidate < now)
						candidate = candidate.Value.AddDays(1);
				}

				if (candidate.HasValue && (!best.HasValue || candidate.Value < best.Value))
				{
					best = candidate;
					bestTitle = item.Title ?? "[No Title]";
				}
			}

			if (!best.HasValue)
				return string.Empty;

			return $"{bestTitle} @ {best.Value:ddd HH:mm:ss}";
		}

		private void CaptureExpandedGroupState(TabItem tab, ObservableCollection<PlaylistTreeRow> rows)
		{
			if (!_expandedGroupIdsByTab.TryGetValue(tab, out var expandedIds))
			{
				expandedIds = new HashSet<string>(StringComparer.Ordinal);
				_expandedGroupIdsByTab[tab] = expandedIds;
			}

			if (rows.Count == 0)
				return;

			expandedIds.Clear();
			foreach (var row in rows)
			{
				if (!row.IsGroup || row.Group == null)
					continue;

				if (row.Group.IsExpanded)
					expandedIds.Add(row.Group.Id);
			}
		}

		private void RefreshTreeRowsForTab(TabItem tab)
		{
			if (!_tabEditors.TryGetValue(tab, out var editor) || !_tabTreeRows.TryGetValue(tab, out var rows))
				return;

			NormalizeImageCardDefaults(editor);
			CaptureExpandedGroupState(tab, rows);
			rows.Clear();
			int sequence = 0;
			double cumulativePlaySeconds = 0;

			var groupsById = editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
			var rootGroups = editor.Playlist.Groups
				.Where(g => string.IsNullOrWhiteSpace(g.ParentGroupId) || !groupsById.ContainsKey(g.ParentGroupId!))
				.ToList();

			var orderedLeafItems = new List<PlaylistItem>();

			foreach (var group in rootGroups)
			{
				AddGroupRows(tab, group, null, 0, rows, editor, groupsById, ref sequence, ref cumulativePlaySeconds, orderedLeafItems);
			}

			foreach (var item in editor.Playlist.Items.Where(i => string.IsNullOrWhiteSpace(i.GroupId)))
			{
				sequence++;
				rows.Add(CreateItemRow(item, null, 0, sequence, cumulativePlaySeconds));
				orderedLeafItems.Add(item);
				// Only add to cumulative if not skipped, and account for trim points
				if (!item.Skip)
				{
					cumulativePlaySeconds += GetEffectiveItemDuration(item);
				}
			}

		}

		private void AddGroupRows(
			TabItem tab,
			ClipGroup group,
			string? parentGroupId,
			int depth,
			ObservableCollection<PlaylistTreeRow> rows,
			EditorPlaylistEditor editor,
			Dictionary<string, ClipGroup> groupsById,
			ref int sequence,
			ref double cumulativePlaySeconds,
			List<PlaylistItem> orderedLeafItems)
		{
			if (_expandedGroupIdsByTab.TryGetValue(tab, out var expandedIds) && expandedIds.Count > 0)
			{
				group.IsExpanded = expandedIds.Contains(group.Id);
			}

			rows.Add(new PlaylistTreeRow
			{
				IsGroup = true,
				Group = group,
				ParentGroupId = parentGroupId,
				Depth = depth,
				IsExpanded = group.IsExpanded,
				DisplayTitle = group.Name,
				ScheduledDisplay = FormatScheduled(group.DaysOfWeek, group.PlayTime),
				GroupTotalDurationSeconds = CalculateGroupTotalDuration(group, editor)
			});

			if (!group.IsExpanded)
				return;

			foreach (var childGroupId in group.ChildGroupIds)
			{
				if (groupsById.TryGetValue(childGroupId, out var childGroup))
				{
					AddGroupRows(tab, childGroup, group.Id, depth + 1, rows, editor, groupsById, ref sequence, ref cumulativePlaySeconds, orderedLeafItems);
				}
			}

			var availableById = editor.Playlist.Items
				.Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal))
				.GroupBy(i => i.ItemId, StringComparer.Ordinal)
				.ToDictionary(g => g.Key, g => new Queue<PlaylistItem>(g), StringComparer.Ordinal);
			var renderedItems = new HashSet<PlaylistItem>();

			foreach (var itemId in group.ItemIds)
			{
				if (string.IsNullOrWhiteSpace(itemId))
					continue;

				if (!availableById.TryGetValue(itemId, out var queue) || queue.Count == 0)
					continue;

					var item = queue.Dequeue();
					if (!renderedItems.Add(item))
						continue;

					sequence++;
					rows.Add(CreateItemRow(item, group.Id, depth + 1, sequence, cumulativePlaySeconds));
					orderedLeafItems.Add(item);
					// Only add to cumulative if not skipped, and account for trim points
					if (!item.Skip)
					{
						cumulativePlaySeconds += GetEffectiveItemDuration(item);
					}
				}

			foreach (var item in editor.Playlist.Items.Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal)))
			{
				if (!renderedItems.Add(item))
					continue;

				sequence++;
				rows.Add(CreateItemRow(item, group.Id, depth + 1, sequence, cumulativePlaySeconds));
				orderedLeafItems.Add(item);
				// Only add to cumulative if not skipped, and account for trim points
				if (!item.Skip)
				{
					cumulativePlaySeconds += GetEffectiveItemDuration(item);
				}
			}
		}

		private PlaylistTreeRow CreateItemRow(PlaylistItem item, string? parentGroupId, int depth, int sequence, double willPlaySeconds)
		{
			double markIn = Math.Max(0, item.InPointSeconds ?? 0);
			double duration = item.DurationSeconds ?? 0;
			double markOut = item.OutPointSeconds.HasValue && item.OutPointSeconds.Value > markIn
				? item.OutPointSeconds.Value
				: markIn + duration;
			double effectiveDuration = markOut > markIn ? (markOut - markIn) : duration;

				return new PlaylistTreeRow
				{
					IsGroup = false,
					Item = item,
					ParentGroupId = parentGroupId,
					Depth = depth,
					SequenceIndex = sequence,
					IsExpanded = false,
					DisplayTitle = item.Title ?? "[No Title]",
					MarkInSeconds = markIn,
					MarkOutSeconds = markOut,
					DurationSeconds = effectiveDuration,
					ScheduledDisplay = item.ScheduledStart?.ToString("ddd HH:mm:ss") ?? string.Empty,
					WillPlaySeconds = willPlaySeconds,
					WillPlayAtDisplay = item.Skip ? string.Empty : DateTime.Now.AddSeconds(willPlaySeconds).ToString("ddd HH:mm:ss")
				};
			}

			/// <summary>
			/// Calculate the effective playback duration for an item, accounting for trim points.
			/// If trim points (in/out) are set, use the trimmed duration; otherwise use full DurationSeconds.
			/// </summary>
			private double GetEffectiveItemDuration(PlaylistItem item)
			{
				if (item.OutPointSeconds.HasValue && item.OutPointSeconds > (item.InPointSeconds ?? 0))
				{
					// Use trimmed duration (out - in)
					return item.OutPointSeconds.Value - (item.InPointSeconds ?? 0);
				}

				// Fall back to full duration
				return item.DurationSeconds ?? 0;
			}

			/// <summary>
			/// Calculate the total duration of all items in a group (direct children only, not nested groups).
			/// Accounts for trim points on individual items.
			/// </summary>
			private double CalculateGroupTotalDuration(ClipGroup group, EditorPlaylistEditor editor)
			{
				double total = 0;

				// Get all items belonging to this group
				var groupItems = editor.Playlist.Items
					.Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal))
					.ToList();

				foreach (var item in groupItems)
				{
					if (!item.Skip)
					{
						total += GetEffectiveItemDuration(item);
					}
				}

				return total;
			}

		private static string FormatScheduled(DayOfWeekFlags dayFlags, TimeSpan? time)
		{
			if (dayFlags == DayOfWeekFlags.None && time == null)
				return string.Empty;

			string dayText = dayFlags == DayOfWeekFlags.None ? "No Day" : dayFlags.ToString();
			string timeText = time?.ToString(@"hh\:mm\:ss") ?? "--:--:--";
			return $"{dayText} {timeText}";
		}

		private void UpdateStatusBar()
		{
			var editor = GetCurrentEditor();
			if (editor != null)
			{
				int itemCount = editor.Playlist.Items.Count;
				int groupCount = editor.Playlist.Groups.Count;
				var listView = GetCurrentListView();
				int selectedCount = listView?.SelectedItems.Count ?? 0;

				string baseText = selectedCount > 0
					? $"{itemCount} items | {groupCount} groups | {selectedCount} selected"
					: $"{itemCount} items | {groupCount} groups";

				if (_automationEnabled && PlaylistTabs.SelectedItem is TabItem tab)
				{
					if (_automationStateByTab.TryGetValue(tab, out var state) && state.Item != null && DateTime.UtcNow < state.EndUtc)
					{
						var remaining = state.EndUtc - DateTime.UtcNow;
						baseText += $" | Auto: {state.Item.Title} ({remaining:hh\\:mm\\:ss} left)";
					}
					else
					{
						var nextInfo = GetNextScheduledDisplay(tab, DateTime.Now);
						if (!string.IsNullOrWhiteSpace(nextInfo))
						{
							baseText += $" | Next: {nextInfo}";
						}
					}
				}

				StatusItemCount.Text = baseText;
			}
		}

		// File menu
		private void MenuNew_Click(object sender, RoutedEventArgs e)
		{
			CreateNewTab("Untitled");
			StatusText.Text = "New playlist created";
		}

		private void RestoreLastSessionPlaylist()
		{
			try
			{
				var settings = _settingsService.GetSettings();
				var lastPath = !string.IsNullOrWhiteSpace(settings.PlaylistEditorLastPlaylistPath)
					? settings.PlaylistEditorLastPlaylistPath
					: settings.LastPlaylistPath;

				if (string.IsNullOrWhiteSpace(lastPath) || !File.Exists(lastPath))
					return;

				var ext = Path.GetExtension(lastPath).ToLowerInvariant();
				Playlist? playlist;
				if (ext == ".ch1_xml" || ext == ".xml")
				{
					playlist = OPOP.Core.Parsing.MagicSoftXmlParser.LoadFromMagicSoft(lastPath);
				}
				else
				{
					var json = File.ReadAllText(lastPath);
					playlist = JsonSerializer.Deserialize<Playlist>(json);
				}

				if (playlist == null)
					return;

				if (PlaylistTabs.Items.Count > 0 && PlaylistTabs.Items[0] is TabItem firstTab)
				{
					_tabEditors.Remove(firstTab);
					_tabFilePaths.Remove(firstTab);
					_tabHeaderTextBlocks.Remove(firstTab);
					_tabTreeRows.Remove(firstTab);
					_tabListViews.Remove(firstTab);
					_expandedGroupIdsByTab.Remove(firstTab);
					PlaylistTabs.Items.Remove(firstTab);
				}

				CreateNewTab(playlist.Name ?? Path.GetFileNameWithoutExtension(lastPath), playlist);
				if (PlaylistTabs.SelectedItem is TabItem restoredTab)
				{
					_tabFilePaths[restoredTab] = (ext == ".ch1_xml" || ext == ".xml") ? null : lastPath;
					SetTabHeaderText(restoredTab, Path.GetFileNameWithoutExtension(lastPath));
					RefreshTreeRowsForTab(restoredTab);
				}

				StatusText.Text = $"Restored last playlist: {Path.GetFileName(lastPath)}";
			}
			catch (Exception ex)
			{
				System.Diagnostics.Debug.WriteLine($"[PLAYLIST-EDITOR] Restore failed: {ex.Message}");
			}
		}

		private async void MenuOpen_Click(object sender, RoutedEventArgs e)
		{
			var dlg = new OpenFileDialog
			{
				Filter = "Playlist Files|*.json;*.xml;*.ch1_xml|MagicSoft XML|*.ch1_xml;*.xml|Playlist JSON|*.json|All Files|*.*",
				Title = "Open Playlist"
			};

			if (dlg.ShowDialog() == true)
			{
				try
				{
					var ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
					Playlist? playlist = null;

					if (ext == ".ch1_xml" || ext == ".xml")
					{
						playlist = OPOP.Core.Parsing.MagicSoftXmlParser.LoadFromMagicSoft(dlg.FileName);
					}
					else
					{
						var json = File.ReadAllText(dlg.FileName);
						playlist = JsonSerializer.Deserialize<Playlist>(json);
					}

					if (playlist != null)
					{
						CreateNewTab(playlist.Name ?? Path.GetFileNameWithoutExtension(dlg.FileName), playlist);
						if (PlaylistTabs.SelectedItem is TabItem tab)
						{
							_tabFilePaths[tab] = (ext == ".ch1_xml" || ext == ".xml") ? null : dlg.FileName;
							SetTabHeaderText(tab, Path.GetFileNameWithoutExtension(dlg.FileName));
							RefreshTreeRowsForTab(tab);
							if (ext != ".ch1_xml" && ext != ".xml")
								_settingsService.SetSetting("PlaylistEditorLastPlaylistPath", dlg.FileName);
							await AutoLocateMissingFilesAsync(tab).ConfigureAwait(true);
							// After loading .ch1_xml files, re-probe all durations since the file may contain stale values
							if (ext == ".ch1_xml" || ext == ".xml")
							{
								await ReProbeStaleDurationsAsync(tab).ConfigureAwait(true);
							}
						}
						StatusText.Text = $"Opened: {dlg.FileName}";
					}
				}
				catch (Exception ex)
				{
					MessageBox.Show($"Error opening playlist '{dlg.FileName}': {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
				}
			}
		}

		private async Task AutoLocateMissingFilesAsync(TabItem tab)
		{
			if (!_tabEditors.TryGetValue(tab, out var editor))
				return;

			var missingItems = editor.Playlist.Items
				.Where(item => !item.IsLive && !string.IsNullOrWhiteSpace(item.Id) && !File.Exists(item.Id))
				.ToList();

			if (missingItems.Count == 0)
				return;

			StatusText.Text = $"Searching for {missingItems.Count} missing file(s)...";
			var matches = await Task.Run(() =>
			{
				var locatedFiles = new List<KeyValuePair<PlaylistItem, string>>();
				foreach (var item in missingItems)
				{
					var located = MissingMediaLocator.TryAutoLocateFile(item);
					if (!string.IsNullOrWhiteSpace(located) && File.Exists(located))
						locatedFiles.Add(new KeyValuePair<PlaylistItem, string>(item, located));
				}

				return locatedFiles;
			}).ConfigureAwait(true);

			foreach (var match in matches)
			{
				match.Key.Id = match.Value;
				// The previous file's duration is stale once the item is relinked to a
				// different file on disk - clear it and re-probe so the playlist shows
				// the newly located file's actual duration instead of the old one.
				match.Key.DurationSeconds = null;
				_ = ProbeDurationForItemAsync(match.Key);
			}

			RefreshTreeRowsForTab(tab);
			StatusText.Text = $"Auto-located {matches.Count} file(s). {editor.Playlist.Items.Count(i => !i.IsLive && !string.IsNullOrWhiteSpace(i.Id) && !File.Exists(i.Id))} still missing.";
		}

		/// <summary>
		/// Re-probes durations for all items in a tab that have missing or potentially stale duration values.
		/// Called after loading .ch1_xml files which may contain corrupted duration metadata.
		/// </summary>
		private async Task ReProbeStaleDurationsAsync(TabItem tab)
		{
			if (!_tabEditors.TryGetValue(tab, out var editor))
				return;

			var itemsToProbe = editor.Playlist.Items
				.Where(item => !item.IsLive && !string.IsNullOrWhiteSpace(item.Id) && File.Exists(item.Id))
				.ToList();

			if (itemsToProbe.Count == 0)
				return;

			StatusText.Text = $"Re-probing durations for {itemsToProbe.Count} item(s)...";

			// Re-probe all durations in parallel (fire-and-forget, but track completion)
			var probeTasks = itemsToProbe.Select(item => ProbeDurationForItemAsync(item)).ToList();
			await Task.WhenAll(probeTasks).ConfigureAwait(true);

			RefreshTreeRowsForTab(tab);
			StatusText.Text = $"Re-probed {itemsToProbe.Count} item duration(s).";
		}

		private void MenuCheckMissingFiles_Click(object sender, RoutedEventArgs e)
		{
			if (PlaylistTabs.SelectedItem is not TabItem tab || !_tabEditors.TryGetValue(tab, out var editor))
			{
				MessageBox.Show(this, "No playlist loaded.", "No Playlist", MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}

			var stillMissing = editor.Playlist.Items
				.Where(i => !i.IsLive && !string.IsNullOrWhiteSpace(i.Id) && !File.Exists(i.Id))
				.ToList();

			if (stillMissing.Count == 0)
			{
				MessageBox.Show(this, "All files in the playlist are available.", "All Found", MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}

			var missingDialog = new MissingFilesDialog(stillMissing) { Owner = this };
			if (missingDialog.ShowDialog() == true)
			{
				RefreshTreeRowsForTab(tab);
				UpdateStatusBar();

				// Duration probing is deferred until after the dialog closes so the
				// Apply button doesn't have to wait on synchronous ffmpeg discovery
				// (which was blocking the UI thread and causing the dialog to appear
				// to freeze right before the DialogResult crash was reported).
				foreach (var located in editor.Playlist.Items.Where(i => !i.IsLive && !string.IsNullOrWhiteSpace(i.Id) && File.Exists(i.Id) && i.DurationSeconds == null))
				{
					_ = ProbeDurationForItemAsync(located);
				}

				if (missingDialog.ApplyAndSaveRequested)
				{
					var filePath = _tabFilePaths.TryGetValue(tab, out var path) ? path : null;
					if (string.IsNullOrWhiteSpace(filePath))
					{
						MenuSaveAs_Click(sender, e);
					}
					else
					{
						SavePlaylist(tab, filePath);
					}
				}

				StatusText.Text = $"Located {missingDialog.FileMatches.Count} missing file(s). {editor.Playlist.Items.Count(i => !i.IsLive && !string.IsNullOrWhiteSpace(i.Id) && !File.Exists(i.Id))} remaining.";
			}
		}

		private void MenuSave_Click(object sender, RoutedEventArgs e)
		{
			if (PlaylistTabs.SelectedItem is TabItem tab && _tabEditors.ContainsKey(tab))
			{
				var filePath = _tabFilePaths[tab];
				if (string.IsNullOrEmpty(filePath))
				{
					MenuSaveAs_Click(sender, e);
				}
				else
				{
					SavePlaylist(tab, filePath);
				}
			}
		}

		private void MenuSaveAs_Click(object sender, RoutedEventArgs e)
		{
			if (PlaylistTabs.SelectedItem is TabItem tab && _tabEditors.ContainsKey(tab))
			{
				var dlg = new SaveFileDialog
				{
					Filter = "Playlist Files|*.json|All Files|*.*",
					Title = "Save Playlist As",
					FileName = $"{_tabEditors[tab].Playlist.Name}.json"
				};

				if (dlg.ShowDialog() == true)
				{
					SavePlaylist(tab, dlg.FileName);
					_tabFilePaths[tab] = dlg.FileName;
					SetTabHeaderText(tab, Path.GetFileNameWithoutExtension(dlg.FileName));
				}
			}
		}

		private void SavePlaylist(TabItem tab, string filePath)
		{
			if (!_tabEditors.TryGetValue(tab, out var editor)) return;

			try
			{
				var opts = new JsonSerializerOptions { WriteIndented = true };
				var json = JsonSerializer.Serialize(editor.Playlist, opts);
				File.WriteAllText(filePath, json);
				_settingsService.SetSetting("PlaylistEditorLastPlaylistPath", filePath);
				StatusText.Text = $"Saved: {filePath}";
			}
			catch (Exception ex)
			{
				MessageBox.Show($"Error saving playlist: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
			}
		}

		private void MenuCloseTab_Click(object sender, RoutedEventArgs e)
		{
			if (PlaylistTabs.SelectedItem is TabItem tab)
				CloseTab(tab);
		}

		private void MenuExit_Click(object sender, RoutedEventArgs e)
		{
			Close();
		}

		// Edit menu
		private void MenuCut_Click(object sender, RoutedEventArgs e)
		{
			MenuCopy_Click(sender, e);
			MenuDelete_Click(sender, e);
		}

		private bool IsImagePath(string? path)
		{
			if (string.IsNullOrWhiteSpace(path))
				return false;

			var ext = Path.GetExtension(path);
			return !string.IsNullOrWhiteSpace(ext) && ImageExtensions.Contains(ext);
		}

		private void NormalizeImageCardDefaults(EditorPlaylistEditor editor)
		{
			foreach (var item in editor.Playlist.Items)
			{
				if (!IsImagePath(item.Id) && !IsImagePath(item.OverlayImage))
					continue;

				if (string.IsNullOrWhiteSpace(item.OverlayImage) && IsImagePath(item.Id))
					item.OverlayImage = item.Id;

				if (!item.DurationSeconds.HasValue || item.DurationSeconds.Value <= 0)
					item.DurationSeconds = 5.0;
			}
		}

		private void CollectGroupTreeRecursive(string groupId, Dictionary<string, ClipGroup> groupsById, HashSet<string> visitedGroupIds, List<ClipGroup> orderedGroups, List<string> orderedItemIds)
		{
			if (string.IsNullOrWhiteSpace(groupId) || !visitedGroupIds.Add(groupId))
				return;

			if (!groupsById.TryGetValue(groupId, out var group))
				return;

			orderedGroups.Add(group);
			foreach (var itemId in group.ItemIds)
			{
				if (!string.IsNullOrWhiteSpace(itemId))
					orderedItemIds.Add(itemId);
			}

			foreach (var childGroupId in group.ChildGroupIds)
			{
				CollectGroupTreeRecursive(childGroupId, groupsById, visitedGroupIds, orderedGroups, orderedItemIds);
			}
		}

		private List<PlaylistItem> ResolveCopyItems(EditorPlaylistEditor editor, List<PlaylistTreeRow> selectedRows)
		{
			var seenItems = new HashSet<PlaylistItem>();
			var results = new List<PlaylistItem>();

			foreach (var row in selectedRows.Where(r => !r.IsGroup && r.Item != null))
			{
				if (seenItems.Add(row.Item!))
					results.Add(row.Item!);
			}

			var selectedGroupIds = selectedRows
				.Where(r => r.IsGroup && r.Group != null)
				.Select(r => r.Group!.Id)
				.ToHashSet(StringComparer.Ordinal);

			if (selectedGroupIds.Count == 0)
				return results;

			var groupsById = editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
			foreach (var item in editor.Playlist.Items)
			{
				if (string.IsNullOrWhiteSpace(item.GroupId))
					continue;

				var currentGroupId = item.GroupId;
				while (!string.IsNullOrWhiteSpace(currentGroupId))
				{
					if (selectedGroupIds.Contains(currentGroupId!))
					{
						if (seenItems.Add(item))
							results.Add(item);
						break;
					}

					if (!groupsById.TryGetValue(currentGroupId!, out var group))
						break;

					currentGroupId = group.ParentGroupId;
				}
			}

			return results;
		}

		private OPOP.Editor.SharedPlaylistClipboard.GroupClipboardData? BuildGroupClipboardData(EditorPlaylistEditor editor, List<PlaylistTreeRow> selectedRows, List<PlaylistItem> selectedItems)
		{
			var explicitlySelectedGroupIdsInOrder = selectedRows
				.Where(r => r.IsGroup && r.Group != null)
				.Select(r => r.Group!.Id)
				.Distinct(StringComparer.Ordinal)
				.ToList();

			var groupsById = editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
			var requiredGroupIds = new HashSet<string>(StringComparer.Ordinal);

			if (explicitlySelectedGroupIdsInOrder.Count > 0)
			{
				var explicitOrderedGroups = new List<ClipGroup>();
				var explicitOrderedItemIds = new List<string>();
				var explicitVisited = new HashSet<string>(StringComparer.Ordinal);
				foreach (var groupId in explicitlySelectedGroupIdsInOrder)
				{
					CollectGroupTreeRecursive(groupId, groupsById, explicitVisited, explicitOrderedGroups, explicitOrderedItemIds);
				}

				foreach (var group in explicitOrderedGroups)
				{
					requiredGroupIds.Add(group.Id);
				}
			}

			foreach (var item in selectedItems)
			{
				var currentGroupId = item.GroupId;
				while (!string.IsNullOrWhiteSpace(currentGroupId))
				{
					if (!requiredGroupIds.Add(currentGroupId!))
						break;

					if (!groupsById.TryGetValue(currentGroupId!, out var currentGroup))
						break;

					currentGroupId = currentGroup.ParentGroupId;
				}
			}

			if (requiredGroupIds.Count == 0)
				return null;

			var orderedGroups = new List<ClipGroup>();
			var seenOrderedGroupIds = new HashSet<string>(StringComparer.Ordinal);
			void AppendGroupRecursive(string groupId)
			{
				if (string.IsNullOrWhiteSpace(groupId) || !requiredGroupIds.Contains(groupId) || !seenOrderedGroupIds.Add(groupId))
					return;

				if (!groupsById.TryGetValue(groupId, out var group))
					return;

				orderedGroups.Add(group);
				foreach (var childGroupId in group.ChildGroupIds)
				{
					AppendGroupRecursive(childGroupId);
				}
			}

			foreach (var groupId in explicitlySelectedGroupIdsInOrder)
			{
				AppendGroupRecursive(groupId);
			}

			var requiredRootGroupIdsInOrder = editor.Playlist.Groups
				.Where(g => requiredGroupIds.Contains(g.Id) && (string.IsNullOrWhiteSpace(g.ParentGroupId) || !requiredGroupIds.Contains(g.ParentGroupId!)))
				.Select(g => g.Id)
				.ToList();

			foreach (var rootGroupId in requiredRootGroupIdsInOrder)
			{
				AppendGroupRecursive(rootGroupId);
			}

			foreach (var group in editor.Playlist.Groups)
			{
				AppendGroupRecursive(group.Id);
			}

			if (orderedGroups.Count == 0)
				return null;

			var rootGroupIds = orderedGroups
				.Where(g => string.IsNullOrWhiteSpace(g.ParentGroupId) || !requiredGroupIds.Contains(g.ParentGroupId!))
				.Select(g => g.Id)
				.ToList();

			if (rootGroupIds.Count == 0)
				rootGroupIds.Add(orderedGroups[0].Id);

			var orderedItemIds = new List<string>();
			foreach (var group in orderedGroups)
			{
				foreach (var itemId in group.ItemIds)
				{
					if (!string.IsNullOrWhiteSpace(itemId))
						orderedItemIds.Add(itemId);
				}
			}

			var selectedItemsByGroupAndId = selectedItems
				.Where(i => !string.IsNullOrWhiteSpace(i.GroupId))
				.GroupBy(i => $"{i.GroupId}|{i.ItemId}", StringComparer.Ordinal)
				.ToDictionary(g => g.Key, g => new Queue<PlaylistItem>(g), StringComparer.Ordinal);
			var selectedItemsById = selectedItems
				.GroupBy(i => i.ItemId, StringComparer.Ordinal)
				.ToDictionary(g => g.Key, g => new Queue<PlaylistItem>(g), StringComparer.Ordinal);

			var orderedItems = new List<PlaylistItem>();
			var seen = new HashSet<PlaylistItem>();
			foreach (var group in orderedGroups)
			{
				foreach (var itemId in group.ItemIds)
				{
					PlaylistItem? item = null;
					var groupKey = $"{group.Id}|{itemId}";
					if (selectedItemsByGroupAndId.TryGetValue(groupKey, out var byGroupQueue) && byGroupQueue.Count > 0)
						item = byGroupQueue.Dequeue();
					else if (selectedItemsById.TryGetValue(itemId, out var byIdQueue) && byIdQueue.Count > 0)
						item = byIdQueue.Dequeue();

					if (item == null || !seen.Add(item))
						continue;

					var clone = JsonSerializer.Deserialize<PlaylistItem>(JsonSerializer.Serialize(item));
					if (clone == null)
						continue;

					clone.GroupId = group.Id;
					orderedItems.Add(clone);
				}
			}

			foreach (var item in selectedItems)
			{
				if (!seen.Add(item))
					continue;

				var clone = JsonSerializer.Deserialize<PlaylistItem>(JsonSerializer.Serialize(item));
				if (clone == null)
					continue;

				orderedItems.Add(clone);
			}

			return new OPOP.Editor.SharedPlaylistClipboard.GroupClipboardData
			{
				Items = orderedItems,
				Groups = orderedGroups,
				RootGroupIds = rootGroupIds
			};
		}

		private void MenuCopy_Click(object sender, RoutedEventArgs e)
		{
			var editor = GetCurrentEditor();
			var listView = GetCurrentListView();
			if (editor == null || listView == null)
				return;

			var selectedRows = listView.SelectedItems.OfType<PlaylistTreeRow>().ToList();
			if (selectedRows.Count == 0)
				return;

			var selectedItems = ResolveCopyItems(editor, selectedRows);

			// Only reconstruct the full containing group(s) when a group row is explicitly
			// selected. Selecting individual items - whether one or several - should copy
			// just those items, not their entire containing group(s), otherwise pasting
			// grouped clips unexpectedly duplicates the whole group tree.
			var explicitGroupSelected = selectedRows.Any(r => r.IsGroup && r.Group != null);
			var groupData = explicitGroupSelected
				? BuildGroupClipboardData(editor, selectedRows, selectedItems)
				: null;
			if (selectedItems.Count == 0 && groupData == null)
				return;

			if (selectedItems.Count > 0)
				SharedPlaylistClipboard.SetItems(selectedItems);

			if (groupData != null)
				SharedPlaylistClipboard.SetGroupData(groupData);

			if (groupData != null && groupData.Groups.Count > 0)
			{
				var groupWord = groupData.Groups.Count == 1 ? "group" : "groups";
				if (selectedItems.Count > 0)
				{
					var itemWord = selectedItems.Count == 1 ? "item" : "items";
					StatusText.Text = $"Copied {selectedItems.Count} {itemWord} and {groupData.Groups.Count} {groupWord}";
				}
				else
				{
					StatusText.Text = $"Copied {groupData.Groups.Count} {groupWord}";
				}
			}
			else
			{
				StatusText.Text = selectedItems.Count == 1 ? "Item copied" : $"Copied {selectedItems.Count} items";
			}
		}

		private int GetInsertIndexAfterSelection(EditorPlaylistEditor editor)
		{
			var listView = GetCurrentListView();
			if (listView?.SelectedItem is PlaylistTreeRow { IsGroup: false, Item: not null } selectedRow)
			{
				var selectedIndex = editor.Playlist.Items.IndexOf(selectedRow.Item);
				if (selectedIndex >= 0)
					return selectedIndex + 1;
			}

			return editor.Playlist.Items.Count;
		}

		/// <summary>
		/// Determine which group (if any) newly added/pasted items should be placed into,
		/// based on the current selection: selecting a group targets that group directly;
		/// selecting an item inside a group targets that item's group and inserts right
		/// after it; selecting an ungrouped item or nothing targets no group.
		/// </summary>
		private string? GetTargetGroupIdForSelection(out string? afterItemIdInGroup)
		{
			afterItemIdInGroup = null;
			var listView = GetCurrentListView();
			if (listView?.SelectedItem is not PlaylistTreeRow row)
				return null;

			if (row.IsGroup && row.Group != null)
				return row.Group.Id;

			if (!row.IsGroup && row.Item != null && !string.IsNullOrWhiteSpace(row.ParentGroupId))
			{
				afterItemIdInGroup = row.Item.ItemId;
				return row.ParentGroupId;
			}

			return null;
		}

		private void AddPlaylistItemAt(EditorPlaylistEditor editor, PlaylistItem item, ref int insertIndex, string? groupId = null, string? afterItemIdInGroup = null)
		{
			var cmd = new OPOP.Core.Services.Commands.AddItemCommand(editor.Playlist, item, insertIndex);
			editor.Undo.Execute(cmd);
			insertIndex++;

			if (string.IsNullOrWhiteSpace(groupId))
				return;

			editor.AddItemToGroup(groupId, item.ItemId);
			var group = editor.Playlist.Groups.FirstOrDefault(g => g.Id == groupId);
			if (group == null)
				return;

			// AddItemToGroup appends to the end; reposition right after the reference
			// item (if any) so newly added/pasted items land where the operator expects
			// instead of always trailing at the bottom of the group.
			group.ItemIds.Remove(item.ItemId);
			var insertAt = group.ItemIds.Count;
			if (!string.IsNullOrWhiteSpace(afterItemIdInGroup))
			{
				var idx = group.ItemIds.IndexOf(afterItemIdInGroup!);
				if (idx >= 0)
					insertAt = idx + 1;
			}
			group.ItemIds.Insert(insertAt, item.ItemId);
		}

		private void MenuPaste_Click(object sender, RoutedEventArgs e)
		{
			PasteSelection(false);
		}

		private void PasteSelection(bool before)
		{
			var editor = GetCurrentEditor();
			if (editor == null)
				return;

			var selectedItem = (GetCurrentListView()?.SelectedItem as PlaylistTreeRow)?.Item;
			var insertIndex = GetInsertIndexAfterSelection(editor);
			if (before && selectedItem != null)
				insertIndex = Math.Max(0, editor.Playlist.Items.IndexOf(selectedItem));
			var groupData = SharedPlaylistClipboard.GetGroupData();
			if (groupData != null && groupData.Groups.Count > 0 && groupData.RootGroupIds.Count > 0)
			{
				var groupIdMap = groupData.Groups.ToDictionary(g => g.Id, _ => Guid.NewGuid().ToString(), StringComparer.Ordinal);
				var itemIdMapQueue = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
				var itemNewIdByIndex = new List<string>(groupData.Items.Count);
				foreach (var srcItem in groupData.Items)
				{
					var newId = Guid.NewGuid().ToString();
					itemNewIdByIndex.Add(newId);
					if (!itemIdMapQueue.TryGetValue(srcItem.ItemId, out var queue))
					{
						queue = new Queue<string>();
						itemIdMapQueue[srcItem.ItemId] = queue;
					}
					queue.Enqueue(newId);
				}

				string? targetParentGroupId = null;
				string? pasteAnchorRootGroupId = null;
				var listView = GetCurrentListView();
				if (listView?.SelectedItem is PlaylistTreeRow selectedRow)
				{
					targetParentGroupId = selectedRow.IsGroup ? selectedRow.Group?.ParentGroupId : selectedRow.ParentGroupId;

					// Determine the top-level (root) group ancestor of the current selection so pasted
					// root groups land next to it instead of always being appended at the bottom.
					var editorForAnchor = editor;
					string? candidateId = selectedRow.IsGroup ? selectedRow.Group?.Id : selectedRow.ParentGroupId;
					if (!string.IsNullOrWhiteSpace(candidateId))
					{
						var groupsById = editorForAnchor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
						var current = candidateId;
						while (groupsById.TryGetValue(current!, out var currentGroup) && !string.IsNullOrWhiteSpace(currentGroup.ParentGroupId))
						{
							current = currentGroup.ParentGroupId;
						}
						pasteAnchorRootGroupId = current;
					}
				}

				var clonedGroupsByOldId = new Dictionary<string, ClipGroup>(StringComparer.Ordinal);
				foreach (var srcGroup in groupData.Groups)
				{
					var clone = new ClipGroup
					{
						Id = groupIdMap[srcGroup.Id],
						Name = srcGroup.Name,
						ParentGroupId = srcGroup.ParentGroupId,
						ChildGroupIds = srcGroup.ChildGroupIds.ToList(),
						ItemIds = srcGroup.ItemIds.ToList(),
						IsExpanded = true,
						IsStacked = srcGroup.IsStacked,
						Enabled = srcGroup.Enabled,
						DaysOfWeek = srcGroup.DaysOfWeek,
						PlayTime = srcGroup.PlayTime
					};

					clonedGroupsByOldId[srcGroup.Id] = clone;
				}

				var sourceItemIndexesByGroupId = new Dictionary<string, List<int>>(StringComparer.Ordinal);
				for (int i = 0; i < groupData.Items.Count; i++)
				{
					var sourceGroupId = groupData.Items[i].GroupId;
					if (string.IsNullOrWhiteSpace(sourceGroupId))
						continue;

					if (!sourceItemIndexesByGroupId.TryGetValue(sourceGroupId!, out var indexes))
					{
						indexes = new List<int>();
						sourceItemIndexesByGroupId[sourceGroupId!] = indexes;
					}

					indexes.Add(i);
				}

				foreach (var srcGroup in groupData.Groups)
				{
					var clone = clonedGroupsByOldId[srcGroup.Id];
					var isRoot = groupData.RootGroupIds.Contains(srcGroup.Id);
					if (isRoot)
					{
						clone.ParentGroupId = targetParentGroupId;
					}
					else if (!string.IsNullOrWhiteSpace(srcGroup.ParentGroupId) && groupIdMap.TryGetValue(srcGroup.ParentGroupId, out var mappedParentId))
					{
						clone.ParentGroupId = mappedParentId;
					}
					else
					{
						clone.ParentGroupId = null;
					}

					clone.ChildGroupIds = srcGroup.ChildGroupIds
						.Where(groupIdMap.ContainsKey)
						.Select(id => groupIdMap[id])
						.ToList();

					clone.ItemIds = sourceItemIndexesByGroupId.TryGetValue(srcGroup.Id, out var sourceIndexes)
						? sourceIndexes.Select(index => itemNewIdByIndex[index]).ToList()
						: new List<string>();
				}

				foreach (var srcGroup in groupData.Groups)
				{
					editor.Playlist.Groups.Add(clonedGroupsByOldId[srcGroup.Id]);
				}

				if (string.IsNullOrWhiteSpace(targetParentGroupId) && !string.IsNullOrWhiteSpace(pasteAnchorRootGroupId))
				{
					var rootList = editor.Playlist.Groups;
					var anchor = rootList.FirstOrDefault(g => g.Id == pasteAnchorRootGroupId);
					if (anchor != null)
					{
						var pastedRootGroups = groupData.RootGroupIds
							.Select(oldId => clonedGroupsByOldId.TryGetValue(oldId, out var g) ? g : null)
							.Where(g => g != null)
							.Cast<ClipGroup>()
							.ToList();

						if (pastedRootGroups.Count > 0)
						{
							var anchorIndex = rootList.IndexOf(anchor) + 1;
							foreach (var g in pastedRootGroups)
							{
								rootList.Remove(g);
							}
							anchorIndex = Math.Min(anchorIndex, rootList.Count);
							for (int i = 0; i < pastedRootGroups.Count; i++)
							{
								rootList.Insert(Math.Min(anchorIndex + i, rootList.Count), pastedRootGroups[i]);
							}
						}
					}
				}

				if (!string.IsNullOrWhiteSpace(targetParentGroupId))
				{
					var targetParent = editor.Playlist.Groups.FirstOrDefault(g => g.Id == targetParentGroupId);
					if (targetParent != null)
					{
						foreach (var rootOldId in groupData.RootGroupIds)
						{
							if (groupIdMap.TryGetValue(rootOldId, out var mappedRootId) && !targetParent.ChildGroupIds.Contains(mappedRootId))
								targetParent.ChildGroupIds.Add(mappedRootId);
						}
					}
				}

				var ownerGroupIdByNewItemId = new Dictionary<string, string>(StringComparer.Ordinal);
				foreach (var group in clonedGroupsByOldId.Values)
				{
					foreach (var itemId in group.ItemIds)
					{
						if (!ownerGroupIdByNewItemId.ContainsKey(itemId))
							ownerGroupIdByNewItemId[itemId] = group.Id;
					}
				}

				for (int itemIndex = 0; itemIndex < groupData.Items.Count; itemIndex++)
				{
					var srcItem = groupData.Items[itemIndex];
					var newItemId = itemNewIdByIndex[itemIndex];
					if (itemIdMapQueue.TryGetValue(srcItem.ItemId, out var queue) && queue.Count > 0)
						queue.Dequeue();

					var clone = new PlaylistItem
					{
						Id = srcItem.Id,
						ItemId = newItemId,
						Title = srcItem.Title,
						DurationSeconds = srcItem.DurationSeconds,
						ScheduledStart = srcItem.ScheduledStart,
						IsLive = srcItem.IsLive,
						LiveSourceId = srcItem.LiveSourceId,
						OverlayImage = srcItem.OverlayImage,
						GroupId = ownerGroupIdByNewItemId.TryGetValue(newItemId, out var ownerGroupId)
							? ownerGroupId
							: (string.IsNullOrWhiteSpace(srcItem.GroupId) ? null : (groupIdMap.TryGetValue(srcItem.GroupId!, out var mappedGroupId) ? mappedGroupId : null)),
						Repeat = srcItem.Repeat,
						Skip = srcItem.Skip,
						DaysOfWeek = srcItem.DaysOfWeek,
						PlayTime = srcItem.PlayTime,
						InPointSeconds = srcItem.InPointSeconds,
						OutPointSeconds = srcItem.OutPointSeconds,
						VideoSourceWidth = srcItem.VideoSourceWidth,
						VideoSourceHeight = srcItem.VideoSourceHeight,
						CropX = srcItem.CropX,
						CropY = srcItem.CropY,
						CropWidth = srcItem.CropWidth,
						CropHeight = srcItem.CropHeight,
						OutputWidth = srcItem.OutputWidth,
						OutputHeight = srcItem.OutputHeight,
						Overlays = srcItem.Overlays?.ToList() ?? new List<Overlay>()
					};

					AddPlaylistItemAt(editor, clone, ref insertIndex);
				}
			}
			else
			{
				var pastedItems = SharedPlaylistClipboard.GetItems();
				if (pastedItems.Count == 0)
				{
					editor.PasteItem(insertIndex);
				}
				else
				{
					var targetGroupId = GetTargetGroupIdForSelection(out var afterItemIdInGroup);
					foreach (var pasted in pastedItems)
					{
						pasted.ItemId = Guid.NewGuid().ToString();
						pasted.GroupId = null;
						AddPlaylistItemAt(editor, pasted, ref insertIndex, targetGroupId, afterItemIdInGroup);
						if (before && selectedItem != null && targetGroupId != null)
						{
							var group = editor.Playlist.Groups.First(g => g.Id == targetGroupId);
							group.ItemIds.Remove(pasted.ItemId);
							group.ItemIds.Insert(Math.Max(0, group.ItemIds.IndexOf(selectedItem.ItemId)), pasted.ItemId);
						}
						afterItemIdInGroup = pasted.ItemId;
					}
				}
			}

			if (PlaylistTabs.SelectedItem is TabItem tab)
			{
				RefreshTreeRowsForTab(tab);
			}

			var pastedCount = SharedPlaylistClipboard.GetItems().Count;
			StatusText.Text = pastedCount <= 1 ? "Item pasted" : $"Pasted {pastedCount} items";
		}

		private void MenuDelete_Click(object sender, RoutedEventArgs e)
		{
			var editor = GetCurrentEditor();
			var listView = GetCurrentListView();
			if (editor == null || listView == null)
				return;

			var selectedRows = listView.SelectedItems.OfType<PlaylistTreeRow>().ToList();
			if (selectedRows.Count == 0)
			{
				StatusText.Text = "Nothing selected";
				return;
			}

			var selectedGroups = selectedRows.Where(r => r.IsGroup && r.Group != null).Select(r => r.Group!).Distinct().ToList();
			var selectedItems = selectedRows.Where(r => !r.IsGroup && r.Item != null).Select(r => r.Item!).Distinct().ToList();

			foreach (var group in selectedGroups)
				editor.DeleteGroupAndContents(group.Id);

			foreach (var item in selectedItems)
				editor.RemoveItem(item.ItemId);

			if (PlaylistTabs.SelectedItem is TabItem tab)
			{
				RefreshTreeRowsForTab(tab);
			}

			UpdateStatusBar();
			var deletedCount = selectedGroups.Count + selectedItems.Count;
			StatusText.Text = deletedCount > 0 ? $"Deleted {deletedCount} row(s)" : "Nothing selected";
		}

		private void SetDurationMenuItem_Click(object sender, RoutedEventArgs e)
		{
			var listView = GetCurrentListView();
			if (listView?.SelectedItem is not PlaylistTreeRow row || row.IsGroup || row.Item == null)
			{
				StatusText.Text = "Select a live or card item";
				return;
			}

			var item = row.Item;
			if (!item.IsLive && string.IsNullOrWhiteSpace(item.OverlayImage))
			{
				StatusText.Text = "Duration edit here is for live inputs and cards";
				return;
			}

			var isCard = !string.IsNullOrWhiteSpace(item.OverlayImage);
			var defaultSeconds = isCard ? Math.Clamp(item.DurationSeconds ?? 5, 1, 15) : Math.Max(1, item.DurationSeconds ?? 10);
			var defaultDuration = TimeSpan.FromSeconds(defaultSeconds).ToString(@"hh\:mm\:ss");
			var input = Microsoft.VisualBasic.Interaction.InputBox(
				isCard ? "Enter duration (HH:mm:ss, 1-15 seconds):" : "Enter duration (HH:mm:ss):",
				"Set Duration",
				defaultDuration);
			if (!TryParseStrictHhMmSsDuration(input, out var duration) || duration <= TimeSpan.Zero)
			{
				StatusText.Text = "Invalid duration. Use HH:mm:ss (example: 00:00:10).";
				return;
			}

			var seconds = duration.TotalSeconds;
			if (isCard)
				seconds = Math.Clamp(seconds, 1, 15);

			item.DurationSeconds = seconds;
			if (PlaylistTabs.SelectedItem is TabItem tab)
			{
				RefreshTreeRowsForTab(tab);
			}
			StatusText.Text = $"Duration set to {TimeSpan.FromSeconds(seconds):hh\\:mm\\:ss} for {item.Title}";
		}

		internal static bool TryParseStrictHhMmSsDuration(string? input, out TimeSpan duration)
		{
			duration = TimeSpan.Zero;
			if (string.IsNullOrWhiteSpace(input))
				return false;

			var text = input.Trim();
			var parts = text.Split(':');
			if (parts.Length != 3)
				return false;

			if (parts[0].Length != 2 || parts[1].Length != 2 || parts[2].Length != 2)
				return false;

			if (!int.TryParse(parts[0], out var hours) ||
				!int.TryParse(parts[1], out var minutes) ||
				!int.TryParse(parts[2], out var seconds))
				return false;

			if (hours < 0 || minutes is < 0 or > 59 || seconds is < 0 or > 59)
				return false;

			duration = new TimeSpan(hours, minutes, seconds);
			return true;
		}

		private void MenuUndo_Click(object sender, RoutedEventArgs e)
		{
			var editor = GetCurrentEditor();
			if (editor != null)
			{
				editor.Undo.Undo();
				if (PlaylistTabs.SelectedItem is TabItem tab)
				{
					RefreshTreeRowsForTab(tab);
				}
				UpdateStatusBar();
				StatusText.Text = "Undo";
			}
		}

		private void MenuRedo_Click(object sender, RoutedEventArgs e)
		{
			var editor = GetCurrentEditor();
			if (editor != null)
			{
				editor.Undo.Redo();
				if (PlaylistTabs.SelectedItem is TabItem tab)
				{
					RefreshTreeRowsForTab(tab);
				}
				UpdateStatusBar();
				StatusText.Text = "Redo";
			}
		}

		// Playlist menu
		private async Task<double?> ProbeVideoDurationAsync(string file)
		{
			try
			{
				var probed = await OPOP.Core.Services.FFmpegVideoEditor.GetDurationSecondsAsync(file);
				if (probed.HasValue && probed.Value > 0.05)
					return probed.Value;
			}
			catch
			{
				// Fall through to MediaPlayer.
			}

			return await ProbeDurationWithMediaPlayerAsync(file);
		}

		private Task<double?> ProbeDurationWithMediaPlayerAsync(string file)
		{
			var tcs = new TaskCompletionSource<double?>();
			var player = new MediaPlayer();

			player.MediaOpened += (_, __) =>
			{
				try
				{
					if (player.NaturalDuration.HasTimeSpan)
						tcs.TrySetResult(player.NaturalDuration.TimeSpan.TotalSeconds);
					else
						tcs.TrySetResult(null);
				}
				finally
				{
					try { player.Close(); } catch { }
				}
			};

			player.MediaFailed += (_, __) =>
			{
				tcs.TrySetResult(null);
				try { player.Close(); } catch { }
			};

			try
			{
				player.Open(new Uri(Path.GetFullPath(file)));
			}
			catch
			{
				tcs.TrySetResult(null);
			}

			_ = Task.Delay(8000).ContinueWith(_ =>
			{
				if (tcs.TrySetResult(null))
				{
					Dispatcher.BeginInvoke(new Action(() =>
					{
						try { player.Close(); } catch { }
					}));
				}
			});

			return tcs.Task;
		}

		/// <summary>
		/// Re-probes the duration of a playlist item and updates it.
		/// Used after re-locating missing files or after loading .ch1_xml with stale durations.
		/// </summary>
		private async Task ProbeDurationForItemAsync(PlaylistItem item)
		{
			if (string.IsNullOrWhiteSpace(item.Id) || !File.Exists(item.Id))
				return;

			try
			{
				var duration = await ProbeDurationWithMediaPlayerAsync(item.Id).ConfigureAwait(true);
				if (duration.HasValue)
				{
					item.DurationSeconds = duration.Value;
				}
			}
			catch
			{
				// Silently ignore probe failures; duration stays as-is
			}
		}

		private async void MenuAddVideo_Click(object sender, RoutedEventArgs e)
		{
			var dlg = new OpenFileDialog
			{
				Filter = "Video Files|*.mp4;*.mov;*.mkv;*.ts;*.avi;*.wmv;*.mpg;*.mpeg|All Files|*.*",
				Title = "Add Video Clip",
				Multiselect = true
			};

			if (dlg.ShowDialog() == true)
			{
				var editor = GetCurrentEditor();
				if (editor != null)
				{
					StatusText.Text = "Reading video duration...";
					var insertIndex = GetInsertIndexAfterSelection(editor);
					var targetGroupId = GetTargetGroupIdForSelection(out var afterItemIdInGroup);
					foreach (var file in dlg.FileNames)
					{
						var playablePath = file;
						if (OPOP.Core.Services.FFmpegVideoEditor.IsKnownIncompatibleExtension(playablePath))
						{
							StatusText.Text = $"Converting {Path.GetFileNameWithoutExtension(file)} for playback compatibility...";
							try
							{
								playablePath = await OPOP.Core.Services.FFmpegVideoEditor.EnsurePlayableCopyAsync(playablePath);
							}
							catch
							{
								// Fall back to the original file; playback may fail but nothing else is broken.
							}
						}

						var probed = await ProbeVideoDurationAsync(playablePath);

						var item = new PlaylistItem
						{
							Id = playablePath,
							Title = Path.GetFileNameWithoutExtension(file),
							DurationSeconds = probed
						};
						AddPlaylistItemAt(editor, item, ref insertIndex, targetGroupId, afterItemIdInGroup);
						afterItemIdInGroup = item.ItemId;
					}

					if (PlaylistTabs.SelectedItem is TabItem tab)
					{
						RefreshTreeRowsForTab(tab);
					}
					UpdateStatusBar();
					StatusText.Text = $"Added {dlg.FileNames.Length} video(s)";
				}
			}
		}

		private void MenuAddCard_Click(object sender, RoutedEventArgs e)
		{
			var dlg = new OpenFileDialog
			{
				Filter = "Image Files|*.jpg;*.jpeg;*.png;*.bmp|All Files|*.*",
				Title = "Add Image/Card"
			};

			if (dlg.ShowDialog() == true)
			{
				var editor = GetCurrentEditor();
				if (editor != null)
				{
					var insertIndex = GetInsertIndexAfterSelection(editor);
					var targetGroupId = GetTargetGroupIdForSelection(out var afterItemIdInGroup);
					var item = new PlaylistItem
					{
						Id = dlg.FileName,
						Title = Path.GetFileNameWithoutExtension(dlg.FileName),
						DurationSeconds = 5.0,
						OverlayImage = dlg.FileName
					};
					AddPlaylistItemAt(editor, item, ref insertIndex, targetGroupId, afterItemIdInGroup);
					if (PlaylistTabs.SelectedItem is TabItem tab)
					{
						RefreshTreeRowsForTab(tab);
					}
					UpdateStatusBar();
					StatusText.Text = "Image/card added";
				}
			}
		}

		private void MenuAddLiveFeed_Click(object sender, RoutedEventArgs e)
		{
			if (_liveInputNamesById.Count == 0)
			{
				StatusText.Text = "No server live inputs found yet. Connect server and wait a moment.";
				return;
			}

			var options = _liveInputNamesById
				.Select(kvp => new AddLiveFeedWindow.LiveInputOption { Id = kvp.Key, Name = kvp.Value })
				.OrderBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
				.ToList();

			var dlg = new AddLiveFeedWindow(options) { Owner = this };
			if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.SelectedLiveInputId))
				return;

			var durationSeconds = dlg.SelectedDuration.TotalSeconds;

			var editor = GetCurrentEditor();
			if (editor != null)
			{
				var insertIndex = GetInsertIndexAfterSelection(editor);
				var targetGroupId = GetTargetGroupIdForSelection(out var afterItemIdInGroup);
				var item = new PlaylistItem
				{
					Id = dlg.SelectedLiveInputId!,
					Title = dlg.SelectedLiveInputName ?? "Live",
					IsLive = true,
					LiveSourceId = dlg.SelectedLiveInputId!,
					DurationSeconds = durationSeconds
				};
				AddPlaylistItemAt(editor, item, ref insertIndex, targetGroupId, afterItemIdInGroup);
				if (PlaylistTabs.SelectedItem is TabItem tab)
				{
					RefreshTreeRowsForTab(tab);
				}
				UpdateStatusBar();
				StatusText.Text = "Live feed added";
			}
		}

		private void MenuGroupSelected_Click(object sender, RoutedEventArgs e)
		{
			var editor = GetCurrentEditor();
			var listView = GetCurrentListView();
			if (editor == null || listView == null)
				return;

			var selectedRows = listView.SelectedItems.Cast<PlaylistTreeRow>().ToList();
			if (selectedRows.Count == 0)
			{
				StatusText.Text = "Select items or groups to group";
				return;
			}

			var parentIds = selectedRows.Select(r => r.ParentGroupId ?? string.Empty).Distinct().ToList();
			if (parentIds.Count > 1)
			{
				MessageBox.Show("Please select rows from the same parent group level.", "Group Selected", MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}

			string groupName = Microsoft.VisualBasic.Interaction.InputBox("Enter group name:", "Group Selected", $"Group {editor.Playlist.Groups.Count + 1}");
			if (string.IsNullOrWhiteSpace(groupName))
				return;

			string parentGroupId = parentIds[0];
			string? parent = string.IsNullOrWhiteSpace(parentGroupId) ? null : parentGroupId;

			var newGroup = editor.CreateGroup(groupName.Trim());
			newGroup.ParentGroupId = parent;
			newGroup.IsExpanded = true;

			if (!string.IsNullOrWhiteSpace(parent) && editor.Playlist.Groups.FirstOrDefault(g => g.Id == parent) is ClipGroup parentGroup)
			{
				if (!parentGroup.ChildGroupIds.Contains(newGroup.Id))
					parentGroup.ChildGroupIds.Add(newGroup.Id);
			}

			foreach (var row in selectedRows.OrderBy(r => r.SequenceIndex))
			{
				if (row.IsGroup && row.Group != null)
				{
					var movingGroup = row.Group;

					if (movingGroup.Id == newGroup.Id)
						continue;

					if (movingGroup.ChildGroupIds.Contains(newGroup.Id))
						continue;

					if (!string.IsNullOrWhiteSpace(movingGroup.ParentGroupId))
					{
						var oldParent = editor.Playlist.Groups.FirstOrDefault(g => g.Id == movingGroup.ParentGroupId);
						oldParent?.ChildGroupIds.Remove(movingGroup.Id);
					}

					movingGroup.ParentGroupId = newGroup.Id;
					if (!newGroup.ChildGroupIds.Contains(movingGroup.Id))
						newGroup.ChildGroupIds.Add(movingGroup.Id);
				}
				else if (!row.IsGroup && row.Item != null)
				{
					if (!string.IsNullOrWhiteSpace(row.ParentGroupId) && editor.Playlist.Groups.FirstOrDefault(g => g.Id == row.ParentGroupId) is ClipGroup oldItemParent)
					{
						oldItemParent.ItemIds.Remove(row.Item.ItemId);
					}

					row.Item.GroupId = newGroup.Id;
					newGroup.ItemIds.Add(row.Item.ItemId);
				}
			}

			if (PlaylistTabs.SelectedItem is TabItem tab)
			{
				RefreshTreeRowsForTab(tab);
			}

			UpdateStatusBar();
			StatusText.Text = $"Created group '{groupName.Trim()}'";
		}

		private void MenuUngroup_Click(object sender, RoutedEventArgs e)
		{
			var editor = GetCurrentEditor();
			var listView = GetCurrentListView();
			if (editor == null || listView?.SelectedItem is not PlaylistTreeRow selected || !selected.IsGroup || selected.Group == null)
			{
				StatusText.Text = "Select a group row to ungroup";
				return;
			}

			var group = selected.Group;
			var parentGroup = !string.IsNullOrWhiteSpace(group.ParentGroupId)
				? editor.Playlist.Groups.FirstOrDefault(g => g.Id == group.ParentGroupId)
				: null;

			foreach (var childGroupId in group.ChildGroupIds.ToList())
			{
				var childGroup = editor.Playlist.Groups.FirstOrDefault(g => g.Id == childGroupId);
				if (childGroup == null)
					continue;

				childGroup.ParentGroupId = parentGroup?.Id;
				if (parentGroup != null && !parentGroup.ChildGroupIds.Contains(childGroup.Id))
					parentGroup.ChildGroupIds.Add(childGroup.Id);
			}

			foreach (var item in editor.Playlist.Items.Where(i => string.Equals(i.GroupId, group.Id, StringComparison.Ordinal)).ToList())
			{
				if (parentGroup != null)
				{
					item.GroupId = parentGroup.Id;
					parentGroup.ItemIds.Add(item.ItemId);
				}
				else
				{
					item.GroupId = null;
				}
			}

			parentGroup?.ChildGroupIds.Remove(group.Id);
			editor.RemoveGroup(group.Id);

			if (PlaylistTabs.SelectedItem is TabItem tab)
			{
				RefreshTreeRowsForTab(tab);
			}

			UpdateStatusBar();
			StatusText.Text = $"Ungrouped '{group.Name}'";
		}

		private void MenuRenameGroup_Click(object sender, RoutedEventArgs e)
		{
			var listView = GetCurrentListView();
			if (listView?.SelectedItem is not PlaylistTreeRow selected || !selected.IsGroup || selected.Group == null)
			{
				StatusText.Text = "Select a group row to rename";
				return;
			}

			string currentName = selected.Group.Name;
			string newName = Microsoft.VisualBasic.Interaction.InputBox("Enter new group name:", "Rename Group", currentName);
			if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName.Trim(), currentName, StringComparison.Ordinal))
			{
				return;
			}

			selected.Group.Name = newName.Trim();
			if (PlaylistTabs.SelectedItem is TabItem tab)
			{
				RefreshTreeRowsForTab(tab);
			}
			UpdateStatusBar();
			StatusText.Text = $"Renamed group to '{selected.Group.Name}'";
		}

		// Tools menu
		private void MenuVideoEditor_Click(object sender, RoutedEventArgs e)
		{
			var listView = GetCurrentListView();
			if (listView?.SelectedItem is PlaylistTreeRow row && !row.IsGroup && row.Item != null)
			{
				var item = row.Item;
				var editor = GetCurrentEditor();
				if (editor != null)
				{
					try
					{
						var videoEditorWindow = new OPOP.Editor.VideoEditorWindow(item, editor);
						videoEditorWindow.Closed += (_, __) =>
						{
							if (PlaylistTabs.SelectedItem is TabItem tab)
							{
								RefreshTreeRowsForTab(tab);
							}
							UpdateStatusBar();
							StatusText.Text = $"Updated from video editor: {item.Title}";
						};
						videoEditorWindow.Show();
					}
					catch (Exception ex)
					{
						MessageBox.Show($"Error opening video editor: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
					}
				}
			}
			else
			{
				MessageBox.Show("Please select a playlist item first", "Video Editor", MessageBoxButton.OK, MessageBoxImage.Information);
			}
		}

		private void MenuSchedule_Click(object sender, RoutedEventArgs e)
		{
			var editor = GetCurrentEditor();
			var listView = GetCurrentListView();
			if (editor == null || listView == null)
			{
				MessageBox.Show("Please open a playlist first", "Scheduler", MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}

			if (listView.SelectedItem is not PlaylistTreeRow selected)
			{
				StatusText.Text = "Select an item or group to schedule";
				return;
			}

			var label = selected.IsGroup ? selected.Group?.Name ?? "Group" : selected.Item?.Title ?? "Item";
			var onceInput = Microsoft.VisualBasic.Interaction.InputBox(
				"Schedule options:\n- Enter full date/time (yyyy-MM-dd HH:mm:ss) for one-time run\n- Leave blank to use recurring mode",
				$"Schedule {label}",
				selected.Item?.ScheduledStart?.ToString("yyyy-MM-dd HH:mm:ss") ?? string.Empty);

			if (!string.IsNullOrWhiteSpace(onceInput))
			{
				if (!DateTime.TryParse(onceInput, out var oneTime))
				{
					StatusText.Text = "Invalid date/time format.";
					return;
				}

				if (selected.IsGroup && selected.Group != null)
				{
					foreach (var item in GetGroupItems(editor, selected.Group.Id))
					{
						item.ScheduledStart = oneTime;
						item.PlayTime = null;
						item.DaysOfWeek = DayOfWeekFlags.None;
					}
				}
				else if (selected.Item != null)
				{
					selected.Item.ScheduledStart = oneTime;
					selected.Item.PlayTime = null;
					selected.Item.DaysOfWeek = DayOfWeekFlags.None;
				}

				StatusText.Text = $"Scheduled once: {label} @ {oneTime:yyyy-MM-dd HH:mm:ss}";
			}
			else
			{
				var defaultDays = selected.IsGroup
					? (selected.Group?.DaysOfWeek == DayOfWeekFlags.None ? "All" : selected.Group!.DaysOfWeek.ToString())
					: (selected.Item?.DaysOfWeek == DayOfWeekFlags.None ? "All" : selected.Item!.DaysOfWeek.ToString());

				var dayInput = Microsoft.VisualBasic.Interaction.InputBox(
					"Recurring days (Sun,Mon,Tue,Wed,Thu,Fri,Sat or All):",
					$"Schedule {label}",
					defaultDays);

				if (string.IsNullOrWhiteSpace(dayInput))
				{
					StatusText.Text = "Schedule canceled.";
					return;
				}

				if (!TryParseDayFlags(dayInput, out var dayFlags))
				{
					StatusText.Text = "Invalid day list.";
					return;
				}

				var defaultTime = selected.IsGroup
					? selected.Group?.PlayTime?.ToString(@"hh\:mm\:ss") ?? "08:00:00"
					: selected.Item?.PlayTime?.ToString(@"hh\:mm\:ss") ?? "08:00:00";

				var timeInput = Microsoft.VisualBasic.Interaction.InputBox(
					"Recurring time (HH:mm:ss):",
					$"Schedule {label}",
					defaultTime);

				if (!TimeSpan.TryParse(timeInput, out var runTime))
				{
					StatusText.Text = "Invalid time format.";
					return;
				}

				if (selected.IsGroup && selected.Group != null)
				{
					selected.Group.DaysOfWeek = dayFlags;
					selected.Group.PlayTime = runTime;
					foreach (var item in GetGroupItems(editor, selected.Group.Id))
					{
						item.ScheduledStart = null;
					}
				}
				else if (selected.Item != null)
				{
					selected.Item.ScheduledStart = null;
					selected.Item.DaysOfWeek = dayFlags;
					selected.Item.PlayTime = runTime;
				}

				StatusText.Text = $"Scheduled recurring: {label} ({dayFlags}) @ {runTime:hh\\:mm\\:ss}";
			}

			if (PlaylistTabs.SelectedItem is TabItem tab)
			{
				RefreshTreeRowsForTab(tab);
			}
			UpdateStatusBar();
		}

		private IEnumerable<PlaylistItem> GetGroupItems(EditorPlaylistEditor editor, string groupId)
		{
			var groupsById = editor.Playlist.Groups.ToDictionary(g => g.Id, g => g);
			var visited = new HashSet<string>(StringComparer.Ordinal);
			var stack = new Stack<string>();
			stack.Push(groupId);

			while (stack.Count > 0)
			{
				var id = stack.Pop();
				if (!visited.Add(id) || !groupsById.TryGetValue(id, out var group))
					continue;

				foreach (var itemId in group.ItemIds)
				{
					var item = editor.Playlist.Items.FirstOrDefault(i => i.ItemId == itemId);
					if (item != null)
						yield return item;
				}

				foreach (var child in group.ChildGroupIds)
					stack.Push(child);
			}
		}

		private void MenuClearSchedule_Click(object sender, RoutedEventArgs e)
		{
			var editor = GetCurrentEditor();
			var listView = GetCurrentListView();
			if (editor == null || listView == null)
			{
				MessageBox.Show("Please open a playlist first", "Scheduler", MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}

			if (listView.SelectedItem is not PlaylistTreeRow selected)
			{
				StatusText.Text = "Select an item or group to clear the schedule for";
				return;
			}

			var label = selected.IsGroup ? selected.Group?.Name ?? "Group" : selected.Item?.Title ?? "Item";

			if (selected.IsGroup && selected.Group != null)
			{
				selected.Group.PlayTime = null;
				selected.Group.DaysOfWeek = DayOfWeekFlags.None;
				foreach (var item in GetGroupItems(editor, selected.Group.Id))
				{
					item.ScheduledStart = null;
					item.PlayTime = null;
					item.DaysOfWeek = DayOfWeekFlags.None;
				}
			}
			else if (selected.Item != null)
			{
				selected.Item.ScheduledStart = null;
				selected.Item.PlayTime = null;
				selected.Item.DaysOfWeek = DayOfWeekFlags.None;
			}

			StatusText.Text = $"Schedule cleared: {label}";

			if (PlaylistTabs.SelectedItem is TabItem tab)
			{
				RefreshTreeRowsForTab(tab);
			}
			UpdateStatusBar();
		}

		private static bool TryParseDayFlags(string input, out DayOfWeekFlags flags)
		{
			flags = DayOfWeekFlags.None;
			if (string.IsNullOrWhiteSpace(input))
				return false;

			var normalized = input.Trim();
			if (string.Equals(normalized, "all", StringComparison.OrdinalIgnoreCase))
			{
				flags = DayOfWeekFlags.All;
				return true;
			}

			foreach (var token in normalized.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
			{
				var day = token.Trim().ToLowerInvariant();
				flags |= day switch
				{
					"sun" or "sunday" => DayOfWeekFlags.Sunday,
					"mon" or "monday" => DayOfWeekFlags.Monday,
					"tue" or "tues" or "tuesday" => DayOfWeekFlags.Tuesday,
					"wed" or "wednesday" => DayOfWeekFlags.Wednesday,
					"thu" or "thur" or "thurs" or "thursday" => DayOfWeekFlags.Thursday,
					"fri" or "friday" => DayOfWeekFlags.Friday,
					"sat" or "saturday" => DayOfWeekFlags.Saturday,
					_ => DayOfWeekFlags.None
				};
			}

			return flags != DayOfWeekFlags.None;
		}

		private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
		{
			if (parent == null)
				return null;

			for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
			{
				var child = VisualTreeHelper.GetChild(parent, i);
				if (child is T typed)
					return typed;

				var descendent = FindVisualChild<T>(child);
				if (descendent != null)
					return descendent;
			}

			return null;
		}

					private void PlaylistTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
					{
						UpdateStatusBar();
					}

					/// <summary>
					/// Converts seconds to HH:MM:SS format
					/// </summary>
					private string FormatTime(double? seconds)
					{
						if (seconds == null || seconds < 0)
							return "00:00:00";

						var ts = TimeSpan.FromSeconds(seconds.Value);
						return ts.ToString(@"hh\:mm\:ss");
					}
				}

				/// <summary>
				/// Converts seconds (double) to HH:MM:SS format for display
				/// </summary>
				public class TimeSecondsConverter : System.Windows.Data.IValueConverter
				{
					public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
					{
						double? seconds = value switch
						{
							double d => d,
							float f => f,
							int i => i,
							TimeSpan ts => ts.TotalSeconds,
							_ => null
						};

						if (seconds == null || seconds < 0)
							return "00:00:00";

						var time = TimeSpan.FromSeconds(seconds.Value);
						return time.ToString(@"hh\:mm\:ss");
					}

					public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
					{
						if (value is string timeStr && TimeSpan.TryParse(timeStr, out var ts))
							return ts.TotalSeconds;
						return 0.0;
					}
				}

				public class DepthToIndentConverter : IValueConverter
				{
					public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
					{
						if (value is int depth && depth > 0)
						{
							return depth * 16.0;
						}

						return 0.0;
					}

					public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
					{
						return 0;
					}
				}

				public class GroupGlyphConverter : IValueConverter
				{
					public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
					{
						if (value is OPOP.PlaylistEditor.MainWindow.PlaylistTreeRow row && row.IsGroup)
						{
							return row.IsExpanded ? "▼" : "▶";
						}

						return string.Empty;
					}

					public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
					{
						return false;
					}
				}

				public class DurationDisplayConverter : IValueConverter
				{
					public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
					{
						if (value is OPOP.PlaylistEditor.MainWindow.PlaylistTreeRow row)
						{
							// For group rows, display GroupTotalDurationSeconds; for item rows, display DurationSeconds
							double? seconds = row.IsGroup ? row.GroupTotalDurationSeconds : row.DurationSeconds;

							if (seconds == null || seconds < 0)
								return "00:00:00";

							var time = TimeSpan.FromSeconds(seconds.Value);
							return time.ToString(@"hh\:mm\:ss");
						}

						return "00:00:00";
					}

					public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
					{
						return 0.0;
					}
				}
			}

