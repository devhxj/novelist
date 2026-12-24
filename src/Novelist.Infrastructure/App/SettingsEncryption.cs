using System.Security.Cryptography;

namespace Novelist.Infrastructure.App;

internal static class SettingsEncryption
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private static readonly byte[] AppKey =
    [
        0x7a, 0x3f, 0x71, 0xe2, 0x5c, 0x9d, 0x0b, 0x46,
        0x1a, 0x5f, 0x33, 0xc8, 0x6e, 0x22, 0x4d, 0x0f,
        0x85, 0xce, 0x1c, 0x29, 0x3f, 0xa7, 0x80, 0xf4,
        0x2e, 0x9c, 0x17, 0xd5, 0x4a, 0x8e, 0xd2, 0x06
    ];

    internal static byte[] Encrypt(byte[] plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(AppKey, TagSize);
        aes.Encrypt(nonce, plain, ciphertext, tag);

        var result = new byte[nonce.Length + ciphertext.Length + tag.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, nonce.Length);
        Buffer.BlockCopy(ciphertext, 0, result, nonce.Length, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, result, nonce.Length + ciphertext.Length, tag.Length);
        return result;
    }

    internal static byte[] Decrypt(byte[] data)
    {
        if (data.Length < NonceSize + TagSize)
        {
            throw new InvalidOperationException("Settings ciphertext is too short.");
        }

        var nonce = data[..NonceSize];
        var ciphertext = data[NonceSize..^TagSize];
        var tag = data[^TagSize..];
        var plain = new byte[ciphertext.Length];
        using var aes = new AesGcm(AppKey, TagSize);
        aes.Decrypt(nonce, ciphertext, tag, plain);
        return plain;
    }
}
