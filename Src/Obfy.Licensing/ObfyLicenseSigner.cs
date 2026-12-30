#if NET8_0_OR_GREATER
using System.Security.Cryptography;
using System.Text;

namespace Obfy.Licensing;

/// <summary>
/// Offline RSA keypair generator and license signer for developers and build/billing servers.
/// Private keys must never be shipped inside distributed client binaries.
/// </summary>
public static class ObfyLicenseSigner
{
    /// <summary>Generates a new RSA keypair (default 3072-bit) encoded as PKCS#8 private PEM and SPKI public PEM.</summary>
    public static (string PrivateKeyPem, string PublicKeyPem) GenerateKeyPair(int keySizeBits = 3072)
    {
        if (keySizeBits < 2048 || keySizeBits > 8192 || keySizeBits % 256 != 0)
            throw new ArgumentOutOfRangeException(nameof(keySizeBits), "RSA key size must be a multiple of 256 between 2048 and 8192.");

        using var rsa = RSA.Create(keySizeBits);
        var privatePem = rsa.ExportPkcs8PrivateKeyPem();
        var publicPem = ObfyPemCodec.ExportRsaPublicKeyPem(rsa.ExportParameters(includePrivateParameters: false));
        return (privatePem, publicPem);
    }

    /// <summary>Signs <paramref name="payload"/> with <paramref name="privateKeyPem"/> and returns an <c>OBFYLIC1.&lt;payload&gt;.&lt;signature&gt;</c> token.</summary>
    public static string Sign(ObfyLicensePayload payload, string privateKeyPem)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (string.IsNullOrWhiteSpace(privateKeyPem))
            throw new ArgumentException("Private key PEM must not be empty.", nameof(privateKeyPem));
        if (string.IsNullOrWhiteSpace(payload.Product))
            throw new ArgumentException("License payload must specify a non-empty Product.", nameof(payload));

        if (string.IsNullOrWhiteSpace(payload.Id))
            payload.Id = "lic_" + Guid.NewGuid().ToString("N").Substring(0, 16);

        var json = ObfyLicenseJson.Serialize(payload);
        var payloadB64 = ObfyPemCodec.ToBase64Url(Encoding.UTF8.GetBytes(json));
        var signingInput = Encoding.ASCII.GetBytes($"{ObfyLicenseValidator.TokenPrefix}.{payloadB64}");

        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem.AsSpan());
        var signature = rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var sigB64 = ObfyPemCodec.ToBase64Url(signature);

        return $"{ObfyLicenseValidator.TokenPrefix}.{payloadB64}.{sigB64}";
    }
}
#endif
