using OPOP.Core.Interfaces;
using OPOP.Core.Models;

namespace OPOP.Core.Services.Commands
{
    public class AddItemCommand : IUndoableCommand
    {
        private readonly Playlist _playlist;
        private readonly PlaylistItem _item;
        private readonly int _index;

        public AddItemCommand(Playlist playlist, PlaylistItem item, int index = -1)
        {
            _playlist = playlist;
            _item = item;
            _index = index;
        }

        public void Execute()
        {
            if (_index >= 0 && _index <= _playlist.Items.Count)
                _playlist.Items.Insert(_index, _item);
            else
                _playlist.Items.Add(_item);
        }

        public void Undo()
        {
            _playlist.Items.Remove(_item);
        }
    }
}
