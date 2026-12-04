using Obfy.App.Features.App;
using Shouldly;

namespace Obfy.App.Tests.Features;

public sealed class AboutHandlerTests
{
    private static async Task<AboutInfo> About() =>
        await new AboutRequestHandler().Handle(new AboutRequest(), default);

    [Fact]
    public async Task Handle_AnswersWithTheVersionRuntimeAndOs()
    {
        var info = await About();

        info.Version.ShouldNotBeNullOrWhiteSpace();
        info.Runtime.ShouldNotBeNullOrWhiteSpace();
        info.Os.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Handle_ReportsTheSharedProductVersion()
    {
        var info = await About();

        info.Version.ShouldBe(ProductVersion.Current);
    }

    [Fact]
    public void ProductVersion_Current_IsNonEmptyAndHasNoBuildMetadata()
    {
        ProductVersion.Current.ShouldNotBeNullOrWhiteSpace();
        ProductVersion.Current.ShouldNotContain("+");
    }

    [Fact]
    public void ProductVersion_Current_IsCached()
    {
        // The same instance is returned every time, so app.info and app.about never disagree.
        ReferenceEquals(ProductVersion.Current, ProductVersion.Current).ShouldBeTrue();
    }
}
