using System.Text;
using static DbSync.SqlText;

namespace DbSync;

/// <summary>
/// Index and table-type scripts compare the target object with an expected "signature" literal
/// (marked with <see cref="Marker"/>). So that developers can edit the CREATE statement without
/// touching that literal, deploy recomputes it from the CREATE statement in the same batch.
/// The format must match Catalog.IndexSignatureSql / Catalog.TableTypeSignatureSql exactly.
/// </summary>
public static class Signatures
{
    public const string Marker = "/*dbsync:signature*/";

    public static string Refresh(string script, List<string>? notes = null, string? path = null)
    {
        if (!script.Contains(Marker, StringComparison.Ordinal)) return script;
        var sb = new StringBuilder(script.Length);
        string? typeSignature = null;
        bool typeParsed = false;
        foreach (var batch in SplitBatches(script))
        {
            if (!batch.Contains(Marker, StringComparison.Ordinal)) { sb.Append(batch); continue; }
            var tokens = Lex(batch);
            var significant = tokens.Where(t => !t.IsTrivia).ToList();
            // an index's CREATE is in the same batch as its check; a table type's CREATE follows in a later batch
            var signature = FromCreateIndex(significant);
            if (signature is null)
            {
                if (!typeParsed) { typeSignature = FromCreateType(Lex(script).Where(t => !t.IsTrivia).ToList()); typeParsed = true; }
                signature = typeSignature;
            }
            if (signature is null)
            {
                notes?.Add($"{path}: could not read the CREATE statement next to a signature - the signature in the file is used as is");
                sb.Append(batch);
                continue;
            }
            int last = 0;
            for (int k = 0; k < tokens.Count; k++)
            {
                if (tokens[k].Kind != TokenKind.Comment || tokens[k].Text != Marker) continue;
                int s = k - 1;
                while (s >= 0 && tokens[s].Kind == TokenKind.Whitespace) s--;
                if (s < 0 || tokens[s].Kind != TokenKind.StringLiteral) continue;
                sb.Append(batch, last, tokens[s].Start - last).Append(N(signature));
                last = tokens[s].Start + tokens[s].Length;
            }
            sb.Append(batch, last, batch.Length - last);
        }
        return sb.ToString();
    }

    /// <summary>Splits on GO lines, keeping every character (the GO lines stay with the preceding batch).</summary>
    public static IEnumerable<string> SplitBatches(string script)
    {
        int start = 0, pos = 0;
        while (pos < script.Length)
        {
            int eol = script.IndexOf('\n', pos);
            int next = eol < 0 ? script.Length : eol + 1;
            if (script[pos..next].Trim().Equals("GO", StringComparison.OrdinalIgnoreCase))
            {
                yield return script[start..next];
                start = next;
            }
            pos = next;
        }
        if (start < script.Length) yield return script[start..];
    }

    static string? FromCreateIndex(List<Token> t)
    {
        for (int i = 0; i < t.Count; i++)
        {
            if (!t[i].IsWord("CREATE")) continue;
            bool unique = false, columnstore = false;
            string kind = "nonclustered";
            int j = i + 1;
            for (; j < t.Count; j++)
            {
                if (t[j].IsWord("UNIQUE")) unique = true;
                else if (t[j].IsWord("CLUSTERED")) kind = "clustered";
                else if (t[j].IsWord("NONCLUSTERED")) kind = "nonclustered";
                else if (t[j].IsWord("COLUMNSTORE")) columnstore = true;
                else break;
            }
            if (j >= t.Count || !t[j].IsWord("INDEX")) continue;
            if (columnstore && kind == "clustered") return null;   // its columns are the whole table
            j += 2;                                                // INDEX name
            if (j >= t.Count || !t[j].IsWord("ON")) return null;
            while (j < t.Count && t[j].Text != "(") j++;
            var items = ParseColumnList(t, ref j);
            if (items is null) return null;

            List<(string Name, bool Desc)> keys = columnstore ? [] : items;
            var included = columnstore ? items.Select(x => x.Name).ToList() : [];
            if (j < t.Count && t[j].IsWord("INCLUDE"))
            {
                j++;
                var inc = ParseColumnList(t, ref j);
                if (inc is null) return null;
                included.AddRange(inc.Select(x => x.Name));
            }
            var filter = new StringBuilder();
            if (j < t.Count && t[j].IsWord("WHERE"))
            {
                int depth = 0;
                for (j++; j < t.Count; j++)
                {
                    if (t[j].Text == "(") depth++;
                    else if (t[j].Text == ")") depth--;
                    if (depth == 0 && (t[j].IsWord("WITH") || t[j].IsWord("ON") || t[j].Text == ";")) break;
                    filter.Append(t[j].Text);
                }
            }
            var f = new string(filter.ToString().Where(ch => ch is not ('[' or ']' or '(' or ')') && !char.IsWhiteSpace(ch)).ToArray());
            var inc2 = included.Select(x => x.ToLowerInvariant()).OrderBy(x => x, StringComparer.Ordinal);
            return $"{(unique ? "u" : "n")}|{kind}{(columnstore ? " columnstore" : "")}|k:{string.Join(",", keys.Select(k => $"{k.Name} {(k.Desc ? "d" : "a")}"))}|i:{string.Join(",", inc2)}|f:{f}"
                .ToLowerInvariant();
        }
        return null;
    }

    /// <summary>Parses "( a ASC, b DESC, ... )" starting at the "(" token; leaves j after the ")".</summary>
    static List<(string Name, bool Desc)>? ParseColumnList(List<Token> t, ref int j)
    {
        if (j >= t.Count || t[j].Text != "(") return null;
        var list = new List<(string, bool)>();
        j++;
        while (j < t.Count)
        {
            if (t[j].Kind is not (TokenKind.Word or TokenKind.QuotedName)) return null;
            var name = t[j].Identifier;
            bool desc = false;
            j++;
            if (j < t.Count && (t[j].IsWord("ASC") || t[j].IsWord("DESC"))) { desc = t[j].IsWord("DESC"); j++; }
            list.Add((name, desc));
            if (j < t.Count && t[j].Text == ",") { j++; continue; }
            if (j < t.Count && t[j].Text == ")") { j++; return list; }
            return null;
        }
        return null;
    }

    static readonly HashSet<string> LengthTypes = new(StringComparer.OrdinalIgnoreCase) { "nvarchar", "nchar", "varchar", "char", "varbinary", "binary" };
    static readonly HashSet<string> ScaleTypes = new(StringComparer.OrdinalIgnoreCase) { "datetime2", "time", "datetimeoffset" };

    static string? FromCreateType(List<Token> t)
    {
        for (int i = 0; i + 1 < t.Count; i++)
        {
            if (!(t[i].IsWord("CREATE") && t[i + 1].IsWord("TYPE"))) continue;
            int j = i + 2;
            while (j < t.Count && !t[j].IsWord("TABLE")) j++;
            j++;
            if (j >= t.Count || t[j].Text != "(") return null;

            // split the body on top-level commas
            var items = new List<List<Token>>();
            var current = new List<Token>();
            int depth = 0;
            for (j++; j < t.Count; j++)
            {
                if (t[j].Text == "(") depth++;
                else if (t[j].Text == ")") { if (depth == 0) break; depth--; }
                if (depth == 0 && t[j].Text == ",") { items.Add(current); current = []; continue; }
                current.Add(t[j]);
            }
            if (current.Count > 0) items.Add(current);

            var columns = new List<(string Name, string Type, bool Nullable)>();
            var pkColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (item.Count == 0) return null;
                var first = item[0];
                if (first.IsWord("PRIMARY") || first.IsWord("UNIQUE") || first.IsWord("INDEX") || first.IsWord("CONSTRAINT") || first.IsWord("CHECK"))
                {
                    int pk = item.FindIndex(x => x.IsWord("PRIMARY"));
                    if (pk >= 0)
                    {
                        int open = item.FindIndex(pk, x => x.Text == "(");
                        for (int k = open + 1; open > 0 && k < item.Count && item[k].Text != ")"; k++)
                            if (item[k].Kind is TokenKind.Word or TokenKind.QuotedName && !item[k].IsWord("ASC") && !item[k].IsWord("DESC"))
                                pkColumns.Add(item[k].Identifier);
                    }
                    continue;
                }
                if (item.Count < 2 || item[1].IsWord("AS")) return null;   // computed column
                int p = 1;
                string typeName = item[p].Identifier;
                while (p + 2 < item.Count && item[p + 1].Text == ".") { p += 2; typeName = item[p].Identifier; }
                p++;
                string args = "";
                if (p < item.Count && item[p].Text == "(")
                {
                    var a = new StringBuilder();
                    for (p++; p < item.Count && item[p].Text != ")"; p++) a.Append(item[p].Text);
                    args = a.ToString();
                    p++;
                }
                typeName = typeName.ToLowerInvariant();
                args = args.ToLowerInvariant();
                string decl = typeName switch
                {
                    _ when LengthTypes.Contains(typeName) => $"{typeName}({(args == "" ? "1" : args)})",
                    "decimal" or "numeric" => $"{typeName}({(args == "" ? "18,0" : args.Contains(',') ? args : args + ",0")})",
                    _ when ScaleTypes.Contains(typeName) => $"{typeName}({(args == "" ? "7" : args)})",
                    _ => typeName,
                };
                bool nullable = true;
                for (int k = p; k < item.Count; k++)
                {
                    if (item[k].IsWord("NOT") && k + 1 < item.Count && item[k + 1].IsWord("NULL")) nullable = false;
                    if (item[k].IsWord("PRIMARY") || item[k].IsWord("IDENTITY")) nullable = false;
                }
                columns.Add((item[0].Identifier, decl, nullable));
            }
            if (columns.Count == 0) return null;
            return string.Join(",", columns.Select(c => $"{c.Name}:{c.Type}:{(c.Nullable && !pkColumns.Contains(c.Name) ? 1 : 0)}")).ToLowerInvariant();
        }
        return null;
    }
}
