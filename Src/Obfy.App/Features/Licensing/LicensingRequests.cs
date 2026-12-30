using Mediator;
using Obfy.Licensing;

namespace Obfy.App.Features.Licensing;

/// <summary>Generates a fresh RSA key pair (<c>licensing.generateKeyPair</c>) locally with zero network calls.</summary>
public record GenerateLicenseKeyPairRequest(int KeySizeBits = 3072) : IRequest<GenerateLicenseKeyPairResponse>;

public sealed record GenerateLicenseKeyPairResponse(
    string PrivateKeyPem,
    string PublicKeyPem,
    int KeySizeBits);

public sealed class GenerateLicenseKeyPairRequestHandler
    : IRequestHandler<GenerateLicenseKeyPairRequest, GenerateLicenseKeyPairResponse>
{
    public async ValueTask<GenerateLicenseKeyPairResponse> Handle(
        GenerateLicenseKeyPairRequest request,
        CancellationToken cancellationToken)
    {
        var bits = request.KeySizeBits <= 0 ? 3072 : request.KeySizeBits;
        if (bits is not (2048 or 3072 or 4096))
            throw new ObfyApiException("invalid_key_size", "Key size must be 2048, 3072, or 4096 bits.");

        var (privPem, pubPem) = await Task.Run(
            () => ObfyLicenseSigner.GenerateKeyPair(bits),
            cancellationToken).ConfigureAwait(false);

        return new GenerateLicenseKeyPairResponse(privPem, pubPem, bits);
    }
}

/// <summary>Signs an offline <c>.obfylic</c> license token (<c>licensing.sign</c>).</summary>
public record SignLicenseRequest(
    string PrivateKeyPem,
    string Product,
    string Customer,
    string? Email = null,
    string? ExpiresUtc = null,
    int? MaxMajorVersion = null,
    string[]? Features = null,
    string? HardwareId = null) : IRequest<SignLicenseResponse>;

public sealed record SignLicenseResponse(string Token);

public sealed class SignLicenseRequestHandler : IRequestHandler<SignLicenseRequest, SignLicenseResponse>
{
    public async ValueTask<SignLicenseResponse> Handle(
        SignLicenseRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PrivateKeyPem))
            throw new ObfyApiException("invalid_private_key", "Provide or generate an RSA private key PEM first.");
        if (string.IsNullOrWhiteSpace(request.Product))
            throw new ObfyApiException("invalid_product", "Product name is required.");
        if (string.IsNullOrWhiteSpace(request.Customer))
            throw new ObfyApiException("invalid_customer", "Customer name is required.");

        DateTimeOffset? expiresUtc = null;
        if (!string.IsNullOrWhiteSpace(request.ExpiresUtc))
        {
            if (!DateTimeOffset.TryParse(
                    request.ExpiresUtc.Trim(),
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                    out var parsed))
            {
                throw new ObfyApiException("invalid_expiry", "Expiry must be a valid ISO-8601 date (e.g. 2027-12-31).");
            }

            expiresUtc = parsed;
        }

        var features = (request.Features ?? [])
            .Select(f => f?.Trim() ?? string.Empty)
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var payload = new ObfyLicensePayload
        {
            Product = request.Product.Trim(),
            Customer = request.Customer.Trim(),
            Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim(),
            IssuedUtc = DateTimeOffset.UtcNow,
            ExpiresUtc = expiresUtc,
            MaxMajorVersion = request.MaxMajorVersion is > 0 ? request.MaxMajorVersion : null,
            Features = features,
            HardwareId = string.IsNullOrWhiteSpace(request.HardwareId) ? null : request.HardwareId.Trim()
        };

        try
        {
            var token = await Task.Run(
                () => ObfyLicenseSigner.Sign(payload, request.PrivateKeyPem),
                cancellationToken).ConfigureAwait(false);
            return new SignLicenseResponse(token);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or System.Security.Cryptography.CryptographicException)
        {
            throw new ObfyApiException("sign_failed", $"Could not sign license: {ex.Message}");
        }
    }
}

/// <summary>Verifies an offline <c>.obfylic</c> license token against a public key PEM (<c>licensing.verify</c>).</summary>
public record VerifyLicenseRequest(
    string Token,
    string PublicKeyPem,
    string? ExpectedProduct = null,
    string? RequiredFeature = null,
    int CurrentMajorVersion = 0,
    bool EnforceHardwareId = false,
    string? HardwareSalt = null) : IRequest<VerifyLicenseResponse>;

public sealed record VerifyLicenseResponse(
    bool IsValid,
    string FailureReason,
    string? FailureMessage,
    string? Product,
    string? Customer,
    string? Email,
    string? IssuedUtc,
    string? ExpiresUtc,
    int? MaxMajorVersion,
    string[] Features,
    string? HardwareId);

public sealed class VerifyLicenseRequestHandler : IRequestHandler<VerifyLicenseRequest, VerifyLicenseResponse>
{
    public ValueTask<VerifyLicenseResponse> Handle(
        VerifyLicenseRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Token))
            throw new ObfyApiException("invalid_token", "Paste a license token to verify.");
        if (string.IsNullOrWhiteSpace(request.PublicKeyPem))
            throw new ObfyApiException("invalid_public_key", "Provide the SPKI public key PEM.");

        var opts = new ObfyLicenseValidationOptions
        {
            ExpectedProduct = string.IsNullOrWhiteSpace(request.ExpectedProduct) ? null : request.ExpectedProduct.Trim(),
            RequiredFeature = string.IsNullOrWhiteSpace(request.RequiredFeature) ? null : request.RequiredFeature.Trim(),
            CurrentMajorVersion = request.CurrentMajorVersion > 0 ? request.CurrentMajorVersion : null,
            RequireHardwareMatch = request.EnforceHardwareId,
            HardwareSalt = string.IsNullOrWhiteSpace(request.HardwareSalt) ? null : request.HardwareSalt.Trim()
        };

        var result = ObfyLicenseValidator.Validate(request.Token.Trim(), request.PublicKeyPem, opts);
        var p = result.Payload;
        return ValueTask.FromResult(new VerifyLicenseResponse(
            IsValid: result.IsValid,
            FailureReason: result.FailureReason.ToString(),
            FailureMessage: result.IsValid ? null : result.Message,
            Product: p?.Product,
            Customer: p?.Customer,
            Email: p?.Email,
            IssuedUtc: p?.IssuedUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ExpiresUtc: p?.ExpiresUtc?.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            MaxMajorVersion: p?.MaxMajorVersion,
            Features: p?.Features?.ToArray() ?? [],
            HardwareId: p?.HardwareId));
    }
}

/// <summary>Computes the salted SHA-256 hardware fingerprint for this machine (<c>licensing.hardwareId</c>).</summary>
public record GetHardwareIdRequest(string? Salt = null) : IRequest<GetHardwareIdResponse>;

public sealed record GetHardwareIdResponse(string HardwareId);

public sealed class GetHardwareIdRequestHandler : IRequestHandler<GetHardwareIdRequest, GetHardwareIdResponse>
{
    public ValueTask<GetHardwareIdResponse> Handle(
        GetHardwareIdRequest request,
        CancellationToken cancellationToken)
    {
        var salt = string.IsNullOrWhiteSpace(request.Salt) ? "Obfy" : request.Salt.Trim();
        return ValueTask.FromResult(new GetHardwareIdResponse(ObfyHardwareId.Compute(salt)));
    }
}
