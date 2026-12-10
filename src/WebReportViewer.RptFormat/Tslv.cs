namespace WebReportViewer.RptFormat;

/// <summary>One TSLV record: a tag, an optional schema number, and a data payload.</summary>
/// <param name="Tag">The record tag (16 bits).</param>
/// <param name="Schema">The schema number, or -1 when the record carries none.</param>
/// <param name="Data">The decoded payload (simple XOR removed).</param>
/// <param name="Offset">Where the record starts in the stream.</param>
/// <param name="HeaderLength">How many bytes the header takes, before the payload.</param>
public readonly record struct TslvRecord(int Tag, int Schema, byte[] Data, int Offset, int HeaderLength)
{
    /// <summary>True when the record carries a schema number.</summary>
    public bool HasSchema => Schema >= 0;

    /// <summary>Where the record ends: the start of the next record at the same level.</summary>
    public int End => Offset + HeaderLength + Data.Length;
}

/// <summary>One TSLV record together with the records nested inside its payload.</summary>
public sealed class TslvNode
{
    /// <summary>The record itself.</summary>
    public required TslvRecord Record { get; init; }

    /// <summary>Records parsed from the record's payload, empty when it holds none.</summary>
    public IReadOnlyList<TslvNode> Children { get; init; } = [];
}

/// <summary>
/// Reads TSLV (Tag-Schema-Length-Value) records, the serialization Crystal Reports uses
/// inside the Contents stream and the other definition streams.
/// </summary>
/// <remarks>
/// Two header bytes start every record. The first holds flags: bits 7-6 give the width of
/// the length field (0, 1, 2 or 4 bytes), bit 5 says a 2-byte schema follows, bit 2 says the
/// tag is a separate 2-byte field instead of being packed into the two header bytes. Numbers
/// are big-endian. Payload bytes are XORed with the low byte of the tag, at every nesting
/// level.
/// Established with the help of the open-source Majorsilence.Crystal project
/// (https://github.com/majorsilence/majorsilence.crystal); this is an independent implementation.
/// </remarks>
public static class Tslv
{
    /// <summary>Nesting deeper than this is treated as data, not records.</summary>
    public const int MaxDepth = 32;

    /// <summary>Reads every record of a decoded TSLV payload.</summary>
    public static IReadOnlyList<TslvRecord> Read(ReadOnlySpan<byte> payload)
    {
        var records = new List<TslvRecord>();
        int position = 0;
        while (TryReadOne(payload, position, out TslvRecord record, out int next, out bool truncated))
        {
            records.Add(record);
            position = next;
            if (truncated)
            {
                break;
            }
        }

        return records;
    }

    /// <summary>
    /// Reads a payload recursively into a tree. A record's data is treated as nested records
    /// when it parses as a chain that covers most of it; otherwise it is a leaf.
    /// </summary>
    public static IReadOnlyList<TslvNode> ReadTree(ReadOnlySpan<byte> payload) => ReadTree(payload, 0);

    private static IReadOnlyList<TslvNode> ReadTree(ReadOnlySpan<byte> payload, int depth)
    {
        var nodes = new List<TslvNode>();
        int position = 0;
        while (TryReadOne(payload, position, out TslvRecord record, out int next, out bool truncated))
        {
            IReadOnlyList<TslvNode> children = depth < MaxDepth && TryReadNested(record.Data, out IReadOnlyList<TslvRecord> nested)
                ? ReadTreeOf(nested, depth + 1)
                : [];
            nodes.Add(new TslvNode { Record = record, Children = children });
            position = next;
            if (truncated)
            {
                break;
            }
        }

        return nodes;
    }

    private static IReadOnlyList<TslvNode> ReadTreeOf(IReadOnlyList<TslvRecord> records, int depth)
    {
        // The records were already read; only their payloads are parsed further.
        var nodes = new List<TslvNode>(records.Count);
        foreach (TslvRecord record in records)
        {
            IReadOnlyList<TslvNode> children = depth < MaxDepth && TryReadNested(record.Data, out IReadOnlyList<TslvRecord> nested)
                ? ReadTreeOf(nested, depth + 1)
                : [];
            nodes.Add(new TslvNode { Record = record, Children = children });
        }

        return nodes;
    }

    /// <summary>
    /// Decides whether a record payload is itself a TSLV record sequence: at least one
    /// complete record, no truncation, some real data (not just empty headers), and at most
    /// a short tail left over. A run of zeros parses as endless empty records but carries no
    /// data, so it is rejected. Records commonly end with a few scalar bytes after their
    /// nested content, so a tail of up to 64 bytes is tolerated.
    /// </summary>
    public static bool TryReadNested(ReadOnlySpan<byte> data, out IReadOnlyList<TslvRecord> records)
    {
        var parsed = new List<TslvRecord>();
        int position = 0;
        long covered = 0;
        while (position + 2 <= data.Length)
        {
            bool has = TryReadOne(data, position, out TslvRecord record, out int next, out bool truncated);
            if (!has || truncated)
            {
                break;
            }

            parsed.Add(record);
            covered += record.Data.Length;
            position = next;
        }

        // Reject a chain that leaves most of the payload unexplained: that is scalar data
        // which merely happened to parse. Empty padding records are dropped from the result.
        bool accepted = parsed.Count > 0 && covered > 0 && data.Length - position <= 64;
        records = accepted ? parsed.Where(r => r.Tag != 0 || r.Data.Length > 0).ToList() : [];
        return accepted;
    }

    /// <summary>Reads the one complete record that starts at <paramref name="position"/>.</summary>
    /// <returns>False when no complete record starts there.</returns>
    internal static bool TryReadAt(ReadOnlySpan<byte> payload, int position, out TslvRecord record, out int next) =>
        TryReadOne(payload, position, out record, out next, out bool truncated) && !truncated;

    private static bool TryReadOne(ReadOnlySpan<byte> payload, int position, out TslvRecord record, out int next, out bool truncated)
    {
        record = default;
        next = position;
        truncated = false;
        if (position + 2 > payload.Length)
        {
            return false;
        }

        byte n2 = payload[position];
        byte n3 = payload[position + 1];
        int cursor = position + 2;

        int tag;
        if ((n2 & 0x04) != 0)
        {
            if (cursor + 2 > payload.Length)
            {
                return false;
            }

            tag = (payload[cursor] << 8) | payload[cursor + 1];
            cursor += 2;
        }
        else
        {
            tag = ((n2 & 0x03) << 8) | n3;
        }

        int schema = -1;
        if ((n2 & 0x20) != 0)
        {
            if (cursor + 2 > payload.Length)
            {
                return false;
            }

            schema = (payload[cursor] << 8) | payload[cursor + 1];
            cursor += 2;
        }

        int sizeLength = ((n2 >> 6) & 0x03) switch { 3 => 4, 2 => 2, 1 => 1, _ => 0 };
        long size = 0;
        if (sizeLength > 0)
        {
            if (cursor + sizeLength > payload.Length)
            {
                return false;
            }

            for (int i = 0; i < sizeLength; i++)
            {
                size = (size << 8) | payload[cursor + i];
            }

            cursor += sizeLength;
        }

        // A record may claim more bytes than are left (truncated stream): keep what is there.
        truncated = size > payload.Length - cursor;
        int available = truncated ? payload.Length - cursor : (int)size;
        byte xor = (byte)(tag & 0xFF);
        var data = new byte[available];
        for (int i = 0; i < available; i++)
        {
            data[i] = (byte)(payload[cursor + i] ^ xor);
        }

        record = new TslvRecord(tag, schema, data, position, cursor - position);
        next = cursor + available;
        return true;
    }
}
