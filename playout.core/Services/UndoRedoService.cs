using System.Collections.Generic;
using OPOP.Core.Interfaces;

namespace OPOP.Core.Services
{
    public class UndoRedoService
    {
        private readonly Stack<IUndoableCommand> _undo = new Stack<IUndoableCommand>();
        private readonly Stack<IUndoableCommand> _redo = new Stack<IUndoableCommand>();

        public bool CanUndo => _undo.Count > 0;
        public bool CanRedo => _redo.Count > 0;

        public void Execute(IUndoableCommand cmd)
        {
            cmd.Execute();
            _undo.Push(cmd);
            _redo.Clear();
        }

        public void Undo()
        {
            if (!CanUndo) return;
            var cmd = _undo.Pop();
            cmd.Undo();
            _redo.Push(cmd);
        }

        public void Redo()
        {
            if (!CanRedo) return;
            var cmd = _redo.Pop();
            cmd.Execute();
            _undo.Push(cmd);
        }

        public void Clear()
        {
            _undo.Clear();
            _redo.Clear();
        }
    }
}
