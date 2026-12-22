using System;
using System.IO;
using System.Text.Json;
using System.Xml.Serialization;
using System.Collections.ObjectModel;

namespace OPOP.Core.Models
{
    public static class PlaylistSerializer
    {
        public static string ToJson(Playlist playlist, JsonSerializerOptions? opts = null)
        {
            opts ??= new JsonSerializerOptions { WriteIndented = true };
            return JsonSerializer.Serialize(playlist, opts);
        }

        public static Playlist FromJson(string json, JsonSerializerOptions? opts = null)
        {
            opts ??= new JsonSerializerOptions();
            var playlist = JsonSerializer.Deserialize<Playlist>(json, opts) ?? new Playlist();

            // Ensure Items is an ObservableCollection after deserialization
            if (playlist.Items != null && !(playlist.Items is System.Collections.ObjectModel.ObservableCollection<PlaylistItem>))
            {
                playlist.Items = new System.Collections.ObjectModel.ObservableCollection<PlaylistItem>(playlist.Items);
            }

            MigrateGroupLinkage(playlist);
            MigrateLegacyCropOffsets(playlist);

            return playlist;
        }

        /// <summary>
        /// Older saved playlists linked ClipGroup.ItemIds using PlaylistItem.Id (the file path),
        /// which breaks whenever a file is relocated. Newer playlists use the stable PlaylistItem.ItemId.
        /// This repairs any group references that still point at the old path-based Id by remapping
        /// them to the corresponding item's stable ItemId.
        /// </summary>
        private static void MigrateGroupLinkage(Playlist playlist)
        {
            if (playlist.Items == null || playlist.Groups == null || playlist.Groups.Count == 0)
                return;

            var itemIdSet = new System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal);
            var byLegacyId = new System.Collections.Generic.Dictionary<string, PlaylistItem>(System.StringComparer.OrdinalIgnoreCase);

            foreach (var item in playlist.Items)
            {
                if (string.IsNullOrWhiteSpace(item.ItemId))
                {
                    item.ItemId = System.Guid.NewGuid().ToString();
                }

                itemIdSet.Add(item.ItemId);

                if (!string.IsNullOrWhiteSpace(item.Id) && !byLegacyId.ContainsKey(item.Id))
                {
                    byLegacyId[item.Id] = item;
                }
            }

            foreach (var group in playlist.Groups)
            {
                if (group.ItemIds == null)
                    continue;

                for (var i = 0; i < group.ItemIds.Count; i++)
                {
                    var reference = group.ItemIds[i];
                    if (string.IsNullOrWhiteSpace(reference) || itemIdSet.Contains(reference))
                        continue;

                    if (byLegacyId.TryGetValue(reference, out var matchedItem))
                    {
                        group.ItemIds[i] = matchedItem.ItemId;
                    }
                }
            }
        }

        public static void SaveJsonToFile(Playlist playlist, string path)
        {
            File.WriteAllText(path, ToJson(playlist));
        }

        public static Playlist LoadJsonFromFile(string path)
        {
            var txt = File.ReadAllText(path);
            return FromJson(txt);
        }

        public static void SaveXmlToFile(Playlist playlist, string path)
        {
            var xs = new XmlSerializer(typeof(Playlist));
            using var fs = File.Create(path);
            xs.Serialize(fs, playlist);
        }

        public static Playlist LoadXmlFromFile(string path)
        {
            var xs = new XmlSerializer(typeof(Playlist));
            using var fs = File.OpenRead(path);
            var playlist = (Playlist)xs.Deserialize(fs)!;

            if (playlist.Items != null && !(playlist.Items is System.Collections.ObjectModel.ObservableCollection<PlaylistItem>))
            {
                playlist.Items = new System.Collections.ObjectModel.ObservableCollection<PlaylistItem>(playlist.Items);
            }

            MigrateGroupLinkage(playlist);
            MigrateLegacyCropOffsets(playlist);

            return playlist;
        }

        /// <summary>
        /// Repairs older crop metadata where width/height were reduced but offsets stayed at
        /// zero, which visually shifts framing to the right/bottom. Only applies when source
        /// dimensions were persisted and indicate a true reduced crop.
        /// </summary>
        private static void MigrateLegacyCropOffsets(Playlist playlist)
        {
            if (playlist.Items == null || playlist.Items.Count == 0)
                return;

            foreach (var item in playlist.Items)
            {
                var sourceWidth = item.VideoSourceWidth ?? 0;
                var sourceHeight = item.VideoSourceHeight ?? 0;
                var cropWidth = item.CropWidth ?? 0;
                var cropHeight = item.CropHeight ?? 0;

                if (sourceWidth <= 0 || sourceHeight <= 0 || cropWidth <= 0 || cropHeight <= 0)
                    continue;

                if (cropWidth < sourceWidth && (item.CropX ?? 0) == 0)
                {
                    item.CropX = Math.Clamp((sourceWidth - cropWidth) / 2, 0, Math.Max(0, sourceWidth - 1));
                }

                if (cropHeight < sourceHeight && (item.CropY ?? 0) == 0)
                {
                    item.CropY = Math.Clamp((sourceHeight - cropHeight) / 2, 0, Math.Max(0, sourceHeight - 1));
                }

                if (item.CropX.HasValue)
                {
                    item.CropX = Math.Clamp(item.CropX.Value, 0, Math.Max(0, sourceWidth - 1));
                    if (item.CropWidth.HasValue)
                        item.CropWidth = Math.Clamp(item.CropWidth.Value, 1, Math.Max(1, sourceWidth - item.CropX.Value));
                }

                if (item.CropY.HasValue)
                {
                    item.CropY = Math.Clamp(item.CropY.Value, 0, Math.Max(0, sourceHeight - 1));
                    if (item.CropHeight.HasValue)
                        item.CropHeight = Math.Clamp(item.CropHeight.Value, 1, Math.Max(1, sourceHeight - item.CropY.Value));
                }
            }
        }
    }
}
