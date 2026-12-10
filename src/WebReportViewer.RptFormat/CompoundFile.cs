using System.Buffers.Binary;

namespace WebReportViewer.RptFormat;

/// <summary>The kind of an entry in a compound file's directory.</summary>
public enum CompoundEntryType
{
    /// <summary>Not used.</summary>
    Unknown = 0,

    /// <summary>A storage: a folder that holds other entries.</summary>
    Storage = 1,

    /// <summary>A stream: a named sequence of bytes.</summary>
    Stream = 2,

    /// <summary>The root storage of the file.</summary>
    Root = 5,
}

/// <summary>One stream or storage in a compound file.</summary>
public sealed class CompoundFileEntry
{
    /// <summary>The entry's own name.</summary>
    public required string Name { get; init; }

    /// <summary>The path from the root, with "/" separators and no leading slash. Empty for the root.</summary>
    public required string Path { get; init; }

    /// <summary>The kind of entry.</summary>
    public required CompoundEntryType Type { get; init; }

    /// <summary>The stream length in bytes (0 for storages).</summary>
    public long Size { get; init; }

    internal uint StartSector { get; init; }

    /// <inheritdoc />
    public override string ToString() =>
        $"{Type,-7} {Size,14:N0}  {(Path.Length == 0 ? "/" : CompoundFile.EscapeName(Path))}";
}

/// <summary>
/// Reads the OLE2 / Microsoft Compound File Binary container (MS-CFB) that Crystal Reports
/// files are stored in. It gives access to the named streams inside; interpreting their
/// content is the job of the layers above.
/// </summary>
public sealed class CompoundFile : IDisposable
{
    private static readonly byte[] Signature = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    // Special sector numbers (MS-CFB 2.1).
    private const uint MaxRegularSector = 0xFFFFFFFA;
    private const uint EndOfChain = 0xFFFFFFFE;

    private readonly FileStream _file;
    private readonly int _sectorSize;
    private readonly int _miniSectorSize;
    private readonly uint _miniStreamCutoff;
    private readonly uint[] _fat;
    private readonly uint[] _miniFat;
    private readonly byte[]? _miniStream;
    private readonly List<CompoundFileEntry> _entries = [];
    private readonly Dictionary<string, CompoundFileEntry> _byPath = new(StringComparer.OrdinalIgnoreCase);

    private CompoundFile(FileStream file, int sectorSize, int miniSectorSize, uint miniStreamCutoff,
        uint[] fat, uint[] miniFat, byte[]? miniStream, int majorVersion)
    {
        _file = file;
        _sectorSize = sectorSize;
        _miniSectorSize = miniSectorSize;
        _miniStreamCutoff = miniStreamCutoff;
        _fat = fat;
        _miniFat = miniFat;
        _miniStream = miniStream;
        MajorVersion = majorVersion;
    }

    /// <summary>The compound file version: 3 (512-byte sectors) or 4 (4096-byte sectors).</summary>
    public int MajorVersion { get; }

    /// <summary>Every stream and storage, ordered by path, including the root entry ("/").</summary>
    public IReadOnlyList<CompoundFileEntry> Entries => _entries;

    /// <summary>Opens a compound file.</summary>
    /// <exception cref="InvalidDataException">The file is not a valid compound file.</exception>
    public static CompoundFile Open(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            return Read(file);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Finds a stream by full path, name, or unique prefix of the name (Crystal appends
    /// non-printable bytes to stream names, so prefixes are the practical way to address them).
    /// </summary>
    public CompoundFileEntry? Find(string pathOrName)
    {
        if (_byPath.TryGetValue(pathOrName, out CompoundFileEntry? exact))
        {
            return exact;
        }

        IEnumerable<CompoundFileEntry> streams = _entries.Where(e => e.Type == CompoundEntryType.Stream);
        static string Normalize(string name) => new(name.Where(c => !char.IsControl(c) && c != '\uFFFD').ToArray());
        string wanted = Normalize(pathOrName);
        List<CompoundFileEntry> byName = streams
            .Where(e => string.Equals(Normalize(e.Name), wanted, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byName.Count == 1)
        {
            return byName[0];
        }

        List<CompoundFileEntry> byPrefix = streams
            .Where(e => Normalize(e.Name).StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return byPrefix.Count == 1 ? byPrefix[0] : null;
    }

    /// <summary>Makes a stream name printable: control characters become \xNN.</summary>
    public static string EscapeName(string name)
    {
        var text = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsControl(c) || c == '\uFFFD')
            {
                text.Append("\\x").Append(((int)c).ToString("x2"));
            }
            else
            {
                text.Append(c);
            }
        }

        return text.ToString();
    }

    /// <summary>Reads a stream completely.</summary>
    /// <exception cref="InvalidDataException">The stream's sector chain is corrupt.</exception>
    public byte[] ReadStream(CompoundFileEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Type != CompoundEntryType.Stream)
        {
            throw new ArgumentException($"'{entry.Path}' is a {entry.Type}, not a stream.", nameof(entry));
        }

        if (entry.Size == 0)
        {
            return [];
        }

        if (entry.Size < _miniStreamCutoff && _miniStream is not null)
        {
            return ReadMiniStream(entry);
        }

        var data = new byte[entry.Size];
        int written = 0;
        foreach (uint sector in Chain(entry.StartSector, _fat))
        {
            if (written >= data.Length)
            {
                break;
            }

            ReadSector(sector, data.AsSpan(written, (int)Math.Min(_sectorSize, data.Length - written)));
            written += _sectorSize;
        }

        if (written < data.Length)
        {
            throw new InvalidDataException($"Stream '{entry.Path}' claims {data.Length} bytes but its sector chain ends after {written}.");
        }

        return data;
    }

    /// <inheritdoc />
    public void Dispose() => _file.Dispose();

    private byte[] ReadMiniStream(CompoundFileEntry entry)
    {
        var data = new byte[entry.Size];
        int written = 0;
        foreach (uint miniSector in Chain(entry.StartSector, _miniFat))
        {
            if (written >= data.Length)
            {
                break;
            }

            int offset = (int)miniSector * _miniSectorSize;
            if (offset + _miniSectorSize > _miniStream!.Length)
            {
                throw new InvalidDataException($"Mini sector {miniSector} for '{entry.Path}' is outside the mini stream.");
            }

            Array.Copy(_miniStream, offset, data, written, Math.Min(_miniSectorSize, data.Length - written));
            written += _miniSectorSize;
        }

        if (written < data.Length)
        {
            throw new InvalidDataException($"Stream '{entry.Path}' claims {data.Length} bytes but its mini sector chain ends after {written}.");
        }

        return data;
    }

    private static CompoundFile Read(FileStream file)
    {
        Span<byte> header = stackalloc byte[512];
        file.ReadExactly(header);
        if (!header[..8].SequenceEqual(Signature))
        {
            throw new InvalidDataException("Not a compound file: the signature is missing.");
        }

        if (BinaryPrimitives.ReadUInt16LittleEndian(header[0x1C..]) != 0xFFFE)
        {
            throw new InvalidDataException("Not a compound file: unsupported byte order.");
        }

        int majorVersion = BinaryPrimitives.ReadUInt16LittleEndian(header[0x1A..]);
        int sectorShift = BinaryPrimitives.ReadUInt16LittleEndian(header[0x1E..]);
        int miniSectorShift = BinaryPrimitives.ReadUInt16LittleEndian(header[0x20..]);
        if (majorVersion is not (3 or 4) || sectorShift is < 7 or > 20 || miniSectorShift is < 2 or > 10)
        {
            throw new InvalidDataException($"Not a compound file: unsupported version {majorVersion} or sector sizes.");
        }

        int sectorSize = 1 << sectorShift;
        uint firstDirectorySector = BinaryPrimitives.ReadUInt32LittleEndian(header[0x30..]);
        uint miniStreamCutoff = BinaryPrimitives.ReadUInt32LittleEndian(header[0x38..]);
        uint firstMiniFatSector = BinaryPrimitives.ReadUInt32LittleEndian(header[0x3C..]);
        uint miniFatSectorCount = BinaryPrimitives.ReadUInt32LittleEndian(header[0x40..]);
        uint firstDifatSector = BinaryPrimitives.ReadUInt32LittleEndian(header[0x44..]);
        uint difatSectorCount = BinaryPrimitives.ReadUInt32LittleEndian(header[0x48..]);

        long fileLength = file.Length;
        void ReadSectorRaw(uint sector, Span<byte> destination)
        {
            if (sector > MaxRegularSector)
            {
                throw new InvalidDataException($"Invalid sector number {sector}.");
            }

            long offset = (long)(sector + 1) * sectorSize;
            if (offset + destination.Length > fileLength)
            {
                throw new InvalidDataException($"Sector {sector} lies outside the file.");
            }

            file.Position = offset;
            file.ReadExactly(destination);
        }

        // FAT sector locations: the header holds the first 109, further ones live in DIFAT sectors.
        var fatSectors = new List<uint>();
        for (int i = 0; i < 109; i++)
        {
            uint value = BinaryPrimitives.ReadUInt32LittleEndian(header[(0x4C + i * 4)..]);
            if (value <= MaxRegularSector)
            {
                fatSectors.Add(value);
            }
        }

        Span<byte> buffer = new byte[Math.Max(sectorSize, 128)];
        if (firstDifatSector <= MaxRegularSector)
        {
            uint difat = firstDifatSector;
            int entriesPerDifat = sectorSize / 4 - 1;
            for (uint n = 0; n < difatSectorCount && difat <= MaxRegularSector; n++)
            {
                ReadSectorRaw(difat, buffer[..sectorSize]);
                for (int i = 0; i < entriesPerDifat; i++)
                {
                    uint value = BinaryPrimitives.ReadUInt32LittleEndian(buffer[(i * 4)..]);
                    if (value <= MaxRegularSector)
                    {
                        fatSectors.Add(value);
                    }
                }

                difat = BinaryPrimitives.ReadUInt32LittleEndian(buffer[(entriesPerDifat * 4)..]);
            }
        }

        var fat = new uint[fatSectors.Count * (sectorSize / 4)];
        for (int i = 0; i < fatSectors.Count; i++)
        {
            ReadSectorRaw(fatSectors[i], buffer[..sectorSize]);
            for (int j = 0; j < sectorSize / 4; j++)
            {
                fat[i * (sectorSize / 4) + j] = BinaryPrimitives.ReadUInt32LittleEndian(buffer[(j * 4)..]);
            }
        }

        // Directory: 128-byte entries chained through the FAT.
        using var directory = new MemoryStream();
        foreach (uint sector in Chain(firstDirectorySector, fat))
        {
            ReadSectorRaw(sector, buffer[..sectorSize]);
            directory.Write(buffer[..sectorSize]);
        }

        directory.Position = 0;
        byte[] directoryBytes = directory.ToArray();
        int entryCount = directoryBytes.Length / 128;
        var dirEntries = new DirectoryEntry[entryCount];
        for (int i = 0; i < entryCount; i++)
        {
            dirEntries[i] = DirectoryEntry.Parse(directoryBytes.AsSpan(i * 128, 128), majorVersion);
        }

        // Mini stream: the root entry's own stream.
        byte[]? miniStream = null;
        uint[] miniFat = [];
        DirectoryEntry root = dirEntries.Length > 0 ? dirEntries[0] : throw new InvalidDataException("The compound file has no root entry.");
        if (root.Type != CompoundEntryType.Root)
        {
            throw new InvalidDataException("The first directory entry is not the root storage.");
        }

        if (root.StartSector <= MaxRegularSector && root.Size > 0)
        {
            miniStream = new byte[root.Size];
            int written = 0;
            foreach (uint sector in Chain(root.StartSector, fat))
            {
                if (written >= miniStream.Length)
                {
                    break;
                }

                ReadSectorRaw(sector, buffer[..sectorSize]);
                int count = Math.Min(sectorSize, miniStream.Length - written);
                buffer[..count].CopyTo(miniStream.AsSpan(written));
                written += count;
            }
        }

        if (firstMiniFatSector <= MaxRegularSector && miniFatSectorCount > 0)
        {
            var miniFatData = new List<uint>();
            foreach (uint sector in Chain(firstMiniFatSector, fat))
            {
                ReadSectorRaw(sector, buffer[..sectorSize]);
                for (int i = 0; i < sectorSize / 4; i++)
                {
                    miniFatData.Add(BinaryPrimitives.ReadUInt32LittleEndian(buffer[(i * 4)..]));
                }
            }

            miniFat = miniFatData.ToArray();
        }

        var compound = new CompoundFile(file, sectorSize, 1 << miniSectorShift, miniStreamCutoff, fat, miniFat, miniStream, majorVersion);
        compound.BuildEntries(dirEntries);
        return compound;
    }

    private void BuildEntries(DirectoryEntry[] entries)
    {
        _entries.Add(new CompoundFileEntry { Name = "Root Entry", Path = "", Type = CompoundEntryType.Root, Size = 0 });
        if (entries.Length == 0)
        {
            return;
        }

        var seen = new HashSet<uint>();
        Walk(entries[0].Child, "", entries, seen);
        _entries.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
        foreach (CompoundFileEntry entry in _entries)
        {
            _byPath[entry.Path] = entry;
        }
    }

    private void Walk(uint firstId, string parentPath, DirectoryEntry[] entries, HashSet<uint> seen)
    {
        var pending = new Stack<uint>();
        pending.Push(firstId);
        while (pending.Count > 0)
        {
            uint id = pending.Pop();
            if (id > MaxRegularSector || id >= entries.Length || !seen.Add(id))
            {
                continue;
            }

            DirectoryEntry entry = entries[id];
            string path = parentPath + entry.Name;
            if (entry.Type == CompoundEntryType.Storage)
            {
                _entries.Add(new CompoundFileEntry { Name = entry.Name, Path = path + "/", Type = CompoundEntryType.Storage, Size = 0 });
                Walk(entry.Child, path + "/", entries, seen);
            }
            else if (entry.Type == CompoundEntryType.Stream)
            {
                _entries.Add(new CompoundFileEntry
                {
                    Name = entry.Name,
                    Path = path,
                    Type = CompoundEntryType.Stream,
                    Size = entry.Size,
                    StartSector = entry.StartSector,
                });
            }

            if (entry.Left <= MaxRegularSector)
            {
                pending.Push(entry.Left);
            }

            if (entry.Right <= MaxRegularSector)
            {
                pending.Push(entry.Right);
            }
        }
    }

    private void ReadSector(uint sector, Span<byte> destination)
    {
        long offset = (long)(sector + 1) * _sectorSize;
        if (offset + destination.Length > _file.Length)
        {
            throw new InvalidDataException($"Sector {sector} lies outside the file.");
        }

        _file.Position = offset;
        _file.ReadExactly(destination);
    }

    /// <summary>Follows a sector chain, guarding against loops and runaway chains.</summary>
    private static IEnumerable<uint> Chain(uint start, uint[] table)
    {
        uint sector = start;
        int guard = table.Length + 1;
        while (sector <= MaxRegularSector)
        {
            if (--guard < 0)
            {
                throw new InvalidDataException("Sector chain contains a loop.");
            }

            if (sector >= table.Length)
            {
                throw new InvalidDataException($"Sector chain references sector {sector}, outside the table.");
            }

            yield return sector;
            sector = table[sector];
            if (sector == EndOfChain)
            {
                yield break;
            }
        }
    }

    private readonly record struct DirectoryEntry(
        string Name, CompoundEntryType Type, uint Left, uint Right, uint Child, uint StartSector, long Size)
    {
        public static DirectoryEntry Parse(ReadOnlySpan<byte> raw, int majorVersion)
        {
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(raw[64..]);
            string name = nameLength >= 2
                ? System.Text.Encoding.Unicode.GetString(raw[..(nameLength - 2)])
                : "";
            var type = (CompoundEntryType)raw[66];
            uint left = BinaryPrimitives.ReadUInt32LittleEndian(raw[68..]);
            uint right = BinaryPrimitives.ReadUInt32LittleEndian(raw[72..]);
            uint child = BinaryPrimitives.ReadUInt32LittleEndian(raw[76..]);
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(raw[116..]);
            long size = majorVersion == 3
                ? BinaryPrimitives.ReadUInt32LittleEndian(raw[120..])
                : (long)BinaryPrimitives.ReadUInt64LittleEndian(raw[120..]);
            return new DirectoryEntry(name, type, left, right, child, start, size);
        }
    }
}
