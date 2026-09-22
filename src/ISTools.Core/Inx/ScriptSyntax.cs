using System.Text.RegularExpressions;

namespace ISTools.Core.Inx;

/// <summary>Keywords, builtin names and type spellings shared by <see cref="Decompiler"/> and <see cref="Compiler"/>.</summary>
static partial class ScriptSyntax
{
    public static readonly ObjectDecl VariantDecl = new(0, 0xFFFF);
    public static readonly ObjectDecl ObjectTypeDecl = new(9, 0xFFFF);
    public const ushort StructDeclFlags = 9;
    public const ushort VariantArrayFlags = 0x200C;

    /// <summary>Builtins that leave their result in LAST_RESULT.</summary>
    public static readonly (string Name, Opcode Opcode)[] ValueBuiltins =
    [
        ("StrLength", Opcode.StrLength),
        ("StrFind", Opcode.StrFind),
        ("StrCompare", Opcode.StrCompare),
        ("SizeOf", Opcode.SizeOf),
        ("__DoHandler", Opcode.DoHandler),
    ];

    /// <summary>Builtins used as statements. <c>WritesFirst</c>: the first argument receives the result.</summary>
    public static readonly (string Name, Opcode Opcode, bool WritesFirst)[] StatementBuiltins =
    [
        ("StrSub", Opcode.StrSub, true),
        ("StrToNum", Opcode.StrToNum, true),
        ("NumToStr", Opcode.NumToStr, true),
        ("Resize", Opcode.Resize, true),
        ("UseDLL", Opcode.UseDll, false),
        ("UnUseDLL", Opcode.UnUseDll, false),
    ];

    static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "then", "else", "elseif", "endif", "while", "endwhile", "goto", "return", "abort", "exit",
        "try", "catch", "endcatch", "set", "begin", "end", "function", "program", "prototype", "export",
        "typedef", "alias", "BYREF", "LAST_RESULT", "VARIANT", "DECL",
        "STRING", "CHAR", "SHORT", "INT", "LONG", "NUMBER", "POINTER", "BOOL", "HWND", "VOID", "STRUCT",
        "OBJECT", "BINARY", "WSTRING", "WPOINTER",
    };

    public static readonly HashSet<string> NumberDeclWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "NUMBER", "LONG", "INT", "SHORT", "CHAR", "BOOL", "HWND", "POINTER",
    };

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex("^proto_([0-9]+)$", RegexOptions.IgnoreCase)]
    public static partial Regex ProtoIndexName();

    [GeneratedRegex("^func_[0-9]+$", RegexOptions.IgnoreCase)]
    public static partial Regex UnnamedFunctionName();

    [GeneratedRegex("^STRUCT([0-9]+)$", RegexOptions.IgnoreCase)]
    public static partial Regex StructIndexName();

    [GeneratedRegex("^TYPE([0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RawTypeName();

    [GeneratedRegex("^(dllcall|internalcall|indirectstruct)_([0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RawOperandMnemonic();

    [GeneratedRegex("^op_([0-9]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RawOpcodeMnemonic();

    public static bool IsIdentifier(string s) => IdentifierPattern().IsMatch(s);

    public static bool IsReserved(string name) =>
        Keywords.Contains(name)
        || ValueBuiltins.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        || StatementBuiltins.Any(b => b.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        || ProtoIndexName().IsMatch(name)
        || TryParseRaw(name, out _, out _);

    /// <summary>Parses the <c>__mnemonic</c> / <c>__mnemonic_operand</c> form used for actions with no source syntax.</summary>
    public static bool TryParseRaw(string name, out Opcode opcode, out ushort operand)
    {
        opcode = default;
        operand = 0;
        if (!name.StartsWith("__", StringComparison.Ordinal) || name.Length < 3 || !char.IsAsciiLetter(name[2]))
            return false;
        var body = name[2..];
        if (RawOperandMnemonic().Match(body) is { Success: true } withOperand
            && ushort.TryParse(withOperand.Groups[2].Value, out operand))
            return Enum.TryParse(withOperand.Groups[1].Value, true, out opcode);
        if (RawOpcodeMnemonic().Match(body) is { Success: true } numbered
            && ushort.TryParse(numbered.Groups[1].Value, out var code))
        {
            opcode = (Opcode)code;
            return true;
        }
        return Enum.TryParse(body, true, out opcode) && Enum.IsDefined(opcode);
    }

    public static string TypeKeyword(ScriptType t, bool dll) => t switch
    {
        ScriptType.String => "STRING",
        ScriptType.Char => "CHAR",
        ScriptType.Short => "SHORT",
        ScriptType.Int => "INT",
        ScriptType.Long => dll ? "LONG" : "NUMBER",
        ScriptType.Pointer => "POINTER",
        ScriptType.Bool => "BOOL",
        ScriptType.Hwnd => "HWND",
        ScriptType.Void => "void",
        ScriptType.Struct => "STRUCT",
        ScriptType.Object => "OBJECT",
        ScriptType.Binary => "BINARY",
        ScriptType.WString => "WSTRING",
        ScriptType.WPointer => "WPOINTER",
        _ => $"TYPE{(byte)t}",
    };

    public static bool TryParseType(string word, out ScriptType type)
    {
        type = word.ToUpperInvariant() switch
        {
            "STRING" => ScriptType.String,
            "CHAR" => ScriptType.Char,
            "SHORT" => ScriptType.Short,
            "INT" => ScriptType.Int,
            "LONG" or "NUMBER" => ScriptType.Long,
            "POINTER" => ScriptType.Pointer,
            "BOOL" => ScriptType.Bool,
            "HWND" => ScriptType.Hwnd,
            "VOID" => ScriptType.Void,
            "STRUCT" => ScriptType.Struct,
            "OBJECT" => ScriptType.Object,
            "BINARY" => ScriptType.Binary,
            "WSTRING" => ScriptType.WString,
            "WPOINTER" => ScriptType.WPointer,
            _ => (ScriptType)0xFF,
        };
        if ((byte)type != 0xFF)
            return true;
        if (RawTypeName().Match(word) is { Success: true } m && byte.TryParse(m.Groups[1].Value, out var raw))
        {
            type = (ScriptType)raw;
            return true;
        }
        return false;
    }

    /// <summary>The storage kind the compiler gives an argument of this type; BYREF picks the pointer form.</summary>
    public static ConcreteType DefaultConcrete(ScriptType type, bool byRef) => type switch
    {
        ScriptType.String or ScriptType.WString or ScriptType.Binary => byRef ? ConcreteType.StrPtr : ConcreteType.Str,
        ScriptType.Object => byRef ? ConcreteType.ObjPtr : ConcreteType.Obj,
        _ => byRef ? ConcreteType.NumPtr : ConcreteType.Num,
    };

    public static bool IsByRef(ConcreteType c) => c is ConcreteType.StrPtr or ConcreteType.NumPtr or ConcreteType.ObjPtr;

    /// <summary>0 = string, 1 = number, 2 = object/variant.</summary>
    public static int KindIndex(ArgKind kind) => kind switch
    {
        ArgKind.StringVar => 0,
        ArgKind.NumberVar => 1,
        _ => 2,
    };

    public static int KindIndex(ConcreteType t) => t switch
    {
        ConcreteType.Str or ConcreteType.StrPtr => 0,
        ConcreteType.Num or ConcreteType.NumPtr => 1,
        _ => 2,
    };

    public static ArgKind VariableKind(int kind) => kind switch
    {
        0 => ArgKind.StringVar,
        1 => ArgKind.NumberVar,
        _ => ArgKind.VariantVar,
    };

    /// <summary>Declaration keyword and name suffix for an object variable.</summary>
    public static (string Keyword, string Suffix) ObjectDeclText(ObjectDecl d, int structCount)
    {
        if (d == VariantDecl)
            return ("VARIANT", "");
        if (d == ObjectTypeDecl)
            return ("OBJECT", "");
        if (d.Flags == StructDeclFlags && d.Extra < structCount)
            return ($"STRUCT{d.Extra}", "");
        if (d.Flags == VariantArrayFlags)
            return ("VARIANT", $"[{d.Extra}]");
        return ($"DECL(0x{d.Flags:X4}, {d.Extra})", "");
    }

    public static string? BinaryOperator(Opcode op) => op switch
    {
        Opcode.Add => "+",
        Opcode.Sub => "-",
        Opcode.Mul => "*",
        Opcode.Div => "/",
        Opcode.Mod => "%",
        Opcode.Lt => "<",
        Opcode.Gt => ">",
        Opcode.Le => "<=",
        Opcode.Ge => ">=",
        Opcode.Eq => "=",
        Opcode.Ne => "!=",
        Opcode.BitAnd => "&",
        Opcode.BitOr => "|",
        Opcode.BitXor => "^",
        Opcode.Shl => "<<",
        Opcode.Shr => ">>",
        Opcode.LogAnd => "&&",
        Opcode.LogOr => "||",
        _ => null,
    };

    public static Opcode? BinaryOpcode(string op) => op switch
    {
        "+" => Opcode.Add,
        "-" => Opcode.Sub,
        "*" => Opcode.Mul,
        "/" => Opcode.Div,
        "%" => Opcode.Mod,
        "<" => Opcode.Lt,
        ">" => Opcode.Gt,
        "<=" => Opcode.Le,
        ">=" => Opcode.Ge,
        "=" => Opcode.Eq,
        "!=" => Opcode.Ne,
        "&" => Opcode.BitAnd,
        "|" => Opcode.BitOr,
        "^" => Opcode.BitXor,
        "<<" => Opcode.Shl,
        ">>" => Opcode.Shr,
        "&&" => Opcode.LogAnd,
        "||" => Opcode.LogOr,
        _ => null,
    };
}
