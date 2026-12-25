using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using FakeData.Core;
using Microsoft.Data.SqlClient;
using Xunit;

/// <summary>Each test gets its own database. Set FAKEDATA_TEST_SQL to a server you may create databases on.</summary>
public sealed class Tests : IDisposable
{
    private static readonly string Server = Environment.GetEnvironmentVariable("FAKEDATA_TEST_SQL")
        ?? "Server=localhost;User Id=sa;Password=Test_1234!;TrustServerCertificate=true";
    private readonly string _name = "FakeData_" + Guid.NewGuid().ToString("N");
    private readonly SqlConnection _db;

    public Tests()
    {
        using (var master = new SqlConnection(Server)) { master.Open(); new SqlCommand("CREATE DATABASE " + _name, master).ExecuteNonQuery(); }
        _db = new SqlConnection(new SqlConnectionStringBuilder(Server) { InitialCatalog = _name, Pooling = false }.ConnectionString);
        _db.Open();
        using var s = new StreamReader(typeof(Tests).Assembly.GetManifestResourceStream("FakeData.Core.Tests.schema.sql")!);
        foreach (var batch in Regex.Split(s.ReadToEnd(), @"^GO\s*$", RegexOptions.Multiline)) Exec(batch);
    }

    public void Dispose()
    {
        _db.Dispose();
        using var master = new SqlConnection(Server);
        master.Open();
        new SqlCommand($"ALTER DATABASE {_name} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {_name}", master).ExecuteNonQuery();
    }

    private void Exec(string sql) => new SqlCommand(sql, _db).ExecuteNonQuery();
    private long N(string sql) => Convert.ToInt64(new SqlCommand(sql, _db).ExecuteScalar());
    private long Rows(string table) => N("SELECT COUNT(*) FROM " + table);

    private GenerationPlan Plan(string table, int rows, RelatedTables related = RelatedTables.None, bool clear = false)
    {
        var db = SchemaReader.Read(_db);
        var parts = table.Split('.', 2);
        var plan = GenerationPlan.Create(db, db.Find(parts[0], parts[1]), rows, related, clear);
        plan.Seed = 42;
        return plan;
    }
    private RunResult Run(GenerationPlan plan) => Engine.Run(_db, plan, null, CancellationToken.None);
    private static ColumnSetting Setting(GenerationPlan plan, string column) => plan.Find(plan.Target).Settings[plan.Target.Column(column)];

    [Fact] public void Fills_required_empty_parents()
    {
        var r = Run(Plan("Sales.Customer", 500));
        Assert.Equal(500, Rows("Sales.Customer"));
        Assert.Equal(50, Rows("dbo.Country"));
        Assert.Empty(r.Notes);
        Assert.Equal(500, N("SELECT COUNT(DISTINCT Email) FROM Sales.Customer WHERE Email LIKE '%@example.com'"));
        Assert.Equal(3, N("SELECT COUNT(DISTINCT Status) FROM Sales.Customer"));
        Assert.True(N("SELECT COUNT(DISTINCT Rating) FROM Sales.Customer") == 5);
        Assert.True(N("SELECT COUNT(*) FROM Sales.Customer WHERE BirthDate IS NULL") is > 10 and < 120);
        Assert.Equal(0, N("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_not_trusted = 1") + N("SELECT COUNT(*) FROM sys.check_constraints WHERE is_not_trusted = 1"));
    }

    [Fact] public void Existing_parents_are_used_as_they_are()
    {
        Run(Plan("dbo.Country", 5));
        Run(Plan("Sales.Customer", 50));
        Assert.Equal(5, Rows("dbo.Country"));
    }

    [Fact] public void Children_and_their_required_parents()
    {
        var plan = Plan("Sales.Customer", 200, RelatedTables.Children);
        Assert.Empty(plan.Validate());
        Run(plan);
        Assert.Equal(200, Rows("Sales.[Order]"));
        Assert.Equal(200, Rows("Sales.OrderLine"));
        Assert.Equal(200, Rows("Sales.CustomerProfile"));
        Assert.True(Rows("dbo.Product") > 0);
        Assert.Equal(200, N("SELECT COUNT(DISTINCT Num) FROM Sales.[Order]"));
    }

    [Fact] public void Clearing_also_clears_children_and_restarts_identity()
    {
        Run(Plan("Sales.Customer", 60, RelatedTables.Children));
        var plan = Plan("Sales.Customer", 20, clear: true);
        Assert.Contains(plan.Tables, t => t.Table.Name == "OrderLine" && t.Clear && t.Rows == 0);
        var r = Run(plan);
        Assert.Equal(20, Rows("Sales.Customer"));
        Assert.Equal(1, N("SELECT MIN(CustomerId) FROM Sales.Customer"));
        Assert.Equal(0, Rows("Sales.[Order]") + Rows("Sales.OrderLine") + Rows("Sales.CustomerProfile"));
        Assert.Equal(60, r.Tables.Single(t => t.Table.Name == "Customer").Deleted);
        Assert.True(Rows("dbo.Product") > 0);
        Run(Plan("Sales.Order", 3));
        Assert.Equal(1000, N("SELECT MIN(OrderId) FROM Sales.[Order]"));
    }

    [Fact] public void Clear_never_cascades_into_tables_outside_the_plan()
    {
        Run(Plan("Sales.Customer", 20, RelatedTables.Children));
        var plan = Plan("Sales.Customer", 5, clear: true);
        plan.Tables.RemoveAll(t => t.Table.Name == "CustomerProfile");
        Assert.NotEmpty(plan.Validate());
        Assert.Throws<FakeDataException>(() => Run(plan));
        Assert.Equal(20, Rows("Sales.CustomerProfile"));
        Assert.Equal(20, Rows("Sales.Customer"));
    }

    [Fact] public void Clear_spots_child_rows_added_after_the_dialog_opened()
    {
        Run(Plan("Sales.Customer", 20));
        var plan = Plan("Sales.Customer", 5, clear: true);
        Exec("INSERT Sales.CustomerProfile (CustomerId) VALUES (1)");
        Assert.Throws<FakeDataException>(() => Run(plan));
        Assert.Equal(1, Rows("Sales.CustomerProfile"));
        Assert.Equal(20, Rows("Sales.Customer"));
    }

    [Fact] public void Product_rules()
    {
        Run(Plan("dbo.Product", 2000));
        Run(Plan("dbo.Product", 500));
        Assert.Equal(2500, N("SELECT MAX(ProductId) FROM dbo.Product"));
        Assert.True(N("SELECT COUNT(DISTINCT CAST(Discount AS varchar(9))) FROM dbo.Product") > 20);
    }

    [Fact] public void Link_table_uses_every_pair_then_stops()
    {
        Run(Plan("dbo.Product", 10));
        Run(Plan("dbo.Tag", 10));
        var r = Run(Plan("dbo.ProductTag", 150));
        Assert.InRange(Rows("dbo.ProductTag"), 99, 100);
        Assert.Contains("stopped at", Assert.Single(r.Notes));
    }

    [Fact] public void One_to_one_uses_each_parent_once()
    {
        Run(Plan("Sales.Customer", 300));
        Run(Plan("Sales.CustomerProfile", 100));
        var r = Run(Plan("Sales.CustomerProfile", 500));
        Assert.Equal(300, Rows("Sales.CustomerProfile"));
        Assert.Single(r.Notes);
    }

    [Fact] public void Hierarchies_and_circles()
    {
        Run(Plan("dbo.Employee", 100));
        Assert.True(N("SELECT COUNT(*) FROM dbo.Employee WHERE ManagerId IS NOT NULL") > 50);
        Run(Plan("dbo.SelfRequired", 40));
        Assert.Equal(40, Rows("dbo.SelfRequired"));
        Run(Plan("dbo.Staff", 30, RelatedTables.ParentsAndChildren));
        Run(Plan("dbo.Dept", 30));
        Assert.True(N("SELECT COUNT(*) FROM dbo.Dept WHERE HeadId IS NOT NULL") > 10);
        Run(Plan("dbo.Staff", 7, clear: true));
        Assert.Equal(7, Rows("dbo.Staff"));
        Run(Plan("dbo.Employee", 7, clear: true));
        Assert.Equal(1, N("SELECT MIN(EmployeeId) FROM dbo.Employee"));
    }

    [Fact] public void Overlapping_composite_keys()
    {
        Run(Plan("dbo.Member", 200, RelatedTables.Parents));
        Run(Plan("dbo.Assignment", 300));
        Assert.Equal(300, Rows("dbo.Assignment"));
        Assert.True(N("SELECT COUNT(*) FROM dbo.Assignment WHERE MemberId IS NOT NULL") > 100);
    }

    [Theory] [InlineData("en")] [InlineData("ru")] [InlineData("ja")] [InlineData("de")]
    public void Every_type_and_locale(string locale)
    {
        foreach (var name in new[] { "dbo.AllTypes", "dbo.Weird ]Name's", "dbo.OnlyDefaults", "dbo.Hist", "Sales.Customer" })
        {
            var plan = Plan(name, 200);
            plan.Locale = locale;
            Run(plan);
        }
        Assert.Equal(200, Rows("dbo.AllTypes"));
        Assert.True(N("SELECT COUNT(ac) + COUNT(e) + COUNT(ab) + COUNT(w) FROM dbo.AllTypes") > 600);
        Assert.Equal(200, Rows("dbo.OnlyDefaults"));
        Run(Plan("dbo.Hist", 10, clear: true));
        Assert.Equal(10, Rows("dbo.Hist"));
    }

    [Fact] public void Every_generator_works_on_every_type_it_is_offered_for()
    {
        var plan = Plan("dbo.AllTypes", 30);
        var failures = "";
        foreach (var c in plan.Target.Columns.Where(c => c.IsWritable))
            foreach (var g in Generators.For(c).Where(g => g.Id != "fixed" && g.Id != "list"))
            {
                var s = plan.Find(plan.Target).Settings[c];
                string id = s.GeneratorId, arg = s.Argument;
                s.GeneratorId = g.Id; s.Argument = g.DefaultArgument;
                try { Engine.Preview(_db, plan, plan.Find(plan.Target), 30, CancellationToken.None); Run(plan); }
                catch (Exception ex) { failures += c + " <- " + g.Label + ": " + ex.Message + "\n"; }
                s.GeneratorId = id; s.Argument = arg;
            }
        Assert.Equal("", failures);
    }

    [Fact] public void Unreadable_rule_warns_and_impossible_rule_explains()
    {
        var plan = Plan("dbo.Complex", 10);
        Assert.Contains("CK_Complex", Assert.Single(plan.Warnings()));
        Run(plan);
        Setting(plan, "A").GeneratorId = "number"; Setting(plan, "A").Argument = "-50..-40";
        Setting(plan, "B").Argument = "1..2";
        Assert.Contains("CK_Complex", Assert.Throws<FakeDataException>(() => Run(plan)).Message);
        Assert.Equal(10, Rows("dbo.Complex"));
        Assert.Contains("CK_Imp", Assert.Throws<FakeDataException>(() => Run(Plan("dbo.Impossible", 5))).Message);
    }

    [Fact] public void Either_or_rules()
    {
        Run(Plan("dbo.Tenant", 5));
        Run(Plan("dbo.Branches", 200));
        Run(Plan("dbo.Pair", 200));
        Assert.True(N("SELECT COUNT(*) FROM dbo.Branches WHERE P IS NULL") > 0);
    }

    [Theory]
    [InlineData("ShipAddress", "street")] [InlineData("ip_address", "ip")] [InlineData("CustomerEmail", "email")] [InlineData("firstname", "firstname")]
    [InlineData("QuantityPerUnit", "word")] [InlineData("StatementText", "word")] [InlineData("HTTPUrl", "url")] [InlineData("PostalCode", "zip")]
    public void Column_names_pick_generators(string column, string generator)
    {
        var c = new ColumnModel { Name = column, SqlType = "nvarchar", MaxLength = 50 };
        var t = new TableModel { Schema = "dbo", Name = "Thing", Columns = { c } };
        Assert.Equal(generator, Generators.Suggest(t, c, null).GeneratorId);
    }

    [Fact] public void Failure_rolls_back_the_clear()
    {
        Run(Plan("Sales.Customer", 25));
        var plan = Plan("Sales.Customer", 50, clear: true);
        Setting(plan, "FirstName").GeneratorId = "fixed"; Setting(plan, "FirstName").Argument = new string('x', 60);
        Assert.Contains("doesn't fit", Assert.Throws<FakeDataException>(() => Run(plan)).Message);
        Assert.Equal(25, Rows("Sales.Customer"));
    }

    [Fact] public void Cancel_rolls_back()
    {
        Run(Plan("dbo.Tenant", 5));
        using var stop = new CancellationTokenSource();
        var progress = new Direct(p => { if (p.Done > 2000) stop.Cancel(); });
        Assert.Throws<OperationCanceledException>(() => Engine.Run(_db, Plan("dbo.Tenant", 100000, clear: true), progress, stop.Token));
        Assert.Equal(5, Rows("dbo.Tenant"));
    }
    private sealed class Direct : IProgress<RunProgress>
    {
        private readonly Action<RunProgress> _a;
        public Direct(Action<RunProgress> a) => _a = a;
        public void Report(RunProgress p) => _a(p);
    }

    [Fact] public void Nulls_defaults_and_fixed_values()
    {
        var plan = Plan("dbo.DefaultNull", 40);
        Setting(plan, "X").GeneratorId = "null";
        Setting(plan, "Y").GeneratorId = "default";
        Run(plan);
        Assert.Equal(40, N("SELECT COUNT(*) FROM dbo.DefaultNull WHERE X IS NULL AND Y = 'dflt'"));
        Setting(plan, "X").GeneratorId = "list"; Setting(plan, "X").Argument = "a, \"b,c\", \"say \"\"hi\"\"\""; Setting(plan, "X").NullPercent = 0;
        Run(plan);
        Assert.Equal(40, N("SELECT COUNT(*) FROM dbo.DefaultNull WHERE X IN ('a','b,c','say \"hi\"')"));
        Run(Plan("dbo.Filtered", 200));
        Assert.True(N("SELECT COUNT(*) FROM dbo.Filtered WHERE Ext IS NULL") > 5);
    }

    [Fact] public void Preview_writes_nothing()
    {
        var plan = Plan("Sales.OrderLine", 100);
        var data = Engine.Preview(_db, plan, plan.Find(plan.Target), 10, CancellationToken.None);
        Assert.Equal(10, data.Rows.Count);
        Assert.Equal("(new Order)", data.Rows[0]["OrderId"]);
        Assert.Equal(0, Rows("Sales.OrderLine"));
    }

    // Stand-ins with the same shape as SSMS's node and connection types.
    public interface INodeContext { string UrnPath { get; } string Context { get; } object Connection { get; } }
    public interface INodeInformation : INodeContext { string Name { get; } }
    private sealed class Node : INodeInformation
    {
        public string Urn, Path = "Server/Database/Table"; public object Info;
        string INodeContext.UrnPath => Path; string INodeContext.Context => Urn; object INodeContext.Connection => Info; string INodeInformation.Name => "x";
    }
    private sealed class ConnectionInfo { public System.Data.IDbConnection CreateConnectionObject() => new SqlConnection(Server); }

    [Fact] public void Object_explorer_node_leads_to_an_open_connection()
    {
        var urn = $"Server[@Name='S']/Database[@Name='{_name}']/Table[@Name='Weird ]Name''s' and @Schema='dbo']";
        var node = SsmsFakeData.TableNode.From(new Node { Urn = urn, Info = new ConnectionInfo() });
        Assert.Equal(("dbo", "Weird ]Name's", _name), (node.Schema, node.Name, node.Database));
        var service = new SsmsFakeData.SqlDataService(node);
        var plan = GenerationPlan.Create(service.Load(), service.Load().Find(node.Schema, node.Name), 5, RelatedTables.None, false);
        Assert.Equal(_name, plan.Database.Database);
        service.Run(plan, null, CancellationToken.None);
        Assert.Equal(5, Rows("[Weird ]]Name's]"));
        Assert.Null(SsmsFakeData.TableNode.From(new Node { Urn = urn, Path = "Server/Database/Table/Column", Info = new ConnectionInfo() }));
    }

    [Fact] public void Seed_repeats_the_data()
    {
        Run(Plan("dbo.Tenant", 20));
        var a = N("SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.Tenant");
        Run(Plan("dbo.Tenant", 20, clear: true));
        Assert.Equal(a, N("SELECT CHECKSUM_AGG(CHECKSUM(*)) FROM dbo.Tenant"));
    }

    [Fact] public void Hundred_thousand_rows()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Run(Plan("Sales.Customer", 100000));
        Assert.Equal(100000, Rows("Sales.Customer"));
        Console.WriteLine("100,000 customers in " + clock.Elapsed);
        Assert.True(clock.Elapsed.TotalSeconds < 60, clock.Elapsed.ToString());
    }
}
