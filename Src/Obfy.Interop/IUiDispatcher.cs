namespace Obfy.Interop;

/// <summary>
/// Marshals work onto the UI thread when an event is published before UI controls exist.
/// </summary>
public interface IUiDispatcher
{
    /// <summary>True when the UI dispatcher is shutting down or has already shut down.</summary>
    bool IsShuttingDown { get; }

    /// <summary>True when the calling thread has direct access to the UI thread.</summary>
    bool CheckAccess();

    /// <summary>Schedules <paramref name="action"/> asynchronously on the UI thread.</summary>
    void BeginInvoke(Action action);
}
