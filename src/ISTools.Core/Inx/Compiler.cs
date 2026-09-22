using System.Globalization;
using System.Text;

namespace ISTools.Core.Inx;

public sealed class CompileException(int line, string message) : FormatException($"line {line}: {message}")
{
    public int Line { get; } = line;
}

/// <summary>
/// Compiles the InstallScript source written by <see cref="Decompiler"/> back into an <see cref="InxFile"/>.
/// Expression temporaries, basic blocks and jump offsets are generated; the header, prototype table and global
/// layout come from the script, so a decompiled file keeps its original shape when nothing is edited.
/// </summary>
public static class Compiler
{
    public static InxFile Compile(string source) => new Emitter(new Parser(Lexer.Tokenize(source)).ParseUnit()).Build();

    // ---- Lexer ----------------------------------------------------------------------------------

    enum TokenKind { Ident, Number, String, Punct, Pragma, End }

    readonly record struct Token(TokenKind Kind, string Text, int Number, int Line);

    static class Lexer
    {
        static readonly string[] TwoChar = ["<=", ">=", "!=", "<<", ">>", "&&", "||"];
        const string SingleChar = "()[],;.:=<>+-*/%&|^~!";

        public static List<Token> Tokenize(string source)
        {
            var tokens = new List<Token>();
            int line = 1;
            for (int i = 0; i < source.Length;)
            {
                char c = source[i];
                if (c == '\n')
                {
                    line++;
                    i++;
                }
                else if (char.IsWhiteSpace(c))
                {
                    i++;
                }
                else if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    while (i < source.Length && source[i] != '\n')
                        i++;
                }
                else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
                {
                    int start = line;
                    for (i += 2; ; i++)
                    {
                        if (i + 1 >= source.Length)
                            throw new CompileException(start, "unterminated /* comment");
                        if (source[i] == '*' && source[i + 1] == '/')
                        {
                            i += 2;
                            break;
                        }
                        if (source[i] == '\n')
                            line++;
                    }
                }
                else if (c == '#')
                {
                    int start = ++i;
                    while (i < source.Length && source[i] != '\n')
                        i++;
                    tokens.Add(new Token(TokenKind.Pragma, source[start..i].Trim(), 0, line));
                }
                else if (char.IsAsciiLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < source.Length && (char.IsAsciiLetterOrDigit(source[i]) || source[i] == '_'))
                        i++;
                    tokens.Add(new Token(TokenKind.Ident, source[start..i], 0, line));
                }
                else if (char.IsAsciiDigit(c))
                {
                    tokens.Add(Number(source, ref i, line));
                }
                else if (c == '"')
                {
                    tokens.Add(String(source, ref i, line));
                }
                else if (TwoChar.FirstOrDefault(p => source.AsSpan(i).StartsWith(p)) is { } two)
                {
                    tokens.Add(new Token(TokenKind.Punct, two, 0, line));
                    i += 2;
                }
                else if (SingleChar.Contains(c))
                {
                    tokens.Add(new Token(TokenKind.Punct, c.ToString(), 0, line));
                    i++;
                }
                else
                {
                    throw new CompileException(line, $"unexpected character '{c}'");
                }
            }
            tokens.Add(new Token(TokenKind.End, "", 0, line));
            return tokens;
        }

        static Token Number(string source, ref int i, int line)
        {
            int start = i;
            bool hex = source[i] == '0' && i + 1 < source.Length && (source[i + 1] is 'x' or 'X');
            i += hex ? 2 : 0;
            while (i < source.Length && (hex ? Uri.IsHexDigit(source[i]) : char.IsAsciiDigit(source[i])))
                i++;
            var digits = source[(hex ? start + 2 : start)..i];
            if (digits.Length == 0 || !ulong.TryParse(digits, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
                throw new CompileException(line, $"invalid number '{source[start..i]}'");
            return new Token(TokenKind.Number, source[start..i], unchecked((int)value), line);
        }

        static Token String(string source, ref int i, int line)
        {
            var text = new StringBuilder();
            for (i++; ; i++)
            {
                if (i >= source.Length || source[i] == '\n')
                    throw new CompileException(line, "unterminated string");
                if (source[i] == '"')
                {
                    i++;
                    return new Token(TokenKind.String, text.ToString(), 0, line);
                }
                if (source[i] != '\\')
                {
                    text.Append(source[i]);
                    continue;
                }
                i++;
                if (i >= source.Length)
                    throw new CompileException(line, "unterminated string");
                switch (source[i])
                {
                    case 'n': text.Append('\n'); break;
                    case 'r': text.Append('\r'); break;
                    case 't': text.Append('\t'); break;
                    case '0': text.Append('\0'); break;
                    case '"': text.Append('"'); break;
                    case '\\': text.Append('\\'); break;
                    case 'x' or 'X':
                        if (i + 2 >= source.Length || !byte.TryParse(source.Substring(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
                            throw new CompileException(line, "bad \\x escape");
                        text.Append((char)b);
                        i += 2;
                        break;
                    default:
                        throw new CompileException(line, $"unknown escape '\\{source[i]}'");
                }
            }
        }
    }

    // ---- Syntax tree ----------------------------------------------------------------------------

    abstract record Ex(int Line);
    sealed record NameEx(string Name, int Line) : Ex(Line);
    sealed record NumEx(int Value, int Line) : Ex(Line);
    sealed record StrEx(string Value, int Line) : Ex(Line);
    sealed record UnEx(string Op, Ex Operand, int Line) : Ex(Line);
    sealed record BinEx(string Op, Ex Left, Ex Right, int Line) : Ex(Line);
    sealed record IndexEx(Ex Target, Ex Index, int Line) : Ex(Line);
    /// <summary><c>Target.Name(Args)</c>: a property access, or a call of a DLL prototype written Dll.Name.</summary>
    sealed record MemberEx(Ex Target, string Name, List<Ex>? Args, int Line) : Ex(Line);
    sealed record CallEx(string Name, List<Ex> Args, int Line) : Ex(Line);

    abstract record St(int Line);
    sealed record AssignSt(Ex Target, Ex Value, bool SetRef, int Line) : St(Line);
    sealed record ExprSt(Ex Value, int Line) : St(Line);
    sealed record IfGotoSt(Ex Condition, string Label, int Line) : St(Line);
    sealed record IfSt(Ex Condition, List<St> Then, List<St>? Else, int Line) : St(Line);
    sealed record WhileSt(Ex Condition, List<St> Body, int Line) : St(Line);
    sealed record GotoSt(string Label, int Line) : St(Line);
    sealed record LabelSt(string Name, int Line) : St(Line);
    sealed record ReturnSt(Ex? Value, int Line) : St(Line);
    sealed record WordSt(string Word, int Line) : St(Line);

    sealed record VarDecl(int Kind, string Name, ushort? Size, ObjectDecl Object, int Line);

    sealed record ParamDef(string Name, ScriptType? Type, bool ByRef, int Line);

    sealed class FuncDef
    {
        public bool IsProgram;
        public ScriptType ReturnType;
        public string Name = "";
        public List<ParamDef> Params = [];
        public List<string> Aliases = [];
        public List<VarDecl> Locals = [];
        public List<St> Body = [];
        public int Line;
    }

    sealed class ProtoDef
    {
        public InxPrototype Proto = new();
        public string DeclName = "";
        public int Line;
    }

    sealed class Unit
    {
        public List<byte> Header = [];
        public bool Scrambled;
        public bool DebugInfo;
        public List<byte> Trailer = [];
        public List<InxStruct> Structs = [];
        public List<ProtoDef> Prototypes = [];
        public List<VarDecl> Globals = [];
        public List<FuncDef> Functions = [];
        public int PragmaLine;
    }

    // ---- Parser ---------------------------------------------------------------------------------

    sealed class Parser
    {
        static readonly string[][] Levels =
        [
            ["||"], ["&&"], ["|"], ["^"], ["&"], ["=", "!="], ["<", ">", "<=", ">="], ["<<", ">>"], ["+", "-"], ["*", "/", "%"],
        ];

        static readonly string[] Modifiers = ["stdcall", "varargs", "getprop", "setprop"];

        readonly List<Token> _tokens;
        readonly Dictionary<string, int> _structIndex = new(StringComparer.OrdinalIgnoreCase);
        int _at;

        public Parser(List<Token> tokens)
        {
            _tokens = tokens;
            for (int i = 0; i + 1 < tokens.Count; i++)
                if (tokens[i] is { Kind: TokenKind.Ident, Text: "typedef" } && tokens[i + 1].Kind == TokenKind.Ident)
                    _structIndex.TryAdd(tokens[i + 1].Text, _structIndex.Count);
        }

        Token Peek(int ahead = 0) => _tokens[Math.Min(_at + ahead, _tokens.Count - 1)];
        int Line => Peek().Line;
        Token Next() => _tokens[_at++];
        bool IsPunct(string text, int ahead = 0) => Peek(ahead) is { Kind: TokenKind.Punct } t && t.Text == text;
        bool IsWord(string word, int ahead = 0) => Peek(ahead) is { Kind: TokenKind.Ident } t && string.Equals(t.Text, word, StringComparison.OrdinalIgnoreCase);

        bool Accept(string punct)
        {
            if (!IsPunct(punct))
                return false;
            _at++;
            return true;
        }

        bool AcceptWord(string word)
        {
            if (!IsWord(word))
                return false;
            _at++;
            return true;
        }

        void Expect(string punct)
        {
            if (!Accept(punct))
                throw new CompileException(Line, $"expected '{punct}' but found '{Peek().Text}'");
        }

        void ExpectWord(string word)
        {
            if (!AcceptWord(word))
                throw new CompileException(Line, $"expected '{word}' but found '{Peek().Text}'");
        }

        string Ident()
        {
            if (Peek().Kind != TokenKind.Ident)
                throw new CompileException(Line, $"expected a name but found '{Peek().Text}'");
            return Next().Text;
        }

        /// <summary>A name that may be spelled as a quoted string when it is not an identifier.</summary>
        string NameText() => Peek().Kind == TokenKind.String ? Next().Text : Ident();

        int Number()
        {
            if (Peek().Kind != TokenKind.Number)
                throw new CompileException(Line, $"expected a number but found '{Peek().Text}'");
            return Next().Number;
        }

        public Unit ParseUnit()
        {
            var unit = new Unit();
            while (Peek().Kind != TokenKind.End)
            {
                if (Peek().Kind == TokenKind.Pragma)
                    Pragma(unit, Next());
                else if (IsWord("typedef"))
                    unit.Structs.Add(Struct());
                else if (IsWord("export") || IsWord("prototype"))
                    unit.Prototypes.Add(Prototype());
                else if (IsWord("function") || IsWord("program"))
                    unit.Functions.Add(Function());
                else if (Declaration() is { } declarations)
                    unit.Globals.AddRange(declarations);
                else
                    throw new CompileException(Line, $"unexpected '{Peek().Text}' at top level");
            }
            return unit;
        }

        void Pragma(Unit unit, Token token)
        {
            unit.PragmaLine = token.Line;
            var parts = token.Text.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !parts[0].Equals("pragma", StringComparison.OrdinalIgnoreCase))
                throw new CompileException(token.Line, "expected '#pragma <name> <value>'");
            string value = parts.Length > 2 ? parts[2].Trim() : "";
            switch (parts[1].ToLowerInvariant())
            {
                case "header":
                    unit.Header.AddRange(Hex(token.Line, value));
                    break;
                case "trailer":
                    unit.Trailer.AddRange(Hex(token.Line, value));
                    break;
                case "scrambled":
                    unit.Scrambled = Flag(token.Line, value);
                    break;
                case "debuginfo":
                    unit.DebugInfo = Flag(token.Line, value);
                    break;
                default:
                    throw new CompileException(token.Line, $"unknown pragma '{parts[1]}'");
            }
        }

        static byte[] Hex(int line, string text)
        {
            try
            {
                return Convert.FromHexString(text);
            }
            catch (FormatException)
            {
                throw new CompileException(line, "pragma value is not a hex byte string");
            }
        }

        static bool Flag(int line, string text) => text.ToLowerInvariant() switch
        {
            "yes" or "true" or "1" => true,
            "no" or "false" or "0" => false,
            _ => throw new CompileException(line, $"expected yes or no, not '{text}'"),
        };

        InxStruct Struct()
        {
            ExpectWord("typedef");
            Ident();
            ExpectWord("begin");
            var result = new InxStruct();
            while (!AcceptWord("end"))
            {
                if (Peek().Kind == TokenKind.End)
                    throw new CompileException(Line, "unterminated typedef");
                var (type, rep) = Type();
                string name = NameText();
                if (Accept("["))
                {
                    if (type == ScriptType.Struct)
                        throw new CompileException(Line, "a struct member cannot have a repeat count");
                    rep = Number();
                    Expect("]");
                }
                Expect(";");
                result.Members.Add(new StructMember(type, (ushort)rep, name));
            }
            Accept(";");
            return result;
        }

        /// <summary>Reads a type word, giving struct types the struct index as their repeat count.</summary>
        (ScriptType Type, int Rep) Type()
        {
            string word = Ident();
            if (!TryType(word, out var type, out int rep))
                throw new CompileException(Line, $"unknown type '{word}'");
            return (type, rep);
        }

        bool TryType(string word, out ScriptType type, out int rep)
        {
            rep = 1;
            if (_structIndex.TryGetValue(word, out int index))
            {
                type = ScriptType.Struct;
                rep = index;
                return true;
            }
            if (ScriptSyntax.StructIndexName().Match(word) is { Success: true } m)
            {
                type = ScriptType.Struct;
                rep = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                return true;
            }
            return ScriptSyntax.TryParseType(word, out type);
        }

        ProtoDef Prototype()
        {
            var def = new ProtoDef { Line = Line };
            bool exported = AcceptWord("export");
            ExpectWord("prototype");

            if (IsWord("predefined") && IsPunct("(", 1))
            {
                _at++;
                Expect("(");
                def.Proto.Flags = (PrototypeFlags)(byte)Number();
                Expect(")");
                Expect(";");
                return def;
            }

            var flags = exported ? PrototypeFlags.Exported : PrototypeFlags.None;
            PrototypeFlags? explicitFlags = null;
            ushort align = 0;
            while (Peek().Kind == TokenKind.Ident)
            {
                string word = Peek().Text.ToLowerInvariant();
                if (Modifiers.Contains(word))
                {
                    _at++;
                    flags |= word switch
                    {
                        "stdcall" => PrototypeFlags.Stdcall,
                        "varargs" => PrototypeFlags.VarArgs,
                        "getprop" => PrototypeFlags.GetProperty,
                        _ => PrototypeFlags.SetProperty,
                    };
                }
                else if (word is "flags" or "align" && IsPunct("(", 1))
                {
                    _at++;
                    Expect("(");
                    if (word == "flags")
                        explicitFlags = (PrototypeFlags)(byte)Number();
                    else
                        align = (ushort)Number();
                    Expect(")");
                }
                else
                {
                    break;
                }
            }

            def.Proto.ReturnType = Type().Type;
            string name = NameText();
            if (Accept("."))
            {
                def.Proto.DllName = name;
                def.Proto.Name = NameText();
                flags |= PrototypeFlags.Dll;
            }
            else
            {
                def.Proto.Name = name;
                def.Proto.Align = align;
                flags |= PrototypeFlags.Internal;
            }
            def.DeclName = def.Proto.DllName.Length > 0 ? $"{def.Proto.DllName}.{def.Proto.Name}" : name;
            def.Proto.Flags = explicitFlags ?? flags;
            def.Proto.BbId = 0xFFFF;

            Expect("(");
            if (!Accept(")"))
            {
                do
                {
                    def.Proto.Args.Add(Argument());
                }
                while (Accept(","));
                Expect(")");
            }
            Expect(";");

            // A prototype whose name is only a placeholder was unnamed in the original file.
            if (!def.Proto.Flags.HasFlag(PrototypeFlags.Dll) && !def.Proto.Flags.HasFlag(PrototypeFlags.Exported)
                && ScriptSyntax.UnnamedFunctionName().IsMatch(def.Proto.Name))
                def.Proto.Name = "";
            return def;
        }

        PrototypeArg Argument()
        {
            bool byRef = AcceptWord("BYREF");
            var (type, _) = Type();
            var concrete = ScriptSyntax.DefaultConcrete(type, byRef);
            if (Accept("/"))
                concrete = (ConcreteType)(byte)Number();
            if (Peek().Kind == TokenKind.Ident && !IsWord("BYREF"))
                _at++;
            return new PrototypeArg(type, concrete);
        }

        List<VarDecl>? Declaration()
        {
            if (Peek().Kind != TokenKind.Ident)
                return null;
            int line = Line;
            string word = Peek().Text;
            int kind;
            var obj = ScriptSyntax.VariantDecl;
            if (word.Equals("DECL", StringComparison.OrdinalIgnoreCase) && IsPunct("(", 1))
            {
                _at++;
                Expect("(");
                ushort flags = (ushort)Number();
                Expect(",");
                ushort extra = (ushort)Number();
                Expect(")");
                (kind, obj) = (2, new ObjectDecl(flags, extra));
            }
            else if (word.Equals("VARIANT", StringComparison.OrdinalIgnoreCase))
            {
                _at++;
                kind = 2;
            }
            else if (word.Equals("OBJECT", StringComparison.OrdinalIgnoreCase))
            {
                _at++;
                (kind, obj) = (2, ScriptSyntax.ObjectTypeDecl);
            }
            else if (word.Equals("STRING", StringComparison.OrdinalIgnoreCase) || word.Equals("WSTRING", StringComparison.OrdinalIgnoreCase))
            {
                _at++;
                kind = 0;
            }
            else if (ScriptSyntax.NumberDeclWords.Contains(word))
            {
                _at++;
                kind = 1;
            }
            else if (TryType(word, out var type, out int structIndex) && type == ScriptType.Struct)
            {
                _at++;
                (kind, obj) = (2, new ObjectDecl(ScriptSyntax.StructDeclFlags, (ushort)structIndex));
            }
            else
            {
                return null;
            }

            var result = new List<VarDecl>();
            do
            {
                string name = Ident();
                ushort? size = null;
                var declared = obj;
                if (Accept("["))
                {
                    int count = Number();
                    Expect("]");
                    if (kind == 0)
                        size = (ushort)count;
                    else if (kind == 2 && obj == ScriptSyntax.VariantDecl)
                        declared = new ObjectDecl(ScriptSyntax.VariantArrayFlags, (ushort)count);
                    else
                        throw new CompileException(line, $"'{name}' cannot have a size");
                }
                result.Add(new VarDecl(kind, name, size, declared, line));
            }
            while (Accept(","));
            Expect(";");
            return result;
        }

        FuncDef Function()
        {
            var def = new FuncDef { Line = Line, IsProgram = IsWord("program") };
            _at++;
            def.ReturnType = Type().Type;
            def.Name = Ident();
            Expect("(");
            if (!Accept(")"))
            {
                do
                {
                    int line = Line;
                    bool byRef = AcceptWord("BYREF");
                    ScriptType? type = null;
                    if (Peek().Kind == TokenKind.Ident && Peek(1).Kind == TokenKind.Ident && TryType(Peek().Text, out var t, out _))
                    {
                        type = t;
                        _at++;
                    }
                    def.Params.Add(new ParamDef(Ident(), type, byRef, line));
                }
                while (Accept(","));
                Expect(")");
            }
            if (AcceptWord("alias"))
            {
                do
                {
                    def.Aliases.Add(Ident());
                }
                while (Accept(","));
            }
            while (!IsWord("begin"))
            {
                if (Declaration() is not { } declarations)
                    throw new CompileException(Line, $"expected a declaration or 'begin' but found '{Peek().Text}'");
                def.Locals.AddRange(declarations);
            }
            ExpectWord("begin");
            def.Body = Block("end");
            ExpectWord("end");
            Accept(";");
            return def;
        }

        List<St> Block(params string[] terminators)
        {
            var body = new List<St>();
            while (!terminators.Any(t => IsWord(t)))
            {
                if (Peek().Kind == TokenKind.End)
                    throw new CompileException(Line, $"expected '{terminators[0]}'");
                body.Add(Statement());
            }
            return body;
        }

        St Statement()
        {
            int line = Line;
            if (Peek().Kind == TokenKind.Ident)
            {
                if (IsPunct(":", 1))
                {
                    string name = Ident();
                    Expect(":");
                    return new LabelSt(name, line);
                }
                switch (Peek().Text.ToLowerInvariant())
                {
                    case "if":
                        _at++;
                        return If(line);
                    case "while":
                    {
                        _at++;
                        var condition = Expression();
                        var body = Block("endwhile");
                        ExpectWord("endwhile");
                        Accept(";");
                        return new WhileSt(condition, body, line);
                    }
                    case "goto":
                    {
                        _at++;
                        string label = Ident();
                        Expect(";");
                        return new GotoSt(label, line);
                    }
                    case "return":
                    {
                        _at++;
                        if (Accept(";"))
                            return new ReturnSt(null, line);
                        var value = Expression();
                        Expect(";");
                        return new ReturnSt(value, line);
                    }
                    case "abort" or "exit" or "try" or "catch" or "endcatch":
                    {
                        string word = Ident().ToLowerInvariant();
                        Accept(";");
                        return new WordSt(word, line);
                    }
                    case "set":
                    {
                        _at++;
                        var target = Postfix();
                        Expect("=");
                        var value = Expression();
                        Expect(";");
                        return new AssignSt(target, value, true, line);
                    }
                }
            }

            var expression = Postfix();
            if (Accept("="))
            {
                var value = Expression();
                Expect(";");
                return new AssignSt(expression, value, false, line);
            }
            Expect(";");
            return new ExprSt(expression, line);
        }

        St If(int line)
        {
            var condition = Expression();
            if (AcceptWord("goto"))
            {
                string label = Ident();
                Expect(";");
                return new IfGotoSt(condition, label, line);
            }
            ExpectWord("then");
            var then = Block("elseif", "else", "endif");
            List<St>? otherwise = null;
            if (IsWord("elseif"))
            {
                int nested = Line;
                _at++;
                return new IfSt(condition, then, [If(nested)], line);
            }
            if (AcceptWord("else"))
                otherwise = Block("endif");
            ExpectWord("endif");
            Accept(";");
            return new IfSt(condition, then, otherwise, line);
        }

        Ex Expression(int level = 0)
        {
            if (level == Levels.Length)
                return Unary();
            var left = Expression(level + 1);
            while (Peek().Kind == TokenKind.Punct && Levels[level].Contains(Peek().Text))
            {
                var op = Next();
                left = new BinEx(op.Text, left, Expression(level + 1), op.Line);
            }
            return left;
        }

        Ex Unary()
        {
            if (Peek().Kind == TokenKind.Punct && Peek().Text is "-" or "!" or "~" or "*" or "&")
            {
                var op = Next();
                var operand = Unary();
                if (op.Text == "-" && operand is NumEx n)
                    return new NumEx(unchecked(-n.Value), op.Line);
                return new UnEx(op.Text, operand, op.Line);
            }
            return Postfix();
        }

        Ex Postfix()
        {
            var e = Primary();
            while (true)
            {
                int line = Line;
                if (Accept("["))
                {
                    var index = Expression();
                    Expect("]");
                    e = new IndexEx(e, index, line);
                }
                else if (Accept("."))
                {
                    string name = Peek().Kind is TokenKind.Ident or TokenKind.String ? NameText() : "";
                    e = new MemberEx(e, name, IsPunct("(") ? Arguments() : null, line);
                }
                else
                {
                    return e;
                }
            }
        }

        Ex Primary()
        {
            int line = Line;
            var token = Peek();
            switch (token.Kind)
            {
                case TokenKind.Number:
                    _at++;
                    return new NumEx(token.Number, line);
                case TokenKind.String:
                    _at++;
                    return new StrEx(token.Text, line);
                case TokenKind.Ident:
                    _at++;
                    return IsPunct("(") ? new CallEx(token.Text, Arguments(), line) : new NameEx(token.Text, line);
                case TokenKind.Punct when token.Text == "(":
                {
                    _at++;
                    var inner = Expression();
                    Expect(")");
                    return inner;
                }
                default:
                    throw new CompileException(line, $"unexpected '{token.Text}' in an expression");
            }
        }

        List<Ex> Arguments()
        {
            Expect("(");
            var args = new List<Ex>();
            if (Accept(")"))
                return args;
            do
            {
                args.Add(Expression());
            }
            while (Accept(","));
            Expect(")");
            return args;
        }
    }

    // ---- Code generation ------------------------------------------------------------------------

    sealed class Label
    {
        public int Block = -1;
    }

    sealed record Fixup(InxAction Action, int Index, Label Label, int Block, int Line, string Name);

    sealed class Emitter(Unit unit)
    {
        static readonly InxArg LastResult = InxArg.VariantVar(0);

        readonly InxFile _file = new();
        readonly Dictionary<string, int> _internalNames = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> _dllQualified = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, int> _dllBare = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, (int Kind, int Id)> _globals = new(StringComparer.Ordinal);

        public InxFile Build()
        {
            if (unit.Header.Count != InxFile.HeaderPrefixSize)
                throw new CompileException(unit.PragmaLine,
                    $"#pragma header must supply {InxFile.HeaderPrefixSize} bytes, not {unit.Header.Count}");
            _file.HeaderPrefix = [.. unit.Header];
            _file.Scrambled = unit.Scrambled;
            _file.HasDebugInfo = unit.DebugInfo;
            _file.DebugInfo = [.. unit.Trailer];
            _file.Structs.AddRange(unit.Structs);

            foreach (var def in unit.Prototypes)
                _file.Prototypes.Add(def.Proto);
            foreach (var function in unit.Functions)
                DeclareFunction(function);
            RegisterNames();
            DeclareGlobals();

            foreach (var function in unit.Functions)
                new FunctionEmitter(this, _file, function).Emit();
            return _file;
        }

        /// <summary>A function with no prototype of its own gets one from its header, for hand-written scripts.</summary>
        void DeclareFunction(FuncDef function)
        {
            if (unit.Prototypes.Any(p => p.DeclName.Equals(function.Name, StringComparison.OrdinalIgnoreCase))
                || ScriptSyntax.ProtoIndexName().IsMatch(function.Name))
                return;
            var proto = new InxPrototype { Flags = PrototypeFlags.Internal, ReturnType = function.ReturnType, Name = function.Name, BbId = 0xFFFF };
            foreach (var p in function.Params)
            {
                if (p.Type is not { } type)
                    throw new CompileException(p.Line, $"'{function.Name}' has no prototype, so parameter '{p.Name}' needs a type");
                proto.Args.Add(new PrototypeArg(type, ScriptSyntax.DefaultConcrete(type, p.ByRef)));
            }
            unit.Prototypes.Add(new ProtoDef { Proto = proto, DeclName = function.Name, Line = function.Line });
            _file.Prototypes.Add(proto);
        }

        /// <summary>Builds the same call-name table the decompiler prints, so its output resolves back to itself.</summary>
        void RegisterNames()
        {
            for (int i = 0; i < unit.Prototypes.Count; i++)
            {
                var (proto, name) = (_file.Prototypes[i], unit.Prototypes[i].DeclName);
                if (proto.IsPredefined || proto.IsDll || !ScriptSyntax.IsIdentifier(name) || ScriptSyntax.IsReserved(name))
                    continue;
                _internalNames.TryAdd(name, i);
            }
            var bareCounts = _file.Prototypes.Where(p => p.IsDll)
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _file.Prototypes.Count; i++)
            {
                var proto = _file.Prototypes[i];
                if (!proto.IsDll)
                    continue;
                _dllQualified.TryAdd($"{proto.DllName}.{proto.Name}", i);
                if (ScriptSyntax.IsIdentifier(proto.Name) && !ScriptSyntax.IsReserved(proto.Name)
                    && !_internalNames.ContainsKey(proto.Name) && bareCounts[proto.Name] == 1)
                    _dllBare.TryAdd(proto.Name, i);
            }
        }

        void DeclareGlobals()
        {
            var g = _file.Globals;
            foreach (var decl in unit.Globals)
            {
                int id;
                switch (decl.Kind)
                {
                    case 0:
                        id = g.StringCount++;
                        if (decl.Size is { } size)
                            g.StringVars.Add(new StringDecl((ushort)id, size));
                        break;
                    case 1:
                        id = g.NumberCount++;
                        break;
                    default:
                        // Object 0 is LAST_RESULT whether or not the script names it.
                        if (g.Objects.Count == 0 && decl.Name != "LAST_RESULT")
                            g.Objects.Add(ScriptSyntax.VariantDecl);
                        id = g.Objects.Count;
                        g.Objects.Add(decl.Object);
                        break;
                }
                if (!_globals.TryAdd(decl.Name, (decl.Kind, id)))
                    throw new CompileException(decl.Line, $"'{decl.Name}' is declared twice");
            }
            if (g.Objects.Count == 0)
                g.Objects.Add(ScriptSyntax.VariantDecl);
        }

        public bool TryGlobal(string name, out (int Kind, int Id) variable) => _globals.TryGetValue(name, out variable);

        public int? ResolveProto(string name)
        {
            if (ScriptSyntax.ProtoIndexName().Match(name) is { Success: true } m
                && int.TryParse(m.Groups[1].Value, out int index) && index < _file.Prototypes.Count)
                return index;
            foreach (var table in new[] { _internalNames, _dllQualified, _dllBare })
                if (table.TryGetValue(name, out int i))
                    return i;
            return null;
        }
    }

    sealed class FunctionEmitter(Emitter owner, InxFile file, FuncDef def)
    {
        static readonly InxArg LastResult = InxArg.VariantVar(0);

        readonly Dictionary<string, (int Kind, int Id)> _vars = new(StringComparer.Ordinal);
        readonly int[] _declared = new int[3];
        readonly int[] _tempNext = new int[3];
        readonly int[] _tempMax = new int[3];
        readonly List<ObjectDecl> _objects = [];
        readonly List<StringDecl> _strings = [];
        readonly Dictionary<string, Label> _labels = new(StringComparer.Ordinal);
        readonly List<Fixup> _fixups = [];
        readonly Stack<(Label Catch, Label End)> _tries = new();
        bool _needBlock;

        public void Emit()
        {
            int index = owner.ResolveProto(def.Name) ?? throw new CompileException(def.Line, $"no prototype for '{def.Name}'");
            var proto = file.Prototypes[index];
            if (proto.Args.Count != def.Params.Count)
                throw new CompileException(def.Line, $"'{def.Name}' takes {proto.Args.Count} parameters in its prototype but {def.Params.Count} here");

            for (int i = 0; i < def.Params.Count; i++)
                Declare(ScriptSyntax.KindIndex(proto.Args[i].Concrete), def.Params[i].Name, null, ScriptSyntax.VariantDecl, def.Params[i].Line);
            foreach (var local in def.Locals)
                Declare(local.Kind, local.Name, local.Size, local.Object, local.Line);

            file.Blocks.Add(new InxBasicBlock());
            int bbId = file.Blocks.Count - 1;
            proto.BbId = (ushort)bbId;
            foreach (string alias in def.Aliases)
            {
                int other = owner.ResolveProto(alias) ?? throw new CompileException(def.Line, $"no prototype for alias '{alias}'");
                file.Prototypes[other].BbId = (ushort)bbId;
            }

            var prolog = def.IsProgram ? null : Action(Opcode.FuncProlog);
            foreach (var statement in def.Body)
                Statement(statement);

            if (prolog is null)
            {
                if (!_needBlock && file.Blocks[^1].Actions.Count == 0)
                    Action(Opcode.Nop);
            }
            else
            {
                var locals = new DataDeclList
                {
                    NumberCount = (ushort)(_declared[1] + _tempMax[1]),
                    StringCount = (ushort)(_declared[0] + _tempMax[0]),
                };
                while (_objects.Count < _declared[2] + _tempMax[2])
                    _objects.Add(ScriptSyntax.VariantDecl);
                locals.Objects.AddRange(_objects);
                locals.StringVars.AddRange(_strings.OrderBy(s => s.VarId));
                var endFunc = Action(Opcode.EndFunc);
                endFunc.Locals = locals;
                prolog.Locals = locals;
                prolog.EndFunc = endFunc;
            }

            foreach (var fixup in _fixups)
            {
                if (fixup.Label.Block < 0)
                    throw new CompileException(fixup.Line, $"label '{fixup.Name}' is not defined in '{def.Name}'");
                fixup.Action.Args[fixup.Index] = InxArg.Num(fixup.Label.Block - fixup.Block);
            }
        }

        void Declare(int kind, string name, ushort? size, ObjectDecl obj, int line)
        {
            int index = ++_declared[kind];
            if (!_vars.TryAdd(name, (kind, -(100 + index))))
                throw new CompileException(line, $"'{name}' is declared twice in '{def.Name}'");
            if (kind == 0 && size is { } bytes)
                _strings.Add(new StringDecl((ushort)(index - 1), bytes));
            if (kind == 2)
            {
                while (_objects.Count < index - 1)
                    _objects.Add(ScriptSyntax.VariantDecl);
                _objects.Add(obj);
            }
        }

        // ---- Blocks and actions ----

        InxAction Action(Opcode opcode, IEnumerable<InxArg>? args = null)
        {
            if (_needBlock)
            {
                file.Blocks.Add(new InxBasicBlock());
                _needBlock = false;
            }
            var action = new InxAction(opcode);
            if (args is not null)
                action.Args.AddRange(args);
            file.Blocks[^1].Actions.Add(action);
            return action;
        }

        /// <summary>Ends the current block, so that what follows can be jumped to.</summary>
        void Boundary()
        {
            if (file.Blocks[^1].Actions.Count > 0)
                _needBlock = true;
        }

        void Bind(Label label, int line, string name = "")
        {
            Boundary();
            if (_needBlock)
            {
                file.Blocks.Add(new InxBasicBlock());
                _needBlock = false;
            }
            if (label.Block >= 0)
                throw new CompileException(line, $"label '{name}' is defined twice in '{def.Name}'");
            label.Block = file.Blocks.Count - 1;
        }

        Label Named(string name)
        {
            if (!_labels.TryGetValue(name, out var label))
                _labels[name] = label = new Label();
            return label;
        }

        void Jump(InxAction action, int index, Label label, int line, string name = "") =>
            _fixups.Add(new Fixup(action, index, label, file.Blocks.Count - 1, line, name));

        // ---- Statements ----

        void Statement(St st)
        {
            Array.Clear(_tempNext);
            switch (st)
            {
                case LabelSt l:
                    Bind(Named(l.Name), l.Line, l.Name);
                    break;

                case GotoSt g:
                {
                    var action = Action(Opcode.Goto, [InxArg.Num(0)]);
                    Jump(action, 0, Named(g.Label), g.Line, g.Label);
                    Boundary();
                    break;
                }

                case ReturnSt { Value: null }:
                    Action(Opcode.Return36);
                    break;

                case ReturnSt r:
                {
                    Action(Opcode.Nop39);
                    var value = Value(r.Value!, true);
                    Action(Opcode.Return, [value]);
                    break;
                }

                case WordSt w:
                    Word(w);
                    break;

                case IfGotoSt ig:
                {
                    var condition = Value(Invert(ig.Condition), true);
                    var action = Action(Opcode.If, [InxArg.Num(0), condition]);
                    Jump(action, 0, Named(ig.Label), ig.Line, ig.Label);
                    Boundary();
                    break;
                }

                case IfSt f:
                {
                    var otherwise = new Label();
                    var action = Action(Opcode.If, [InxArg.Num(0), Value(f.Condition, true)]);
                    Jump(action, 0, otherwise, f.Line);
                    Boundary();
                    foreach (var s in f.Then)
                        Statement(s);
                    if (f.Else is null)
                    {
                        Bind(otherwise, f.Line);
                        break;
                    }
                    var end = new Label();
                    Jump(Action(Opcode.Goto, [InxArg.Num(0)]), 0, end, f.Line);
                    Boundary();
                    Bind(otherwise, f.Line);
                    foreach (var s in f.Else)
                        Statement(s);
                    Bind(end, f.Line);
                    break;
                }

                case WhileSt w:
                {
                    var head = new Label();
                    var exit = new Label();
                    Bind(head, w.Line);
                    var action = Action(Opcode.If, [InxArg.Num(0), Value(w.Condition, true)]);
                    Jump(action, 0, exit, w.Line);
                    Boundary();
                    foreach (var s in w.Body)
                        Statement(s);
                    Jump(Action(Opcode.Goto, [InxArg.Num(0)]), 0, head, w.Line);
                    Boundary();
                    Bind(exit, w.Line);
                    break;
                }

                case AssignSt a:
                    Assign(a);
                    break;

                case ExprSt e when IsCallLike(e.Value):
                    CallLike(e.Value);
                    break;

                case ExprSt e:
                    throw new CompileException(e.Line, "this expression has no effect");
            }
        }

        void Word(WordSt w)
        {
            switch (w.Word)
            {
                case "abort":
                    Action(Opcode.Abort);
                    break;
                case "exit":
                    Action(Opcode.Exit);
                    break;
                case "try":
                {
                    var (start, end) = (new Label(), new Label());
                    var action = Action(Opcode.Try, [InxArg.Num(0), InxArg.Num(0)]);
                    Jump(action, 0, start, w.Line);
                    Jump(action, 1, end, w.Line);
                    _tries.Push((start, end));
                    break;
                }
                case "catch":
                    Action(Opcode.EndTry);
                    if (_tries.Count > 0)
                        Bind(_tries.Peek().Catch, w.Line);
                    break;
                default:
                    Action(Opcode.EndCatch);
                    if (_tries.Count > 0)
                        Bind(_tries.Pop().End, w.Line);
                    break;
            }
        }

        void Assign(AssignSt a)
        {
            if (a.SetRef)
            {
                if (a.Target is not NameEx name || Lookup(name.Name) is not { } target)
                    throw new CompileException(a.Line, "'set' needs a variable on the left");
                Action(Opcode.PropPutRef, [target, Value(a.Value, true)]);
                return;
            }

            switch (a.Target)
            {
                case NameEx name when Lookup(name.Name) is { } target:
                    Into(target, a.Value);
                    break;

                case IndexEx ix:
                {
                    var target = ix.Target is NameEx n && Lookup(n.Name) is { } v ? v : Value(ix.Target, false);
                    var offset = Value(ix.Index, !HasCall(a.Value));
                    Action(Opcode.SetByte, [target, offset, Value(a.Value, true)]);
                    break;
                }

                case MemberEx m:
                {
                    List<Ex> operands = [m.Target, .. m.Args ?? [], a.Value];
                    var args = new List<InxArg>();
                    for (int i = 0; i < operands.Count; i++)
                    {
                        args.Add(Value(operands[i], !LaterCall(operands, i)));
                        if (i == 0)
                            args.Add(InxArg.Str(m.Name));
                    }
                    Action(Opcode.PropPut, args);
                    break;
                }

                default:
                    throw new CompileException(a.Line, "cannot assign to this expression");
            }
        }

        // ---- Expressions ----

        InxArg? Lookup(string name)
        {
            if (_vars.TryGetValue(name, out var v) || owner.TryGlobal(name, out v))
                return new InxArg(ScriptSyntax.VariableKind(v.Kind), v.Id);
            return name == "LAST_RESULT" ? LastResult : null;
        }

        static bool IsCallLike(Ex e) => e is CallEx or MemberEx;

        static bool HasCall(Ex e) => e switch
        {
            CallEx or MemberEx => true,
            BinEx b => HasCall(b.Left) || HasCall(b.Right),
            UnEx u => HasCall(u.Operand),
            IndexEx ix => HasCall(ix.Target) || HasCall(ix.Index),
            _ => false,
        };

        static bool LaterCall(IReadOnlyList<Ex> operands, int index)
        {
            for (int i = index + 1; i < operands.Count; i++)
                if (HasCall(operands[i]))
                    return true;
            return false;
        }

        InxArg Temp(int kind, int line)
        {
            if (def.IsProgram)
                throw new CompileException(line, $"'{def.Name}' is a program and has no locals, so this expression needs to be split up");
            int index = _declared[kind] + ++_tempNext[kind];
            _tempMax[kind] = Math.Max(_tempMax[kind], _tempNext[kind]);
            return new InxArg(ScriptSyntax.VariableKind(kind), -(100 + index));
        }

        /// <summary>
        /// Evaluates an expression to a single action argument. <paramref name="allowV0"/> says whether the value
        /// may be left in LAST_RESULT, which is only safe when nothing evaluated afterwards calls anything.
        /// </summary>
        InxArg Value(Ex e, bool allowV0)
        {
            switch (e)
            {
                case NumEx n:
                    return InxArg.Num(n.Value);
                case StrEx s:
                    return InxArg.Str(s.Value);
                case NameEx name when Lookup(name.Name) is { } v:
                    if (v != LastResult || allowV0)
                        return v;
                    break;
                case NameEx name:
                    throw new CompileException(name.Line, $"unknown variable '{name.Name}'");
            }

            if (IsCallLike(e))
            {
                CallLike(e);
                if (allowV0)
                    return LastResult;
            }

            var temp = Temp(e is NameEx ? 2 : StaticKind(e), e.Line);
            if (IsCallLike(e) || e is NameEx)
                Action(Opcode.Assign, [temp, LastResult]);
            else
                Into(temp, e);
            return temp;
        }

        void Into(InxArg dest, Ex e)
        {
            switch (e)
            {
                case NumEx or StrEx or NameEx:
                    Action(Opcode.Assign, [dest, Value(e, true)]);
                    return;

                case BinEx b when ScriptSyntax.BinaryOpcode(b.Op) is { } opcode:
                {
                    var left = Value(b.Left, !HasCall(b.Right));
                    Action(opcode, [dest, left, Value(b.Right, true)]);
                    return;
                }

                case UnEx u:
                    switch (u.Op)
                    {
                        case "~":
                            Action(Opcode.BitNot, [dest, Value(u.Operand, true)]);
                            return;
                        case "*":
                            Action(Opcode.Deref, [dest, Value(u.Operand, true)]);
                            return;
                        case "&":
                            if (u.Operand is not NameEx name || Lookup(name.Name) is not { } target)
                                throw new CompileException(u.Line, "'&' needs a variable");
                            Action(Opcode.AddressOf, [dest, target]);
                            return;
                        case "!":
                            Action(Opcode.Eq, [dest, Value(u.Operand, true), InxArg.Num(0)]);
                            return;
                        default:
                            Action(Opcode.Sub, [dest, InxArg.Num(0), Value(u.Operand, true)]);
                            return;
                    }

                case IndexEx ix:
                {
                    var from = Value(ix.Target, !HasCall(ix.Index));
                    Action(Opcode.GetByte, [dest, from, Value(ix.Index, true)]);
                    return;
                }

                case CallEx or MemberEx:
                    CallLike(e);
                    if (dest != LastResult)
                        Action(Opcode.Assign, [dest, LastResult]);
                    return;

                default:
                    throw new CompileException(e.Line, "this expression cannot be compiled");
            }
        }

        /// <summary>Emits a prototype call, a property access or a builtin; the result is left in LAST_RESULT.</summary>
        void CallLike(Ex e)
        {
            if (e is MemberEx m)
            {
                if (m.Target is NameEx head && Lookup(head.Name) is null && owner.ResolveProto($"{head.Name}.{m.Name}") is { } dll)
                {
                    ProtoCall(dll, m.Args ?? [], m.Line);
                    return;
                }
                List<Ex> operands = [m.Target, .. m.Args ?? []];
                var args = new List<InxArg>();
                for (int i = 0; i < operands.Count; i++)
                {
                    args.Add(Value(operands[i], !LaterCall(operands, i)));
                    if (i == 0)
                        args.Add(InxArg.Str(m.Name));
                }
                Action(Opcode.PropGet, args);
                return;
            }

            var call = (CallEx)e;
            if (owner.ResolveProto(call.Name) is { } index)
            {
                ProtoCall(index, call.Args, call.Line);
                return;
            }
            if (ScriptSyntax.ValueBuiltins.FirstOrDefault(b => b.Name.Equals(call.Name, StringComparison.OrdinalIgnoreCase)) is { Name: not null } value)
            {
                Action(value.Opcode, call.Args.Select((a, i) => Value(a, !LaterCall(call.Args, i))).ToList());
                return;
            }
            if (ScriptSyntax.StatementBuiltins.FirstOrDefault(b => b.Name.Equals(call.Name, StringComparison.OrdinalIgnoreCase)) is { Name: not null } statement)
            {
                var args = new List<InxArg>();
                for (int i = 0; i < call.Args.Count; i++)
                {
                    if (i == 0 && statement.WritesFirst)
                    {
                        if (call.Args[0] is not NameEx name || Lookup(name.Name) is not { } target)
                            throw new CompileException(call.Line, $"{statement.Name} writes its first argument, which must be a variable");
                        args.Add(target);
                    }
                    else
                    {
                        args.Add(Value(call.Args[i], !LaterCall(call.Args, i)));
                    }
                }
                Action(statement.Opcode, args);
                return;
            }
            if (ScriptSyntax.TryParseRaw(call.Name, out var opcode, out ushort operand))
            {
                var raw = Action(opcode, call.Args.Select(RawArg).ToList());
                raw.Operand = operand;
                return;
            }
            throw new CompileException(call.Line, $"unknown function '{call.Name}'");
        }

        void ProtoCall(int index, List<Ex> args, int line)
        {
            var proto = file.Prototypes[index];
            var values = new List<InxArg>(args.Count);
            for (int i = 0; i < args.Count; i++)
            {
                bool byRef = i < proto.Args.Count && ScriptSyntax.IsByRef(proto.Args[i].Concrete);
                values.Add(byRef && args[i] is NameEx name && Lookup(name.Name) is { } variable
                    ? variable
                    : Value(args[i], !LaterCall(args, i)));
            }
            var action = Action(proto.IsDll ? Opcode.DllCall : Opcode.InternalCall, values);
            action.Operand = (ushort)index;
            _ = line;
        }

        /// <summary>Arguments of a raw <c>__opcode(...)</c> action, which the decompiler never folds into.</summary>
        InxArg RawArg(Ex e) => e switch
        {
            NumEx n => InxArg.Num(n.Value),
            StrEx s => InxArg.Str(s.Value),
            NameEx name when Lookup(name.Name) is { } v => v,
            NameEx name when owner.ResolveProto(name.Name) is { } index => InxArg.Num(index),
            MemberEx { Args: null, Target: NameEx head } m when owner.ResolveProto($"{head.Name}.{m.Name}") is { } index => InxArg.Num(index),
            _ => throw new CompileException(e.Line, "a raw action argument must be a variable, a constant or a prototype name"),
        };

        int StaticKind(Ex e) => e switch
        {
            StrEx => 0,
            NameEx name when Lookup(name.Name) is { } v => ScriptSyntax.KindIndex(v.Kind),
            BinEx b when b.Op is "+" or "^" => StaticKind(b.Left) == 0 || StaticKind(b.Right) == 0 ? 0 : 1,
            CallEx c when owner.ResolveProto(c.Name) is { } index => ReturnKind(index),
            MemberEx { Target: NameEx head } m when Lookup(head.Name) is null && owner.ResolveProto($"{head.Name}.{m.Name}") is { } index => ReturnKind(index),
            MemberEx => 2,
            _ => 1,
        };

        int ReturnKind(int index) => file.Prototypes[index].ReturnType switch
        {
            ScriptType.String or ScriptType.WString or ScriptType.Binary => 0,
            ScriptType.Object => 2,
            _ => 1,
        };

        /// <summary>The condition an <c>if</c> action tests, which is the negation of the source condition.</summary>
        static Ex Invert(Ex e) => e switch
        {
            BinEx { Op: "=" } b => b with { Op = "!=" },
            BinEx { Op: "!=" } b => b with { Op = "=" },
            BinEx { Op: "<" } b => b with { Op = ">=" },
            BinEx { Op: ">=" } b => b with { Op = "<" },
            BinEx { Op: ">" } b => b with { Op = "<=" },
            BinEx { Op: "<=" } b => b with { Op = ">" },
            UnEx { Op: "!" } u => u.Operand,
            _ => new BinEx("=", e, new NumEx(0, e.Line), e.Line),
        };
    }
}
