using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace FakeData.Core
{
    /// <summary>What single-column CHECK constraints say about the values a column may hold.</summary>
    public sealed class ColumnHints
    {
        public List<object> Values;          // from IN lists
        public decimal? Min, Max;
        public bool MinExclusive, MaxExclusive;
        public DateTime? MinDate, MaxDate;
        public int? MinLength, MaxLength;
        public string Like;
        public bool? Null;                   // set for one side of an OR: the column must, or must not, be NULL
    }

    /// <summary>
    /// A small evaluator for the CHECK definitions SQL Server stores. It covers comparisons, IN and BETWEEN
    /// (stored as OR and AND), LIKE, IS NULL, LEN, UPPER, LOWER, GETDATE and DATEADD. Anything else does not
    /// parse, and the caller warns about it.
    /// </summary>
    public sealed class CheckExpression
    {
        private abstract class Node { }
        private sealed class Logic : Node { public bool And; public Node L, R; }
        private sealed class Not : Node { public Node X; }
        private sealed class Compare : Node { public string Op; public Node L, R; }
        private sealed class LikeNode : Node { public Node X; public string Pattern; public Regex Regex; }
        private sealed class IsNull : Node { public Node X; }
        private sealed class Literal : Node { public object Value; }
        private sealed class Col : Node { public ColumnModel Column; }
        private sealed class Func : Node { public string Name; public List<Node> Args = new List<Node>(); public string Unit; }

        private Node _root;
        public List<ColumnModel> Columns { get; } = new List<ColumnModel>();

        public static CheckExpression TryParse(string definition, TableModel table)
        {
            try
            {
                var result = new CheckExpression();
                var parser = new Parser(definition, table, result.Columns);
                result._root = parser.ParseAll();
                // Prove the tree can be evaluated before promising that it can.
                result.IsSatisfied(c => null);
                return result;
            }
            catch (FormatException) { return null; }
        }

        /// <summary>SQL semantics: a CHECK passes when it is true or unknown.</summary>
        public bool IsSatisfied(Func<ColumnModel, object> value) => Eval(_root, value) != false;

        private static bool? Eval(Node n, Func<ColumnModel, object> v)
        {
            switch (n)
            {
                case Logic l:
                    var a = Eval(l.L, v);
                    var b = Eval(l.R, v);
                    return l.And ? a & b : a | b;
                case Not x: return !Eval(x.X, v);
                case IsNull x: return Value(x.X, v) == null;
                case LikeNode x:
                    var s = Value(x.X, v);
                    return s == null ? (bool?)null : x.Regex.IsMatch(Convert.ToString(s, CultureInfo.InvariantCulture));
                case Compare c:
                    var left = Value(c.L, v);
                    var right = Value(c.R, v);
                    if (left == null || right == null) return null;
                    var order = CompareValues(left, right);
                    switch (c.Op)
                    {
                        case "=": return order == 0;
                        case "<>": return order != 0;
                        case "<": return order < 0;
                        case "<=": return order <= 0;
                        case ">": return order > 0;
                        default: return order >= 0;
                    }
                default: throw new FormatException();
            }
        }

        private static object Value(Node n, Func<ColumnModel, object> v)
        {
            switch (n)
            {
                case Literal l: return l.Value;
                case Col c: return v(c.Column);
                case Func f:
                    if (f.Name == "getdate") return DateTime.Now;
                    if (f.Name == "getutcdate") return DateTime.UtcNow;
                    var x = Value(f.Args[0], v);
                    if (f.Name == "dateadd")
                    {
                        var d = Value(f.Args[1], v);
                        if (x == null || d == null) return null;
                        var by = (int)ToDecimal(x);
                        var date = ToDate(d);
                        switch (f.Unit)
                        {
                            case "year": return date.AddYears(by);
                            case "month": return date.AddMonths(by);
                            case "day": return date.AddDays(by);
                            case "hour": return date.AddHours(by);
                            default: return date.AddMinutes(by);
                        }
                    }
                    if (x == null) return null;
                    var text = Convert.ToString(x, CultureInfo.InvariantCulture);
                    switch (f.Name)
                    {
                        case "len": return (decimal)text.TrimEnd(' ').Length;
                        case "upper": return text.ToUpperInvariant();
                        case "lower": return text.ToLowerInvariant();
                        case "ltrim": return text.TrimStart(' ');
                        default: return text.TrimEnd(' ');
                    }
                default: throw new FormatException();
            }
        }

        public static int CompareValues(object a, object b)
        {
            if (a is TimeSpan || b is TimeSpan) return ToTime(a).CompareTo(ToTime(b));
            if (IsDate(a) || IsDate(b)) return ToDate(a).CompareTo(ToDate(b));
            if (a is string sa && b is string sb)
                return string.Compare(sa.TrimEnd(' '), sb.TrimEnd(' '), StringComparison.OrdinalIgnoreCase);
            if (a is Guid || b is Guid)
                return string.Compare(a.ToString(), b.ToString(), StringComparison.OrdinalIgnoreCase);
            return ToDecimal(a).CompareTo(ToDecimal(b));
        }

        private static bool IsDate(object o) => o is DateTime || o is DateTimeOffset;

        private static TimeSpan ToTime(object o)
        {
            if (o is TimeSpan t) return t;
            if (o is string s && TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out t)) return t;
            return ToDate(o).TimeOfDay;
        }

        private static DateTime ToDate(object o)
        {
            if (o is DateTime d) return d;
            if (o is DateTimeOffset dto) return dto.DateTime;
            if (o is string s)
            {
                if (DateTime.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
                if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return d;
            }
            throw new FormatException("Not a date: " + o);
        }

        private static decimal ToDecimal(object o)
        {
            if (o is bool b) return b ? 1 : 0;
            if (o is double dbl) return dbl > 7e27 ? decimal.MaxValue : dbl < -7e27 ? decimal.MinValue : (decimal)dbl;
            if (o is float f) return ToDecimal((double)f);
            if (o is string s)
                return decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : throw new FormatException("Not a number: " + s);
            if (o is decimal || o is int || o is long || o is short || o is byte) return Convert.ToDecimal(o, CultureInfo.InvariantCulture);
            throw new FormatException("Not a number: " + o);
        }

        // ---- hints --------------------------------------------------------------------------------------

        /// <summary>Narrows the generators up front, so that most rows pass on the first try.</summary>
        public void CollectHints(Func<ColumnModel, ColumnHints> hints) => Collect(_root, hints);

        /// <summary>For "(a AND b) OR (c AND d)": what each side asks of the columns. Empty when there is no OR.</summary>
        public List<Dictionary<ColumnModel, ColumnHints>> Alternatives()
        {
            var sides = new List<Dictionary<ColumnModel, ColumnHints>>();
            void Visit(Node n)
            {
                if (n is Logic l && !l.And) { Visit(l.L); Visit(l.R); return; }
                var side = new Dictionary<ColumnModel, ColumnHints>();
                ColumnHints For(ColumnModel c) => side.TryGetValue(c, out var h) ? h : side[c] = new ColumnHints();
                Collect(n, For);
                Nulls(n, For);
                sides.Add(side);
            }
            Visit(_root);
            return sides.Count > 1 ? sides : new List<Dictionary<ColumnModel, ColumnHints>>();
        }

        private static void Nulls(Node n, Func<ColumnModel, ColumnHints> hints)
        {
            if (n is Logic l && l.And) { Nulls(l.L, hints); Nulls(l.R, hints); }
            else if (n is IsNull a && a.X is Col c) hints(c.Column).Null = true;
            else if (n is Not not && not.X is IsNull b && b.X is Col d) hints(d.Column).Null = false;
        }

        private static void Collect(Node n, Func<ColumnModel, ColumnHints> hints)
        {
            if (n is Logic l && l.And) { Collect(l.L, hints); Collect(l.R, hints); return; }

            if (n is Logic || n is Compare eq && eq.Op == "=")
            {
                var values = new List<object>();
                var col = CollectValues(n, values);
                if (col != null && values.Count > 0)
                {
                    var h = hints(col);
                    h.Values = h.Values == null ? values : h.Values.Where(x => values.Any(y => Equals(x, y))).ToList();
                    return;
                }
                // "([X] >= 1 OR [X] IS NULL)" limits X in the same way as "([X] >= 1)".
                if (n is Logic or)
                {
                    if (or.L is IsNull) Collect(or.R, hints);
                    else if (or.R is IsNull) Collect(or.L, hints);
                    return;
                }
            }

            if (n is LikeNode like && like.X is Col lc) { hints(lc.Column).Like = like.Pattern; return; }

            if (!(n is Compare c)) return;
            var target = c.L;
            var other = c.R;
            var op = c.Op;
            if (IsConstant(target)) { var t = target; target = other; other = t; op = Flip(op); }
            if (!IsConstant(other)) return;
            var bound = Value(other, _ => null);
            if (bound == null) return;

            if (target is Func f && f.Name == "len" && f.Args[0] is Col fc)
            {
                var h = hints(fc.Column);
                var len = (int)ToDecimal(bound);
                if (op == "=" || op == ">=") h.MinLength = len;
                if (op == "=" || op == "<=") h.MaxLength = len;
                if (op == ">") h.MinLength = len + 1;
                if (op == "<") h.MaxLength = len - 1;
            }
            else if (target is Col column)
            {
                var h = hints(column.Column);
                if (column.Column.Class == TypeClass.Date)
                {
                    var d = ToDate(bound);
                    if (op[0] == '>') h.MinDate = op == ">" ? d.AddDays(1) : d;
                    if (op[0] == '<' && op != "<>") h.MaxDate = op == "<" ? d.AddDays(-1) : d;
                }
                else if (column.Column.Class == TypeClass.Number)
                {
                    var d = ToDecimal(bound);
                    if (op[0] == '>') { h.Min = d; h.MinExclusive = op == ">"; }
                    if (op[0] == '<' && op != "<>") { h.Max = d; h.MaxExclusive = op == "<"; }
                }
            }
        }

        private static ColumnModel CollectValues(Node n, List<object> values)
        {
            if (n is Logic l && !l.And)
            {
                var a = l.L is IsNull ? null : CollectValues(l.L, values);
                var b = l.R is IsNull ? null : CollectValues(l.R, values);
                if (a == null && !(l.L is IsNull) || b == null && !(l.R is IsNull)) return null;
                if (a != null && b != null && a != b) return null;
                return a ?? b;
            }
            if (n is Compare c && c.Op == "=" && IsConstant(c.R))
            {
                var target = c.L is Func f && (f.Name == "upper" || f.Name == "lower") ? f.Args[0] : c.L;
                if (target is Col col) { values.Add(Value(c.R, _ => null)); return col.Column; }
            }
            return null;
        }

        private static bool IsConstant(Node n) => n is Literal || n is Func f && f.Args.All(IsConstant);
        private static string Flip(string op) => op.Replace('<', '#').Replace('>', '<').Replace('#', '>').Replace("><", "<>");

        // ---- parser -------------------------------------------------------------------------------------

        public static Regex LikeToRegex(string pattern)
        {
            var sb = new StringBuilder("^");
            for (var i = 0; i < pattern.Length; i++)
            {
                var ch = pattern[i];
                if (ch == '%') sb.Append(".*");
                else if (ch == '_') sb.Append('.');
                else if (ch == '[')
                {
                    var end = pattern.IndexOf(']', i + 1);
                    if (end < 0) throw new FormatException();
                    sb.Append('[').Append(pattern.Substring(i + 1, end - i - 1).Replace("\\", "\\\\").Replace("[", "\\[")).Append(']');
                    i = end;
                }
                else sb.Append(Regex.Escape(ch.ToString()));
            }
            try { return new Regex(sb.Append('$').ToString(), RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant); }
            catch (ArgumentException) { throw new FormatException(); }
        }

        private sealed class Parser
        {
            private static readonly Regex Tokens = new Regex(
                @"\s*(?:(?<col>\[(?:[^\]]|\]\])+\])|(?<str>N?'(?:[^']|'')*')|(?<num>\d+(?:\.\d*)?(?:[eE][+-]?\d+)?|\.\d+)|(?<word>[A-Za-z_]\w*)|(?<op><=|>=|<>|!=|[=<>(),\-+*/.]))",
                RegexOptions.Compiled);

            private readonly List<Tuple<string, string>> _t = new List<Tuple<string, string>>();
            private readonly TableModel _table;
            private readonly List<ColumnModel> _columns;
            private int _i;

            public Parser(string text, TableModel table, List<ColumnModel> columns)
            {
                _table = table;
                _columns = columns;
                var at = 0;
                text = text.TrimEnd();
                while (at < text.Length)
                {
                    var m = Tokens.Match(text, at);
                    if (!m.Success || m.Index != at) throw new FormatException();
                    at += m.Length;
                    foreach (var kind in new[] { "col", "str", "num", "word", "op" })
                        if (m.Groups[kind].Success) _t.Add(Tuple.Create(kind, m.Groups[kind].Value));
                }
            }

            private string Kind => _i < _t.Count ? _t[_i].Item1 : "end";
            private string Text => _i < _t.Count ? _t[_i].Item2 : "";
            private bool Is(string text) => Kind != "str" && Kind != "col" && string.Equals(Text, text, StringComparison.OrdinalIgnoreCase);
            private bool Take(string text) { if (!Is(text)) return false; _i++; return true; }
            private void Expect(string text) { if (!Take(text)) throw new FormatException(); }

            public Node ParseAll()
            {
                var n = Or();
                if (Kind != "end" || !IsCondition(n)) throw new FormatException();
                return n;
            }

            private static bool IsCondition(Node n) => n is Logic || n is Not || n is Compare || n is LikeNode || n is IsNull;
            private static Node Condition(Node n) => IsCondition(n) ? n : throw new FormatException();
            private static Node Scalar(Node n) => IsCondition(n) ? throw new FormatException() : n;

            private Node Or()
            {
                var n = And();
                while (Take("OR")) n = new Logic { L = Condition(n), R = Condition(And()) };
                return n;
            }

            private Node And()
            {
                var n = Unary();
                while (Take("AND")) n = new Logic { And = true, L = Condition(n), R = Condition(Unary()) };
                return n;
            }

            private Node Unary() => Take("NOT") ? new Not { X = Condition(Unary()) } : Predicate();

            private Node Predicate()
            {
                var left = Operand();
                if (IsCondition(left)) return left;
                foreach (var op in new[] { "<=", ">=", "<>", "!=", "=", "<", ">" })
                    if (Take(op)) return new Compare { Op = op == "!=" ? "<>" : op, L = left, R = Scalar(Operand()) };
                if (Take("IS"))
                {
                    var not = Take("NOT");
                    Expect("NULL");
                    return not ? new Not { X = new IsNull { X = left } } : (Node)new IsNull { X = left };
                }
                var negate = Take("NOT");
                if (Take("LIKE"))
                {
                    if (!(Operand() is Literal lit) || !(lit.Value is string pattern)) throw new FormatException();
                    if (Is("ESCAPE")) throw new FormatException();
                    var like = new LikeNode { X = left, Pattern = pattern, Regex = LikeToRegex(pattern) };
                    return negate ? new Not { X = like } : (Node)like;
                }
                if (negate) throw new FormatException();
                return left;
            }

            private Node Operand()
            {
                if (Take("("))
                {
                    var n = Or();
                    Expect(")");
                    return n;
                }
                if (Take("-"))
                {
                    if (Operand() is Literal l && l.Value is decimal d) return new Literal { Value = -d };
                    throw new FormatException();
                }
                var text = Text;
                switch (Kind)
                {
                    case "num":
                        _i++;
                        return new Literal { Value = decimal.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture) };
                    case "str":
                        _i++;
                        return new Literal { Value = text.Substring(text.IndexOf('\'') + 1, text.Length - text.IndexOf('\'') - 2).Replace("''", "'") };
                    case "col":
                        _i++;
                        if (Is(".")) throw new FormatException();   // schema-qualified function call
                        var column = _table.Column(text.Substring(1, text.Length - 2).Replace("]]", "]")) ?? throw new FormatException();
                        if (column.Class == TypeClass.Unsupported || column.Class == TypeClass.Binary) throw new FormatException();
                        if (!_columns.Contains(column)) _columns.Add(column);
                        return new Col { Column = column };
                    case "word":
                        _i++;
                        return Function(text.ToLowerInvariant());
                    default: throw new FormatException();
                }
            }

            private Node Function(string name)
            {
                switch (name)
                {
                    case "getdate": case "sysdatetime": case "current_timestamp":
                        if (Take("(")) Expect(")");
                        return new Func { Name = "getdate" };
                    case "getutcdate": case "sysutcdatetime":
                        Expect("("); Expect(")");
                        return new Func { Name = "getutcdate" };
                    case "len": case "upper": case "lower": case "ltrim": case "rtrim":
                        Expect("(");
                        var f = new Func { Name = name };
                        f.Args.Add(Scalar(Or()));
                        Expect(")");
                        return f;
                    case "dateadd":
                        Expect("(");
                        var unit = Text.ToLowerInvariant();
                        _i++;
                        if (Array.IndexOf(new[] { "year", "month", "day", "hour", "minute" }, unit) < 0) throw new FormatException();
                        Expect(",");
                        var add = new Func { Name = name, Unit = unit };
                        add.Args.Add(Scalar(Or()));
                        Expect(",");
                        add.Args.Add(Scalar(Or()));
                        Expect(")");
                        return add;
                    default: throw new FormatException();
                }
            }
        }
    }
}
