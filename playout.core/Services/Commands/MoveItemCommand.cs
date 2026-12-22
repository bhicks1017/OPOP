using OPOP.Core.Interfaces;
using OPOP.Core.Models;
using System.Linq;

namespace OPOP.Core.Services.Commands
{
    public class MoveItemCommand : IUndoableCommand
    {
        private readonly Playlist _playlist;
        private readonly string _itemId;
        private readonly int _toIndex;
        private int _fromIndex;

        public MoveItemCommand(Playlist playlist, string itemId, int toIndex)
        {
            _playlist = playlist;
            _itemId = itemId;
            _toIndex = toIndex;
            _fromIndex = -1;
        }

        public void Execute()
        {
            var item = _playlist.Items.FirstOrDefault(i => i.Id == _itemId);
            if (item == null) return;
            _fromIndex = _playlist.Items.IndexOf(item);
            if (_fromIndex < 0) return;
            _playlist.Items.RemoveAt(_fromIndex);
            int insertIndex = _toIndex;
            if (insertIndex > _playlist.Items.Count) insertIndex = _playlist.Items.Count;
            _playlist.Items.Insert(insertIndex, item);
        }

        public void Undo()
        {
            var item = _playlist.Items.FirstOrDefault(i => i.Id == _itemId);
            if (item == null) return;
            var curIndex = _playlist.Items.IndexOf(item);
            if (curIndex < 0) return;
            _playlist.Items.RemoveAt(curIndex);
            int insertIndex = _fromIndex;
            if (insertIndex > _playlist.Items.Count) insertIndex = _playlist.Items.Count;
            _playlist.Items.Insert(insertIndex, item);
        }
    }
}
