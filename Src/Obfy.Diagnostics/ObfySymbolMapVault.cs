using System.Security.Cryptography;
using System.Text;

namespace Obfy.Diagnostics;

/// <summary>
/// Parsed Obfy symbol map pairing obfuscated symbols back to their original type and member names.
/// Supports plaintext JSON maps, arrow-delimited text maps, and AES-256-GCM encrypted
/// <c>OBFYMAP1</c> vault payloads.
/// </summary>
public sealed class ObfySymbolMap
{
    public string? MapVersion { get; }
    public IReadOnlyDictionary<string, string> ObfuscatedToOriginalTypes { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> ObfuscatedToOriginalMethods { get; }
    public IReadOnlyDictionary<string, string> RawEntries { get; }

    internal ObfySymbolMap(
        string? mapVersion,
        Dictionary<string, string> types,
        Dictionary<string, IReadOnlyList<string>> methods,
        Dictionary<string, string> rawEntries)
    {
        MapVersion = mapVersion;
        ObfuscatedToOriginalTypes = types;
        ObfuscatedToOriginalMethods = methods;
        RawEntries = rawEntries;
    }
}

/// <summary>
/// Loads Obfy symbol maps and provides AES-256-GCM vault encryption/decryption (<c>OBFYMAP1</c>)
/// so symbol maps can be safely stored in CI artifacts, cloud storage, or telemetry pipelines.
/// </summary>
public static class ObfySymbolMapVault
{
    private const string VaultPrefix = "OBFYMAP1.";
    private const int Pbkdf2Iterations = 120_000;

    public static ObfySymbolMap LoadFile(string path, string? passphrase = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Symbol map path is required.", nameof(path));
        var content = File.ReadAllText(path, Encoding.UTF8);
        return LoadText(content, passphrase);
    }

    public static ObfySymbolMap LoadText(string content, string? passphrase = null)
    {
        if (content is null)
            throw new ArgumentNullException(nameof(content));

        var trimmed = content.Trim();
        if (trimmed.StartsWith(VaultPrefix, StringComparison.Ordinal))
        {
#if NET8_0_OR_GREATER
            if (string.IsNullOrEmpty(passphrase))
                throw new InvalidOperationException("Encrypted OBFYMAP1 vault requires a passphrase.");
            trimmed = DecryptVault(trimmed, passphrase).Trim();
#else
            throw new PlatformNotSupportedException("Decrypting OBFYMAP1 AES-GCM vaults requires .NET 8 or later.");
#endif
        }

        return trimmed.StartsWith("{", StringComparison.Ordinal)
            ? ParseJsonMap(trimmed)
            : ParseTextMap(trimmed);
    }

#if NET8_0_OR_GREATER
    /// <summary>
    /// Encrypts a plaintext symbol map string using PBKDF2-SHA256 + AES-256-GCM into an
    /// authenticated <c>OBFYMAP1.&lt;salt&gt;.&lt;nonce&gt;.&lt;tag&gt;.&lt;ciphertext&gt;</c> vault string.
    /// </summary>
    public static string EncryptVault(string plaintextMap, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(plaintextMap);
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("Passphrase is required.", nameof(passphrase));

        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            32);

        try
        {
            var plainBytes = Encoding.UTF8.GetBytes(plaintextMap);
            var cipherBytes = new byte[plainBytes.Length];
            var tag = new byte[16];
            var aad = Encoding.UTF8.GetBytes("OBFYMAP1");

            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag, aad);

            return VaultPrefix +
                   Convert.ToBase64String(salt) + "." +
                   Convert.ToBase64String(nonce) + "." +
                   Convert.ToBase64String(tag) + "." +
                   Convert.ToBase64String(cipherBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static string DecryptVault(string vaultText, string passphrase)
    {
        ArgumentNullException.ThrowIfNull(vaultText);
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("Passphrase is required.", nameof(passphrase));

        var trimmed = vaultText.Trim();
        if (!trimmed.StartsWith(VaultPrefix, StringComparison.Ordinal))
            throw new FormatException("Input is not an OBFYMAP1 encrypted symbol map vault.");

        var parts = trimmed.Substring(VaultPrefix.Length).Split('.');
        if (parts.Length != 4)
            throw new FormatException("Malformed OBFYMAP1 vault structure.");

        var salt = Convert.FromBase64String(parts[0]);
        var nonce = Convert.FromBase64String(parts[1]);
        var tag = Convert.FromBase64String(parts[2]);
        var cipherBytes = Convert.FromBase64String(parts[3]);

        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            32);

        try
        {
            var plainBytes = new byte[cipherBytes.Length];
            var aad = Encoding.UTF8.GetBytes("OBFYMAP1");
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes, aad);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
#endif

    private static ObfySymbolMap ParseJsonMap(string json)
    {
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        string? version = null;

        // Zero-dep lightweight JSON string-pair extractor that handles flat and nested "mappings" objects.
        var pairs = ExtractJsonStringPairs(json);
        foreach (var pair in pairs)
        {
            if (pair.Key.Equals("version", StringComparison.OrdinalIgnoreCase) ||
                pair.Key.Equals("obfyVersion", StringComparison.OrdinalIgnoreCase))
            {
                version = pair.Value;
                continue;
            }

            if (pair.Key.StartsWith("Type:", StringComparison.Ordinal) ||
                pair.Key.StartsWith("Method:", StringComparison.Ordinal) ||
                pair.Key.StartsWith("Field:", StringComparison.Ordinal) ||
                pair.Key.StartsWith("Property:", StringComparison.Ordinal) ||
                pair.Key.StartsWith("Event:", StringComparison.Ordinal) ||
                pair.Key.StartsWith("Namespace:", StringComparison.Ordinal))
            {
                raw[pair.Key] = pair.Value;
            }
        }

        return BuildIndexes(version, raw);
    }

    private static ObfySymbolMap ParseTextMap(string text)
    {
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StringReader(text);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            var t = line.Trim();
            if (t.Length == 0 || t.StartsWith("#", StringComparison.Ordinal))
                continue;

            var sep = t.IndexOf(" -> ", StringComparison.Ordinal);
            if (sep <= 0)
                sep = t.IndexOf(" => ", StringComparison.Ordinal);
            if (sep <= 0)
                continue;

            var original = t.Substring(0, sep).Trim();
            var obfuscated = t.Substring(sep + 4).Trim();
            if (original.Length > 0 && obfuscated.Length > 0)
                raw[original] = obfuscated;
        }

        return BuildIndexes(null, raw);
    }

    private static ObfySymbolMap BuildIndexes(string? version, Dictionary<string, string> raw)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var methodsMutable = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        // Pass 1: types
        foreach (var kv in raw)
        {
            if (!kv.Key.StartsWith("Type:", StringComparison.Ordinal))
                continue;

            var origType = StripModulePrefix(kv.Key.Substring("Type:".Length));
            var obfType = kv.Value;
            types[obfType] = origType;
            types[obfType.Replace('/', '+')] = origType.Replace('/', '+');
            types[obfType.Replace('/', '.')] = origType.Replace('/', '.');
        }

        // Pass 2: methods (both raw obfuscated method name and qualified obfType.obfMethod)
        var origToObfType = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in raw)
        {
            if (kv.Key.StartsWith("Type:", StringComparison.Ordinal))
            {
                var origType = StripModulePrefix(kv.Key.Substring("Type:".Length));
                origToObfType[origType] = kv.Value;
            }
        }

        foreach (var kv in raw)
        {
            if (!kv.Key.StartsWith("Method:", StringComparison.Ordinal))
                continue;

            var body = StripModulePrefix(kv.Key.Substring("Method:".Length));
            var parenIdx = body.IndexOf('(');
            var qualified = parenIdx >= 0 ? body.Substring(0, parenIdx) : body;
            var lastDot = qualified.LastIndexOf('.');
            if (lastDot <= 0)
                continue;

            var origType = qualified.Substring(0, lastDot);
            var origMethodWithSig = body.Substring(lastDot + 1);
            var obfMethod = kv.Value;
            var obfType = origToObfType.TryGetValue(origType, out var mappedType) ? mappedType : origType;

            AddMethodMapping(methodsMutable, $"{obfType}.{obfMethod}", $"{origType}.{origMethodWithSig}");
            AddMethodMapping(methodsMutable, $"{obfType.Replace('/', '+')}.{obfMethod}", $"{origType.Replace('/', '+')}.{origMethodWithSig}");
            AddMethodMapping(methodsMutable, obfMethod, origMethodWithSig);
        }

        var methods = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var kv in methodsMutable)
            methods[kv.Key] = kv.Value;

        return new ObfySymbolMap(version, types, methods, raw);
    }

    private static void AddMethodMapping(Dictionary<string, List<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<string>();
            map[key] = list;
        }

        if (!list.Contains(value))
            list.Add(value);
    }

    private static string StripModulePrefix(string key)
    {
        if (key.StartsWith("[", StringComparison.Ordinal))
        {
            var close = key.IndexOf("] ", StringComparison.Ordinal);
            if (close > 0)
                return key.Substring(close + 2);
        }

        return key;
    }

    private static List<KeyValuePair<string, string>> ExtractJsonStringPairs(string json)
    {
        var result = new List<KeyValuePair<string, string>>();
        var i = 0;
        var n = json.Length;

        while (i < n)
        {
            while (i < n && json[i] != '"') i++;
            if (i >= n) break;

            var key = ReadJsonString(json, ref i);
            SkipWhitespace(json, ref i);
            if (i >= n || json[i] != ':')
                continue;
            i++; // skip ':'
            SkipWhitespace(json, ref i);
            if (i < n && json[i] == '"')
            {
                var value = ReadJsonString(json, ref i);
                result.Add(new KeyValuePair<string, string>(key, value));
            }
        }

        return result;
    }

    private static void SkipWhitespace(string s, ref int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
    }

    private static string ReadJsonString(string s, ref int i)
    {
        i++; // opening '"'
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            var ch = s[i++];
            if (ch == '"')
                break;
            if (ch == '\\' && i < s.Length)
            {
                var esc = s[i++];
                switch (esc)
                {
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case '/': sb.Append('/'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u' when i + 4 <= s.Length:
                        var hex = s.Substring(i, 4);
                        if (ushort.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture, out var code))
                            sb.Append((char)code);
                        i += 4;
                        break;
                    default: sb.Append(esc); break;
                }
            }
            else
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }
}
