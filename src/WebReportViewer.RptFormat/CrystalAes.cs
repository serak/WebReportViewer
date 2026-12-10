using System.Security.Cryptography;

namespace WebReportViewer.RptFormat;

/// <summary>
/// AES-128-CFB as Crystal Reports applies it: standard Rijndael, but every 4-byte group of
/// the key, the feedback block and the keystream is byte-reversed around each AES call
/// (little-endian word ordering).
/// </summary>
internal static class CrystalAes
{
    private const int BlockSize = 16;

    /// <summary>Decrypts <paramref name="ciphertext"/> in CFB-128 mode.</summary>
    public static byte[] DecryptCfb128(byte[] key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> ciphertext)
    {
        using Aes aes = Aes.Create();
        aes.Key = ReverseWords(key);
        aes.Mode = CipherMode.ECB;
        aes.Padding = PaddingMode.None;
        using ICryptoTransform encryptor = aes.CreateEncryptor();

        var output = new byte[ciphertext.Length];
        var feedback = iv[..BlockSize].ToArray();
        var keystream = new byte[BlockSize];

        for (int offset = 0; offset < ciphertext.Length; offset += BlockSize)
        {
            int count = Math.Min(BlockSize, ciphertext.Length - offset);
            byte[] reversed = ReverseWords(feedback);
            encryptor.TransformBlock(reversed, 0, BlockSize, keystream, 0);
            keystream = ReverseWords(keystream);

            for (int i = 0; i < count; i++)
            {
                output[offset + i] = (byte)(ciphertext[offset + i] ^ keystream[i]);
            }

            ciphertext.Slice(offset, count).CopyTo(feedback);
        }

        return output;
    }

    private static byte[] ReverseWords(byte[] data)
    {
        var result = (byte[])data.Clone();
        for (int i = 0; i + 3 < result.Length; i += 4)
        {
            (result[i], result[i + 3]) = (result[i + 3], result[i]);
            (result[i + 1], result[i + 2]) = (result[i + 2], result[i + 1]);
        }

        return result;
    }
}
