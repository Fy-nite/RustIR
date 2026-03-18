namespace RustCompiler.Lexer;

public sealed class RustLexer
{
    private readonly string _source;
    private int _pos;
    private int _line;
    private int _col;

    private static readonly Dictionary<string, TokenKind> _keywords = new(StringComparer.Ordinal)
    {
        ["fn"]       = TokenKind.Fn,
        ["let"]      = TokenKind.Let,
        ["mut"]      = TokenKind.Mut,
        ["return"]   = TokenKind.Return,
        ["if"]       = TokenKind.If,
        ["else"]     = TokenKind.Else,
        ["while"]    = TokenKind.While,
        ["loop"]     = TokenKind.Loop,
        ["for"]      = TokenKind.For,
        ["in"]       = TokenKind.In,
        ["break"]    = TokenKind.Break,
        ["continue"] = TokenKind.Continue,
        ["match"]    = TokenKind.Match,
        ["use"]      = TokenKind.Use,
        ["mod"]      = TokenKind.Mod,
        ["pub"]      = TokenKind.Pub,
        ["struct"]   = TokenKind.Struct,
        ["enum"]     = TokenKind.Enum,
        ["impl"]     = TokenKind.Impl,
        ["trait"]    = TokenKind.Trait,
        ["type"]     = TokenKind.Type,
        ["as"]       = TokenKind.As,
        ["ref"]      = TokenKind.Ref,
        ["move"]     = TokenKind.Move,
        ["where"]    = TokenKind.Where,
        ["const"]    = TokenKind.Const,
        ["static"]   = TokenKind.Static,
        ["extern"]   = TokenKind.Extern,
        ["super"]    = TokenKind.Super,
        ["self"]     = TokenKind.SelfKw,
        ["Self"]     = TokenKind.SelfType,
        ["crate"]    = TokenKind.Crate,
        ["unsafe"]   = TokenKind.Unsafe,
        ["true"]     = TokenKind.True,
        ["false"]    = TokenKind.False,
        ["_"]        = TokenKind.Underscore,
    };

    public RustLexer(string source)
    {
        _source = source;
        _pos = 0;
        _line = 1;
        _col = 1;
    }

    public List<Token> Tokenize()
    {
        var tokens = new List<Token>();
        while (true)
        {
            var tok = Next();
            tokens.Add(tok);
            if (tok.Kind == TokenKind.Eof) break;
        }
        return tokens;
    }

    private char Current => _pos < _source.Length ? _source[_pos] : '\0';
    private char Peek(int offset = 1) => (_pos + offset) < _source.Length ? _source[_pos + offset] : '\0';

    private char Advance()
    {
        var c = Current;
        _pos++;
        if (c == '\n') { _line++; _col = 1; }
        else _col++;
        return c;
    }

    private Token MakeToken(TokenKind kind, string text, int line, int col) =>
        new Token(kind, text, line, col);

    private Token Next()
    {
        // Skip whitespace
        while (_pos < _source.Length && char.IsWhiteSpace(Current))
            Advance();

        if (_pos >= _source.Length)
            return MakeToken(TokenKind.Eof, "", _line, _col);

        int startLine = _line, startCol = _col;
        char c = Current;

        // Line comments
        if (c == '/' && Peek() == '/')
        {
            while (_pos < _source.Length && Current != '\n')
                Advance();
            return Next();
        }

        // Block comments
        if (c == '/' && Peek() == '*')
        {
            Advance(); Advance();
            while (_pos < _source.Length)
            {
                if (Current == '*' && Peek() == '/') { Advance(); Advance(); break; }
                Advance();
            }
            return Next();
        }

        // String literals
        if (c == '"')
        {
            Advance();
            var sb = new System.Text.StringBuilder();
            while (_pos < _source.Length && Current != '"')
            {
                if (Current == '\\')
                {
                    Advance();
                    char esc = Advance();
                    sb.Append(esc switch
                    {
                        'n' => '\n', 't' => '\t', 'r' => '\r',
                        '\\' => '\\', '"' => '"', '0' => '\0',
                        _ => esc,
                    });
                }
                else sb.Append(Advance());
            }
            if (_pos < _source.Length) Advance(); // closing "
            return MakeToken(TokenKind.StringLiteral, sb.ToString(), startLine, startCol);
        }

        // Char literals
        if (c == '\'')
        {
            Advance();
            var sb = new System.Text.StringBuilder();
            // could be a lifetime 'a or a char 'a'
            // read identifier chars; if next is \', it's a char literal
            if (Current == '\\')
            {
                Advance();
                sb.Append(Advance());
            }
            else
            {
                while (_pos < _source.Length && Current != '\'' && !char.IsWhiteSpace(Current) && Current != '>')
                    sb.Append(Advance());
            }
            if (_pos < _source.Length && Current == '\'')
            {
                Advance(); // closing '
                return MakeToken(TokenKind.CharLiteral, sb.ToString(), startLine, startCol);
            }
            // else it's a lifetime annotation - treat as identifier-ish, skip
            return MakeToken(TokenKind.Identifier, "'" + sb.ToString(), startLine, startCol);
        }

        // Numbers
        if (char.IsDigit(c))
        {
            var sb = new System.Text.StringBuilder();
            bool isFloat = false;
            while (_pos < _source.Length && (char.IsDigit(Current) || Current == '_'))
                sb.Append(Advance() == '_' ? "" : Current == '_' ? "" : _source[_pos - 1].ToString());
            if (_pos < _source.Length && Current == '.' && Peek() != '.')
            {
                isFloat = true;
                sb.Append(Advance()); // consume '.'
                while (_pos < _source.Length && (char.IsDigit(Current) || Current == '_'))
                {
                    var ch2 = Advance();
                    if (ch2 != '_') sb.Append(ch2);
                }
            }
            if (_pos < _source.Length && (Current == 'e' || Current == 'E'))
            {
                isFloat = true;
                sb.Append(Advance());
                if (_pos < _source.Length && (Current == '+' || Current == '-'))
                    sb.Append(Advance());
                while (_pos < _source.Length && char.IsDigit(Current))
                    sb.Append(Advance());
            }
            // Eat type suffix (f64, i32, usize, etc.)
            if (_pos < _source.Length && (char.IsLetter(Current)))
            {
                while (_pos < _source.Length && (char.IsLetterOrDigit(Current) || Current == '_'))
                    Advance();
            }
            return MakeToken(isFloat ? TokenKind.FloatLiteral : TokenKind.IntLiteral,
                sb.ToString(), startLine, startCol);
        }

        // Identifiers and keywords
        if (char.IsLetter(c) || c == '_')
        {
            var sb = new System.Text.StringBuilder();
            while (_pos < _source.Length && (char.IsLetterOrDigit(Current) || Current == '_'))
                sb.Append(Advance());
            var text = sb.ToString();
            var kind = _keywords.TryGetValue(text, out var kw) ? kw : TokenKind.Identifier;
            return MakeToken(kind, text, startLine, startCol);
        }

        // Punctuation and operators
        Advance();
        switch (c)
        {
            case '(': return MakeToken(TokenKind.LParen, "(", startLine, startCol);
            case ')': return MakeToken(TokenKind.RParen, ")", startLine, startCol);
            case '{': return MakeToken(TokenKind.LBrace, "{", startLine, startCol);
            case '}': return MakeToken(TokenKind.RBrace, "}", startLine, startCol);
            case '[': return MakeToken(TokenKind.LBracket, "[", startLine, startCol);
            case ']': return MakeToken(TokenKind.RBracket, "]", startLine, startCol);
            case ',': return MakeToken(TokenKind.Comma, ",", startLine, startCol);
            case ';': return MakeToken(TokenKind.Semi, ";", startLine, startCol);
            case '@': return MakeToken(TokenKind.At, "@", startLine, startCol);
            case '#': return MakeToken(TokenKind.Hash, "#", startLine, startCol);
            case '~': return MakeToken(TokenKind.Tilde, "~", startLine, startCol);
            case '?': return MakeToken(TokenKind.Question, "?", startLine, startCol);
            case '.':
                if (Current == '.' && Peek() == '=') { Advance(); Advance(); return MakeToken(TokenKind.DotDotEq, "..=", startLine, startCol); }
                if (Current == '.') { Advance(); return MakeToken(TokenKind.DotDot, "..", startLine, startCol); }
                return MakeToken(TokenKind.Dot, ".", startLine, startCol);
            case ':':
                if (Current == ':') { Advance(); return MakeToken(TokenKind.ColonColon, "::", startLine, startCol); }
                return MakeToken(TokenKind.Colon, ":", startLine, startCol);
            case '-':
                if (Current == '>') { Advance(); return MakeToken(TokenKind.Arrow, "->", startLine, startCol); }
                if (Current == '=') { Advance(); return MakeToken(TokenKind.MinusEq, "-=", startLine, startCol); }
                return MakeToken(TokenKind.Minus, "-", startLine, startCol);
            case '=':
                if (Current == '>') { Advance(); return MakeToken(TokenKind.FatArrow, "=>", startLine, startCol); }
                if (Current == '=') { Advance(); return MakeToken(TokenKind.EqEq, "==", startLine, startCol); }
                return MakeToken(TokenKind.Eq, "=", startLine, startCol);
            case '!':
                if (Current == '=') { Advance(); return MakeToken(TokenKind.BangEq, "!=", startLine, startCol); }
                return MakeToken(TokenKind.Bang, "!", startLine, startCol);
            case '<':
                if (Current == '<') { Advance(); return MakeToken(TokenKind.Shl, "<<", startLine, startCol); }
                if (Current == '=') { Advance(); return MakeToken(TokenKind.LtEq, "<=", startLine, startCol); }
                return MakeToken(TokenKind.LAngle, "<", startLine, startCol);
            case '>':
                if (Current == '>') { Advance(); return MakeToken(TokenKind.Shr, ">>", startLine, startCol); }
                if (Current == '=') { Advance(); return MakeToken(TokenKind.GtEq, ">=", startLine, startCol); }
                return MakeToken(TokenKind.RAngle, ">", startLine, startCol);
            case '+':
                if (Current == '=') { Advance(); return MakeToken(TokenKind.PlusEq, "+=", startLine, startCol); }
                return MakeToken(TokenKind.Plus, "+", startLine, startCol);
            case '*':
                if (Current == '=') { Advance(); return MakeToken(TokenKind.StarEq, "*=", startLine, startCol); }
                return MakeToken(TokenKind.Star, "*", startLine, startCol);
            case '/':
                if (Current == '=') { Advance(); return MakeToken(TokenKind.SlashEq, "/=", startLine, startCol); }
                return MakeToken(TokenKind.Slash, "/", startLine, startCol);
            case '%':
                if (Current == '=') { Advance(); return MakeToken(TokenKind.PercentEq, "%=", startLine, startCol); }
                return MakeToken(TokenKind.Percent, "%", startLine, startCol);
            case '^':
                return MakeToken(TokenKind.Caret, "^", startLine, startCol);
            case '&':
                if (Current == '&') { Advance(); return MakeToken(TokenKind.AmpAmp, "&&", startLine, startCol); }
                return MakeToken(TokenKind.Amp, "&", startLine, startCol);
            case '|':
                if (Current == '|') { Advance(); return MakeToken(TokenKind.PipePipe, "||", startLine, startCol); }
                return MakeToken(TokenKind.Pipe, "|", startLine, startCol);
            default:
                return MakeToken(TokenKind.Error, c.ToString(), startLine, startCol);
        }
    }
}
