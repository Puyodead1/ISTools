using ISTools.Core.IO;

namespace ISTools.Core.Inx;

/// <summary>
/// Serializes an <see cref="InxFile"/>. Sections are laid out in the order the InstallShield
/// compiler uses (globals, structs, prototypes, block table, blocks, debug info), so an
/// unmodified file written back is byte-identical.
/// </summary>
public static class InxWriter
{
    public static byte[] Write(InxFile file)
    {
        if (file.HeaderPrefix.Length != InxFile.HeaderPrefixSize)
            throw new InvalidDataException($"Header prefix must be exactly {InxFile.HeaderPrefixSize} bytes.");

        var w = new ByteWriter();
        w.Bytes(file.HeaderPrefix);
        int offsetsAt = w.Position;
        for (int i = 0; i < 5; i++)
            w.U32(0);

        int variables = w.Position;
        WriteDeclList(w, file.Globals);

        int typedefs = w.Position;
        WriteStructs(w, file);

        int prototypes = w.Position;
        WritePrototypes(w, file);

        int blocks = w.Position;
        WriteBlocks(w, file);

        int debug = file.HasDebugInfo ? w.Position : 0;
        w.Bytes(file.DebugInfo);

        w.PatchU32(offsetsAt, (uint)variables);
        w.PatchU32(offsetsAt + 4, (uint)prototypes);
        w.PatchU32(offsetsAt + 8, (uint)typedefs);
        w.PatchU32(offsetsAt + 12, (uint)blocks);
        w.PatchU32(offsetsAt + 16, (uint)debug);

        var bytes = w.ToArray();
        if (file.Scrambled)
        {
            uint seed = 0;
            IsCrypto.Encrypt(bytes, IsCrypto.ScriptKey, ref seed);
        }
        return bytes;
    }

    static void WriteDeclList(ByteWriter w, DataDeclList list)
    {
        w.U16(list.NumberCount);
        w.U16(Count(list.Objects.Count, "object declarations"));
        foreach (var o in list.Objects)
        {
            w.U16(o.Flags);
            w.U16(o.Extra);
        }
        w.U16(list.StringCount);
        w.U16(Count(list.StringVars.Count, "string declarations"));
        foreach (var s in list.StringVars)
        {
            w.U16(s.VarId);
            w.U16(s.Size);
        }
    }

    static void WriteStructs(ByteWriter w, InxFile file)
    {
        w.U16(Count(file.Structs.Count, "structs"));
        foreach (var s in file.Structs)
        {
            w.U16(Count(s.Members.Count, "struct members"));
            foreach (var m in s.Members)
            {
                w.U8((byte)m.Type);
                w.U16(m.RepCount);
                w.InsString(m.Name);
            }
        }
    }

    static void WritePrototypes(ByteWriter w, InxFile file)
    {
        w.U16(Count(file.Prototypes.Count, "prototypes"));
        foreach (var p in file.Prototypes)
        {
            w.U8((byte)p.Flags);
            if (p.IsPredefined)
                continue;

            w.U8((byte)p.ReturnType);
            if (p.IsDll)
            {
                w.InsString(p.DllName);
                w.InsString(p.Name);
            }
            else
            {
                w.U16(p.Align);
                w.InsString(p.Name);
            }
            w.U16(p.BbId);
            w.U16(Count(p.Args.Count, "prototype arguments"));
            foreach (var a in p.Args)
            {
                w.U8((byte)a.Type);
                w.U8((byte)a.Concrete);
            }
        }
    }

    static void WriteBlocks(ByteWriter w, InxFile file)
    {
        w.U16(Count(file.Blocks.Count, "basic blocks"));
        int tableAt = w.Position;
        foreach (var _ in file.Blocks)
            w.U32(0);

        var localsOffsets = new Dictionary<InxAction, int>(ReferenceEqualityComparer.Instance);
        var prologPatches = new List<(InxAction Action, int PatchAt)>();

        for (int i = 0; i < file.Blocks.Count; i++)
        {
            w.PatchU32(tableAt + i * 4, (uint)w.Position);
            var block = file.Blocks[i];
            w.U16(Count(block.Actions.Count, "actions in a block"));
            foreach (var action in block.Actions)
                WriteAction(w, action, localsOffsets, prologPatches);
        }

        foreach (var (action, patchAt) in prologPatches)
        {
            int relative;
            if (action.EndFunc is not null)
            {
                if (!localsOffsets.TryGetValue(action.EndFunc, out int target))
                    throw new InvalidDataException("A FuncProlog references an EndFunc that is no longer in any block.");
                relative = target - patchAt;
            }
            else
            {
                relative = action.RawPrologOffset
                    ?? throw new InvalidDataException("A FuncProlog has neither an EndFunc nor a raw locals offset.");
            }
            w.PatchI32(patchAt, relative);
        }
    }

    static void WriteAction(
        ByteWriter w,
        InxAction action,
        Dictionary<InxAction, int> localsOffsets,
        List<(InxAction, int)> prologPatches)
    {
        w.U16((ushort)action.Opcode);
        switch (action.Opcode)
        {
            case Opcode.DllCall:
            case Opcode.InternalCall:
                w.U16(action.Operand);
                w.U16(Count(action.Args.Count, "call arguments"));
                WriteArgs(w, action);
                break;

            case Opcode.IndirectStruct:
                if (action.Args.Count != 1)
                    throw new InvalidDataException("IndirectStruct takes exactly one argument.");
                w.U16(action.Operand);
                WriteArgs(w, action);
                break;

            case Opcode.FuncProlog:
                w.U16(action.Operand);
                w.U8((byte)ArgKind.NumberConst);
                prologPatches.Add((action, w.Position));
                w.I32(0);
                break;

            default:
                w.U16(Count(action.Args.Count, "arguments"));
                WriteArgs(w, action);
                if (action.Opcode == Opcode.EndFunc)
                {
                    localsOffsets[action] = w.Position;
                    WriteDeclList(w, action.Locals ?? new DataDeclList());
                }
                break;
        }
    }

    static void WriteArgs(ByteWriter w, InxAction action)
    {
        foreach (var arg in action.Args)
        {
            w.U8((byte)arg.Kind);
            switch (arg.Kind)
            {
                case ArgKind.StringVar:
                case ArgKind.NumberVar:
                case ArgKind.VariantVar:
                    w.I16(checked((short)arg.Number));
                    break;
                case ArgKind.StringConst:
                    w.InsString(arg.Text ?? "");
                    break;
                case ArgKind.NumberConst:
                    w.I32(arg.Number);
                    break;
                default:
                    throw new InvalidDataException($"Unknown argument kind {(byte)arg.Kind}.");
            }
        }
    }

    static ushort Count(int count, string what) =>
        count <= ushort.MaxValue
            ? (ushort)count
            : throw new InvalidDataException($"Too many {what}: {count} (max 65535).");
}
