namespace Obfy.Licensing;

/// <summary>
/// Reason an offline <c>.obfylic</c> license failed validation.
/// </summary>
public enum ObfyLicenseFailureReason
{
    /// <summary>License is valid.</summary>
    None = 0,

    /// <summary>License file or string was missing or empty.</summary>
    Missing = 1,

    /// <summary>License syntax, Base64url encoding, or JSON payload is malformed.</summary>
    Malformed = 2,

    /// <summary>RSA-SHA256 signature verification failed (tampered payload or wrong public key).</summary>
    InvalidSignature = 3,

    /// <summary>The license <c>product</c> claim does not match the expected product.</summary>
    ProductMismatch = 4,

    /// <summary>The license <c>issuedUtc</c> timestamp is in the future beyond clock-skew tolerance.</summary>
    NotYetValid = 5,

    /// <summary>The license <c>expiresUtc</c> timestamp has elapsed.</summary>
    Expired = 6,

    /// <summary>The running application's major version exceeds <c>maxMajorVersion</c>.</summary>
    VersionNotCovered = 7,

    /// <summary>The license <c>hwid</c> claim does not match the current machine fingerprint.</summary>
    HardwareMismatch = 8,

    /// <summary>The required feature claim is not granted by this license.</summary>
    MissingFeature = 9
}

/// <summary>
/// Claims encoded inside a signed offline <c>.obfylic</c> license file.
/// </summary>
public sealed class ObfyLicensePayload
{
    /// <summary>Schema version (currently <c>1</c>).</summary>
    public int Version { get; set; } = 1;

    /// <summary>Unique license identifier (e.g., <c>lic_...</c>).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Product identifier bound to this license.</summary>
    public string Product { get; set; } = string.Empty;

    /// <summary>Optional licensee name or organization.</summary>
    public string? Customer { get; set; }

    /// <summary>Optional licensee email address.</summary>
    public string? Email { get; set; }

    /// <summary>Optional ISO-8601 UTC issuance timestamp.</summary>
    public DateTimeOffset? IssuedUtc { get; set; }

    /// <summary>Optional ISO-8601 UTC expiration timestamp (<see langword="null"/> for perpetual licenses).</summary>
    public DateTimeOffset? ExpiresUtc { get; set; }

    /// <summary>Optional maximum major version covered by this license (<see langword="null"/> for unlimited).</summary>
    public int? MaxMajorVersion { get; set; }

    /// <summary>Optional list of enabled feature identifiers (case-insensitive matching).</summary>
    public List<string> Features { get; set; } = new();

    /// <summary>Optional hardware fingerprint (<c>hwid:...</c>) locking the license to one machine.</summary>
    public string? HardwareId { get; set; }

    /// <summary>Optional custom key/value metadata.</summary>
    public Dictionary<string, string> Metadata { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Options controlling offline license validation.
/// </summary>
public sealed class ObfyLicenseValidationOptions
{
    /// <summary>Expected <c>product</c> claim (case-insensitive). Leave <see langword="null"/> to skip product matching.</summary>
    public string? ExpectedProduct { get; set; }

    /// <summary>Current application major version to validate against <see cref="ObfyLicensePayload.MaxMajorVersion"/>.</summary>
    public int? CurrentMajorVersion { get; set; }

    /// <summary>
    /// When <see langword="true"/>, the license MUST carry a <see cref="ObfyLicensePayload.HardwareId"/> matching
    /// the current machine. Even when <see langword="false"/>, any non-empty <c>hwid</c> claim in the license is still enforced.
    /// </summary>
    public bool RequireHardwareMatch { get; set; }

    /// <summary>Optional salt mixed into <see cref="ObfyHardwareId.Compute"/>.</summary>
    public string? HardwareSalt { get; set; }

    /// <summary>Optional pre-computed machine HWID override (primarily for deterministic testing).</summary>
    public string? CurrentHardwareIdOverride { get; set; }

    /// <summary>Optional feature claim that must be present in <see cref="ObfyLicensePayload.Features"/>.</summary>
    public string? RequiredFeature { get; set; }

    /// <summary>Optional UTC clock override for deterministic unit testing.</summary>
    public DateTimeOffset? UtcNowOverride { get; set; }

    /// <summary>Allowed clock skew for <c>issuedUtc</c> / <c>expiresUtc</c> checks (default 5 minutes).</summary>
    public TimeSpan ClockSkewTolerance { get; set; } = TimeSpan.FromMinutes(5);
}

/// <summary>
/// Outcome returned by <see cref="ObfyLicenseValidator"/>.
/// </summary>
public sealed class ObfyLicenseValidationResult
{
    private ObfyLicenseValidationResult(
        bool isValid,
        ObfyLicenseFailureReason failureReason,
        string message,
        ObfyLicensePayload? payload,
        int? daysRemaining)
    {
        IsValid = isValid;
        FailureReason = failureReason;
        Message = message;
        Payload = payload;
        DaysRemaining = daysRemaining;
    }

    /// <summary><see langword="true"/> when the license signature and all configured claims passed.</summary>
    public bool IsValid { get; }

    /// <summary>Specific failure reason, or <see cref="ObfyLicenseFailureReason.None"/> when valid.</summary>
    public ObfyLicenseFailureReason FailureReason { get; }

    /// <summary>Human-readable diagnostic summary.</summary>
    public string Message { get; }

    /// <summary>Decoded payload (populated when the signature was valid; <see langword="null"/> on missing/malformed/bad-signature).</summary>
    public ObfyLicensePayload? Payload { get; }

    /// <summary>Whole days remaining until <see cref="ObfyLicensePayload.ExpiresUtc"/>, or <see langword="null"/> for perpetual licenses.</summary>
    public int? DaysRemaining { get; }

    /// <summary>Checks whether this valid license grants <paramref name="feature"/> (case-insensitive).</summary>
    public bool HasFeature(string feature)
    {
        if (!IsValid || Payload is null || string.IsNullOrWhiteSpace(feature))
            return false;

        foreach (var f in Payload.Features)
        {
            if (string.Equals(f, feature.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    internal static ObfyLicenseValidationResult Success(ObfyLicensePayload payload, int? daysRemaining) =>
        new(true, ObfyLicenseFailureReason.None, "License is valid.", payload, daysRemaining);

    internal static ObfyLicenseValidationResult Fail(
        ObfyLicenseFailureReason reason,
        string message,
        ObfyLicensePayload? payload = null) =>
        new(false, reason, message, payload, null);
}

/// <summary>
/// Exception raised when an enforced Obfy license gate rejects execution.
/// </summary>
public sealed class ObfyLicenseException : UnauthorizedAccessException
{
    /// <summary>Creates a new license exception for <paramref name="reason"/>.</summary>
    public ObfyLicenseException(ObfyLicenseFailureReason reason, string message)
        : base(message)
    {
        Reason = reason;
    }

    /// <summary>The underlying license validation failure reason.</summary>
    public ObfyLicenseFailureReason Reason { get; }
}
