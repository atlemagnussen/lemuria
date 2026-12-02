namespace Lemuria.Server.Query;

/// <summary>
/// Read-only guard for production connections: finds the first statement in a script that can change data
/// or schema. It is a keyword scan, not a parser, so it errs on the safe side (EXEC of a read-only procedure
/// is blocked too). Comments, strings and quoted identifiers are skipped. Writes to temp tables (#t) and
/// table variables (@t) are allowed. On Postgres the session is also read-only (see IDbProvider.ReadOnlySessionSql).
/// </summary>
public static class WriteGuard
{
    public sealed record Hit(string Keyword, int Line);

    private static readonly HashSet<string> WriteKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "MERGE", "INTO", "TRUNCATE",
        "CREATE", "ALTER", "DROP", "RENAME",
        "GRANT", "REVOKE", "DENY",
        "EXEC", "EXECUTE", "CALL", "DO",
        "BULK", "COPY", "BACKUP", "RESTORE", "DBCC", "KILL", "SHUTDOWN", "RECONFIGURE",
    };

    /// <summary>Words between a write keyword and its target, e.g. INSERT INTO #t, DROP TABLE IF EXISTS #t.</summary>
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "INTO", "FROM", "TABLE", "IF", "EXISTS",
    };

    private record struct Token(string Text, int Line);

    public static Hit? FindWrite(string sql)
    {
        var tokens = Tokenize(sql);
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (!WriteKeywords.Contains(t.Text)) continue;
            var j = i + 1;
            while (j < tokens.Count && Filler.Contains(tokens[j].Text)) j++;
            if (j < tokens.Count && tokens[j].Text[0] is '#' or '@') continue;
            return new Hit(t.Text.ToUpperInvariant(), t.Line);
        }
        return null;
    }

    /// <summary>Words and symbols, without comments, string literals and quoted identifiers.</summary>
    private static List<Token> Tokenize(string sql)
    {
        var tokens = new List<Token>();
        var line = 1;
        var i = 0;
        while (i < sql.Length)
        {
            var c = sql[i];
            if (c == '\n') { line++; i++; continue; }
            if (char.IsWhiteSpace(c)) { i++; continue; }

            if (c == '-' && Peek(sql, i + 1) == '-')
            {
                while (i < sql.Length && sql[i] != '\n') i++;
                continue;
            }
            if (c == '/' && Peek(sql, i + 1) == '*')
            {
                // Nested block comments (Postgres and T-SQL both nest them).
                var depth = 1;
                i += 2;
                while (i < sql.Length && depth > 0)
                {
                    if (sql[i] == '\n') line++;
                    if (sql[i] == '/' && Peek(sql, i + 1) == '*') { depth++; i += 2; }
                    else if (sql[i] == '*' && Peek(sql, i + 1) == '/') { depth--; i += 2; }
                    else i++;
                }
                continue;
            }
            if (c is '\'' or '"' or '[' or '`')
            {
                var close = c == '[' ? ']' : c;
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == '\n') line++;
                    if (sql[i] == close)
                    {
                        // A doubled closing char is an escaped one ('' or ]] or "").
                        if (Peek(sql, i + 1) == close) { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                continue;
            }
            if (c == '$' && DollarTag(sql, i) is { } tag)
            {
                // Postgres dollar quoting: $$...$$ or $tag$...$tag$. The body of a function or DO block is
                // skipped, so CREATE FUNCTION ... AS $$ INSERT ... $$ hits on CREATE, not on the body.
                var end = sql.IndexOf(tag, i + tag.Length, StringComparison.Ordinal);
                var stop = end < 0 ? sql.Length : end + tag.Length;
                for (var k = i; k < stop; k++) if (sql[k] == '\n') line++;
                i = stop;
                continue;
            }
            if (IsWordStart(c))
            {
                var start = i;
                while (i < sql.Length && IsWordPart(sql[i])) i++;
                tokens.Add(new Token(sql[start..i], line));
                continue;
            }
            tokens.Add(new Token(c.ToString(), line));
            i++;
        }
        return tokens;
    }

    private static char Peek(string s, int i) => i < s.Length ? s[i] : '\0';

    private static bool IsWordStart(char c) => char.IsLetter(c) || c is '_' or '#' or '@';

    private static bool IsWordPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '#' or '@' or '$';

    /// <summary>The opening tag ($$ or $name$) at i, or null when the $ starts something else (e.g. $1).</summary>
    private static string? DollarTag(string sql, int i)
    {
        var j = i + 1;
        while (j < sql.Length && (char.IsLetterOrDigit(sql[j]) || sql[j] == '_')) j++;
        if (j >= sql.Length || sql[j] != '$') return null;
        if (j > i + 1 && char.IsDigit(sql[i + 1])) return null;
        return sql[i..(j + 1)];
    }
}
