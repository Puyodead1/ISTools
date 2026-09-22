using ISTools.Core.IO;

namespace ISTools.Core.Inx;

/// <summary>Parses compiled InstallScript (aLuZ) files produced by InstallShield 6 through 12.</summary>
public static class InxReader
{
    public static InxFile Parse(byte[] input)
    {
        if (input.Length < InxFile.HeaderSize)
            throw new InvalidDataException("File is too small to be a compiled InstallScript (.inx).");

        var data = input;
        bool scrambled = false;
        uint signature = BitConverter.ToUInt32(data, 0);
        if (signature is not (InxFile.ALuZ or InxFile.KUtZ))
        {
            data = (byte[])input.Clone();
            uint seed = 0;
            IsCrypto.Decrypt(data, IsCrypto.ScriptKey, ref seed);
            signature = BitConverter.ToUInt32(data, 0);
            if (signature is not (InxFile.ALuZ or InxFile.KUtZ))
                throw new InvalidDataException("Not a compiled InstallScript: no aLuZ signature, plain or scrambled.");
            scrambled = true;
        }
        if (signature == InxFile.KUtZ)
            throw new NotSupportedException("kUtZ scripts (compiled with embedded debug info) are not supported yet.");

        var header = new ByteReader(data, InxFile.HeaderPrefixSize);
        int variablesOffset = (int)header.U32();
        int prototypesOffset = (int)header.U32();
        int typedefsOffset = (int)header.U32();
        int blocksOffset = (int)header.U32();
        int debugOffset = (int)header.U32();

        var file = new InxFile
        {
            HeaderPrefix = data.AsSpan(0, InxFile.HeaderPrefixSize).ToArray(),
            Scrambled = scrambled,
        };

        ReadStructs(new ByteReader(data, typedefsOffset), file);
        file.Globals = ReadDeclList(new ByteReader(data, variablesOffset));
        ReadPrototypes(new ByteReader(data, prototypesOffset), file);
        int codeEnd = ReadBlocks(data, blocksOffset, file);

        file.HasDebugInfo = debugOffset != 0;
        int trailerStart = file.HasDebugInfo ? debugOffset : codeEnd;
        if (trailerStart < data.Length)
            file.DebugInfo = data.AsSpan(trailerStart).ToArray();

        return file;
    }

    internal static DataDeclList ReadDeclList(ByteReader r)
    {
        var list = new DataDeclList { NumberCount = r.U16() };
        int objects = r.U16();
        for (int i = 0; i < objects; i++)
            list.Objects.Add(new ObjectDecl(r.U16(), r.U16()));
        list.StringCount = r.U16();
        int strings = r.U16();
        for (int i = 0; i < strings; i++)
            list.StringVars.Add(new StringDecl(r.U16(), r.U16()));
        return list;
    }

    static void ReadStructs(ByteReader r, InxFile file)
    {
        int count = r.U16();
        for (int i = 0; i < count; i++)
        {
            var s = new InxStruct();
            int members = r.U16();
            for (int m = 0; m < members; m++)
                s.Members.Add(new StructMember((ScriptType)r.U8(), r.U16(), r.InsString()));
            file.Structs.Add(s);
        }
    }

    static void ReadPrototypes(ByteReader r, InxFile file)
    {
        int count = r.U16();
        for (int i = 0; i < count; i++)
        {
            int start = r.Position;
            var p = new InxPrototype { Flags = (PrototypeFlags)r.U8() };
            file.Prototypes.Add(p);
            if (p.IsPredefined)
                continue;

            if (p.Flags.HasFlag(PrototypeFlags.Dll))
            {
                p.ReturnType = (ScriptType)r.U8();
                p.DllName = r.InsString();
                p.Name = r.InsString();
            }
            else if (p.Flags.HasFlag(PrototypeFlags.Internal))
            {
                p.ReturnType = (ScriptType)r.U8();
                p.Align = r.U16();
                p.Name = r.InsString();
            }
            else
            {
                throw new InvalidDataException($"Prototype {i} at 0x{start:X} has unknown flags 0x{(byte)p.Flags:X2}.");
            }

            p.BbId = r.U16();
            int args = r.U16();
            for (int a = 0; a < args; a++)
                p.Args.Add(new PrototypeArg((ScriptType)r.U8(), (ConcreteType)r.U8()));
        }
    }

    /// <returns>The end offset of the furthest block read.</returns>
    static int ReadBlocks(byte[] data, int tableOffset, InxFile file)
    {
        var table = new ByteReader(data, tableOffset);
        int count = table.U16();
        var addresses = new int[count];
        for (int i = 0; i < count; i++)
            addresses[i] = (int)table.U32();

        int end = table.Position;
        var endFuncByLocalsOffset = new Dictionary<int, InxAction>();
        var prologs = new List<(InxAction Action, int Target, int Relative)>();

        foreach (int address in addresses)
        {
            var r = new ByteReader(data, address);
            var block = new InxBasicBlock { Offset = address };
            int actions = r.U16();
            for (int i = 0; i < actions; i++)
                block.Actions.Add(ReadAction(r, endFuncByLocalsOffset, prologs));
            file.Blocks.Add(block);
            end = Math.Max(end, r.Position);
        }

        foreach (var (action, target, relative) in prologs)
        {
            if (endFuncByLocalsOffset.TryGetValue(target, out var endFunc))
            {
                action.EndFunc = endFunc;
                action.Locals = endFunc.Locals;
            }
            else
            {
                action.Locals = ReadDeclList(new ByteReader(data, target));
                action.RawPrologOffset = relative;
            }
        }

        return end;
    }

    static InxAction ReadAction(
        ByteReader r,
        Dictionary<int, InxAction> endFuncByLocalsOffset,
        List<(InxAction, int, int)> prologs)
    {
        int start = r.Position;
        var action = new InxAction((Opcode)r.U16()) { Offset = start };

        switch (action.Opcode)
        {
            case Opcode.DllCall:
            case Opcode.InternalCall:
                action.Operand = r.U16();
                ReadArgs(r, action, r.U16());
                break;

            case Opcode.IndirectStruct:
                action.Operand = r.U16();
                ReadArgs(r, action, 1);
                break;

            case Opcode.FuncProlog:
                action.Operand = r.U16();
                int tagOffset = r.Position;
                if (r.U8() != (byte)ArgKind.NumberConst)
                    throw new InvalidDataException($"FuncProlog at 0x{start:X} lacks its locals offset (tag at 0x{tagOffset:X}).");
                int relativeTo = r.Position;
                int relative = r.I32();
                prologs.Add((action, relativeTo + relative, relative));
                break;

            default:
                ReadArgs(r, action, r.U16());
                if (action.Opcode == Opcode.EndFunc)
                {
                    endFuncByLocalsOffset[r.Position] = action;
                    action.Locals = ReadDeclList(r);
                }
                break;
        }

        return action;
    }

    static void ReadArgs(ByteReader r, InxAction action, int count)
    {
        for (int i = 0; i < count; i++)
        {
            int at = r.Position;
            var kind = (ArgKind)r.U8();
            action.Args.Add(kind switch
            {
                ArgKind.StringVar or ArgKind.NumberVar or ArgKind.VariantVar => new InxArg(kind, r.I16()),
                ArgKind.StringConst => InxArg.Str(r.InsString()),
                ArgKind.NumberConst => InxArg.Num(r.I32()),
                _ => throw new InvalidDataException(
                    $"Unknown argument tag {(byte)kind} at 0x{at:X} (action {action.Opcode} at 0x{action.Offset:X})."),
            });
        }
    }
}
