using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;

namespace WebReportViewer.RptFormat;

/// <summary>
/// Finds the installed TrueType font for a report's face name and style. Font folders are
/// indexed once, from the name table of each font file: the OS's font folders, plus any
/// listed in the <c>RPT_FONTS</c> environment variable (separated by the path separator).
/// </summary>
internal static class FontLibrary
{
    private static readonly Lazy<Dictionary<string, List<Face>>> Index = new(BuildIndex);
    private static readonly ConcurrentDictionary<(string Path, int Index), TrueTypeFont?> Loaded = new();

    /// <summary>
    /// The font for a face and style, or null when the face is not installed or its license
    /// does not allow embedding. A style the family lacks falls back to its regular face.
    /// </summary>
    public static TrueTypeFont? Find(string? face, bool bold, bool italic)
    {
        if (string.IsNullOrWhiteSpace(face))
        {
            return null;
        }

        // Windows' own aliases, and its fallback for a face that is not installed, which
        // Crystal reports as Microsoft Sans Serif.
        string key = face.Trim().ToUpperInvariant();
        key = Substitutes.GetValueOrDefault(key, key);
        if (!Index.Value.TryGetValue(key, out List<Face>? faces)
            && !Index.Value.TryGetValue("MICROSOFT SANS SERIF", out faces))
        {
            return null;
        }

        Face? best = faces.FirstOrDefault(f => f.Bold == bold && f.Italic == italic)
            ?? faces.FirstOrDefault(f => f.Bold == bold && !f.Italic)
            ?? faces.FirstOrDefault(f => !f.Bold && !f.Italic)
            ?? faces[0];
        TrueTypeFont? font = Loaded.GetOrAdd((best.Path, best.Index), key =>
        {
            try
            {
                IReadOnlyList<TrueTypeFont> all = TrueTypeFont.Load(key.Path);
                return key.Index < all.Count ? all[key.Index] : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return null;
            }
        });
        return font is { CanEmbed: true } ? font : null;
    }

    private static readonly Dictionary<string, string> Substitutes = new(StringComparer.Ordinal)
    {
        ["MS SHELL DLG"] = "MICROSOFT SANS SERIF",
        ["MS SHELL DLG 2"] = "TAHOMA",
        ["MS SANS SERIF"] = "MICROSOFT SANS SERIF",
        ["HELV"] = "MICROSOFT SANS SERIF",
        ["HELVETICA"] = "ARIAL",
        ["TIMES"] = "TIMES NEW ROMAN",
        ["COURIER"] = "COURIER NEW",
    };

    private sealed record Face(string Path, int Index, string Family, bool Bold, bool Italic);

    private static Dictionary<string, List<Face>> BuildIndex()
    {
        var index = new Dictionary<string, List<Face>>(StringComparer.Ordinal);
        foreach (string directory in Directories().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            IEnumerable<string> files;
            try
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string file in files)
            {
                string extension = Path.GetExtension(file).ToLowerInvariant();
                if (extension is not (".ttf" or ".ttc" or ".otf"))
                {
                    continue;
                }

                foreach (Face face in ReadFaces(file))
                {
                    string key = face.Family.ToUpperInvariant();
                    if (!index.TryGetValue(key, out List<Face>? list))
                    {
                        index[key] = list = [];
                    }

                    list.Add(face);
                }
            }
        }

        return index;
    }

    private static IEnumerable<string> Directories()
    {
        string? custom = Environment.GetEnvironmentVariable("RPT_FONTS");
        if (!string.IsNullOrWhiteSpace(custom))
        {
            foreach (string directory in custom.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                yield return directory;
            }
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return "/Library/Fonts";
            yield return "/System/Library/Fonts";
            yield return Path.Combine(home, "Library", "Fonts");
        }
        else
        {
            yield return "/usr/share/fonts";
            yield return "/usr/local/share/fonts";
            yield return Path.Combine(home, ".fonts");
            yield return Path.Combine(home, ".local", "share", "fonts");
        }
    }

    /// <summary>The faces in a font file, read from just its table directories and name tables.</summary>
    private static List<Face> ReadFaces(string path)
    {
        var faces = new List<Face>();
        try
        {
            using FileStream stream = File.OpenRead(path);
            byte[] header = Read(stream, 0, 12);
            var offsets = new List<long>();
            if (header.AsSpan(0, 4).SequenceEqual("ttcf"u8))
            {
                int count = (int)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
                byte[] table = Read(stream, 12, 4 * Math.Min(count, 64));
                for (int i = 0; i < table.Length / 4; i++)
                {
                    offsets.Add(BinaryPrimitives.ReadUInt32BigEndian(table.AsSpan(4 * i)));
                }
            }
            else
            {
                offsets.Add(0);
            }

            for (int i = 0; i < offsets.Count; i++)
            {
                byte[] directory = Read(stream, offsets[i], 12);
                int tables = BinaryPrimitives.ReadUInt16BigEndian(directory.AsSpan(4));
                byte[] entries = Read(stream, offsets[i] + 12, 16 * tables);
                (long Offset, int Length) name = default, os2 = default;
                bool glyf = false;
                for (int t = 0; t < tables; t++)
                {
                    string tag = Encoding.ASCII.GetString(entries, 16 * t, 4);
                    long offset = BinaryPrimitives.ReadUInt32BigEndian(entries.AsSpan(16 * t + 8));
                    int length = (int)BinaryPrimitives.ReadUInt32BigEndian(entries.AsSpan(16 * t + 12));
                    switch (tag)
                    {
                        case "name": name = (offset, length); break;
                        case "OS/2": os2 = (offset, length); break;
                        case "glyf": glyf = true; break;
                    }
                }

                if (!glyf || name.Length == 0 || name.Length > 4_000_000)
                {
                    continue; // CFF outlines are not embedded as TrueType
                }

                (string family, string subfamily) = FamilyNames(Read(stream, name.Offset, name.Length));
                int selection = os2.Length >= 64 ? BinaryPrimitives.ReadUInt16BigEndian(Read(stream, os2.Offset + 62, 2)) : 0;
                bool bold = (selection & 0x20) != 0 || subfamily.Contains("Bold", StringComparison.OrdinalIgnoreCase);
                bool italic = (selection & 0x01) != 0 || subfamily.Contains("Italic", StringComparison.OrdinalIgnoreCase)
                    || subfamily.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
                if (family.Length > 0)
                {
                    faces.Add(new Face(path, i, family, bold, italic));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or EndOfStreamException)
        {
            // An unreadable or damaged font file is skipped.
        }

        return faces;
    }

    private static (string Family, string Subfamily) FamilyNames(byte[] name)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(2));
        int strings = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(4));
        string? family = null, subfamily = null;
        for (int i = 0; i < count && 6 + 12 * i + 12 <= name.Length; i++)
        {
            int record = 6 + 12 * i;
            int platform = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(record));
            int language = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(record + 4));
            int id = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(record + 6));
            int length = BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(record + 8));
            int offset = strings + BinaryPrimitives.ReadUInt16BigEndian(name.AsSpan(record + 10));
            if (id is not (1 or 2) || platform != 3 || offset + length > name.Length)
            {
                continue;
            }

            // The Windows (GDI) family name, as Crystal stores it: US English when there is one.
            string value = Encoding.BigEndianUnicode.GetString(name, offset, length);
            if (id == 1 && (family is null || language == 0x0409))
            {
                family = value;
            }
            else if (id == 2 && (subfamily is null || language == 0x0409))
            {
                subfamily = value;
            }
        }

        return (family ?? "", subfamily ?? "");
    }

    private static byte[] Read(FileStream stream, long offset, int length)
    {
        var buffer = new byte[length];
        stream.Position = offset;
        stream.ReadExactly(buffer);
        return buffer;
    }
}
