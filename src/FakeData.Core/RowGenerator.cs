using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace FakeData.Core
{
    /// <summary>Raised when no more distinct rows exist, for example in a link table that already holds every pair.</summary>
    internal sealed class OutOfCombinationsException : Exception { public OutOfCombinationsException(string reason) : base(reason) { } }

    /// <summary>The key values a foreign key can take.</summary>
    internal sealed class KeyPool
    {
        public List<object[]> Rows = new List<object[]>();
        private Dictionary<string, Dictionary<string, List<object[]>>> _byPart;

        /// <summary>Rows that agree with values other foreign keys already put in shared columns.</summary>
        public List<object[]> Matching(int[] positions, object[] values)
        {
            if (positions.Length == 0) return Rows;
            if (_byPart == null) _byPart = new Dictionary<string, Dictionary<string, List<object[]>>>();
            var part = string.Join(",", positions);
            if (!_byPart.TryGetValue(part, out var index))
            {
                index = new Dictionary<string, List<object[]>>();
                foreach (var row in Rows)
                {
                    var key = RowGenerator.KeyText(positions.Select(p => row[p]));
                    if (!index.TryGetValue(key, out var list)) index[key] = list = new List<object[]>();
                    list.Add(row);
                }
                _byPart[part] = index;
            }
            return index.TryGetValue(RowGenerator.KeyText(values), out var found) ? found : new List<object[]>();
        }
    }

    /// <summary>Produces rows for one table that respect its types, keys, foreign keys and readable CHECK rules.</summary>
    internal sealed class RowGenerator
    {
        private const int MaxAttempts = 1000;

        private sealed class UniqueState
        {
            public UniqueKey Key;
            public int[] Index;
            public HashSet<string> Seen = new HashSet<string>();
        }

        private readonly TablePlan _plan;
        private readonly RowContext _ctx;
        private readonly bool _preview;
        private readonly Dictionary<ForeignKey, KeyPool> _pools;
        private readonly Dictionary<ForeignKey, List<object[]>> _dealt = new Dictionary<ForeignKey, List<object[]>>();
        private readonly Dictionary<ForeignKey, int> _dealtAt = new Dictionary<ForeignKey, int>();
        private readonly Dictionary<ColumnModel, long> _sequence = new Dictionary<ColumnModel, long>();
        private readonly List<UniqueState> _unique = new List<UniqueState>();
        private readonly List<ForeignKey> _foreignKeys;
        private readonly Dictionary<ColumnModel, int> _position = new Dictionary<ColumnModel, int>();
        private readonly HashSet<ColumnModel> _filled = new HashSet<ColumnModel>();

        public readonly List<ColumnModel> Columns;

        public RowGenerator(TablePlan plan, RowContext context, Dictionary<ForeignKey, KeyPool> pools, bool preview = false)
        {
            _plan = plan;
            _ctx = context;
            _pools = pools;
            _preview = preview;
            _ctx.NextSequence = NextSequence;
            // Columns left on "Column default" are not sent, so SQL Server fills them in.
            Columns = plan.Table.Columns.Where(c => c.IsWritable && plan.Settings[c].GeneratorId != Generators.Default
                && !(c.Class == TypeClass.Unsupported && plan.Settings[c].GeneratorId == Generators.Null)).ToList();
            for (var i = 0; i < Columns.Count; i++) _position[Columns[i]] = i;
            // Wide keys first: they decide the columns that narrower keys share with them.
            _foreignKeys = plan.Table.ForeignKeys.Where(plan.Uses).OrderByDescending(f => f.Columns.Count).ToList();
            foreach (var key in plan.Table.UniqueKeys.Where(k => k.Columns.All(_position.ContainsKey)))
                _unique.Add(new UniqueState { Key = key, Index = key.Columns.Select(c => _position[c]).ToArray() });
        }

        public IEnumerable<UniqueKey> TrackedKeys => _unique.Select(u => u.Key);
        public IEnumerable<ColumnModel> SequenceColumns => Columns.Where(c => _plan.Settings[c].GeneratorId == Generators.Sequence);
        public void StartSequence(ColumnModel c, long next) => _sequence[c] = next;
        public void AddExisting(UniqueKey key, object[] values) => _unique.First(u => u.Key == key).Seen.Add(KeyText(values));

        private long NextSequence(ColumnModel c)
        {
            var next = _sequence.TryGetValue(c, out var n) ? n : 1;
            if (c.Class == TypeClass.Number && next > MaxWhole(c)) next = 1;
            _sequence[c] = next + 1;
            return next;
        }

        public object[] Next()
        {
            _ctx.NextRow();
            var row = new object[Columns.Count];
            _filled.Clear();
            foreach (var fk in _foreignKeys) PickParent(fk, row);
            foreach (var c in Columns.Where(c => !_filled.Contains(c))) row[_position[c]] = Generate(c);
            SelfReference(row);
            SatisfyChecks(row);
            for (var attempt = 0; ; attempt++)
            {
                var clash = _unique.FirstOrDefault(u => Applies(u, row) && u.Seen.Contains(KeyText(u.Index.Select(i => row[i]))));
                if (clash == null) break;
                if (attempt >= MaxAttempts) throw new OutOfCombinationsException("the unique key " + clash.Key.Name + " has no unused combinations left");
                Change(clash, row, attempt);
                SelfReference(row);
                SatisfyChecks(row);
            }
            foreach (var u in _unique.Where(u => Applies(u, row))) u.Seen.Add(KeyText(u.Index.Select(i => row[i])));
            return row;
        }

        // SQL Server treats NULLs as equal in a unique index. Filtered indexes usually exclude them.
        private static bool Applies(UniqueState u, object[] row) => !u.Key.IsFiltered || u.Index.All(i => row[i] != null);

        // ---- foreign keys -------------------------------------------------------------------------------

        private void PickParent(ForeignKey fk, object[] row)
        {
            var optional = fk.Columns.FirstOrDefault(c => c.IsNullable);
            var fixedAt = Enumerable.Range(0, fk.Columns.Count).Where(i => _filled.Contains(fk.Columns[i])).ToArray();
            var pool = _pools.TryGetValue(fk, out var p) ? p : null;

            if (optional != null && (pool == null || pool.Rows.Count == 0 || _ctx.Random.Double() * 100 < _plan.Settings[optional].NullPercent))
            {
                // Leave it unlinked. Columns shared with another key keep the value they already have.
                var free = fk.Columns.FirstOrDefault(c => c.IsNullable && !_filled.Contains(c));
                if (free != null)
                {
                    foreach (var c in fk.Columns.Where(c => !_filled.Contains(c)))
                    {
                        if (c.IsNullable) { row[_position[c]] = null; _filled.Add(c); }
                    }
                    foreach (var c in fk.Columns.Where(c => !_filled.Contains(c)).ToList())
                    {
                        row[_position[c]] = pool != null && pool.Rows.Count > 0 ? pool.Rows[0][fk.Columns.IndexOf(c)] : Generate(c);
                        _filled.Add(c);
                    }
                    return;
                }
            }
            if (fixedAt.Length == fk.Columns.Count) return;

            if (pool == null || pool.Rows.Count == 0)
            {
                foreach (var c in fk.Columns.Where(c => !_filled.Contains(c)).ToList())
                {
                    row[_position[c]] = _preview ? (object)("(new " + fk.Referenced.Name + ")") : null;
                    _filled.Add(c);
                }
                if (!_preview && !fk.IsSelfReference)
                    throw new FakeDataException(_plan.Table.FullName + " needs rows in " + fk.Referenced.FullName + ", which is empty.");
                return;
            }

            object[] parent;
            if (IsOneToOne(fk)) parent = Deal(fk, pool);
            else
            {
                var candidates = pool.Matching(fixedAt, fixedAt.Select(i => row[_position[fk.Columns[i]]]).ToArray());
                if (candidates.Count == 0)
                {
                    var free = fk.Columns.FirstOrDefault(c => c.IsNullable && !_filled.Contains(c));
                    if (free == null)
                        throw new FakeDataException("No row in " + fk.Referenced.FullName + " fits " + _plan.Table.FullName + "'s other foreign keys (" + fk.Name + ").");
                    foreach (var c in fk.Columns.Where(c => !_filled.Contains(c)).ToList()) { row[_position[c]] = null; _filled.Add(c); }
                    return;
                }
                parent = candidates[_ctx.Random.Int(0, candidates.Count - 1)];
            }
            for (var i = 0; i < fk.Columns.Count; i++)
            {
                if (_filled.Add(fk.Columns[i])) row[_position[fk.Columns[i]]] = parent[i];
            }
        }

        /// <summary>A unique foreign key allows one child per parent, so parents are dealt out like cards.</summary>
        private bool IsOneToOne(ForeignKey fk) => _unique.Any(u => u.Key.Columns.All(fk.Columns.Contains));

        private object[] Deal(ForeignKey fk, KeyPool pool)
        {
            if (!_dealt.TryGetValue(fk, out var deck))
            {
                var key = _unique.First(u => u.Key.Columns.All(fk.Columns.Contains));
                var at = key.Key.Columns.Select(c => fk.Columns.IndexOf(c)).ToArray();
                deck = _ctx.Random.Shuffle(pool.Rows.Where(r => !key.Seen.Contains(KeyText(at.Select(i => r[i]))))).ToList();
                _dealt[fk] = deck;
                _dealtAt[fk] = 0;
            }
            var next = _dealtAt[fk]++;
            if (next >= deck.Count) throw new OutOfCombinationsException("each row in " + fk.Referenced.FullName + " can be used only once, and none are left");
            return deck[next];
        }

        /// <summary>The first rows of a table with a required reference to itself point to themselves.</summary>
        private void SelfReference(object[] row)
        {
            foreach (var fk in _foreignKeys.Where(f => f.IsSelfReference && !f.IsOptional))
            {
                if (_preview || _pools.TryGetValue(fk, out var pool) && pool.Rows.Count > 0) continue;
                for (var i = 0; i < fk.Columns.Count; i++)
                {
                    if (!_position.TryGetValue(fk.ReferencedColumns[i], out var from))
                        throw new FakeDataException(_plan.Table.FullName + " requires every row to point to another row of the same table, and it is empty. Add one row by hand first.");
                    row[_position[fk.Columns[i]]] = row[from];
                }
            }
        }

        // ---- values -------------------------------------------------------------------------------------

        private object Generate(ColumnModel c, ColumnHints side = null)
        {
            var s = _plan.Settings[c];
            if (side?.Null == true && c.IsNullable) return null;
            if (side?.Values != null && side.Values.Count > 0)
            {
                _ctx.Column = c;
                return Coerce(c, side.Values[_ctx.Random.Int(0, side.Values.Count - 1)]);
            }
            if (side == null && c.IsNullable && s.NullPercent > 0 && _ctx.Random.Double() * 100 < s.NullPercent) return null;
            _ctx.Column = c;
            _ctx.Hints = side ?? (_plan.Hints.TryGetValue(c, out var h) ? h : null);
            if (s.GeneratorId == Generators.ForeignKey)
                throw new FakeDataException(_plan.Table.FullName + "." + c.Name + " is part of a foreign key. Set all of the key's columns to the same kind of generator.");
            var value = Generators.Get(s.GeneratorId).Next(_ctx, s.Argument);
            if (value == null)
            {
                if (!c.IsNullable) throw new FakeDataException(_plan.Table.FullName + "." + c.Name + " doesn't accept NULL.");
                return null;
            }
            var chosenByUser = s.GeneratorId == "fixed" || s.GeneratorId == "list";
            if (_ctx.Hints != null && !chosenByUser) value = Fit(c, value, _ctx.Hints);
            return Coerce(c, value);
        }

        private object Fit(ColumnModel c, object value, ColumnHints h)
        {
            var r = _ctx.Random;
            if (c.Class == TypeClass.Number && (h.Min != null || h.Max != null) && _plan.Settings[c].GeneratorId != Generators.Sequence)
            {
                var step = c.IsWholeNumber ? 1m : 1m / Pow10(Math.Min(Scale(c), 4));
                var lo = h.Min == null ? (decimal?)null : h.Min + (h.MinExclusive ? step : 0);
                var hi = h.Max == null ? (decimal?)null : h.Max - (h.MaxExclusive ? step : 0);
                var d = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                if (d >= (lo ?? decimal.MinValue) && d <= (hi ?? decimal.MaxValue)) return d;
                var from = lo ?? hi.Value - 1000;
                var to = hi ?? lo.Value + 1000;
                return from >= to ? from : c.IsWholeNumber ? r.Long((long)Math.Ceiling(from), (long)Math.Floor(to)) : r.Decimal(from, to);
            }
            if (c.Class == TypeClass.Date && (h.MinDate != null || h.MaxDate != null) && value is DateTime date)
            {
                if (date >= (h.MinDate ?? DateTime.MinValue) && date <= (h.MaxDate ?? DateTime.MaxValue)) return date;
                var from = h.MinDate ?? h.MaxDate.Value.AddYears(-2);
                var to = h.MaxDate ?? h.MinDate.Value.AddYears(2);
                return from >= to ? from : from.AddDays(Math.Floor(r.Double() * (to - from).TotalDays));
            }
            if (c.Class == TypeClass.Text)
            {
                var s = Convert.ToString(value, CultureInfo.InvariantCulture);
                if (h.Like != null && !CheckExpression.LikeToRegex(h.Like).IsMatch(s)) s = FromLike(h.Like);
                if (h.MaxLength != null && s.Length > h.MaxLength) s = s.Substring(0, Math.Max(0, h.MaxLength.Value));
                if (h.MinLength != null && s.TrimEnd().Length < h.MinLength) s = s.TrimEnd() + r.String2(h.MinLength.Value - s.TrimEnd().Length, "ABCDEFGHJKLMNPQRSTUVWXYZ");
                return s;
            }
            return value;
        }

        private string FromLike(string pattern)
        {
            var r = _ctx.Random;
            var sb = new StringBuilder();
            for (var i = 0; i < pattern.Length; i++)
            {
                var ch = pattern[i];
                if (ch == '%') sb.Append(r.String2(r.Int(1, 5), "abcdefghijklmnopqrstuvwxyz"));
                else if (ch == '_') sb.Append(r.String2(1, "abcdefghijklmnopqrstuvwxyz"));
                else if (ch == '[')
                {
                    var end = pattern.IndexOf(']', i + 1);
                    var one = CheckExpression.LikeToRegex(pattern.Substring(i, end - i + 1));
                    var allowed = new string(Enumerable.Range(33, 94).Select(x => (char)x).Where(x => !char.IsLower(x) && one.IsMatch(x.ToString())).ToArray());
                    if (allowed.Length > 0) sb.Append(r.String2(1, allowed));
                    i = end;
                }
                else sb.Append(ch);
            }
            return sb.ToString();
        }

        /// <summary>Turns whatever a generator returned into a value the column's type can store exactly.</summary>
        private object Coerce(ColumnModel c, object value)
        {
            try
            {
                switch (c.SqlType)
                {
                    case "tinyint": return (byte)Whole(value, 0, 255);
                    case "smallint": return (short)Whole(value, short.MinValue, short.MaxValue);
                    case "int": return (int)Whole(value, int.MinValue, int.MaxValue);
                    case "bigint": return (long)Whole(value, long.MinValue, long.MaxValue);
                    case "decimal": case "numeric":
                        var digits = Math.Min(c.Precision, 28) - Math.Min(c.Scale, 28);
                        var limit = Pow10(digits) - 1m / Pow10(Math.Min(c.Scale, 28 - digits));
                        return Math.Round(Clamp(Number(value), -limit, limit), Math.Min(c.Scale, 28));
                    case "money": return Math.Round(Clamp(Number(value), -900000000000000m, 900000000000000m), 4);
                    case "smallmoney": return Math.Round(Clamp(Number(value), -214748m, 214748m), 4);
                    case "float": return (double)Number(value);
                    case "real": return (float)Number(value);
                    case "bit": return Bit(value);
                    case "uniqueidentifier": return value is Guid ? value : Guid.Parse(Text(value));
                    case "time": return value is TimeSpan t ? t : value is DateTime dt ? dt.TimeOfDay : TimeSpan.Parse(Text(value), CultureInfo.InvariantCulture);
                    case "date": return Date(value).Date;
                    case "datetime": return Between(Seconds(Date(value)), new DateTime(1753, 1, 1), DateTime.MaxValue.Date);
                    case "smalldatetime":
                        var m = Date(value);
                        return Between(m.Date.AddMinutes((int)m.TimeOfDay.TotalMinutes), new DateTime(1900, 1, 1), new DateTime(2079, 6, 6));
                    case "datetime2": return Seconds(Date(value));
                    case "datetimeoffset": return value is DateTimeOffset ? value : new DateTimeOffset(DateTime.SpecifyKind(Seconds(Date(value)), DateTimeKind.Unspecified), TimeSpan.Zero);
                    case "binary": case "varbinary": case "image":
                        var bytes = value as byte[] ?? Encoding.UTF8.GetBytes(Text(value));
                        return c.MaxLength > 0 && bytes.Length > c.MaxLength ? bytes.Take(c.MaxLength).ToArray() : bytes;
                    case "xml": return Text(value);
                    default:
                        var s = Text(value);
                        if (c.MaxLength > 0 && s.Length > c.MaxLength)
                        {
                            var by = _plan.Settings[c].GeneratorId;
                            if (by == "fixed" || by == "list") throw new FormatException();
                            s = s.Substring(0, c.MaxLength).TrimEnd();
                            if (s.Length > 0 && char.IsHighSurrogate(s[s.Length - 1])) s = s.Substring(0, s.Length - 1);
                        }
                        return s;
                }
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is OverflowException)
            {
                throw new FakeDataException("'" + Text(value) + "' doesn't fit " + _plan.Table.FullName + "." + c.Name + " (" + c.TypeDisplay + ").", ex);
            }
        }

        private static string Text(object v)
        {
            switch (v)
            {
                case DateTime d: return d.ToString(d.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                case TimeSpan t: return t.ToString("hh\\:mm\\:ss", CultureInfo.InvariantCulture);
                default: return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
        }

        private static decimal Number(object v) => v is string s
            ? decimal.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture)
            : v is DateTime || v is Guid || v is TimeSpan ? throw new FormatException() : Convert.ToDecimal(v, CultureInfo.InvariantCulture);

        private decimal Whole(object v, decimal lo, decimal hi)
        {
            var d = Math.Truncate(Number(v));
            if (d >= lo && d <= hi) return d;
            var by = _plan.Settings[_ctx.Column].GeneratorId;
            if (by == "fixed" || by == "list") throw new FormatException();
            // Wrap instead of pinning to the limit, so that a tinyint does not turn into a column of 255s.
            return lo < 0 ? d % (hi + 1) : Math.Abs(d) % (hi + 1);
        }

        private static bool Bit(object v)
        {
            if (v is bool b) return b;
            if (v is string s)
            {
                if (bool.TryParse(s.Trim(), out b)) return b;
                if (s.Trim() == "1") return true;
                if (s.Trim() == "0") return false;
                throw new FormatException();
            }
            return Convert.ToDecimal(v, CultureInfo.InvariantCulture) != 0;
        }

        private static DateTime Date(object v) => v is DateTime d ? d : v is DateTimeOffset o ? o.DateTime
            : v is string s ? DateTime.Parse(s, CultureInfo.InvariantCulture) : throw new FormatException();
        private static DateTime Seconds(DateTime d) => new DateTime(d.Ticks - d.Ticks % TimeSpan.TicksPerSecond);
        private static DateTime Between(DateTime d, DateTime lo, DateTime hi) => d < lo ? lo : d > hi ? hi : d;
        private static decimal Clamp(decimal d, decimal lo, decimal hi) => d < lo ? lo : d > hi ? hi : d;
        private static int Scale(ColumnModel c) => c.SqlType == "decimal" || c.SqlType == "numeric" ? c.Scale : 2;
        private static decimal Pow10(int n) { var d = 1m; for (var i = 0; i < n; i++) d *= 10; return d; }

        private static long MaxWhole(ColumnModel c)
        {
            switch (c.SqlType)
            {
                case "tinyint": return 255;
                case "smallint": return short.MaxValue;
                case "int": return int.MaxValue;
                case "decimal": case "numeric": return c.Precision - c.Scale >= 18 ? long.MaxValue : (long)Pow10(c.Precision - c.Scale) - 1;
                default: return long.MaxValue;
            }
        }

        // ---- check constraints and uniqueness -----------------------------------------------------------

        private void SatisfyChecks(object[] row)
        {
            if (_preview && row.Any(v => v is string s && s.StartsWith("(new ", StringComparison.Ordinal))) return;
            object Get(ColumnModel c) => _position.TryGetValue(c, out var i) ? row[i] : null;
            bool Holds(CheckConstraint k)
            {
                try { return k.Expression.IsSatisfied(Get); }
                catch (FormatException) { return true; }   // let SQL Server be the judge
            }

            var checks = _plan.Table.Checks.Where(k => k.Expression != null && k.Expression.Columns.All(c => _position.ContainsKey(c))).ToList();
            for (var attempt = 0; ; attempt++)
            {
                var broken = checks.FirstOrDefault(k => !Holds(k));
                if (broken == null) return;
                if (attempt >= MaxAttempts)
                    throw new FakeDataException("Couldn't find values for " + _plan.Table.FullName + " that satisfy the rule " + broken.Name + ": "
                        + broken.Definition + ". Choose other generators for " + string.Join(", ", broken.Expression.Columns.Select(c => c.Name)) + ".");

                // "[EndDate] >= [StartDate]": trading places is usually enough.
                var pair = broken.Expression.Columns;
                if (attempt % 2 == 0 && pair.Count == 2 && pair[0].SqlType == pair[1].SqlType && !pair.Any(IsKeyed))
                {
                    int a = _position[pair[0]], b = _position[pair[1]];
                    if (row[a] != null && row[b] != null)
                    {
                        var t = row[a]; row[a] = row[b]; row[b] = t;
                        if (Holds(broken)) continue;
                        t = row[a]; row[a] = row[b]; row[b] = t;
                    }
                }
                var free = pair.Where(c => _plan.Settings[c].GeneratorId != Generators.ForeignKey).ToList();
                if (free.Count == 0)
                {
                    // The rule compares foreign keys with each other, so draw other parents.
                    var links = _foreignKeys.Where(f => f.Columns.Any(pair.Contains)).ToList();
                    foreach (var c in links.SelectMany(f => f.Columns)) _filled.Remove(c);
                    foreach (var f in links) PickParent(f, row);
                    continue;
                }
                // When plain redraws fail, aim for one side of the rule's OR.
                var sides = attempt >= 5 ? broken.Expression.Alternatives() : null;
                var side = sides?.Count > 0 ? sides[_ctx.Random.Int(0, sides.Count - 1)] : null;
                foreach (var c in free) row[_position[c]] = Generate(c, side != null && side.TryGetValue(c, out var aim) ? aim : null);
            }
        }

        private bool IsKeyed(ColumnModel c) => _plan.Settings[c].GeneratorId == Generators.ForeignKey || _unique.Any(u => u.Key.Columns.Contains(c));

        private void Change(UniqueState clash, object[] row, int attempt)
        {
            var columns = clash.Key.Columns;
            var free = columns.Where(c => _plan.Settings[c].GeneratorId != Generators.ForeignKey).ToList();

            // After some failed draws, a short random tail makes a text value distinct.
            var text = free.FirstOrDefault(c => c.Class == TypeClass.Text && c.SqlType != "json" && !HasFixedShape(c));
            if (attempt >= 20 && text != null)
            {
                var length = attempt < 200 ? 4 : 8;
                var max = text.MaxLength > 0 ? text.MaxLength : 4000;
                if (_plan.Hints.TryGetValue(text, out var h) && h.MaxLength != null) max = Math.Min(max, h.MaxLength.Value);
                length = Math.Min(length, max);
                var s = row[_position[text]] as string ?? "";
                var at = s.IndexOf('@');
                var tail = _ctx.Random.String2(length, "0123456789ABCDEFGHJKLMNPQRSTUVWXYZ");
                if (at > 0 && s.Length + length <= max) s = s.Substring(0, at) + tail.ToLowerInvariant() + s.Substring(at);
                else s = (s.Length + length > max ? s.Substring(0, Math.Max(0, max - length)) : s) + tail;
                row[_position[text]] = s;
                return;
            }
            if (free.Count > 0)
            {
                _ctx.NewPerson();
                foreach (var c in free) row[_position[c]] = Generate(c);
                if (free.Count == columns.Count || attempt % 2 == 0 && free.Any(c => c.Class != TypeClass.Bool)) return;
            }

            // The key is made of foreign keys, so draw those parents again.
            var redraw = _foreignKeys.Where(f => f.Columns.Any(columns.Contains)).ToList();
            foreach (var c in redraw.SelectMany(f => f.Columns)) _filled.Remove(c);
            foreach (var f in _foreignKeys.Where(redraw.Contains)) PickParent(f, row);
        }

        private bool HasFixedShape(ColumnModel c)
        {
            var id = _plan.Settings[c].GeneratorId;
            return id == "list" || id == "fixed" || id == "pattern" || id == Generators.Sequence
                || _plan.Hints.TryGetValue(c, out var h) && (h.Like != null || h.Values != null);
        }

        /// <summary>Text for comparing keys. It is stricter than most collations: case, accents and trailing spaces are ignored.</summary>
        internal static string KeyText(IEnumerable<object> values)
        {
            var sb = new StringBuilder();
            foreach (var v in values)
            {
                switch (v)
                {
                    case null: case DBNull _: sb.Append("\u0001null"); break;
                    case string s: sb.Append(Fold(s)); break;
                    case byte[] b: sb.Append(Convert.ToBase64String(b)); break;
                    case DateTime d: sb.Append(d.Ticks); break;
                    case DateTimeOffset o: sb.Append(o.UtcTicks); break;
                    case decimal m: sb.Append((m / 1.0000000000000000000000000000m).ToString("0.############################", CultureInfo.InvariantCulture)); break;
                    default: sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture)); break;
                }
                sb.Append('\u0002');
            }
            return sb.ToString();
        }

        private static string Fold(string s)
        {
            s = s.TrimEnd(' ').ToUpperInvariant();
            if (s.All(ch => ch < 128)) return s;
            var sb = new StringBuilder();
            foreach (var ch in s.Normalize(NormalizationForm.FormD))
                if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
            return sb.ToString();
        }
    }
}
