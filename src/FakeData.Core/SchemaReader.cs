using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Microsoft.Data.SqlClient;

namespace FakeData.Core
{
    /// <summary>Reads every user table's shape from the catalog views. Works on SQL Server 2016+ and Azure SQL.</summary>
    public static class SchemaReader
    {
        public static DatabaseModel Read(SqlConnection connection)
        {
            var db = new DatabaseModel { Server = connection.DataSource, Database = connection.Database };
            var byId = new Dictionary<int, TableModel>();

            Each(connection, @"
SELECT t.object_id, s.name, t.name, t.temporal_type, t.is_external,
       (SELECT SUM(p.rows) FROM sys.partitions p WHERE p.object_id = t.object_id AND p.index_id IN (0,1)),
       CASE WHEN EXISTS (SELECT 1 FROM sys.triggers tr WHERE tr.parent_id = t.object_id AND tr.is_disabled = 0) THEN 1 ELSE 0 END
FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
WHERE t.is_ms_shipped = 0
ORDER BY s.name, t.name", r =>
            {
                var t = new TableModel
                {
                    ObjectId = r.GetInt32(0),
                    Schema = r.GetString(1),
                    Name = r.GetString(2),
                    IsTemporal = Convert.ToInt32(r[3]) == 2,
                    RowCount = r.IsDBNull(5) ? 0 : Convert.ToInt64(r[5]),
                    HasTriggers = r.GetInt32(6) == 1
                };
                if (Convert.ToInt32(r[3]) == 1) t.UnsupportedReason = "it is the history table of a temporal table";
                else if (r.GetBoolean(4)) t.UnsupportedReason = "it is an external table";
                byId[t.ObjectId] = t;
                db.Tables.Add(t);
            });

            var columns = new Dictionary<long, ColumnModel>();
            Each(connection, @"
SELECT c.object_id, c.column_id, c.name,
       CASE WHEN ty.is_user_defined = 1 AND ty.is_assembly_type = 0 THEN TYPE_NAME(c.system_type_id) ELSE ty.name END,
       c.max_length, c.precision, c.scale, c.is_nullable, c.is_identity,
       CASE WHEN c.is_computed = 1 OR c.generated_always_type <> 0 OR c.is_hidden = 1 OR c.is_column_set = 1 THEN 1 ELSE 0 END,
       dc.definition, c.encryption_type, c.xml_collection_id
FROM sys.columns c
JOIN sys.tables t ON t.object_id = c.object_id
JOIN sys.types ty ON ty.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints dc ON dc.object_id = c.default_object_id
ORDER BY c.object_id, c.column_id", r =>
            {
                if (!byId.TryGetValue(r.GetInt32(0), out var t)) return;
                var type = r.IsDBNull(3) ? "unknown" : r.GetString(3).ToLowerInvariant();
                if (type == "sysname") type = "nvarchar";
                int length = r.GetInt16(4);
                if ((type == "nchar" || type == "nvarchar") && length > 0) length /= 2;
                if (type == "text" || type == "ntext" || type == "image" || type == "xml" || type == "json") length = -1;
                if (type == "sql_variant") length = 100;
                var c = new ColumnModel
                {
                    Ordinal = r.GetInt32(1),
                    Name = r.GetString(2),
                    // XML bound to a schema only accepts documents that match it.
                    SqlType = !r.IsDBNull(11) ? "encrypted " + type : type == "xml" && r.GetInt32(12) != 0 ? "xml with a schema" : type,
                    MaxLength = length,
                    Precision = r.GetByte(5),
                    Scale = r.GetByte(6),
                    IsNullable = r.GetBoolean(7),
                    IsIdentity = r.GetBoolean(8),
                    IsComputed = r.GetInt32(9) == 1 || type == "timestamp" || type == "rowversion",
                    DefaultDefinition = r.IsDBNull(10) ? null : r.GetString(10)
                };
                t.Columns.Add(c);
                columns[Key(t.ObjectId, c.Ordinal)] = c;
            });

            var foreignKeys = new Dictionary<int, ForeignKey>();
            Each(connection, @"
SELECT fk.object_id, fk.name, fk.parent_object_id, fk.referenced_object_id, fc.parent_column_id, fc.referenced_column_id
FROM sys.foreign_keys fk JOIN sys.foreign_key_columns fc ON fc.constraint_object_id = fk.object_id
WHERE fk.is_disabled = 0
ORDER BY fk.object_id, fc.constraint_column_id", r =>
            {
                if (!byId.TryGetValue(r.GetInt32(2), out var child) || !byId.TryGetValue(r.GetInt32(3), out var parent)) return;
                if (!foreignKeys.TryGetValue(r.GetInt32(0), out var fk))
                {
                    fk = new ForeignKey { Name = r.GetString(1), Table = child, Referenced = parent };
                    foreignKeys[r.GetInt32(0)] = fk;
                    child.ForeignKeys.Add(fk);
                    parent.ReferencedBy.Add(fk);
                }
                fk.Columns.Add(columns[Key(child.ObjectId, r.GetInt32(4))]);
                fk.Columns[fk.Columns.Count - 1].IsForeignKey = true;
                fk.ReferencedColumns.Add(columns[Key(parent.ObjectId, r.GetInt32(5))]);
            });

            var keys = new Dictionary<long, UniqueKey>();
            Each(connection, @"
SELECT i.object_id, i.index_id, i.name, i.is_primary_key, i.has_filter, ic.column_id
FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
WHERE i.is_unique = 1 AND i.is_disabled = 0 AND ic.is_included_column = 0 AND ic.key_ordinal > 0
ORDER BY i.object_id, i.index_id, ic.key_ordinal", r =>
            {
                if (!byId.TryGetValue(r.GetInt32(0), out var t)) return;
                var id = Key(t.ObjectId, r.GetInt32(1));
                if (!keys.TryGetValue(id, out var key))
                {
                    key = new UniqueKey { Name = r.GetString(2), IsPrimaryKey = r.GetBoolean(3), IsFiltered = r.GetBoolean(4) };
                    keys[id] = key;
                    t.UniqueKeys.Add(key);
                }
                key.Columns.Add(columns[Key(t.ObjectId, r.GetInt32(5))]);
            });

            Each(connection, "SELECT parent_object_id, name, definition FROM sys.check_constraints WHERE is_disabled = 0", r =>
            {
                if (!byId.TryGetValue(r.GetInt32(0), out var t) || r.IsDBNull(2)) return;
                t.Checks.Add(new CheckConstraint
                {
                    Name = r.GetString(1),
                    Definition = r.GetString(2),
                    Expression = CheckExpression.TryParse(r.GetString(2), t)
                });
            });
            return db;
        }

        private static long Key(int objectId, int part) => ((long)objectId << 32) | (uint)part;

        private static void Each(SqlConnection connection, string sql, Action<SqlDataReader> row)
        {
            using (var cmd = new SqlCommand(sql, connection) { CommandTimeout = 120 })
            using (var reader = cmd.ExecuteReader())
                while (reader.Read()) row(reader);
        }
    }
}
