using System.Security.Cryptography;
using System.Text;

namespace Obfy.Licensing;

/// <summary>
/// Offline RSA-SHA256 validator for <c>OBFYLIC1.&lt;payload&gt;.&lt;signature&gt;</c> license tokens and files.
/// </summary>
public static class ObfyLicenseValidator
{
    /// <summary>Token format prefix for version-1 Obfy offline licenses.</summary>
    public const string TokenPrefix = "OBFYLIC1";

    /// <summary>Loads and validates a license file from disk.</summary>
    public static ObfyLicenseValidationResult ValidateFile(
        string licenseFilePath,
        string publicKeyPem,
        ObfyLicenseValidationOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(licenseFilePath) || !File.Exists(licenseFilePath))
            return ObfyLicenseValidationResult.Fail(ObfyLicenseFailureReason.Missing, "License file was not found.");

        string content;
        try
        {
            content = File.ReadAllText(licenseFilePath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            return ObfyLicenseValidationResult.Fail(ObfyLicenseFailureReason.Missing, $"Could not read license file: {ex.Message}");
        }

        return Validate(content, publicKeyPem, options);
    }

    /// <summary>Validates a signed license string against <paramref name="publicKeyPem"/>.</summary>
    public static ObfyLicenseValidationResult Validate(
        string? licenseText,
        string publicKeyPem,
        ObfyLicenseValidationOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(publicKeyPem))
            throw new ArgumentException("Public key PEM must not be empty.", nameof(publicKeyPem));

        var rsaParams = ObfyPemCodec.ImportRsaPublicKeyPem(publicKeyPem);
        return Validate(licenseText, rsaParams, options);
    }

    /// <summary>Validates a signed license string against raw RSA public parameters.</summary>
    public static ObfyLicenseValidationResult Validate(
        string? licenseText,
        RSAParameters rsaPublicParameters,
        ObfyLicenseValidationOptions? options = null)
    {
        if (string.IsNullOrWhiteSpace(licenseText))
            return ObfyLicenseValidationResult.Fail(ObfyLicenseFailureReason.Missing, "License content is empty.");

        var trimmed = licenseText!.Trim();
        var parts = trimmed.Split('.');
        if (parts.Length != 3 || !string.Equals(parts[0], TokenPrefix, StringComparison.Ordinal))
            return ObfyLicenseValidationResult.Fail(ObfyLicenseFailureReason.Malformed, "License header must start with OBFYLIC1.");

        byte[] payloadBytes;
        byte[] signatureBytes;
        try
        {
            payloadBytes = ObfyPemCodec.FromBase64Url(parts[1]);
            signatureBytes = ObfyPemCodec.FromBase64Url(parts[2]);
        }
        catch
        {
            return ObfyLicenseValidationResult.Fail(ObfyLicenseFailureReason.Malformed, "License payload or signature is not valid Base64url.");
        }

        // Verify signature over exact ASCII bytes of "OBFYLIC1.<base64url-payload>"
        var signedInput = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        bool signatureValid;
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportParameters(rsaPublicParameters);
            signatureValid = rsa.VerifyData(signedInput, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch
        {
            signatureValid = false;
        }

        if (!signatureValid)
            return ObfyLicenseValidationResult.Fail(ObfyLicenseFailureReason.InvalidSignature, "License cryptographic signature is invalid.");

        ObfyLicensePayload payload;
        try
        {
            var json = Encoding.UTF8.GetString(payloadBytes);
            payload = ObfyLicenseJson.Deserialize(json);
        }
        catch (Exception ex)
        {
            return ObfyLicenseValidationResult.Fail(ObfyLicenseFailureReason.Malformed, $"License JSON payload is invalid: {ex.Message}");
        }

        var opts = options ?? new ObfyLicenseValidationOptions();
        var now = (opts.UtcNowOverride ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var skew = opts.ClockSkewTolerance < TimeSpan.Zero ? TimeSpan.Zero : opts.ClockSkewTolerance;

        if (!string.IsNullOrWhiteSpace(opts.ExpectedProduct) &&
            !string.Equals(payload.Product, opts.ExpectedProduct!.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return ObfyLicenseValidationResult.Fail(
                ObfyLicenseFailureReason.ProductMismatch,
                $"License product '{payload.Product}' does not match expected product '{opts.ExpectedProduct}'.",
                payload);
        }

        if (payload.IssuedUtc.HasValue && now + skew < payload.IssuedUtc.Value.ToUniversalTime())
        {
            return ObfyLicenseValidationResult.Fail(
                ObfyLicenseFailureReason.NotYetValid,
                $"License is not valid until {payload.IssuedUtc.Value:O}.",
                payload);
        }

        int? daysRemaining = null;
        if (payload.ExpiresUtc.HasValue)
        {
            var expires = payload.ExpiresUtc.Value.ToUniversalTime();
            if (now - skew > expires)
            {
                return ObfyLicenseValidationResult.Fail(
                    ObfyLicenseFailureReason.Expired,
                    $"License expired on {expires:yyyy-MM-dd}.",
                    payload);
            }

            daysRemaining = Math.Max(0, (int)Math.Ceiling((expires - now).TotalDays));
        }

        if (opts.CurrentMajorVersion.HasValue && payload.MaxMajorVersion.HasValue &&
            opts.CurrentMajorVersion.Value > payload.MaxMajorVersion.Value)
        {
            return ObfyLicenseValidationResult.Fail(
                ObfyLicenseFailureReason.VersionNotCovered,
                $"License covers up to v{payload.MaxMajorVersion.Value}.x, not v{opts.CurrentMajorVersion.Value}.x.",
                payload);
        }

        var hasHwidClaim = !string.IsNullOrWhiteSpace(payload.HardwareId);
        if (opts.RequireHardwareMatch || hasHwidClaim)
        {
            if (!hasHwidClaim)
            {
                return ObfyLicenseValidationResult.Fail(
                    ObfyLicenseFailureReason.HardwareMismatch,
                    "License does not contain a required hardware ID.",
                    payload);
            }

            var currentHwid = !string.IsNullOrWhiteSpace(opts.CurrentHardwareIdOverride)
                ? opts.CurrentHardwareIdOverride!.Trim()
                : ObfyHardwareId.Compute(opts.HardwareSalt ?? opts.ExpectedProduct ?? payload.Product);

            if (!string.Equals(payload.HardwareId!.Trim(), currentHwid, StringComparison.OrdinalIgnoreCase))
            {
                return ObfyLicenseValidationResult.Fail(
                    ObfyLicenseFailureReason.HardwareMismatch,
                    "License is bound to a different machine hardware ID.",
                    payload);
            }
        }

        if (!string.IsNullOrWhiteSpace(opts.RequiredFeature))
        {
            var needed = opts.RequiredFeature!.Trim();
            var matched = false;
            foreach (var f in payload.Features)
            {
                if (string.Equals(f, needed, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                return ObfyLicenseValidationResult.Fail(
                    ObfyLicenseFailureReason.MissingFeature,
                    $"License does not grant required feature '{needed}'.",
                    payload);
            }
        }

        return ObfyLicenseValidationResult.Success(payload, daysRemaining);
    }
}
