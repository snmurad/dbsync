using System.Security.Cryptography;
using System.Text;

namespace DbSync;

/// <summary>Text helpers: normalisation, hashing, quoting and a small T-SQL lexer.</summary>
public static class SqlText
{
    /// <summary>
    /// Canonical form used for every comparison and hash: LF line endings, no trailing
    /// whitespace on any line, no BOM, exactly one trailing newline.
    /// </summary>
    public static string Normalize(string text)
    {
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder(text.Length);
        foreach (var line in lines) sb.Append(line.TrimEnd()).Append('\n');
        var s = sb.ToString().TrimEnd('\n');
        return s.Length == 0 ? "" : s + "\n";
    }

    public static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(text))));

    public static string Q(string name) => "[" + name.Replace("]", "]]") + "]";

    public static string Q(string schema, string name) => Q(schema) + "." + Q(name);

    /// <summary>N'...' literal.</summary>
    public static string N(string value) => "N'" + value.Replace("'", "''") + "'";

    /// <summary>Makes an object name safe to use as a file name (reversible enough for humans).</summary>
    public static string FileSafe(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch < 32 || "<>:\"/\\|?*%.".Contains(ch)) sb.Append('%').Append(((int)ch).ToString("X2"));
            else sb.Append(ch);
        }
        var s = sb.ToString();
        if (s.EndsWith(' ')) s = s[..^1] + "%20";
        return s;
    }

    public static bool WildcardMatch(string text, string pattern)
    {
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(text, regex, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    // ------------------------------------------------------------------ lexer

    public enum TokenKind { Word, QuotedName, StringLiteral, Comment, Whitespace, Symbol }

    public readonly record struct Token(TokenKind Kind, int Start, int Length, string Text)
    {
        public bool IsTrivia => Kind is TokenKind.Comment or TokenKind.Whitespace;

        /// <summary>Identifier value with brackets / quotes removed.</summary>
        public string Identifier => Kind switch
        {
            TokenKind.QuotedName when Text.StartsWith('[') => Text[1..^1].Replace("]]", "]"),
            TokenKind.QuotedName => Text[1..^1].Replace("\"\"", "\""),
            _ => Text
        };

        public bool IsWord(string word) => Kind == TokenKind.Word && Text.Equals(word, StringComparison.OrdinalIgnoreCase);
    }

    public static List<Token> Lex(string sql)
    {
        var tokens = new List<Token>();
        int i = 0, n = sql.Length;
        while (i < n)
        {
            int start = i;
            char c = sql[i];
            TokenKind kind;
            if (char.IsWhiteSpace(c))
            {
                while (i < n && char.IsWhiteSpace(sql[i])) i++;
                kind = TokenKind.Whitespace;
            }
            else if (c == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                while (i < n && sql[i] != '\n') i++;
                kind = TokenKind.Comment;
            }
            else if (c == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                int depth = 0;
                while (i < n)
                {
                    if (sql[i] == '/' && i + 1 < n && sql[i + 1] == '*') { depth++; i += 2; }
                    else if (sql[i] == '*' && i + 1 < n && sql[i + 1] == '/') { depth--; i += 2; if (depth == 0) break; }
                    else i++;
                }
                kind = TokenKind.Comment;
            }
            else if (c == '\'' || ((c == 'N' || c == 'n') && i + 1 < n && sql[i + 1] == '\'' && !PrevIsIdentChar(sql, i)))
            {
                if (c != '\'') i++;
                i++;
                while (i < n)
                {
                    if (sql[i] == '\'') { if (i + 1 < n && sql[i + 1] == '\'') { i += 2; continue; } i++; break; }
                    i++;
                }
                kind = TokenKind.StringLiteral;
            }
            else if (c == '[')
            {
                i++;
                while (i < n)
                {
                    if (sql[i] == ']') { if (i + 1 < n && sql[i + 1] == ']') { i += 2; continue; } i++; break; }
                    i++;
                }
                kind = TokenKind.QuotedName;
            }
            else if (c == '"')
            {
                i++;
                while (i < n)
                {
                    if (sql[i] == '"') { if (i + 1 < n && sql[i + 1] == '"') { i += 2; continue; } i++; break; }
                    i++;
                }
                kind = TokenKind.QuotedName;
            }
            else if (IsIdentStart(c))
            {
                while (i < n && IsIdentPart(sql[i])) i++;
                kind = TokenKind.Word;
            }
            else
            {
                i++;
                kind = TokenKind.Symbol;
            }
            tokens.Add(new Token(kind, start, i - start, sql.Substring(start, i - start)));
        }
        return tokens;
    }

    static bool PrevIsIdentChar(string s, int i) => i > 0 && IsIdentPart(s[i - 1]);
    static bool IsIdentStart(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#';
    static bool IsIdentPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '@' or '#' or '$';

    /// <summary>All identifier-like tokens outside comments and string literals (lower-cased, unquoted).</summary>
    public static HashSet<string> IdentifierSet(string sql)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in Lex(sql))
            if (t.Kind is TokenKind.Word or TokenKind.QuotedName) set.Add(t.Identifier);
        return set;
    }

    /// <summary>
    /// Rewrites the header of a module definition to CREATE OR ALTER and makes sure the object
    /// name in the header is the real, schema-qualified name (sp_rename leaves the old name in
    /// sys.sql_modules). Returns null when no CREATE/ALTER header can be found.
    /// </summary>
    public static string? ToCreateOrAlter(string definition, string? schema, string name, out string? note)
    {
        note = null;
        var tokens = Lex(definition);
        int k = NextSignificant(tokens, 0);
        if (k < 0 || !(tokens[k].IsWord("CREATE") || tokens[k].IsWord("ALTER"))) return null;
        int headerStart = tokens[k].Start;

        int t = NextSignificant(tokens, k + 1);
        if (t >= 0 && tokens[t].IsWord("OR"))
        {
            int a = NextSignificant(tokens, t + 1);
            if (a < 0 || !tokens[a].IsWord("ALTER")) return null;
            t = NextSignificant(tokens, a + 1);
        }
        if (t < 0) return null;
        var typeWord = tokens[t];
        if (!(typeWord.IsWord("PROC") || typeWord.IsWord("PROCEDURE") || typeWord.IsWord("FUNCTION") ||
              typeWord.IsWord("VIEW") || typeWord.IsWord("TRIGGER"))) return null;

        // multipart name after the type keyword
        int p = NextSignificant(tokens, t + 1);
        if (p < 0) return null;
        int nameStart = tokens[p].Start, nameEnd = nameStart;
        var parts = new List<string>();
        while (p >= 0 && tokens[p].Kind is TokenKind.Word or TokenKind.QuotedName)
        {
            parts.Add(tokens[p].Identifier);
            nameEnd = tokens[p].Start + tokens[p].Length;
            int dot = NextSignificant(tokens, p + 1);
            if (dot < 0 || tokens[dot].Text != ".") break;
            p = NextSignificant(tokens, dot + 1);
        }
        if (parts.Count == 0) return null;

        string expected = schema is null ? Q(name) : Q(schema, name);
        bool nameOk = parts[^1].Equals(name, StringComparison.OrdinalIgnoreCase) &&
                      (schema is null ? parts.Count == 1 : parts.Count >= 2 && parts[^2].Equals(schema, StringComparison.OrdinalIgnoreCase));
        if (!parts[^1].Equals(name, StringComparison.OrdinalIgnoreCase))
            note = $"header named '{string.Join('.', parts)}' but the object is {expected} (renamed with sp_rename?) - header corrected";

        var sb = new StringBuilder(definition.Length + 20);
        sb.Append(definition, 0, headerStart);
        sb.Append("CREATE OR ALTER ").Append(typeWord.Text.ToUpperInvariant());
        int afterType = typeWord.Start + typeWord.Length;
        if (nameOk)
        {
            sb.Append(definition, afterType, definition.Length - afterType);
        }
        else
        {
            sb.Append(definition, afterType, nameStart - afterType);
            sb.Append(expected);
            sb.Append(definition, nameEnd, definition.Length - nameEnd);
        }
        return sb.ToString();
    }

    static int NextSignificant(List<Token> tokens, int from)
    {
        for (int i = from; i < tokens.Count; i++) if (!tokens[i].IsTrivia) return i;
        return -1;
    }
}
