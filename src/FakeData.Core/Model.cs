using System;
using System.Collections.Generic;
using System.Linq;

namespace FakeData.Core
{
    /// <summary>An error whose message is written for the person using the dialog.</summary>
    public sealed class FakeDataException : Exception
    {
        public FakeDataException(string message, Exception inner = null) : base(message, inner) { }
    }

    public enum TypeClass { Text, Number, Date, Time, Bool, Guid, Binary, Xml, Unsupported }

    public sealed class ColumnModel
    {
        public string Name;
        public int Ordinal;
        public string SqlType;       // base type name, lower case
        public int MaxLength;        // characters for text, bytes for binary, -1 for max
        public int Precision;
        public int Scale;
        public bool IsNullable;
        public bool IsIdentity;
        public bool IsComputed;      // computed, rowversion, or maintained by the server
        public string DefaultDefinition;
        public bool IsForeignKey;

        public bool HasDefault => DefaultDefinition != null;
        public bool IsWritable => !IsIdentity && !IsComputed;

        public TypeClass Class
        {
            get
            {
                switch (SqlType)
                {
                    case "char": case "varchar": case "nchar": case "nvarchar": case "text": case "ntext":
                    case "sql_variant": case "json":
                        return TypeClass.Text;
                    case "tinyint": case "smallint": case "int": case "bigint": case "decimal": case "numeric":
                    case "money": case "smallmoney": case "float": case "real":
                        return TypeClass.Number;
                    case "date": case "datetime": case "datetime2": case "smalldatetime": case "datetimeoffset":
                        return TypeClass.Date;
                    case "time": return TypeClass.Time;
                    case "bit": return TypeClass.Bool;
                    case "uniqueidentifier": return TypeClass.Guid;
                    case "binary": case "varbinary": case "image": return TypeClass.Binary;
                    case "xml": return TypeClass.Xml;
                    default: return TypeClass.Unsupported;
                }
            }
        }

        public bool IsWholeNumber => SqlType == "tinyint" || SqlType == "smallint" || SqlType == "int" || SqlType == "bigint"
            || ((SqlType == "decimal" || SqlType == "numeric") && Scale == 0);

        public string TypeDisplay
        {
            get
            {
                switch (SqlType)
                {
                    case "char": case "varchar": case "nchar": case "nvarchar": case "binary": case "varbinary":
                        return SqlType + "(" + (MaxLength < 0 ? "max" : MaxLength.ToString()) + ")";
                    case "decimal": case "numeric":
                        return SqlType + "(" + Precision + "," + Scale + ")";
                    default: return SqlType;
                }
            }
        }

        public override string ToString() => Name + " " + TypeDisplay;
    }

    public sealed class ForeignKey
    {
        public string Name;
        public TableModel Table;          // the referencing (child) table
        public TableModel Referenced;     // the referenced (parent) table
        public List<ColumnModel> Columns = new List<ColumnModel>();
        public List<ColumnModel> ReferencedColumns = new List<ColumnModel>();

        public bool IsSelfReference => ReferenceEquals(Table, Referenced);
        /// <summary>A row can be inserted with no parent when any of the key's columns accepts NULL.</summary>
        public bool IsOptional => Columns.Any(c => c.IsNullable);
    }

    public sealed class UniqueKey
    {
        public string Name;
        public bool IsPrimaryKey;
        public bool IsFiltered;
        public List<ColumnModel> Columns = new List<ColumnModel>();
    }

    public sealed class CheckConstraint
    {
        public string Name;
        public string Definition;
        public CheckExpression Expression;   // null when the definition uses T-SQL this tool cannot evaluate
    }

    public sealed class TableModel
    {
        public int ObjectId;
        public string Schema;
        public string Name;
        public long RowCount;
        public bool IsTemporal;
        public bool HasTriggers;
        public string UnsupportedReason;
        public List<ColumnModel> Columns = new List<ColumnModel>();
        public List<ForeignKey> ForeignKeys = new List<ForeignKey>();
        public List<ForeignKey> ReferencedBy = new List<ForeignKey>();
        public List<UniqueKey> UniqueKeys = new List<UniqueKey>();
        public List<CheckConstraint> Checks = new List<CheckConstraint>();

        public string FullName => Schema + "." + Name;
        public string Quoted => Sql.Quote(Schema) + "." + Sql.Quote(Name);
        public ColumnModel Column(string name) =>
            Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        public override string ToString() => FullName;
    }

    public sealed class DatabaseModel
    {
        public string Server;
        public string Database;
        public List<TableModel> Tables = new List<TableModel>();

        public TableModel Find(string schema, string name) =>
            Tables.FirstOrDefault(t => t.Schema == schema && t.Name == name)
            ?? Tables.FirstOrDefault(t => string.Equals(t.Schema, schema, StringComparison.OrdinalIgnoreCase)
                                       && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    public static class Sql
    {
        public static string Quote(string identifier) => "[" + identifier.Replace("]", "]]") + "]";
        public static string List(IEnumerable<ColumnModel> columns) => string.Join(", ", columns.Select(c => Quote(c.Name)));
    }
}
