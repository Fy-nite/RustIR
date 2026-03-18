using RustCompiler.Lexer;
using RustCompiler.Ast;

namespace RustCompiler.Parser;

/// <summary>
/// Recursive-descent parser for the Rust subset used by the compiler.
/// </summary>
public sealed class RustParser
{
    private readonly List<Token> _tokens;
    private int _pos;

    public RustParser(List<Token> tokens)
    {
        _tokens = tokens;
        _pos = 0;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private Token Current => _pos < _tokens.Count ? _tokens[_pos] : new Token(TokenKind.Eof, "", 0, 0);
    private Token Peek(int offset = 1) => (_pos + offset) < _tokens.Count ? _tokens[_pos + offset] : new Token(TokenKind.Eof, "", 0, 0);

    private Token Advance() { var t = Current; _pos++; return t; }

    private bool Check(TokenKind k) => Current.Kind == k;

    private bool Match(TokenKind k) { if (Check(k)) { Advance(); return true; } return false; }

    private Token Expect(TokenKind k)
    {
        if (!Check(k))
            throw new ParseException($"Expected {k} but got {Current.Kind}('{Current.Text}') at {Current.Line}:{Current.Column}");
        return Advance();
    }

    // ── Public entry ──────────────────────────────────────────────────────────

    public RustModule ParseModule(string moduleName = "Main")
    {
        var module = new RustModule { Name = moduleName };
        // Skip shebang, inner attributes, use declarations
        while (!Check(TokenKind.Eof))
        {
            // outer attributes (#[...]) — skip
            if (Check(TokenKind.Hash) && Peek().Kind == TokenKind.LBracket)
            {
                SkipAttribute();
                continue;
            }

            var item = TryParseItem();
            if (item != null)
                module.Items.Add(item);
            else
            {
                Advance(); // error recovery
            }
        }
        return module;
    }

    private void SkipAttribute()
    {
        Expect(TokenKind.Hash);
        Expect(TokenKind.LBracket);
        int depth = 1;
        while (!Check(TokenKind.Eof) && depth > 0)
        {
            if (Check(TokenKind.LBracket)) depth++;
            else if (Check(TokenKind.RBracket)) depth--;
            Advance();
        }
    }

    private RustItem? TryParseItem()
    {
        bool isPublic = Match(TokenKind.Pub);

        if (Check(TokenKind.Fn))
            return ParseFnItem(isPublic);

        if (Check(TokenKind.Use))
        {
            Advance(); // use
            SkipToSemi();
            return new UseItem { Path = "" };
        }

        if (Check(TokenKind.Mod) || Check(TokenKind.Struct) || Check(TokenKind.Enum) ||
            Check(TokenKind.Impl) || Check(TokenKind.Trait) || Check(TokenKind.Type) ||
            Check(TokenKind.Const) || Check(TokenKind.Static) || Check(TokenKind.Extern))
        {
            // Skip unsupported top-level items
            if (Check(TokenKind.Mod) || Check(TokenKind.Impl) || Check(TokenKind.Trait))
            {
                Advance(); // keyword
                // skip ident
                if (Check(TokenKind.Identifier)) Advance();
                // skip generics
                if (Check(TokenKind.LAngle)) SkipAngleBrackets();
                if (Check(TokenKind.LBrace)) SkipBlock();
                else SkipToSemi();
            }
            else
            {
                SkipToSemi();
            }
            return null;
        }

        return null;
    }

    private FnItem ParseFnItem(bool isPublic)
    {
        Expect(TokenKind.Fn);
        var name = Expect(TokenKind.Identifier).Text;

        var fn = new FnItem { Name = name, IsPublic = isPublic };

        // Generic params: skip
        if (Check(TokenKind.LAngle))
            SkipAngleBrackets();

        Expect(TokenKind.LParen);
        while (!Check(TokenKind.RParen) && !Check(TokenKind.Eof))
        {
            if (Check(TokenKind.Comma)) { Advance(); continue; }

            // self / &self / &mut self
            if (Check(TokenKind.SelfKw) || (Check(TokenKind.Amp) &&
                (Peek().Kind == TokenKind.SelfKw || (Peek().Kind == TokenKind.Mut && Peek(2).Kind == TokenKind.SelfKw))))
            {
                var p = new FnParam { IsSelf = true, Name = "self" };
                while (!Check(TokenKind.Comma) && !Check(TokenKind.RParen) && !Check(TokenKind.Eof))
                    Advance();
                fn.Params.Add(p);
                continue;
            }

            fn.Params.Add(ParseFnParam());
        }
        Expect(TokenKind.RParen);

        if (Match(TokenKind.Arrow))
            fn.ReturnType = ParseType();
        else
            fn.ReturnType = RustType.Unit;

        fn.Body = ParseBlock();
        return fn;
    }

    private FnParam ParseFnParam()
    {
        var p = new FnParam();
        // & and &mut qualifiers
        if (Match(TokenKind.Amp))
        {
            p.IsRef = true;
            if (Match(TokenKind.Mut)) p.IsMut = true;
        }
        if (Match(TokenKind.Mut)) p.IsMut = true;

        // Pattern binding: could be `name: type` or `_: type`
        if (Check(TokenKind.Identifier) || Check(TokenKind.Underscore))
        {
            p.Name = Advance().Text;
            Expect(TokenKind.Colon);
            p.Type = ParseType();
        }
        else
        {
            // Skip unexpected tokens
            while (!Check(TokenKind.Comma) && !Check(TokenKind.RParen) && !Check(TokenKind.Eof))
                Advance();
        }
        return p;
    }

    // ── Types ─────────────────────────────────────────────────────────────────

    private RustType ParseType()
    {
        // &, &mut
        if (Check(TokenKind.Amp))
        {
            Advance();
            bool isMut = Match(TokenKind.Mut);
            // lifetime: 'a
            if (Check(TokenKind.Identifier) && _tokens[_pos - 1].Text.StartsWith("'"))
            {
                Advance(); // eat lifetime
            }
            // Check for lifetime: if next is identifier that looks like lifetime, skip
            // Actually lifetimes were absorbed in the lexer as 'a identifiers; handle here:
            var inner = ParseType();
            return new RefType(isMut, inner);
        }

        // (  ) or tuple
        if (Check(TokenKind.LParen))
        {
            Advance();
            if (Check(TokenKind.RParen)) { Advance(); return RustType.Unit; }
            var t = ParseType();
            while (Match(TokenKind.Comma)) { ParseType(); }
            Expect(TokenKind.RParen);
            return t; // simplified: just return first type of tuple
        }

        // Path type
        var name = ParseTypePath();
        return name;
    }

    private RustType ParseTypePath()
    {
        var parts = new List<string>();
        // eat leading & qualifier if present (already handled above, but double-check)
        do
        {
            if (Check(TokenKind.Identifier) || Check(TokenKind.SelfType) ||
                IsKeywordAsType())
            {
                parts.Add(Advance().Text);
            }
            else break;
        } while (Match(TokenKind.ColonColon));

        var typeName = string.Join("::", parts);
        if (string.IsNullOrEmpty(typeName)) typeName = "object";

        // Generic args
        if (Check(TokenKind.LAngle))
        {
            var gt = new GenericType(typeName);
            Advance(); // <
            int depth = 1;
            while (!Check(TokenKind.Eof) && depth > 0)
            {
                if (Check(TokenKind.LAngle)) { depth++; Advance(); }
                else if (Check(TokenKind.RAngle) || Check(TokenKind.Shr)) 
                {
                    depth--;
                    if (depth == 0) { Advance(); break; }
                    Advance();
                }
                else
                {
                    // Try to parse type arg
                    if (depth == 1)
                    {
                        var argType = ParseType();
                        gt.TypeArgs.Add(argType);
                        Match(TokenKind.Comma);
                    }
                    else Advance();
                }
            }
            return gt;
        }

        return MapBuiltinType(typeName);
    }

    private bool IsKeywordAsType() =>
        Current.Kind is TokenKind.Mut; // keywords that can appear as type tokens

    private RustType MapBuiltinType(string name) => name switch
    {
        "i8" or "i16" or "i32" => RustType.I32,
        "i64" => RustType.I64,
        "u8" or "u16" or "u32" or "usize" => RustType.U32,
        "u64" => RustType.U64,
        "f32" => RustType.F32,
        "f64" => RustType.F64,
        "bool" => RustType.Bool,
        "str" or "&str" => RustType.Str,
        "String" => RustType.String,
        "()" => RustType.Unit,
        _ => new SimpleType(name),
    };

    // ── Blocks and Statements ─────────────────────────────────────────────────

    private BlockExpr ParseBlock()
    {
        Expect(TokenKind.LBrace);
        var block = new BlockExpr();
        while (!Check(TokenKind.RBrace) && !Check(TokenKind.Eof))
        {
            var stmt = ParseStmt();
            if (stmt != null) block.Stmts.Add(stmt);
        }
        Expect(TokenKind.RBrace);
        return block;
    }

    private Stmt? ParseStmt()
    {
        // Attributes: skip
        if (Check(TokenKind.Hash) && Peek().Kind == TokenKind.LBracket)
        {
            SkipAttribute();
            return null;
        }

        // let
        if (Check(TokenKind.Let))
        {
            Advance();
            bool isMut = Match(TokenKind.Mut);
            string name = "_";
            if (Check(TokenKind.Identifier) || Check(TokenKind.Underscore))
                name = Advance().Text;

            RustType? typeAnn = null;
            if (Match(TokenKind.Colon))
                typeAnn = ParseType();

            Expr? init = null;
            if (Match(TokenKind.Eq))
                init = ParseExpr();

            Match(TokenKind.Semi);
            return new LetStmt { Name = name, IsMut = isMut, TypeAnnotation = typeAnn, Init = init };
        }

        // return
        if (Check(TokenKind.Return))
        {
            Advance();
            Expr? val = null;
            if (!Check(TokenKind.Semi) && !Check(TokenKind.RBrace))
                val = ParseExpr();
            Match(TokenKind.Semi);
            return new ReturnStmt { Value = val };
        }

        // Expression statement
        var expr = ParseExpr();
        bool hasSemi = Match(TokenKind.Semi);
        return new ExprStmt { Expr = expr, HasSemi = hasSemi };
    }

    // ── Expressions (Pratt parser) ────────────────────────────────────────────

    private Expr ParseExpr(int minPrec = 0) => ParseAssign();

    private Expr ParseAssign()
    {
        var left = ParseOrExpr();
        if (Current.Kind is TokenKind.Eq or TokenKind.PlusEq or TokenKind.MinusEq
            or TokenKind.StarEq or TokenKind.SlashEq or TokenKind.PercentEq)
        {
            var op = Advance().Text;
            var right = ParseAssign();
            return new AssignExpr { Target = left, Op = op, Value = right };
        }
        return left;
    }

    private Expr ParseOrExpr()
    {
        var left = ParseAndExpr();
        while (Check(TokenKind.PipePipe))
        {
            Advance();
            var right = ParseAndExpr();
            left = new BinaryExpr { Op = "||", Left = left, Right = right };
        }
        return left;
    }

    private Expr ParseAndExpr()
    {
        var left = ParseCmpExpr();
        while (Check(TokenKind.AmpAmp))
        {
            Advance();
            var right = ParseCmpExpr();
            left = new BinaryExpr { Op = "&&", Left = left, Right = right };
        }
        return left;
    }

    private Expr ParseCmpExpr()
    {
        var left = ParseRangeExpr();
        if (Current.Kind is TokenKind.EqEq or TokenKind.BangEq or TokenKind.LAngle
            or TokenKind.RAngle or TokenKind.LtEq or TokenKind.GtEq)
        {
            var op = Advance().Text;
            var right = ParseRangeExpr();
            return new BinaryExpr { Op = op, Left = left, Right = right };
        }
        return left;
    }

    private Expr ParseRangeExpr()
    {
        var start = ParseAddExpr();
        if (Check(TokenKind.DotDot) || Check(TokenKind.DotDotEq))
        {
            bool inclusive = Current.Kind == TokenKind.DotDotEq;
            Advance();
            Expr? end = null;
            if (!Check(TokenKind.RBracket) && !Check(TokenKind.RBrace) && !Check(TokenKind.RParen))
                end = ParseAddExpr();
            return new RangeExpr { Start = start, End = end, Inclusive = inclusive };
        }
        return start;
    }

    private Expr ParseAddExpr()
    {
        var left = ParseMulExpr();
        while (Check(TokenKind.Plus) || Check(TokenKind.Minus))
        {
            var op = Advance().Text;
            var right = ParseMulExpr();
            left = new BinaryExpr { Op = op, Left = left, Right = right };
        }
        return left;
    }

    private Expr ParseMulExpr()
    {
        var left = ParseUnary();
        while (Check(TokenKind.Star) || Check(TokenKind.Slash) || Check(TokenKind.Percent))
        {
            var op = Advance().Text;
            var right = ParseUnary();
            left = new BinaryExpr { Op = op, Left = left, Right = right };
        }
        return left;
    }

    private Expr ParseUnary()
    {
        if (Check(TokenKind.Bang)) { Advance(); return new UnaryExpr { Op = "!", Operand = ParseUnary() }; }
        if (Check(TokenKind.Minus)) { Advance(); return new UnaryExpr { Op = "-", Operand = ParseUnary() }; }
        if (Check(TokenKind.Amp)) { Advance(); Match(TokenKind.Mut); return ParseUnary(); } // strip &/&mut
        if (Check(TokenKind.Star)) { Advance(); return ParseUnary(); } // strip deref
        return ParsePostfix(ParsePrimary());
    }

    private Expr ParsePostfix(Expr expr)
    {
        while (true)
        {
            // Method call: expr.method(args)  or  field access expr.field
            if (Check(TokenKind.Dot) && Peek().Kind == TokenKind.Identifier)
            {
                Advance(); // .
                var method = Advance().Text; // method/field name

                // Turbofish: ::<T>
                var turbo = new List<RustType>();
                if (Check(TokenKind.ColonColon) && Peek().Kind == TokenKind.LAngle)
                {
                    Advance(); // ::
                    turbo.AddRange(ParseAngleBracketTypeArgs());
                }

                if (Check(TokenKind.LParen))
                {
                    var args = ParseCallArgs();
                    var mc = new MethodCallExpr { Receiver = expr, MethodName = method };
                    mc.TurboArgs.AddRange(turbo);
                    mc.Args.AddRange(args);
                    expr = mc;
                }
                else
                {
                    // Field access — model as method call with no args
                    var mc = new MethodCallExpr { Receiver = expr, MethodName = method };
                    mc.TurboArgs.AddRange(turbo);
                    expr = mc;
                }
                continue;
            }

            // Array index: expr[...]
            if (Check(TokenKind.LBracket))
            {
                Advance();
                var idx = ParseExpr();
                Expect(TokenKind.RBracket);
                expr = new IndexExpr { Array = expr, Index = idx };
                continue;
            }

            // ? operator
            if (Check(TokenKind.Question))
            {
                Advance();
                expr = new QuestionExpr { Inner = expr };
                continue;
            }

            break;
        }
        return expr;
    }

    private List<Expr> ParseCallArgs()
    {
        Expect(TokenKind.LParen);
        var args = new List<Expr>();
        while (!Check(TokenKind.RParen) && !Check(TokenKind.Eof))
        {
            args.Add(ParseExpr());
            if (!Match(TokenKind.Comma)) break;
        }
        Expect(TokenKind.RParen);
        return args;
    }

    private List<RustType> ParseAngleBracketTypeArgs()
    {
        Expect(TokenKind.LAngle);
        var types = new List<RustType>();
        while (!Check(TokenKind.RAngle) && !Check(TokenKind.Eof))
        {
            types.Add(ParseType());
            if (!Match(TokenKind.Comma)) break;
        }
        Match(TokenKind.RAngle);
        return types;
    }

    private Expr ParsePrimary()
    {
        // Literals
        if (Check(TokenKind.IntLiteral))
            return new LiteralExpr { Kind = LiteralExpr.LitKind.Int, Value = long.Parse(Current.Text == "" ? "0" : Advance().Text.Replace("_", "")) };
        if (Check(TokenKind.FloatLiteral))
            return new LiteralExpr { Kind = LiteralExpr.LitKind.Float, Value = double.Parse(Advance().Text.Replace("_", ""), System.Globalization.CultureInfo.InvariantCulture) };
        if (Check(TokenKind.StringLiteral))
            return new LiteralExpr { Kind = LiteralExpr.LitKind.Str, Value = Advance().Text };
        if (Check(TokenKind.CharLiteral))
            return new LiteralExpr { Kind = LiteralExpr.LitKind.Char, Value = Advance().Text };
        if (Check(TokenKind.True)) { Advance(); return new LiteralExpr { Kind = LiteralExpr.LitKind.Bool, Value = true }; }
        if (Check(TokenKind.False)) { Advance(); return new LiteralExpr { Kind = LiteralExpr.LitKind.Bool, Value = false }; }

        // Block expression
        if (Check(TokenKind.LBrace))
            return ParseBlock();

        // If expression
        if (Check(TokenKind.If))
            return ParseIfExpr();

        // While / loop / for
        if (Check(TokenKind.While))
            return ParseWhileExpr();
        if (Check(TokenKind.Loop))
            return ParseLoopExpr();
        if (Check(TokenKind.For))
            return ParseForExpr();

        // Match
        if (Check(TokenKind.Match))
            return ParseMatchExpr();

        // Return
        if (Check(TokenKind.Return))
        {
            Advance();
            Expr? val = null;
            if (!Check(TokenKind.Semi) && !Check(TokenKind.RBrace) && !Check(TokenKind.Comma))
                val = ParseExpr();
            return new ReturnExpr { Value = val };
        }

        // Break / Continue
        if (Check(TokenKind.Break)) { Advance(); return new BreakExpr(); }
        if (Check(TokenKind.Continue)) { Advance(); return new ContinueExpr(); }

        // Closure: |params| body
        if (Check(TokenKind.Pipe) || (Check(TokenKind.PipePipe)))
        {
            return ParseClosure();
        }

        // Grouped expression or tuple
        if (Check(TokenKind.LParen))
        {
            Advance();
            if (Check(TokenKind.RParen)) { Advance(); return new TupleExpr(); }
            var inner = ParseExpr();
            if (Check(TokenKind.Comma))
            {
                var tuple = new TupleExpr();
                tuple.Elements.Add(inner);
                while (Match(TokenKind.Comma) && !Check(TokenKind.RParen))
                    tuple.Elements.Add(ParseExpr());
                Expect(TokenKind.RParen);
                return tuple;
            }
            Expect(TokenKind.RParen);
            return inner;
        }

        // Array literal
        if (Check(TokenKind.LBracket))
        {
            Advance();
            var arr = new ArrayExpr();
            while (!Check(TokenKind.RBracket) && !Check(TokenKind.Eof))
            {
                arr.Elements.Add(ParseExpr());
                if (!Match(TokenKind.Comma)) break;
            }
            Expect(TokenKind.RBracket);
            return arr;
        }

        // Identifier, path, function call, macro call
        if (Check(TokenKind.Identifier) || Check(TokenKind.SelfKw) || Check(TokenKind.SelfType) ||
            Check(TokenKind.Crate) || Check(TokenKind.Super) || Check(TokenKind.Underscore))
        {
            return ParsePathOrCallOrMacro();
        }

        // Fallback
        var tok = Advance();
        return new LiteralExpr { Kind = LiteralExpr.LitKind.Str, Value = tok.Text };
    }

    private Expr ParsePathOrCallOrMacro()
    {
        var path = new PathExpr();
        path.Segments.Add(new PathSegment { Name = Advance().Text });

        while (Check(TokenKind.ColonColon))
        {
            Advance(); // ::
            if (Check(TokenKind.LAngle))
            {
                // turbofish on last seg
                path.Segments[^1].TypeArgs.AddRange(ParseAngleBracketTypeArgs());
                break;
            }
            if (Check(TokenKind.Identifier) || IsKeyword())
            {
                path.Segments.Add(new PathSegment { Name = Advance().Text });
            }
            else break;
        }

        // Macro call: name!(...)
        if (Check(TokenKind.Bang) && Peek().Kind == TokenKind.LParen)
        {
            Advance(); // !
            var macroName = path.FullPath;
            return ParseMacroCall(macroName);
        }
        if (Check(TokenKind.Bang) && Peek().Kind == TokenKind.LBracket)
        {
            Advance(); // !
            var macroName = path.FullPath;
            Advance(); // [
            var rawSb = new System.Text.StringBuilder();
            int depth = 1;
            while (!Check(TokenKind.Eof) && depth > 0)
            {
                if (Check(TokenKind.LBracket)) depth++;
                else if (Check(TokenKind.RBracket)) { depth--; if (depth == 0) { Advance(); break; } }
                rawSb.Append(Current.Text); Advance();
            }
            return new MacroCallExpr { MacroName = macroName, RawArgs = rawSb.ToString() };
        }

        // Function call
        if (Check(TokenKind.LParen))
        {
            var args = ParseCallArgs();
            var call = new CallExpr { Callee = path };
            call.Args.AddRange(args);
            return call;
        }

        // Struct init: TypeName { field: val, ... } – skip, return as path
        if (Check(TokenKind.LBrace) && path.Segments.Count == 1 && char.IsUpper(path.Segments[0].Name[0]))
        {
            // struct literal - skip for now
            SkipBlock();
            return path;
        }

        return path;
    }

    private bool IsKeyword() => Current.Kind is TokenKind.Fn or TokenKind.Mod or TokenKind.Pub
        or TokenKind.Use or TokenKind.Struct or TokenKind.Enum or TokenKind.Impl
        or TokenKind.Const or TokenKind.Static or TokenKind.Extern or TokenKind.Type;

    private MacroCallExpr ParseMacroCall(string name)
    {
        // NOTE: Parse directly from the existing token stream.
        // Do NOT re-tokenize raw text — string literal .Text has no quotes,
        // so re-tokenizing would break string content into identifiers.
        Expect(TokenKind.LParen);
        var macro = new MacroCallExpr { MacroName = name };

        if (!Check(TokenKind.RParen) && !Check(TokenKind.Eof))
        {
            // First arg: format string literal?
            if (Check(TokenKind.StringLiteral))
            {
                macro.FormatString = Advance().Text;
                while (Match(TokenKind.Comma))
                {
                    if (Check(TokenKind.RParen) || Check(TokenKind.Eof)) break;
                    macro.Args.Add(ParseExpr());
                }
            }
            else
            {
                // No format string
                while (!Check(TokenKind.RParen) && !Check(TokenKind.Eof))
                {
                    macro.Args.Add(ParseExpr());
                    if (!Match(TokenKind.Comma)) break;
                }
            }
        }

        macro.RawArgs = macro.FormatString ?? "";
        Match(TokenKind.RParen); // consume closing )
        return macro;
    }

    private Expr ParseIfExpr()
    {
        Expect(TokenKind.If);

        // if let Pattern = expr { ... } [ else { ... } ]
        if (Check(TokenKind.Let))
        {
            Advance(); // consume 'let'
            var pat = ParsePattern();
            Expect(TokenKind.Eq);
            var scrutExpr = ParseExpr();
            var thenBlock = ParseBlock();
            Expr? ifLetElse = null;
            if (Match(TokenKind.Else))
                ifLetElse = Check(TokenKind.If) ? ParseIfExpr() : (Expr)ParseBlock();

            // Transform to MatchExpr
            var matchExpr = new MatchExpr { Scrutinee = scrutExpr };
            // Then arm
            var thenArm = new MatchArm { Body = thenBlock };
            thenArm.Patterns.Add(pat);
            matchExpr.Arms.Add(thenArm);
            // Else arm (wildcard)
            var wildArm = new MatchArm { Body = ifLetElse ?? new BlockExpr() };
            wildArm.Patterns.Add(new WildcardPattern());
            matchExpr.Arms.Add(wildArm);
            return matchExpr;
        }

        var cond = ParseExpr(); // NOTE: does not enter block
        var then = ParseBlock();
        Expr? elseExpr = null;
        if (Match(TokenKind.Else))
        {
            elseExpr = Check(TokenKind.If) ? ParseIfExpr() : (Expr)ParseBlock();
        }
        return new IfExpr { Condition = cond, Then = then, Else = elseExpr };
    }

    private Expr ParseWhileExpr()
    {
        Expect(TokenKind.While);
        var cond = ParseExpr();
        var body = ParseBlock();
        return new WhileExpr { Condition = cond, Body = body };
    }

    private Expr ParseLoopExpr()
    {
        Expect(TokenKind.Loop);
        var body = ParseBlock();
        return new LoopExpr { Body = body };
    }

    private Expr ParseForExpr()
    {
        Expect(TokenKind.For);
        var varName = Check(TokenKind.Identifier) ? Advance().Text : "_";
        Expect(TokenKind.In);
        var iter = ParseExpr();
        var body = ParseBlock();
        return new ForExpr { VarName = varName, Iterable = iter, Body = body };
    }

    private Expr ParseMatchExpr()
    {
        Expect(TokenKind.Match);
        var scrutinee = ParseExpr();
        Expect(TokenKind.LBrace);
        var me = new MatchExpr { Scrutinee = scrutinee };
        while (!Check(TokenKind.RBrace) && !Check(TokenKind.Eof))
        {
            var arm = ParseMatchArm();
            me.Arms.Add(arm);
            Match(TokenKind.Comma);
        }
        Expect(TokenKind.RBrace);
        return me;
    }

    private MatchArm ParseMatchArm()
    {
        var arm = new MatchArm();
        // Parse OR patterns
        do
        {
            arm.Patterns.Add(ParsePattern());
        } while (Match(TokenKind.Pipe));

        // guard
        if (Check(TokenKind.Identifier) && Current.Text == "if")
        {
            Advance();
            arm.Guard = ParseExpr();
        }

        Expect(TokenKind.FatArrow);
        arm.Body = ParseExpr();
        return arm;
    }

    private MatchPattern ParsePattern()
    {
        // Wildcard
        if (Check(TokenKind.Underscore)) { Advance(); return new WildcardPattern(); }

        // Tuple pattern: (Pat1, Pat2, ...)
        if (Check(TokenKind.LParen))
        {
            Advance(); // (
            var tuplePat = new TuplePattern();
            while (!Check(TokenKind.RParen) && !Check(TokenKind.Eof))
            {
                tuplePat.Elements.Add(ParsePattern());
                if (!Match(TokenKind.Comma)) break;
            }
            Match(TokenKind.RParen);
            return tuplePat;
        }

        // String/int/float/bool literal
        if (Check(TokenKind.StringLiteral) || Check(TokenKind.IntLiteral) ||
            Check(TokenKind.FloatLiteral) || Check(TokenKind.True) || Check(TokenKind.False))
        {
            return new LiteralPattern { Value = ParsePrimary() };
        }

        // Negative literal: -N
        if (Check(TokenKind.Minus) && Peek().Kind is TokenKind.IntLiteral or TokenKind.FloatLiteral)
        {
            Advance();
            var inner = ParsePrimary();
            return new LiteralPattern { Value = new UnaryExpr { Op = "-", Operand = inner } };
        }

        // Path / TupleStruct (Ok(x), Err(y), Some(x), None, etc.)
        if (Check(TokenKind.Identifier))
        {
            var name = Advance().Text;
            // TupleStruct
            if (Check(TokenKind.LParen))
            {
                Advance();
                var fields = new List<MatchPattern>();
                while (!Check(TokenKind.RParen) && !Check(TokenKind.Eof))
                {
                    fields.Add(ParsePattern());
                    if (!Match(TokenKind.Comma)) break;
                }
                Expect(TokenKind.RParen);
                var tsp = new TupleStructPattern { Name = name };
                tsp.Fields.AddRange(fields);
                return tsp;
            }
            return new BindingPattern { Name = name };
        }

        // Fallback binding
        if (Check(TokenKind.Identifier))
            return new BindingPattern { Name = Advance().Text };

        Advance(); // consume unknown
        return new WildcardPattern();
    }

    private Expr ParseClosure()
    {
        var closure = new ClosureExpr();
        bool doublePipe = Check(TokenKind.PipePipe);
        Advance(); // | or ||
        if (!doublePipe)
        {
            while (!Check(TokenKind.Pipe) && !Check(TokenKind.Eof))
            {
                if (Match(TokenKind.Comma)) continue;
                var p = new ClosureParam { Name = Check(TokenKind.Identifier) ? Advance().Text : "_" };
                if (Match(TokenKind.Colon)) p.Type = ParseType();
                closure.Params.Add(p);
            }
            Match(TokenKind.Pipe);
        }
        // Optional return type
        if (Check(TokenKind.Arrow)) { Advance(); ParseType(); } // skip
        closure.Body = Check(TokenKind.LBrace) ? ParseBlock() : ParseExpr();
        return closure;
    }

    // ── Skip helpers ──────────────────────────────────────────────────────────

    private void SkipToSemi()
    {
        while (!Check(TokenKind.Semi) && !Check(TokenKind.Eof) && !Check(TokenKind.LBrace))
            Advance();
        Match(TokenKind.Semi);
    }

    private void SkipBlock()
    {
        if (!Check(TokenKind.LBrace)) return;
        Advance();
        int depth = 1;
        while (!Check(TokenKind.Eof) && depth > 0)
        {
            if (Check(TokenKind.LBrace)) depth++;
            else if (Check(TokenKind.RBrace)) depth--;
            Advance();
        }
    }

    private void SkipAngleBrackets()
    {
        Expect(TokenKind.LAngle);
        int depth = 1;
        while (!Check(TokenKind.Eof) && depth > 0)
        {
            if (Check(TokenKind.LAngle)) depth++;
            else if (Check(TokenKind.RAngle) || Check(TokenKind.Shr)) depth--;
            Advance();
        }
    }
}

public class ParseException : Exception
{
    public ParseException(string message) : base(message) { }
}
