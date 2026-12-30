using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Obfy.Licensing;

/// <summary>
/// Self-contained, zero-external-type license verification gate imported directly into protected assemblies
/// by <c>LicenseEnforcementObfuscator</c>. Only references core BCL types (<c>System.*</c>) so protected
/// applications require zero runtime dependency on <c>Obfy.Licensing.dll</c>.
/// </summary>
internal static class ObfyEmbeddedLicenseGate
{
    // Patched at obfuscation time by LicenseEnforcementObfuscator via static helper methods below.
    private static volatile bool s_baseValidated;
    private static string[]? s_cachedFeatures;

    /// <summary>Returns the XOR-masked RSA public key modulus (replaced at obfuscation time).</summary>
    private static byte[] GetMaskedModulus() => Array.Empty<byte>();

    /// <summary>Returns the XOR-masked RSA public key exponent (replaced at obfuscation time).</summary>
    private static byte[] GetMaskedExponent() => Array.Empty<byte>();

    /// <summary>Returns the XOR key mask (replaced at obfuscation time, or unmasked via AntiTamper).</summary>
    private static byte[] GetKeyMask() => Array.Empty<byte>();

    /// <summary>Returns the expected product identifier (replaced at obfuscation time).</summary>
    private static string GetProductName() => string.Empty;

    /// <summary>Returns the default license filename (replaced at obfuscation time).</summary>
    private static string GetLicenseFileName() => "license.obfylic";

    /// <summary>Returns hardware salt (replaced at obfuscation time).</summary>
    private static string GetHardwareSalt() => string.Empty;

    /// <summary>Returns whether a hardware ID lock is mandatory (replaced at obfuscation time).</summary>
    private static bool RequireHardwareId() => false;

    /// <summary>Returns current major version to check against maxMajorVersion, or 0 to skip.</summary>
    private static int GetCurrentMajorVersion() => 0;

    /// <summary>Returns allowed clock skew in minutes.</summary>
    private static int GetClockSkewMinutes() => 5;

    /// <summary>Returns whether default failure action should be suppressed after RASP callback.</summary>
    private static bool SuppressDefaultAction() => false;

    /// <summary>
    /// Hook patched by LicenseEnforcementObfuscator when a RASP callback is configured.
    /// Returns <see langword="true"/> if the user callback suppressed default termination/exception.
    /// </summary>
    private static bool InvokeRaspCallback(string reason) => false;

    /// <summary>
    /// Verifies the offline license and optional <paramref name="requiredFeature"/>.
    /// Called at entry point, optional module initializer, and <c>[ObfyRequireLicense]</c> methods.
    /// </summary>
    public static void Verify(string? requiredFeature)
    {
        if (!s_baseValidated)
        {
            var error = ValidateCore(out var features);
            if (error is not null)
            {
                HandleFailure(error);
                return;
            }

            s_cachedFeatures = features;
            s_baseValidated = true;
        }

        if (!string.IsNullOrEmpty(requiredFeature))
        {
            var features = s_cachedFeatures;
            var found = false;
            if (features is not null)
            {
                for (var i = 0; i < features.Length; i++)
                {
                    if (string.Equals(features[i], requiredFeature, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
            }

            if (!found)
                HandleFailure("license-missing-feature:" + requiredFeature);
        }
    }

    private static void HandleFailure(string reason)
    {
        var suppressed = InvokeRaspCallback(reason);
        if (suppressed || SuppressDefaultAction())
            return;

        throw new UnauthorizedAccessException("License verification failed: " + reason);
    }

    private static string? ValidateCore(out string[] features)
    {
        features = Array.Empty<string>();
        var token = LoadLicenseText();
        if (string.IsNullOrWhiteSpace(token))
            return "license-missing";

        var trimmed = token!.Trim();
        var parts = trimmed.Split('.');
        if (parts.Length != 3 || !string.Equals(parts[0], "OBFYLIC1", StringComparison.Ordinal))
            return "license-malformed";

        byte[] payloadBytes;
        byte[] sigBytes;
        try
        {
            payloadBytes = FromBase64Url(parts[1]);
            sigBytes = FromBase64Url(parts[2]);
        }
        catch
        {
            return "license-malformed";
        }

        var mask = GetKeyMask();
        var modulus = Unmask(GetMaskedModulus(), mask);
        var exponent = Unmask(GetMaskedExponent(), mask);
        if (modulus.Length == 0 || exponent.Length == 0)
            return "license-key-missing";

        var signedInput = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        bool verified;
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = exponent });
            verified = rsa.VerifyData(signedInput, sigBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch
        {
            verified = false;
        }

        if (!verified)
            return "license-invalid-signature";

        var json = Encoding.UTF8.GetString(payloadBytes);
        var expectedProduct = GetProductName();
        var actualProduct = ExtractJsonString(json, "product") ?? string.Empty;
        if (!string.IsNullOrEmpty(expectedProduct) &&
            !string.Equals(actualProduct, expectedProduct, StringComparison.OrdinalIgnoreCase))
        {
            return "license-product-mismatch";
        }

        var now = DateTimeOffset.UtcNow;
        var skew = TimeSpan.FromMinutes(Math.Max(0, GetClockSkewMinutes()));

        var issuedStr = ExtractJsonString(json, "issuedUtc");
        if (!string.IsNullOrEmpty(issuedStr) &&
            DateTimeOffset.TryParse(issuedStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var issued) &&
            now + skew < issued)
        {
            return "license-not-yet-valid";
        }

        var expiresStr = ExtractJsonString(json, "expiresUtc");
        if (!string.IsNullOrEmpty(expiresStr) &&
            DateTimeOffset.TryParse(expiresStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var expires) &&
            now - skew > expires)
        {
            return "license-expired";
        }

        var currentMajor = GetCurrentMajorVersion();
        var maxMajor = ExtractJsonInt(json, "maxMajorVersion");
        if (currentMajor > 0 && maxMajor > 0 && currentMajor > maxMajor)
            return "license-version-not-covered";

        var hwidClaim = ExtractJsonString(json, "hwid");
        var hasHwid = !string.IsNullOrEmpty(hwidClaim);
        if (RequireHardwareId() || hasHwid)
        {
            if (!hasHwid)
                return "license-hwid-missing";

            var salt = GetHardwareSalt();
            if (string.IsNullOrEmpty(salt))
                salt = !string.IsNullOrEmpty(expectedProduct) ? expectedProduct : actualProduct;
            var currentHwid = ComputeHwid(salt);
            if (!string.Equals(hwidClaim!.Trim(), currentHwid, StringComparison.OrdinalIgnoreCase))
                return "license-hwid-mismatch";
        }

        features = ExtractJsonStringArray(json, "features");
        return null;
    }

    private static string? LoadLicenseText()
    {
        var envData = Environment.GetEnvironmentVariable("OBFY_LICENSE_DATA");
        if (!string.IsNullOrWhiteSpace(envData))
            return envData;

        var envPath = Environment.GetEnvironmentVariable("OBFY_LICENSE_PATH");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
            return File.ReadAllText(envPath, Encoding.UTF8);

        var fileName = GetLicenseFileName();
        if (string.IsNullOrWhiteSpace(fileName))
            fileName = "license.obfylic";

        if (Path.IsPathRooted(fileName) && File.Exists(fileName))
            return File.ReadAllText(fileName, Encoding.UTF8);

        var baseDirCandidate = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(baseDirCandidate))
            return File.ReadAllText(baseDirCandidate, Encoding.UTF8);

        var cwdCandidate = Path.Combine(Environment.CurrentDirectory, fileName);
        if (File.Exists(cwdCandidate))
            return File.ReadAllText(cwdCandidate, Encoding.UTF8);

        return null;
    }

    private static byte[] Unmask(byte[] data, byte[] mask)
    {
        if (data.Length == 0 || mask.Length == 0)
            return data;
        var res = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
            res[i] = (byte)(data[i] ^ mask[i % mask.Length] ^ (byte)(i * 31 + 17));
        return res;
    }

    private static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }

    private static string ComputeHwid(string salt)
    {
        string raw;
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && File.Exists("/etc/machine-id"))
            {
                raw = "linux:" + File.ReadAllText("/etc/machine-id").Trim();
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var regType = Type.GetType("Microsoft.Win32.Registry, Microsoft.Win32.Registry")
                              ?? Type.GetType("Microsoft.Win32.Registry, mscorlib");
                var val = regType?.GetMethod("GetValue", new[] { typeof(string), typeof(string), typeof(object) })
                    ?.Invoke(null, new object?[] { @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Cryptography", "MachineGuid", null }) as string;
                raw = !string.IsNullOrWhiteSpace(val)
                    ? "win:" + val!.Trim()
                    : $"env:{Environment.MachineName}|{Environment.OSVersion.Platform}|{Environment.ProcessorCount}";
            }
            else
            {
                raw = $"env:{Environment.MachineName}|{Environment.OSVersion.Platform}|{Environment.ProcessorCount}";
            }
        }
        catch
        {
            raw = $"env:{Environment.MachineName}|{Environment.OSVersion.Platform}|{Environment.ProcessorCount}";
        }

        using var sha = SHA256.Create();
        var digest = sha.ComputeHash(Encoding.UTF8.GetBytes("obfy-hwid-v1|" + salt + "|" + raw));
        var sb = new StringBuilder(37);
        sb.Append("hwid:");
        for (var i = 0; i < 16; i++)
            sb.Append(digest[i].ToString("x2"));
        return sb.ToString();
    }

    private static string? ExtractJsonString(string json, string propertyName)
    {
        var token = "\"" + propertyName + "\":\"";
        var idx = json.IndexOf(token, StringComparison.Ordinal);
        if (idx < 0) return null;
        var pos = idx + token.Length;
        var sb = new StringBuilder();
        while (pos < json.Length)
        {
            var c = json[pos++];
            if (c == '"') return sb.ToString();
            if (c == '\\' && pos < json.Length)
            {
                var esc = json[pos++];
                if (esc == '"' || esc == '\\' || esc == '/') sb.Append(esc);
                else if (esc == 'n') sb.Append('\n');
                else if (esc == 'r') sb.Append('\r');
                else if (esc == 't') sb.Append('\t');
            }
            else
            {
                sb.Append(c);
            }
        }
        return null;
    }

    private static int ExtractJsonInt(string json, string propertyName)
    {
        var token = "\"" + propertyName + "\":";
        var idx = json.IndexOf(token, StringComparison.Ordinal);
        if (idx < 0) return 0;
        var pos = idx + token.Length;
        var start = pos;
        while (pos < json.Length && char.IsDigit(json[pos]))
            pos++;
        if (pos == start) return 0;
        return int.TryParse(json.Substring(start, pos - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : 0;
    }

    private static string[] ExtractJsonStringArray(string json, string propertyName)
    {
        var token = "\"" + propertyName + "\":[";
        var idx = json.IndexOf(token, StringComparison.Ordinal);
        if (idx < 0) return Array.Empty<string>();
        var pos = idx + token.Length;
        var items = new List<string>();
        while (pos < json.Length)
        {
            while (pos < json.Length && (json[pos] == ' ' || json[pos] == ','))
                pos++;
            if (pos >= json.Length || json[pos] == ']')
                break;
            if (json[pos] != '"')
                break;
            pos++;
            var sb = new StringBuilder();
            while (pos < json.Length)
            {
                var c = json[pos++];
                if (c == '"') break;
                if (c == '\\' && pos < json.Length)
                    sb.Append(json[pos++]);
                else
                    sb.Append(c);
            }
            if (sb.Length > 0)
                items.Add(sb.ToString());
        }
        return items.ToArray();
    }
}
