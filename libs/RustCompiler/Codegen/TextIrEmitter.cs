using System.Text;
using RustCompiler.Ast;
using RustCompiler.Lexer;
using RustCompiler.Parser;

namespace RustCompiler.Codegen;

/// <summary>
/// Compiles a parsed Rust module into TextIR source text.
/// All free functions become static methods of a class named Program.
/// </summary>
public sealed class TextIrEmitter
{
    // ── Module-level state ─────────────────────────────────────────────────────
    private string _moduleName = "Main";

    // ── Per-method state: use a two-pass approach ─────────────────────────────
    // 1st pass: collect locals (incl. generated temps) into _methodLocals
    // 2nd pass: emit body into _bodyBuffer
    // Final:    prepend local declarations + body into the main buffer

    private readonly List<(string name, string irType)> _methodLocals = new();
    private readonly HashSet<string> _declaredLocals = new();

    // Active buffer (either main or body during method emission)
    private StringBuilder _buf = new();
    private int _indent = 0;
    private string Ind => new string(' ', _indent * 4);

    // ── Public entry ──────────────────────────────────────────────────────────

    public string Compile(string rustSource, string moduleName = "Main")
    {
        _moduleName = moduleName;
        var lexer = new RustLexer(rustSource);
        var tokens = lexer.Tokenize();
        var parser = new RustParser(tokens);
        var module = parser.ParseModule(moduleName);
        return Emit(module);
    }

    private string Emit(RustModule module)
    {
        var main = new StringBuilder();
        main.AppendLine($"module {module.Name} version 1.0.0");
        main.AppendLine();
        main.AppendLine("class Program {");

        foreach (var item in module.Items.OfType<FnItem>())
        {
            var methodText = EmitFunction(item);
            main.Append(methodText);
        }

        main.AppendLine("}");
        return main.ToString();
    }

    // ── Functions ──────────────────────────────────────────────────────────────

    private string EmitFunction(FnItem fn)
    {
        // Reset per-method state
        _methodLocals.Clear();
        _declaredLocals.Clear();

        var irName = fn.Name == "main" ? "Main" : ToPascalCase(fn.Name);
        var retIrType = MapType(fn.ReturnType);

        // Params (skip self)
        var paramParts = fn.Params
            .Where(p => !p.IsSelf)
            .Select(p => $"{SanitizeName(p.Name)}: {MapType(p.Type)}")
            .ToList();

        // Pre-collect locals from body
        CollectLocals(fn.Body);

        // Emit body into temp buffer
        var savedBuf = _buf;
        var savedIndent = _indent;
        _buf = new StringBuilder();
        _indent = 2; // inside class body + inside method

        EmitBlock(fn.Body, isTopLevel: true);

        // Ensure a trailing ret
        _buf.AppendLine($"{Ind}ret");

        var bodyText = _buf.ToString();
        _buf = savedBuf;
        _indent = savedIndent;

        // Build method text
        var sb = new StringBuilder();
        var paramList = string.Join(", ", paramParts);
        sb.AppendLine($"    static method {irName}({paramList}) -> {retIrType} {{");

        foreach (var (lname, ltype) in _methodLocals)
            sb.AppendLine($"        local {lname}: {ltype}");
        if (_methodLocals.Count > 0)
            sb.AppendLine();

        sb.Append(bodyText);
        sb.AppendLine("    }");
        sb.AppendLine();
        return sb.ToString();
    }

    // ── Local collection pre-pass ──────────────────────────────────────────────

    private void CollectLocals(BlockExpr block)
    {
        foreach (var stmt in block.Stmts)
            CollectLocalsStmt(stmt);
        if (block.Tail != null)
            CollectLocalsExpr(block.Tail);
    }

    private void CollectLocalsStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case LetStmt let when let.Name != "_" && !_declaredLocals.Contains(let.Name):
                DeclareLocal(let.Name, let.TypeAnnotation != null ? MapType(let.TypeAnnotation) : InferType(let.Init));
                if (let.Init != null) CollectLocalsExpr(let.Init);
                break;
            case LetStmt let when let.Init != null:
                CollectLocalsExpr(let.Init);
                break;
            case ExprStmt es: CollectLocalsExpr(es.Expr); break;
            case ReturnStmt rs when rs.Value != null: CollectLocalsExpr(rs.Value); break;
        }
    }

    private void CollectLocalsExpr(Expr expr)
    {
        switch (expr)
        {
            case BlockExpr b: CollectLocals(b); break;
            case IfExpr ie:
                CollectLocalsExpr(ie.Condition);
                CollectLocals(ie.Then);
                if (ie.Else != null) CollectLocalsExpr(ie.Else);
                break;
            case WhileExpr we:
                CollectLocalsExpr(we.Condition);
                CollectLocals(we.Body);
                // Need a cond temp if condition is complex
                if (!IsSimpleBinaryCondition(we.Condition))
                    DeclareTemp("__cond", "bool");
                break;
            case LoopExpr le:
                CollectLocals(le.Body);
                break;
            case ForExpr fe:
                if (!_declaredLocals.Contains(fe.VarName))
                    DeclareLocal(fe.VarName, "object");
                CollectLocals(fe.Body);
                break;
            case MatchExpr me:
                CollectLocalsExpr(me.Scrutinee);
                DeclareTemp("__match", "object");
                // If scrutinee is a tuple, also declare element temps
                if (me.Scrutinee is TupleExpr te)
                    for (int i = 0; i < te.Elements.Count; i++)
                        DeclareLocal($"__telem_{i}_0", "object");
                foreach (var arm in me.Arms)
                {
                    foreach (var pat in arm.Patterns)
                        CollectPatternBindings(pat);
                    CollectLocalsExpr(arm.Body);
                }
                break;
            case BinaryExpr be: CollectLocalsExpr(be.Left); CollectLocalsExpr(be.Right); break;
            case AssignExpr ae: CollectLocalsExpr(ae.Value); break;
            case CallExpr ce: foreach (var a in ce.Args) CollectLocalsExpr(a); break;
            case MethodCallExpr mc: CollectLocalsExpr(mc.Receiver); foreach (var a in mc.Args) CollectLocalsExpr(a); break;
            case MacroCallExpr macro: foreach (var a in macro.Args) CollectLocalsExpr(a); break;
        }
    }

    private void CollectPatternBindings(MatchPattern pat)
    {
        if (pat is TupleStructPattern tsp)
        {
            foreach (var f in tsp.Fields)
            {
                if (f is BindingPattern bp && bp.Name != "_")
                    DeclareLocal(bp.Name, "object");
                else CollectPatternBindings(f);
            }
        }
        else if (pat is TuplePattern tp)
        {
            foreach (var elem in tp.Elements)
                CollectPatternBindings(elem);
        }
        else if (pat is BindingPattern b && b.Name != "_")
            DeclareLocal(b.Name, "object");
    }

    private void DeclareLocal(string name, string irType)
    {
        if (!_declaredLocals.Contains(name))
        {
            _declaredLocals.Add(name);
            _methodLocals.Add((SanitizeName(name), irType));
        }
    }

    private string DeclareTemp(string prefix, string irType)
    {
        int idx = _methodLocals.Count(l => l.name.StartsWith(prefix.TrimStart('_')));
        var name = $"{prefix}_{idx}";
        DeclareLocal(name, irType);
        return SanitizeName(name);
    }

    private string GetNextTemp(string prefix, string irType)
    {
        for (int idx = 0; ; idx++)
        {
            var name = $"{prefix}_{idx}";
            if (!_declaredLocals.Contains(name))
            {
                DeclareLocal(name, irType);
                return SanitizeName(name);
            }
            // name already declared, try next index
        }
    }

    // ── Block emission ──────────────────────────────────────────────────────────

    private void EmitBlock(BlockExpr block, bool isTopLevel = false)
    {
        foreach (var stmt in block.Stmts)
            EmitStmt(stmt);

        if (block.Tail != null && !isTopLevel)
        {
            EmitExpr(block.Tail);
        }
        else if (block.Tail != null && isTopLevel)
        {
            // Top-level: if it's not void, store to return somehow; for now just emit
            EmitExpr(block.Tail);
        }
    }

    // ── Statements ──────────────────────────────────────────────────────────────

    private void EmitStmt(Stmt stmt)
    {
        switch (stmt)
        {
            case LetStmt let: EmitLetStmt(let); break;
            case ReturnStmt ret: EmitReturnStmt(ret); break;
            case ExprStmt es: EmitExprStmt(es); break;
        }
    }

    private void EmitLetStmt(LetStmt let)
    {
        if (let.Init == null) return;

        EmitInitExpr(let.Init, let.Name);
    }

    private void EmitInitExpr(Expr init, string targetName)
    {
        // Special: io::stdin() → skip (no real value, it's a marker)
        if (init is CallExpr callExpr && callExpr.Callee is PathExpr callPath)
        {
            if (callPath.FullPath is "io::stdin" or "io::stdout")
            {
                if (targetName != "_")
                    W($"ldstr \"__stdin\" // stdin handle placeholder");
                else return;
                W($"stloc {SanitizeName(targetName)}");
                return;
            }
        }

        EmitExpr(init);

        if (targetName != "_")
            W($"stloc {SanitizeName(targetName)}");
        else
            W($"pop");
    }

    private void EmitReturnStmt(ReturnStmt ret)
    {
        if (ret.Value != null)
            EmitExpr(ret.Value);
        W("ret");
    }

    private void EmitExprStmt(ExprStmt es)
    {
        bool produces = ProducesValue(es.Expr);
        EmitExpr(es.Expr);
        if (produces && es.HasSemi)
        {
            // only pop if the expr is not already "consumed"
            if (es.Expr is not (IfExpr or WhileExpr or LoopExpr or ForExpr
                or MatchExpr or AssignExpr or MacroCallExpr { MacroName: "println" or "print" or "eprint" or "eprintln" or "panic" }
                or ReturnExpr or BreakExpr or ContinueExpr))
            {
                W("pop");
            }
        }
    }

    // ── Expressions ─────────────────────────────────────────────────────────────

    private void EmitExpr(Expr expr)
    {
        switch (expr)
        {
            case LiteralExpr lit: EmitLit(lit); break;
            case PathExpr path: EmitPath(path); break;
            case BinaryExpr bin: EmitBinary(bin); break;
            case UnaryExpr un: EmitUnary(un); break;
            case AssignExpr asgn: EmitAssign(asgn); break;
            case CallExpr call: EmitCallExpr(call); break;
            case MethodCallExpr mc: EmitMethodCall(mc); break;
            case MacroCallExpr macro: EmitMacro(macro); break;
            case BlockExpr blk: EmitBlock(blk); break;
            case IfExpr iff: EmitIf(iff); break;
            case WhileExpr wh: EmitWhile(wh); break;
            case LoopExpr lp: EmitLoop(lp); break;
            case ForExpr fe: EmitFor(fe); break;
            case MatchExpr me: EmitMatch(me); break;
            case IndexExpr idx:
                EmitExpr(idx.Array); EmitExpr(idx.Index); W("ldelem");
                break;
            case ReturnExpr ret:
                if (ret.Value != null) EmitExpr(ret.Value);
                W("ret");
                break;
            case BreakExpr: W("break"); break;
            case ContinueExpr: W("continue"); break;
            case TupleExpr t:
                if (t.Elements.Count > 0) EmitExpr(t.Elements[0]);
                else W("ldnull // ()");
                break;
            case ArrayExpr arr:
                W("newarr object");
                break;
            case ClosureExpr cls:
                // Emit body; param list is ignored (closure args captured in outer scope)
                EmitExpr(cls.Body);
                break;
            case QuestionExpr qe:
                EmitExpr(qe.Inner); // strip ? for now
                break;
            case RangeExpr rng:
                W("ldnull // range");
                break;
            default:
                W($"ldnull // unhandled: {expr.GetType().Name}");
                break;
        }
    }

    private void EmitLit(LiteralExpr lit)
    {
        switch (lit.Kind)
        {
            case LiteralExpr.LitKind.Int:
                W($"ldc.i4 {lit.Value}");
                break;
            case LiteralExpr.LitKind.Float:
                var fval = Convert.ToString(lit.Value, System.Globalization.CultureInfo.InvariantCulture)!;
                if (!fval.Contains('.') && !fval.Contains('e')) fval += ".0";
                W($"ldc.r8 {fval}");
                break;
            case LiteralExpr.LitKind.Str:
                var s = ((string)lit.Value!).Replace("\\", "\\\\").Replace("\"", "\\\"")
                    .Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
                W($"ldstr \"{s}\"");
                break;
            case LiteralExpr.LitKind.Bool:
                W($"ldc.i4 {((bool)lit.Value! ? 1 : 0)}");
                break;
            default:
                W("ldnull");
                break;
        }
    }

    private void EmitPath(PathExpr path)
    {
        var full = path.FullPath;
        switch (full)
        {
            case "true": W("ldc.i4 1"); return;
            case "false": W("ldc.i4 0"); return;
            case "None": W("ldnull"); return;
        }
        if (full.Contains("::"))
        {
            W($"ldnull // unresolved path: {full}");
            return;
        }
        W($"ldloc {SanitizeName(full)}");
    }

    private void EmitBinary(BinaryExpr bin)
    {
        EmitExpr(bin.Left);
        EmitExpr(bin.Right);
        W(bin.Op switch
        {
            "+" => "add",
            "-" => "sub",
            "*" => "mul",
            "/" => "div",
            "%" => "rem",
            "==" => "ceq",
            "!=" => "cne",
            "<" => "clt",
            ">" => "cgt",
            "<=" => "cle",
            ">=" => "cge",
            "&&" => "and",
            "||" => "or",
            _ => $"add // unsupported op: {bin.Op}",
        });
    }

    private void EmitUnary(UnaryExpr un)
    {
        EmitExpr(un.Operand);
        switch (un.Op)
        {
            case "!": W("not"); break;
            case "-": W("neg"); break;
            // & / * → already stripped by parser
        }
    }

    private void EmitAssign(AssignExpr asgn)
    {
        if (asgn.Op == "=")
        {
            EmitExpr(asgn.Value);
        }
        else
        {
            EmitExpr(asgn.Target);
            EmitExpr(asgn.Value);
            W(asgn.Op switch
            {
                "+=" => "add", "-=" => "sub",
                "*=" => "mul", "/=" => "div",
                "%=" => "rem",
                _ => "add",
            });
        }
        StoreTarget(asgn.Target);
    }

    private void StoreTarget(Expr target)
    {
        if (target is PathExpr p && p.Segments.Count == 1)
            W($"stloc {SanitizeName(p.Segments[0].Name)}");
        else
            W("pop // unsupported assignment target");
    }

    // ── Function/method calls ──────────────────────────────────────────────────

    private void EmitCallExpr(CallExpr call)
    {
        if (call.Callee is not PathExpr path) { W("ldnull // call on non-path"); return; }

        var full = path.FullPath;

        // Constructors / wrapper types
        switch (full)
        {
            case "Ok": case "Some":
                if (call.Args.Count > 0) EmitExpr(call.Args[0]); else W("ldnull");
                return;
            case "Err":
                if (call.Args.Count > 0) EmitExpr(call.Args[0]); else W("ldstr \"error\"");
                return;
            case "String::new": W("ldstr \"\""); return;
        }
        if (full.EndsWith("::new")) { W($"ldnull // {full}()"); return; }
        if (full.EndsWith("::stdin") || full.EndsWith("::stdout") || full.EndsWith("::stderr"))
        {
            W("ldnull // io handle"); return;
        }

        // Same-module function call
        foreach (var arg in call.Args) EmitExpr(arg);
        var irFn = ToPascalCase(full);
        var paramSig = string.Join(", ", call.Args.Select(a => InferExprType(a)));
        W($"call {_moduleName}.{irFn}({paramSig}) -> object");
    }

    private void EmitMethodCall(MethodCallExpr mc)
    {
        var m = mc.MethodName;

        // ─── No-op / pass-through methods ─────────────────────────────────
        if (m is "unwrap" or "expect" or "ok" or "into" or "to_owned" or "to_string"
            or "as_str" or "as_ref" or "clone" or "borrow")
        {
            EmitExpr(mc.Receiver); return;
        }

        // ─── IO/flush ──────────────────────────────────────────────────────
        if (m == "flush")
        {
            EmitExpr(mc.Receiver); W("pop // flush"); W("ldnull"); return;
        }

        // ─── String::clear → reassign to "" ───────────────────────────────
        if (m == "clear")
        {
            if (mc.Receiver is PathExpr rp && rp.Segments.Count == 1)
            {
                W($"ldstr \"\"");
                W($"stloc {SanitizeName(rp.Segments[0].Name)}");
                W("ldnull // clear");
            }
            else { EmitExpr(mc.Receiver); W("pop"); W("ldnull"); }
            return;
        }

        // ─── read_line(&mut buf) ───────────────────────────────────────────
        if (m == "read_line")
        {
            W("call System.Console.ReadLine() -> string");
            // Store directly into the mut-ref argument (parser already stripped &/&mut)
            if (mc.Args.Count > 0 && mc.Args[0] is PathExpr ap && ap.Segments.Count == 1)
                W($"stloc {SanitizeName(ap.Segments[0].Name)}");
            else
                W("pop");
            // Push 1 as "bytes read" — non-zero means success.
            // The caller does  .unwrap() == 0  to detect EOF; 1 == 0 → false → continue.
            W("ldc.i4 1 // read_line: push non-zero (success)");
            return;
        }

        // ─── String methods ────────────────────────────────────────────────
        if (m == "trim")      { EmitExpr(mc.Receiver); W("callvirt System.String.Trim() -> string"); return; }
        if (m == "trim_end")  { EmitExpr(mc.Receiver); W("callvirt System.String.TrimEnd() -> string"); return; }
        if (m == "trim_start"){ EmitExpr(mc.Receiver); W("callvirt System.String.TrimStart() -> string"); return; }
        if (m == "is_empty")  { EmitExpr(mc.Receiver); W("call System.String.IsNullOrEmpty(string) -> bool"); return; }
        if (m == "len")       { EmitExpr(mc.Receiver); W("callvirt System.String.get_Length() -> int32"); return; }
        if (m == "to_uppercase") { EmitExpr(mc.Receiver); W("callvirt System.String.ToUpper() -> string"); return; }
        if (m == "to_lowercase") { EmitExpr(mc.Receiver); W("callvirt System.String.ToLower() -> string"); return; }
        if (m == "contains") { EmitExpr(mc.Receiver); if (mc.Args.Count > 0) EmitExpr(mc.Args[0]); W("callvirt System.String.Contains(string) -> bool"); return; }
        if (m == "starts_with") { EmitExpr(mc.Receiver); if (mc.Args.Count > 0) EmitExpr(mc.Args[0]); W("callvirt System.String.StartsWith(string) -> bool"); return; }
        if (m == "ends_with")   { EmitExpr(mc.Receiver); if (mc.Args.Count > 0) EmitExpr(mc.Args[0]); W("callvirt System.String.EndsWith(string) -> bool"); return; }
        if (m == "replace")     { EmitExpr(mc.Receiver); if (mc.Args.Count > 0) EmitExpr(mc.Args[0]); if (mc.Args.Count > 1) EmitExpr(mc.Args[1]); W("callvirt System.String.Replace(string, string) -> string"); return; }
        if (m == "split_whitespace") { EmitExpr(mc.Receiver); W("callvirt System.String.Split(char[]) -> object"); return; }
        if (m == "split") { EmitExpr(mc.Receiver); if (mc.Args.Count > 0) EmitExpr(mc.Args[0]); else W("ldstr \" \""); W("callvirt System.String.Split(string) -> object"); return; }
        if (m == "collect" || m == "iter" || m == "into_iter" || m == "rev" || m == "peekable")
        { EmitExpr(mc.Receiver); return; }

        // ─── parse::<T>() ───────────────────────────────────────────────
        if (m == "parse")
        {
            EmitExpr(mc.Receiver);
            var target = mc.TurboArgs.Count > 0 ? mc.TurboArgs[0] : (RustType)RustType.F64;
            var typeName = (target as SimpleType)?.Name ?? "f64";
            W(typeName switch
            {
                "f64" => "call System.Double.Parse(string) -> float64",
                "f32" => "call System.Single.Parse(string) -> float32",
                "i32" => "call System.Int32.Parse(string) -> int32",
                "i64" => "call System.Int64.Parse(string) -> int64",
                "u32" or "usize" => "call System.UInt32.Parse(string) -> uint32",
                _ => "call System.Double.Parse(string) -> float64",
            });
            return;
        }

        // ─── map_err: keep the value ────────────────────────────────────
        if (m == "map_err") { EmitExpr(mc.Receiver); return; }

        // ─── Math ────────────────────────────────────────────────────────
        if (m is "powf" or "pow" or "powi")
        {
            EmitExpr(mc.Receiver);
            if (mc.Args.Count > 0) EmitExpr(mc.Args[0]);
            W("call System.Math.Pow(float64, float64) -> float64"); return;
        }
        if (m == "abs")  { EmitExpr(mc.Receiver); W("call System.Math.Abs(float64) -> float64"); return; }
        if (m == "sqrt") { EmitExpr(mc.Receiver); W("call System.Math.Sqrt(float64) -> float64"); return; }
        if (m == "floor"){ EmitExpr(mc.Receiver); W("call System.Math.Floor(float64) -> float64"); return; }
        if (m == "ceil") { EmitExpr(mc.Receiver); W("call System.Math.Ceiling(float64) -> float64"); return; }

        // ─── Vec/array operations ────────────────────────────────────────
        if (m == "push")     { EmitExpr(mc.Receiver); if (mc.Args.Count > 0) EmitExpr(mc.Args[0]); W("callvirt System.Collections.Generic.List.Add(object) -> void"); W("ldnull // push"); return; }
        if (m == "pop")      { EmitExpr(mc.Receiver); W("callvirt System.Collections.Generic.List.RemoveLast() -> object"); return; }
        if (m == "is_empty") { EmitExpr(mc.Receiver); W("callvirt System.Collections.Generic.List.get_Count() -> int32"); W("ldc.i4 0"); W("ceq"); return; }

        // ─── push_str → concat ───────────────────────────────────────────
        if (m is "push_str" or "push" && mc.Receiver is PathExpr rvar && rvar.Segments.Count == 1)
        {
            var vname = SanitizeName(rvar.Segments[0].Name);
            W($"ldloc {vname}");
            if (mc.Args.Count > 0) EmitExpr(mc.Args[0]);
            W("call System.String.Concat(string, string) -> string");
            W($"stloc {vname}");
            W("ldnull // push_str"); return;
        }

        // ─── Default: callvirt via reflection ────────────────────────────
        EmitExpr(mc.Receiver);
        foreach (var a in mc.Args) EmitExpr(a);
        var paramStr = string.Join(", ", mc.Args.Select(a => InferExprType(a)));
        var irMethod = ToPascalCase(m);
        W($"callvirt System.Object.{irMethod}({paramStr}) -> object");
    }

    // ── Macros ─────────────────────────────────────────────────────────────────

    private void EmitMacro(MacroCallExpr macro)
    {
        switch (macro.MacroName)
        {
            case "println": EmitPrintMacro(macro, newline: true); break;
            case "print":   EmitPrintMacro(macro, newline: false); break;
            case "eprint":  EmitPrintMacro(macro, newline: false); break;
            case "eprintln":EmitPrintMacro(macro, newline: true);  break;
            case "format":  EmitFormatMacro(macro); break;
            case "vec":     W("newarr object"); break;
            case "panic":
                if (macro.FormatString != null)
                    W($"ldstr \"{Esc(macro.FormatString)}\"");
                else W("ldstr \"panic\"");
                W("throw"); break;
            case "dbg":
                if (macro.Args.Count > 0) EmitExpr(macro.Args[0]);
                else W("ldnull");
                break;
            default:
                W($"ldnull // macro {macro.MacroName}!"); break;
        }
    }

    private void EmitPrintMacro(MacroCallExpr macro, bool newline)
    {
        var fn = newline ? "System.Console.WriteLine" : "System.Console.Write";

        if (macro.FormatString == null && macro.Args.Count == 0)
        {
            W($"ldstr \"\"");
            W($"call {fn}(string) -> void");
            return;
        }

        if (macro.FormatString != null && macro.Args.Count == 0)
        {
            W($"ldstr \"{Esc(macro.FormatString)}\"");
            W($"call {fn}(string) -> void");
            return;
        }

        // Format + args
        if (macro.FormatString != null)
        {
            BuildFormatString(macro.FormatString, macro.Args);
        }
        else
        {
            EmitExpr(macro.Args[0]);
            W("callvirt System.Object.ToString() -> string");
        }
        W($"call {fn}(string) -> void");
    }

    private void EmitFormatMacro(MacroCallExpr macro)
    {
        if (macro.FormatString != null && macro.Args.Count > 0)
        {
            BuildFormatString(macro.FormatString, macro.Args);
        }
        else if (macro.FormatString != null)
        {
            W($"ldstr \"{Esc(macro.FormatString)}\"");
        }
        else if (macro.Args.Count > 0)
        {
            EmitExpr(macro.Args[0]);
            W("callvirt System.Object.ToString() -> string");
        }
        else W("ldstr \"\"");
    }

    /// <summary>
    /// Emit code that leaves a formatted string on the stack.
    /// Splits the format string by {} placeholders and builds via String.Concat.
    /// </summary>
    private void BuildFormatString(string fmt, List<Expr> args)
    {
        var parts = SplitFmt(fmt);
        int argIdx = 0;

        // Build a list of "pieces" to concatenate
        var pieces = new List<Action>();
        foreach (var p in parts)
        {
            if (p == "{}")
            {
                if (argIdx < args.Count)
                {
                    var capturedArg = args[argIdx++];
                    pieces.Add(() =>
                    {
                        EmitExpr(capturedArg);
                        W("callvirt System.Object.ToString() -> string");
                    });
                }
            }
            else if (p.Length > 0)
            {
                var capturedText = p;
                pieces.Add(() => W($"ldstr \"{Esc(capturedText)}\""));
            }
        }

        if (pieces.Count == 0) { W("ldstr \"\""); return; }
        pieces[0]();
        for (int i = 1; i < pieces.Count; i++)
        {
            pieces[i]();
            W("call System.String.Concat(string, string) -> string");
        }
    }

    // ── Control flow ────────────────────────────────────────────────────────────

    private void EmitIf(IfExpr iff)
    {
        // Always push condition to stack, use if (stack)
        EmitExpr(iff.Condition);
        WL("if (stack) {");
        _indent++;
        EmitBlock(iff.Then);
        _indent--;

        if (iff.Else != null)
        {
            WL("} else {");
            _indent++;
            if (iff.Else is BlockExpr blk) EmitBlock(blk);
            else if (iff.Else is IfExpr nested) EmitIf(nested);
            else EmitExpr(iff.Else);
            _indent--;
        }
        WL("}");
    }

    private void EmitWhile(WhileExpr wh)
    {
        if (IsSimpleBinaryCondition(wh.Condition) && wh.Condition is BinaryExpr simpleBin)
        {
            // Use inline binary condition: while (a op b)
            var lhs = GetInlineOperand(simpleBin.Left);
            var rhs = GetInlineOperand(simpleBin.Right);
            WL($"while ({lhs} {simpleBin.Op} {rhs}) {{");
            _indent++;
            EmitBlock(wh.Body);
            _indent--;
            WL("}");
        }
        else
        {
            // General case: push condition on stack, use while (stack).
            // Condition must be re-pushed at end of every iteration body.
            EmitExpr(wh.Condition);
            WL("while (stack) {");
            _indent++;
            EmitBlock(wh.Body);
            // Re-compute condition for next iteration check
            EmitExpr(wh.Condition);
            _indent--;
            WL("}");
        }
    }

    private void EmitLoop(LoopExpr lp)
    {
        // Infinite loop: push true before + at end of body so while(stack) always
        // re-evaluates to true; break exits early.
        W("ldc.i4 1");
        WL("while (stack) {");
        _indent++;
        EmitBlock(lp.Body);
        W("ldc.i4 1"); // keep the loop going
        _indent--;
        WL("}");
    }

    private void EmitFor(ForExpr fe)
    {
        // Use TextIR foreach: foreach (item) { ... }
        // But first we need the collection on the stack
        EmitExpr(fe.Iterable);
        // Store in a temp collection local
        var collLocal = FindTempLocal("__foreach_");
        W($"stloc {collLocal}");
        WL($"foreach ({SanitizeName(fe.VarName)} in {collLocal}) {{");
        _indent++;
        EmitBlock(fe.Body);
        _indent--;
        WL("}");
    }

    // ── Match ─────────────────────────────────────────────────────────────────

    private void EmitMatch(MatchExpr me)
    {
        // Special case: scrutinee is a tuple → evaluate each element into separate temps
        if (me.Scrutinee is TupleExpr tupleScrutinee)
        {
            EmitTupleMatch(tupleScrutinee, me.Arms);
            return;
        }

        var matchTemp = FindTempLocal("__match_");
        EmitExpr(me.Scrutinee);
        W($"stloc {matchTemp}");

        foreach (var arm in me.Arms)
            EmitMatchArm(arm, matchTemp);
    }

    private void EmitTupleMatch(TupleExpr scrutinee, List<MatchArm> arms)
    {
        // Evaluate each tuple element into a temp
        var elemTemps = new List<string>();
        for (int i = 0; i < scrutinee.Elements.Count; i++)
        {
            var tmp = EnsureTempLocal($"__telem_{i}_", "object");
            EmitExpr(scrutinee.Elements[i]);
            W($"stloc {tmp}");
            elemTemps.Add(tmp);
        }

        foreach (var arm in arms)
            EmitTupleMatchArm(arm, elemTemps);
    }

    private string EnsureTempLocal(string prefix, string type)
    {
        // find or declare a new temp with this prefix
        int idx = _methodLocals.Count(l => l.name.StartsWith(prefix.TrimStart('_')));
        var name = $"{prefix}{idx}";
        DeclareLocal(name, type);
        return SanitizeName(name);
    }

    private void EmitTupleMatchArm(MatchArm arm, List<string> elemTemps)
    {
        bool isWildcard = arm.Patterns.All(p =>
            p is WildcardPattern ||
            (p is TuplePattern { } tp && tp.Elements.All(e => e is WildcardPattern)) ||
            (p is BindingPattern { Name: "_" }));

        if (isWildcard)
        {
            foreach (var pat in arm.Patterns)
                BindTuplePatternVars(pat, elemTemps);
            EmitExpr(arm.Body);
            return;
        }

        // Build AND condition across all OR patterns
        // OR: emit cond1 OR cond2 OR ...
        EmitTuplePatternCond(arm.Patterns[0], elemTemps);
        for (int i = 1; i < arm.Patterns.Count; i++)
        {
            EmitTuplePatternCond(arm.Patterns[i], elemTemps);
            W("or");
        }
        WL("if (stack) {");
        _indent++;
        // Bind variables
        foreach (var pat in arm.Patterns)
            BindTuplePatternVars(pat, elemTemps);
        EmitExpr(arm.Body);
        _indent--;
        WL("}");
        W("");
    }

    private void EmitTuplePatternCond(MatchPattern pat, List<string> elemTemps)
    {
        if (pat is TuplePattern tp)
        {
            // Build AND chain for each element
            var checks = new List<Action>();
            for (int i = 0; i < tp.Elements.Count && i < elemTemps.Count; i++)
            {
                var cap_i = i;
                var cap_elem = elemTemps[i];
                var cap_sub = tp.Elements[i];
                if (cap_sub is not WildcardPattern)
                    checks.Add(() => EmitSinglePatternCond(cap_sub, cap_elem));
            }
            if (checks.Count == 0) { W("ldc.i4 1 // empty tuple pattern"); return; }
            checks[0]();
            for (int i = 1; i < checks.Count; i++) { checks[i](); W("and"); }
            return;
        }
        // Non-tuple: use first elemTemp
        EmitSinglePatternCond(pat, elemTemps.Count > 0 ? elemTemps[0] : "__match_0");
    }

    private void BindTuplePatternVars(MatchPattern pat, List<string> elemTemps)
    {
        if (pat is TuplePattern tp)
        {
            for (int i = 0; i < tp.Elements.Count && i < elemTemps.Count; i++)
                EmitPatternBindings(tp.Elements[i], elemTemps[i]);
        }
        else EmitPatternBindings(pat, elemTemps.Count > 0 ? elemTemps[0] : "__match_0");
    }

    private void EmitMatchArm(MatchArm arm, string scrutObj)
    {
        bool isWildcard = arm.Patterns.All(p => p is WildcardPattern || (p is BindingPattern bp && bp.Name == "_"));

        if (isWildcard)
        {
            // Wildcard pattern: bind matching variable if any
            foreach (var pat in arm.Patterns)
            {
                if (pat is BindingPattern b && b.Name != "_")
                {
                    W($"ldloc {scrutObj}");
                    W($"stloc {SanitizeName(b.Name)}");
                }
            }
            EmitExpr(arm.Body);
            return;
        }

        // Emit OR condition across all patterns
        EmitPatternCond(arm.Patterns, scrutObj);
        WL("if (stack) {");
        _indent++;
        // Bind inner variables for TupleStruct patterns
        foreach (var pat in arm.Patterns)
            EmitPatternBindings(pat, scrutObj);
        EmitExpr(arm.Body);
        _indent--;
        WL("}");
        W("");
    }

    private void EmitPatternCond(List<MatchPattern> patterns, string scrutObj)
    {
        EmitSinglePatternCond(patterns[0], scrutObj);
        for (int i = 1; i < patterns.Count; i++)
        {
            EmitSinglePatternCond(patterns[i], scrutObj);
            W("or");
        }
    }

    private void EmitSinglePatternCond(MatchPattern pat, string scrutObj)
    {
        switch (pat)
        {
            case LiteralPattern lp:
                W($"ldloc {scrutObj}");
                EmitExpr(lp.Value);
                W("ceq");
                break;
            case TupleStructPattern { Name: "Ok" or "Some" }:
                W($"ldloc {scrutObj}"); W("ldnull"); W("cne");
                break;
            case TupleStructPattern { Name: "Err" or "None" }:
                W($"ldloc {scrutObj}"); W("ldnull"); W("ceq");
                break;
            case TupleStructPattern tsp:
                W($"ldloc {scrutObj}"); W($"isinst {tsp.Name}");
                break;
            case BindingPattern b:
                W("ldc.i4 1 // binding always matches");
                break;
            default:
                W("ldc.i4 1 // wildcard pattern");
                break;
        }
    }

    private void EmitPatternBindings(MatchPattern pat, string scrutObj)
    {
        if (pat is TupleStructPattern tsp)
        {
            foreach (var f in tsp.Fields)
            {
                if (f is BindingPattern { Name: not "_" } bp)
                {
                    W($"ldloc {scrutObj}");
                    W($"stloc {SanitizeName(bp.Name)}");
                }
            }
        }
        else if (pat is BindingPattern b2 && b2.Name != "_")
        {
            W($"ldloc {scrutObj}");
            W($"stloc {SanitizeName(b2.Name)}");
        }
    }

    // ── Helpers: condition checks ─────────────────────────────────────────────

    private static bool IsSimpleBinaryCondition(Expr cond) =>
        cond is BinaryExpr bin
        && bin.Op is "==" or "!=" or "<" or ">" or "<=" or ">="
        && IsSimpleOperand(bin.Left)
        && IsSimpleOperand(bin.Right);

    private static bool IsSimpleOperand(Expr e) =>
        e is PathExpr { Segments.Count: 1 } or LiteralExpr { Kind: LiteralExpr.LitKind.Int or LiteralExpr.LitKind.Float };

    private static string GetInlineOperand(Expr e) => e switch
    {
        PathExpr p => SanitizeName(p.Segments[0].Name),
        LiteralExpr { Kind: LiteralExpr.LitKind.Int, Value: var v } => v!.ToString()!,
        LiteralExpr { Kind: LiteralExpr.LitKind.Float, Value: var v } =>
            Convert.ToString(v!, System.Globalization.CultureInfo.InvariantCulture)!,
        _ => "0",
    };

    private string FindTempLocal(string prefix)
    {
        // Find the most-recently declared local with that prefix
        for (int i = 0; i < _methodLocals.Count; i++)
        {
            if (_methodLocals[i].name.StartsWith(prefix.TrimStart('_')))
                return _methodLocals[i].name;
        }
        // Declare a new one
        var name = $"{prefix}0";
        DeclareLocal(name, prefix.Contains("match") ? "object" : "bool");
        return SanitizeName(name);
    }

    // ── Type mapping ─────────────────────────────────────────────────────────

    private static string MapType(RustType? t) => t switch
    {
        null => "object",
        SimpleType st => st.Name switch
        {
            "i8" or "i16" or "i32" => "int32",
            "i64" => "int64",
            "u8" or "u16" or "u32" => "uint32",
            "u64" => "uint64",
            "usize" => "int64",
            "f32" or "single" => "float32",
            "f64" or "double" => "float64",
            "bool" => "bool",
            "str" or "&str" or "String" => "string",
            "()" => "void",
            _ => "object",
        },
        RefType rf => MapType(rf.Inner),
        GenericType { Name: "Result" or "Option" or "Vec" or "Box" } => "object",
        _ => "object",
    };

    private static string InferType(Expr? expr) => expr switch
    {
        LiteralExpr { Kind: LiteralExpr.LitKind.Int } => "int32",
        LiteralExpr { Kind: LiteralExpr.LitKind.Float } => "float64",
        LiteralExpr { Kind: LiteralExpr.LitKind.Str } => "string",
        LiteralExpr { Kind: LiteralExpr.LitKind.Bool } => "bool",
        _ => "object",
    };

    private static string InferExprType(Expr expr) => expr switch
    {
        LiteralExpr { Kind: LiteralExpr.LitKind.Int } => "int32",
        LiteralExpr { Kind: LiteralExpr.LitKind.Float } => "float64",
        LiteralExpr { Kind: LiteralExpr.LitKind.Str } => "string",
        LiteralExpr { Kind: LiteralExpr.LitKind.Bool } => "bool",
        _ => "object",
    };

    private static bool ProducesValue(Expr expr) => expr switch
    {
        MacroCallExpr mc when mc.MacroName is "println" or "print" or "eprint" or "eprintln" or "panic" => false,
        AssignExpr or ReturnExpr or BreakExpr or ContinueExpr => false,
        _ => true,
    };

    // ── String helpers ────────────────────────────────────────────────────────

    private static string ToPascalCase(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var parts = name.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(parts.Select(p => p.Length == 0 ? p : char.ToUpper(p[0]) + p[1..]));
    }

    private static string SanitizeName(string name) =>
        name.Replace('-', '_').Replace('\'', '_').Replace(':', '_');

    private static string Esc(string s) =>
        s.Replace("\\", "\\\\").Replace("\"", "\\\"")
         .Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");

    private static List<string> SplitFmt(string fmt)
    {
        var result = new List<string>();
        int i = 0;
        var cur = new StringBuilder();
        while (i < fmt.Length)
        {
            if (fmt[i] == '{' && i + 1 < fmt.Length && fmt[i + 1] == '{') { cur.Append('{'); i += 2; }
            else if (fmt[i] == '}' && i + 1 < fmt.Length && fmt[i + 1] == '}') { cur.Append('}'); i += 2; }
            else if (fmt[i] == '{' && i + 1 < fmt.Length && fmt[i + 1] == '}')
            {
                if (cur.Length > 0) { result.Add(cur.ToString()); cur.Clear(); }
                result.Add("{}"); i += 2;
            }
            else { cur.Append(fmt[i]); i++; }
        }
        if (cur.Length > 0) result.Add(cur.ToString());
        return result;
    }

    // ── Emit helpers ──────────────────────────────────────────────────────────

    private void W(string line)
    {
        if (string.IsNullOrEmpty(line.Trim())) _buf.AppendLine();
        else _buf.AppendLine($"{Ind}{line}");
    }

    private void WL(string line) => W(line);
}
