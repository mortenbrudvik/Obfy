using Obfy.App.Services;

namespace Obfy.Interop;

/// <summary>
/// <see cref="IEventPublisher"/> over <see cref="ApiEventAggregator"/>. The aggregator needs the web view, which is a UI
/// control built on the UI thread, so it is resolved on the first publish and not when a service that publishes is
/// created: a session resolved on a pool thread must not be what builds the control. If a pool thread publishes before the
/// aggregator exists, the call is marshaled via <see cref="IUiDispatcher"/> when supplied.
/// </summary>
public sealed class ApiEventPublisher(Lazy<ApiEventAggregator> events, IUiDispatcher? dispatcher = null) : IEventPublisher
{
    public void Publish(string eventName, object? data)
    {
        if (!events.IsValueCreated && dispatcher is not null)
        {
            if (dispatcher.IsShuttingDown)
                return;

            if (!dispatcher.CheckAccess())
            {
                dispatcher.BeginInvoke(() => Publish(eventName, data));
                return;
            }
        }

        events.Value.Publish(eventName, data);
    }
}
