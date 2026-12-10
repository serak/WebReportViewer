using System.IO.Compression;
using System.Security.Cryptography;

namespace WebReportViewer.RptFormat;

/// <summary>
/// Decodes the Crystal Reports "Contents" stream: a short TSLV header, then AES-128-CFB
/// encrypted, zlib-compressed TSLV records that hold the report definition.
/// </summary>
/// <remarks>
/// Crystal's AES is standard Rijndael with little-endian word ordering: every 4-byte group of
/// the key, the feedback block and the keystream is byte-reversed around each AES call.
/// The key is fixed for every report file; only the IV differs, and it is stored in the
/// stream header (bytes 16..31, XORed with 0xFF).
/// This layout was established with the help of the open-source
/// Majorsilence.Crystal project (https://github.com/majorsilence/majorsilence.crystal,
/// MIT/Apache-2.0/BSD-3-Clause); the code here is an independent implementation.
/// </remarks>
public static class ContentsCodec
{
    /// <summary>Length of the TSLV stream header record: 10-byte header + 24-byte data.</summary>
    public const int HeaderLength = 34;

    private const int IvOffset = 16;
    private const int BlockSize = 16;

    // Fixed AES key shared by every Crystal Reports file. It carries no secret.
    internal static readonly byte[] AesKey =
    [
        0x11, 0xDD, 0x18, 0x96, 0xBD, 0x4A, 0x15, 0xCD,
        0xBF, 0xF2, 0x54, 0x35, 0x03, 0xE6, 0x76, 0x0F,
    ];

    /// <summary>True when the stream starts with the encrypted TSLV stream header.</summary>
    public static bool IsEncrypted(ReadOnlySpan<byte> contents) =>
        contents.Length > 11
        && contents[0] == 0xFC
        && contents[2] == 0xFF
        && contents[3] == 0xFF
        && (contents[10] ^ 0xFF) == 0x00
        && (contents[11] ^ 0xFF) == 0x01;

    /// <summary>Decrypts and inflates the Contents stream, returning the TSLV record payload.</summary>
    /// <exception cref="InvalidDataException">The stream is too short or cannot be inflated.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> contents)
    {
        if (!IsEncrypted(contents))
        {
            return contents.ToArray();
        }

        if (contents.Length <= HeaderLength)
        {
            throw new InvalidDataException("The Contents stream is shorter than its header.");
        }

        byte[] plain = CrystalAes.DecryptCfb128(AesKey, ExtractIv(contents), contents[HeaderLength..]);
        return InflateZlib(plain);
    }

    /// <summary>
    /// The per-file IV: Contents bytes 16..31, each XORed with 0xFF.
    /// </summary>
    public static byte[] ExtractIv(ReadOnlySpan<byte> contents)
    {
        if (contents.Length < IvOffset + BlockSize)
        {
            throw new InvalidDataException("The Contents stream is too short to hold an IV.");
        }

        byte[] iv = new byte[BlockSize];
        for (int i = 0; i < BlockSize; i++)
        {
            iv[i] = (byte)(contents[IvOffset + i] ^ 0xFF);
        }

        return iv;
    }

    /// <summary>
    /// Decrypts a stream that carries no header of its own but uses the same key and the
    /// same per-file IV as the Contents stream beside it, then inflates it.
    /// </summary>
    public static byte[] DecodeHeaderless(ReadOnlySpan<byte> contentsWithIv, ReadOnlySpan<byte> payload)
    {
        byte[] plain = CrystalAes.DecryptCfb128(AesKey, ExtractIv(contentsWithIv), payload);
        return InflateZlib(plain);
    }

    /// <summary>Decrypts without inflating, for streams whose compression is unknown.</summary>
    public static byte[] DecryptHeaderless(ReadOnlySpan<byte> contentsWithIv, ReadOnlySpan<byte> payload) =>
        CrystalAes.DecryptCfb128(AesKey, ExtractIv(contentsWithIv), payload);

    /// <summary>Inflates a standard zlib stream.</summary>
    public static byte[] InflateZlib(ReadOnlySpan<byte> data)
    {
        using var input = new MemoryStream(data.ToArray());
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>Tries to inflate a zlib stream, returning false when it is not one.</summary>
    public static bool TryInflate(ReadOnlySpan<byte> data, out byte[]? inflated)
    {
        try
        {
            inflated = InflateZlib(data);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            inflated = null;
            return false;
        }
    }
}
