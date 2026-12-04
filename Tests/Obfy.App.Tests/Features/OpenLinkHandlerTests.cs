using Mediator;
using Obfy.App;
using Obfy.App.Features.App;
using Obfy.App.Tests.Common;
using Shouldly;

namespace Obfy.App.Tests.Features;

public sealed class OpenLinkHandlerTests
{
    private readonly FakeShell _shell = new();

    private async Task<Unit> Open(string linkId) =>
        await new OpenLinkRequestHandler(_shell).Handle(new OpenLinkRequest(linkId), default);

    [Theory]
    [InlineData("repository", "https://github.com/mortenbrudvik/Obfy")]
    [InlineData("issues", "https://github.com/mortenbrudvik/Obfy/issues")]
    [InlineData("homepage", "https://brudvik.com/")]
    public async Task Handle_KnownId_OpensTheExpectedHttpsAddress(string linkId, string expected)
    {
        await Open(linkId);

        var url = _shell.OpenedUrls.ShouldHaveSingleItem();
        url.IsAbsoluteUri.ShouldBeTrue();
        url.Scheme.ShouldBe(Uri.UriSchemeHttps);
        url.AbsoluteUri.ShouldBe(expected);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("REPOSITORY")]
    [InlineData("repository ")]
    [InlineData("https://evil.example/")]
    public async Task Handle_UnknownId_IsRefused_WithoutEchoingTheId_AndNothingIsOpened(string linkId)
    {
        var ex = await Should.ThrowAsync<ObfyApiException>(async () => await Open(linkId));

        ex.Code.ShouldBe("app.openLinkUnknown");
        ex.Message.ShouldNotBeNullOrWhiteSpace();
        if (!string.IsNullOrEmpty(linkId))
            ex.Message.ShouldNotContain(linkId);
        _shell.OpenedUrls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Handle_LaunchFailure_IsAUserFacingError_WithoutTheCause()
    {
        _shell.OpenUrlFailure = new IOException("secret internal detail: Win32 error 1155");

        var ex = await Should.ThrowAsync<ObfyApiException>(async () => await Open("repository"));

        ex.Code.ShouldBe("app.openLinkFailed");
        ex.Message.ShouldNotBeNullOrWhiteSpace();
        ex.Message.ShouldNotContain("secret");
        ex.Message.ShouldNotContain("Win32");
        ex.InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData("repository", "https://github.com/mortenbrudvik/Obfy")]
    [InlineData("issues", "https://github.com/mortenbrudvik/Obfy/issues")]
    [InlineData("homepage", "https://brudvik.com/")]
    public void Resolve_KnownId_ReturnsItsHttpsUri(string linkId, string expected)
    {
        var uri = AboutLinks.Resolve(linkId);

        uri.ShouldNotBeNull();
        uri!.Scheme.ShouldBe(Uri.UriSchemeHttps);
        uri.AbsoluteUri.ShouldBe(expected);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("")]
    [InlineData("REPOSITORY")]
    [InlineData(null)]
    public void Resolve_UnknownOrNullId_ReturnsNull(string? linkId) =>
        AboutLinks.Resolve(linkId).ShouldBeNull();

    [Fact]
    public void Links_AreTheSeededClosedSet_EachAnHttpsAddress()
    {
        AboutLinks.Links.Keys.ShouldBe(["repository", "issues", "homepage"], ignoreOrder: true);

        foreach (var (id, url) in AboutLinks.Links)
            new Uri(url).Scheme.ShouldBe(Uri.UriSchemeHttps, id);
    }
}
