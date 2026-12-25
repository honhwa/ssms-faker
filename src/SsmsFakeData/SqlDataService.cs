using System;
using System.Data;
using System.Threading;
using FakeData.Core;
using FakeData.UI;
using Microsoft.Data.SqlClient;

namespace SsmsFakeData
{
    /// <summary>Runs the engine on its own connection, signed in the same way as the Object Explorer node.</summary>
    internal sealed class SqlDataService : IDataService
    {
        private readonly TableNode _table;
        public SqlDataService(TableNode table) { _table = table; }

        public DatabaseModel Load()
        {
            using (var c = Open()) return SchemaReader.Read(c);
        }

        public DataTable Preview(GenerationPlan plan, TablePlan table, int rows, CancellationToken cancel)
        {
            using (var c = Open()) return Engine.Preview(c, plan, table, rows, cancel);
        }

        public RunResult Run(GenerationPlan plan, IProgress<RunProgress> progress, CancellationToken cancel)
        {
            using (var c = Open()) return Engine.Run(c, plan, progress, cancel);
        }

        private SqlConnection Open()
        {
            var info = _table.ConnectionInfo;
            var create = info.GetType().GetMethod("CreateConnectionObject", Type.EmptyTypes)
                ?? throw new FakeDataException("This kind of connection isn't supported.");
            using (var template = create.Invoke(info, null) as SqlConnection ?? throw new FakeDataException("This kind of connection isn't supported."))
            {
                // Object Explorer connects to the server's default database, and Azure SQL can't switch afterwards.
                var settings = new SqlConnectionStringBuilder(template.ConnectionString)
                {
                    InitialCatalog = _table.Database,
                    ApplicationName = "SSMS Fake Data Generator",
                    MultipleActiveResultSets = false
                };
                var connection = new SqlConnection(settings.ConnectionString);
                try
                {
                    if (template.Credential != null) connection.Credential = template.Credential;
                    if (template.AccessToken != null) connection.AccessToken = template.AccessToken;
                    if (template.AccessTokenCallback != null) connection.AccessTokenCallback = template.AccessTokenCallback;
                    connection.Open();
                    return connection;
                }
                catch { connection.Dispose(); throw; }
            }
        }
    }
}
