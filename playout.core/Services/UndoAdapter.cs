using OPOP.Core.Interfaces;
using OPOP.Core.Services.UndoRedo;

namespace OPOP.Core.Services
{
    /// <summary>
    /// Adapter that wraps legacy ICommand (OPOP.Core.Services.UndoRedo.ICommand) into IUndoableCommand
    /// so the centralized UndoRedoService (IUndoableCommand-based) can execute existing legacy commands.
    /// </summary>
    public class UndoAdapter : IUndoableCommand
    {
        private readonly OPOP.Core.Services.UndoRedo.ICommand _legacy;

        public UndoAdapter(OPOP.Core.Services.UndoRedo.ICommand legacy)
        {
            _legacy = legacy;
        }

        public void Execute() => _legacy.Execute();

        public void Undo() => _legacy.Unexecute();
    }
}
