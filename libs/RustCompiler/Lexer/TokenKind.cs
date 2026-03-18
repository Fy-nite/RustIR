namespace RustCompiler.Lexer;

public enum TokenKind
{
    // Literals
    IntLiteral,
    FloatLiteral,
    StringLiteral,
    CharLiteral,
    True,
    False,

    // Identifiers / Keywords
    Identifier,
    Fn,
    Let,
    Mut,
    Return,
    If,
    Else,
    While,
    Loop,
    For,
    In,
    Break,
    Continue,
    Match,
    Use,
    Mod,
    Pub,
    Struct,
    Enum,
    Impl,
    Trait,
    Type,
    As,
    Ref,
    Move,
    Where,
    Const,
    Static,
    Extern,
    Super,
    SelfKw,
    SelfType,
    Crate,
    Unsafe,

    // Punctuation
    LParen,        // (
    RParen,        // )
    LBrace,        // {
    RBrace,        // }
    LBracket,      // [
    RBracket,      // ]
    LAngle,        // <  (also less-than)
    RAngle,        // >  (also greater-than)
    Comma,         // ,
    Dot,           // .
    DotDot,        // ..
    DotDotEq,      // ..=
    Semi,          // ;
    Colon,         // :
    ColonColon,    // ::
    Arrow,         // ->
    FatArrow,      // =>
    Amp,           // &
    AmpAmp,        // &&
    Pipe,          // |
    PipePipe,      // ||
    Bang,          // !
    Hash,          // #

    // Operators
    Plus,          // +
    Minus,         // -
    Star,          // *
    Slash,         // /
    Percent,       // %
    Caret,         // ^
    Tilde,         // ~
    Shl,           // <<
    Shr,           // >>

    // Assignment
    Eq,            // =
    PlusEq,        // +=
    MinusEq,       // -=
    StarEq,        // *=
    SlashEq,       // /=
    PercentEq,     // %=

    // Comparison
    EqEq,          // ==
    BangEq,        // !=
    LtEq,          // <=
    GtEq,          // >=

    // Other
    Question,      // ?
    At,            // @
    Underscore,    // _

    // Special
    Eof,
    Error,
}

public readonly struct Token
{
    public TokenKind Kind { get; }
    public string Text { get; }
    public int Line { get; }
    public int Column { get; }

    public Token(TokenKind kind, string text, int line, int column)
    {
        Kind = kind;
        Text = text;
        Line = line;
        Column = column;
    }

    public override string ToString() => $"{Kind}({Text}) @{Line}:{Column}";
}
