using System.Text.RegularExpressions;
using ISTools.Core.Inx;
using ISTools.Core.IO;

namespace ISTools.Tests;

public class InxTests
{
    static byte[] Nfsu() => File.ReadAllBytes(Fixtures.Path("nfsu", "setup.inx"));

    [Fact]
    public void Parses_nfsu_setup()
    {
        var inx = InxReader.Parse(Nfsu());

        Assert.False(inx.Scrambled);
        Assert.StartsWith("Copyright (c) 1990-1999 Stirling Technologies", inx.Copyright);
        Assert.Equal(12, inx.Structs.Count);
        Assert.Equal(468, inx.Prototypes.Count);
        Assert.Equal(1344, inx.Blocks.Count);
        Assert.True(inx.HasDebugInfo);
    }

    [Fact]
    public void Every_prolog_links_to_an_endfunc()
    {
        var inx = InxReader.Parse(Nfsu());
        var prologs = inx.Blocks.SelectMany(b => b.Actions).Where(a => a.Opcode == Opcode.FuncProlog).ToList();

        Assert.Equal(300, prologs.Count);
        Assert.All(prologs, p => Assert.NotNull(p.EndFunc));
    }

    [Fact]
    public void Round_trips_byte_identical()
    {
        var original = Nfsu();
        Assert.Equal(original, InxReader.Parse(original).ToBytes());
    }

    [Fact]
    public void Round_trips_scrambled_file()
    {
        var scrambled = Nfsu();
        uint seed = 0;
        IsCrypto.Encrypt(scrambled, IsCrypto.ScriptKey, ref seed);

        var inx = InxReader.Parse(scrambled);

        Assert.True(inx.Scrambled);
        Assert.Equal(scrambled, inx.ToBytes());
    }

    [Fact]
    public void Edited_string_rewrites_consistently()
    {
        var inx = InxReader.Parse(Nfsu());
        var (action, index) = FindStringConst(inx, "1.0.0");
        action.Args[index] = InxArg.Str("0.0.0-patched-longer");

        var reparsed = InxReader.Parse(inx.ToBytes());

        Assert.Equal(inx.Blocks.Count, reparsed.Blocks.Count);
        FindStringConst(reparsed, "0.0.0-patched-longer");
        Assert.All(
            reparsed.Blocks.SelectMany(b => b.Actions).Where(a => a.Opcode == Opcode.FuncProlog),
            p => Assert.NotNull(p.EndFunc));
    }

    [Fact]
    public void Disassembly_shows_the_oem_revision_check()
    {
        var text = Disassembler.Disassemble(InxReader.Parse(Nfsu()));

        Assert.Contains("\"RUNTIMEOEMREV\"", text);
        Assert.Contains(".prototypes", text);
    }

    [Fact]
    public void Assembly_round_trips_byte_identical()
    {
        var original = Nfsu();
        var text = Disassembler.Disassemble(InxReader.Parse(original));

        Assert.Equal(original, Assembler.Assemble(text).ToBytes());
    }

    [Fact]
    public void Assembly_round_trips_scrambled_file()
    {
        var scrambled = Nfsu();
        uint seed = 0;
        IsCrypto.Encrypt(scrambled, IsCrypto.ScriptKey, ref seed);
        var text = Disassembler.Disassemble(InxReader.Parse(scrambled), includeOffsets: false);

        Assert.Contains("scrambled yes", text);
        Assert.Equal(scrambled, Assembler.Assemble(text).ToBytes());
    }

    [Fact]
    public void Inserted_block_keeps_jumps_and_bodies_on_their_labels()
    {
        var original = InxReader.Parse(Nfsu());
        var text = Disassembler.Disassemble(original).Replace("\nbb_1:", "\nadded:\n    nop\nbb_1:");

        var patched = InxReader.Parse(Assembler.Assemble(text).ToBytes());

        Assert.Equal(original.Blocks.Count + 1, patched.Blocks.Count);
        Assert.Equal([Opcode.Nop], patched.Blocks[1].Actions.Select(a => a.Opcode));
        int Shift(int block) => block >= 1 ? block + 1 : block;
        for (int b = 0; b < original.Blocks.Count; b++)
        {
            var before = original.Blocks[b].Actions;
            var after = patched.Blocks[Shift(b)].Actions;
            Assert.Equal(before.Count, after.Count);
            for (int i = 0; i < before.Count; i++)
            {
                int jumps = before[i].Opcode switch { Opcode.If or Opcode.Goto => 1, Opcode.Try => 2, _ => 0 };
                for (int j = 0; j < jumps; j++)
                    Assert.Equal(Shift(b + before[i].Args[j].Number), Shift(b) + after[i].Args[j].Number);
            }
        }
        for (int p = 0; p < original.Prototypes.Count; p++)
        {
            if (original.Prototypes[p].HasBody)
                Assert.Equal(Shift(original.Prototypes[p].BbId), patched.Prototypes[p].BbId);
        }
    }

    [Fact]
    public void Assembler_reports_line_numbers()
    {
        var text = Disassembler.Disassemble(InxReader.Parse(Nfsu()));
        var lines = text.Split('\n');
        int at = Array.FindIndex(lines, l => l.TrimStart().StartsWith("goto @"));
        lines[at] = "    goto @nowhere";

        var e = Assert.Throws<AssemblyException>(() => Assembler.Assemble(string.Join('\n', lines)));
        Assert.Equal(at + 1, e.Line);
    }

    [Fact]
    public void Decompiles_functions_to_readable_script()
    {
        var inx = InxReader.Parse(Nfsu());
        var text = Decompiler.Decompile(inx);

        Assert.Contains("\"RUNTIMEOEMREV\"", text);
        Assert.Contains("OLD_PQI_WARNING", text);
        Assert.Contains("abort;", text);
        Assert.Equal(inx.Prototypes.Where(p => p.HasBody).Select(p => (int)p.BbId).Distinct().Count(),
            text.Split('\n').Count(l => l.StartsWith("function ") || l.StartsWith("program ")));
        Assert.DoesNotContain("__op_", text);
        Assert.DoesNotContain("__assign", text);
        Assert.DoesNotContain("__if", text);
    }

    [Fact]
    public void Decompiled_script_compiles_back_to_the_same_script()
    {
        var text = Decompiler.Decompile(InxReader.Parse(Nfsu()));

        var rebuilt = Decompiler.Decompile(InxReader.Parse(Compiler.Compile(text).ToBytes()));

        // Compiled code splits its blocks at every jump, so labels and block comments move; the code does not.
        Assert.Equal(Canonical(text), Canonical(rebuilt));
    }

    [Fact]
    public void Compiler_reports_line_numbers()
    {
        var lines = Decompiler.Decompile(InxReader.Parse(Nfsu())).Split('\n');
        int at = Array.FindIndex(lines, l => l.TrimStart().StartsWith("abort;"));
        lines[at] = "    NoSuchFunction(1);";

        var e = Assert.Throws<CompileException>(() => Compiler.Compile(string.Join('\n', lines)));
        Assert.Equal(at + 1, e.Line);
    }

    /// <summary>Drops comments and renumbers block labels by first use, leaving only the code itself.</summary>
    static string Canonical(string script)
    {
        var labels = new Dictionary<string, string>();
        return string.Join('\n', script.Split('\n')
            .Select(l => Regex.Replace(l, "//.*", "").TrimEnd())
            .Where(l => l.Trim().Length > 0)
            .Select(l => Regex.Replace(l, @"label_bb\d+", m =>
                labels.TryGetValue(m.Value, out var name) ? name : labels[m.Value] = $"L{labels.Count}")));
    }

    [Fact]
    public void Crypto_round_trips()
    {
        var plain = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        var buffer = (byte[])plain.Clone();
        uint e = 7, d = 7;
        IsCrypto.Encrypt(buffer, IsCrypto.CabKey, ref e);
        IsCrypto.Decrypt(buffer, IsCrypto.CabKey, ref d);
        Assert.Equal(plain, buffer);
    }

    static (InxAction Action, int Index) FindStringConst(InxFile inx, string text)
    {
        foreach (var action in inx.Blocks.SelectMany(b => b.Actions))
        {
            int i = action.Args.FindIndex(a => a.Kind == ArgKind.StringConst && a.Text == text);
            if (i >= 0)
                return (action, i);
        }
        throw new Xunit.Sdk.XunitException($"String constant \"{text}\" not found.");
    }
}
