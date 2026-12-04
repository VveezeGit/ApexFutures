using System.Security.Cryptography;
using System.Text;

namespace ApexFutures.Services;

public sealed class EncryptionService(string masterKey)
{
    public (byte[] Cipher, byte[] Salt) Encrypt(string plainText)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var cipher = EncryptWithSalt(plainText, salt);
        return (cipher, salt);
    }

    public byte[] EncryptWithSalt(string plainText, byte[] salt)
    {
        var key = DeriveKey(salt);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plainText);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[16];

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        var result = new byte[nonce.Length + tag.Length + cipher.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, result, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipher, 0, result, nonce.Length + tag.Length, cipher.Length);
        return result;
    }

    public string Decrypt(byte[] blob, byte[] salt)
    {
        var key = DeriveKey(salt);
        var nonce = blob[..12];
        var tag = blob[12..28];
        var cipher = blob[28..];
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    private byte[] DeriveKey(byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(masterKey, salt, 50_000, HashAlgorithmName.SHA256, 32);
}
