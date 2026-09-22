using ISTools.Core.Cab;
using ISTools.Core.Inx;

return Cli.Run(args);

static class Cli
{
    const string Usage = """
        ISTools - InstallShield script and cabinet toolkit

        Usage:
          istools inx info <setup.inx>
          istools inx disasm <setup.inx> [-o setup.asm] [--no-offsets]
          istools inx asm <setup.asm> -o <setup.inx>
          istools inx decompile <setup.inx> [-o setup.rul] [--no-block-comments]
          istools inx compile <setup.rul> -o <setup.inx>
          istools inx roundtrip <setup.inx> [-o out.inx]
          istools cab info <data1.hdr>
          istools cab list <data1.hdr>
          istools cab extract <data1.hdr> <output-dir> [layout options] [--no-md5] [--no-empty-dirs] [--filter <path-prefix>]
          istools cab replace <data1.hdr> <stored-path|#index> <file> [<stored-path|#index> <file> ...] -o <output-dir>
          istools cab repack <data1.hdr> <source-dir> -o <output-dir> [layout options]

        Layout options:
          --layout installed     (default) every file where setup installs it: the output folder stands for the
                                 drive root, so its contents copy straight onto C:\. Setup's own files are left out.
          --layout groups        one folder per file group
          --layout stored        stored paths only (groups with different destinations are merged)
          --var NAME=path        value for a path variable such as TARGETDIR or Root; repeatable
          --include-setup-files  also write the <Support>, <Engine> and <Disk1> groups

        cab replace/repack write the .hdr and only the volumes that changed; copy them over the original media.
        """;

    static readonly string[] ValueOptions = ["-o", "--filter", "--layout", "--var"];

    public static int Run(string[] args)
    {
        try
        {
            var positional = Positional(args);
            return (positional.ElementAtOrDefault(0), positional.ElementAtOrDefault(1)) switch
            {
                ("inx", "info") when positional.Count >= 3 => InxInfo(positional[2]),
                ("inx", "disasm") when positional.Count >= 3 => InxDisasm(positional[2], Option(args, "-o"), !args.Contains("--no-offsets")),
                ("inx", "decompile") when positional.Count >= 3 => InxDecompile(positional[2], Option(args, "-o"), !args.Contains("--no-block-comments")),
                ("inx", "asm") when positional.Count >= 3 && Option(args, "-o") is { } output => InxAsm(positional[2], output),
                ("inx", "compile") when positional.Count >= 3 && Option(args, "-o") is { } output => InxCompile(positional[2], output),
                ("inx", "roundtrip") when positional.Count >= 3 => InxRoundTrip(positional[2], Option(args, "-o")),
                ("cab", "info") when positional.Count >= 3 => CabInfo(positional[2]),
                ("cab", "list") when positional.Count >= 3 => CabList(positional[2]),
                ("cab", "extract") when positional.Count >= 4 => CabExtract(args, positional[2], positional[3]),
                ("cab", "replace") when positional.Count >= 5 && positional.Count % 2 == 1 && Option(args, "-o") is { } output
                    => CabReplace(positional[2], positional.Skip(3).Chunk(2).Select(p => (p[0], p[1])).ToList(), output),
                ("cab", "repack") when positional.Count >= 4 && Option(args, "-o") is { } output
                    => CabRepack(positional[2], positional[3], output, Layout(args)),
                _ => Help(),
            };
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or InvalidOperationException or FormatException)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
    }

    static int Help()
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }

    static List<string> Positional(string[] args)
    {
        var result = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (ValueOptions.Contains(args[i]))
                i++;
            else if (!args[i].StartsWith('-'))
                result.Add(args[i]);
        }
        return result;
    }

    static string? Option(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    static IEnumerable<string> Options(string[] args, string name)
    {
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == name)
                yield return args[++i];
        }
    }

    static CabLayout Layout(string[] args)
    {
        var kind = (Option(args, "--layout") ?? (args.Contains("--by-group") ? "groups" : "installed")).ToLowerInvariant() switch
        {
            "installed" => CabLayoutKind.Installed,
            "groups" or "by-group" => CabLayoutKind.ByGroup,
            "stored" => CabLayoutKind.Stored,
            var other => throw new FormatException($"Unknown layout '{other}'; use installed, groups or stored."),
        };
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in Options(args, "--var"))
        {
            int eq = spec.IndexOf('=');
            if (eq <= 0)
                throw new FormatException($"--var expects NAME=path, got '{spec}'.");
            variables[spec[..eq].Trim().Trim('<', '>')] = spec[(eq + 1)..];
        }
        return new CabLayout { Kind = kind, Variables = variables, IncludeSetupFiles = args.Contains("--include-setup-files") };
    }

    static int InxInfo(string path)
    {
        var inx = InxFile.Load(path);
        Console.WriteLine($"copyright:  {inx.Copyright}");
        Console.WriteLine($"scrambled:  {inx.Scrambled}");
        Console.WriteLine($"structs:    {inx.Structs.Count}");
        Console.WriteLine($"prototypes: {inx.Prototypes.Count} ({inx.Prototypes.Count(p => p.IsDll)} dll, {inx.Prototypes.Count(p => p.HasBody)} with body)");
        Console.WriteLine($"blocks:     {inx.Blocks.Count}");
        Console.WriteLine($"actions:    {inx.Blocks.Sum(b => b.Actions.Count)}");
        Console.WriteLine($"globals:    {inx.Globals.NumberCount} numbers, {inx.Globals.StringCount} strings, {inx.Globals.Objects.Count} objects");
        return 0;
    }

    static int InxDisasm(string path, string? output, bool includeOffsets)
    {
        var text = Disassembler.Disassemble(InxFile.Load(path), includeOffsets);
        if (output is null)
            Console.Write(text);
        else
            File.WriteAllText(output, text);
        return 0;
    }

    static int InxDecompile(string path, string? output, bool blockComments)
    {
        var text = Decompiler.Decompile(InxFile.Load(path), new DecompileOptions { BlockComments = blockComments });
        if (output is null)
            Console.Write(text);
        else
            File.WriteAllText(output, text);
        return 0;
    }

    static int InxAsm(string path, string output)
    {
        var inx = Assembler.Assemble(File.ReadAllText(path));
        inx.Save(output);
        Console.WriteLine($"assembled {inx.Blocks.Count} blocks, {inx.Prototypes.Count} prototypes to {Path.GetFullPath(output)}");
        return 0;
    }

    static int InxCompile(string path, string output)
    {
        var inx = Compiler.Compile(File.ReadAllText(path));
        inx.Save(output);
        Console.WriteLine($"compiled {inx.Blocks.Count} blocks, {inx.Prototypes.Count} prototypes to {Path.GetFullPath(output)}");
        return 0;
    }

    static int InxRoundTrip(string path, string? output)
    {
        var original = File.ReadAllBytes(path);
        var rewritten = InxReader.Parse(original).ToBytes();
        if (output is not null)
            File.WriteAllBytes(output, rewritten);
        bool same = original.AsSpan().SequenceEqual(rewritten);
        Console.WriteLine(same ? "identical" : $"DIFFERENT ({original.Length} -> {rewritten.Length} bytes)");
        return same ? 0 : 1;
    }

    static int CabInfo(string path)
    {
        var cab = CabArchive.Open(path);
        Console.WriteLine($"version:     0x{cab.Version:X8} (major {cab.MajorVersion})");
        Console.WriteLine($"directories: {cab.Directories.Count}");
        Console.WriteLine($"files:       {cab.Files.Count(f => f.HasData)} (+{cab.Files.Count(f => !f.HasData)} placeholder/invalid)");
        Console.WriteLine();
        Console.WriteLine("components:");
        foreach (var c in cab.Components)
            Console.WriteLine($"  {c.Name}  [{string.Join(", ", c.FileGroups)}]");
        Console.WriteLine();
        Console.WriteLine("file groups:");
        foreach (var g in cab.FileGroups)
            Console.WriteLine($"  {g.Name}  files {g.FirstFile}..{g.LastFile}  -> {g.TargetDirectory switch { null => "?", "" => "(none)", var t => t }}");
        return 0;
    }

    static int CabList(string path)
    {
        var cab = CabArchive.Open(path);
        foreach (var f in cab.Files)
        {
            if (f.HasData)
                Console.WriteLine($"{f.Index,5} {f.ExpandedSize,12} v{f.Volume} {FlagText(f.Flags)} {f.StoredPath}");
            else if (f.IsDirectoryPlaceholder)
                Console.WriteLine($"{f.Index,5} {"<dir>",12}    {FlagText(f.Flags)} {f.Directory}\\");
        }
        return 0;
    }

    static string FlagText(CabFileFlags flags) => string.Concat(
        flags.HasFlag(CabFileFlags.Compressed) ? 'C' : '-',
        flags.HasFlag(CabFileFlags.Obfuscated) ? 'O' : '-',
        flags.HasFlag(CabFileFlags.Split) ? 'S' : '-',
        flags.HasFlag(CabFileFlags.Invalid) ? 'I' : '-');

    static int CabReplace(string header, List<(string File, string Source)> pairs, string output)
    {
        var cab = CabArchive.Open(header);
        var replacements = pairs.Select(p => new CabReplacement(FindFile(cab, p.File).Index, p.Source)).ToList();
        return WriteCab(cab, replacements, output);
    }

    static int CabRepack(string header, string sourceDirectory, string output, CabLayout layout)
    {
        if (!Directory.Exists(sourceDirectory))
            throw new IOException($"Source directory {sourceDirectory} does not exist.");
        var cab = CabArchive.Open(header);
        var replacements = CabWriter.FindChanged(cab, sourceDirectory, layout, w => Console.Error.WriteLine($"warning: {w}"));
        if (replacements.Count == 0)
        {
            Console.WriteLine("no files differ from the cabinet; nothing written");
            return 0;
        }
        return WriteCab(cab, replacements, output);
    }

    static int WriteCab(CabArchive cab, List<CabReplacement> replacements, string output)
    {
        var result = CabWriter.Write(cab, replacements, output);
        foreach (int index in result.ReplacedFiles)
            Console.WriteLine($"replaced #{index} {cab.Files[index].StoredPath}");
        Console.WriteLine("wrote:");
        foreach (var path in result.WrittenFiles)
            Console.WriteLine($"  {path}");
        return 0;
    }

    static CabFile FindFile(CabArchive cab, string spec)
    {
        if (spec.StartsWith('#') && int.TryParse(spec[1..], out int index))
            return index >= 0 && index < cab.Files.Count ? cab.Files[index] : throw new InvalidOperationException($"File {spec} does not exist.");
        var path = spec.Replace('/', '\\');
        var matches = cab.Files.Where(f => !f.IsDirectoryPlaceholder && f.StoredPath.Equals(path, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException($"No file '{spec}' in the cabinet."),
            _ => throw new InvalidOperationException(
                $"'{spec}' matches {matches.Count} files ({string.Join(", ", matches.Select(f => $"#{f.Index} in {cab.GroupOf(f)?.Name}"))}); use #index."),
        };
    }

    static int CabExtract(string[] args, string header, string outputDirectory)
    {
        var filter = Option(args, "--filter");
        var cab = CabArchive.Open(header);
        int warnings = 0;
        var options = new ExtractOptions
        {
            VerifyMd5 = !args.Contains("--no-md5"),
            CreateEmptyDirectories = !args.Contains("--no-empty-dirs"),
            Layout = Layout(args),
            Filter = filter is null ? null : f => f.StoredPath.StartsWith(filter, StringComparison.OrdinalIgnoreCase),
            Warn = w =>
            {
                warnings++;
                Console.Error.WriteLine($"warning: {w}");
            },
        };
        int count = CabExtractor.ExtractAll(cab, outputDirectory, options);
        Console.WriteLine($"extracted {count} file(s) to {Path.GetFullPath(outputDirectory)}"
            + (warnings > 0 ? $", {warnings} warning(s)" : ""));
        return 0;
    }
}
