using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ISTools.Core.Inx;

public sealed class AssemblyException(int line, string message) : FormatException($"line {line}: {message}")
{
    public int Line { get; } = line;
}

/// <summary>Parses ISTools assembly text (as written by <see cref="Disassembler"/>) into an <see cref="InxFile"/>.</summary>
public static partial class Assembler
{
    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_]*):$")]
    private static partial Regex LabelLine();

    [GeneratedRegex(@"^([snv])(-?\d+)$")]
    private static partial Regex VariableToken();

    public static InxFile Assemble(string text) => new State().Run(text);

    enum TokenKind { Word, String, Punct }

    readonly record struct Token(TokenKind Kind, string Text);

    sealed class State
    {
        readonly InxFile _file = new();
        readonly List<byte> _header = [];
        readonly List<byte> _trailer = [];
        readonly Dictionary<string, int> _labels = new(StringComparer.Ordinal);
        readonly List<(InxAction Action, int Arg, string Label, int Block, int Line)> _jumpFixups = [];
        readonly List<(InxPrototype Proto, string Label, int Line)> _bodyFixups = [];
        readonly List<InxAction> _waitingProlog = [];
        readonly List<InxAction> _linkedProlog = [];
        readonly List<(InxAction Prolog, int Ordinal, int Line)> _prologByOrdinal = [];
        readonly List<InxAction> _endFuncs = [];
        string _section = "";
        int _line;
        InxStruct? _struct;
        DataDeclList? _decl;
        bool _globalsSeen;

        public InxFile Run(string text)
        {
            var lines = text.Split('\n');
            for (_line = 1; _line <= lines.Length; _line++)
            {
                var raw = lines[_line - 1].TrimEnd('\r');
                var tokens = Tokenize(raw);
                if (tokens.Count == 0)
                    continue;

                if (tokens[0].Kind == TokenKind.Word && tokens[0].Text.StartsWith('.'))
                {
                    StartSection(tokens);
                    continue;
                }

                switch (_section)
                {
                    case ".header": Bytes(tokens, _header); break;
                    case ".trailer": Bytes(tokens, _trailer); break;
                    case ".options": Option(tokens); break;
                    case ".globals": GlobalDecl(tokens); break;
                    case ".structs": Struct(tokens); break;
                    case ".prototypes": Prototype(tokens); break;
                    case ".code": Code(raw, tokens); break;
                    default: throw Error("content outside of a section");
                }
            }
            _line = lines.Length;
            return Finish();
        }

        void StartSection(List<Token> tokens)
        {
            if (_struct is not null)
                throw Error("struct is missing its 'end'");
            _section = tokens[0].Text;
            _decl = null;
            switch (_section)
            {
                case ".header" or ".options" or ".globals" or ".structs" or ".prototypes" or ".code":
                    Expect(tokens, 1);
                    break;
                case ".trailer":
                    if (tokens.Count > 1)
                    {
                        if (tokens.Count != 2 || tokens[1].Text != "debug")
                            throw Error("expected '.trailer' or '.trailer debug'");
                        _file.HasDebugInfo = true;
                    }
                    break;
                default:
                    throw Error($"unknown section '{_section}'");
            }
        }

        InxFile Finish()
        {
            if (_header.Count != InxFile.HeaderPrefixSize)
                throw Error($".header must contain exactly {InxFile.HeaderPrefixSize} bytes, found {_header.Count}");
            if (_struct is not null)
                throw Error("struct is missing its 'end'");
            if (_waitingProlog.Count > 0)
                throw Error("funcprolog has no following endfunc");
            _file.HeaderPrefix = [.. _header];
            _file.DebugInfo = [.. _trailer];

            foreach (var (action, arg, label, block, line) in _jumpFixups)
            {
                if (!_labels.TryGetValue(label, out int target))
                    throw new AssemblyException(line, $"unknown label '{label}'");
                action.Args[arg] = InxArg.Num(target - block);
            }
            foreach (var (proto, label, line) in _bodyFixups)
            {
                if (!_labels.TryGetValue(label, out int target))
                    throw new AssemblyException(line, $"unknown label '{label}'");
                proto.BbId = checked((ushort)target);
            }
            foreach (var (prolog, ordinal, line) in _prologByOrdinal)
            {
                if (ordinal < 0 || ordinal >= _endFuncs.Count)
                    throw new AssemblyException(line, $"endfunc={ordinal} is out of range (there are {_endFuncs.Count})");
                prolog.EndFunc = _endFuncs[ordinal];
                _linkedProlog.Add(prolog);
            }
            foreach (var prolog in _linkedProlog)
                prolog.Locals = prolog.EndFunc!.Locals ??= new DataDeclList();
            return _file;
        }

        void Bytes(List<Token> tokens, List<byte> target)
        {
            if (tokens.Count != 2 || tokens[0].Text != "bytes")
                throw Error("expected 'bytes <hex>'");
            try
            {
                target.AddRange(Convert.FromHexString(tokens[1].Text));
            }
            catch (FormatException)
            {
                throw Error("invalid hex in 'bytes'");
            }
        }

        void Option(List<Token> tokens)
        {
            if (tokens.Count == 2 && tokens[0].Text == "scrambled")
            {
                _file.Scrambled = tokens[1].Text switch
                {
                    "yes" => true,
                    "no" => false,
                    _ => throw Error("scrambled must be 'yes' or 'no'"),
                };
                return;
            }
            throw Error($"unknown option '{tokens[0].Text}'");
        }

        void GlobalDecl(List<Token> tokens)
        {
            if (tokens[0].Text == "decl")
            {
                if (_globalsSeen)
                    throw Error("only one decl is allowed in .globals");
                _globalsSeen = true;
                _decl = _file.Globals;
            }
            DeclLine(tokens);
        }

        void DeclLine(List<Token> tokens)
        {
            var kv = KeyValues(tokens, 1);
            switch (tokens[0].Text)
            {
                case "decl":
                    _decl!.NumberCount = U16(Required(kv, "numbers"));
                    _decl.StringCount = U16(Required(kv, "strings"));
                    break;
                case "object":
                    (_decl ?? throw Error("object before decl")).Objects.Add(
                        new ObjectDecl(U16(Required(kv, "flags")), U16(Required(kv, "extra"))));
                    break;
                case "string":
                    (_decl ?? throw Error("string before decl")).StringVars.Add(
                        new StringDecl(U16(Required(kv, "id")), U16(Required(kv, "size"))));
                    break;
                default:
                    throw Error($"expected decl, object or string, found '{tokens[0].Text}'");
            }
        }

        void Struct(List<Token> tokens)
        {
            switch (tokens[0].Text)
            {
                case "struct":
                    Expect(tokens, 1);
                    if (_struct is not null)
                        throw Error("previous struct is missing its 'end'");
                    _struct = new InxStruct();
                    _file.Structs.Add(_struct);
                    break;
                case "end":
                    Expect(tokens, 1);
                    _struct = _struct is null ? throw Error("'end' without struct") : null;
                    break;
                case "member":
                    if (_struct is null)
                        throw Error("member outside of a struct");
                    if (tokens.Count != 4 || tokens[3].Kind != TokenKind.String)
                        throw Error("expected 'member <type> <count> \"name\"'");
                    _struct.Members.Add(new StructMember(ParseType(tokens[1].Text), U16(tokens[2].Text), tokens[3].Text));
                    break;
                default:
                    throw Error($"unexpected '{tokens[0].Text}' in .structs");
            }
        }

        void Prototype(List<Token> tokens)
        {
            if (tokens[0].Text != "proto" || tokens.Count < 2)
                throw Error("expected 'proto <kind> ...'");

            int argsAt = tokens.FindIndex(t => t.Kind == TokenKind.Word && t.Text == "args");
            var kv = KeyValues(tokens, 2, argsAt < 0 ? tokens.Count : argsAt);
            var p = new InxPrototype { Flags = (PrototypeFlags)U8(Required(kv, "flags")) };
            string kind = tokens[1].Text;
            string expectedKind = p.IsPredefined ? "predefined" : p.IsDll ? "dll" : "internal";
            if (kind != expectedKind)
                throw Error($"prototype kind '{kind}' does not match flags (which say '{expectedKind}')");
            _file.Prototypes.Add(p);
            if (p.IsPredefined)
                return;
            if (!p.Flags.HasFlag(PrototypeFlags.Dll) && !p.Flags.HasFlag(PrototypeFlags.Internal))
                throw Error("prototype flags must include 0x01 (dll), 0x02 (internal) or 0x04 (predefined)");

            p.ReturnType = ParseType(Required(kv, "ret"));
            p.Name = Required(kv, "name");
            if (p.IsDll)
                p.DllName = Required(kv, "dll");
            else
                p.Align = U16(Required(kv, "align"));

            string body = Required(kv, "body");
            if (body.StartsWith('@'))
                _bodyFixups.Add((p, body[1..], _line));
            else
                p.BbId = U16(body);

            if (argsAt < 0)
                throw Error("prototype is missing args=(...)");
            if (argsAt + 3 >= tokens.Count || tokens[argsAt + 1].Text != "=" || tokens[argsAt + 2].Text != "("
                || tokens[^1] is not { Kind: TokenKind.Punct, Text: ")" })
                throw Error("expected args=(...) at the end of the prototype");
            for (int i = argsAt + 3; i < tokens.Count - 1; i++)
            {
                var parts = tokens[i].Text.Split(':');
                if (tokens[i].Kind != TokenKind.Word || parts.Length != 2)
                    throw Error($"prototype argument '{tokens[i].Text}' must be type:kind");
                p.Args.Add(new PrototypeArg(ParseType(parts[0]), ParseConcrete(parts[1])));
                if (i + 1 < tokens.Count - 1)
                {
                    if (tokens[++i].Text != ",")
                        throw Error("expected ',' between prototype arguments");
                    if (i + 1 == tokens.Count - 1)
                        throw Error("trailing ',' in prototype arguments");
                }
            }
        }

        void Code(string raw, List<Token> tokens)
        {
            var label = LabelLine().Match(StripComment(raw).Trim());
            if (label.Success)
            {
                string name = label.Groups[1].Value;
                if (!_labels.TryAdd(name, _file.Blocks.Count))
                    throw Error($"duplicate label '{name}'");
                _file.Blocks.Add(new InxBasicBlock());
                _decl = null;
                return;
            }

            if (_file.Blocks.Count == 0)
                throw Error("code must start with a label");
            var block = _file.Blocks[^1];
            int blockIndex = _file.Blocks.Count - 1;

            string word = tokens[0].Text;
            if (tokens[0].Kind == TokenKind.Word && word is "decl" or "object" or "string")
            {
                if (word == "decl")
                {
                    var last = block.Actions.LastOrDefault();
                    if (last?.Opcode != Opcode.EndFunc || last.Locals is not null)
                        throw Error("decl must directly follow endfunc");
                    _decl = last.Locals = new DataDeclList();
                }
                else if (_decl is null)
                {
                    throw Error($"{word} must follow an endfunc's decl");
                }
                DeclLine(tokens);
                return;
            }
            _decl = null;

            if (tokens[0].Kind != TokenKind.Word)
                throw Error($"expected an instruction, found '{word}'");
            var action = new InxAction(ParseOpcode(word));
            block.Actions.Add(action);

            switch (action.Opcode)
            {
                case Opcode.DllCall:
                case Opcode.InternalCall:
                case Opcode.IndirectStruct:
                    if (tokens.Count < 2 || tokens[1].Kind != TokenKind.Word || !tokens[1].Text.StartsWith('#'))
                        throw Error($"{word} needs a number like #12 after it");
                    action.Operand = U16(tokens[1].Text[1..]);
                    if (tokens.Count < 4 || tokens[2] is not { Kind: TokenKind.Punct, Text: "(" }
                        || tokens[^1] is not { Kind: TokenKind.Punct, Text: ")" })
                        throw Error($"{word} arguments must be in parentheses");
                    ParseArgs(tokens, 3, tokens.Count - 1, action, blockIndex);
                    if (action.Opcode == Opcode.IndirectStruct && action.Args.Count != 1)
                        throw Error("indirectstruct takes exactly one argument");
                    break;

                case Opcode.FuncProlog:
                {
                    var kv = KeyValues(tokens, 1);
                    foreach (var key in kv.Keys)
                        if (key is not ("operand" or "raw" or "endfunc"))
                            throw Error($"unknown funcprolog option '{key}'");
                    if (kv.TryGetValue("operand", out var operand))
                        action.Operand = U16(operand);
                    if (kv.TryGetValue("raw", out var rawOffset))
                        action.RawPrologOffset = I32(rawOffset);
                    else if (kv.TryGetValue("endfunc", out var ordinal))
                        _prologByOrdinal.Add((action, I32(ordinal), _line));
                    else
                        _waitingProlog.Add(action);
                    break;
                }

                default:
                    ParseArgs(tokens, 1, tokens.Count, action, blockIndex);
                    if (action.Opcode == Opcode.EndFunc)
                    {
                        _endFuncs.Add(action);
                        foreach (var prolog in _waitingProlog)
                        {
                            prolog.EndFunc = action;
                            _linkedProlog.Add(prolog);
                        }
                        _waitingProlog.Clear();
                    }
                    break;
            }
        }

        void ParseArgs(List<Token> tokens, int start, int end, InxAction action, int blockIndex)
        {
            for (int i = start; i < end; i++)
            {
                var t = tokens[i];
                if (t.Kind == TokenKind.String)
                {
                    action.Args.Add(InxArg.Str(t.Text));
                }
                else if (t.Kind == TokenKind.Word && t.Text.StartsWith('@'))
                {
                    _jumpFixups.Add((action, action.Args.Count, t.Text[1..], blockIndex, _line));
                    action.Args.Add(InxArg.Num(0));
                }
                else if (t.Kind == TokenKind.Word && VariableToken().Match(t.Text) is { Success: true } m)
                {
                    var kind = m.Groups[1].Value switch
                    {
                        "s" => ArgKind.StringVar,
                        "n" => ArgKind.NumberVar,
                        _ => ArgKind.VariantVar,
                    };
                    if (!short.TryParse(m.Groups[2].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out short id))
                        throw Error($"variable id in '{t.Text}' is out of range");
                    action.Args.Add(new InxArg(kind, id));
                }
                else if (t.Kind == TokenKind.Word)
                {
                    action.Args.Add(InxArg.Num(I32(t.Text)));
                }
                else
                {
                    throw Error($"unexpected '{t.Text}' in argument list");
                }

                if (i + 1 < end)
                {
                    if (tokens[++i].Text != ",")
                        throw Error($"expected ',' between arguments, found '{tokens[i].Text}'");
                    if (i + 1 == end)
                        throw Error("trailing ',' in argument list");
                }
            }
        }

        Dictionary<string, string> KeyValues(List<Token> tokens, int start, int end = -1)
        {
            if (end < 0)
                end = tokens.Count;
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = start; i < end; i += 3)
            {
                if (i + 2 >= end || tokens[i].Kind != TokenKind.Word || tokens[i + 1].Text != "=" || tokens[i + 2].Kind == TokenKind.Punct)
                    throw Error($"expected key=value, found '{tokens[i].Text}'");
                if (!result.TryAdd(tokens[i].Text, tokens[i + 2].Text))
                    throw Error($"duplicate '{tokens[i].Text}'");
            }
            return result;
        }

        string Required(Dictionary<string, string> kv, string key) =>
            kv.TryGetValue(key, out var v) ? v : throw Error($"missing {key}=");

        void Expect(List<Token> tokens, int count)
        {
            if (tokens.Count != count)
                throw Error($"unexpected text after '{tokens[0].Text}'");
        }

        Opcode ParseOpcode(string word)
        {
            if (word.StartsWith("op_") && ushort.TryParse(word[3..], out var raw))
                return (Opcode)raw;
            if (!char.IsDigit(word[0]) && Enum.TryParse<Opcode>(word, ignoreCase: true, out var op) && Enum.IsDefined(op))
                return op;
            throw Error($"unknown instruction '{word}'");
        }

        ScriptType ParseType(string text)
        {
            if (text.StartsWith("type_") && byte.TryParse(text[5..], out var raw))
                return (ScriptType)raw;
            if (text.Length > 0 && !char.IsDigit(text[0]) && Enum.TryParse<ScriptType>(text, ignoreCase: true, out var t) && Enum.IsDefined(t))
                return t;
            throw Error($"unknown type '{text}'");
        }

        ConcreteType ParseConcrete(string text)
        {
            if (text.StartsWith("c_") && byte.TryParse(text[2..], out var raw))
                return (ConcreteType)raw;
            if (text.Length > 0 && !char.IsDigit(text[0]) && Enum.TryParse<ConcreteType>(text, ignoreCase: true, out var t) && Enum.IsDefined(t))
                return t;
            throw Error($"unknown argument kind '{text}'");
        }

        long Integer(string text)
        {
            bool negative = text.StartsWith('-');
            var body = negative ? text[1..] : text;
            bool ok = body.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? long.TryParse(body[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out long v)
                : long.TryParse(body, NumberStyles.None, CultureInfo.InvariantCulture, out v);
            if (!ok || body.Length > 18)
                throw Error($"invalid number '{text}'");
            return negative ? -v : v;
        }

        /// <summary>Accepts -2^31..2^32-1; values above int.MaxValue wrap, so 0xFFFFFFFF means -1.</summary>
        int I32(string text)
        {
            long v = Integer(text);
            return v is >= int.MinValue and <= uint.MaxValue ? unchecked((int)v) : throw Error($"number '{text}' does not fit in 32 bits");
        }

        ushort U16(string text)
        {
            long v = Integer(text);
            return v is >= 0 and <= ushort.MaxValue ? (ushort)v : throw Error($"number '{text}' must be 0..65535");
        }

        byte U8(string text)
        {
            long v = Integer(text);
            return v is >= 0 and <= byte.MaxValue ? (byte)v : throw Error($"number '{text}' must be 0..255");
        }

        AssemblyException Error(string message) => new(_line, message);

        static string StripComment(string line)
        {
            bool quoted = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (quoted && c == '\\')
                    i++;
                else if (c == '"')
                    quoted = !quoted;
                else if (c == ';' && !quoted)
                    return line[..i];
            }
            return line;
        }

        List<Token> Tokenize(string line)
        {
            var tokens = new List<Token>();
            int i = 0;
            while (i < line.Length)
            {
                char c = line[i];
                if (c is ' ' or '\t')
                {
                    i++;
                }
                else if (c == ';')
                {
                    break;
                }
                else if (c is ',' or '(' or ')' or '=')
                {
                    tokens.Add(new Token(TokenKind.Punct, c.ToString()));
                    i++;
                }
                else if (c == '"')
                {
                    tokens.Add(new Token(TokenKind.String, ReadString(line, ref i)));
                }
                else
                {
                    int start = i;
                    while (i < line.Length && line[i] is not (' ' or '\t' or ',' or '(' or ')' or '=' or ';' or '"'))
                        i++;
                    tokens.Add(new Token(TokenKind.Word, line[start..i]));
                }
            }
            return tokens;
        }

        string ReadString(string line, ref int i)
        {
            var sb = new StringBuilder();
            i++;
            while (true)
            {
                if (i >= line.Length)
                    throw Error("unterminated string");
                char c = line[i++];
                if (c == '"')
                    return sb.ToString();
                if (c != '\\')
                {
                    if (c > 0xFF)
                        throw Error($"character U+{(int)c:X4} cannot be stored in a script string; use \\xHH for single bytes");
                    sb.Append(c);
                    continue;
                }
                if (i >= line.Length)
                    throw Error("unterminated escape");
                char e = line[i++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    case 'x':
                        if (i + 2 > line.Length || !byte.TryParse(line.AsSpan(i, 2), NumberStyles.AllowHexSpecifier, null, out var b))
                            throw Error("\\x must be followed by two hex digits");
                        sb.Append((char)b);
                        i += 2;
                        break;
                    default:
                        throw Error($"unknown escape '\\{e}'");
                }
            }
        }
    }
}
