using System;
using System.Data;
using System.Threading;
using FakeData.Core;

namespace FakeData.UI
{
    /// <summary>What the dialog needs from the database. The calls run on a background thread.</summary>
    public interface IDataService
    {
        DatabaseModel Load();
        DataTable Preview(GenerationPlan plan, TablePlan table, int rows, CancellationToken cancel);
        RunResult Run(GenerationPlan plan, IProgress<RunProgress> progress, CancellationToken cancel);
    }
}
