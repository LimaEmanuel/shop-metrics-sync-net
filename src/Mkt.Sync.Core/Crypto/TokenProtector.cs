namespace Mkt.Sync.Core.Crypto;

public sealed class TokenProtector
{
    private readonly string _keyHex;

    public TokenProtector(string? keyHex)
    {
        _keyHex = keyHex?.Trim() ?? "";
    }

    public bool HasKey => _keyHex.Length > 0;

    public string Decrypt(string encryptedText) => TokenCipher.Decrypt(encryptedText, _keyHex);
}
