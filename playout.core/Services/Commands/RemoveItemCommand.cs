using OPOP.Core.Interfaces;
using OPOP.Core.Models;

namespace OPOP.Core.Services.Commands
{
    public class RemoveItemCommand : IUndoableCommand
    {
        private readonly Playlist _playlist;
        private readonly PlaylistItem _item;
        private int _index;

        public RemoveItemCommand(Playlist playlist, PlaylistItem item)
        {
            _playlist = playlist;
            _item = item;
            _index = -1;
        }

        public void Execute()
        {
            _index = _playlist.Items.IndexOf(_item);
            if (_index >= 0) _playlist.Items.RemoveAt(_index);
        }

        public void Undo()
        {
            if (_index >= 0)
                _playlist.Items.Insert(_index, _item);
            else
                _playlist.Items.Add(_item);
        }
    }
}
