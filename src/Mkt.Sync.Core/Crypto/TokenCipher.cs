using System.Security.Cryptography;
using System.Text;

namespace Mkt.Sync.Core.Crypto;

/// <summary>
/// AES-256-GCM no mesmo formato de <c>src/lib/encryption.ts</c>:
/// <c>iv:authTag:cipher</c>, tudo em hex minúsculo. IV de 12 bytes, tag de 16.
/// A chave é <c>ENCRYPTION_KEY</c> em hex (32 bytes).
/// </summary>
public static class TokenCipher
{
    public const int IvLength = 12;
    public const int TagLength = 16;
    public const int KeyLength = 32;

    public static string Encrypt(string plainText, string keyHex)
    {
        ArgumentNullException.ThrowIfNull(plainText);
        var key = ParseKey(keyHex);
        var iv = RandomNumberGenerator.GetBytes(IvLength);
        var plain = Encoding.UTF8.GetBytes(plainText);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagLength];

        using (var aes = new AesGcm(key, TagLength))
        {
            aes.Encrypt(iv, plain, cipher, tag);
        }

        return $"{Hex(iv)}:{Hex(tag)}:{Hex(cipher)}";
    }

    public static string Decrypt(string encryptedText, string keyHex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptedText);
        var key = ParseKey(keyHex);
        var parts = encryptedText.Trim().Split(':');
        if (parts.Length != 3)
            throw new CryptographicException("Ciphertext fora do formato iv:authTag:cipher.");

        byte[] iv;
        byte[] tag;
        byte[] cipher;
        try
        {
            iv = Convert.FromHexString(parts[0]);
            tag = Convert.FromHexString(parts[1]);
            cipher = Convert.FromHexString(parts[2]);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Ciphertext hex inválido.", ex);
        }

        if (iv.Length != IvLength || tag.Length != TagLength)
            throw new CryptographicException("IV ou auth tag com tamanho inesperado.");

        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(key, TagLength))
        {
            aes.Decrypt(iv, cipher, tag, plain);
        }

        return Encoding.UTF8.GetString(plain);
    }

    private static byte[] ParseKey(string keyHex)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyHex);
        byte[] key;
        try
        {
            key = Convert.FromHexString(keyHex.Trim());
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("ENCRYPTION_KEY não é hex.", ex);
        }

        if (key.Length != KeyLength)
            throw new CryptographicException("ENCRYPTION_KEY precisa ter 32 bytes (64 caracteres hex).");

        return key;
    }

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
