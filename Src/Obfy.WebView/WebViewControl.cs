using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Wpf;
using Obfy.Interop;

namespace Obfy.WebView;

/// <summary>The WebView2 host control, and the <see cref="IWebViewInterop"/> the bridge pushes events through.</summary>
public class WebViewControl : WebView2, IWebViewInterop
{
    internal enum DeliveryDropReason
    {
        None,
        NotInitialized,
        OriginRejected,
    }

    private readonly ILogger _logger;

    /// <summary>Whether the page has been found unreachable since the last message that reached it. UI thread only.</summary>
    private bool _unreachableLogged;

    /// <summary>Why the most recent <see cref="PostToPage"/> call declined to post. UI thread only.</summary>
    private DeliveryDropReason _lastDropReason;

    /// <summary>
    /// Installed by <see cref="WebViewHandler"/> to gate posting to allowed, non-error origins only. Fails closed when unset.
    /// </summary>
    internal Func<string?, bool>? OriginGate { get; set; }

    public WebViewControl() : this((ILogger)NullLogger.Instance)
    {
    }

    public WebViewControl(ILogger<WebViewControl> logger) : this((ILogger)logger)
    {
    }

    /// <summary>For tests: the control with its log lines sent to <paramref name="logger"/>.</summary>
    protected WebViewControl(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Always queued to the UI thread, even when called on it. Messages are posted from pool threads and the UI thread;
    /// one delivered at once on the UI thread would overtake those already queued from the others, so the page could end
    /// on an older state. One queue for all keeps the order they were posted in.
    /// </summary>
    public void PostWebMessageAsJson(string json) => Dispatcher.BeginInvoke(() => Deliver(json));

    /// <summary>
    /// Hands <paramref name="message"/> to the page, on the UI thread, or drops it while the page is not there. After the
    /// browser process exits (or the control is disposed) every post fails: the first failure is logged, the rest are
    /// dropped quietly until a message gets through again.
    /// </summary>
    internal void Deliver(string message)
    {
        try
        {
            _lastDropReason = DeliveryDropReason.None;
            if (!PostToPage(message))
            {
                _logger.LogDebug(
                    _lastDropReason == DeliveryDropReason.OriginRejected
                        ? "Message dropped: OriginGate rejected posting"
                        : "Message dropped: CoreWebView2 not initialized");
                return;
            }

            _unreachableLogged = false;
        }
        // ArgumentException: malformed JSON surfaces from CoreWebView2 as E_INVALIDARG; inside a dispatcher delegate it
        // would be an unhandled exception and take the app down.
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or COMException or ArgumentException)
        {
            if (!_unreachableLogged)
            {
                _unreachableLogged = true;
                _logger.LogWarning("Messages to the page dropped: WebView2 cannot be reached ({ExceptionType})", ex.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Posts <paramref name="message"/> to the page; false while the core is not initialized or the active document is not
    /// on an allowed non-error origin. Throws what the core throws once it cannot be reached (its getter as well as the post).
    /// Overridable so a test can stand in for a WebView2.
    /// </summary>
    protected virtual bool PostToPage(string message)
    {
        var core = CoreWebView2;
        return TryPostToCore(core?.Source, core is not null ? core.PostWebMessageAsJson : null, message);
    }

    internal bool TryPostToCore(string? source, Action<string>? postToCore, string message)
    {
        if (postToCore is null)
        {
            _lastDropReason = DeliveryDropReason.NotInitialized;
            return false;
        }

        if (!CanPostToSource(source))
        {
            _lastDropReason = DeliveryDropReason.OriginRejected;
            return false;
        }

        postToCore(message);
        return true;
    }

    internal bool CanPostToSource(string? source) => OriginGate?.Invoke(source) == true;
}
