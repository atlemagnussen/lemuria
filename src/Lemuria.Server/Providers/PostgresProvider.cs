using System.Buffers.Binary;
using System.Data.Common;
using System.Text;
using Npgsql;
using NpgsqlTypes;
using Lemuria.Server.Connections;

namespace Lemuria.Server.Providers;

public sealed class PostgresProvider : IDbProvider
{
    public string Key => "postgres";
    public string DisplayName => "PostgreSQL";
    public int DefaultPort => 5432;

    public DbConnection CreateConnection(ResolvedConnection c)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = c.Host,
            Port = c.Port ?? DefaultPort,
            // Npgsql would default to a database named after the user, which usually doesn't exist.
            Database = string.IsNullOrWhiteSpace(c.Database) ? "postgres" : c.Database,
            // Encrypt off: use TLS when the server offers it. On: require it, and validate the
            // certificate unless "Trust server certificate" is ticked (Require skips validation).
            SslMode = !c.Encrypt ? SslMode.Prefer : c.TrustServerCertificate ? SslMode.Require : SslMode.VerifyFull,
            ApplicationName = "Lemuria",
            Timeout = 15,
            IncludeErrorDetail = true,
        };

        switch (c.AuthType)
        {
            case "sql":
                builder.Username = c.Username ?? "";
                builder.Password = c.Password ?? "";
                break;
            default:
                throw new NotSupportedException($"Authentication '{c.AuthType}' is not supported yet.");
        }

        return new NpgsqlConnection(builder.ConnectionString);
    }

    public void ClearPool(ResolvedConnection c)
    {
        using var conn = (NpgsqlConnection)CreateConnection(c);
        NpgsqlConnection.ClearPool(conn);
    }

    // Npgsql resets the session (DISCARD ALL) before a pooled connection is used again, so this does not leak.
    public string? ReadOnlySessionSql => "SET SESSION CHARACTERISTICS AS TRANSACTION READ ONLY";

    public async Task<IReadOnlyList<string>> GetDatabasesAsync(DbConnection open, CancellationToken ct)
    {
        await using var cmd = open.CreateCommand();
        cmd.CommandText = """
            SELECT datname FROM pg_database
            WHERE datallowconn AND NOT datistemplate AND has_database_privilege(datname, 'CONNECT')
            ORDER BY datname = 'postgres', datname
            """;
        var result = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetString(0));
        return result;
    }

    /// <summary>Schemas the explorer hides. Used with alias n for pg_namespace.</summary>
    private const string VisibleSchema = """
        n.nspname NOT IN ('pg_catalog', 'information_schema')
          AND n.nspname NOT LIKE 'pg\_toast%'
          AND n.nspname NOT LIKE 'pg\_temp\_%'
          AND has_schema_privilege(n.oid, 'USAGE')
        """;

    public async Task<SchemaInfo> GetSchemaAsync(DbConnection open, CancellationToken ct)
    {
        // Two result sets (see SchemaReader): foreign keys, then columns.
        // Tables (incl. partitioned + foreign), views and materialized views; partitions themselves are hidden,
        // and so are the FK copies Postgres makes per partition (conparentid <> 0).
        const string foreignKeys = $"""
            SELECT n.nspname, c.relname, con.conname, rn.nspname, rc.relname, a.attname, ra.attname
            FROM pg_constraint con
            JOIN pg_class c ON c.oid = con.conrelid
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_class rc ON rc.oid = con.confrelid
            JOIN pg_namespace rn ON rn.oid = rc.relnamespace
            CROSS JOIN LATERAL unnest(con.conkey, con.confkey) WITH ORDINALITY AS k(col, refcol, ord)
            JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.col
            JOIN pg_attribute ra ON ra.attrelid = con.confrelid AND ra.attnum = k.refcol
            WHERE con.contype = 'f' AND con.conparentid = 0 AND NOT c.relispartition
              AND {VisibleSchema}
            ORDER BY n.nspname, c.relname, con.conname, k.ord
            """;

        const string columns = $"""
            SELECT n.nspname, c.relname, c.relkind::text, a.attname,
                   format_type(a.atttypid, a.atttypmod), NOT a.attnotnull,
                   EXISTS (SELECT 1 FROM pg_index i
                           WHERE i.indrelid = c.oid AND i.indisprimary AND a.attnum = ANY (i.indkey))
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attnum > 0 AND NOT a.attisdropped
            WHERE c.relkind IN ('r', 'p', 'f', 'v', 'm')
              AND NOT c.relispartition
              AND {VisibleSchema}
            ORDER BY n.nspname, c.relname, a.attnum
            """;

        await using var batch = Batch(open, [], foreignKeys, columns);
        await using var reader = await batch.ExecuteReaderAsync(ct);
        return await SchemaReader.ReadAsync(
            reader,
            r => r.GetString(2) is "v" or "m" ? "view" : "table",
            r => new SchemaColumn(r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetBoolean(6)),
            ct);
    }

    public async Task<ObjectDetails> GetObjectDetailsAsync(DbConnection open, string schema, string name, CancellationToken ct)
    {
        // Three result sets: constraints, indexes, triggers. Column lists come back as arrays.
        // DDL comes from the pg_get_*def functions, so it is exact.
        const string rel = "to_regclass(format('%I.%I', $1::text, $2::text))";
        const string addConstraint = "format('ALTER TABLE %I.%I ADD CONSTRAINT %I %s;', $1::text, $2::text, con.conname, pg_get_constraintdef(con.oid, true))";
        const string constraints = $"""
            SELECT con.conname, con.contype::text,
                   ARRAY(SELECT a.attname::text
                         FROM unnest(con.conkey) WITH ORDINALITY AS k(attnum, ord)
                         JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = k.attnum
                         ORDER BY k.ord),
                   pg_get_constraintdef(con.oid, true),
                   {addConstraint}
            FROM pg_constraint con
            WHERE con.conrelid = {rel} AND con.contype IN ('p', 'u', 'f', 'c', 'x')
            ORDER BY array_position(ARRAY['p', 'u', 'f', 'c', 'x'], con.contype::text), con.conname
            """;

        // Indexes behind a primary key, unique or exclusion constraint are recreated through the constraint.
        const string indexes = $"""
            SELECT ic.relname, am.amname, i.indisunique, i.indisprimary,
                   ARRAY(SELECT pg_get_indexdef(i.indexrelid, k, true)
                                || CASE WHEN i.indoption[k - 1] & 1 = 1 THEN ' DESC' ELSE '' END -- bit 0: DESC
                         FROM generate_series(1, i.indnkeyatts) AS k ORDER BY k),
                   con.oid IS NOT NULL,
                   CASE WHEN con.oid IS NULL THEN pg_get_indexdef(i.indexrelid) || ';' ELSE {addConstraint} END
            FROM pg_index i
            JOIN pg_class ic ON ic.oid = i.indexrelid
            JOIN pg_am am ON am.oid = ic.relam
            LEFT JOIN pg_constraint con
                   ON con.conindid = i.indexrelid AND con.conrelid = i.indrelid AND con.contype IN ('p', 'u', 'x')
            WHERE i.indrelid = {rel}
            ORDER BY i.indisprimary DESC, ic.relname
            """;

        // The trigger function comes first: the trigger can't be created without it.
        const string triggers = $"""
            SELECT t.tgname, t.tgtype::int, t.tgenabled <> 'D',
                   rtrim(pg_get_functiondef(t.tgfoid), E'\n') || E';\n\n' || pg_get_triggerdef(t.oid, true) || ';'
                   || CASE WHEN t.tgenabled = 'D'
                           THEN format(E'\nALTER TABLE %I.%I DISABLE TRIGGER %I;', $1::text, $2::text, t.tgname)
                           ELSE '' END
            FROM pg_trigger t
            WHERE t.tgrelid = {rel} AND NOT t.tgisinternal
            ORDER BY t.tgname
            """;

        await using var batch = Batch(open, [schema, name], constraints, indexes, triggers);
        // pg_get_*def leave out the schema of names on the search_path. An empty path makes the DDL fully
        // qualified, so it also works elsewhere. Transaction-local: the batch is one implicit transaction.
        batch.BatchCommands.Insert(0, new NpgsqlBatchCommand("SELECT set_config('search_path', 'pg_catalog', true)"));
        await using var reader = await batch.ExecuteReaderAsync(ct);
        await reader.NextResultAsync(ct);

        var constraintList = new List<TableConstraint>();
        while (await reader.ReadAsync(ct))
        {
            var type = reader.GetString(1) switch
            {
                "p" => "primary",
                "u" => "unique",
                "f" => "foreign",
                "c" => "check",
                _ => "exclude",
            };
            var definition = type is "check" or "exclude" ? reader.GetString(3) : null;
            constraintList.Add(new TableConstraint(reader.GetString(0), type, reader.GetFieldValue<string[]>(2), definition, reader.GetString(4)));
        }

        await reader.NextResultAsync(ct);
        var indexList = new List<TableIndex>();
        while (await reader.ReadAsync(ct))
            indexList.Add(new TableIndex(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3),
                reader.GetBoolean(5), reader.GetFieldValue<string[]>(4), reader.GetString(6)));

        await reader.NextResultAsync(ct);
        var triggerList = new List<TableTrigger>();
        while (await reader.ReadAsync(ct))
        {
            // tgtype bits (pg_trigger.h): 2 BEFORE, 4 INSERT, 8 DELETE, 16 UPDATE, 32 TRUNCATE, 64 INSTEAD OF.
            var bits = reader.GetInt32(1);
            var timing = (bits & 64) != 0 ? "INSTEAD OF" : (bits & 2) != 0 ? "BEFORE" : "AFTER";
            List<string> events = [];
            if ((bits & 4) != 0) events.Add("INSERT");
            if ((bits & 16) != 0) events.Add("UPDATE");
            if ((bits & 8) != 0) events.Add("DELETE");
            if ((bits & 32) != 0) events.Add("TRUNCATE");
            triggerList.Add(new TableTrigger(reader.GetString(0), timing, events, reader.GetBoolean(2), reader.GetString(3)));
        }

        return new ObjectDetails(constraintList, indexList, triggerList);
    }

    /// <summary>
    /// One round trip, one result set per statement. A batch, not a multi-statement command: SQL rewriting is off
    /// (see the csproj), so a command takes one statement and positional $1, $2 parameters only.
    /// </summary>
    private static NpgsqlBatch Batch(DbConnection open, string[] parameters, params string[] statements)
    {
        var batch = new NpgsqlBatch((NpgsqlConnection)open);
        foreach (var sql in statements)
        {
            var command = new NpgsqlBatchCommand(sql);
            foreach (var value in parameters) command.Parameters.Add(new NpgsqlParameter { Value = value });
            batch.BatchCommands.Add(command);
        }
        return batch;
    }

    /// <summary>
    /// Run statements one at a time (autocommit, like psql) rather than as one Npgsql multi-statement
    /// command, which would wrap them in an implicit transaction (breaking CREATE DATABASE, VACUUM, ...)
    /// and wouldn't tell us which statement an error position belongs to.
    /// </summary>
    public IReadOnlyList<SqlBatch> SplitBatches(string sql) => PostgresScript.Split(sql);

    public void OnMessage(DbConnection connection, Action<string> onMessage)
    {
        if (connection is NpgsqlConnection npg)
            npg.Notice += (_, e) => onMessage(e.Notice.MessageText);
    }

    public QueryError? TryMapError(Exception ex, SqlBatch batch)
    {
        if (ex is not PostgresException pg) return null;

        var message = $"{pg.SqlState}: {pg.MessageText}";
        if (!string.IsNullOrEmpty(pg.Detail)) message += $"\nDetail: {pg.Detail}";
        if (!string.IsNullOrEmpty(pg.Hint)) message += $"\nHint: {pg.Hint}";
        if (!string.IsNullOrEmpty(pg.Where)) message += $"\nWhere: {pg.Where}";

        return new QueryError(message, ErrorLine(pg, batch), null);
    }

    /// <summary>Postgres reports a 1-based character position within the statement; turn it into an editor line.</summary>
    private static int ErrorLine(PostgresException pg, SqlBatch batch) =>
        batch.StartLine + batch.Sql.AsSpan(0, Math.Clamp(pg.Position - 1, 0, batch.Sql.Length)).Count('\n');

    public object ReadValue(DbDataReader reader, int ordinal)
    {
        try
        {
            var value = reader.GetValue(ordinal);
            // interval maps to TimeSpan (as does time), so check the type name only for TimeSpans.
            return value is TimeSpan && reader.GetDataTypeName(ordinal) == "interval"
                ? FormatInterval(reader.GetFieldValue<NpgsqlInterval>(ordinal))
                : value;
        }
        catch (Exception ex) when (ex is InvalidCastException or OverflowException)
        {
            var type = reader.GetDataTypeName(ordinal);
            if (type == "interval") return FormatInterval(reader.GetFieldValue<NpgsqlInterval>(ordinal));    // has months
            if (type.StartsWith("numeric", StringComparison.Ordinal))                                          // NaN, ±Infinity, beyond decimal
            {
                using var stream = reader.GetStream(ordinal);
                return DecodeNumeric(stream);
            }
            throw;
        }
    }

    /// <summary>Postgres-style interval text, e.g. "1 year 2 mons 3 days -04:05:06.5".</summary>
    private static string FormatInterval(NpgsqlInterval iv)
    {
        int years = iv.Months / 12, months = iv.Months % 12;
        var parts = new List<string>(4);
        if (years != 0) parts.Add(years == 1 ? "1 year" : $"{years} years");
        if (months != 0) parts.Add(months == 1 ? "1 mon" : $"{months} mons");
        if (iv.Days != 0) parts.Add(iv.Days == 1 ? "1 day" : $"{iv.Days} days");

        if (iv.Time != 0 || parts.Count == 0)
        {
            var sign = iv.Time < 0 ? "-" : years < 0 || months < 0 || iv.Days < 0 ? "+" : "";
            var micros = Math.Abs(iv.Time);
            var seconds = micros / 1_000_000;
            var time = $"{sign}{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
            if (micros % 1_000_000 != 0) time += "." + (micros % 1_000_000).ToString("000000").TrimEnd('0');
            parts.Add(time);
        }
        return string.Join(' ', parts);
    }

    /// <summary>
    /// Decode numeric's binary wire format (ndigits, weight, sign, dscale, then base-10000 digits) to exact text.
    /// Used only for values System.Decimal can't hold.
    /// </summary>
    private static string DecodeNumeric(Stream stream)
    {
        var buffer = new byte[stream.Length];
        stream.ReadExactly(buffer);
        int Int16At(int offset) => (short)BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(offset));

        var ndigits = Int16At(0);
        var weight = Int16At(2);
        var sign = (ushort)Int16At(4);
        var dscale = Int16At(6);
        switch (sign)
        {
            case 0xC000: return "NaN";
            case 0xD000: return "Infinity";
            case 0xF000: return "-Infinity";
        }
        int Digit(int k) => k >= 0 && k < ndigits ? Int16At(8 + 2 * k) : 0;

        var sb = new StringBuilder();
        if (sign == 0x4000) sb.Append('-');
        if (weight < 0) sb.Append('0');
        for (var k = 0; k <= weight; k++)
            sb.Append(k == 0 ? Digit(k).ToString() : Digit(k).ToString("0000"));

        if (dscale > 0)
        {
            var fraction = new StringBuilder();
            for (var k = weight + 1; fraction.Length < dscale; k++) fraction.Append(Digit(k).ToString("0000"));
            sb.Append('.').Append(fraction, 0, dscale);
        }
        return sb.ToString();
    }
}
