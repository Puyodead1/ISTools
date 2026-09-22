using ISTools.Core.Cab;

namespace ISTools.Tests;

public class CabTests
{
    static CabArchive Nfsu() => CabArchive.Open(Fixtures.Path("nfsu", "data1.hdr"));

    [Fact]
    public void Reads_nfsu_header()
    {
        var cab = Nfsu();

        Assert.Equal(6, cab.MajorVersion);
        Assert.Equal(96, cab.Directories.Count);
        Assert.Equal(867, cab.Files.Count);
        Assert.Equal(21, cab.FileGroups.Count);
        Assert.Equal(13, cab.Components.Count);
        Assert.Equal("corecomp.ini", cab.Files[0].Name);
    }

    [Fact]
    public void Keeps_directory_names_verbatim()
    {
        var cab = Nfsu();

        Assert.Contains(@"SOUND\Car_0\Eng_UG_0", cab.Directories);
        Assert.Contains(cab.FileGroups, g => g.Name == "<Support>English Files");
    }

    [Fact]
    public void Maps_paths_without_rewriting_spaces_or_brackets()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "istools-map"));
        var warnings = new List<string>();

        Assert.True(CabExtractor.TryMapPath(root, @"Script Files\[x] a_b", "My File.txt", warnings.Add, out var path));
        Assert.Equal(Path.Combine(root, "Script Files", "[x] a_b", "My File.txt"), path);
        Assert.Empty(warnings);

        Assert.True(CabExtractor.TryMapPath(root, "<Support>English Files", "a.txt", warnings.Add, out path));
        Assert.Equal(Path.Combine(root, "_Support_English Files", "a.txt"), path);
        Assert.Single(warnings);

        Assert.False(CabExtractor.TryMapPath(root, @"..\evil", "a.txt", warnings.Add, out _));
    }

    [Fact]
    public void Flags_empty_directory_placeholders()
    {
        var cab = Nfsu();

        Assert.Contains(cab.Files, f => f.IsDirectoryPlaceholder && f.Directory == "MARKERS");
    }

    [Fact]
    public void Same_path_in_different_groups_is_distinguished()
    {
        var cab = Nfsu();
        var copies = cab.Files.Where(f => f.StoredPath == "vssver.scc").ToList();

        Assert.Equal(2, copies.Count);
        Assert.NotEqual(copies[0].Md5, copies[1].Md5);
        Assert.Equal(["<Support>English String Tables", "System32"], copies.Select(f => cab.GroupOf(f)!.Name));
    }

    [Fact]
    public void Linked_files_resolve_to_identical_content()
    {
        var cab = Nfsu();
        var linked = cab.Files.Where(f => (f.LinkFlags & 1) != 0).ToList();

        Assert.NotEmpty(linked);
        Assert.All(linked, f =>
        {
            var target = CabExtractor.ResolveLink(cab, f);
            Assert.NotSame(f, target);
            Assert.True(target.HasData);
            Assert.Equal(f.ExpandedSize, target.ExpandedSize);
            Assert.Equal(f.Md5, target.Md5);
        });
    }

    [Fact]
    public void Extracts_files_from_volume_one()
    {
        var cab = Nfsu();
        var inVolume = new FileInfo(cab.VolumePath(1)).Length;
        var files = cab.Files
            .Where(f => f.HasData && f.Volume == 1 && f.DataOffset + f.CompressedSize <= (ulong)inVolume)
            .Take(10)
            .ToList();
        Assert.NotEmpty(files);

        foreach (var file in files)
        {
            using var output = new MemoryStream();
            CabExtractor.Extract(cab, file, output);
            Assert.Equal((long)file.ExpandedSize, output.Length);
        }
    }

    [Fact]
    public void Replaced_file_extracts_and_other_files_keep_their_data()
    {
        var cab = Nfsu();
        var volumeOne = cab.Files.Where(f => f.HasData && (f.LinkFlags & 1) == 0 && f.Volume == 1).ToList();
        var target = volumeOne.OrderByDescending(f => f.ExpandedSize).First();
        var work = TempDirectory();
        var content = new byte[150_000];
        new Random(42).NextBytes(content.AsSpan(0, 60_000));
        var source = Path.Combine(work, "replacement.bin");
        File.WriteAllBytes(source, content);

        var result = CabWriter.Write(cab, [new CabReplacement(target.Index, source)], Path.Combine(work, "out"));

        Assert.Equal(["data1.hdr", "data1.cab"], result.WrittenFiles.Select(Path.GetFileName));
        var rewritten = CabArchive.Open(result.WrittenFiles[0]);
        Assert.Equal((ulong)content.Length, rewritten.Files[target.Index].ExpandedSize);
        foreach (var original in volumeOne)
        {
            using var output = new MemoryStream();
            CabExtractor.Extract(rewritten, rewritten.Files[original.Index], output);
            if (original.Index == target.Index)
                Assert.Equal(content, output.ToArray());
            else
                Assert.Equal(original.Md5, System.Security.Cryptography.MD5.HashData(output.ToArray()));
        }
    }

    [Fact]
    public void Repack_finds_only_edited_files()
    {
        var cab = Nfsu();
        var work = TempDirectory();
        var layout = new CabLayout { Variables = new Dictionary<string, string> { ["Root"] = "C:" }, IncludeSetupFiles = true };
        CabExtractor.ExtractAll(cab, work, new ExtractOptions { Layout = layout, Filter = f => CabExtractor.ResolveLink(cab, f).Volume == 1 });
        var edited = cab.Files.First(f => f.HasData && (f.LinkFlags & 1) == 0 && f.Volume == 1 && layout.Directory(cab, f) is not null
            && cab.Files.Count(g => g.StoredPath == f.StoredPath) == 1);
        CabExtractor.TryMapPath(work, layout.Directory(cab, edited)!, edited.Name, null, out var path);
        File.AppendAllText(path, "patched");

        var changed = CabWriter.FindChanged(cab, work, layout);

        Assert.Equal([edited.Index], changed.Select(c => c.FileIndex));
    }

    [Fact]
    public void Reads_file_group_destinations()
    {
        var cab = Nfsu();

        Assert.Equal(@"<Root>\Underground", cab.FileGroups.Single(g => g.Name == "GvrGame").TargetDirectory);
        Assert.Equal(@"<WINDIR>\Fonts", cab.FileGroups.Single(g => g.Name == "Fonts").TargetDirectory);
        Assert.Equal("<WINSYSDIR>", cab.FileGroups.Single(g => g.Name == "System32").TargetDirectory);
    }

    [Fact]
    public void Installed_layout_puts_files_where_setup_does()
    {
        var cab = Nfsu();
        var variables = new Dictionary<string, string> { ["Root"] = @"C:\" };
        var layout = new CabLayout { Variables = variables };
        CabFile FirstIn(string group) => cab.Files.First(f => f.HasData && cab.GroupOf(f)?.Name == group);

        Assert.StartsWith("Underground", layout.Directory(cab, FirstIn("GvrGame")));
        Assert.Equal(@"Windows\Fonts", layout.Directory(cab, FirstIn("Fonts")));
        Assert.Equal(@"Windows\System32", layout.Directory(cab, FirstIn("System32")));
        Assert.Null(layout.Directory(cab, FirstIn("<Support>English Files")));
        Assert.NotNull(new CabLayout { Variables = variables, IncludeSetupFiles = true }.Directory(cab, FirstIn("<Support>English Files")));
    }

    [Fact]
    public void Installed_layout_warns_about_unknown_variables()
    {
        var cab = Nfsu();
        var warnings = new List<string>();
        var file = cab.Files.First(f => f.HasData && cab.GroupOf(f)?.Name == "GvrGame");

        Assert.StartsWith(@"Root\Underground", CabLayout.Installed.Directory(cab, file, warnings.Add));
        Assert.Contains(warnings, w => w.Contains("--var Root="));
    }

    static string TempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "istools-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
