using System.Collections.Concurrent;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Lemuria.Server.Auth;
using Lemuria.Server.Connections;

namespace Lemuria.Server.Providers;

public sealed partial class SqlServerProvider(EntraTokenService entra) : IDbProvider
{
    public string Key => "sqlserver";
    public string DisplayName => "SQL Server";
    public int DefaultPort => 1433;

    public DbConnection CreateConnection(ResolvedConnection c)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = c.Port is { } port && port != DefaultPort ? $"{c.Host},{port}" : c.Host,
            Encrypt = c.Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = c.TrustServerCertificate,
            ApplicationName = "Lemuria",
            ConnectTimeout = 15,
        };
        if (!string.IsNullOrWhiteSpace(c.Database)) builder.InitialCatalog = c.Database;

        switch (c.AuthType)
        {
            case AuthTypes.Sql:
                builder.UserID = c.Username ?? "";
                builder.Password = c.Password ?? "";
                return new SqlConnection(builder.ConnectionString);
            case AuthTypes.Entra or AuthTypes.EntraServicePrincipal:
                // A failed open must not block the pool: after a sign-in the next open has to try again at once.
                builder.PoolBlockingPeriod = PoolBlockingPeriod.NeverBlock;
                return new SqlConnection(builder.ConnectionString) { AccessTokenCallback = TokenCallback(c) };
            default:
                throw new NotSupportedException($"Authentication '{c.AuthType}' is not supported yet.");
        }
    }

    public void ClearPool(ResolvedConnection c)
    {
        using var conn = (SqlConnection)CreateConnection(c);
        SqlConnection.ClearPool(conn);
    }

    public Exception? MapOpenError(ResolvedConnection c, Exception ex) =>
        AuthTypes.IsEntra(c.AuthType) ? entra.TakeFailure(c) : null;

    private readonly ConcurrentDictionary<string, Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>>> _callbacks = new();

    /// <summary>One callback per identity: SqlClient keys its connection pool on the callback instance.</summary>
    private Func<SqlAuthenticationParameters, CancellationToken, Task<SqlAuthenticationToken>> TokenCallback(ResolvedConnection c) =>
        _callbacks.GetOrAdd(
            $"{c.AuthType}|{c.Username}|{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(c.Password ?? "")))}",
            _ => async (p, ct) =>
            {
                var (token, expiresOn) = await entra.GetTokenAsync(c, p.Resource, p.Authority, ct);
                return new SqlAuthenticationToken(token, expiresOn);
            });

    public string? CatalogDatabase => "master";

    public async Task<IReadOnlyList<string>> GetDatabasesAsync(DbConnection open, CancellationToken ct)
    {
        await using var cmd = open.CreateCommand();
        // Azure SQL Database: no cross-database access, so HAS_DBACCESS is 0 for everything but the current
        // database, and sys.databases lists every database only when connected to master. Outside master
        // (login can't reach it, e.g. a contained user) the current database is all we can offer.
        cmd.CommandText = """
            IF CAST(SERVERPROPERTY('EngineEdition') AS int) = 5
                SELECT name FROM sys.databases
                WHERE DB_NAME() = 'master' OR name = DB_NAME()
                ORDER BY CASE WHEN name = 'master' THEN 1 ELSE 0 END, name
            ELSE
                SELECT name FROM sys.databases
                WHERE HAS_DBACCESS(name) = 1
                ORDER BY CASE WHEN database_id <= 4 THEN 1 ELSE 0 END, name
            """;
        var result = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetString(0));
        return result;
    }

    public async Task<SchemaInfo> GetSchemaAsync(DbConnection open, CancellationToken ct)
    {
        // Two result sets (see SchemaReader): foreign keys, then columns.
        const string sql = """
            SELECT s.name, o.name, fk.name, rs.name, ro.name, pc.name, rc.name
            FROM sys.foreign_keys fk
            JOIN sys.objects o ON o.object_id = fk.parent_object_id
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.objects ro ON ro.object_id = fk.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id = ro.schema_id
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE o.is_ms_shipped = 0
            ORDER BY s.name, o.name, fk.name, fkc.constraint_column_id;

            SELECT s.name, o.name, o.type, c.name, t.name, c.max_length, c.precision, c.scale, c.is_nullable,
                   CAST(CASE WHEN pk.column_id IS NULL THEN 0 ELSE 1 END AS bit)
            FROM sys.objects o
            JOIN sys.schemas s ON s.schema_id = o.schema_id
            JOIN sys.columns c ON c.object_id = o.object_id
            JOIN sys.types t ON t.user_type_id = c.user_type_id
            LEFT JOIN (
                SELECT ic.object_id, ic.column_id
                FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                WHERE i.is_primary_key = 1
            ) pk ON pk.object_id = c.object_id AND pk.column_id = c.column_id
            WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0
            ORDER BY s.name, o.name, c.column_id;
            """;

        await using var cmd = open.CreateCommand();
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await SchemaReader.ReadAsync(
            reader,
            r => r.GetString(2).Trim() == "V" ? "view" : "table",
            r => new SchemaColumn(
                r.GetString(3),
                FormatType(r.GetString(4), r.GetInt16(5), r.GetByte(6), r.GetByte(7)),
                r.GetBoolean(8),
                r.GetBoolean(9)),
            ct);
    }

    public async Task<ObjectDetails> GetObjectDetailsAsync(DbConnection open, string schema, string name, CancellationToken ct)
    {
        // SQL Server has no built-in DDL for keys and indexes (only OBJECT_DEFINITION for modules and
        // check/default expressions), so we build it from sys.*. Core options only: no filegroups,
        // partitioning, compression or fill factor.
        // Result sets, all one row per column where it applies: key constraints, check, default,
        // foreign keys, indexes (key + included columns), triggers.
        const string sql = """
            DECLARE @id int = OBJECT_ID(QUOTENAME(@schema) + '.' + QUOTENAME(@name));

            SELECT kc.name, kc.type, c.name, ic.is_descending_key, i.type_desc
            FROM sys.key_constraints kc
            JOIN sys.indexes i ON i.object_id = kc.parent_object_id AND i.index_id = kc.unique_index_id
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE kc.parent_object_id = @id
            ORDER BY CASE kc.type WHEN 'PK' THEN 0 ELSE 1 END, kc.name, ic.key_ordinal;

            SELECT cc.name, c.name, cc.definition, cc.is_disabled
            FROM sys.check_constraints cc
            LEFT JOIN sys.columns c ON c.object_id = cc.parent_object_id AND c.column_id = cc.parent_column_id
            WHERE cc.parent_object_id = @id
            ORDER BY cc.name;

            SELECT dc.name, c.name, dc.definition
            FROM sys.default_constraints dc
            JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
            WHERE dc.parent_object_id = @id
            ORDER BY dc.name;

            SELECT fk.name, pc.name, rs.name, ro.name, rc.name,
                   fk.delete_referential_action_desc, fk.update_referential_action_desc, fk.is_disabled
            FROM sys.foreign_keys fk
            JOIN sys.objects ro ON ro.object_id = fk.referenced_object_id
            JOIN sys.schemas rs ON rs.schema_id = ro.schema_id
            JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
            JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
            JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
            WHERE fk.parent_object_id = @id
            ORDER BY fk.name, fkc.constraint_column_id;

            SELECT i.name, i.type, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint,
                   i.filter_definition, c.name, ic.is_descending_key, ic.is_included_column
            FROM sys.indexes i
            JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = @id AND i.type > 0
            ORDER BY i.is_primary_key DESC, i.name, ic.is_included_column, ic.key_ordinal, ic.index_column_id;

            SELECT tr.name, tr.is_instead_of_trigger, tr.is_disabled,
                   CAST(OBJECTPROPERTY(tr.object_id, 'ExecIsInsertTrigger') AS bit),
                   CAST(OBJECTPROPERTY(tr.object_id, 'ExecIsUpdateTrigger') AS bit),
                   CAST(OBJECTPROPERTY(tr.object_id, 'ExecIsDeleteTrigger') AS bit),
                   OBJECT_DEFINITION(tr.object_id)
            FROM sys.triggers tr
            WHERE tr.parent_id = @id
            ORDER BY tr.name;
            """;

        await using var cmd = (SqlCommand)open.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.Add("@schema", System.Data.SqlDbType.NVarChar, 128).Value = schema;
        cmd.Parameters.Add("@name", System.Data.SqlDbType.NVarChar, 128).Value = name;
        await using var reader = await cmd.ExecuteReaderAsync(ct);

        var table = $"{Quote(schema)}.{Quote(name)}";
        var alter = $"ALTER TABLE {table}";
        var constraints = new List<TableConstraint>();

        // Key constraints (primary, unique).
        var keyRows = await ReadGroupsAsync(reader, ct);
        foreach (var (cname, rows) in keyRows)
        {
            var isPk = rows[0].GetString(1).Trim() == "PK";
            var cols = rows.Select(r => r.GetString(2)).ToList();
            var keyList = string.Join(", ", rows.Select(r => Quote(r.GetString(2)) + (r.GetBoolean(3) ? " DESC" : " ASC")));
            var ddl = $"{alter} ADD CONSTRAINT {Quote(cname)} {(isPk ? "PRIMARY KEY" : "UNIQUE")} {rows[0].GetString(4)} ({keyList});";
            constraints.Add(new TableConstraint(cname, isPk ? "primary" : "unique", cols, null, ddl));
        }

        // Check constraints.
        await reader.NextResultAsync(ct);
        var checks = new List<TableConstraint>();
        while (await reader.ReadAsync(ct))
        {
            var cname = reader.GetString(0);
            var definition = reader.GetString(2);
            var ddl = $"{alter} ADD CONSTRAINT {Quote(cname)} CHECK {definition};";
            if (reader.GetBoolean(3)) ddl += $"\n{alter} NOCHECK CONSTRAINT {Quote(cname)};";
            checks.Add(new TableConstraint(cname, "check", reader.IsDBNull(1) ? [] : [reader.GetString(1)], definition, ddl));
        }

        // Default constraints.
        await reader.NextResultAsync(ct);
        var defaults = new List<TableConstraint>();
        while (await reader.ReadAsync(ct))
        {
            var (cname, col, definition) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
            defaults.Add(new TableConstraint(cname, "default", [col], definition,
                $"{alter} ADD CONSTRAINT {Quote(cname)} DEFAULT {definition} FOR {Quote(col)};"));
        }

        // Foreign keys.
        await reader.NextResultAsync(ct);
        foreach (var (cname, rows) in await ReadGroupsAsync(reader, ct))
        {
            var first = rows[0];
            var cols = rows.Select(r => r.GetString(1)).ToList();
            var ddl = new StringBuilder()
                .Append($"{alter} ADD CONSTRAINT {Quote(cname)} FOREIGN KEY ({string.Join(", ", cols.Select(Quote))})")
                .Append($"\n    REFERENCES {Quote(first.GetString(2))}.{Quote(first.GetString(3))} ({string.Join(", ", rows.Select(r => Quote(r.GetString(4))))})");
            if (ReferentialAction(first.GetString(5)) is { } onDelete) ddl.Append($"\n    ON DELETE {onDelete}");
            if (ReferentialAction(first.GetString(6)) is { } onUpdate) ddl.Append($"\n    ON UPDATE {onUpdate}");
            ddl.Append(';');
            if (first.GetBoolean(7)) ddl.Append($"\n{alter} NOCHECK CONSTRAINT {Quote(cname)};");
            constraints.Add(new TableConstraint(cname, "foreign", cols, null, ddl.ToString()));
        }
        constraints.AddRange(checks);
        constraints.AddRange(defaults);

        // Indexes. Constraint-backed ones are recreated through their constraint.
        await reader.NextResultAsync(ct);
        var indexes = new List<TableIndex>();
        foreach (var (iname, rows) in await ReadGroupsAsync(reader, ct))
        {
            var first = rows[0];
            var type = first.GetByte(1);
            var kind = first.GetString(2).ToLowerInvariant().Replace('_', ' ');
            bool isUnique = first.GetBoolean(3), isPk = first.GetBoolean(4), isConstraint = isPk || first.GetBoolean(5);
            var keys = rows.Where(r => !r.GetBoolean(9)).ToList();
            var included = rows.Where(r => r.GetBoolean(9)).Select(r => Quote(r.GetString(7))).ToList();

            string ddl;
            if (isConstraint)
                ddl = constraints.First(c => c.Name == iname).Ddl;
            else if (type is 1 or 2)
            {
                ddl = $"CREATE {(isUnique ? "UNIQUE " : "")}{kind.ToUpperInvariant()} INDEX {Quote(iname)} ON {table}"
                    + $"\n    ({string.Join(", ", keys.Select(r => Quote(r.GetString(7)) + (r.GetBoolean(8) ? " DESC" : " ASC")))})";
                if (included.Count > 0) ddl += $"\n    INCLUDE ({string.Join(", ", included)})";
                if (!first.IsDBNull(6)) ddl += $"\n    WHERE {first.GetString(6)}";
                ddl += ";";
            }
            else if (type == 5)
                ddl = $"CREATE CLUSTERED COLUMNSTORE INDEX {Quote(iname)} ON {table};";
            else if (type == 6)
                ddl = $"CREATE NONCLUSTERED COLUMNSTORE INDEX {Quote(iname)} ON {table} ({string.Join(", ", rows.Select(r => Quote(r.GetString(7))))});";
            else
                ddl = $"-- Lemuria does not generate DDL for {kind} indexes yet.";

            var columns = (type is 5 or 6 ? rows : keys).Select(r => r.GetString(7) + (r.GetBoolean(8) ? " DESC" : "")).ToList();
            indexes.Add(new TableIndex(iname, kind, isUnique, isPk, isConstraint, columns, ddl));
        }

        // Triggers. OBJECT_DEFINITION is null for WITH ENCRYPTION triggers (or without VIEW DEFINITION).
        await reader.NextResultAsync(ct);
        var triggers = new List<TableTrigger>();
        while (await reader.ReadAsync(ct))
        {
            List<string> events = [];
            if (reader.GetBoolean(3)) events.Add("INSERT");
            if (reader.GetBoolean(4)) events.Add("UPDATE");
            if (reader.GetBoolean(5)) events.Add("DELETE");
            var tname = reader.GetString(0);
            var ddl = reader.IsDBNull(6)
                ? $"-- The definition of trigger {Quote(tname)} is encrypted or not visible to you."
                : reader.GetString(6).Trim();
            if (reader.GetBoolean(2)) ddl += $"\nGO\nDISABLE TRIGGER {Quote(schema)}.{Quote(tname)} ON {table};";
            triggers.Add(new TableTrigger(tname, reader.GetBoolean(1) ? "INSTEAD OF" : "AFTER", events, !reader.GetBoolean(2), ddl));
        }

        return new ObjectDetails(constraints, indexes, triggers);
    }

    private static string Quote(string name) => $"[{name.Replace("]", "]]")}]";

    private static string? ReferentialAction(string desc) => desc switch
    {
        "CASCADE" => "CASCADE",
        "SET_NULL" => "SET NULL",
        "SET_DEFAULT" => "SET DEFAULT",
        _ => null, // NO_ACTION is the default
    };

    /// <summary>One buffered row, so grouped rows can be read after the reader has moved on.</summary>
    private readonly record struct Row(object[] Values)
    {
        public string GetString(int i) => (string)Values[i];
        public bool GetBoolean(int i) => (bool)Values[i];
        public byte GetByte(int i) => (byte)Values[i];
        public bool IsDBNull(int i) => Values[i] is DBNull;
    }

    /// <summary>Read the current result set into groups of consecutive rows sharing column 0 (the object name).</summary>
    private static async Task<List<(string Name, List<Row> Rows)>> ReadGroupsAsync(DbDataReader reader, CancellationToken ct)
    {
        var groups = new List<(string Name, List<Row> Rows)>();
        while (await reader.ReadAsync(ct))
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            var name = (string)values[0];
            if (groups.Count == 0 || groups[^1].Name != name) groups.Add((name, []));
            groups[^1].Rows.Add(new Row(values));
        }
        return groups;
    }

    private static string FormatType(string type, short maxLength, byte precision, byte scale) => type switch
    {
        "varchar" or "char" or "varbinary" or "binary" => $"{type}({(maxLength == -1 ? "max" : maxLength)})",
        "nvarchar" or "nchar" => $"{type}({(maxLength == -1 ? "max" : maxLength / 2)})",
        "decimal" or "numeric" => $"{type}({precision},{scale})",
        "datetime2" or "time" or "datetimeoffset" => $"{type}({scale})",
        _ => type,
    };

    [GeneratedRegex(@"^\s*GO(?:\s+(\d+))?\s*(?:--.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex GoLine();

    public IReadOnlyList<SqlBatch> SplitBatches(string sql)
    {
        var batches = new List<SqlBatch>();
        var current = new StringBuilder();
        var startLine = 1;
        var lines = sql.Replace("\r\n", "\n").Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var match = GoLine().Match(lines[i]);
            if (match.Success)
            {
                var repeat = match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 1;
                if (current.ToString().Trim().Length > 0)
                    for (var r = 0; r < repeat; r++) batches.Add(new SqlBatch(current.ToString(), startLine));
                current.Clear();
                startLine = i + 2;
                continue;
            }
            current.Append(lines[i]).Append('\n');
        }

        if (current.ToString().Trim().Length > 0) batches.Add(new SqlBatch(current.ToString(), startLine));
        return batches;
    }

    public void OnMessage(DbConnection connection, Action<string> onMessage)
    {
        if (connection is SqlConnection sql)
            sql.InfoMessage += (_, e) =>
            {
                foreach (SqlError err in e.Errors) onMessage(err.Message);
            };
    }

    public QueryError? TryMapError(Exception ex, SqlBatch batch) => ex is SqlException sqlEx
        ? new QueryError(sqlEx.Message, batch.StartLine + Math.Max(sqlEx.LineNumber, 1) - 1, sqlEx.Number)
        : null;
}
