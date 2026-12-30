using System.Security.Cryptography;
using System.Text;

namespace Obfy.Licensing;

/// <summary>
/// Zero-dependency SubjectPublicKeyInfo (SPKI) PEM encoder/decoder for RSA public keys that works
/// identically on <c>netstandard2.0</c>, .NET Framework 4.6.1+, and .NET 8–11 without extra packages.
/// </summary>
public static class ObfyPemCodec
{
    private const string PublicKeyHeader = "-----BEGIN PUBLIC KEY-----";
    private const string PublicKeyFooter = "-----END PUBLIC KEY-----";

    // AlgorithmIdentifier for rsaEncryption (OID 1.2.840.113549.1.1.1 + NULL)
    private static readonly byte[] RsaAlgorithmIdentifier =
    {
        0x30, 0x0D,
        0x06, 0x09, 0x2A, 0x86, 0x48, 0x86, 0xF7, 0x0D, 0x01, 0x01, 0x01,
        0x05, 0x00
    };

    /// <summary>Exports an RSA public key (<see cref="RSAParameters.Modulus"/> + <see cref="RSAParameters.Exponent"/>) as standard SPKI PEM.</summary>
    public static string ExportRsaPublicKeyPem(RSAParameters parameters)
    {
        if (parameters.Modulus is null || parameters.Modulus.Length == 0 ||
            parameters.Exponent is null || parameters.Exponent.Length == 0)
        {
            throw new ArgumentException("RSA public parameters must include Modulus and Exponent.", nameof(parameters));
        }

        var rsaPublicKey = EncodeSequence(
            Concat(EncodeUnsignedInteger(parameters.Modulus), EncodeUnsignedInteger(parameters.Exponent)));
        var bitString = EncodeBitString(rsaPublicKey);
        var spki = EncodeSequence(Concat(RsaAlgorithmIdentifier, bitString));

        return FormatPem(PublicKeyHeader, PublicKeyFooter, spki);
    }

    /// <summary>Parses a standard SPKI RSA public key PEM (<c>-----BEGIN PUBLIC KEY-----</c>) into <see cref="RSAParameters"/>.</summary>
    public static RSAParameters ImportRsaPublicKeyPem(string pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
            throw new ArgumentException("Public key PEM must not be empty.", nameof(pem));

        var der = DecodePemBlock(pem, PublicKeyHeader, PublicKeyFooter);
        var pos = 0;

        // Outer SubjectPublicKeyInfo SEQUENCE
        var spkiEnd = ReadTagAndLength(der, ref pos, 0x30);

        // AlgorithmIdentifier SEQUENCE (skip content after verifying tag)
        var algEnd = ReadTagAndLength(der, ref pos, 0x30);
        pos = algEnd;

        // BIT STRING containing RSAPublicKey SEQUENCE
        var bitEnd = ReadTagAndLength(der, ref pos, 0x03);
        if (pos >= bitEnd || der[pos] != 0x00)
            throw new FormatException("Invalid RSA SPKI BIT STRING padding.");
        pos++; // unused bits byte (0)

        var rsaSeqEnd = ReadTagAndLength(der, ref pos, 0x30);
        var modulus = ReadUnsignedInteger(der, ref pos);
        var exponent = ReadUnsignedInteger(der, ref pos);

        if (pos != rsaSeqEnd || bitEnd != spkiEnd)
            throw new FormatException("Unexpected trailing data in RSA SPKI public key.");

        return new RSAParameters
        {
            Modulus = modulus,
            Exponent = exponent
        };
    }

    /// <summary>Encodes bytes using RFC 4648 Base64url (no padding).</summary>
    public static string ToBase64Url(byte[] data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    /// <summary>Decodes an RFC 4648 Base64url string.</summary>
    public static byte[] FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 0: break;
            default: throw new FormatException("Invalid Base64url length.");
        }

        return Convert.FromBase64String(s);
    }

    internal static string FormatPem(string header, string footer, byte[] der)
    {
        var b64 = Convert.ToBase64String(der);
        var sb = new StringBuilder(b64.Length + header.Length + footer.Length + 32);
        sb.Append(header).Append('\n');
        for (var i = 0; i < b64.Length; i += 64)
        {
            var len = Math.Min(64, b64.Length - i);
            sb.Append(b64, i, len).Append('\n');
        }
        sb.Append(footer).Append('\n');
        return sb.ToString();
    }

    private static byte[] DecodePemBlock(string pem, string header, string footer)
    {
        var start = pem.IndexOf(header, StringComparison.Ordinal);
        var end = pem.IndexOf(footer, StringComparison.Ordinal);
        if (start < 0 || end <= start)
            throw new FormatException($"PEM block missing '{header}' / '{footer}'.");

        var body = pem.Substring(start + header.Length, end - (start + header.Length));
        var sb = new StringBuilder(body.Length);
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (!char.IsWhiteSpace(c))
                sb.Append(c);
        }

        return Convert.FromBase64String(sb.ToString());
    }

    private static byte[] EncodeSequence(byte[] content) => EncodeTlv(0x30, content);

    private static byte[] EncodeBitString(byte[] content)
    {
        var withUnused = new byte[content.Length + 1];
        Buffer.BlockCopy(content, 0, withUnused, 1, content.Length);
        return EncodeTlv(0x03, withUnused);
    }

    private static byte[] EncodeUnsignedInteger(byte[] bigEndian)
    {
        var offset = 0;
        while (offset < bigEndian.Length - 1 && bigEndian[offset] == 0)
            offset++;

        var len = bigEndian.Length - offset;
        var needsZero = (bigEndian[offset] & 0x80) != 0;
        var body = new byte[len + (needsZero ? 1 : 0)];
        Buffer.BlockCopy(bigEndian, offset, body, needsZero ? 1 : 0, len);
        return EncodeTlv(0x02, body);
    }

    private static byte[] EncodeTlv(byte tag, byte[] content)
    {
        var lenBytes = EncodeLength(content.Length);
        var result = new byte[1 + lenBytes.Length + content.Length];
        result[0] = tag;
        Buffer.BlockCopy(lenBytes, 0, result, 1, lenBytes.Length);
        Buffer.BlockCopy(content, 0, result, 1 + lenBytes.Length, content.Length);
        return result;
    }

    private static byte[] EncodeLength(int length)
    {
        if (length < 0x80)
            return new[] { (byte)length };
        if (length <= 0xFF)
            return new byte[] { 0x81, (byte)length };
        if (length <= 0xFFFF)
            return new byte[] { 0x82, (byte)(length >> 8), (byte)length };
        return new byte[] { 0x83, (byte)(length >> 16), (byte)(length >> 8), (byte)length };
    }

    private static int ReadTagAndLength(byte[] data, ref int pos, byte expectedTag)
    {
        if (pos >= data.Length || data[pos] != expectedTag)
            throw new FormatException($"Expected ASN.1 tag 0x{expectedTag:X2} at offset {pos}.");
        pos++;

        if (pos >= data.Length)
            throw new FormatException("Truncated ASN.1 length.");

        var first = data[pos++];
        int length;
        if ((first & 0x80) == 0)
        {
            length = first;
        }
        else
        {
            var count = first & 0x7F;
            if (count == 0 || count > 4 || pos + count > data.Length)
                throw new FormatException("Unsupported ASN.1 length encoding.");
            length = 0;
            for (var i = 0; i < count; i++)
                length = (length << 8) | data[pos++];
        }

        if (pos + length > data.Length)
            throw new FormatException("ASN.1 element extends past end of buffer.");

        return pos + length;
    }

    private static byte[] ReadUnsignedInteger(byte[] data, ref int pos)
    {
        var end = ReadTagAndLength(data, ref pos, 0x02);
        while (pos < end - 1 && data[pos] == 0x00)
            pos++;
        var result = new byte[end - pos];
        Buffer.BlockCopy(data, pos, result, 0, result.Length);
        pos = end;
        return result;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        var res = new byte[a.Length + b.Length];
        Buffer.BlockCopy(a, 0, res, 0, a.Length);
        Buffer.BlockCopy(b, 0, res, a.Length, b.Length);
        return res;
    }
}
