using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Bogus;
using Microsoft.Data.SqlClient;

namespace FakeData.Core
{
    public sealed class RunProgress
    {
        public string Message;
        public long Done;
        public long Total;
    }

    public sealed class TableResult
    {
        public TableModel Table;
        public long Deleted;
        public long Inserted;
    }

    public sealed class RunResult
    {
        public List<TableResult> Tables = new List<TableResult>();
        public List<string> Notes = new List<string>();
        public TimeSpan Elapsed;
    }

    public static class Engine
    {
        private const int PoolSize = 100000;
        private const int BatchSize = 5000;

        /// <summary>
        /// Clears and fills the plan's tables in one transaction: either everything lands or nothing changes.
        /// The connection must be open and in the plan's database.
        /// </summary>
        public static RunResult Run(SqlConnection connection, GenerationPlan plan, IProgress<RunProgress> progress, CancellationToken cancel)
        {
            var problems = plan.Validate();
            if (problems.Count > 0) throw new FakeDataException(string.Join(Environment.NewLine, problems));

            var clock = Stopwatch.StartNew();
            var result = new RunResult();
            var order = plan.InsertOrder(out var released);
            foreach (var p in order) result.Tables.Add(new TableResult { Table = p.Table });
            TableResult ResultFor(TableModel t) => result.Tables.First(r => r.Table == t);

            var faker = NewFaker(plan);
            var total = order.Sum(p => (long)p.Rows);
            long done = 0;

            using (var tx = connection.BeginTransaction())
            {
                try
                {
                    foreach (var fk in released.Where(f => plan.Find(f.Table).Clear && plan.Find(f.Referenced)?.Clear == true))
                        Execute(connection, tx, "UPDATE " + fk.Table.Quoted + " SET " + string.Join(", ",
                            fk.Columns.Where(c => c.IsNullable).Select(c => Sql.Quote(c.Name) + " = NULL")), cancel);
                    foreach (var p in Enumerable.Reverse(order).Where(p => p.Clear))
                    {
                        cancel.ThrowIfCancellationRequested();
                        progress?.Report(new RunProgress { Message = "Clearing " + p.Table.FullName, Done = 0, Total = total });
                        ResultFor(p.Table).Deleted = Clear(connection, tx, p.Table, cancel);
                    }

                    foreach (var p in order.Where(p => p.Rows > 0))
                    {
                        var table = p.Table;
                        var self = table.ForeignKeys.FirstOrDefault(f => f.IsSelfReference && p.Uses(f));
                        // The first rows of a hierarchy have no parent. The rest can point to them.
                        var hierarchy = self != null && Count(connection, tx, table, cancel) == 0;
                        var first = hierarchy ? Math.Max(1, p.Rows / 10) : p.Rows;
                        var inserted = 0L;
                        foreach (var rows in new[] { first, p.Rows - first }.Where(n => n > 0))
                        {
                            var generator = NewGenerator(connection, tx, p, faker, released, cancel);
                            var reader = new GeneratedReader(generator, rows, cancel, n =>
                                progress?.Report(new RunProgress { Message = "Filling " + table.FullName, Done = done + n, Total = total }));
                            Insert(connection, tx, plan, table, generator, reader, cancel);
                            inserted += reader.Produced;
                            done += rows;
                            if (reader.StoppedBy != null)
                            {
                                result.Notes.Add(table.FullName + ": stopped at " + inserted.ToString("N0") + " of " + p.Rows.ToString("N0")
                                    + " rows, because " + reader.StoppedBy + ".");
                                break;
                            }
                        }
                        ResultFor(table).Inserted = inserted;
                    }
                    cancel.ThrowIfCancellationRequested();
                    tx.Commit();
                }
                catch (Exception ex)
                {
                    try { tx.Rollback(); }
                    catch (Exception) { /* A broken connection has already rolled back. */ }
                    if (cancel.IsCancellationRequested) throw new OperationCanceledException("Canceled.", ex, cancel);
                    throw;
                }
            }
            foreach (var fk in released.Where(f => plan.Find(f.Table).Rows > 0))
                result.Notes.Add(fk.Table.FullName + " and " + fk.Referenced.FullName + " reference each other, so new rows in "
                    + fk.Table.FullName + " only link to rows that were there before (" + fk.Name + ").");
            foreach (var r in result.Tables)
                r.Table.RowCount = (plan.Find(r.Table).Clear ? 0 : r.Table.RowCount) + r.Inserted;
            result.Elapsed = clock.Elapsed;
            return result;
        }

        /// <summary>Sample rows for one table. Nothing is written.</summary>
        public static DataTable Preview(SqlConnection connection, GenerationPlan plan, TablePlan table, int count, CancellationToken cancel)
        {
            var data = new DataTable();
            foreach (var c in table.Table.Columns) data.Columns.Add(c.Name, typeof(string));
            var pools = new Dictionary<ForeignKey, KeyPool>();
            foreach (var fk in table.Table.ForeignKeys.Where(table.Uses))
            {
                // Rows that are about to be deleted must not show up as parents.
                if (plan.Find(fk.Referenced)?.Clear != true) pools[fk] = LoadPool(connection, null, fk, 1000, cancel);
            }
            var generator = new RowGenerator(table, new RowContext(NewFaker(plan)), pools, preview: true);
            for (var i = 0; i < count; i++)
            {
                object[] values;
                try { values = generator.Next(); }
                catch (OutOfCombinationsException) { break; }
                var row = data.NewRow();
                foreach (DataColumn column in data.Columns)
                {
                    var c = table.Table.Column(column.ColumnName);
                    var at = generator.Columns.IndexOf(c);
                    row[column] = at >= 0 ? Display(values[at]) : c.IsIdentity ? "(identity)" : c.IsComputed ? "(computed)"
                        : table.Settings[c].GeneratorId == Generators.Default ? "(default)" : "NULL";
                }
                data.Rows.Add(row);
            }
            return data;
        }

        private static string Display(object v)
        {
            switch (v)
            {
                case null: return "NULL";
                case DateTime d: return d.ToString(d.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss");
                case byte[] b: return "0x" + BitConverter.ToString(b, 0, Math.Min(b.Length, 16)).Replace("-", "");
                default: return Convert.ToString(v);
            }
        }

        private static Faker NewFaker(GenerationPlan plan) =>
            new Faker(plan.Locale) { Random = plan.Seed == null ? new Randomizer() : new Randomizer(plan.Seed.Value) };

        // ---- reading ------------------------------------------------------------------------------------

        private static RowGenerator NewGenerator(SqlConnection connection, SqlTransaction tx, TablePlan p, Faker faker, HashSet<ForeignKey> released, CancellationToken cancel)
        {
            var pools = p.Table.ForeignKeys.Where(p.Uses).ToDictionary(fk => fk, fk => LoadPool(connection, tx, fk, PoolSize, cancel));
            var generator = new RowGenerator(p, new RowContext(faker), pools);
            foreach (var c in generator.SequenceColumns.Where(c => c.Class == TypeClass.Number))
            {
                var max = Scalar(connection, tx, "SELECT MAX(" + Sql.Quote(c.Name) + ") FROM " + p.Table.Quoted, cancel);
                var next = max == null || max is DBNull ? 1m : Convert.ToDecimal(max) + 1;
                generator.StartSequence(c, next < 1 || next > long.MaxValue ? 1 : (long)next);
            }
            foreach (var key in generator.TrackedKeys)
                Read(connection, tx, "SELECT " + Sql.List(key.Columns) + " FROM " + p.Table.Quoted, r => generator.AddExisting(key, r), cancel);
            return generator;
        }

        private static KeyPool LoadPool(SqlConnection connection, SqlTransaction tx, ForeignKey fk, int size, CancellationToken cancel)
        {
            var pool = new KeyPool();
            Read(connection, tx, "SELECT TOP (" + size + ") " + Sql.List(fk.ReferencedColumns) + " FROM " + fk.Referenced.Quoted
                + " WHERE " + string.Join(" AND ", fk.ReferencedColumns.Select(c => Sql.Quote(c.Name) + " IS NOT NULL")), r => pool.Rows.Add(r), cancel);
            return pool;
        }

        private static void Read(SqlConnection connection, SqlTransaction tx, string sql, Action<object[]> row, CancellationToken cancel)
        {
            using (var cmd = new SqlCommand(sql, connection, tx) { CommandTimeout = 0 })
            using (cancel.Register(cmd.Cancel))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var values = new object[reader.FieldCount];
                    reader.GetValues(values);
                    for (var i = 0; i < values.Length; i++) if (values[i] is DBNull) values[i] = null;
                    row(values);
                }
        }

        private static object Scalar(SqlConnection connection, SqlTransaction tx, string sql, CancellationToken cancel)
        {
            using (var cmd = new SqlCommand(sql, connection, tx) { CommandTimeout = 0 })
            using (cancel.Register(cmd.Cancel))
                return cmd.ExecuteScalar();
        }

        private static long Count(SqlConnection connection, SqlTransaction tx, TableModel t, CancellationToken cancel) =>
            Convert.ToInt64(Scalar(connection, tx, "SELECT COUNT_BIG(*) FROM " + t.Quoted, cancel));

        private static int Execute(SqlConnection connection, SqlTransaction tx, string sql, CancellationToken cancel)
        {
            using (var cmd = new SqlCommand(sql, connection, tx) { CommandTimeout = 0 })
            using (cancel.Register(cmd.Cancel))
                return cmd.ExecuteNonQuery();
        }

        // ---- writing ------------------------------------------------------------------------------------

        private static long Clear(SqlConnection connection, SqlTransaction tx, TableModel t, CancellationToken cancel)
        {
            // The row counts in the dialog can be out of date, so look again before a cascade can reach further.
            var before = Count(connection, tx, t, cancel);
            foreach (var fk in t.ReferencedBy.Where(f => !f.IsSelfReference))
            {
                var linked = "SELECT TOP (1) 1 FROM " + fk.Table.Quoted + " WHERE " + string.Join(" AND ", fk.Columns.Select(c => Sql.Quote(c.Name) + " IS NOT NULL"));
                if (Scalar(connection, tx, linked, cancel) != null)
                    throw new FakeDataException("Can't clear " + t.FullName + ": " + fk.Table.FullName + " still has rows that point to it.");
            }
            if (before == 0) return 0;

            // TRUNCATE is refused for referenced, temporal, replicated and indexed-view tables, and needs ALTER permission.
            if (t.ReferencedBy.Count == 0 && !t.IsTemporal)
            {
                tx.Save("before_truncate");
                try
                {
                    Execute(connection, tx, "TRUNCATE TABLE " + t.Quoted, cancel);
                    return before;
                }
                catch (SqlException) when (!cancel.IsCancellationRequested) { tx.Rollback("before_truncate"); }
            }
            try { Execute(connection, tx, "DELETE FROM " + t.Quoted, cancel); }
            catch (SqlException ex) when (!cancel.IsCancellationRequested) { throw new FakeDataException("Can't clear " + t.FullName + ": " + ex.Message, ex); }
            if (Count(connection, tx, t, cancel) > 0)
                throw new FakeDataException("Can't clear " + t.FullName + ": rows remain after the delete. A trigger probably blocks it.");

            if (t.Columns.Any(c => c.IsIdentity))
            {
                // Start numbering again, as TRUNCATE does. This needs ALTER permission and is not worth failing for.
                tx.Save("before_reseed");
                try
                {
                    var name = "N'" + t.Quoted.Replace("'", "''") + "'";
                    Execute(connection, tx, "DECLARE @seed bigint = IDENT_SEED(" + name + ") - IDENT_INCR(" + name + "); DBCC CHECKIDENT (" + name + ", RESEED, @seed) WITH NO_INFOMSGS;", cancel);
                }
                catch (SqlException) when (!cancel.IsCancellationRequested) { tx.Rollback("before_reseed"); }
            }
            return before;
        }

        private static void Insert(SqlConnection connection, SqlTransaction tx, GenerationPlan plan, TableModel table, RowGenerator generator, GeneratedReader reader, CancellationToken cancel)
        {
            if (generator.Columns.Count == 0)
            {
                // Every column is filled by the server, and bulk copy needs at least one column.
                while (reader.Read()) Execute(connection, tx, "INSERT INTO " + table.Quoted + " DEFAULT VALUES", cancel);
                return;
            }
            // Without CheckConstraints, bulk copy skips foreign keys and checks and leaves them untrusted.
            var options = SqlBulkCopyOptions.CheckConstraints | SqlBulkCopyOptions.KeepNulls;
            if (plan.FireTriggers) options |= SqlBulkCopyOptions.FireTriggers;
            using (var copy = new SqlBulkCopy(connection, options, tx))
            {
                copy.DestinationTableName = table.Quoted;
                copy.BatchSize = BatchSize;
                copy.BulkCopyTimeout = 0;
                for (var i = 0; i < generator.Columns.Count; i++) copy.ColumnMappings.Add(i, generator.Columns[i].Name);
                try { copy.WriteToServer(reader); }
                catch (Exception ex) when (!(ex is FakeDataException) && !cancel.IsCancellationRequested)
                {
                    for (var inner = ex; inner != null; inner = inner.InnerException)
                        if (inner is FakeDataException known) throw new FakeDataException(known.Message, ex);
                    throw new FakeDataException("Couldn't fill " + table.FullName + ": " + ex.Message, ex);
                }
            }
        }

        /// <summary>Streams generated rows into SqlBulkCopy, so that memory use does not grow with the row count.</summary>
        private sealed class GeneratedReader : IDataReader
        {
            private readonly RowGenerator _generator;
            private readonly long _rows;
            private readonly CancellationToken _cancel;
            private readonly Action<long> _report;
            private object[] _row;

            public long Produced;
            public string StoppedBy;

            public GeneratedReader(RowGenerator generator, long rows, CancellationToken cancel, Action<long> report)
            {
                _generator = generator;
                _rows = rows;
                _cancel = cancel;
                _report = report;
            }

            public bool Read()
            {
                _cancel.ThrowIfCancellationRequested();
                if (Produced >= _rows) return false;
                try { _row = _generator.Next(); }
                catch (OutOfCombinationsException ex) { StoppedBy = ex.Message; return false; }
                Produced++;
                if (Produced % 500 == 0 || Produced == _rows) _report(Produced);
                return true;
            }

            public int FieldCount => _generator.Columns.Count;
            public object GetValue(int i) => _row[i] ?? DBNull.Value;
            public bool IsDBNull(int i) => _row[i] == null;
            public string GetName(int i) => _generator.Columns[i].Name;
            public int GetOrdinal(string name) => _generator.Columns.FindIndex(c => c.Name == name);
            public object this[int i] => GetValue(i);
            public object this[string name] => GetValue(GetOrdinal(name));
            public int GetValues(object[] values)
            {
                var n = Math.Min(values.Length, _row.Length);
                for (var i = 0; i < n; i++) values[i] = GetValue(i);
                return n;
            }
            public Type GetFieldType(int i)
            {
                var c = _generator.Columns[i];
                switch (c.SqlType)
                {
                    case "tinyint": return typeof(byte);
                    case "smallint": return typeof(short);
                    case "int": return typeof(int);
                    case "bigint": return typeof(long);
                    case "float": return typeof(double);
                    case "real": return typeof(float);
                    case "datetimeoffset": return typeof(DateTimeOffset);
                }
                switch (c.Class)
                {
                    case TypeClass.Number: return typeof(decimal);
                    case TypeClass.Date: return typeof(DateTime);
                    case TypeClass.Time: return typeof(TimeSpan);
                    case TypeClass.Bool: return typeof(bool);
                    case TypeClass.Guid: return typeof(Guid);
                    case TypeClass.Binary: return typeof(byte[]);
                    default: return typeof(string);
                }
            }
            public string GetDataTypeName(int i) => _generator.Columns[i].SqlType;
            public bool GetBoolean(int i) => (bool)_row[i];
            public byte GetByte(int i) => (byte)_row[i];
            public char GetChar(int i) => (char)_row[i];
            public DateTime GetDateTime(int i) => (DateTime)_row[i];
            public decimal GetDecimal(int i) => (decimal)_row[i];
            public double GetDouble(int i) => (double)_row[i];
            public float GetFloat(int i) => (float)_row[i];
            public Guid GetGuid(int i) => (Guid)_row[i];
            public short GetInt16(int i) => (short)_row[i];
            public int GetInt32(int i) => (int)_row[i];
            public long GetInt64(int i) => (long)_row[i];
            public string GetString(int i) => (string)_row[i];
            public long GetBytes(int i, long from, byte[] buffer, int at, int length) => throw new NotSupportedException();
            public long GetChars(int i, long from, char[] buffer, int at, int length) => throw new NotSupportedException();
            public IDataReader GetData(int i) => throw new NotSupportedException();
            public DataTable GetSchemaTable() => null;
            public bool NextResult() => false;
            public int Depth => 0;
            public bool IsClosed => false;
            public int RecordsAffected => -1;
            public void Close() { }
            public void Dispose() { }
        }
    }
}
