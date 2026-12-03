using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using Obfy.WebView;
using Shouldly;

namespace Obfy.Interop.Tests;

public class WebViewHandlerTests
{
    private static readonly string[] Allowed = ["https://obfy.localassets.invalid", "http://localhost:5173"];
    private static readonly HashSet<string> AllowedSet = new(Allowed, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void IsFilesDroppedMessage_OnlyTheExactToken_True()
    {
        WebViewHandler.IsFilesDroppedMessage("files.dropped").ShouldBeTrue();
        WebViewHandler.IsFilesDroppedMessage(WebViewHandler.FilesDroppedMessage).ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Files.Dropped")]
    [InlineData(" files.dropped")]
    [InlineData("files.dropped ")]
    [InlineData("files.pick")]
    [InlineData("\"files.dropped\"")]
    public void IsFilesDroppedMessage_AnythingElse_False(string? message)
    {
        WebViewHandler.IsFilesDroppedMessage(message).ShouldBeFalse();
    }

    [Fact]
    public void IsAllowedOrigin_ExactMatch_True()
    {
        WebViewHandler.IsAllowedOrigin(new Uri("https://obfy.localassets.invalid/index.html?x=1"), Allowed).ShouldBeTrue();
        WebViewHandler.IsAllowedOrigin(new Uri("http://localhost:5173/"), Allowed).ShouldBeTrue();
    }

    [Fact]
    public void IsAllowedOrigin_OtherPort_False()
    {
        WebViewHandler.IsAllowedOrigin(new Uri("http://localhost:5174/"), Allowed).ShouldBeFalse();
        WebViewHandler.IsAllowedOrigin(new Uri("https://obfy.localassets.invalid:8443/"), Allowed).ShouldBeFalse();
    }

    [Fact]
    public void IsAllowedOrigin_OtherHostOrScheme_False()
    {
        WebViewHandler.IsAllowedOrigin(new Uri("https://evil.example/"), Allowed).ShouldBeFalse();
        WebViewHandler.IsAllowedOrigin(new Uri("http://obfy.localassets.invalid/"), Allowed).ShouldBeFalse();
        WebViewHandler.IsAllowedOrigin(new Uri("https://localhost:5173/"), Allowed).ShouldBeFalse();
    }

    [Fact]
    public void IsAllowedOrigin_NoHostOrEmptyAllowlist_False()
    {
        WebViewHandler.IsAllowedOrigin(new Uri("about:blank"), Allowed).ShouldBeFalse();
        WebViewHandler.IsAllowedOrigin(new Uri("file:///C:/x.html"), Allowed).ShouldBeFalse();
        WebViewHandler.IsAllowedOrigin(new Uri("https://obfy.localassets.invalid/"), []).ShouldBeFalse();
    }

    [Fact]
    public void ShouldShowContextMenu_Editable_True() =>
        WebViewHandler.ShouldShowContextMenu(isEditable: true, hasSelection: false).ShouldBeTrue();

    [Fact]
    public void ShouldShowContextMenu_Selection_True() =>
        WebViewHandler.ShouldShowContextMenu(isEditable: false, hasSelection: true).ShouldBeTrue();

    [Fact]
    public void ShouldShowContextMenu_Neither_False() =>
        WebViewHandler.ShouldShowContextMenu(isEditable: false, hasSelection: false).ShouldBeFalse();

    [Theory]
    [InlineData(CoreWebView2ProcessFailedKind.RenderProcessExited)]
    [InlineData(CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)]
    public void RespondTo_RendererFailure_ReloadsUpToMaxReloads(CoreWebView2ProcessFailedKind kind)
    {
        // reloadsSoFar 0, 1, 2 are the 1st, 2nd and 3rd failures: each is reloaded.
        for (var reloads = 0; reloads < WebViewHandler.MaxReloads; reloads++)
            WebViewHandler.RespondTo(kind, reloads).ShouldBe(ProcessFailureResponse.Reload);

        // The 4th failure (3 reloads already spent) gives up.
        WebViewHandler.RespondTo(kind, WebViewHandler.MaxReloads).ShouldBe(ProcessFailureResponse.GiveUp);
        WebViewHandler.RespondTo(kind, WebViewHandler.MaxReloads + 1).ShouldBe(ProcessFailureResponse.GiveUp);
    }

    [Fact]
    public void RespondTo_MaxReloads_IsThree() => WebViewHandler.MaxReloads.ShouldBe(3);

    [Fact]
    public void RespondTo_BrowserProcessExited_GivesUpImmediately() =>
        WebViewHandler.RespondTo(CoreWebView2ProcessFailedKind.BrowserProcessExited, 0).ShouldBe(ProcessFailureResponse.GiveUp);

    [Theory]
    [InlineData(CoreWebView2ProcessFailedKind.GpuProcessExited)]
    [InlineData(CoreWebView2ProcessFailedKind.FrameRenderProcessExited)]
    [InlineData(CoreWebView2ProcessFailedKind.UtilityProcessExited)]
    public void RespondTo_SelfRecoveringProcess_DoesNothing(CoreWebView2ProcessFailedKind kind) =>
        WebViewHandler.RespondTo(kind, 0).ShouldBe(ProcessFailureResponse.None);

    [Fact]
    public void DefaultHostName_IsObfyLocalAssets() =>
        WebViewHandler.DefaultHostName.ShouldBe("obfy.localassets.invalid");

    [Fact]
    public void HostObjectOriginGuard_AllowedInitialUri_AttachesOnce()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.IsAttached.ShouldBeFalse();

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);

        attachCount.ShouldBe(1);
        detachCount.ShouldBe(0);
        guard.IsAttached.ShouldBeTrue();
    }

    [Fact]
    public void HostObjectOriginGuard_IdempotentReconcile_DoesNotReattach()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);
        guard.ReconcileForUri("https://obfy.localassets.invalid/other?x=1", AllowedSet);
        guard.ReconcileForUri("http://localhost:5173/", AllowedSet);

        attachCount.ShouldBe(1);
        detachCount.ShouldBe(0);
        guard.IsAttached.ShouldBeTrue();
    }

    [Theory]
    [InlineData("about:blank")]
    [InlineData("about:srcdoc")]
    [InlineData("edge-error://navigation/")]
    [InlineData("chrome-error://chromewebdata/")]
    [InlineData("file:///C:/secret.html")]
    [InlineData("https://evil.example/")]
    [InlineData("")]
    [InlineData(null)]
    public void HostObjectOriginGuard_DisallowedInitialUri_DoesNotAttachOrDetach(string? uri)
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.ReconcileForUri(uri, AllowedSet);

        attachCount.ShouldBe(0);
        detachCount.ShouldBe(0);
        guard.IsAttached.ShouldBeFalse();
    }

    [Theory]
    [InlineData("about:blank")]
    [InlineData("edge-error://navigation/")]
    [InlineData("chrome-error://chromewebdata/")]
    [InlineData("file:///C:/secret.html")]
    [InlineData("https://evil.example/")]
    [InlineData("")]
    [InlineData(null)]
    public void HostObjectOriginGuard_TransitionFromAllowedToDisallowed_DetachesOnce(string? disallowedUri)
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);
        guard.ReconcileForUri(disallowedUri, AllowedSet);

        attachCount.ShouldBe(1);
        detachCount.ShouldBe(1);
        guard.IsAttached.ShouldBeFalse();
    }

    [Fact]
    public void HostObjectOriginGuard_RepeatDisallowed_DoesNotDoubleDetach()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.ReconcileForUri("http://localhost:5173/", AllowedSet);
        guard.ReconcileForUri("about:blank", AllowedSet);
        guard.ReconcileForUri("edge-error://navigation/", AllowedSet);
        guard.ReconcileForUri("https://evil.example/", AllowedSet);
        guard.ReconcileForUri(null, AllowedSet);

        attachCount.ShouldBe(1);
        detachCount.ShouldBe(1);
        guard.IsAttached.ShouldBeFalse();
    }

    [Fact]
    public void HostObjectOriginGuard_TransitionBackToAllowed_Reattaches()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);
        guard.ReconcileForUri("about:blank", AllowedSet);
        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);
        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);

        attachCount.ShouldBe(2);
        detachCount.ShouldBe(1);
        guard.IsAttached.ShouldBeTrue();
    }

    [Fact]
    public void HostObjectOriginGuard_EmptyAllowedOrigins_RefusesToAttach()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);
        var emptyAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", emptyAllowed);
        guard.ReconcileForUri("https://anything.example/", emptyAllowed);
        guard.ReconcileForUri("about:blank", emptyAllowed);
        guard.ReconcileForUri(null, emptyAllowed);

        attachCount.ShouldBe(0);
        detachCount.ShouldBe(0);
        guard.IsAttached.ShouldBeFalse();
    }

    [Fact]
    public void HostObjectOriginGuard_AttachedThenEmptyAllowedOrigins_Detaches()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);
        var emptyAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);
        guard.IsAttached.ShouldBeTrue();

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", emptyAllowed);

        attachCount.ShouldBe(1);
        detachCount.ShouldBe(1);
        guard.IsAttached.ShouldBeFalse();
    }

    [Fact]
    public void HostObjectOriginGuard_ErrorPageWithAllowedUri_WhenDetached_RefusesToAttach()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: true);

        attachCount.ShouldBe(0);
        detachCount.ShouldBe(0);
        guard.IsAttached.ShouldBeFalse();
    }

    [Fact]
    public void HostObjectOriginGuard_ErrorPageWithAllowedUri_DetachesAndReattachesWhenRecovered()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);
        guard.IsAttached.ShouldBeTrue();

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: true);
        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: true);

        attachCount.ShouldBe(1);
        detachCount.ShouldBe(1);
        guard.IsAttached.ShouldBeFalse();

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: false);

        attachCount.ShouldBe(2);
        detachCount.ShouldBe(1);
        guard.IsAttached.ShouldBeTrue();
    }

    [Fact]
    public void NormalizeAllowedOrigins_NormalizesValidOriginsAndDropsInvalid()
    {
        var normalized = WebViewHandler.NormalizeAllowedOrigins([
            "https://OBFY.LOCALASSETS.INVALID/index.html?x=1",
            "https://obfy.localassets.invalid:443/other",
            "HTTP://LOCALHOST:5173/sub",
            "about:blank",
            "file:///C:/x.html",
            "not-a-uri",
            "",
        ]);

        normalized.Count.ShouldBe(2);
        normalized.ShouldContain("https://obfy.localassets.invalid:443");
        normalized.ShouldContain("http://localhost:5173");
    }

    [Fact]
    public void OriginChecks_AcceptBothNormalizedAndRawUrlSets()
    {
        string[] rawUrls = ["https://obfy.localassets.invalid/index.html?x=1", "http://localhost:5173/app"];
        var rawSet = new HashSet<string>(rawUrls, StringComparer.OrdinalIgnoreCase);
        var normalizedSet = WebViewHandler.NormalizeAllowedOrigins(rawUrls);

        foreach (var set in new[] { rawSet, normalizedSet })
        {
            WebViewHandler.ShouldAllowSubframeNavigation("https://obfy.localassets.invalid/frame.html", set).ShouldBeTrue();
            WebViewHandler.ShouldAllowSubframeNavigation("http://localhost:5173/other", set).ShouldBeTrue();
            WebViewHandler.ShouldAllowSubframeNavigation("https://evil.example/", set).ShouldBeFalse();
            WebViewHandler.ShouldAllowSubframeNavigation("http://obfy.localassets.invalid/", set).ShouldBeFalse();

            var attachCount = 0;
            var guard = new HostObjectOriginGuard(() => attachCount++, () => { });
            guard.ReconcileForUri("https://obfy.localassets.invalid/other.html", set);
            attachCount.ShouldBe(1);
            guard.IsAttached.ShouldBeTrue();
        }

        WebViewHandler.IsAllowedOrigin("https://obfy.localassets.invalid/other.html", rawUrls).ShouldBeTrue();
        WebViewHandler.IsAllowedOrigin("https://evil.example/", rawUrls).ShouldBeFalse();
    }

    [Theory]
    [InlineData("https://obfy.localassets.invalid/frame.html")]
    [InlineData("https://obfy.localassets.invalid/")]
    [InlineData("http://localhost:5173/sub?x=1")]
    public void ShouldAllowSubframeNavigation_AllowedOrigin_True(string uri)
    {
        WebViewHandler.ShouldAllowSubframeNavigation(uri, AllowedSet).ShouldBeTrue();
    }

    [Theory]
    [InlineData("about:blank")]
    [InlineData("about:srcdoc")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/x.html")]
    [InlineData("file://server/share/x.html")]
    [InlineData("edge-error://navigation/")]
    [InlineData("chrome-error://chromewebdata/")]
    [InlineData("blob:https://obfy.localassets.invalid/123")]
    [InlineData("https://evil.example/")]
    [InlineData("http://obfy.localassets.invalid/")]
    [InlineData("https://obfy.localassets.invalid:8443/")]
    [InlineData("http://localhost:5174/")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not-a-uri")]
    public void ShouldAllowSubframeNavigation_DisallowedOrNonOriginUri_False(string? uri)
    {
        WebViewHandler.ShouldAllowSubframeNavigation(uri, AllowedSet).ShouldBeFalse();
    }

    [Fact]
    public void ShouldAllowSubframeNavigation_EmptyAllowedOrigins_False()
    {
        var emptyAllowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        WebViewHandler.ShouldAllowSubframeNavigation("https://obfy.localassets.invalid/frame.html", emptyAllowed).ShouldBeFalse();
    }

    [Fact]
    public void HostObjectOriginGuard_IsAllowed_TracksAllowedNonErrorDocumentState()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: true);
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();
        attachCount.ShouldBe(0);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: false);
        guard.IsAllowed.ShouldBeTrue();
        guard.IsAttached.ShouldBeTrue();
        attachCount.ShouldBe(1);

        guard.ReconcileForUri("about:blank", AllowedSet);
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();
        detachCount.ShouldBe(1);
    }

    [Fact]
    public void HandleNavigationCompleted_RevokesOnFailureAndDisallowed_KeepsAttachedOnCanceled()
    {
        var guard = new HostObjectOriginGuard(() => { }, () => { });

        // NavigationCompleted on about:blank never attaches or marks allowed.
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: true,
            CoreWebView2WebErrorStatus.Unknown,
            httpStatusCode: 200,
            "about:blank",
            guard,
            AllowedSet).ShouldBeFalse();
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();

        // Successful navigation to an allowed origin attaches and allows posting.
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: true,
            CoreWebView2WebErrorStatus.Unknown,
            httpStatusCode: 200,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeFalse();
        guard.IsAllowed.ShouldBeTrue();
        guard.IsAttached.ShouldBeTrue();

        // OperationCanceled on an already-loaded allowed page (e.g. file drop) preserves access.
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: false,
            CoreWebView2WebErrorStatus.OperationCanceled,
            httpStatusCode: 0,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeFalse();
        guard.IsAllowed.ShouldBeTrue();
        guard.IsAttached.ShouldBeTrue();

        // HTTP error revokes access even when the URI string still matches the allowed origin.
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: true,
            CoreWebView2WebErrorStatus.Unknown,
            httpStatusCode: 404,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeTrue();
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();

        // Re-attach then fail navigation -> revoked.
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: true,
            CoreWebView2WebErrorStatus.Unknown,
            httpStatusCode: 200,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet);
        guard.IsAllowed.ShouldBeTrue();

        WebViewHandler.HandleNavigationCompleted(
            isSuccess: false,
            CoreWebView2WebErrorStatus.ConnectionAborted,
            httpStatusCode: 0,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeTrue();
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();
    }

    [Fact]
    public void HandleNavigationCompleted_OperationCanceledWhileRevokedOnErrorPage_KeepsRevokedAndDisallowed()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        // Transition onto an allowed origin, then revoke via an error page / HTTP failure.
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: true,
            CoreWebView2WebErrorStatus.Unknown,
            httpStatusCode: 200,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeFalse();
        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: true);
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();
        attachCount.ShouldBe(1);
        detachCount.ShouldBe(1);

        // A cancelled navigation while still showing the allowed-origin error page must NOT re-attach or flip IsAllowed.
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: false,
            CoreWebView2WebErrorStatus.OperationCanceled,
            httpStatusCode: 0,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeFalse();
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();
        attachCount.ShouldBe(1);
        detachCount.ShouldBe(1);

        // Also verify OperationCanceled after a 404 load failure keeps the guard revoked.
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: true,
            CoreWebView2WebErrorStatus.Unknown,
            httpStatusCode: 200,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeFalse();
        WebViewHandler.HandleNavigationCompleted(
            isSuccess: true,
            CoreWebView2WebErrorStatus.Unknown,
            httpStatusCode: 404,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeTrue();
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();

        WebViewHandler.HandleNavigationCompleted(
            isSuccess: false,
            CoreWebView2WebErrorStatus.OperationCanceled,
            httpStatusCode: 0,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet).ShouldBeFalse();
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();
        attachCount.ShouldBe(2);
        detachCount.ShouldBe(2);
    }

    [Fact]
    public void HandleSourceChanged_SameDocumentWhileRevoked_DoesNotReattach()
    {
        var attachCount = 0;
        var detachCount = 0;
        var guard = new HostObjectOriginGuard(() => attachCount++, () => detachCount++);

        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet);
        guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: true);
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();

        // Same-document SourceChanged while revoked on an error page must not re-attach.
        WebViewHandler.HandleSourceChanged(
            isNewDocument: false,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet);
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();
        attachCount.ShouldBe(1);
        detachCount.ShouldBe(1);

        // A real new-document navigation to an allowed origin does re-attach.
        WebViewHandler.HandleSourceChanged(
            isNewDocument: true,
            "https://obfy.localassets.invalid/index.html",
            guard,
            AllowedSet);
        guard.IsAllowed.ShouldBeTrue();
        guard.IsAttached.ShouldBeTrue();
        attachCount.ShouldBe(2);

        // Same-document SourceChanged to a non-allowed URI while allowed still revokes.
        WebViewHandler.HandleSourceChanged(
            isNewDocument: false,
            "about:blank",
            guard,
            AllowedSet);
        guard.IsAllowed.ShouldBeFalse();
        guard.IsAttached.ShouldBeFalse();
        detachCount.ShouldBe(2);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class TestWebViewControl(ILogger logger) : WebViewControl(logger)
    {
        public bool HasFakeCore { get; set; }
        public string? FakeSource { get; set; }
        public List<string> Posted { get; } = [];

        protected override bool PostToPage(string message) =>
            TryPostToCore(FakeSource, HasFakeCore ? Posted.Add : null, message);
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void WebViewControl_Deliver_DifferentiatesCoreNotInitializedFromOriginRejected()
    {
        RunOnSta(() =>
        {
            var logger = new CapturingLogger();
            using var control = new TestWebViewControl(logger);

            control.HasFakeCore = false;
            control.Deliver("{\"event\":\"a\"}");
            logger.Entries.Count.ShouldBe(1);
            logger.Entries[0].Level.ShouldBe(LogLevel.Debug);
            logger.Entries[0].Message.ShouldContain("CoreWebView2 not initialized");

            control.HasFakeCore = true;
            control.FakeSource = "https://evil.example/";
            control.OriginGate = source => WebViewHandler.IsAllowedOriginCore(source, AllowedSet);
            control.Deliver("{\"event\":\"b\"}");
            logger.Entries.Count.ShouldBe(2);
            logger.Entries[1].Level.ShouldBe(LogLevel.Debug);
            logger.Entries[1].Message.ShouldContain("OriginGate");
            logger.Entries[1].Message.ShouldNotContain("CoreWebView2 not initialized");
            control.Posted.ShouldBeEmpty();

            control.FakeSource = "https://obfy.localassets.invalid/index.html";
            control.Deliver("{\"event\":\"c\"}");
            logger.Entries.Count.ShouldBe(2);
            control.Posted.ShouldBe(["{\"event\":\"c\"}"]);
        });
    }

    [Fact]
    public void WebViewControl_CanPostToSource_FailsClosedUntilOnAllowedNonErrorOrigin()
    {
        RunOnSta(() =>
        {
            using var control = new WebViewControl();
            control.CanPostToSource("https://obfy.localassets.invalid/index.html").ShouldBeFalse();

            var guard = new HostObjectOriginGuard();
            control.OriginGate = source => guard.IsAllowed && WebViewHandler.IsAllowedOriginCore(source, AllowedSet);

            control.CanPostToSource("about:blank").ShouldBeFalse();
            control.CanPostToSource("https://obfy.localassets.invalid/index.html").ShouldBeFalse();

            guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: false);
            control.CanPostToSource("https://obfy.localassets.invalid/index.html").ShouldBeTrue();
            control.CanPostToSource("https://evil.example/").ShouldBeFalse();
            control.CanPostToSource("about:blank").ShouldBeFalse();

            guard.ReconcileForUri("https://obfy.localassets.invalid/index.html", AllowedSet, isErrorPage: true);
            control.CanPostToSource("https://obfy.localassets.invalid/index.html").ShouldBeFalse();
        });
    }

    [Fact]
    public void DecideRecoveryAction_NavigatesToInitialWhenNotOnAllowedOrigin_ReloadsWhenAllowed()
    {
        const string initial = "https://obfy.localassets.invalid/index.html";

        WebViewHandler.DecideRecoveryAction(
            CoreWebView2ProcessFailedKind.RenderProcessExited, 0, "about:blank", initial, AllowedSet)
            .ShouldBe(WebViewHandler.ProcessFailureRecoveryAction.NavigateToInitial);

        WebViewHandler.DecideRecoveryAction(
            CoreWebView2ProcessFailedKind.RenderProcessExited, 0, "chrome-error://chromewebdata/", initial, AllowedSet)
            .ShouldBe(WebViewHandler.ProcessFailureRecoveryAction.NavigateToInitial);

        WebViewHandler.DecideRecoveryAction(
            CoreWebView2ProcessFailedKind.RenderProcessExited, 0, null, initial, AllowedSet)
            .ShouldBe(WebViewHandler.ProcessFailureRecoveryAction.NavigateToInitial);

        WebViewHandler.DecideRecoveryAction(
            CoreWebView2ProcessFailedKind.RenderProcessExited, 0, initial, initial, AllowedSet)
            .ShouldBe(WebViewHandler.ProcessFailureRecoveryAction.Reload);

        WebViewHandler.DecideRecoveryAction(
            CoreWebView2ProcessFailedKind.RenderProcessExited, WebViewHandler.MaxReloads, "about:blank", initial, AllowedSet)
            .ShouldBe(WebViewHandler.ProcessFailureRecoveryAction.GiveUp);

        WebViewHandler.DecideRecoveryAction(
            CoreWebView2ProcessFailedKind.RenderProcessExited, 0, "about:blank", "https://evil.example/", AllowedSet)
            .ShouldBe(WebViewHandler.ProcessFailureRecoveryAction.GiveUp);
    }

    [Theory]
    [InlineData(typeof(NotImplementedException))]
    [InlineData(typeof(InvalidCastException))]
    [InlineData(typeof(System.Runtime.InteropServices.COMException))]
    public void AddRequestFilterWithFallback_FallsBackToTwoArgOverloadOnUnsupportedRuntime(Type exceptionType)
    {
        var legacyCalled = 0;

        WebViewHandler.AddRequestFilterWithFallback(
            addWithSourceKinds: () => throw (Exception)Activator.CreateInstance(exceptionType, "old runtime")!,
            addLegacy: () => legacyCalled++);

        legacyCalled.ShouldBe(1);
    }

    [Fact]
    public void AddRequestFilterWithFallback_SkipsLegacyOverloadWhenModernFilterSucceeds()
    {
        var modernCalled = 0;
        var legacyCalled = 0;

        WebViewHandler.AddRequestFilterWithFallback(
            addWithSourceKinds: () => modernCalled++,
            addLegacy: () => legacyCalled++);

        modernCalled.ShouldBe(1);
        legacyCalled.ShouldBe(0);
    }
}
