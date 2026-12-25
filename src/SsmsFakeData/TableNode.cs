using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace SsmsFakeData
{
    /// <summary>The table an Object Explorer node stands for, and the connection the node belongs to.</summary>
    internal sealed class TableNode
    {
        public string Database;
        public string Schema;
        public string Name;
        /// <summary>SSMS's SqlConnectionInfo, which knows how this server was signed in to.</summary>
        public object ConnectionInfo;

        public static TableNode From(object node)
        {
            if (node == null || !string.Equals(Get(node, "UrnPath") as string, "Server/Database/Table", StringComparison.OrdinalIgnoreCase)) return null;
            var table = Parse(Get(node, "Context") as string);
            if (table != null) table.ConnectionInfo = Get(node, "Connection");
            return table?.ConnectionInfo == null ? null : table;
        }

        /// <summary>Reads "Server[@Name='S']/Database[@Name='D']/Table[@Name='T' and @Schema='dbo']". Quotes in names are doubled.</summary>
        public static TableNode Parse(string urn)
        {
            const string quoted = @"'((?:[^']|'')*)'";
            var m = Regex.Match(urn ?? "", @"/Database\[@Name=" + quoted + @"\]/Table\[(.*)\]$", RegexOptions.Singleline);
            if (!m.Success) return null;
            string Attribute(string name)
            {
                var a = Regex.Match(m.Groups[2].Value, "(?:^| and )@" + name + "=" + quoted, RegexOptions.Singleline);
                return a.Success ? a.Groups[1].Value.Replace("''", "'") : null;
            }
            var table = Attribute("Name");
            return table == null ? null : new TableNode { Database = m.Groups[1].Value.Replace("''", "'"), Name = table, Schema = Attribute("Schema") ?? "dbo" };
        }

        // The members are looked up on the interfaces because SSMS's node class is internal.
        private static object Get(object node, string property) =>
            node.GetType().GetInterfaces().Where(i => i.Name == "INodeContext" || i.Name == "INodeInformation")
                .Select(i => i.GetProperty(property)).FirstOrDefault(p => p != null)?.GetValue(node, null);
    }
}
