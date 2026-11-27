using System.Data.Common;

namespace Lemuria.Server.Providers;

/// <summary>
/// Engine-neutral grouping of the flat rows the providers' schema queries return.
/// The command must return two result sets, in this order:
/// <list type="number">
/// <item>Foreign keys, one row per column pair: schema, table, fk name, ref schema, ref table, column, ref column.
/// Ordered by schema, table, fk name, column position.</item>
/// <item>Columns: schema, object, then whatever <c>readType</c> and <c>readColumn</c> read. Ordered by schema, object, position.</item>
/// </list>
/// </summary>
internal static class SchemaReader
{
    public static async Task<SchemaInfo> ReadAsync(
        DbDataReader reader,
        Func<DbDataReader, string> readType,
        Func<DbDataReader, SchemaColumn> readColumn,
        CancellationToken ct)
    {
        var foreignKeys = await ReadForeignKeysAsync(reader, ct);
        await reader.NextResultAsync(ct);

        var schemas = new List<SchemaNode>();
        string? curSchema = null, curObject = null, curType = null;
        List<SchemaObject>? objects = null;
        List<SchemaColumn>? columns = null;

        void FlushObject()
        {
            if (curObject is null) return;
            var fks = foreignKeys.TryGetValue((curSchema!, curObject), out var list) ? list : [];
            objects!.Add(new SchemaObject(curObject, curType!, columns!, fks));
            curObject = null;
        }

        while (await reader.ReadAsync(ct))
        {
            var schema = reader.GetString(0);
            var obj = reader.GetString(1);
            if (schema != curSchema)
            {
                FlushObject();
                curSchema = schema;
                objects = [];
                schemas.Add(new SchemaNode(schema, objects));
            }
            if (obj != curObject)
            {
                FlushObject();
                curObject = obj;
                curType = readType(reader);
                columns = [];
            }
            columns!.Add(readColumn(reader));
        }
        FlushObject();
        return new SchemaInfo(schemas);
    }

    private static async Task<Dictionary<(string Schema, string Table), List<ForeignKey>>> ReadForeignKeysAsync(
        DbDataReader reader, CancellationToken ct)
    {
        var result = new Dictionary<(string, string), List<ForeignKey>>();
        (string Schema, string Table, string Name)? cur = null;
        string refSchema = "", refTable = "";
        List<string> cols = [], refCols = [];

        void Flush()
        {
            if (cur is not { } c) return;
            if (!result.TryGetValue((c.Schema, c.Table), out var list)) result[(c.Schema, c.Table)] = list = [];
            list.Add(new ForeignKey(c.Name, cols, refSchema, refTable, refCols));
        }

        while (await reader.ReadAsync(ct))
        {
            var key = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
            if (key != cur)
            {
                Flush();
                cur = key;
                refSchema = reader.GetString(3);
                refTable = reader.GetString(4);
                cols = [];
                refCols = [];
            }
            cols.Add(reader.GetString(5));
            refCols.Add(reader.GetString(6));
        }
        Flush();
        return result;
    }
}
