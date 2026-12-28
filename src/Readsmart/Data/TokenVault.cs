using System.Security.Cryptography;
using System.Text;

namespace Readsmart.Data;

/// <summary>
/// AES-256-GCM for the secrets in the database, bound to the user they belong to: a
/// ciphertext copied onto another user's row doesn't decrypt.
/// </summary>
public sealed class TokenVault(byte[] key)
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public byte[] Encrypt(string userId, string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        var sealedBytes = new byte[NonceSize + TagSize + plain.Length];
        var nonce = sealedBytes.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, sealedBytes.AsSpan(NonceSize + TagSize),
            sealedBytes.AsSpan(NonceSize, TagSize), Encoding.UTF8.GetBytes(userId));
        return sealedBytes;
    }

    /// <summary>Null when the key has changed or the row has been tampered with.</summary>
    public string? Decrypt(string userId, byte[]? sealedBytes)
    {
        if (sealedBytes is null || sealedBytes.Length < NonceSize + TagSize) return null;

        var plain = new byte[sealedBytes.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(sealedBytes.AsSpan(0, NonceSize), sealedBytes.AsSpan(NonceSize + TagSize),
                sealedBytes.AsSpan(NonceSize, TagSize), plain, Encoding.UTF8.GetBytes(userId));
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
