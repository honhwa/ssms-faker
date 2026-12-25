using System;
using System.Collections.Generic;
using System.Linq;

namespace FakeData.Core
{
    public sealed class ColumnSetting
    {
        public string GeneratorId;
        public string Argument;
        public double NullPercent;
    }

    public enum TableRole { Selected, Parent, Child, Cleared }

    public sealed class TablePlan
    {
        public TableModel Table;
        public TableRole Role;
        public int Rows;
        public bool Clear;
        public Dictionary<ColumnModel, ColumnSetting> Settings = new Dictionary<ColumnModel, ColumnSetting>();
        public Dictionary<ColumnModel, ColumnHints> Hints = new Dictionary<ColumnModel, ColumnHints>();

        public TablePlan(TableModel table)
        {
            Table = table;
            foreach (var check in table.Checks)
            {
                try
                {
                    check.Expression?.CollectHints(c =>
                    {
                        if (!Hints.TryGetValue(c, out var h)) Hints[c] = h = new ColumnHints();
                        return h;
                    });
                }
                catch (FormatException) { check.Expression = null; }
            }
            ResetSettings();
        }

        public void ResetSettings()
        {
            Settings.Clear();
            foreach (var c in Table.Columns.Where(c => c.IsWritable))
                Settings[c] = Generators.Suggest(Table, c, Hints.TryGetValue(c, out var h) ? h : null);
        }

        public bool Uses(ForeignKey fk) => fk.Columns.All(c => Settings.TryGetValue(c, out var s) && s.GeneratorId == Generators.ForeignKey);
        /// <summary>True when the table holds no rows at the moment its children are filled.</summary>
        public bool EndsEmpty => Rows == 0 && (Clear || Table.RowCount == 0);
    }

    public enum RelatedTables { None, Parents, Children, ParentsAndChildren }

    public sealed class GenerationPlan
    {
        public DatabaseModel Database;
        public TableModel Target;
        public List<TablePlan> Tables = new List<TablePlan>();
        public string Locale = "en";
        public int? Seed;
        public bool FireTriggers;

        public TablePlan Find(TableModel t) => Tables.FirstOrDefault(p => p.Table == t);

        private readonly Dictionary<TableModel, TablePlan> _known = new Dictionary<TableModel, TablePlan>();

        private TablePlan Add(TableModel t, TableRole role)
        {
            var p = Find(t);
            if (p != null) return p;
            // Column choices survive when a table leaves the plan and comes back.
            if (!_known.TryGetValue(t, out p)) _known[t] = p = new TablePlan(t);
            p.Role = role;
            p.Rows = 0;
            p.Clear = false;
            Tables.Add(p);
            return p;
        }

        public static GenerationPlan Create(DatabaseModel db, TableModel target, int rows, RelatedTables related, bool clear)
        {
            var plan = new GenerationPlan { Database = db, Target = target };
            plan.Rebuild(rows, related, clear);
            return plan;
        }

        public void Rebuild(int rows, RelatedTables related, bool clear)
        {
            Tables.Clear();
            var selected = Add(Target, TableRole.Selected);
            selected.Rows = rows;
            selected.Clear = clear;

            if (related == RelatedTables.Parents || related == RelatedTables.ParentsAndChildren)
                foreach (var t in Walk(Target, t => t.ForeignKeys.Select(f => f.Referenced)))
                    Add(t, TableRole.Parent).Rows = ParentRows(rows);
            if (related == RelatedTables.Children || related == RelatedTables.ParentsAndChildren)
                foreach (var t in Walk(Target, t => t.ReferencedBy.Select(f => f.Table)))
                    if (Find(t) == null) Add(t, TableRole.Child).Rows = rows;
            Complete(rows);
        }

        private static int ParentRows(int rows) => Math.Min(rows, Math.Max(10, rows / 10));

        private static IEnumerable<TableModel> Walk(TableModel start, Func<TableModel, IEnumerable<TableModel>> next)
        {
            var seen = new HashSet<TableModel> { start };
            var queue = new Queue<TableModel>();
            queue.Enqueue(start);
            while (queue.Count > 0)
                foreach (var t in next(queue.Dequeue()))
                    if (t.UnsupportedReason == null && seen.Add(t)) { queue.Enqueue(t); yield return t; }
        }

        /// <summary>
        /// Adds the tables the plan cannot work without: filled rows in the way of a clear, and empty tables that
        /// a required foreign key points to.
        /// </summary>
        public void Complete(int rows)
        {
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var p in Tables.Where(p => p.Clear).ToList())
                    foreach (var fk in p.Table.ReferencedBy.Where(f => !f.IsSelfReference && f.Table.RowCount > 0 && f.Table.UnsupportedReason == null))
                    {
                        var child = Add(fk.Table, TableRole.Cleared);
                        if (child.Clear) continue;
                        child.Clear = true;
                        changed = true;
                    }
                foreach (var p in Tables.Where(p => p.Rows > 0).ToList())
                    foreach (var fk in p.Table.ForeignKeys.Where(f => !f.IsOptional && !f.IsSelfReference && p.Uses(f)))
                    {
                        var parent = Find(fk.Referenced);
                        if (parent == null ? fk.Referenced.RowCount > 0 : !parent.EndsEmpty) continue;
                        if (fk.Referenced.UnsupportedReason != null) continue;
                        // A one-to-one link needs as many parents as rows.
                        var oneToOne = p.Table.UniqueKeys.Any(k => k.Columns.All(fk.Columns.Contains));
                        Add(fk.Referenced, TableRole.Parent).Rows = oneToOne ? p.Rows : Math.Max(1, ParentRows(rows));
                        changed = true;
                    }
            }
        }

        /// <summary>
        /// Parents before children. When tables reference each other in a circle, an optional foreign key is
        /// released: its column stays NULL, and the key is returned in <paramref name="released"/>.
        /// </summary>
        public List<TablePlan> InsertOrder(out HashSet<ForeignKey> released)
        {
            released = new HashSet<ForeignKey>();
            var result = new List<TablePlan>();
            var left = Tables.ToList();
            while (left.Count > 0)
            {
                bool Waits(TablePlan p, ForeignKey f) => !f.IsSelfReference && left.Any(x => x.Table == f.Referenced);
                var next = left.FirstOrDefault(p => !p.Table.ForeignKeys.Any(f => Waits(p, f)));
                if (next == null)
                {
                    next = left.FirstOrDefault(p => p.Table.ForeignKeys.Where(f => Waits(p, f)).All(f => f.IsOptional));
                    if (next == null)
                        throw new FakeDataException("These tables reference each other in a circle of required foreign keys, so no insert order works: "
                            + string.Join(", ", left.Select(p => p.Table.FullName)) + ".");
                    foreach (var f in next.Table.ForeignKeys.Where(f => Waits(next, f))) released.Add(f);
                }
                left.Remove(next);
                result.Add(next);
            }
            return result;
        }

        /// <summary>Problems that would stop the run. Empty when the plan is ready.</summary>
        public List<string> Validate()
        {
            var errors = new List<string>();
            if (Tables.All(p => p.Rows == 0 && !p.Clear)) errors.Add("Nothing to do: every table is set to 0 rows.");
            foreach (var p in Tables)
            {
                var t = p.Table;
                if (t.UnsupportedReason != null) { errors.Add(t.FullName + " can't be filled because " + t.UnsupportedReason + "."); continue; }
                if (p.Clear)
                    foreach (var fk in t.ReferencedBy.Where(f => !f.IsSelfReference && f.Table.RowCount > 0 && Find(f.Table)?.Clear != true))
                        errors.Add("Clearing " + t.FullName + " also needs " + fk.Table.FullName + " cleared, because its rows point to it.");
                if (p.Rows == 0) continue;
                foreach (var fk in t.ForeignKeys.Where(f => !f.IsOptional && !f.IsSelfReference && p.Uses(f)))
                {
                    var parent = Find(fk.Referenced);
                    if (parent == null ? fk.Referenced.RowCount == 0 : parent.EndsEmpty)
                        errors.Add(t.FullName + " needs rows in " + fk.Referenced.FullName + ", which is empty.");
                }
                foreach (var c in t.Columns.Where(c => c.IsWritable && c.Class == TypeClass.Unsupported && !c.IsNullable && !c.HasDefault))
                    errors.Add(t.FullName + "." + c.Name + " is required, and its type (" + c.SqlType + ") can't be generated.");
            }
            if (errors.Count == 0)
            {
                try { InsertOrder(out _); }
                catch (FakeDataException ex) { errors.Add(ex.Message); }
            }
            return errors.Distinct().ToList();
        }

        /// <summary>Things worth knowing that do not stop the run.</summary>
        public List<string> Warnings()
        {
            var list = new List<string>();
            foreach (var p in Tables)
            {
                if (p.Rows > 0)
                    foreach (var k in p.Table.Checks.Where(k => k.Expression == null))
                        list.Add(p.Table.FullName + ": the rule " + k.Name + " is too complex to read, so rows may be rejected. Rule: " + k.Definition);
                if (p.Clear && p.Table.HasTriggers)
                    list.Add(p.Table.FullName + " has triggers. Delete triggers may fire when it is cleared.");
            }
            return list;
        }
    }
}
