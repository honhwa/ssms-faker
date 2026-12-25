using System;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using FakeData.UI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace SsmsFakeData
{
    /// <summary>
    /// Adds "Generate Fake Data..." to the right-click menu of tables.
    /// SSMS has no supported way to extend that menu: it builds a new WinForms menu for each right-click and
    /// assigns it to the tree, and this class adds an item at that moment. Nothing here may throw into SSMS.
    /// </summary>
    internal static class ObjectExplorerMenu
    {
        private const string Tag = "SsmsFakeData.Generate";
        private static object _explorer;
        private static MethodInfo _getSelectedNodes;
        private static TreeView _tree;

        /// <summary>Returns false while Object Explorer does not exist yet.</summary>
        public static bool TryAttach()
        {
            var type = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SqlWorkbench.Interfaces")
                ?.GetType("Microsoft.SqlServer.Management.UI.VSIntegration.ObjectExplorer.IObjectExplorerService");
            if (type == null) return false;
            var explorer = Package.GetGlobalService(type);
            var tree = explorer?.GetType().GetProperty("Tree", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.IgnoreCase)
                ?.GetValue(explorer, null) as TreeView;
            if (tree == null) return false;

            _explorer = explorer;
            _tree = tree;
            _getSelectedNodes = type.GetMethod("GetSelectedNodes") ?? throw new MissingMethodException("IObjectExplorerService.GetSelectedNodes");
            tree.ContextMenuStripChanged += MenuAssigned;
            return true;
        }

        private static void MenuAssigned(object sender, EventArgs e)
        {
            try
            {
                var menu = _tree.ContextMenuStrip;
                if (menu == null || menu.Items.Cast<ToolStripItem>().Any(i => Tag.Equals(i.Tag))) return;
                var table = SelectedTable();
                if (table == null) return;

                var item = new ToolStripMenuItem("Generate Fake Data...") { Tag = Tag };
                // Let the menu close before the dialog opens.
                item.Click += (s, a) => _tree.BeginInvoke(new Action(() => Open(table)));
                var line = new ToolStripSeparator { Tag = Tag };
                // The menu can arrive empty and be filled afterwards.
                menu.Items.AddRange(menu.Items.Count == 0 ? new ToolStripItem[] { item, line } : new ToolStripItem[] { line, item });
            }
            catch (Exception ex) { SsmsFakeDataPackage.Log("The table menu could not be extended. " + ex); }
        }

        private static TableNode SelectedTable()
        {
            var args = new object[] { 0, null };
            _getSelectedNodes.Invoke(_explorer, args);
            return args[1] is Array nodes && nodes.Length == 1 ? TableNode.From(nodes.GetValue(0)) : null;
        }

        private static void Open(TableNode table)
        {
            try
            {
                using (var dialog = new GenerateDialog(new SqlDataService(table), table.Schema, table.Name))
                    dialog.ShowDialog(new Owner());
            }
            catch (Exception ex)
            {
                SsmsFakeDataPackage.Log("The dialog failed. " + ex);
                MessageBox.Show(ex.GetBaseException().Message, "Generate Fake Data", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private sealed class Owner : IWin32Window
        {
            public IntPtr Handle
            {
                get
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    var handle = IntPtr.Zero;
                    (Package.GetGlobalService(typeof(SVsUIShell)) as IVsUIShell)?.GetDialogOwnerHwnd(out handle);
                    return handle;
                }
            }
        }
    }
}
