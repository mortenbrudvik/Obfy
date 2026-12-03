namespace Obfy.App.Sessions;

/// <summary>
/// Defers session publish/change notifications on the calling thread while <see cref="RunCoordinator.WhileIdle"/> holds
/// the coordinator lock, so disk probes and event publishing never execute under <c>RunCoordinator._gate</c>.
/// </summary>
internal sealed class DeferredPublishState
{
    [ThreadStatic]
    private static Dictionary<DeferredPublishState, (int Depth, bool Pending)>? t_states;

    public void Begin()
    {
        var states = t_states ??= [];
        states.TryGetValue(this, out var current);
        states[this] = (current.Depth + 1, current.Pending);
    }

    public bool TryDefer()
    {
        if (t_states is null || !t_states.TryGetValue(this, out var current) || current.Depth == 0)
            return false;

        t_states[this] = (current.Depth, true);
        return true;
    }

    public bool End()
    {
        if (t_states is null || !t_states.TryGetValue(this, out var current) || current.Depth == 0)
            return false;

        if (current.Depth == 1)
        {
            t_states.Remove(this);
            return current.Pending;
        }

        t_states[this] = (current.Depth - 1, current.Pending);
        return false;
    }
}
