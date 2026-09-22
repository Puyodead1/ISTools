using System.Globalization;
using System.Text;

namespace ISTools.Core.Inx;

/// <summary>
/// Writes an <see cref="InxFile"/> as ISTools assembly text. The format is lossless:
/// <see cref="Assembler.Assemble"/> turns an unedited listing back into a byte-identical file.
/// </summary>
public static class Disassembler
{
    const int BytesPerLine = 32;

    public static string Disassemble(InxFile file, bool includeOffsets = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine("; ISTools InstallScript assembly (reassemble with: istools inx asm <file> -o setup.inx)");
        sb.AppendLine($"; {file.Copyright}");
        sb.AppendLine(";");
        sb.AppendLine("; Blocks are labels. if/goto targets and prototype bodies refer to labels, so blocks");
        sb.AppendLine("; can be added, removed or renamed. `if @target, cond` jumps to @target when cond is false.");
        sb.AppendLine("; `try @catch, @end` names the first block of the catch part and the block after endcatch.");
        sb.AppendLine("; Trailing hex numbers in comments are the original file offsets.");
        sb.AppendLine();

        sb.AppendLine(".header");
        WriteBytes(sb, file.HeaderPrefix);
        sb.AppendLine();

        sb.AppendLine(".options");
        sb.AppendLine($"scrambled {(file.Scrambled ? "yes" : "no")}");
        sb.AppendLine();

        sb.AppendLine(".globals");
        WriteDecl(sb, file.Globals, "");
        sb.AppendLine();

        WriteStructs(sb, file);
        WritePrototypes(sb, file);
        WriteCode(sb, file, includeOffsets);

        sb.AppendLine(file.HasDebugInfo ? ".trailer debug" : ".trailer");
        WriteBytes(sb, file.DebugInfo);
        return sb.ToString();
    }

    static void WriteBytes(StringBuilder sb, byte[] bytes)
    {
        for (int i = 0; i < bytes.Length; i += BytesPerLine)
            sb.AppendLine($"bytes {Convert.ToHexString(bytes, i, Math.Min(BytesPerLine, bytes.Length - i))}");
    }

    static void WriteDecl(StringBuilder sb, DataDeclList decl, string indent)
    {
        sb.AppendLine($"{indent}decl numbers={decl.NumberCount} strings={decl.StringCount}");
        for (int i = 0; i < decl.Objects.Count; i++)
        {
            var o = decl.Objects[i];
            string note = o.IsArray ? $"array of {o.Extra}" : $"struct {(short)o.Extra}";
            sb.AppendLine($"{indent}object flags=0x{o.Flags:X4} extra={o.Extra}".PadRight(48) + $" ; object {i}: {note}");
        }
        foreach (var s in decl.StringVars)
            sb.AppendLine($"{indent}string id={s.VarId} size={s.Size}");
    }

    static void WriteStructs(StringBuilder sb, InxFile file)
    {
        sb.AppendLine(".structs");
        for (int i = 0; i < file.Structs.Count; i++)
        {
            sb.AppendLine($"struct ; {i}");
            foreach (var m in file.Structs[i].Members)
                sb.AppendLine($"    member {TypeName(m.Type)} {m.RepCount} {Quote(m.Name)}");
            sb.AppendLine("end");
        }
        sb.AppendLine();
    }

    static void WritePrototypes(StringBuilder sb, InxFile file)
    {
        sb.AppendLine(".prototypes");
        for (int i = 0; i < file.Prototypes.Count; i++)
        {
            var p = file.Prototypes[i];
            var line = new StringBuilder("proto ");
            if (p.IsPredefined)
            {
                line.Append($"predefined flags=0x{(byte)p.Flags:X2}");
            }
            else
            {
                line.Append(p.IsDll ? "dll" : "internal");
                line.Append($" flags=0x{(byte)p.Flags:X2} ret={TypeName(p.ReturnType)}");
                if (p.IsDll)
                    line.Append($" dll={Quote(p.DllName)}");
                else
                    line.Append($" align={p.Align}");
                line.Append($" name={Quote(p.Name)}");
                line.Append($" body={(p.BbId < file.Blocks.Count ? $"@bb_{p.BbId}" : p.BbId.ToString(CultureInfo.InvariantCulture))}");
                line.Append(" args=(");
                line.Append(string.Join(", ", p.Args.Select(a => $"{TypeName(a.Type)}:{ConcreteName(a.Concrete)}")));
                line.Append(')');
            }
            sb.AppendLine($"{line.ToString().PadRight(96)} ; #{i} {file.PrototypeName(i)}");
        }
        sb.AppendLine();
    }

    static void WriteCode(StringBuilder sb, InxFile file, bool includeOffsets)
    {
        var functionStarts = new Dictionary<int, List<int>>();
        for (int i = 0; i < file.Prototypes.Count; i++)
        {
            var p = file.Prototypes[i];
            if (p.HasBody && p.BbId < file.Blocks.Count)
            {
                if (!functionStarts.TryGetValue(p.BbId, out var list))
                    functionStarts[p.BbId] = list = [];
                list.Add(i);
            }
        }

        var all = file.Blocks.SelectMany(b => b.Actions).ToList();
        var endFuncOrdinal = new Dictionary<InxAction, int>(ReferenceEqualityComparer.Instance);
        foreach (var a in all.Where(a => a.Opcode == Opcode.EndFunc))
            endFuncOrdinal[a] = endFuncOrdinal.Count;
        var nextEndFunc = new Dictionary<InxAction, InxAction?>(ReferenceEqualityComparer.Instance);
        InxAction? upcoming = null;
        for (int i = all.Count - 1; i >= 0; i--)
        {
            if (all[i].Opcode == Opcode.EndFunc)
                upcoming = all[i];
            else if (all[i].Opcode == Opcode.FuncProlog)
                nextEndFunc[all[i]] = upcoming;
        }

        sb.AppendLine(".code");
        for (int b = 0; b < file.Blocks.Count; b++)
        {
            var block = file.Blocks[b];
            if (functionStarts.TryGetValue(b, out var protos))
            {
                sb.AppendLine();
                sb.AppendLine($"; ---- function {string.Join(", ", protos.Select(p => $"{file.PrototypeName(p)} (#{p})"))}");
            }

            sb.AppendLine($"bb_{b}:");
            foreach (var action in block.Actions)
            {
                var text = "    " + FormatAction(file, b, action, nextEndFunc, endFuncOrdinal);
                var comments = new List<string>();
                if (includeOffsets && action.Offset >= 0)
                    comments.Add(action.Offset.ToString("X", CultureInfo.InvariantCulture));
                if (action.Opcode is Opcode.InternalCall or Opcode.DllCall)
                    comments.Add(file.PrototypeName(action.Operand));
                sb.AppendLine(comments.Count == 0 ? text : $"{text.PadRight(60)} ; {string.Join(' ', comments)}");

                if (action.Opcode == Opcode.EndFunc)
                    WriteDecl(sb, action.Locals ?? new DataDeclList(), "        ");
            }
        }
        sb.AppendLine();
    }

    static string FormatAction(
        InxFile file,
        int blockIndex,
        InxAction action,
        Dictionary<InxAction, InxAction?> nextEndFunc,
        Dictionary<InxAction, int> endFuncOrdinal)
    {
        string name = Mnemonic(action.Opcode);
        switch (action.Opcode)
        {
            case Opcode.DllCall:
            case Opcode.InternalCall:
            case Opcode.IndirectStruct:
                return $"{name} #{action.Operand} ({FormatArgs(file, blockIndex, action, 0)})";

            case Opcode.FuncProlog:
            {
                var parts = new List<string> { name };
                if (action.Operand != 0)
                    parts.Add($"operand={action.Operand}");
                if (action.EndFunc is null)
                    parts.Add($"raw={action.RawPrologOffset}");
                else if (!ReferenceEquals(nextEndFunc.GetValueOrDefault(action), action.EndFunc))
                    parts.Add($"endfunc={endFuncOrdinal[action.EndFunc]}");
                return string.Join(' ', parts);
            }
        }

        int jumps = action.Opcode switch { Opcode.If or Opcode.Goto => 1, Opcode.Try => 2, _ => 0 };
        var args = FormatArgs(file, blockIndex, action, jumps);
        return args.Length == 0 ? name : $"{name} {args}";
    }

    static string FormatArgs(InxFile file, int blockIndex, InxAction action, int jumpArgs)
    {
        var parts = new List<string>(action.Args.Count);
        for (int i = 0; i < action.Args.Count; i++)
        {
            var arg = action.Args[i];
            if (i < jumpArgs && arg.Kind == ArgKind.NumberConst)
            {
                long target = (long)blockIndex + arg.Number;
                if (target >= 0 && target < file.Blocks.Count)
                {
                    parts.Add($"@bb_{target}");
                    continue;
                }
            }
            parts.Add(FormatArg(arg));
        }
        return string.Join(", ", parts);
    }

    public static string Mnemonic(Opcode opcode) =>
        Enum.IsDefined(opcode) ? opcode.ToString().ToLowerInvariant() : $"op_{(ushort)opcode}";

    public static string FormatArg(InxArg arg) => arg.Kind switch
    {
        ArgKind.StringVar => $"s{arg.Number}",
        ArgKind.NumberVar => $"n{arg.Number}",
        ArgKind.VariantVar => $"v{arg.Number}",
        ArgKind.NumberConst => arg.Number.ToString(CultureInfo.InvariantCulture),
        ArgKind.StringConst => Quote(arg.Text ?? ""),
        _ => $"?{(byte)arg.Kind}",
    };

    public static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    // Script strings are single bytes; escape anything that isn't plain printable ASCII.
                    if (c < 0x20 || c > 0x7E)
                        sb.Append($"\\x{(int)c:X2}");
                    else
                        sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }

    public static string TypeName(ScriptType t) =>
        Enum.IsDefined(t) ? t.ToString().ToLowerInvariant() : $"type_{(byte)t}";

    public static string ConcreteName(ConcreteType t) =>
        Enum.IsDefined(t) ? t.ToString().ToLowerInvariant() : $"c_{(byte)t}";
}
