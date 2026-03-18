namespace RustCompiler.Ast;

// ============================================================================
// Top-level
// ============================================================================

public sealed class RustModule
{
    public string Name { get; set; } = "Main";
    public List<RustItem> Items { get; } = new();
}

public abstract class RustItem { }

public sealed class FnItem : RustItem
{
    public string Name { get; set; } = "";
    public bool IsPublic { get; set; }
    public List<FnParam> Params { get; } = new();
    public RustType ReturnType { get; set; } = RustType.Unit;
    public BlockExpr Body { get; set; } = new();
}

public sealed class FnParam
{
    public string Name { get; set; } = "";
    public RustType Type { get; set; } = RustType.Unit;
    public bool IsMut { get; set; }
    public bool IsRef { get; set; }
    public bool IsSelf { get; set; }
}

public sealed class UseItem : RustItem
{
    public string Path { get; set; } = "";
}

// ============================================================================
// Types
// ============================================================================

public abstract class RustType
{
    public static readonly RustType Unit = new SimpleType("()");
    public static readonly RustType I32 = new SimpleType("i32");
    public static readonly RustType I64 = new SimpleType("i64");
    public static readonly RustType U32 = new SimpleType("u32");
    public static readonly RustType U64 = new SimpleType("u64");
    public static readonly RustType Usize = new SimpleType("usize");
    public static readonly RustType F32 = new SimpleType("f32");
    public static readonly RustType F64 = new SimpleType("f64");
    public static readonly RustType Bool = new SimpleType("bool");
    public static readonly RustType Str = new SimpleType("&str");
    public static readonly RustType String = new SimpleType("String");
    public static readonly RustType Unknown = new SimpleType("object");
}

public sealed class SimpleType : RustType
{
    public string Name { get; }
    public SimpleType(string name) => Name = name;
    public override string ToString() => Name;
}

public sealed class RefType : RustType
{
    public bool IsMut { get; }
    public RustType Inner { get; }
    public RefType(bool isMut, RustType inner) { IsMut = isMut; Inner = inner; }
    public override string ToString() => IsMut ? $"&mut {Inner}" : $"&{Inner}";
}

public sealed class GenericType : RustType
{
    public string Name { get; }
    public List<RustType> TypeArgs { get; } = new();
    public GenericType(string name) => Name = name;
    public override string ToString() => TypeArgs.Count == 0 ? Name : $"{Name}<{string.Join(", ", TypeArgs)}>";
}

// ============================================================================
// Statements
// ============================================================================

public abstract class Stmt { }

public sealed class LetStmt : Stmt
{
    public string Name { get; set; } = "";
    public bool IsMut { get; set; }
    public RustType? TypeAnnotation { get; set; }
    public Expr? Init { get; set; }
}

public sealed class ExprStmt : Stmt
{
    public Expr Expr { get; set; } = null!;
    public bool HasSemi { get; set; }
}

public sealed class ReturnStmt : Stmt
{
    public Expr? Value { get; set; }
}

// ============================================================================
// Expressions
// ============================================================================

public abstract class Expr { }

public sealed class LiteralExpr : Expr
{
    public enum LitKind { Int, Float, Str, Char, Bool, Null }
    public LitKind Kind { get; set; }
    public object? Value { get; set; }
}

public sealed class PathExpr : Expr
{
    /// <summary>Segments like ["std", "io", "stdin"] or just ["x"]</summary>
    public List<PathSegment> Segments { get; } = new();
    public string FullPath => string.Join("::", Segments.Select(s => s.Name));
}

public sealed class PathSegment
{
    public string Name { get; set; } = "";
    public List<RustType> TypeArgs { get; } = new(); // for Turbofish ::<T>
}

public sealed class CallExpr : Expr
{
    public Expr Callee { get; set; } = null!;
    public List<Expr> Args { get; } = new();
    public List<RustType> TurboArgs { get; } = new(); // e.g. parse::<f64>
}

public sealed class MethodCallExpr : Expr
{
    public Expr Receiver { get; set; } = null!;
    public string MethodName { get; set; } = "";
    public List<RustType> TurboArgs { get; } = new();
    public List<Expr> Args { get; } = new();
}

public sealed class MacroCallExpr : Expr
{
    public string MacroName { get; set; } = "";
    public string RawArgs { get; set; } = "";        // raw content for simple analysis
    public List<Expr> Args { get; } = new();         // parsed format args
    public string? FormatString { get; set; }        // first arg if it's a fmt literal
}

public sealed class BlockExpr : Expr
{
    public List<Stmt> Stmts { get; } = new();
    public Expr? Tail { get; set; } // last expression without semicolon
}

public sealed class IfExpr : Expr
{
    public Expr Condition { get; set; } = null!;
    public BlockExpr Then { get; set; } = new();
    public Expr? Else { get; set; } // another IfExpr or BlockExpr
}

public sealed class WhileExpr : Expr
{
    public Expr Condition { get; set; } = null!;
    public BlockExpr Body { get; set; } = new();
}

public sealed class LoopExpr : Expr
{
    public BlockExpr Body { get; set; } = new();
}

public sealed class ForExpr : Expr
{
    public string VarName { get; set; } = "";
    public Expr Iterable { get; set; } = null!;
    public BlockExpr Body { get; set; } = new();
}

public sealed class MatchExpr : Expr
{
    public Expr Scrutinee { get; set; } = null!;
    public List<MatchArm> Arms { get; } = new();
}

public sealed class MatchArm
{
    public List<MatchPattern> Patterns { get; } = new(); // OR patterns
    public Expr? Guard { get; set; }
    public Expr Body { get; set; } = null!;
}

public abstract class MatchPattern { }

public sealed class LiteralPattern : MatchPattern
{
    public Expr Value { get; set; } = null!;
}

public sealed class BindingPattern : MatchPattern
{
    public string Name { get; set; } = "";
}

public sealed class TupleStructPattern : MatchPattern
{
    public string Name { get; set; } = "";
    public List<MatchPattern> Fields { get; } = new();
}

public sealed class WildcardPattern : MatchPattern { }

public sealed class RangePattern : MatchPattern
{
    public Expr Start { get; set; } = null!;
    public Expr End { get; set; } = null!;
    public bool Inclusive { get; set; }
}

public sealed class TuplePattern : MatchPattern
{
    public List<MatchPattern> Elements { get; } = new();
}

public sealed class BinaryExpr : Expr
{
    public string Op { get; set; } = "";
    public Expr Left { get; set; } = null!;
    public Expr Right { get; set; } = null!;
}

public sealed class UnaryExpr : Expr
{
    public string Op { get; set; } = "";
    public Expr Operand { get; set; } = null!;
}

public sealed class AssignExpr : Expr
{
    public Expr Target { get; set; } = null!;
    public string Op { get; set; } = "="; // =, +=, -=, *=, /=, %=
    public Expr Value { get; set; } = null!;
}

public sealed class IndexExpr : Expr
{
    public Expr Array { get; set; } = null!;
    public Expr Index { get; set; } = null!;
}

public sealed class TupleExpr : Expr
{
    public List<Expr> Elements { get; } = new();
}

public sealed class ArrayExpr : Expr
{
    public List<Expr> Elements { get; } = new();
}

public sealed class ClosureExpr : Expr
{
    public List<ClosureParam> Params { get; } = new();
    public Expr Body { get; set; } = null!;
}

public sealed class ClosureParam
{
    public string Name { get; set; } = "";
    public RustType? Type { get; set; }
}

public sealed class RangeExpr : Expr
{
    public Expr? Start { get; set; }
    public Expr? End { get; set; }
    public bool Inclusive { get; set; }
}

public sealed class QuestionExpr : Expr
{
    public Expr Inner { get; set; } = null!;
}

public sealed class ReturnExpr : Expr
{
    public Expr? Value { get; set; }
}

public sealed class BreakExpr : Expr { }
public sealed class ContinueExpr : Expr { }
