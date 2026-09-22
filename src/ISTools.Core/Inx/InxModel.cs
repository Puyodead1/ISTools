using System.Text;

namespace ISTools.Core.Inx;

public enum Opcode : ushort
{
    Nop = 1,
    Abort = 2,
    Exit = 3,
    If = 4,
    Goto = 5,
    Assign = 6,
    Add = 7,
    Mod = 8,
    Lt = 9,
    Gt = 10,
    Le = 11,
    Ge = 12,
    Eq = 13,
    Ne = 14,
    Sub = 15,
    Mul = 16,
    Div = 17,
    BitAnd = 18,
    BitOr = 19,
    BitXor = 20,
    BitNot = 21,
    Shl = 22,
    Shr = 23,
    LogAnd = 24,
    LogOr = 25,
    AddressOf = 26,
    Deref = 27,
    IndirectStruct = 28,
    SetByte = 29,
    GetByte = 30,
    DllCall = 32,
    InternalCall = 33,
    FuncProlog = 34,
    Return = 35,
    Return36 = 36,
    Return37 = 37,
    EndFunc = 38,
    Nop39 = 39,
    StrLength = 40,
    StrSub = 41,
    StrFind = 42,
    StrCompare = 43,
    StrToNum = 44,
    NumToStr = 45,
    Handler = 46,
    HandlerEx = 47,
    DoHandler = 48,
    Resize = 49,
    SizeOf = 50,
    PropPut = 51,
    PropPutRef = 52,
    PropGet = 53,
    Try = 54,
    EndTry = 55,
    EndCatch = 56,
    UseDll = 57,
    UnUseDll = 58,
    BindVariable = 59,
    AddressOfWide = 60,
}

public enum ArgKind : byte
{
    StringVar = 4,
    NumberVar = 5,
    StringConst = 6,
    NumberConst = 7,
    VariantVar = 8,
}

/// <summary>An action operand. Variables carry their signed 16-bit id in <see cref="Number"/>.</summary>
public readonly record struct InxArg(ArgKind Kind, int Number, string? Text = null)
{
    public static InxArg StringVar(short id) => new(ArgKind.StringVar, id);
    public static InxArg NumberVar(short id) => new(ArgKind.NumberVar, id);
    public static InxArg VariantVar(short id) => new(ArgKind.VariantVar, id);
    public static InxArg Str(string text) => new(ArgKind.StringConst, 0, text);
    public static InxArg Num(int value) => new(ArgKind.NumberConst, value);

    public bool IsVariable => Kind is ArgKind.StringVar or ArgKind.NumberVar or ArgKind.VariantVar;
}

public sealed class InxAction
{
    public InxAction(Opcode opcode) => Opcode = opcode;

    public Opcode Opcode { get; set; }

    /// <summary>
    /// DllCall/InternalCall: prototype index. IndirectStruct: struct index.
    /// FuncProlog: the operand-count field, which is normally zero.
    /// </summary>
    public ushort Operand { get; set; }

    public List<InxArg> Args { get; } = [];

    /// <summary>EndFunc: the local declarations stored right after it. FuncProlog: the list its offset points at.</summary>
    public DataDeclList? Locals { get; set; }

    /// <summary>FuncProlog: the EndFunc whose locals it references.</summary>
    public InxAction? EndFunc { get; set; }

    /// <summary>FuncProlog whose target is not an EndFunc's locals: the original relative offset, written back verbatim.</summary>
    public int? RawPrologOffset { get; set; }

    /// <summary>File offset the action was read from, or -1 for actions created in memory.</summary>
    public int Offset { get; set; } = -1;
}

public sealed class InxBasicBlock
{
    public List<InxAction> Actions { get; } = [];
    public int Offset { get; set; } = -1;
}

/// <summary>Object declaration: VB variant type flags (0x2000 = array) plus element count or struct id.</summary>
public readonly record struct ObjectDecl(ushort Flags, ushort Extra)
{
    public bool IsArray => (Flags & 0x2000) != 0;
}

public readonly record struct StringDecl(ushort VarId, ushort Size);

public sealed class DataDeclList
{
    public ushort NumberCount { get; set; }
    public List<ObjectDecl> Objects { get; } = [];
    public ushort StringCount { get; set; }
    public List<StringDecl> StringVars { get; } = [];
}

[Flags]
public enum PrototypeFlags : byte
{
    None = 0,
    Dll = 0x01,
    Internal = 0x02,
    Predefined = 0x04,
    Exported = 0x08,
    Stdcall = 0x10,
    GetProperty = 0x20,
    SetProperty = 0x40,
    VarArgs = 0x80,
}

public enum ScriptType : byte
{
    String = 0,
    Char = 1,
    Short = 2,
    Int = 3,
    Long = 4,
    Pointer = 5,
    Bool = 6,
    Hwnd = 7,
    Void = 8,
    Struct = 9,
    Object = 10,
    Binary = 11,
    WString = 12,
    WPointer = 13,
}

public enum ConcreteType : byte
{
    StrPtr = 2,
    NumPtr = 3,
    ObjPtr = 4,
    Str = 5,
    Num = 6,
    Obj = 7,
}

public readonly record struct PrototypeArg(ScriptType Type, ConcreteType Concrete);

public sealed class InxPrototype
{
    public PrototypeFlags Flags { get; set; }
    public ScriptType ReturnType { get; set; }
    public string DllName { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Internal prototypes only: a u16 field of unknown purpose, preserved as-is.</summary>
    public ushort Align { get; set; }
    public ushort BbId { get; set; }
    public List<PrototypeArg> Args { get; } = [];

    public bool IsPredefined => Flags.HasFlag(PrototypeFlags.Predefined);
    public bool IsDll => !IsPredefined && Flags.HasFlag(PrototypeFlags.Dll);
    public bool HasBody => !IsPredefined && !IsDll && BbId != 0xFFFF;
}

public readonly record struct StructMember(ScriptType Type, ushort RepCount, string Name);

public sealed class InxStruct
{
    public List<StructMember> Members { get; } = [];
}

public sealed class InxFile
{
    /// <summary>"aLuZ" read as a little-endian u32.</summary>
    public const uint ALuZ = 0x5A754C61;
    /// <summary>"kUtZ" read as a little-endian u32.</summary>
    public const uint KUtZ = 0x5A74556B;
    public const int HeaderSize = 0x7C;
    /// <summary>Header bytes before the five section offsets (signature, copyright, unknown fields).</summary>
    public const int HeaderPrefixSize = 0x68;

    public byte[] HeaderPrefix { get; set; } = new byte[HeaderPrefixSize];
    public bool Scrambled { get; set; }
    public DataDeclList Globals { get; set; } = new();
    public List<InxStruct> Structs { get; } = [];
    public List<InxPrototype> Prototypes { get; } = [];
    public List<InxBasicBlock> Blocks { get; } = [];
    public bool HasDebugInfo { get; set; }
    /// <summary>Everything from the debug-info offset to end of file, kept verbatim.</summary>
    public byte[] DebugInfo { get; set; } = [];

    public string Copyright
    {
        get
        {
            var s = Encoding.Latin1.GetString(HeaderPrefix, 6, 80);
            int nul = s.IndexOf('\0');
            return nul < 0 ? s : s[..nul];
        }
    }

    public static InxFile Load(string path) => InxReader.Parse(File.ReadAllBytes(path));

    public byte[] ToBytes() => InxWriter.Write(this);

    public void Save(string path) => File.WriteAllBytes(path, ToBytes());

    public string PrototypeName(int index)
    {
        if (index < 0 || index >= Prototypes.Count)
            return $"proto_{index}";
        var p = Prototypes[index];
        if (p.IsPredefined)
            return $"predefined_{index}";
        if (p.IsDll)
            return $"{p.DllName}.{p.Name}";
        return p.Name.Length > 0 ? p.Name : $"func_{index}";
    }
}
