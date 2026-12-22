namespace OPOP.Core.Interfaces
{
    /// <summary>
    /// Command that supports execution and undo.
    /// </summary>
    public interface IUndoableCommand
    {
        void Execute();
        void Undo();
    }
}
