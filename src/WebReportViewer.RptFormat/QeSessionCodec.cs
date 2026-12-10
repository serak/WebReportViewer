using System.Security.Cryptography;

namespace WebReportViewer.RptFormat;

/// <summary>
/// Decodes the <c>QESession</c> stream: the query engine's saved session (data source,
/// table links and dependencies), stored as a TSLV payload.
/// </summary>
/// <remarks>
/// Framing: 4-byte <c>QENG</c> magic, bytes 4..21 version and flags, bytes 22..37 the
/// per-file IV in cleartext, then AES-128-CFB ciphertext (Crystal's word-reversed Rijndael
/// variant) that inflates with zlib. The key differs from the Contents key.
/// The layout was established with the help of the open-source Majorsilence.Crystal project
/// (https://github.com/majorsilence/majorsilence.crystal); this is an independent implementation.
/// </remarks>
public static class QeSessionCodec
{
    /// <summary>Length of the cleartext header before the IV.</summary>
    public const int HeaderLength = 22;

    /// <summary>Where the cleartext IV starts.</summary>
    public const int IvOffset = HeaderLength;

    /// <summary>Where the ciphertext starts.</summary>
    public const int CiphertextOffset = IvOffset + 16;

    internal static readonly byte[] AesKey =
    [
        0x2A, 0xBC, 0xDF, 0x1F, 0xD6, 0xF8, 0xAC, 0x6C,
        0x0A, 0x50, 0x0C, 0x65, 0x20, 0x47, 0xBA, 0xDC,
    ];

    /// <summary>True when the stream starts with the <c>QENG</c> magic.</summary>
    public static bool IsQeSession(ReadOnlySpan<byte> data) =>
        data.Length >= CiphertextOffset && data[0] == (byte)'Q' && data[1] == (byte)'E' && data[2] == (byte)'N' && data[3] == (byte)'G';

    /// <summary>Decrypts and inflates the QE session.</summary>
    /// <exception cref="InvalidDataException">The stream is not a QE session or does not inflate.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> data)
    {
        if (!IsQeSession(data))
        {
            throw new InvalidDataException("Not a QE session stream (missing QENG header).");
        }

        byte[] plain = CrystalAes.DecryptCfb128(AesKey, data[IvOffset..CiphertextOffset], data[CiphertextOffset..]);
        return ContentsCodec.InflateZlib(plain);
    }

    /// <summary>
    /// Decrypts another stream with the QE session's key and IV, without inflating.
    /// Used to test whether the saved data shares the session's encryption.
    /// </summary>
    public static byte[] DecryptHeaderless(ReadOnlySpan<byte> qeSession, ReadOnlySpan<byte> payload)
    {
        if (!IsQeSession(qeSession))
        {
            throw new InvalidDataException("Not a QE session stream (missing QENG header).");
        }

        return CrystalAes.DecryptCfb128(AesKey, qeSession[IvOffset..CiphertextOffset], payload);
    }
}
