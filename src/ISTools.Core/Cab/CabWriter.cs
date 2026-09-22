using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using ISTools.Core.IO;

namespace ISTools.Core.Cab;

/// <summary>Replaces the contents of file <see cref="FileIndex"/> with the file at <see cref="SourcePath"/>.</summary>
public sealed record CabReplacement(int FileIndex, string SourcePath);

public sealed record CabWriteResult(IReadOnlyList<string> WrittenFiles, IReadOnlyList<int> ReplacedFiles);

/// <summary>
/// Rewrites an IS6+ cabinet set with some files' data replaced. Only the header and the volumes whose
/// data changes are written; every other volume stays valid as it is. Data is stored the way
/// InstallShield stores it: 32 KB input chunks, each a raw deflate stream behind a u16 length.
/// </summary>
public static class CabWriter
{
    const int ChunkSize = 32768;
    const int CommonHeaderSize = 20;
    const int CopyBufferSize = 1 << 20;
    const byte LinkPrevious = 1;
    const byte LinkNext = 2;

    sealed class Entry
    {
        public CabFileFlags Flags;
        public ulong Expanded, Compressed, Offset;
        public byte[] Md5 = [];
        public ushort Volume;
        public uint Previous, Next;
        public byte LinkFlags;
        public bool Dirty;
    }

    /// <summary>A contiguous run of bytes written into a rebuilt volume.</summary>
    sealed record Item(long SourceOffset, ulong Length, int? NewFile, Action<ulong> Placed);

    public static CabWriteResult Write(CabArchive cab, IReadOnlyList<CabReplacement> replacements, string outputDirectory)
    {
        if (cab.MajorVersion < 6)
            throw new NotSupportedException($"Writing IS{cab.MajorVersion} cabinets is not supported (IS6 and later only).");
        if (!Path.GetExtension(cab.HeaderPath).Equals(".hdr", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Only cabinet sets with a separate .hdr file can be written.");

        var output = Path.GetFullPath(outputDirectory);
        if (string.Equals(output.TrimEnd('\\', '/'), Path.GetFullPath(cab.BaseDirectory).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The output directory must differ from the cabinet's own directory.");

        var replaced = new Dictionary<int, string>();
        foreach (var r in replacements)
        {
            if (r.FileIndex < 0 || r.FileIndex >= cab.Files.Count)
                throw new InvalidOperationException($"File #{r.FileIndex} does not exist.");
            var file = cab.Files[r.FileIndex];
            if (file.IsDirectoryPlaceholder || !CabExtractor.ResolveLink(cab, file).HasData)
                throw new InvalidOperationException($"File #{r.FileIndex} ({file.StoredPath}) has no data to replace.");
            if (!File.Exists(r.SourcePath))
                throw new FileNotFoundException($"Replacement for {file.StoredPath} not found.", r.SourcePath);
            if (!replaced.TryAdd(r.FileIndex, Path.GetFullPath(r.SourcePath)))
                throw new InvalidOperationException($"File #{r.FileIndex} ({file.StoredPath}) is replaced more than once.");
        }

        var entries = cab.Files.Select(f => new Entry
        {
            Flags = f.Flags,
            Expanded = f.ExpandedSize,
            Compressed = f.CompressedSize,
            Offset = f.DataOffset,
            Md5 = f.Md5,
            Volume = checked((ushort)f.Volume),
            Previous = f.LinkPrevious,
            Next = f.LinkNext,
            LinkFlags = f.LinkFlags,
        }).ToArray();

        // Original data owner of every file, and who still needs each owner's bytes once replaced files are gone.
        var owner = cab.Files.Select(f => f.IsDirectoryPlaceholder ? -1 : CabExtractor.ResolveLink(cab, f).Index).ToArray();
        var users = new Dictionary<int, List<int>>();
        for (int i = 0; i < owner.Length; i++)
        {
            if (owner[i] >= 0 && cab.Files[owner[i]].HasData && !replaced.ContainsKey(i))
                (users.TryGetValue(owner[i], out var list) ? list : users[owner[i]] = []).Add(i);
        }

        foreach (int index in replaced.Keys.Order())
            Unlink(entries, index);

        // A replaced file keeps its owner's volume; a replaced split file is stored whole in its first volume,
        // so the volumes holding its continuation are rebuilt as well.
        var newVolume = replaced.Keys.ToDictionary(i => i, i => cab.Files[owner[i]].Volume);
        var volumes = new SortedSet<int>(newVolume.Values);
        var headers = new Dictionary<int, CabVolumeHeader>();
        CabVolumeHeader Header(int volume)
        {
            if (!headers.TryGetValue(volume, out var h))
            {
                using var s = OpenVolume(cab, volume);
                headers[volume] = h = cab.ReadVolumeHeader(s);
            }
            return h;
        }
        foreach (var (index, volume) in newVolume)
        {
            if (!cab.Files[owner[index]].Flags.HasFlag(CabFileFlags.Split))
                continue;
            for (int v = volume + 1; File.Exists(cab.VolumePath(v)); v++)
            {
                var h = Header(v);
                if (h.FirstFileIndex != owner[index] || h.FirstFileSizeCompressed == 0 && h.FirstFileSizeExpanded == 0)
                    break;
                volumes.Add(v);
                if (h.LastFileIndex != owner[index])
                    break;
            }
        }

        Directory.CreateDirectory(output);
        var written = new List<string>();
        foreach (int volume in volumes)
            written.Add(RebuildVolume(cab, volume, Header(volume), entries, owner, users, replaced, newVolume, output));

        var header = (byte[])cab.HeaderBytes.Clone();
        for (int i = 0; i < entries.Length; i++)
        {
            if (entries[i].Dirty)
                PatchDescriptor(header.AsSpan(cab.FileDescriptorOffset(i), CabArchive.FileDescriptorSize), entries[i]);
        }
        var headerOut = Path.Combine(output, Path.GetFileName(cab.HeaderPath));
        File.WriteAllBytes(headerOut, header);
        written.Insert(0, headerOut);

        return new CabWriteResult(written, [.. replaced.Keys.Order()]);
    }

    /// <summary>Takes a file out of its identical-file chain so it can own new data; its neighbours stay linked.</summary>
    static void Unlink(Entry[] entries, int index)
    {
        var e = entries[index];
        bool hasPrevious = (e.LinkFlags & LinkPrevious) != 0;
        bool hasNext = (e.LinkFlags & LinkNext) != 0;
        if (hasPrevious)
        {
            var p = entries[e.Previous];
            if (hasNext)
                p.Next = e.Next;
            else
                (p.Next, p.LinkFlags) = (0, (byte)(p.LinkFlags & ~LinkNext));
            p.Dirty = true;
        }
        if (hasNext)
        {
            var n = entries[e.Next];
            if (hasPrevious)
                n.Previous = e.Previous;
            else
                (n.Previous, n.LinkFlags) = (0, (byte)(n.LinkFlags & ~LinkPrevious));
            n.Dirty = true;
        }
        (e.Previous, e.Next, e.LinkFlags, e.Dirty) = (0, 0, 0, true);
    }

    static string RebuildVolume(
        CabArchive cab,
        int volume,
        CabVolumeHeader h,
        Entry[] entries,
        int[] owner,
        Dictionary<int, List<int>> users,
        Dictionary<int, string> replaced,
        Dictionary<int, int> newVolume,
        string output)
    {
        ulong StoredLength(CabFile f, ulong expanded, ulong compressed) =>
            f.Flags.HasFlag(CabFileFlags.Compressed) ? compressed : expanded;
        void MoveUsers(int dataOwner, ulong offset)
        {
            foreach (int u in users.GetValueOrDefault(dataOwner) ?? [])
                (entries[u].Offset, entries[u].Dirty) = (offset, true);
        }

        var items = new List<Item>();
        var patched = new CabVolumeHeader
        {
            DataOffset = h.DataOffset,
            FirstFileIndex = h.FirstFileIndex,
            LastFileIndex = h.LastFileIndex,
        };

        // Continuation of a file split from the previous volume sits at the start of the data.
        bool hasFirstPart = h.FirstFileSizeCompressed != 0 || h.FirstFileSizeExpanded != 0;
        if (hasFirstPart && !replaced.ContainsKey((int)h.FirstFileIndex))
        {
            var f = cab.Files[(int)h.FirstFileIndex];
            items.Add(new Item((long)h.FirstFileOffset, StoredLength(f, h.FirstFileSizeExpanded, h.FirstFileSizeCompressed), null, offset =>
            {
                patched.FirstFileOffset = offset;
                patched.FirstFileSizeExpanded = h.FirstFileSizeExpanded;
                patched.FirstFileSizeCompressed = h.FirstFileSizeCompressed;
            }));
        }

        // Whole files, in their original order, skipping data nothing refers to any more.
        foreach (var f in cab.Files
                     .Where(f => f.HasData && (f.LinkFlags & LinkPrevious) == 0 && f.Volume == volume
                                 && !f.Flags.HasFlag(CabFileFlags.Split) && users.ContainsKey(f.Index))
                     .OrderBy(f => f.DataOffset))
        {
            items.Add(new Item((long)f.DataOffset, StoredLength(f, f.ExpandedSize, f.CompressedSize), null, offset => MoveUsers(f.Index, offset)));
        }

        foreach (int index in replaced.Keys.Where(i => newVolume[i] == volume).Order())
            items.Add(new Item(0, 0, index, _ => { }));

        // The start of a file that continues in the next volume must stay last.
        bool hasLastPart = h.LastFileSizeCompressed != 0 || h.LastFileSizeExpanded != 0;
        if (hasLastPart && !replaced.ContainsKey((int)h.LastFileIndex) && users.ContainsKey((int)h.LastFileIndex))
        {
            var f = cab.Files[(int)h.LastFileIndex];
            items.Add(new Item((long)h.LastFileOffset, StoredLength(f, h.LastFileSizeExpanded, h.LastFileSizeCompressed), null, offset =>
            {
                patched.LastFileOffset = offset;
                patched.LastFileSizeExpanded = h.LastFileSizeExpanded;
                patched.LastFileSizeCompressed = h.LastFileSizeCompressed;
                if (cab.Files[(int)h.LastFileIndex].Volume == volume)
                    MoveUsers((int)h.LastFileIndex, offset);
            }));
        }

        var target = Path.Combine(output, Path.GetFileName(cab.VolumePath(volume)));
        using (var source = OpenVolume(cab, volume))
        using (var dest = new FileStream(target, FileMode.Create, FileAccess.ReadWrite, FileShare.None, CopyBufferSize))
        {
            var buffer = new byte[CopyBufferSize];
            source.Position = 0;
            Copy(source, dest, (long)h.DataOffset, buffer);

            foreach (var item in items)
            {
                ulong offset = (ulong)dest.Position;
                if (item.NewFile is int index)
                {
                    var e = entries[index];
                    var original = cab.Files[owner[index]];
                    e.Flags = original.Flags & ~CabFileFlags.Split;
                    (e.Expanded, e.Compressed, e.Md5) = WriteData(replaced[index], dest,
                        e.Flags.HasFlag(CabFileFlags.Compressed), e.Flags.HasFlag(CabFileFlags.Obfuscated));
                    (e.Offset, e.Volume, e.Dirty) = (offset, (ushort)volume, true);
                }
                else
                {
                    source.Position = item.SourceOffset;
                    Copy(source, dest, (long)item.Length, buffer);
                }
                item.Placed(offset);
            }

            dest.Position = CommonHeaderSize;
            Span<byte> raw = stackalloc byte[64];
            dest.ReadExactly(raw);
            BinaryPrimitives.WriteUInt64LittleEndian(raw[0x10..], patched.FirstFileOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(raw[0x18..], patched.FirstFileSizeExpanded);
            BinaryPrimitives.WriteUInt64LittleEndian(raw[0x20..], patched.FirstFileSizeCompressed);
            BinaryPrimitives.WriteUInt64LittleEndian(raw[0x28..], patched.LastFileOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(raw[0x30..], patched.LastFileSizeExpanded);
            BinaryPrimitives.WriteUInt64LittleEndian(raw[0x38..], patched.LastFileSizeCompressed);
            dest.Position = CommonHeaderSize;
            dest.Write(raw);
        }
        return target;
    }

    static FileStream OpenVolume(CabArchive cab, int volume)
    {
        var path = cab.VolumePath(volume);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Cabinet volume {volume} is needed but was not found.", path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize);
    }

    static void Copy(Stream source, Stream dest, long length, byte[] buffer)
    {
        while (length > 0)
        {
            int n = source.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
            if (n == 0)
                throw new InvalidDataException("Cabinet volume ended early while copying file data.");
            dest.Write(buffer, 0, n);
            length -= n;
        }
    }

    /// <summary>Stores a file the way InstallShield does. Returns the expanded size, stored size and MD5.</summary>
    static (ulong Expanded, ulong Stored, byte[] Md5) WriteData(string path, Stream output, bool compress, bool obfuscate)
    {
        using var input = File.OpenRead(path);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var chunk = new byte[ChunkSize];
        var packed = new MemoryStream();
        var lengthPrefix = new byte[2];
        uint seed = 0;
        ulong expanded = 0, stored = 0;

        void Emit(byte[] data, int count)
        {
            if (obfuscate)
                IsCrypto.Encrypt(data.AsSpan(0, count), IsCrypto.CabKey, ref seed);
            output.Write(data, 0, count);
            stored += (ulong)count;
        }

        int n;
        while ((n = input.ReadAtLeast(chunk, ChunkSize, throwOnEndOfStream: false)) > 0)
        {
            md5.AppendData(chunk, 0, n);
            expanded += (ulong)n;
            if (!compress)
            {
                Emit(chunk, n);
                continue;
            }

            packed.SetLength(0);
            using (var deflate = new DeflateStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
                deflate.Write(chunk, 0, n);
            int size = (int)packed.Length;
            if (size > ushort.MaxValue)
                throw new InvalidDataException("A compressed chunk does not fit its 16-bit length.");
            BinaryPrimitives.WriteUInt16LittleEndian(lengthPrefix, (ushort)size);
            Emit(lengthPrefix, 2);
            Emit(packed.GetBuffer(), size);
        }
        return (expanded, stored, md5.GetHashAndReset());
    }

    static void PatchDescriptor(Span<byte> d, Entry e)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(d, (ushort)e.Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(d[0x02..], e.Expanded);
        BinaryPrimitives.WriteUInt64LittleEndian(d[0x0A..], e.Compressed);
        BinaryPrimitives.WriteUInt64LittleEndian(d[0x12..], e.Offset);
        e.Md5.CopyTo(d[0x1A..]);
        BinaryPrimitives.WriteUInt32LittleEndian(d[0x4C..], e.Previous);
        BinaryPrimitives.WriteUInt32LittleEndian(d[0x50..], e.Next);
        d[0x54] = e.LinkFlags;
        BinaryPrimitives.WriteUInt16LittleEndian(d[0x55..], e.Volume);
    }

    /// <summary>
    /// Compares a directory laid out like <see cref="CabExtractor.ExtractAll"/> output against the cabinet
    /// and returns a replacement for every file whose contents differ. Files missing from the directory
    /// keep their data.
    /// </summary>
    public static List<CabReplacement> FindChanged(CabArchive cab, string sourceDirectory, CabLayout layout, Action<string>? warn = null)
    {
        var root = Path.GetFullPath(sourceDirectory);
        var reported = new HashSet<string>();
        Action<string>? warnOnce = warn is null ? null : m => { if (reported.Add(m)) warn(m); };
        var byTarget = new Dictionary<string, List<CabFile>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in cab.Files)
        {
            if (file.IsDirectoryPlaceholder || !CabExtractor.ResolveLink(cab, file).HasData)
                continue;
            if (layout.Directory(cab, file, warnOnce) is { } directory && CabExtractor.TryMapPath(root, directory, file.Name, null, out var path))
                (byTarget.TryGetValue(path, out var list) ? list : byTarget[path] = []).Add(file);
        }

        var result = new List<CabReplacement>();
        foreach (var (path, files) in byTarget)
        {
            if (!File.Exists(path))
                continue;
            var sources = files.Select(f => CabExtractor.ResolveLink(cab, f)).ToList();
            long length = new FileInfo(path).Length;
            byte[]? hash = null;
            bool Matches(CabFile f)
            {
                if (f.ExpandedSize != (ulong)length)
                    return false;
                if (hash is null)
                {
                    using var s = File.OpenRead(path);
                    hash = MD5.HashData(s);
                }
                return hash.AsSpan().SequenceEqual(f.Md5);
            }

            bool distinct = sources.Select(f => Convert.ToHexString(f.Md5)).Distinct().Count() > 1;
            if (distinct)
            {
                if (!sources.Any(Matches))
                    warn?.Invoke($"{path}: {files.Count} different files in the cabinet share this path; skipped (use the groups layout).");
                continue;
            }
            if (!Matches(sources[0]))
                result.AddRange(files.Select(f => new CabReplacement(f.Index, path)));
        }

        if (warn is not null && Directory.Exists(root))
        {
            int extra = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Count(p => !byTarget.ContainsKey(p));
            if (extra > 0)
                warn($"{extra} file(s) in the source directory are not in the cabinet and were ignored (adding files is not supported).");
        }
        return result;
    }
}
