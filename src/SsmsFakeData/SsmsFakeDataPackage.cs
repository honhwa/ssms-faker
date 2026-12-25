using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Task = System.Threading.Tasks.Task;

namespace SsmsFakeData
{
    /// <summary>Entry point. SSMS loads it at startup, as SsmsFakeData.pkgdef asks.</summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid("7d0e6f0b-3c52-4d0e-9a4e-52b7a1c98f31")]
    public sealed class SsmsFakeDataPackage : AsyncPackage
    {
        static SsmsFakeDataPackage() => AppDomain.CurrentDomain.AssemblyResolve += Resolve;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            // Object Explorer can appear some time later. Wait for it without holding up SSMS.
            _ = JoinableTaskFactory.RunAsync(WaitForObjectExplorerAsync);
        }

        private async Task WaitForObjectExplorerAsync()
        {
            try
            {
                for (var attempt = 0; attempt < 300; attempt++)
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync(DisposalToken);
                    if (ObjectExplorerMenu.TryAttach()) return;
                    await Task.Delay(1000, DisposalToken);
                }
                Log("Object Explorer was not found, so its menu was not extended.");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log("Object Explorer could not be extended. " + ex); }
        }

        internal static void Log(string message) => ActivityLog.TryLogError("SSMS Fake Data Generator", message);

        /// <summary>
        /// SSMS updates move Microsoft.Data.SqlClient to new versions. Whatever version SSMS has loaded is the one
        /// to use. This extension's own files are found next to it.
        /// </summary>
        private static Assembly Resolve(object sender, ResolveEventArgs e)
        {
            var name = new AssemblyName(e.Name).Name;
            var ours = name == "SsmsFakeData.Core" || name == "SsmsFakeData.UI" || name == "Bogus";
            if (!ours && name != "Microsoft.Data.SqlClient") return null;
            // Leave other extensions' lookups alone.
            var asker = e.RequestingAssembly?.GetName().Name;
            if (asker != null && !asker.StartsWith("SsmsFakeData", StringComparison.Ordinal)) return null;

            var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
            if (loaded != null) return loaded;
            var folder = ours ? Path.GetDirectoryName(typeof(SsmsFakeDataPackage).Assembly.Location) : AppDomain.CurrentDomain.BaseDirectory;
            var file = Path.Combine(folder, name + ".dll");
            return File.Exists(file) ? Assembly.LoadFrom(file) : null;
        }
    }
}
