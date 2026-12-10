using System.IO.Compression;
using System.Text;

namespace WebReportViewer.RptInspect;

/// <summary>Measurements that help identify how a stream is encoded.</summary>
internal static class Analysis
{
    private const long InflateCap = 64 * 1024 * 1024;

    public static void Report(string name, byte[] data)
    {
        Console.WriteLine($"stream    {name}");
        Console.WriteLine($"length    {data.Length:N0}");
        Console.WriteLine($"head      {Convert.ToHexString(data.AsSpan(0, Math.Min(24, data.Length)))}");
        Console.WriteLine($"entropy   {Entropy(data):F3} bits/byte   (8.0 = indistinguishable from random)");

        int[] frequency = new int[256];
        foreach (byte b in data)
        {
            frequency[b]++;
        }

        string top = string.Join("  ", Enumerable.Range(0, 256)
            .OrderByDescending(b => frequency[b])
            .Take(8)
            .Select(b => $"{b:x2}:{100.0 * frequency[b] / data.Length:F1}%"));
        Console.WriteLine($"top bytes {top}");
        Console.WriteLine($"zero byte {100.0 * frequency[0] / data.Length:F1}%");

        int sample = Math.Min(data.Length, 1 << 20);
        var windows = new HashSet<uint>();
        for (int i = 0; i + 4 <= sample; i++)
        {
            windows.Add(BitConverter.ToUInt32(data, i));
        }

        Console.WriteLine($"4-byte repeats in first {sample:N0} bytes: {100.0 * windows.Count / Math.Max(1, sample - 3):F1}% distinct (100% = no repetition)");

        // zlib streams (RFC 1950): CMF 0x78, (CMF*256+FLG) % 31 == 0, no preset dictionary.
        int candidates = 0;
        for (int i = 0; i < data.Length - 2; i++)
        {
            if (data[i] != 0x78 || (data[i + 1] & 0x20) != 0 || ((data[i] << 8) | data[i + 1]) % 31 != 0)
            {
                continue;
            }

            byte[]? inflated = TryInflateZlib(data, i, (int)Math.Min(InflateCap, int.MaxValue));
            if (inflated is { Length: > 64 })
            {
                candidates++;
                Console.WriteLine($"zlib at {i:x8}: {inflated.Length:N0} bytes  \u2192 {Preview(inflated)}");
                i += 2;
            }
        }

        for (int i = 0; i < data.Length - 3; i++)
        {
            if (data[i] == 0x1F && data[i + 1] == 0x8B && data[i + 2] == 0x08)
            {
                byte[]? inflated = TryInflateGzip(data, i, (int)Math.Min(InflateCap, int.MaxValue));
                if (inflated is { Length: > 64 })
                {
                    candidates++;
                    Console.WriteLine($"gzip at {i:x8}: {inflated.Length:N0} bytes  \u2192 {Preview(inflated)}");
                }
            }
        }

        if (candidates == 0)
        {
            Console.WriteLine("no zlib or gzip stream found");
        }

        foreach (int offset in new[] { 0, 16 })
        {
            if (offset >= data.Length)
            {
                continue;
            }

            byte[]? raw = TryInflateRaw(data, offset, 1 << 20);
            if (raw is { Length: > 64 })
            {
                Console.WriteLine($"raw deflate at {offset:x8}: {raw.Length:N0} bytes  \u2192 {Preview(raw)}");
            }
        }
    }

    public static double Entropy(byte[] data)
    {
        if (data.Length == 0)
        {
            return 0;
        }

        int[] frequency = new int[256];
        foreach (byte b in data)
        {
            frequency[b]++;
        }

        double entropy = 0;
        foreach (int count in frequency)
        {
            if (count > 0)
            {
                double p = (double)count / data.Length;
                entropy -= p * Math.Log2(p);
            }
        }

        return entropy;
    }

    public static byte[]? TryInflateZlib(byte[] data, int offset, int cap)
    {
        if (offset + 2 > data.Length || data[offset] != 0x78 || (data[offset + 1] & 0x20) != 0 ||
            ((data[offset] << 8) | data[offset + 1]) % 31 != 0)
        {
            return null;
        }

        // DeflateStream reads the raw deflate payload; the 2-byte zlib header is skipped.
        return Inflate(() => new DeflateStream(new MemoryStream(data, offset + 2, data.Length - offset - 2), CompressionMode.Decompress), cap);
    }

    public static byte[]? TryInflateRaw(byte[] data, int offset, int cap) =>
        Inflate(() => new DeflateStream(new MemoryStream(data, offset, data.Length - offset), CompressionMode.Decompress), cap);

    public static byte[]? TryInflateGzip(byte[] data, int offset, int cap) =>
        Inflate(() => new GZipStream(new MemoryStream(data, offset, data.Length - offset), CompressionMode.Decompress), cap);

    private static byte[]? Inflate(Func<Stream> open, int cap)
    {
        try
        {
            using Stream source = open();
            using var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                if (output.Length > cap)
                {
                    return null;
                }
            }

            return output.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            return null;
        }
    }

    private static string Preview(byte[] data)
    {
        var text = new StringBuilder();
        foreach (byte b in data.AsSpan(0, Math.Min(100, data.Length)))
        {
            text.Append(b is >= 0x20 and <= 0x7E ? (char)b : '.');
        }

        return text.ToString();
    }
}
