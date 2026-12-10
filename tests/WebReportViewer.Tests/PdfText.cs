using System.IO.Compression;
using System.Text;

namespace WebReportViewer.Tests;

/// <summary>A rendered PDF as text, with its compressed streams inflated, for asserting on drawing operators.</summary>
internal static class PdfText
{
    public static string Of(byte[] pdf)
    {
        string raw = Encoding.Latin1.GetString(pdf);
        var text = new StringBuilder(raw.Length * 2);
        int at = 0;
        while (true)
        {
            int start = raw.IndexOf("stream\n", at, StringComparison.Ordinal);
            if (start < 0 || (start > 0 && raw[start - 1] == 'd'))
            {
                if (start < 0)
                {
                    break;
                }

                // "endstream\n" is not the start of a stream.
                text.Append(raw, at, start + 7 - at);
                at = start + 7;
                continue;
            }

            int body = start + "stream\n".Length;
            int end = raw.IndexOf("\nendstream", body, StringComparison.Ordinal);
            int header = raw.LastIndexOf("obj", start, StringComparison.Ordinal);
            bool flate = raw.AsSpan(header, start - header).Contains("/FlateDecode", StringComparison.Ordinal);
            text.Append(raw, at, body - at);
            text.Append(flate ? Inflate(pdf.AsSpan(body, end - body).ToArray()) : raw[body..end]);
            at = end;
        }

        return text.Append(raw, at, raw.Length - at).ToString();
    }

    private static string Inflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(new MemoryStream(data), CompressionMode.Decompress))
        {
            zlib.CopyTo(output);
        }

        return Encoding.Latin1.GetString(output.ToArray());
    }
}
