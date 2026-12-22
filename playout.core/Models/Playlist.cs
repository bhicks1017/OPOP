using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace OPOP.Core.Models
{
    public class Playlist
    {
        public string Name { get; set; } = string.Empty;
        public ObservableCollection<PlaylistItem> Items { get; set; } = new ObservableCollection<PlaylistItem>();

        /// <summary>
        /// Optional groups (blocks) of clips for scheduling or stacking
        /// </summary>
        public List<ClipGroup> Groups { get; set; } = new List<ClipGroup>();
    }
}
