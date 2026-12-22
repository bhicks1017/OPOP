namespace OPOP.Core.Services.UndoRedo
{
    /// <summary>
    /// Legacy command interface for backwards compatibility.
    /// This interface represents the old command pattern that has been replaced by IUndoableCommand.
    /// </summary>
    public interface ICommand
    {
        void Execute();
        void Unexecute();
    }
}
