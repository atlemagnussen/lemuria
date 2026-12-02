using System.Data.Common;
using Lemuria.Server.Connections;

namespace Lemuria.Server.Providers;

/// <summary>
/// Everything engine-specific lives behind this interface. Query execution itself is generic
/// ADO.NET (see QueryService), so adding Postgres means: implement this with Npgsql and register it.
/// </summary>
public interface IDbProvider
{
    /// <summary>Key stored on the connection profile, e.g. "sqlserver".</summary>
    string Key { get; }
    string DisplayName { get; }
    int DefaultPort { get; }

    DbConnection CreateConnection(ResolvedConnection connection);

    /// <summary>
    /// Database to connect to when listing databases (SQL Server: "master", which on Azure SQL is the only
    /// place sys.databases shows them all). Null = the profile's database is fine.
    /// </summary>
    string? CatalogDatabase => null;

    /// <summary>Close the idle pooled sessions for this connection string (Disconnect).</summary>
    void ClearPool(ResolvedConnection connection);

    /// <summary>
    /// SQL that makes the session read-only, enforced by the server. Run before a read-only query, on top of
    /// WriteGuard. The pool resets the session when the connection is returned. Null = the engine has none.
    /// </summary>
    string? ReadOnlySessionSql => null;

    Task<IReadOnlyList<string>> GetDatabasesAsync(DbConnection open, CancellationToken ct);

    /// <summary>All tables/views with columns and outgoing foreign keys. Loaded once per database (tree + autocomplete).</summary>
    Task<SchemaInfo> GetSchemaAsync(DbConnection open, CancellationToken ct);

    /// <summary>Per-table extras the tree loads on expand: constraints (incl. FKs), indexes, triggers, each with its DDL.</summary>
    Task<ObjectDetails> GetObjectDetailsAsync(DbConnection open, string schema, string name, CancellationToken ct);

    /// <summary>Split a script into batches (e.g. on GO for SQL Server). Each batch knows its starting line.</summary>
    IReadOnlyList<SqlBatch> SplitBatches(string sql);

    /// <summary>Wire up server messages (PRINT, RAISERROR low severity, NOTICE, ...).</summary>
    void OnMessage(DbConnection connection, Action<string> onMessage);

    /// <summary>
    /// The real cause of a failed open, when the driver hides it (e.g. an Entra sign-in that is needed).
    /// Null = rethrow the driver's exception.
    /// </summary>
    Exception? MapOpenError(ResolvedConnection connection, Exception ex) => null;

    /// <summary>Extract a friendly error (with line number when available) from a provider exception.</summary>
    QueryError? TryMapError(Exception ex, SqlBatch batch);

    /// <summary>Read one non-null cell. Override for engine types that GetValue can't represent.</summary>
    object ReadValue(DbDataReader reader, int ordinal) => reader.GetValue(ordinal);
}

public sealed record SqlBatch(string Sql, int StartLine);

public sealed record SchemaInfo(IReadOnlyList<SchemaNode> Schemas);

public sealed record SchemaNode(string Name, IReadOnlyList<SchemaObject> Objects);

/// <summary>Type: "table" | "view".</summary>
public sealed record SchemaObject(string Name, string Type, IReadOnlyList<SchemaColumn> Columns, IReadOnlyList<ForeignKey> ForeignKeys);

public sealed record SchemaColumn(string Name, string DataType, bool Nullable, bool IsPrimaryKey);

/// <summary>Columns and RefColumns pair up by position.</summary>
public sealed record ForeignKey(string Name, IReadOnlyList<string> Columns, string RefSchema, string RefTable, IReadOnlyList<string> RefColumns);

public sealed record ObjectDetails(IReadOnlyList<TableConstraint> Constraints, IReadOnlyList<TableIndex> Indexes, IReadOnlyList<TableTrigger> Triggers);

// Ddl on the records below: a script that recreates the object, shown by "Show definition". Never run by the server.

/// <summary>
/// Type: "primary" | "unique" | "foreign" | "check" | "default" | "exclude".
/// Definition is the short form for check/default/exclude (the expression), shown as a tooltip.
/// </summary>
public sealed record TableConstraint(string Name, string Type, IReadOnlyList<string> Columns, string? Definition, string Ddl);

/// <summary>
/// Kind is the engine's index type, e.g. "clustered", "nonclustered", "btree", "gin".
/// IsConstraint: the index backs a primary key or unique constraint (drop the constraint, not the index).
/// </summary>
public sealed record TableIndex(string Name, string Kind, bool IsUnique, bool IsPrimaryKey, bool IsConstraint, IReadOnlyList<string> Columns, string Ddl);

/// <summary>Timing: "BEFORE" | "AFTER" | "INSTEAD OF". Events: "INSERT", "UPDATE", "DELETE", "TRUNCATE".</summary>
public sealed record TableTrigger(string Name, string Timing, IReadOnlyList<string> Events, bool Enabled, string Ddl);

public sealed record QueryError(string Message, int? Line, int? Number);

public sealed class ProviderRegistry(IEnumerable<IDbProvider> providers)
{
    private readonly Dictionary<string, IDbProvider> _byKey =
        providers.ToDictionary(p => p.Key, StringComparer.OrdinalIgnoreCase);

    public IEnumerable<IDbProvider> All => _byKey.Values;

    public IDbProvider Get(string key) =>
        _byKey.TryGetValue(key, out var p) ? p : throw new NotSupportedException($"Unknown provider '{key}'.");
}
