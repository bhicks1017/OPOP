using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Windows;
using OPOP.Core.Models;

namespace OPOP.Editor
{
    public static class SharedPlaylistClipboard
    {
        public sealed class GroupClipboardData
        {
            public List<PlaylistItem> Items { get; set; } = new();
            public List<ClipGroup> Groups { get; set; } = new();
            public List<string> RootGroupIds { get; set; } = new();
        }

        private const string ClipboardFormat = "OPOP.PlaylistItems";
        private const string ClipboardGroupFormat = "OPOP.PlaylistGroups";

        // Cross-process drag/drop format. Distinct from the clipboard formats above so drag-over
        // handlers can distinguish an OS clipboard paste from a live drag originating in another
        // instance of the app, even though the payload shape is the same.
        public const string DragGroupFormat = "OPOP.PlaylistDragGroups";

        /// <summary>
        /// Builds a serializable JSON payload for a drag operation containing loose items and/or
        /// grouped rows. Safe to call with an empty groups list when only items are being dragged.
        /// </summary>
        public static string PackDragPayload(IEnumerable<PlaylistItem> items, GroupClipboardData? groupData)
        {
            var payload = new GroupClipboardData
            {
                Items = items.Select(CloneItem).Where(i => i != null).Cast<PlaylistItem>().ToList(),
                Groups = groupData?.Groups.Select(CloneGroup).Where(g => g != null).Cast<ClipGroup>().ToList() ?? new List<ClipGroup>(),
                RootGroupIds = groupData?.RootGroupIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList() ?? new List<string>()
            };

            return JsonSerializer.Serialize(payload);
        }

        /// <summary>
        /// Deserializes a drag payload produced by <see cref="PackDragPayload"/>. Returns null if the
        /// JSON is missing/invalid. Cloning re-runs here as well so callers always get fresh instances
        /// safe to mutate (e.g. re-assigning IDs) without touching the sender's original objects.
        /// </summary>
        public static GroupClipboardData? UnpackDragPayload(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                var payload = JsonSerializer.Deserialize<GroupClipboardData>(json);
                if (payload == null)
                    return null;

                return new GroupClipboardData
                {
                    Items = payload.Items.Select(CloneItem).Where(i => i != null).Cast<PlaylistItem>().ToList(),
                    Groups = payload.Groups.Select(CloneGroup).Where(g => g != null).Cast<ClipGroup>().ToList(),
                    RootGroupIds = payload.RootGroupIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList()
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Reassigns fresh IDs to every item and group in the payload (and fixes up ParentGroupId,
        /// ChildGroupIds, ItemIds, and RootGroupIds references accordingly) so it can be inserted
        /// into a target playlist without colliding with IDs that already exist there. This is
        /// required for cross-process drag/drop since the payload may originate from a playlist
        /// that shares no state with the drop target.
        /// </summary>
        public static void RemapIds(GroupClipboardData data)
        {
            var itemIdMap = new Dictionary<string, string>();
            foreach (var item in data.Items)
            {
                var newId = Guid.NewGuid().ToString();
                itemIdMap[item.ItemId] = newId;
                item.ItemId = newId;
            }

            var groupIdMap = new Dictionary<string, string>();
            foreach (var group in data.Groups)
            {
                groupIdMap[group.Id] = Guid.NewGuid().ToString();
            }

            foreach (var group in data.Groups)
            {
                group.Id = groupIdMap[group.Id];

                group.ParentGroupId = !string.IsNullOrWhiteSpace(group.ParentGroupId) && groupIdMap.TryGetValue(group.ParentGroupId, out var newParentId)
                    ? newParentId : null;

                group.ChildGroupIds
                    .Select(id => groupIdMap.TryGetValue(id, out var mapped) ? mapped : id)
                    .ToList();

                group.ItemIds = group.ItemIds
                    .Select(id => itemIdMap.TryGetValue(id, out var mapped) ? mapped : id)
                    .ToList();
            }

            foreach (var item in data.Items)
                item.GroupId = item.GroupId != null && groupIdMap.TryGetValue(item.GroupId, out var mappedGroup)
                    ? mappedGroup : null;

            data.RootGroupIds = data.RootGroupIds
                .Select(id => groupIdMap.TryGetValue(id, out var mapped) ? mapped : id)
                .ToList();
        }

        public static void SetItems(IEnumerable<PlaylistItem> items)
        {
            var payload = items
                .Select(CloneItem)
                .Where(i => i != null)
                .Cast<PlaylistItem>()
                .ToList();

            if (payload.Count == 0)
                return;

            var json = JsonSerializer.Serialize(payload);
            var dataObject = new DataObject();
            dataObject.SetData(ClipboardFormat, json);
            Clipboard.SetDataObject(dataObject, true);
        }

        public static void SetGroupData(GroupClipboardData data)
        {
            if (data == null || data.Groups.Count == 0)
                return;

            var payload = new GroupClipboardData
            {
                Items = data.Items.Select(CloneItem).Where(i => i != null).Cast<PlaylistItem>().ToList(),
                Groups = data.Groups.Select(CloneGroup).Where(g => g != null).Cast<ClipGroup>().ToList(),
                RootGroupIds = data.RootGroupIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList()
            };

            if (payload.Groups.Count == 0 || payload.RootGroupIds.Count == 0)
                return;

            var itemJson = JsonSerializer.Serialize(payload.Items);
            var groupJson = JsonSerializer.Serialize(payload);
            var dataObject = new DataObject();
            dataObject.SetData(ClipboardFormat, itemJson);
            dataObject.SetData(ClipboardGroupFormat, groupJson);
            Clipboard.SetDataObject(dataObject, true);
        }

        public static GroupClipboardData? GetGroupData()
        {
            try
            {
                if (!Clipboard.ContainsData(ClipboardGroupFormat))
                    return null;

                if (Clipboard.GetData(ClipboardGroupFormat) is not string json || string.IsNullOrWhiteSpace(json))
                    return null;

                var payload = JsonSerializer.Deserialize<GroupClipboardData>(json);
                if (payload == null)
                    return null;

                return new GroupClipboardData
                {
                    Items = payload.Items.Select(CloneItem).Where(i => i != null).Cast<PlaylistItem>().ToList(),
                    Groups = payload.Groups.Select(CloneGroup).Where(g => g != null).Cast<ClipGroup>().ToList(),
                    RootGroupIds = payload.RootGroupIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList()
                };
            }
            catch
            {
                return null;
            }
        }

        public static List<PlaylistItem> GetItems()
        {
            try
            {
                if (Clipboard.ContainsData(ClipboardFormat) && Clipboard.GetData(ClipboardFormat) is string json && !string.IsNullOrWhiteSpace(json))
                {
                    var items = JsonSerializer.Deserialize<List<PlaylistItem>>(json);
                    if (items != null)
                    {
                        return items
                            .Select(CloneItem)
                            .Where(i => i != null)
                            .Cast<PlaylistItem>()
                            .ToList();
                    }
                }

                var groupData = GetGroupData();
                if (groupData?.Items != null && groupData.Items.Count > 0)
                {
                    return groupData.Items
                        .Select(CloneItem)
                        .Where(i => i != null)
                        .Cast<PlaylistItem>()
                        .ToList();
                }

                return new List<PlaylistItem>();
            }
            catch
            {
                return new List<PlaylistItem>();
            }
        }

        private static PlaylistItem? CloneItem(PlaylistItem? source)
        {
            if (source == null)
                return null;

            var json = JsonSerializer.Serialize(source);
            return JsonSerializer.Deserialize<PlaylistItem>(json);
        }

        private static ClipGroup? CloneGroup(ClipGroup? source)
        {
            if (source == null)
                return null;

            var json = JsonSerializer.Serialize(source);
            return JsonSerializer.Deserialize<ClipGroup>(json);
        }

        /// <summary>
        /// Safely checks whether the drag/drop data object carries the given in-process CLR
        /// format. On .NET 5+, OLE drag/drop marshaling of non-serializable CLR types (like
        /// PlaylistTreeRow/ClipGroup/PlaylistItem, none of which are [Serializable]) throws when
        /// the drop target is a different OS process. Without this guard, that exception can
        /// abort the entire DragEnter/DragOver/Drop evaluation before the cross-process
        /// <see cref="DragGroupFormat"/> JSON fallback is ever checked, which is why drags
        /// between separate app windows/processes were showing a "no-drop" cursor.
        /// </summary>
        public static bool SafeGetDataPresent(IDataObject data, Type format)
        {
            try
            {
                return data.GetDataPresent(format);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Safely retrieves in-process drag/drop data for the given CLR format, swallowing any
        /// cross-process marshaling exception (see <see cref="SafeGetDataPresent"/>).
        /// </summary>
        public static object? SafeGetData(IDataObject data, Type format)
        {
            try
            {
                return data.GetData(format);
            }
            catch
            {
                return null;
            }
        }
    }
}
