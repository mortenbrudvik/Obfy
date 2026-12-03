using System.Windows;
using Obfy.App.Services;

namespace Obfy.Interop;

/// <summary>
/// <see cref="IEventPublisher"/> over <see cref="ApiEventAggregator"/>. The aggregator needs the web view, which is a WPF
/// control built on the UI thread, so it is resolved on the first publish and not when a service that publishes is
/// created: a session resolved on a pool thread must not be what builds the control. If a pool thread publishes before the
/// aggregator exists, the call is marshaled to the application dispatcher.
/// </summary>
public sealed class ApiEventPublisher(Lazy<ApiEventAggregator> events) : IEventPublisher
{
    public void Publish(string eventName, object? data)
    {
        if (!events.IsValueCreated && Application.Current?.Dispatcher is { } dispatcher)
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            if (!dispatcher.CheckAccess())
            {
                _ = dispatcher.BeginInvoke(() => Publish(eventName, data));
                return;
            }
        }

        events.Value.Publish(eventName, data);
    }
}
