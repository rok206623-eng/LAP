namespace LAP.Models.Engines.Common;

public sealed class EngineStateChangedEventArgs : EventArgs
{
    public EngineState PreviousState { get; }
    public EngineState CurrentState { get; }

    public EngineStateChangedEventArgs(
        EngineState previousState,
        EngineState currentState)
    {
        PreviousState = previousState;
        CurrentState = currentState;
    }
}