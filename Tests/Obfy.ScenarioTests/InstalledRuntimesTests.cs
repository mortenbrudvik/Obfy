using Shouldly;

namespace Obfy.ScenarioTests;

public class InstalledRuntimesTests
{
    [Fact]
    public void Has_Net11_DetectsGaAndPrereleaseRuntimes_AndReturnsFalseWhenOnlyNet10IsInstalled()
    {
        const string net11GaList =
            "Microsoft.NETCore.App 10.0.5 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\n" +
            "Microsoft.NETCore.App 11.0.0 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\n";

        const string net11RcList =
            "Microsoft.NETCore.App 10.0.5 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\n" +
            "Microsoft.NETCore.App 11.0.0-rc.2.26501.1 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\n";

        const string net10OnlyList =
            "Microsoft.NETCore.App 8.0.15 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\n" +
            "Microsoft.NETCore.App 9.0.4 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\n" +
            "Microsoft.NETCore.App 10.0.5 [C:\\Program Files\\dotnet\\shared\\Microsoft.NETCore.App]\n";

        InstalledRuntimes.Has("net11.0", () => net11GaList).ShouldBeTrue();
        InstalledRuntimes.Has("net11.0", () => net11RcList).ShouldBeTrue();
        InstalledRuntimes.Has("net11.0", () => net10OnlyList).ShouldBeFalse();
    }
}
