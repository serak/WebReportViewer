using System.Buffers.Binary;

namespace WebReportViewer.RptFormat;

/// <summary>Decodes uncompressed BMP images into RGB pixels for the PDF writer.</summary>
internal static class BmpImage
{
    /// <summary>True when the bytes start with a BMP file header.</summary>
    public static bool IsBmp(ReadOnlySpan<byte> data) =>
        data.Length >= 54 && data[0] == (byte)'B' && data[1] == (byte)'M';

    /// <summary>
    /// Reads the pixels as top-down 8-bit RGB rows. Supports uncompressed (BI_RGB) 24- and
    /// 32-bit images, with bottom-up or top-down row order.
    /// </summary>
    public static bool TryDecode(ReadOnlySpan<byte> data, out int width, out int height, out byte[] rgb)
    {
        width = 0;
        height = 0;
        rgb = [];
        if (!IsBmp(data))
        {
            return false;
        }

        int pixelOffset = BinaryPrimitives.ReadInt32LittleEndian(data[10..]);
        int headerSize = BinaryPrimitives.ReadInt32LittleEndian(data[14..]);
        width = BinaryPrimitives.ReadInt32LittleEndian(data[18..]);
        int rawHeight = BinaryPrimitives.ReadInt32LittleEndian(data[22..]);
        int bitsPerPixel = BinaryPrimitives.ReadUInt16LittleEndian(data[28..]);
        int compression = BinaryPrimitives.ReadInt32LittleEndian(data[30..]);
        if (headerSize < 40 || width <= 0 || rawHeight == 0 || compression != 0 || bitsPerPixel is not (24 or 32))
        {
            return false;
        }

        height = Math.Abs(rawHeight);
        int stride = ((width * bitsPerPixel + 31) / 32) * 4;
        if (pixelOffset < 0 || pixelOffset + (long)stride * height > data.Length)
        {
            return false;
        }

        rgb = new byte[(long)width * height * 3];
        bool topDown = rawHeight < 0;
        int bytesPerPixel = bitsPerPixel / 8;
        for (int y = 0; y < height; y++)
        {
            int sourceRow = pixelOffset + (topDown ? y : height - 1 - y) * stride;
            int target = y * width * 3;
            for (int x = 0; x < width; x++)
            {
                int source = sourceRow + x * bytesPerPixel;
                rgb[target++] = data[source + 2];
                rgb[target++] = data[source + 1];
                rgb[target++] = data[source];
            }
        }

        return true;
    }
}
