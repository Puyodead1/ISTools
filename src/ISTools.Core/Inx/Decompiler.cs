using System.Globalization;
using System.Text;

namespace ISTools.Core.Inx;

public sealed class DecompileOptions
{
    /// <summary>Emit a "// bb_N" comment where each block starts, to find the same spot in the assembly listing.</summary>
    public bool BlockComments { get; init; } = true;
}

/// <summary>
/// Renders compiled InstallScript as InstallScript source. Temporaries are folded into expressions and
/// if/else/while are recovered where the jumps allow it; anything else stays as goto. The output is the input
/// format of <see cref="Compiler"/>, so a decompiled script can be edited and compiled back.
/// </summary>
public static class Decompiler
{
    public static string Decompile(InxFile file, DecompileOptions? options = null) =>
        new ScriptPrinter(file, options ?? new DecompileOptions()).Print();

    // ---- IR -------------------------------------------------------------------------------------

    abstract record Expr;
    sealed record VarExpr(ArgKind Kind, int Id) : Expr;
    sealed record ConstExpr(InxArg Value) : Expr;
    /// <summary>A prototype index passed as a number (event handler and variable binding registrations).</summary>
    sealed record ProtoRefExpr(int Index) : Expr;
    sealed record BinaryExpr(string Op, Expr Left, Expr Right) : Expr;
    sealed record UnaryExpr(string Op, Expr Operand) : Expr;
    sealed record IndexExpr(Expr Target, Expr Index) : Expr;
    sealed record CallExpr(string Name, IReadOnlyList<Expr> Args, IReadOnlyList<bool> ByRef) : Expr;
    sealed record PropExpr(Expr Target, string Name, IReadOnlyList<Expr> Args) : Expr;

    enum StmtKind { Label, Assign, If, Goto, Return, Other }

    sealed class Stmt
    {
        public StmtKind Kind;
        /// <summary>Label: its block. If/Goto: the target block.</summary>
        public int Block;
        public VarExpr? Dest;
        public bool SetRef;
        /// <summary>try: its catch block is in <see cref="Block"/>.</summary>
        public bool IsTry;
        /// <summary>Control does not continue to the next statement (abort, exit).</summary>
        public bool Terminal;
        /// <summary>Assign: the value. If: the condition under which the fall-through runs. Return: the value.</summary>
        public Expr? Value;
        public List<Expr> Args = [];
        public List<bool> Lvalue = [];
        /// <summary>Other: builds the line from the formatted arguments, plain and parenthesised as operands.</summary>
        public Func<string[], string[], string>? Format;
    }

    abstract record Node;
    sealed record StmtNode(Stmt Stmt) : Node;
    sealed record IfNode(Expr Condition, List<Node> Then, List<Node>? Else) : Node;
    sealed record WhileNode(Expr Condition, List<Node> Body) : Node;

    static readonly VarExpr LastResult = new(ArgKind.VariantVar, 0);

    // ---- Printer --------------------------------------------------------------------------------

    sealed class ScriptPrinter
    {
        const int HexBytesPerLine = 32;

        readonly InxFile _file;
        readonly DecompileOptions _options;
        /// <summary>The name each prototype is called by in source.</summary>
        readonly string[] _names;
        readonly StringBuilder _out = new();
        int _indent;

        public ScriptPrinter(InxFile file, DecompileOptions options)
        {
            _file = file;
            _options = options;
            _names = CallNames(file);
        }

        public string Print()
        {
            Line("// Decompiled by ISTools. Compile back with: istools inx compile <this file> -o setup.inx");
            Line($"// {_file.Copyright}");
            Line();
            PrintPragmas();
            PrintStructs();
            PrintPrototypes();
            PrintGlobals();
            PrintFunctions();
            return _out.ToString();
        }

        void Line(string text = "")
        {
            if (text.Length > 0)
                _out.Append(' ', _indent * 4);
            _out.Append(text).Append('\n');
        }

        static string DeclaredName(InxFile file, int index)
        {
            var p = file.Prototypes[index];
            return p.Name.Length > 0 ? p.Name : $"func_{index}";
        }

        /// <summary>
        /// Internal functions go by their name; DLL functions by their bare name when that is unambiguous and by
        /// Dll.Name otherwise. Anything that still clashes or is not an identifier is called as proto_N.
        /// </summary>
        static string[] CallNames(InxFile file)
        {
            var protos = file.Prototypes;
            var names = new string[protos.Count];
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < protos.Count; i++)
            {
                if (protos[i].IsPredefined || protos[i].IsDll)
                    continue;
                string name = DeclaredName(file, i);
                names[i] = ScriptSyntax.IsIdentifier(name) && !ScriptSyntax.IsReserved(name) && taken.Add(name) ? name : $"proto_{i}";
            }

            var bareCounts = protos.Where(p => p.IsDll)
                .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            var qualifiedTaken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < protos.Count; i++)
            {
                var p = protos[i];
                if (p.IsPredefined)
                {
                    names[i] = $"proto_{i}";
                    continue;
                }
                if (!p.IsDll)
                    continue;
                string qualified = $"{p.DllName}.{p.Name}";
                if (ScriptSyntax.IsIdentifier(p.Name) && !ScriptSyntax.IsReserved(p.Name) && !taken.Contains(p.Name) && bareCounts[p.Name] == 1)
                    names[i] = p.Name;
                else if (qualified.Split('.').All(ScriptSyntax.IsIdentifier) && qualifiedTaken.Add(qualified))
                    names[i] = qualified;
                else
                    names[i] = $"proto_{i}";
            }
            return names;
        }

        static string NameText(string name) => ScriptSyntax.IsIdentifier(name) ? name : Disassembler.Quote(name);

        void PrintPragmas()
        {
            for (int i = 0; i < _file.HeaderPrefix.Length; i += HexBytesPerLine)
                Line($"#pragma header {Convert.ToHexString(_file.HeaderPrefix, i, Math.Min(HexBytesPerLine, _file.HeaderPrefix.Length - i))}");
            Line($"#pragma scrambled {(_file.Scrambled ? "yes" : "no")}");
            Line($"#pragma debuginfo {(_file.HasDebugInfo ? "yes" : "no")}");
            for (int i = 0; i < _file.DebugInfo.Length; i += HexBytesPerLine)
                Line($"#pragma trailer {Convert.ToHexString(_file.DebugInfo, i, Math.Min(HexBytesPerLine, _file.DebugInfo.Length - i))}");
            Line();
        }

        void PrintStructs()
        {
            for (int i = 0; i < _file.Structs.Count; i++)
            {
                Line($"typedef STRUCT{i}");
                Line("begin");
                _indent++;
                foreach (var m in _file.Structs[i].Members)
                {
                    string type = m.Type == ScriptType.Struct ? $"STRUCT{m.RepCount}" : ScriptSyntax.TypeKeyword(m.Type, dll: true);
                    string rep = m.Type != ScriptType.Struct && m.RepCount != 1 ? $"[{m.RepCount}]" : "";
                    string name = ScriptSyntax.IsIdentifier(m.Name) && !ScriptSyntax.IsReserved(m.Name) ? m.Name : Disassembler.Quote(m.Name);
                    Line($"{type} {name}{rep};");
                }
                _indent--;
                Line("end;");
                Line();
            }
        }

        void PrintPrototypes()
        {
            const PrototypeFlags modifiers = PrototypeFlags.Exported | PrototypeFlags.Stdcall
                | PrototypeFlags.GetProperty | PrototypeFlags.SetProperty | PrototypeFlags.VarArgs;
            for (int i = 0; i < _file.Prototypes.Count; i++)
            {
                var p = _file.Prototypes[i];
                string text;
                if (p.IsPredefined)
                {
                    text = $"prototype predefined(0x{(byte)p.Flags:X2});";
                }
                else
                {
                    var words = new List<string>();
                    if (p.Flags.HasFlag(PrototypeFlags.Exported))
                        words.Add("export");
                    words.Add("prototype");
                    if (p.Flags.HasFlag(PrototypeFlags.Stdcall))
                        words.Add("stdcall");
                    if (p.Flags.HasFlag(PrototypeFlags.VarArgs))
                        words.Add("varargs");
                    if (p.Flags.HasFlag(PrototypeFlags.GetProperty))
                        words.Add("getprop");
                    if (p.Flags.HasFlag(PrototypeFlags.SetProperty))
                        words.Add("setprop");
                    var canonical = (p.IsDll ? PrototypeFlags.Dll : PrototypeFlags.Internal) | (p.Flags & modifiers);
                    if (p.Flags != canonical)
                        words.Add($"flags(0x{(byte)p.Flags:X2})");
                    if (!p.IsDll && p.Align != 0)
                        words.Add($"align({p.Align})");
                    words.Add(ScriptSyntax.TypeKeyword(p.ReturnType, p.IsDll));

                    string name = p.IsDll
                        ? $"{(p.DllName.Split('.').All(ScriptSyntax.IsIdentifier) ? p.DllName : Disassembler.Quote(p.DllName))}.{NameText(p.Name)}"
                        : NameText(DeclaredName(_file, i));
                    var args = p.Args.Select(a =>
                    {
                        bool byRef = ScriptSyntax.IsByRef(a.Concrete);
                        string raw = ScriptSyntax.DefaultConcrete(a.Type, byRef) != a.Concrete ? $"/{(byte)a.Concrete}" : "";
                        return $"{(byRef ? "BYREF " : "")}{ScriptSyntax.TypeKeyword(a.Type, p.IsDll)}{raw}";
                    });
                    text = $"{string.Join(' ', words)} {name}({string.Join(", ", args)});";
                }
                Line(text.PadRight(72) + $" // #{i}");
            }
            Line();
        }

        void PrintGlobals()
        {
            var g = _file.Globals;
            var sizes = StringSizes(g);
            var items = new List<(string, string)>();
            for (int i = 0; i < g.NumberCount; i++)
                items.Add(("NUMBER", $"gn{i}"));
            for (int i = 0; i < g.StringCount; i++)
                items.Add(("STRING", $"gs{i}{(sizes.TryGetValue(i, out var size) ? $"[{size}]" : "")}"));
            for (int i = 0; i < g.Objects.Count; i++)
            {
                var (keyword, suffix) = ScriptSyntax.ObjectDeclText(g.Objects[i], _file.Structs.Count);
                items.Add((keyword, $"{(i == 0 ? "LAST_RESULT" : $"gv{i}")}{suffix}"));
            }
            DeclareRun(items);
            Line();
        }

        static Dictionary<int, ushort> StringSizes(DataDeclList decl)
        {
            var sizes = new Dictionary<int, ushort>();
            foreach (var s in decl.StringVars)
                sizes[s.VarId] = s.Size;
            return sizes;
        }

        /// <summary>Declares variables, grouping consecutive ones of the same type ten to a line.</summary>
        void DeclareRun(List<(string Keyword, string Name)> items)
        {
            for (int i = 0; i < items.Count;)
            {
                int j = i;
                while (j < items.Count && j - i < 10 && items[j].Keyword == items[i].Keyword)
                    j++;
                Line($"{items[i].Keyword} {string.Join(", ", items.Skip(i).Take(j - i).Select(x => x.Name))};");
                i = j;
            }
        }

        void PrintFunctions()
        {
            var starts = new SortedDictionary<int, List<int>>();
            for (int i = 0; i < _file.Prototypes.Count; i++)
            {
                var p = _file.Prototypes[i];
                if (p.HasBody && p.BbId < _file.Blocks.Count)
                {
                    if (!starts.TryGetValue(p.BbId, out var list))
                        starts[p.BbId] = list = [];
                    list.Add(i);
                }
            }

            var covered = new bool[_file.Blocks.Count];
            var startList = starts.Keys.ToList();
            for (int f = 0; f < startList.Count; f++)
            {
                int first = startList[f];
                int limit = f + 1 < startList.Count ? startList[f + 1] - 1 : _file.Blocks.Count - 1;
                int last = first;
                while (last < limit && !_file.Blocks[last].Actions.Any(a => a.Opcode == Opcode.EndFunc))
                    last++;
                for (int b = first; b <= last; b++)
                    covered[b] = true;
                new FunctionPrinter(this, starts[first], first, last).Print();
            }

            var orphans = Enumerable.Range(0, covered.Length).Where(b => !covered[b]).ToList();
            if (orphans.Count > 0)
                Line($"// Blocks outside any function (not compiled): {string.Join(", ", orphans.Select(b => $"bb_{b}"))}");
        }

        sealed class FunctionPrinter(ScriptPrinter owner, List<int> prototypes, int first, int last)
        {
            readonly InxFile _file = owner._file;
            readonly InxPrototype _proto = owner._file.Prototypes[prototypes[0]];
            readonly int[] _argCount = new int[3];
            readonly List<string> _params = [];
            readonly Dictionary<(int Kind, int Index), int> _localNumbers = [];
            HashSet<int> _referenced = [];

            public void Print()
            {
                foreach (var arg in _proto.Args)
                {
                    int kind = ScriptSyntax.KindIndex(arg.Concrete);
                    _argCount[kind]++;
                    _params.Add($"{Prefix(kind)}Arg{_argCount[kind]}");
                }

                var prolog = _file.Blocks[first].Actions.FirstOrDefault();
                bool hasProlog = prolog?.Opcode == Opcode.FuncProlog;

                var flat = new List<Stmt>();
                InxAction? endFunc = null;
                for (int b = first; b <= last; b++)
                {
                    flat.Add(new Stmt { Kind = StmtKind.Label, Block = b });
                    foreach (var action in _file.Blocks[b].Actions)
                    {
                        if (action.Opcode == Opcode.EndFunc)
                        {
                            endFunc = action;
                            break;
                        }
                        if (Convert(action, b) is { } stmt)
                            flat.Add(stmt);
                    }
                }

                flat = Fold(flat, LiveOut(flat));
                var labelPos = LabelPositions(flat);
                var body = Structure(flat, labelPos, 0, flat.Count);
                _referenced = [];
                CollectTargets(body);

                var locals = hasProlog ? prolog!.Locals ?? endFunc?.Locals : null;
                var declarations = NameLocals(flat, locals);

                string alias = prototypes.Count > 1 ? $" alias {string.Join(", ", prototypes.Skip(1).Select(p => owner._names[p]))}" : "";
                owner.Line($"// bb_{first}..bb_{last}");
                owner.Line($"{(hasProlog ? "function" : "program")} {ScriptSyntax.TypeKeyword(_proto.ReturnType, dll: false)} {owner._names[prototypes[0]]}({string.Join(", ", _params)}){alias}");
                owner._indent++;
                owner.DeclareRun(declarations);
                owner._indent--;
                owner.Line("begin");
                owner._indent++;
                PrintNodes(body);
                owner._indent--;
                owner.Line("end;");
                owner.Line();
            }

            /// <summary>
            /// Declares the locals the printed body still refers to, plus any whose declaration carries a size or
            /// type, numbered densely. Temporaries folded away are left out; the compiler allocates its own.
            /// </summary>
            List<(string, string)> NameLocals(List<Stmt> flat, DataDeclList? locals)
            {
                var visible = new[] { new SortedSet<int>(), new SortedSet<int>(), new SortedSet<int>() };
                void See(VarExpr v)
                {
                    int kind = ScriptSyntax.KindIndex(v.Kind), index = -v.Id - 100;
                    if (v.Id <= -101 && index > _argCount[kind])
                        visible[kind].Add(index);
                }
                foreach (var s in flat)
                {
                    if (s.Dest is not null)
                        See(s.Dest);
                    foreach (var (v, _) in Uses(s))
                        See(v);
                }

                var sizes = new Dictionary<int, ushort>();
                if (locals is not null)
                {
                    foreach (var (id, size) in StringSizes(locals))
                    {
                        if (id + 1 > _argCount[0])
                        {
                            visible[0].Add(id + 1);
                            sizes[id + 1] = size;
                        }
                    }
                    for (int i = _argCount[2]; i < locals.Objects.Count; i++)
                        if (locals.Objects[i] != ScriptSyntax.VariantDecl)
                            visible[2].Add(i + 1);
                }

                var items = new List<(string, string)>();
                for (int kind = 0; kind < 3; kind++)
                {
                    int n = 0;
                    foreach (int index in visible[kind])
                    {
                        _localNumbers[(kind, index)] = ++n;
                        string name = $"{Prefix(kind)}Local{n}";
                        if (kind == 0)
                        {
                            items.Add(("STRING", sizes.TryGetValue(index, out var size) ? $"{name}[{size}]" : name));
                        }
                        else if (kind == 1)
                        {
                            items.Add(("NUMBER", name));
                        }
                        else
                        {
                            var decl = locals is not null && index - 1 < locals.Objects.Count ? locals.Objects[index - 1] : ScriptSyntax.VariantDecl;
                            var (keyword, suffix) = ScriptSyntax.ObjectDeclText(decl, _file.Structs.Count);
                            items.Add((keyword, name + suffix));
                        }
                    }
                }
                return items;
            }

            // ---- Conversion ----

            Stmt? Convert(InxAction a, int block)
            {
                var args = a.Args;
                bool DestAt0(int count) => args.Count == count && args[0].IsVariable;
                VarExpr V(int i) => new(args[i].Kind, args[i].Number);
                Expr E(int i) => ToExpr(args[i]);

                switch (a.Opcode)
                {
                    case Opcode.Nop or Opcode.Nop39 or Opcode.FuncProlog:
                        return null;
                    case Opcode.Assign when DestAt0(2):
                        return Assign(V(0), E(1));
                    case Opcode.PropPutRef when DestAt0(2):
                        return new Stmt { Kind = StmtKind.Assign, Dest = V(0), Value = E(1), SetRef = true };
                    case Opcode.BitNot when DestAt0(2):
                        return Assign(V(0), new UnaryExpr("~", E(1)));
                    case Opcode.Deref when DestAt0(2):
                        return Assign(V(0), new UnaryExpr("*", E(1)));
                    case Opcode.AddressOf when DestAt0(2):
                        return Assign(V(0), new UnaryExpr("&", E(1)));
                    case Opcode.GetByte when DestAt0(3):
                        return Assign(V(0), new IndexExpr(E(1), E(2)));
                    case Opcode.SetByte when args.Count == 3 && args[0].IsVariable:
                        return Other(a, [true, false, false], (t, o) => $"{o[0]}[{t[1]}] = {t[2]};");
                    case Opcode.If when args.Count == 2 && args[0].Kind == ArgKind.NumberConst:
                        return new Stmt { Kind = StmtKind.If, Block = block + args[0].Number, Value = E(1) };
                    case Opcode.Goto when args.Count == 1 && args[0].Kind == ArgKind.NumberConst:
                        return new Stmt { Kind = StmtKind.Goto, Block = block + args[0].Number };
                    case Opcode.Return when args.Count == 1:
                        return new Stmt { Kind = StmtKind.Return, Value = E(0) };
                    case Opcode.Return36 when args.Count == 0:
                        return new Stmt { Kind = StmtKind.Return };
                    case Opcode.Abort when args.Count == 0:
                    {
                        var stmt = Other(a, [], (_, _) => "abort;");
                        stmt.Terminal = true;
                        return stmt;
                    }
                    case Opcode.Exit when args.Count == 0:
                    {
                        var stmt = Other(a, [], (_, _) => "exit;");
                        stmt.Terminal = true;
                        return stmt;
                    }
                    case Opcode.Try when TryLayoutMatches(a, block):
                    {
                        var stmt = Other(a, [false, false], (_, _) => "try");
                        stmt.IsTry = true;
                        stmt.Block = block + args[0].Number;
                        return stmt;
                    }
                    case Opcode.EndTry when args.Count == 0:
                        return Other(a, [], (_, _) => "catch");
                    case Opcode.EndCatch when args.Count == 0:
                        return Other(a, [], (_, _) => "endcatch;");
                    case Opcode.DllCall or Opcode.InternalCall when a.Operand < _file.Prototypes.Count
                        && !_file.Prototypes[a.Operand].IsPredefined
                        && _file.Prototypes[a.Operand].IsDll == (a.Opcode == Opcode.DllCall):
                        return Assign(LastResult, Call(a.Operand, args));
                    case Opcode.PropGet when args.Count >= 2 && args[1].Kind == ArgKind.StringConst:
                        return Assign(LastResult, new PropExpr(E(0), args[1].Text ?? "", args.Skip(2).Select(ToExpr).ToList()));
                    case Opcode.PropPut when args.Count >= 3 && args[1].Kind == ArgKind.StringConst:
                    {
                        string name = args[1].Text ?? "";
                        return Other(a, args.Select(_ => false).ToArray(), (t, o) => $"{o[0]}.{PropSuffix(name, t[2..^1])} = {t[^1]};");
                    }
                }

                if (ScriptSyntax.ValueBuiltins.FirstOrDefault(b => b.Opcode == a.Opcode) is { Name: not null } value)
                    return Assign(LastResult, new CallExpr(value.Name, args.Select(ToExpr).ToList(), args.Select(_ => false).ToList()));

                if (ScriptSyntax.StatementBuiltins.FirstOrDefault(b => b.Opcode == a.Opcode) is { Name: not null } statement
                    && (!statement.WritesFirst || (args.Count > 0 && args[0].IsVariable)))
                {
                    return Other(a, args.Select((_, i) => i == 0 && statement.WritesFirst).ToArray(),
                        (t, _) => $"{statement.Name}({string.Join(", ", t)});");
                }

                if (ScriptSyntax.BinaryOperator(a.Opcode) is { } op && DestAt0(3))
                    return Assign(V(0), new BinaryExpr(op, E(1), E(2)));

                // No source syntax: keep the action as __mnemonic(args), treating every variable as written.
                string mnemonic = a.Opcode is Opcode.IndirectStruct or Opcode.DllCall or Opcode.InternalCall
                    ? $"__{Disassembler.Mnemonic(a.Opcode)}_{a.Operand}"
                    : $"__{Disassembler.Mnemonic(a.Opcode)}";
                var raw = Other(a, args.Select(_ => true).ToArray(), (t, _) => $"{mnemonic}({string.Join(", ", t)});");
                if (a.Opcode == Opcode.HandlerEx)
                    ProtoArgument(raw, 1);
                if (a.Opcode == Opcode.BindVariable)
                {
                    ProtoArgument(raw, 1);
                    ProtoArgument(raw, 2);
                }
                return raw;
            }

            void ProtoArgument(Stmt s, int index)
            {
                if (index < s.Args.Count && s.Args[index] is ConstExpr { Value: { Kind: ArgKind.NumberConst, Number: var n } }
                    && n >= 0 && n < _file.Prototypes.Count)
                    s.Args[index] = new ProtoRefExpr(n);
            }

            /// <summary>try names the block after its endtry and the block after its endcatch, which the plain form implies.</summary>
            bool TryLayoutMatches(InxAction a, int block)
            {
                if (a.Args.Count != 2 || a.Args.Any(x => x.Kind != ArgKind.NumberConst))
                    return false;
                int catchBlock = block + a.Args[0].Number, endBlock = block + a.Args[1].Number;
                return catchBlock > block && endBlock > catchBlock && endBlock <= _file.Blocks.Count
                    && _file.Blocks[catchBlock - 1].Actions.LastOrDefault()?.Opcode == Opcode.EndTry
                    && _file.Blocks[endBlock - 1].Actions.LastOrDefault()?.Opcode == Opcode.EndCatch;
            }

            static Stmt Assign(VarExpr dest, Expr value) => new() { Kind = StmtKind.Assign, Dest = dest, Value = value };

            static Stmt Other(InxAction a, bool[] lvalue, Func<string[], string[], string> format) => new()
            {
                Kind = StmtKind.Other,
                Args = a.Args.Select(ToExpr).ToList(),
                Lvalue = [.. lvalue],
                Format = format,
            };

            CallExpr Call(int proto, List<InxArg> args)
            {
                var formal = _file.Prototypes[proto].Args;
                return new CallExpr(owner._names[proto], args.Select(ToExpr).ToList(),
                    args.Select((_, i) => i < formal.Count && ScriptSyntax.IsByRef(formal[i].Concrete)).ToList());
            }

            static Expr ToExpr(InxArg arg) => arg.IsVariable ? new VarExpr(arg.Kind, arg.Number) : new ConstExpr(arg);

            // ---- Folding ----

            static IEnumerable<(VarExpr Var, bool Lvalue)> Uses(Stmt s)
            {
                if (s.Value is not null)
                    foreach (var u in Uses(s.Value))
                        yield return u;
                for (int i = 0; i < s.Args.Count; i++)
                {
                    if (s.Lvalue[i] && s.Args[i] is VarExpr v)
                        yield return (v, true);
                    else
                        foreach (var u in Uses(s.Args[i]))
                            yield return u;
                }
            }

            static IEnumerable<(VarExpr Var, bool Lvalue)> Uses(Expr e)
            {
                switch (e)
                {
                    case VarExpr v:
                        yield return (v, false);
                        break;
                    case BinaryExpr b:
                        foreach (var u in Uses(b.Left)) yield return u;
                        foreach (var u in Uses(b.Right)) yield return u;
                        break;
                    case UnaryExpr { Op: "&", Operand: VarExpr v }:
                        yield return (v, true);
                        break;
                    case UnaryExpr u1:
                        foreach (var u in Uses(u1.Operand)) yield return u;
                        break;
                    case IndexExpr ix:
                        foreach (var u in Uses(ix.Target)) yield return u;
                        foreach (var u in Uses(ix.Index)) yield return u;
                        break;
                    case CallExpr c:
                        for (int i = 0; i < c.Args.Count; i++)
                        {
                            if (c.ByRef[i] && c.Args[i] is VarExpr v)
                                yield return (v, true);
                            else
                                foreach (var u in Uses(c.Args[i])) yield return u;
                        }
                        break;
                    case PropExpr p:
                        foreach (var u in Uses(p.Target)) yield return u;
                        foreach (var a in p.Args)
                            foreach (var u in Uses(a)) yield return u;
                        break;
                }
            }

            /// <summary>Variables a statement writes, including LAST_RESULT when a folded call or property read runs inside it.</summary>
            static IEnumerable<VarExpr> Defs(Stmt s)
            {
                if (s.Dest is not null)
                    yield return s.Dest;
                foreach (var (v, lvalue) in Uses(s))
                    if (lvalue)
                        yield return v;
                if ((s.Value is not null && SetsLastResult(s.Value)) || s.Args.Any(SetsLastResult))
                    yield return LastResult;
            }

            static bool SetsLastResult(Expr e) => e switch
            {
                CallExpr or PropExpr => true,
                BinaryExpr b => SetsLastResult(b.Left) || SetsLastResult(b.Right),
                UnaryExpr u => SetsLastResult(u.Operand),
                IndexExpr ix => SetsLastResult(ix.Target) || SetsLastResult(ix.Index),
                _ => false,
            };

            static bool IsTemporary(VarExpr v) => v.Id <= -101 || v == LastResult;

            static Dictionary<int, int> LabelPositions(List<Stmt> flat)
            {
                var labelPos = new Dictionary<int, int>();
                for (int i = 0; i < flat.Count; i++)
                    if (flat[i].Kind == StmtKind.Label)
                        labelPos[flat[i].Block] = i;
                return labelPos;
            }

            /// <summary>
            /// For each statement, the variables that may still be read before being assigned again. In a function
            /// with try, any statement can continue at a catch block. Writes through references do not end a lifetime.
            /// </summary>
            static HashSet<VarExpr>[] LiveOut(List<Stmt> flat)
            {
                var labelPos = LabelPositions(flat);
                var catches = flat.Where(s => s.IsTry && labelPos.ContainsKey(s.Block)).Select(s => labelPos[s.Block]).ToList();
                int n = flat.Count;
                var succ = new List<int>[n];
                var uses = new HashSet<VarExpr>[n];
                for (int i = 0; i < n; i++)
                {
                    var s = flat[i];
                    var list = new List<int>(catches);
                    bool next = s.Kind switch
                    {
                        StmtKind.Goto or StmtKind.Return => false,
                        StmtKind.Other => !s.Terminal,
                        _ => true,
                    };
                    if (next && i + 1 < n)
                        list.Add(i + 1);
                    if (s.Kind is StmtKind.If or StmtKind.Goto && labelPos.TryGetValue(s.Block, out int target))
                        list.Add(target);
                    succ[i] = list;
                    uses[i] = Uses(s).Select(u => u.Var).ToHashSet();
                }

                var liveIn = Enumerable.Range(0, n).Select(_ => new HashSet<VarExpr>()).ToArray();
                var liveOut = Enumerable.Range(0, n).Select(_ => new HashSet<VarExpr>()).ToArray();
                for (bool changed = true; changed;)
                {
                    changed = false;
                    for (int i = n - 1; i >= 0; i--)
                    {
                        foreach (int t in succ[i])
                            foreach (var v in liveIn[t])
                                changed |= liveOut[i].Add(v);
                        foreach (var v in uses[i])
                            changed |= liveIn[i].Add(v);
                        foreach (var v in liveOut[i])
                            if (v != flat[i].Dest)
                                changed |= liveIn[i].Add(v);
                    }
                }
                return liveOut;
            }

            /// <summary>
            /// Folds the run of temporary assignments right before each statement into it. Walking back from the
            /// nearest, each folded variable must be read exactly once, further left than the previous one (so the
            /// source order of evaluation is the original order), and not interact with the ones already folded.
            /// </summary>
            static List<Stmt> Fold(List<Stmt> flat, HashSet<VarExpr>[] liveOut)
            {
                var result = new List<Stmt>(flat.Count);
                for (int j = 0; j < flat.Count; j++)
                {
                    var s = flat[j];
                    if (s.Kind != StmtKind.Label)
                    {
                        var uses = Uses(s).ToList();
                        int limit = uses.Count;
                        var foldedDefs = new HashSet<VarExpr>();
                        var foldedReads = new HashSet<VarExpr>();
                        while (result.Count > 0
                            && result[^1] is { Kind: StmtKind.Assign, SetRef: false, Dest: { } d, Value: { } value } prev
                            && IsTemporary(d))
                        {
                            int pos = uses.FindIndex(u => u.Var == d);
                            if (pos < 0 || pos >= limit || uses.FindLastIndex(u => u.Var == d) != pos || uses[pos].Lvalue
                                || foldedDefs.Contains(d) || foldedReads.Contains(d)
                                || Uses(value).Any(u => foldedDefs.Contains(u.Var))
                                || (s.Dest != d && liveOut[j].Contains(d)))
                                break;
                            Substitute(s, d, value);
                            foldedDefs.UnionWith(Defs(prev));
                            foldedReads.UnionWith(Uses(prev).Select(u => u.Var));
                            limit = pos;
                            result.RemoveAt(result.Count - 1);
                        }
                    }
                    result.Add(s);
                }
                return result;
            }

            static void Substitute(Stmt s, VarExpr target, Expr with)
            {
                if (s.Value is not null)
                    s.Value = Replace(s.Value, target, with);
                for (int i = 0; i < s.Args.Count; i++)
                    if (!s.Lvalue[i])
                        s.Args[i] = Replace(s.Args[i], target, with);
            }

            static Expr Replace(Expr e, VarExpr target, Expr with) => e switch
            {
                VarExpr v when v == target => with,
                BinaryExpr b => b with { Left = Replace(b.Left, target, with), Right = Replace(b.Right, target, with) },
                UnaryExpr { Op: not "&" } u => u with { Operand = Replace(u.Operand, target, with) },
                IndexExpr ix => ix with { Target = Replace(ix.Target, target, with), Index = Replace(ix.Index, target, with) },
                CallExpr c => c with { Args = c.Args.Select((a, i) => c.ByRef[i] ? a : Replace(a, target, with)).ToList() },
                PropExpr p => p with { Target = Replace(p.Target, target, with), Args = p.Args.Select(a => Replace(a, target, with)).ToList() },
                _ => e,
            };

            // ---- Structuring ----

            static List<Node> Structure(List<Stmt> flat, Dictionary<int, int> labelPos, int start, int end)
            {
                var nodes = new List<Node>();
                int i = start;
                while (i < end)
                {
                    var st = flat[i];
                    if (st.Kind == StmtKind.If && labelPos.TryGetValue(st.Block, out int p) && p > i && p <= end)
                    {
                        int g = p - 1;
                        while (g > i && flat[g].Kind == StmtKind.Label)
                            g--;
                        if (g > i && flat[g].Kind == StmtKind.Goto && labelPos.TryGetValue(flat[g].Block, out int h))
                        {
                            if (h >= start && h < i && Enumerable.Range(h, i - h).All(k => flat[k].Kind == StmtKind.Label))
                            {
                                nodes.Add(new WhileNode(st.Value!, Structure(flat, labelPos, i + 1, g)));
                                i = g + 1;
                                continue;
                            }
                            if (h > p && h <= end)
                            {
                                nodes.Add(new IfNode(st.Value!, Structure(flat, labelPos, i + 1, g), Structure(flat, labelPos, g + 1, h)));
                                i = h;
                                continue;
                            }
                        }
                        nodes.Add(new IfNode(st.Value!, Structure(flat, labelPos, i + 1, p), null));
                        i = p;
                        continue;
                    }
                    nodes.Add(new StmtNode(st));
                    i++;
                }
                return nodes;
            }

            void CollectTargets(List<Node> nodes)
            {
                foreach (var node in nodes)
                {
                    switch (node)
                    {
                        case StmtNode { Stmt.Kind: StmtKind.If or StmtKind.Goto } s:
                            _referenced.Add(s.Stmt.Block);
                            break;
                        case IfNode n:
                            CollectTargets(n.Then);
                            if (n.Else is not null)
                                CollectTargets(n.Else);
                            break;
                        case WhileNode w:
                            CollectTargets(w.Body);
                            break;
                    }
                }
            }

            // ---- Output ----

            void PrintNodes(List<Node> nodes)
            {
                foreach (var node in nodes)
                {
                    switch (node)
                    {
                        case StmtNode { Stmt: var s }:
                            PrintStmt(s);
                            break;
                        case IfNode n:
                            owner.Line($"if ({Format(n.Condition)}) then");
                            owner._indent++;
                            PrintNodes(n.Then);
                            owner._indent--;
                            if (n.Else is not null)
                            {
                                owner.Line("else");
                                owner._indent++;
                                PrintNodes(n.Else);
                                owner._indent--;
                            }
                            owner.Line("endif;");
                            break;
                        case WhileNode w:
                            owner.Line($"while ({Format(w.Condition)})");
                            owner._indent++;
                            PrintNodes(w.Body);
                            owner._indent--;
                            owner.Line("endwhile;");
                            break;
                    }
                }
            }

            void PrintStmt(Stmt s)
            {
                switch (s.Kind)
                {
                    case StmtKind.Label:
                        if (_referenced.Contains(s.Block))
                        {
                            int saved = owner._indent;
                            owner._indent = Math.Max(0, saved - 1);
                            owner.Line($"{LabelName(s.Block)}:");
                            owner._indent = saved;
                        }
                        else if (owner._options.BlockComments)
                        {
                            owner.Line($"// bb_{s.Block}");
                        }
                        break;
                    case StmtKind.Assign when s.Dest == LastResult && s.Value is CallExpr or PropExpr:
                        owner.Line($"{Format(s.Value!)};");
                        break;
                    case StmtKind.Assign:
                        owner.Line($"{(s.SetRef ? "set " : "")}{Format(s.Dest!)} = {Format(s.Value!)};");
                        break;
                    case StmtKind.If:
                        owner.Line($"if ({Format(Negate(s.Value!))}) goto {LabelName(s.Block)};");
                        break;
                    case StmtKind.Goto:
                        owner.Line($"goto {LabelName(s.Block)};");
                        break;
                    case StmtKind.Return:
                        owner.Line(s.Value is null ? "return;" : $"return {Format(s.Value)};");
                        break;
                    case StmtKind.Other:
                        owner.Line(s.Format!(s.Args.Select(Format).ToArray(), s.Args.Select(Operand).ToArray()));
                        break;
                }
            }

            static string LabelName(int block) => $"label_bb{block}";

            static Expr Negate(Expr e) => e switch
            {
                BinaryExpr { Op: "=" } b => b with { Op = "!=" },
                BinaryExpr { Op: "!=" } b => b with { Op = "=" },
                BinaryExpr { Op: "<" } b => b with { Op = ">=" },
                BinaryExpr { Op: ">=" } b => b with { Op = "<" },
                BinaryExpr { Op: ">" } b => b with { Op = "<=" },
                BinaryExpr { Op: "<=" } b => b with { Op = ">" },
                _ => new UnaryExpr("!", e),
            };

            string Format(Expr e) => e switch
            {
                VarExpr v => VariableName(v),
                ConstExpr { Value: var c } => c.Kind == ArgKind.StringConst ? Disassembler.Quote(c.Text ?? "") : Number(c.Number),
                ProtoRefExpr r => owner._names[r.Index],
                BinaryExpr b => $"{Operand(b.Left)} {b.Op} {Operand(b.Right)}",
                UnaryExpr u => $"{u.Op}{Operand(u.Operand)}",
                IndexExpr ix => $"{Operand(ix.Target)}[{Format(ix.Index)}]",
                CallExpr c => $"{c.Name}({string.Join(", ", c.Args.Select(Format))})",
                PropExpr p => $"{Operand(p.Target)}.{PropSuffix(p.Name, p.Args.Select(Format).ToArray())}",
                _ => "?",
            };

            /// <summary><c>name</c>, <c>name(args)</c>, or <c>(args)</c> for the unnamed default member.</summary>
            static string PropSuffix(string name, string[] args)
            {
                string text = name.Length == 0 || ScriptSyntax.IsIdentifier(name) ? name : Disassembler.Quote(name);
                return args.Length > 0 || name.Length == 0 ? $"{text}({string.Join(", ", args)})" : text;
            }

            string Operand(Expr e) => e is BinaryExpr or UnaryExpr ? $"({Format(e)})" : Format(e);

            static string Number(int n) =>
                n is > -0x10000 and < 0x1000000 ? n.ToString(CultureInfo.InvariantCulture) : $"0x{(uint)n:X8}";

            string VariableName(VarExpr v)
            {
                if (v == LastResult)
                    return "LAST_RESULT";
                int kind = ScriptSyntax.KindIndex(v.Kind);
                if (v.Id >= 0)
                    return $"g{"snv"[kind]}{v.Id}";
                if (v.Id <= -101)
                {
                    int index = -v.Id - 100;
                    if (index <= _argCount[kind])
                        return $"{Prefix(kind)}Arg{index}";
                    if (_localNumbers.TryGetValue((kind, index), out int n))
                        return $"{Prefix(kind)}Local{n}";
                }
                return $"{"snv"[kind]}_{-v.Id}";
            }
        }
    }

    static string Prefix(int kind) => kind switch { 0 => "sz", 1 => "n", _ => "obj" };
}
