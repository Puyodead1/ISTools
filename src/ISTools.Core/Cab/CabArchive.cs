using System.Text;
using System.Text.RegularExpressions;
using ISTools.Core.IO;

namespace ISTools.Core.Cab;

[Flags]
public enum CabFileFlags : ushort
{
    None = 0,
    Split = 1,
    Obfuscated = 2,
    Compressed = 4,
    Invalid = 8,
}

public sealed class CabFile
{
    public int Index { get; init; }
    public string Name { get; init; } = "";
    public uint NameOffset { get; init; }
    public int DirectoryIndex { get; init; }
    public string Directory { get; init; } = "";
    public CabFileFlags Flags { get; init; }
    public ulong ExpandedSize { get; init; }
    public ulong CompressedSize { get; init; }
    public ulong DataOffset { get; init; }
    public byte[] Md5 { get; init; } = [];
    public int Volume { get; init; }
    public uint LinkPrevious { get; init; }
    public uint LinkNext { get; init; }
    public byte LinkFlags { get; init; }

    public bool HasData => !Flags.HasFlag(CabFileFlags.Invalid) && NameOffset != 0 && DataOffset != 0;

    /// <summary>
    /// An invalid entry with no name. InstallShield emits these for directories that contain no files;
    /// extractors that skip them silently drop those empty folders.
    /// </summary>
    public bool IsDirectoryPlaceholder => Flags.HasFlag(CabFileFlags.Invalid) && NameOffset == 0;

    /// <summary>Path exactly as stored in the header, with InstallShield's backslash separators.</summary>
    public string StoredPath => Directory.Length == 0 ? Name : $"{Directory}\\{Name}";
}

/// <param name="TargetDirectory">
/// Where the group installs, e.g. <c>&lt;TARGETDIR&gt;\bin</c> or <c>&lt;WINDIR&gt;\Fonts</c>. Stored paths of the group's
/// files are relative to it. Null when the cabinet version's descriptor layout is not known.
/// </param>
public sealed record CabFileGroup(string Name, int FirstFile, int LastFile, string? TargetDirectory = null);

public sealed record CabComponent(string Name, IReadOnlyList<string> FileGroups);

/// <summary>Reader for InstallShield cabinets (the "ISc(" format: data1.hdr + data1.cab, data2.cab, ...).</summary>
public sealed class CabArchive
{
    const uint Signature = 0x28635349;
    const int CommonHeaderSize = 20;
    const int MaxListHeads = 71;

    readonly byte[] _header;
    readonly int _descriptor;

    CabArchive(string directory, string prefix, string headerPath, byte[] header, Encoding nameEncoding)
    {
        HeaderPath = headerPath;
        BaseDirectory = directory;
        Prefix = prefix;
        _header = header;
        NameEncoding = nameEncoding;

        var r = new ByteReader(header);
        if (r.U32() != Signature)
            throw new InvalidDataException("Not an InstallShield cabinet (missing ISc( signature).");
        Version = r.U32();
        r.U32(); // volume info
        _descriptor = (int)r.U32();
        MajorVersion = ComputeMajorVersion(Version);

        var d = new ByteReader(header, _descriptor + 0x0C);
        FileTableOffset = d.U32();
        d.Position = _descriptor + 0x1C;
        int directoryCount = (int)d.U32();
        d.Position = _descriptor + 0x28;
        int fileCount = (int)d.U32();
        FileTableOffset2 = d.U32();

        var fileTable = new ByteReader(header, _descriptor + (int)FileTableOffset);
        var tableEntries = new uint[directoryCount + (IsV5 ? fileCount : 0)];
        for (int i = 0; i < tableEntries.Length; i++)
            tableEntries[i] = fileTable.U32();

        var directories = new List<string>(directoryCount);
        for (int i = 0; i < directoryCount; i++)
            directories.Add(ReadString(_descriptor + (int)FileTableOffset + (int)tableEntries[i]));
        Directories = directories;

        var files = new List<CabFile>(fileCount);
        for (int i = 0; i < fileCount; i++)
            files.Add(ReadFileDescriptor(i, tableEntries, directories));
        Files = files;

        FileGroups = ReadLists(0x3E).Select(ReadFileGroup).ToList();
        Components = ReadLists(0x3E + MaxListHeads * 4).Select(ReadComponent).ToList();
    }

    /// <summary>The file the descriptors were read from (data1.hdr, or data1.cab for sets without a .hdr).</summary>
    public string HeaderPath { get; }
    public string BaseDirectory { get; }
    public string Prefix { get; }
    public uint Version { get; }
    public int MajorVersion { get; }
    public uint FileTableOffset { get; }
    public uint FileTableOffset2 { get; }
    public Encoding NameEncoding { get; }
    public IReadOnlyList<string> Directories { get; }
    public IReadOnlyList<CabFile> Files { get; }
    public IReadOnlyList<CabFileGroup> FileGroups { get; }
    public IReadOnlyList<CabComponent> Components { get; }

    bool IsV5 => MajorVersion <= 5;

    internal byte[] HeaderBytes => _header;

    /// <summary>Position of a v6+ file descriptor (0x57 bytes) within <see cref="HeaderBytes"/>.</summary>
    internal int FileDescriptorOffset(int index) =>
        IsV5 ? throw new NotSupportedException("IS5 descriptors have a different layout.")
             : _descriptor + (int)FileTableOffset + (int)FileTableOffset2 + index * FileDescriptorSize;

    internal const int FileDescriptorSize = 0x57;

    /// <summary>
    /// Opens a cabinet set from any of its files (data1.hdr, data1.cab, data2.cab, ...).
    /// Headers are read from the .hdr when present, otherwise from the first .cab.
    /// </summary>
    /// <param name="nameEncoding">Code page for file and directory names; defaults to Windows-1252.</param>
    public static CabArchive Open(string path, Encoding? nameEncoding = null)
    {
        var full = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(full)!;
        var stem = Path.GetFileNameWithoutExtension(full);
        var match = Regex.Match(stem, @"^(.*?)(\d+)$");
        string prefix = match.Success ? match.Groups[1].Value : stem;

        string? header = new[]
        {
            Path.Combine(directory, $"{prefix}1.hdr"),
            Path.Combine(directory, $"{prefix}1.cab"),
            full,
        }.FirstOrDefault(File.Exists);
        if (header is null)
            throw new FileNotFoundException($"No cabinet header found next to {full}.");

        if (nameEncoding is null)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            nameEncoding = Encoding.GetEncoding(1252);
        }
        return new CabArchive(directory, prefix, header, File.ReadAllBytes(header), nameEncoding);
    }

    /// <summary>The file group whose index range contains the file; groups decide the install destination.</summary>
    public CabFileGroup? GroupOf(CabFile file) =>
        FileGroups.FirstOrDefault(g => file.Index >= g.FirstFile && file.Index <= g.LastFile);

    public string VolumePath(int volume) => Path.Combine(BaseDirectory, $"{Prefix}{volume}.cab");

    static int ComputeMajorVersion(uint version) => (version >> 24) switch
    {
        1 => (int)((version >> 12) & 0xF),
        2 or 4 => (int)((version & 0xFFFF) / 100),
        _ => 0,
    };

    string ReadString(int offset)
    {
        if (offset <= 0 || offset >= _header.Length)
            return "";
        if (MajorVersion >= 17)
        {
            int end = offset;
            while (end + 1 < _header.Length && (_header[end] | _header[end + 1]) != 0)
                end += 2;
            return Encoding.Unicode.GetString(_header, offset, end - offset);
        }
        int nul = Array.IndexOf(_header, (byte)0, offset);
        return NameEncoding.GetString(_header, offset, (nul < 0 ? _header.Length : nul) - offset);
    }

    CabFile ReadFileDescriptor(int index, uint[] tableEntries, List<string> directories)
    {
        int tableBase = _descriptor + (int)FileTableOffset;
        uint nameOffset;
        int directoryIndex;
        CabFileFlags flags;
        ulong expanded, compressed, dataOffset;
        byte[] md5 = new byte[16];
        int volume = 1;
        uint linkPrevious = 0, linkNext = 0;
        byte linkFlags = 0;

        if (IsV5)
        {
            var r = new ByteReader(_header, tableBase + (int)tableEntries[directories.Count + index]);
            nameOffset = r.U32();
            directoryIndex = r.U16();
            r.Skip(2);
            flags = (CabFileFlags)r.U16();
            expanded = r.U32();
            compressed = r.U32();
            r.Skip(0x14);
            dataOffset = r.U32();
            if (MajorVersion == 5)
                md5 = r.Bytes(16);
        }
        else
        {
            var r = new ByteReader(_header, FileDescriptorOffset(index));
            flags = (CabFileFlags)r.U16();
            expanded = r.U64();
            compressed = r.U64();
            dataOffset = r.U64();
            md5 = r.Bytes(16);
            r.Skip(0x10);
            nameOffset = r.U32();
            directoryIndex = r.U16();
            r.Skip(0x0C);
            linkPrevious = r.U32();
            linkNext = r.U32();
            linkFlags = r.U8();
            volume = r.U16();
        }

        bool hasName = nameOffset != 0 && !flags.HasFlag(CabFileFlags.Invalid);
        return new CabFile
        {
            Index = index,
            Name = hasName ? ReadString(tableBase + (int)nameOffset) : "",
            NameOffset = nameOffset,
            DirectoryIndex = directoryIndex,
            Directory = directoryIndex < directories.Count ? directories[directoryIndex] : "",
            Flags = flags,
            ExpandedSize = expanded,
            CompressedSize = compressed,
            DataOffset = dataOffset,
            Md5 = md5,
            Volume = volume,
            LinkPrevious = linkPrevious,
            LinkNext = linkNext,
            LinkFlags = linkFlags,
        };
    }

    /// <summary>Walks the 71 hashed linked lists at <paramref name="headsAt"/>, yielding descriptor offsets.</summary>
    IEnumerable<int> ReadLists(int headsAt)
    {
        var heads = new ByteReader(_header, _descriptor + headsAt);
        var seen = new HashSet<uint>();
        for (int i = 0; i < MaxListHeads; i++)
        {
            uint next = heads.U32();
            while (next != 0 && seen.Add(next))
            {
                var node = new ByteReader(_header, _descriptor + (int)next);
                node.U32(); // name offset
                uint descriptor = node.U32();
                next = node.U32();
                yield return (int)descriptor;
            }
        }
    }

    CabFileGroup ReadFileGroup(int descriptor)
    {
        var r = new ByteReader(_header, _descriptor + descriptor);
        string name = ReadString(_descriptor + (int)r.U32());
        r.Skip(IsV5 ? 0x48 : 0x12);
        int first = r.I32(), last = r.I32();
        string? target = null;
        if (!IsV5)
        {
            r.Position = _descriptor + descriptor + 0x3A;
            uint offset = r.U32();
            target = offset == 0 ? "" : ReadString(_descriptor + (int)offset);
        }
        return new CabFileGroup(name, first, last, target);
    }

    CabComponent ReadComponent(int descriptor)
    {
        var r = new ByteReader(_header, _descriptor + descriptor);
        string name = ReadString(_descriptor + (int)r.U32());
        r.Skip(IsV5 ? 0x6C : 0x6B);
        int count = r.U16();
        uint tableOffset = r.U32();
        var groups = new List<string>(count);
        if (tableOffset != 0)
        {
            var table = new ByteReader(_header, _descriptor + (int)tableOffset);
            for (int i = 0; i < count; i++)
                groups.Add(ReadString(_descriptor + (int)table.U32()));
        }
        return new CabComponent(name, groups);
    }

    internal CabVolumeHeader ReadVolumeHeader(Stream stream)
    {
        Span<byte> common = stackalloc byte[CommonHeaderSize];
        stream.ReadExactly(common);
        if (BitConverter.ToUInt32(common) != Signature)
            throw new InvalidDataException("Cabinet volume is missing the ISc( signature.");

        var raw = new byte[IsV5 ? 40 : 64];
        stream.ReadExactly(raw);
        var r = new ByteReader(raw);
        if (IsV5)
        {
            var h = new CabVolumeHeader { DataOffset = r.U32() };
            r.U32();
            h.FirstFileIndex = r.U32();
            h.LastFileIndex = r.U32();
            h.FirstFileOffset = r.U32();
            h.FirstFileSizeExpanded = r.U32();
            h.FirstFileSizeCompressed = r.U32();
            h.LastFileOffset = r.U32();
            h.LastFileSizeExpanded = r.U32();
            h.LastFileSizeCompressed = r.U32();
            if (h.LastFileOffset == 0)
                h.LastFileOffset = int.MaxValue;
            return h;
        }
        return new CabVolumeHeader
        {
            DataOffset = r.U64(),
            FirstFileIndex = r.U32(),
            LastFileIndex = r.U32(),
            FirstFileOffset = r.U64(),
            FirstFileSizeExpanded = r.U64(),
            FirstFileSizeCompressed = r.U64(),
            LastFileOffset = r.U64(),
            LastFileSizeExpanded = r.U64(),
            LastFileSizeCompressed = r.U64(),
        };
    }
}

internal sealed class CabVolumeHeader
{
    public ulong DataOffset;
    public uint FirstFileIndex;
    public uint LastFileIndex;
    public ulong FirstFileOffset;
    public ulong FirstFileSizeExpanded;
    public ulong FirstFileSizeCompressed;
    public ulong LastFileOffset;
    public ulong LastFileSizeExpanded;
    public ulong LastFileSizeCompressed;
}
