using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using OPOP.Core.Models;

namespace OPOP.Editor
{
    /// <summary>
    /// Simple playlist editor module: create, edit, save, load playlists using JSON storage.
    /// UI code can use this module even from a remote machine by sharing the playlist files.
    /// </summary>
    public class PlaylistEditor
    {
        public Playlist Playlist { get; private set; }
        private PlaylistItem? _clipboard;
        // Use the central UndoRedoService (IUndoableCommand based). UI can replace this instance if desired.
        public OPOP.Core.Services.UndoRedoService Undo { get; set; } = new OPOP.Core.Services.UndoRedoService();


        public PlaylistEditor()
        {
            Playlist = new Playlist();
        }

        public void Create(string name)
        {
            Playlist = new Playlist { Name = name };
        }

        /// <summary>
        /// Replace the current playlist instance with an existing one (used by hosts that load a playlist file).
        /// </summary>
        public void SetPlaylist(Playlist playlist)
        {
            Playlist = playlist;
        }

        public void AddItem(PlaylistItem item)
        {
            // Placeholder no-op change to validate patch application.
            var cmd = new OPOP.Core.Services.Commands.AddItemCommand(Playlist, item);
            Undo.Execute(cmd);
        }

        /// <summary>
        /// Alias for AddItem to match UI call sites that use AddPlaylistItem() naming.
        /// </summary>
        public void AddPlaylistItem(PlaylistItem item)
        {
            AddItem(item);
        }

        /// <summary>
        /// Copy an item by id to the internal clipboard (deep copy of basic fields).
        /// </summary>
        public void CopyItem(string id)
        {
            var item = Playlist.Items.FirstOrDefault(i => i.ItemId == id);
            if (item == null) return;
            _clipboard = new PlaylistItem
            {
                Id = item.Id,
                Title = item.Title,
                DurationSeconds = item.DurationSeconds,
                IsLive = item.IsLive,
                OverlayImage = item.OverlayImage
            };
        }

        /// <summary>
        /// Cut copies the item to clipboard and removes it from the playlist.
        /// </summary>
        public void CutItem(string id)
        {
            CopyItem(id);
            RemoveItem(id);
        }

        /// <summary>
        /// Paste the previously copied item. If index is null appends to end.
        /// A new ItemId will be generated to avoid duplicate playlist identities.
        /// </summary>
        public void PasteItem(int? index = null)
        {
            if (_clipboard == null) return;
            var copy = new PlaylistItem
            {
                Id = _clipboard.Id,
                ItemId = Guid.NewGuid().ToString(),
                Title = _clipboard.Title,
                DurationSeconds = _clipboard.DurationSeconds,
                IsLive = _clipboard.IsLive,
                OverlayImage = _clipboard.OverlayImage
            };
            var cmd = new OPOP.Core.Services.Commands.AddItemCommand(Playlist, copy, index ?? -1);
            Undo.Execute(cmd);
        }

        public void RemoveItem(string id)
        {
            var item = Playlist.Items.FirstOrDefault(i => i.ItemId == id);
            if (item == null) return;
            var cmd = new OPOP.Core.Services.Commands.RemoveItemCommand(Playlist, item);
            Undo.Execute(cmd);
        }

        public Task SaveAsync(string filePath)
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            var json = JsonSerializer.Serialize(Playlist, opts);
            Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? string.Empty);
            return File.WriteAllTextAsync(filePath, json);
        }

        public async Task LoadAsync(string filePath)
        {
            if (!File.Exists(filePath)) throw new FileNotFoundException("Playlist not found", filePath);
            var json = await File.ReadAllTextAsync(filePath);
            Playlist = OPOP.Core.Models.PlaylistSerializer.FromJson(json) ?? new Playlist();
        }

        public Task SaveXmlAsync(string filePath)
        {
            var doc = new System.Xml.Linq.XDocument();
            var root = new System.Xml.Linq.XElement("playlist");
            root.Add(new System.Xml.Linq.XElement("name", Playlist.Name));
            var itemsElem = new System.Xml.Linq.XElement("items");
            foreach (var it in Playlist.Items)
            {
                var itemElem = new System.Xml.Linq.XElement("item");
                itemElem.Add(new System.Xml.Linq.XElement("path", it.Id));
                if (!string.IsNullOrEmpty(it.Title)) itemElem.Add(new System.Xml.Linq.XElement("title", it.Title));
                if (it.DurationSeconds.HasValue) itemElem.Add(new System.Xml.Linq.XElement("duration", it.DurationSeconds.Value));
                if (it.ScheduledStart.HasValue) itemElem.Add(new System.Xml.Linq.XElement("start", it.ScheduledStart.Value.ToString("o")));
                if (!string.IsNullOrEmpty(it.OverlayImage)) itemElem.Add(new System.Xml.Linq.XElement("overlay", it.OverlayImage));
                itemsElem.Add(itemElem);
            }
            root.Add(itemsElem);
            doc.Add(root);
            Directory.CreateDirectory(Path.GetDirectoryName(filePath) ?? string.Empty);
            doc.Save(filePath);
            return Task.CompletedTask;
        }

        public Task LoadJsonAsync(string filePath) => LoadAsync(filePath);

        public async Task LoadXmlAsync(string filePath)
        {
            if (!File.Exists(filePath)) throw new FileNotFoundException("Playlist not found", filePath);
            var doc = System.Xml.Linq.XDocument.Load(filePath);
            var root = doc.Root;
            if (root == null) throw new InvalidDataException("Invalid playlist XML");
            var nameElem = root.Element("name");
            var newPl = new Playlist { Name = nameElem?.Value ?? "Untitled" };
            var itemsElem = root.Element("items");
            if (itemsElem != null)
            {
                foreach (var itemElem in itemsElem.Elements("item"))
                {
                    var path = itemElem.Element("path")?.Value ?? string.Empty;
                    var title = itemElem.Element("title")?.Value ?? System.IO.Path.GetFileName(path);
                    double? dur = null;
                    var durElem = itemElem.Element("duration");
                    if (durElem != null && double.TryParse(durElem.Value, out double d)) dur = d;
                    DateTime? start = null;
                    var startElem = itemElem.Element("start");
                    if (startElem != null && DateTime.TryParse(startElem.Value, out var st)) start = st;
                    var overlay = itemElem.Element("overlay")?.Value;
                    var it = new PlaylistItem { Id = path, Title = title, DurationSeconds = dur, ScheduledStart = start, OverlayImage = overlay };
                    newPl.Items.Add(it);
                }
            }
            Playlist = newPl;
        }

        // Group management
        public ClipGroup CreateGroup(string name)
        {
            var g = new ClipGroup { Name = name };
            Playlist.Groups.Add(g);
            return g;
        }

        public void RemoveGroup(string groupId)
        {
            var group = Playlist.Groups.FirstOrDefault(g => g.Id == groupId);
            if (group == null)
                return;

            if (!string.IsNullOrWhiteSpace(group.ParentGroupId))
            {
                var parent = Playlist.Groups.FirstOrDefault(g => g.Id == group.ParentGroupId);
                parent?.ChildGroupIds.Remove(groupId);
            }

            // Move nested groups to root to avoid orphaned references.
            foreach (var childGroupId in group.ChildGroupIds.ToList())
            {
                var child = Playlist.Groups.FirstOrDefault(g => g.Id == childGroupId);
                if (child != null)
                {
                    child.ParentGroupId = null;
                }
            }

            Playlist.Groups.Remove(group);

            // remove group affiliation from items
            foreach (var it in Playlist.Items)
            {
                if (it.GroupId == groupId)
                {
                    it.GroupId = null;
                }
            }
        }

        /// <summary>
        /// Deletes a group along with all items and nested child groups contained within it,
        /// recursively. Unlike RemoveGroup (which only ungroups/detaches), this removes the
        /// entire tree rooted at the given group.
        /// </summary>
        public void DeleteGroupAndContents(string groupId)
        {
            var group = Playlist.Groups.FirstOrDefault(g => g.Id == groupId);
            if (group == null)
                return;

            // Recursively delete child groups first.
            foreach (var childGroupId in group.ChildGroupIds.ToList())
            {
                DeleteGroupAndContents(childGroupId);
            }

            // Remove all items that belong to this group.
            var itemsInGroup = Playlist.Items.Where(i => i.GroupId == groupId).ToList();
            foreach (var item in itemsInGroup)
            {
                RemoveItem(item.ItemId);
            }

            // Detach from parent group's child list.
            if (!string.IsNullOrWhiteSpace(group.ParentGroupId))
            {
                var parent = Playlist.Groups.FirstOrDefault(g => g.Id == group.ParentGroupId);
                parent?.ChildGroupIds.Remove(groupId);
            }

            Playlist.Groups.Remove(group);
        }

        public void AddItemToGroup(string groupId, string itemId)
        {
            var g = Playlist.Groups.FirstOrDefault(x => x.Id == groupId);
            var it = Playlist.Items.FirstOrDefault(x => x.ItemId == itemId);
            if (g == null || it == null)
                return;

            if (!string.IsNullOrWhiteSpace(it.GroupId) && it.GroupId != groupId)
            {
                var oldGroup = Playlist.Groups.FirstOrDefault(x => x.Id == it.GroupId);
                oldGroup?.ItemIds.Remove(itemId);
            }

            if (!g.ItemIds.Contains(itemId))
                g.ItemIds.Add(itemId);

            it.GroupId = groupId;
        }

        public void RemoveItemFromGroup(string groupId, string itemId)
        {
            var g = Playlist.Groups.Find(x => x.Id == groupId);
            var it = Playlist.Items.FirstOrDefault(x => x.ItemId == itemId);
            if (g == null || it == null) return;
            g.ItemIds.Remove(itemId);
            if (it.GroupId == groupId) it.GroupId = null;
        }

        public void ToggleGroupStacked(string groupId)
        {
            var g = Playlist.Groups.Find(x => x.Id == groupId);
            if (g == null) return;
            g.IsStacked = !g.IsStacked;
        }
    }
}
