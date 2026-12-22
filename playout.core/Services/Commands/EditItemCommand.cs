using OPOP.Core.Interfaces;
using OPOP.Core.Models;

namespace OPOP.Core.Services.Commands
{
    public class EditItemCommand : IUndoableCommand
    {
        private readonly PlaylistItem _target;
        private readonly string? _newTitle;
        private readonly string? _newOverlay;

        private string? _oldTitle;
        private string? _oldOverlay;

        public EditItemCommand(PlaylistItem target, string? newTitle, string? newOverlay)
        {
            _target = target;
            _newTitle = newTitle;
            _newOverlay = newOverlay;
        }

        public void Execute()
        {
            _oldTitle = _target.Title;
            _oldOverlay = _target.OverlayImage;
            _target.Title = _newTitle;
            _target.OverlayImage = _newOverlay;
        }

        public void Undo()
        {
            _target.Title = _oldTitle;
            _target.OverlayImage = _oldOverlay;
        }
    }
}
