using System.Windows;
using Obfy.Interop;

namespace Obfy.UI.Services;

/// <summary>
/// <see cref="IUiDispatcher"/> backed by WPF's <see cref="Application.Current"/> dispatcher.
/// </summary>
public sealed class WpfUiDispatcher : IUiDispatcher
{
    public bool IsShuttingDown =>
        Application.Current?.Dispatcher is { } dispatcher &&
        (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished);

    public bool CheckAccess() =>
        Application.Current?.Dispatcher is not { } dispatcher || dispatcher.CheckAccess();

    public void BeginInvoke(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (Application.Current?.Dispatcher is not { } dispatcher)
            return;

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        _ = dispatcher.BeginInvoke(action);
    }
}
