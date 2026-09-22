using System.IO.Compression;
using System.Security.Cryptography;
using ISTools.Core.IO;

namespace ISTools.Core.Cab;

public sealed class ExtractOptions
{
    /// <summary>Create folders for InstallShield's empty-directory placeholder entries.</summary>
    public bool CreateEmptyDirectories { get; init; } = true;

    public bool VerifyMd5 { get; init; } = true;

    public Func<CabFile, bool>? Filter { get; init; }

    /// <summary>
    /// Where files go. Stored paths are relative to their file group's install destination; the default
    /// <see cref="CabLayout.Installed"/> layout puts each file where setup installs it.
    /// </summary>
    public CabLayout Layout { get; init; } = CabLayout.Installed;

    /// <summary>Receives warnings such as renamed path segments or skipped files.</summary>
    public Action<string>? Warn { get; init; }
}

public static class CabExtractor
{
    const int CopyBufferSize = 1 << 16;

    // Only characters Windows cannot store in a file name. Spaces, brackets and
    // underscores stay as they are, unlike unshield, which rewrites " <>[]" to "_".
    static readonly char[] InvalidNameChars = ['<', '>', ':', '"', '|', '?', '*'];

    /// <summary>Decompresses one file's data to <paramref name="output"/>.</summary>
    public static void Extract(CabArchive cab, CabFile file, Stream output, bool verifyMd5 = true)
    {
        file = ResolveLink(cab, file);
        if (!file.HasData)
            throw new InvalidOperationException($"File #{file.Index} has no data (invalid or placeholder entry).");

        using var reader = new CabDataReader(cab, file);
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        long written = 0;
        var buffer = new byte[CopyBufferSize];

        if (file.Flags.HasFlag(CabFileFlags.Compressed))
        {
            ulong left = file.CompressedSize;
            var chunk = Array.Empty<byte>();
            Span<byte> length = stackalloc byte[2];
            while (left > 0)
            {
                reader.Read(length);
                int size = length[0] | (length[1] << 8);
                if ((ulong)size + 2 > left)
                    throw new InvalidDataException($"File #{file.Index}: compressed chunk overruns the file's data.");
                if (chunk.Length < size)
                    chunk = new byte[size];
                reader.Read(chunk.AsSpan(0, size));
                left -= (ulong)size + 2;

                using var inflate = new DeflateStream(new MemoryStream(chunk, 0, size), CompressionMode.Decompress);
                int n;
                while ((n = inflate.Read(buffer)) > 0)
                {
                    output.Write(buffer, 0, n);
                    md5.AppendData(buffer, 0, n);
                    written += n;
                }
            }
        }
        else
        {
            ulong left = file.ExpandedSize;
            while (left > 0)
            {
                int n = (int)Math.Min(left, (ulong)buffer.Length);
                reader.Read(buffer.AsSpan(0, n));
                output.Write(buffer, 0, n);
                md5.AppendData(buffer, 0, n);
                written += n;
                left -= (ulong)n;
            }
        }

        if ((ulong)written != file.ExpandedSize)
            throw new InvalidDataException(
                $"File #{file.Index} ({file.StoredPath}): expanded to {written} bytes, header says {file.ExpandedSize}.");

        if (verifyMd5 && file.Md5.Any(b => b != 0))
        {
            var actual = md5.GetHashAndReset();
            if (!actual.AsSpan().SequenceEqual(file.Md5))
                throw new InvalidDataException($"File #{file.Index} ({file.StoredPath}): MD5 mismatch.");
        }
    }

    /// <summary>
    /// Follows LINK_PREV chains. InstallShield stores identical files once; later copies point back
    /// at the first, and their own offset/volume fields are not meaningful.
    /// </summary>
    public static CabFile ResolveLink(CabArchive cab, CabFile file)
    {
        var seen = new HashSet<int>();
        while ((file.LinkFlags & 1) != 0 && seen.Add(file.Index))
        {
            if (file.LinkPrevious >= cab.Files.Count)
                throw new InvalidDataException($"File #{file.Index} ({file.StoredPath}) links to missing file #{file.LinkPrevious}.");
            file = cab.Files[(int)file.LinkPrevious];
        }
        return file;
    }

    /// <summary>Extracts every file (or those matching the filter) under <paramref name="outputDirectory"/>.</summary>
    /// <returns>Number of files written.</returns>
    public static int ExtractAll(CabArchive cab, string outputDirectory, ExtractOptions? options = null)
    {
        options ??= new ExtractOptions();
        var reported = new HashSet<string>();
        var warn = options.Warn;
        options = new ExtractOptions
        {
            CreateEmptyDirectories = options.CreateEmptyDirectories,
            VerifyMd5 = options.VerifyMd5,
            Filter = options.Filter,
            Layout = options.Layout,
            Warn = warn is null ? null : message => { if (reported.Add(message)) warn(message); },
        };
        var root = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(root);
        var written = new Dictionary<string, CabFile>(StringComparer.OrdinalIgnoreCase);
        int count = 0;

        foreach (var file in cab.Files)
        {
            if (options.Filter is not null && !options.Filter(file))
                continue;

            if (options.Layout.Directory(cab, file, options.Warn) is not { } directory)
                continue;

            if (file.IsDirectoryPlaceholder)
            {
                if (options.CreateEmptyDirectories && directory.Length > 0
                    && TryMapPath(root, directory, null, options.Warn, out var emptyDir))
                    Directory.CreateDirectory(emptyDir);
                continue;
            }

            var source = ResolveLink(cab, file);
            if (!source.HasData)
                continue;

            if (!TryMapPath(root, directory, file.Name, options.Warn, out var target))
                continue;
            if (written.TryGetValue(target, out var previous))
            {
                if (!previous.Md5.AsSpan().SequenceEqual(source.Md5) || previous.ExpandedSize != source.ExpandedSize)
                    options.Warn?.Invoke(
                        $"{file.StoredPath}: files #{previous.Index} and #{file.Index} differ but map to the same path; "
                        + "the later one wins (use the groups layout to keep both).");
                continue;
            }
            written[target] = source;

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            try
            {
                using var output = File.Create(target);
                Extract(cab, file, output, options.VerifyMd5);
            }
            catch (InvalidDataException e) when (!e.Message.StartsWith("File #"))
            {
                throw new InvalidDataException($"File #{file.Index} ({file.StoredPath}, volume {file.Volume}): {e.Message}", e);
            }
            count++;
        }
        return count;
    }

    /// <summary>
    /// Maps a stored directory + name to a path under <paramref name="root"/>, keeping every
    /// segment verbatim except for characters the file system cannot represent.
    /// </summary>
    public static bool TryMapPath(string root, string directory, string? name, Action<string>? warn, out string path)
    {
        var segments = directory.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (name is not null)
            segments.Add(name);

        var stored = name is null ? directory : (directory.Length == 0 ? name : $"{directory}\\{name}");
        path = root;
        foreach (var segment in segments)
        {
            if (segment is "." or "..")
            {
                warn?.Invoke($"{stored}: skipped, path contains '{segment}'.");
                return false;
            }
            var clean = SanitizeSegment(segment);
            if (clean != segment)
                warn?.Invoke($"\"{segment}\" contains characters invalid in file names; written as \"{clean}\".");
            path = Path.Combine(path, clean);
        }

        var full = Path.GetFullPath(path);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            warn?.Invoke($"{stored}: skipped, resolves outside the output directory.");
            return false;
        }
        path = full;
        return true;
    }

    static string SanitizeSegment(string segment)
    {
        if (segment.IndexOfAny(InvalidNameChars) < 0 && !segment.Any(char.IsControl))
            return segment;
        return string.Concat(segment.Select(c => c < 0x20 || InvalidNameChars.Contains(c) ? '_' : c));
    }
}

/// <summary>Sequential reader over a file's raw bytes, following it across split volumes.</summary>
internal sealed class CabDataReader : IDisposable
{
    readonly CabArchive _cab;
    readonly CabFile _file;
    readonly bool _obfuscated;
    bool _split;
    FileStream? _stream;
    int _volume;
    ulong _volumeBytesLeft;
    uint _seed;

    public CabDataReader(CabArchive cab, CabFile file)
    {
        _cab = cab;
        _file = file;
        _split = file.Flags.HasFlag(CabFileFlags.Split);
        _obfuscated = file.Flags.HasFlag(CabFileFlags.Obfuscated);

        int volume = file.Volume;
        while (true)
        {
            var header = OpenVolume(volume);
            // IS5 descriptors don't record the volume, so advance until the file is in range.
            if (cab.MajorVersion <= 5 && file.Index > header.LastFileIndex)
            {
                volume++;
                continue;
            }
            break;
        }
    }

    CabVolumeHeader OpenVolume(int volume)
    {
        _stream?.Dispose();
        var path = _cab.VolumePath(volume);
        if (!File.Exists(path))
            throw new FileNotFoundException($"Cabinet volume {volume} not found (needed for {_file.StoredPath}).", path);
        _stream = File.OpenRead(path);
        _volume = volume;

        var h = _cab.ReadVolumeHeader(_stream);
        bool compressed = _file.Flags.HasFlag(CabFileFlags.Compressed);
        uint index = (uint)_file.Index;

        if (_cab.MajorVersion == 5)
        {
            if (index < _cab.Files.Count - 1 && index == h.LastFileIndex && h.LastFileSizeCompressed != _file.CompressedSize)
                _split = true;
            else if (index > 0 && index == h.FirstFileIndex && h.FirstFileSizeCompressed != _file.CompressedSize)
                _split = true;
        }

        ulong offset, expanded, compressedSize;
        if (_split)
        {
            if (index == h.LastFileIndex && h.LastFileOffset != 0x7FFFFFFF)
                (offset, expanded, compressedSize) = (h.LastFileOffset, h.LastFileSizeExpanded, h.LastFileSizeCompressed);
            else if (index == h.FirstFileIndex)
                (offset, expanded, compressedSize) = (h.FirstFileOffset, h.FirstFileSizeExpanded, h.FirstFileSizeCompressed);
            else
            {
                _volumeBytesLeft = 0;
                return h;
            }
        }
        else
        {
            (offset, expanded, compressedSize) = (_file.DataOffset, _file.ExpandedSize, _file.CompressedSize);
        }

        _volumeBytesLeft = compressed ? compressedSize : expanded;
        _stream.Position = (long)offset;
        return h;
    }

    public void Read(Span<byte> buffer)
    {
        int done = 0;
        while (true)
        {
            int want = (int)Math.Min((ulong)(buffer.Length - done), _volumeBytesLeft);
            if (want == 0)
                throw new InvalidDataException($"{_file.StoredPath}: ran out of data in volume {_volume}.");
            _stream!.ReadExactly(buffer.Slice(done, want));
            done += want;
            _volumeBytesLeft -= (ulong)want;
            if (done == buffer.Length)
                break;
            OpenVolume(_volume + 1);
        }

        if (_obfuscated)
            IsCrypto.Decrypt(buffer, IsCrypto.CabKey, ref _seed);
    }

    public void Dispose() => _stream?.Dispose();
}
