using Obfy.App.Features.Licensing;
using Shouldly;

namespace Obfy.App.Tests.Features;

public sealed class LicensingRequestsTests
{
    [Fact]
    public async Task KeygenSignVerifyAndHardwareId_WorkEndToEndOffline()
    {
        var keygenHandler = new GenerateLicenseKeyPairRequestHandler();
        var keys = await keygenHandler.Handle(new GenerateLicenseKeyPairRequest(2048), CancellationToken.None);
        keys.PrivateKeyPem.ShouldContain("BEGIN PRIVATE KEY");
        keys.PublicKeyPem.ShouldContain("BEGIN PUBLIC KEY");
        keys.KeySizeBits.ShouldBe(2048);

        var hwidHandler = new GetHardwareIdRequestHandler();
        var hwid = await hwidHandler.Handle(new GetHardwareIdRequest("StudioApp"), CancellationToken.None);
        hwid.HardwareId.ShouldStartWith("hwid:");

        var signHandler = new SignLicenseRequestHandler();
        var signed = await signHandler.Handle(new SignLicenseRequest(
            PrivateKeyPem: keys.PrivateKeyPem,
            Product: "StudioApp",
            Customer: "Acme Corp",
            Email: "ops@acme.example",
            ExpiresUtc: DateTimeOffset.UtcNow.AddDays(30).ToString("yyyy-MM-dd"),
            MaxMajorVersion: 3,
            Features: ["pro", "export"],
            HardwareId: hwid.HardwareId), CancellationToken.None);
        signed.Token.ShouldStartWith("OBFYLIC1.");

        var verifyHandler = new VerifyLicenseRequestHandler();
        var ok = await verifyHandler.Handle(new VerifyLicenseRequest(
            Token: signed.Token,
            PublicKeyPem: keys.PublicKeyPem,
            ExpectedProduct: "StudioApp",
            RequiredFeature: "pro",
            CurrentMajorVersion: 2,
            EnforceHardwareId: true,
            HardwareSalt: "StudioApp"), CancellationToken.None);
        ok.IsValid.ShouldBeTrue(ok.FailureMessage);
        ok.Customer.ShouldBe("Acme Corp");
        ok.Features.ShouldContain("export");

        var missingFeature = await verifyHandler.Handle(new VerifyLicenseRequest(
            Token: signed.Token,
            PublicKeyPem: keys.PublicKeyPem,
            ExpectedProduct: "StudioApp",
            RequiredFeature: "enterprise"), CancellationToken.None);
        missingFeature.IsValid.ShouldBeFalse();
        missingFeature.FailureReason.ShouldBe("MissingFeature");
    }
}
