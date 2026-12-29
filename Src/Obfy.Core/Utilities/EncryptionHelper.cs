using System.Security.Cryptography;
using Obfy.Core.Models;

namespace Obfy.Core.Utilities;

/// <summary>
/// Provides encryption utilities for string, constant, resource, and dependency obfuscation.
/// </summary>
public static class EncryptionHelper
{
    private const int SaltedXorSaltLength = 8;

    /// <summary>
    /// Encrypts a string using the specified algorithm.
    /// </summary>
    /// <param name="plainText">The text to encrypt.</param>
    /// <param name="key">The encryption key.</param>
    /// <param name="algorithm">The encryption algorithm.</param>
    /// <returns>The encrypted data as a byte array.</returns>
    public static byte[] Encrypt(string plainText, byte[] key, EncryptionAlgorithm algorithm)
    {
        return algorithm switch
        {
            EncryptionAlgorithm.Xor => EncryptXor(plainText, key),
            EncryptionAlgorithm.Aes256 => EncryptAes(plainText, key),
            _ => throw new ArgumentException($"Unknown algorithm: {algorithm}")
        };
    }

    /// <summary>
    /// Decrypts data using the specified algorithm.
    /// </summary>
    /// <param name="encryptedData">The encrypted data.</param>
    /// <param name="key">The encryption key.</param>
    /// <param name="algorithm">The encryption algorithm.</param>
    /// <returns>The decrypted string.</returns>
    public static string Decrypt(byte[] encryptedData, byte[] key, EncryptionAlgorithm algorithm)
    {
        return algorithm switch
        {
            EncryptionAlgorithm.Xor => DecryptXor(encryptedData, key),
            EncryptionAlgorithm.Aes256 => DecryptAes(encryptedData, key),
            _ => throw new ArgumentException($"Unknown algorithm: {algorithm}")
        };
    }

    /// <summary>
    /// Generates a random encryption key.
    /// </summary>
    /// <param name="algorithm">The algorithm to generate the key for.</param>
    /// <returns>A random key of appropriate length.</returns>
    public static byte[] GenerateKey(EncryptionAlgorithm algorithm)
    {
        var keySize = algorithm switch
        {
            EncryptionAlgorithm.Xor => 32,
            EncryptionAlgorithm.Aes256 => 32, // 256 bits
            _ => 32
        };

        return ObfyRandom.GetBytes(keySize);
    }

    /// <summary>
    /// Encrypts data to a Base64 string for embedding in code.
    /// </summary>
    public static string EncryptToBase64(string plainText, byte[] key, EncryptionAlgorithm algorithm)
    {
        var encrypted = Encrypt(plainText, key, algorithm);
        return Convert.ToBase64String(encrypted);
    }

    /// <summary>
    /// Decrypts a Base64 string.
    /// </summary>
    public static string DecryptFromBase64(string base64Data, byte[] key, EncryptionAlgorithm algorithm)
    {
        var encrypted = Convert.FromBase64String(base64Data);
        return Decrypt(encrypted, key, algorithm);
    }

    /// <summary>
    /// Encrypts binary data using the specified algorithm.
    /// </summary>
    /// <param name="data">The data to encrypt.</param>
    /// <param name="key">The encryption key.</param>
    /// <param name="algorithm">The encryption algorithm.</param>
    /// <returns>The encrypted data as a byte array.</returns>
    public static byte[] EncryptBytes(byte[] data, byte[] key, EncryptionAlgorithm algorithm)
    {
        return algorithm switch
        {
            EncryptionAlgorithm.Xor => EncryptBytesXor(data, key),
            EncryptionAlgorithm.Aes256 => EncryptBytesAes(data, key),
            _ => throw new ArgumentException($"Unknown algorithm: {algorithm}")
        };
    }

    /// <summary>
    /// Decrypts binary data using the specified algorithm.
    /// </summary>
    /// <param name="encryptedData">The encrypted data.</param>
    /// <param name="key">The encryption key.</param>
    /// <param name="algorithm">The encryption algorithm.</param>
    /// <returns>The decrypted data as a byte array.</returns>
    public static byte[] DecryptBytes(byte[] encryptedData, byte[] key, EncryptionAlgorithm algorithm)
    {
        return algorithm switch
        {
            EncryptionAlgorithm.Xor => DecryptBytesXor(encryptedData, key),
            EncryptionAlgorithm.Aes256 => DecryptBytesAes(encryptedData, key),
            _ => throw new ArgumentException($"Unknown algorithm: {algorithm}")
        };
    }

    /// <summary>
    /// Encrypts a string using repeating XOR over raw UTF-16 code units.
    /// </summary>
    public static byte[] EncryptXor(string plainText, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        ValidateKey(key);

        var data = EncodeString(plainText);
        return EncryptBytesXor(data, key);
    }

    /// <summary>
    /// Decrypts a string previously encrypted with <see cref="EncryptXor"/>.
    /// </summary>
    public static string DecryptXor(byte[] encryptedData, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(encryptedData);
        ValidateKey(key);

        return DecodeString(DecryptBytesXor(encryptedData, key));
    }

    /// <summary>
    /// Encrypts binary data using repeating XOR.
    /// </summary>
    public static byte[] EncryptBytesXor(byte[] data, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(data);
        ValidateKey(key);

        var result = new byte[data.Length];
        for (var i = 0; i < data.Length; i++)
        {
            result[i] = (byte)(data[i] ^ key[i % key.Length]);
        }

        return result;
    }

    /// <summary>
    /// Decrypts binary data previously encrypted with <see cref="EncryptBytesXor"/>.
    /// </summary>
    public static byte[] DecryptBytesXor(byte[] encryptedData, byte[] key)
    {
        return EncryptBytesXor(encryptedData, key);
    }

    /// <summary>
    /// Encrypts a UTF-16 string with a per-entry 8-byte CSPRNG salt and a non-repeating ARX keystream.
    /// </summary>
    public static byte[] EncryptSaltedXor(string plainText, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        ValidateKey(key);

        return EncryptBytesSaltedXor(EncodeString(plainText), key);
    }

    /// <summary>
    /// Decrypts a UTF-16 string previously encrypted with <see cref="EncryptSaltedXor"/>.
    /// </summary>
    public static string DecryptSaltedXor(byte[] encryptedData, byte[] key)
    {
        return DecodeString(DecryptBytesSaltedXor(encryptedData, key));
    }

    /// <summary>
    /// Encrypts binary data with a prepended 8-byte CSPRNG salt and a non-repeating keyed ARX stream cipher.
    /// </summary>
    public static byte[] EncryptBytesSaltedXor(byte[] data, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(data);
        ValidateKey(key);

        var salt = ObfyRandom.GetBytes(SaltedXorSaltLength);
        var result = new byte[SaltedXorSaltLength + data.Length];
        Buffer.BlockCopy(salt, 0, result, 0, SaltedXorSaltLength);
        ApplySaltedXorKeystream(data, 0, data.Length, salt, key, result, SaltedXorSaltLength);
        return result;
    }

    /// <summary>
    /// Decrypts binary data previously encrypted with <see cref="EncryptBytesSaltedXor"/>.
    /// </summary>
    public static byte[] DecryptBytesSaltedXor(byte[] encryptedData, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(encryptedData);
        ValidateKey(key);
        if (encryptedData.Length < SaltedXorSaltLength)
            throw new ArgumentException("Salted XOR payload is shorter than the 8-byte salt.", nameof(encryptedData));

        var payloadLength = encryptedData.Length - SaltedXorSaltLength;
        var result = new byte[payloadLength];
        ApplySaltedXorKeystream(encryptedData, SaltedXorSaltLength, payloadLength, encryptedData, key, result, 0);
        return result;
    }

    private static void ApplySaltedXorKeystream(
        byte[] source,
        int sourceOffset,
        int length,
        byte[] saltSource,
        byte[] key,
        byte[] destination,
        int destinationOffset)
    {
        unchecked
        {
            var seed0 = (uint)(saltSource[0] | (saltSource[1] << 8) | (saltSource[2] << 16) | (saltSource[3] << 24));
            var seed1 = (uint)(saltSource[4] | (saltSource[5] << 8) | (saltSource[6] << 16) | (saltSource[7] << 24));
            var state = seed0 ^ (seed1 * 0x9E3779B9u);

            for (var i = 0; i < length; i++)
            {
                var k0 = (uint)key[i % key.Length];
                var saltByte = (uint)saltSource[i & 7];
                var k1 = (uint)key[(int)(((uint)i + saltByte) % (uint)key.Length)];
                state ^= (k0 + (uint)(i * 0x9E3779B9u)) ^ ((k1 << 16) | saltByte);
                state ^= state >> 16;
                state *= 0x85EBCA6Bu;
                state ^= state >> 13;
                state *= 0xC2B2AE35u;
                state ^= state >> 16;
                var ks = (byte)(state ^ (state >> 8));
                destination[destinationOffset + i] = (byte)(source[sourceOffset + i] ^ ks);
            }
        }
    }

    private static void ValidateKey(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length == 0)
            throw new ArgumentException("Encryption key must not be empty.", nameof(key));
    }

    private static byte[] EncryptAes(string plainText, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        ValidateKey(key);

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = ObfyRandom.GetBytes(aes.BlockSize / 8);

        using var encryptor = aes.CreateEncryptor();
        var plainBytes = EncodeString(plainText);
        var encrypted = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);

        // Prepend IV to encrypted data
        var result = new byte[aes.IV.Length + encrypted.Length];
        Buffer.BlockCopy(aes.IV, 0, result, 0, aes.IV.Length);
        Buffer.BlockCopy(encrypted, 0, result, aes.IV.Length, encrypted.Length);

        return result;
    }

    private static string DecryptAes(byte[] encryptedData, byte[] key)
    {
        ValidateKey(key);
        var encrypted = ReadAesPayload(encryptedData);
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = encrypted.Iv;

        using var decryptor = aes.CreateDecryptor();
        var decrypted = decryptor.TransformFinalBlock(encrypted.Cipher, 0, encrypted.Cipher.Length);

        return DecodeString(decrypted);
    }

    private static byte[] EncryptBytesAes(byte[] data, byte[] key)
    {
        ArgumentNullException.ThrowIfNull(data);
        ValidateKey(key);

        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = ObfyRandom.GetBytes(aes.BlockSize / 8);

        using var encryptor = aes.CreateEncryptor();
        var encrypted = encryptor.TransformFinalBlock(data, 0, data.Length);

        // Prepend IV to encrypted data
        var result = new byte[aes.IV.Length + encrypted.Length];
        Buffer.BlockCopy(aes.IV, 0, result, 0, aes.IV.Length);
        Buffer.BlockCopy(encrypted, 0, result, aes.IV.Length, encrypted.Length);

        return result;
    }

    private static byte[] DecryptBytesAes(byte[] encryptedData, byte[] key)
    {
        ValidateKey(key);
        var encrypted = ReadAesPayload(encryptedData);
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = encrypted.Iv;

        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(encrypted.Cipher, 0, encrypted.Cipher.Length);
    }

    /// <summary>
    /// Raw UTF-16 code units. <see cref="Encoding.UTF8"/> and <see cref="Encoding.Unicode"/>
    /// both replace a lone surrogate with U+FFFD.
    /// </summary>
    private static byte[] EncodeString(string plainText)
    {
        var bytes = new byte[plainText.Length * 2];
        for (var i = 0; i < plainText.Length; i++)
        {
            bytes[i * 2] = (byte)plainText[i];
            bytes[(i * 2) + 1] = (byte)(plainText[i] >> 8);
        }

        return bytes;
    }

    private static string DecodeString(byte[] data)
    {
        var chars = new char[data.Length / 2];
        for (var i = 0; i < chars.Length; i++)
            chars[i] = (char)(data[i * 2] | (data[(i * 2) + 1] << 8));
        return new string(chars);
    }

    private readonly record struct AesPayload(byte[] Iv, byte[] Cipher);

    private static AesPayload ReadAesPayload(byte[] encryptedData)
    {
        ArgumentNullException.ThrowIfNull(encryptedData);
        const int ivLength = 16;
        if (encryptedData.Length < ivLength)
            throw new ArgumentException("AES payload is shorter than the 16-byte IV.", nameof(encryptedData));

        var iv = new byte[ivLength];
        Buffer.BlockCopy(encryptedData, 0, iv, 0, ivLength);
        var cipher = new byte[encryptedData.Length - ivLength];
        Buffer.BlockCopy(encryptedData, ivLength, cipher, 0, cipher.Length);
        return new AesPayload(iv, cipher);
    }
}
