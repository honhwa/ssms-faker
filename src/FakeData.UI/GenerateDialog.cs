using System;
using System.Collections.Generic;
using System.Data;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using FakeData.Core;

namespace FakeData.UI
{
    public sealed class GenerateDialog : Form
    {
        private const string Title = "Generate Fake Data";
        private const int PreviewRows = 20;

        private readonly IDataService _service;
        private readonly string _schema, _table;
        private GenerationPlan _plan;
        private bool _loading = true;          // ignore control events while the dialog fills itself in
        private CancellationTokenSource _running;

        private readonly Label _heading = new Label { AutoSize = true, UseMnemonic = false };
        private readonly Label _subheading = new Label { AutoSize = true, UseMnemonic = false, ForeColor = SystemColors.GrayText };
        private readonly NumericUpDown _rows = new NumericUpDown { Minimum = 0, Maximum = 10000000, Value = 100, ThousandsSeparator = true, Width = 110 };
        private readonly ComboBox _related = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
        private readonly CheckBox _clear = new CheckBox { Text = "&Delete existing rows first", AutoSize = true };
        private readonly ComboBox _locale = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
        private readonly TextBox _seed = new TextBox { Width = 110 };
        private readonly CheckBox _triggers = new CheckBox { Text = "&Fire insert triggers", AutoSize = true };
        private readonly TabControl _tabs = new TabControl { Dock = DockStyle.Fill };
        private readonly DataGridView _tables = NewGrid();
        private readonly DataGridView _columns = NewGrid();
        private readonly DataGridView _preview = NewGrid();
        private readonly ComboBox _columnsFor = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
        private readonly ComboBox _previewFor = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
        private readonly Button _refresh = new Button { Text = "&Refresh", AutoSize = true };
        private readonly TextBox _status = new TextBox { Multiline = true, ReadOnly = true, BorderStyle = BorderStyle.None, Dock = DockStyle.Fill, TabStop = false };
        private readonly ProgressBar _progress = new ProgressBar { Dock = DockStyle.Fill, Maximum = 1000, Visible = false };
        private readonly Button _generate = new Button { Text = "&Generate", AutoSize = true, MinimumSize = new Size(100, 28), Enabled = false };
        private readonly Button _close = new Button { Text = "Close", AutoSize = true, MinimumSize = new Size(100, 28) };
        private readonly TableLayoutPanel _options = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, ColumnCount = 5 };

        public GenerateDialog(IDataService service, string schema, string table)
        {
            _service = service;
            _schema = schema;
            _table = table;
            Text = Title;
            Font = SystemFonts.MessageBoxFont;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(860, 640);
            MinimumSize = new Size(720, 520);
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            MinimizeBox = false;
            ShowIcon = false;
            Build();
            Load += async (s, e) => await LoadSchemaAsync();
        }

        // ---- layout -------------------------------------------------------------------------------------

        private static DataGridView NewGrid() => new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            RowHeadersVisible = false,
            BackgroundColor = SystemColors.Window,
            BorderStyle = BorderStyle.None,
            EditMode = DataGridViewEditMode.EditOnEnter,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize
        };

        private static Label Caption(string text) => new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 8, 6) };

        private void Build()
        {
            _heading.Font = new Font(Font.FontFamily, Font.Size * 1.4f, FontStyle.Bold);
            _heading.Text = _schema + "." + _table;
            _subheading.Text = "Reading the database...";

            _related.Items.AddRange(new object[] { "Only this table", "Also parent tables", "Also child tables", "Also parent and child tables" });
            _related.SelectedIndex = 0;
            _locale.Items.AddRange(Bogus.Database.GetAllLocales().OrderBy(x => x, StringComparer.Ordinal).Cast<object>().ToArray());
            _locale.SelectedItem = "en";

            foreach (var c in new Control[] { _rows, _related, _clear, _locale, _seed, _triggers }) c.Anchor = AnchorStyles.Left;
            for (var i = 0; i < 4; i++) _options.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            _options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _options.Controls.Add(Caption("Rows to &add"), 0, 0);
            _options.Controls.Add(_rows, 1, 0);
            _options.Controls.Add(Caption("Re&lated tables"), 2, 0);
            _options.Controls.Add(_related, 3, 0);
            _options.Controls.Add(Caption("Lan&guage"), 0, 1);
            _options.Controls.Add(_locale, 1, 1);
            _options.Controls.Add(Caption("&Seed (same data each time)"), 2, 1);
            _options.Controls.Add(_seed, 3, 1);
            _clear.Margin = _triggers.Margin = new Padding(3, 6, 24, 8);
            var checks = Bar(_clear, _triggers);
            checks.Padding = checks.Margin = new Padding(0);
            _options.Controls.Add(checks, 0, 2);
            _options.SetColumnSpan(checks, 5);

            AddText(_tables, "table", "Table", 40, true);
            AddText(_tables, "role", "Why it's here", 32, true);
            AddText(_tables, "now", "Rows now", 14, true).DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            AddText(_tables, "add", "Rows to add", 14, false).DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
            _tables.Columns.Add(new DataGridViewCheckBoxColumn { Name = "clear", HeaderText = "Delete rows first", FillWeight = 16, SortMode = DataGridViewColumnSortMode.NotSortable });

            AddText(_columns, "column", "Column", 24, true);
            AddText(_columns, "type", "Type", 18, true);
            _columns.Columns.Add(new DataGridViewComboBoxColumn { Name = "generator", HeaderText = "Fill with", FillWeight = 26, DisplayStyle = DataGridViewComboBoxDisplayStyle.ComboBox, FlatStyle = FlatStyle.Flat, SortMode = DataGridViewColumnSortMode.NotSortable });
            AddText(_columns, "argument", "Options", 26, false);
            AddText(_columns, "nulls", "NULL %", 9, false).DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;

            _preview.ReadOnly = true;
            _preview.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;

            _tabs.TabPages.Add(Page("Tables", null, _tables));
            _tabs.TabPages.Add(Page("Columns", Bar(Caption("Table"), _columnsFor), _columns));
            _tabs.TabPages.Add(Page("Preview", Bar(Caption("Table"), _previewFor, _refresh), _preview));

            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Anchor = AnchorStyles.Right | AnchorStyles.Bottom, WrapContents = false, Margin = new Padding(0) };
            buttons.Controls.Add(_close);
            buttons.Controls.Add(_generate);

            var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = new Padding(0) };
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 14));
            bottom.Controls.Add(_status, 0, 0);
            bottom.Controls.Add(buttons, 1, 0);
            bottom.Controls.Add(_progress, 0, 1);
            bottom.SetRowSpan(buttons, 2);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(12), ColumnCount = 1, RowCount = 5 };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
            root.Controls.Add(_heading, 0, 0);
            root.Controls.Add(_subheading, 0, 1);
            root.Controls.Add(_options, 0, 2);
            root.Controls.Add(_tabs, 0, 3);
            root.Controls.Add(bottom, 0, 4);
            Controls.Add(root);
            _options.Enabled = _tabs.Enabled = false;

            CancelButton = _close;
            _close.Click += (s, e) => { if (_running != null) { _running.Cancel(); Say("Canceling..."); } else Close(); };
            _generate.Click += async (s, e) => await RunAsync();
            _refresh.Click += async (s, e) => await PreviewAsync();
            _rows.ValueChanged += (s, e) => Rebuild();
            _related.SelectedIndexChanged += (s, e) => Rebuild();
            _clear.CheckedChanged += (s, e) => Rebuild();
            _columnsFor.SelectedIndexChanged += (s, e) => { if (!_loading) ShowColumns(); };
            _previewFor.SelectedIndexChanged += async (s, e) => { if (!_loading) await PreviewAsync(); };
            _tabs.SelectedIndexChanged += async (s, e) => { if (_tabs.SelectedIndex == 2) await PreviewAsync(); };

            // Check boxes and lists apply at once rather than when the cell loses focus.
            foreach (var grid in new[] { _tables, _columns })
            {
                grid.CurrentCellDirtyStateChanged += (s, e) =>
                {
                    if (grid.IsCurrentCellDirty && !(grid.CurrentCell is DataGridViewTextBoxCell)) grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
                };
                grid.DataError += (s, e) => e.ThrowException = false;
            }
            _tables.CellValueChanged += TableEdited;
            _columns.CellValueChanged += ColumnEdited;
        }

        private static DataGridViewColumn AddText(DataGridView grid, string name, string header, int weight, bool readOnly)
        {
            var c = new DataGridViewTextBoxColumn { Name = name, HeaderText = header, FillWeight = weight, ReadOnly = readOnly, SortMode = DataGridViewColumnSortMode.NotSortable };
            grid.Columns.Add(c);
            return c;
        }

        private static Control Bar(params Control[] controls)
        {
            var bar = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Top, WrapContents = false, Padding = new Padding(3) };
            bar.Controls.AddRange(controls);
            return bar;
        }

        private static TabPage Page(string text, Control top, Control fill)
        {
            var page = new TabPage(text) { UseVisualStyleBackColor = true };
            page.Controls.Add(fill);
            if (top != null) page.Controls.Add(top);
            return page;
        }

        // ---- state --------------------------------------------------------------------------------------

        private sealed class TableItem
        {
            public TablePlan Plan;
            public override string ToString() => Plan.Table.FullName;
        }

        private async Task LoadSchemaAsync()
        {
            try
            {
                UseWaitCursor = true;
                var db = await Task.Run(() => _service.Load());
                if (IsDisposed) return;
                var target = db.Find(_schema, _table) ?? throw new FakeDataException("The table " + _schema + "." + _table + " was not found in " + db.Database + ".");
                _plan = GenerationPlan.Create(db, target, (int)_rows.Value, RelatedTables.None, false);
                _subheading.Text = db.Database + " on " + db.Server;
                _options.Enabled = _tabs.Enabled = true;
                _loading = false;
                ShowPlan();
            }
            catch (Exception ex) { if (!IsDisposed) Say(Describe(ex), true); }
            finally { UseWaitCursor = false; }
        }

        private void Rebuild()
        {
            if (_loading) return;
            _plan.Rebuild((int)_rows.Value, (RelatedTables)_related.SelectedIndex, _clear.Checked);
            ShowPlan();
        }

        private void ShowPlan()
        {
            _loading = true;
            _tables.Rows.Clear();
            foreach (var p in _plan.Tables)
            {
                var i = _tables.Rows.Add(p.Table.FullName, Why(p), p.Table.RowCount.ToString("N0"), p.Rows.ToString("N0"), p.Clear);
                _tables.Rows[i].Tag = p;
            }
            foreach (var list in new[] { _columnsFor, _previewFor })
            {
                var before = (list.SelectedItem as TableItem)?.Plan;
                list.Items.Clear();
                foreach (var p in _plan.Tables) list.Items.Add(new TableItem { Plan = p });
                list.SelectedIndex = Math.Max(0, _plan.Tables.IndexOf(before));
            }
            _loading = false;
            ShowColumns();
            ShowProblems();
        }

        private static string Why(TablePlan p)
        {
            switch (p.Role)
            {
                case TableRole.Selected: return "Selected";
                case TableRole.Parent: return p.Table.RowCount == 0 ? "Parent, empty now" : "Parent";
                case TableRole.Child: return "Child";
                default: return "Has rows that block the delete";
            }
        }

        private void ShowProblems()
        {
            var errors = _plan.Validate();
            _generate.Enabled = errors.Count == 0 && _running == null;
            if (errors.Count > 0) { Say(string.Join(Environment.NewLine, errors), true); return; }
            var clears = _plan.Tables.Where(p => p.Clear && p.Table.RowCount > 0).ToList();
            var text = new StringBuilder("Ready to add " + _plan.Tables.Sum(p => (long)p.Rows).ToString("N0") + " rows to "
                + Count(_plan.Tables.Count(p => p.Rows > 0), "table") + ".");
            if (clears.Count > 0) text.Append(" All rows in ").Append(Count(clears.Count, "table")).Append(" will be deleted first.");
            foreach (var w in _plan.Warnings()) text.AppendLine().Append(w);
            Say(text.ToString());
        }

        private static string Count(int n, string noun) => n + " " + noun + (n == 1 ? "" : "s");

        private void ShowColumns()
        {
            _loading = true;
            _columns.Rows.Clear();
            if (_columnsFor.SelectedItem is TableItem item)
            {
                foreach (var c in item.Plan.Table.Columns)
                {
                    var i = _columns.Rows.Add();
                    var row = _columns.Rows[i];
                    row.Tag = c;
                    row.Cells["column"].Value = c.Name;
                    row.Cells["type"].Value = c.TypeDisplay + (c.IsNullable ? ", null" : "");
                    var cell = (DataGridViewComboBoxCell)row.Cells["generator"];
                    if (!c.IsWritable)
                    {
                        var text = c.IsIdentity ? "Identity (set by SQL Server)" : "Computed (set by SQL Server)";
                        cell.DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing;
                        cell.Items.Add(text);
                        cell.Value = text;
                        row.ReadOnly = true;
                        row.DefaultCellStyle.ForeColor = SystemColors.GrayText;
                        continue;
                    }
                    var s = item.Plan.Settings[c];
                    foreach (var g in Generators.For(c)) cell.Items.Add(g.Label);
                    cell.Value = Generators.Get(s.GeneratorId).Label;
                    ShowSetting(row, c, s);
                }
            }
            _loading = false;
        }

        private static void ShowSetting(DataGridViewRow row, ColumnModel c, ColumnSetting s)
        {
            var hint = Generators.Get(s.GeneratorId).ArgumentHint;
            var argument = row.Cells["argument"];
            argument.Value = hint == null ? "" : s.Argument;
            argument.ReadOnly = hint == null;
            argument.ToolTipText = hint ?? "";
            argument.Style.BackColor = hint == null ? SystemColors.Control : SystemColors.Window;
            var nulls = row.Cells["nulls"];
            var canBeNull = c.IsNullable && s.GeneratorId != Generators.Default && s.GeneratorId != Generators.Null;
            nulls.Value = canBeNull ? s.NullPercent.ToString("0.##") : "";
            nulls.ReadOnly = !canBeNull;
            nulls.Style.BackColor = canBeNull ? SystemColors.Window : SystemColors.Control;
        }

        private void TableEdited(object sender, DataGridViewCellEventArgs e)
        {
            if (_loading || e.RowIndex < 0) return;
            var row = _tables.Rows[e.RowIndex];
            var p = (TablePlan)row.Tag;
            if (_tables.Columns[e.ColumnIndex].Name == "add")
            {
                if (int.TryParse(Convert.ToString(row.Cells["add"].Value), NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var n) && n >= 0 && n <= _rows.Maximum)
                    p.Rows = n;
            }
            else if (_tables.Columns[e.ColumnIndex].Name == "clear") p.Clear = Convert.ToBoolean(row.Cells["clear"].Value);
            // Keep the two boxes at the top in step with the selected table's row.
            _loading = true;
            if (p.Table == _plan.Target) { _rows.Value = p.Rows; _clear.Checked = p.Clear; }
            _loading = false;
            _plan.Complete(Math.Max(1, (int)_rows.Value));
            // The grid can't be refilled while it is still handling this edit.
            BeginInvoke(new Action(ShowPlan));
        }

        private void ColumnEdited(object sender, DataGridViewCellEventArgs e)
        {
            if (_loading || e.RowIndex < 0 || !(_columnsFor.SelectedItem is TableItem item)) return;
            var row = _columns.Rows[e.RowIndex];
            var c = (ColumnModel)row.Tag;
            var s = item.Plan.Settings[c];
            switch (_columns.Columns[e.ColumnIndex].Name)
            {
                case "generator":
                    var id = Generators.All.FirstOrDefault(g => g.Label == row.Cells["generator"].Value as string)?.Id;
                    if (id == null || id == s.GeneratorId) return;
                    s.GeneratorId = id;
                    s.Argument = Generators.Get(id).DefaultArgument;
                    break;
                case "argument": s.Argument = Convert.ToString(row.Cells["argument"].Value); break;
                case "nulls":
                    if (double.TryParse(Convert.ToString(row.Cells["nulls"].Value).TrimEnd('%', ' '), out var percent) && percent >= 0 && percent <= 100) s.NullPercent = percent;
                    break;
            }
            _loading = true;
            ShowSetting(row, c, s);
            _loading = false;
            ShowProblems();
        }

        private bool ReadOptions()
        {
            _tables.EndEdit();
            _columns.EndEdit();
            var _ = _rows.Value;   // reading it commits a number that is still being typed
            _plan.Locale = (string)_locale.SelectedItem;
            _plan.FireTriggers = _triggers.Checked;
            _plan.Seed = null;
            if (_seed.Text.Trim().Length == 0) return true;
            if (int.TryParse(_seed.Text.Trim(), out var seed)) { _plan.Seed = seed; return true; }
            Say("The seed must be a whole number, or empty for different data each time.", true);
            _seed.Focus();
            return false;
        }

        // ---- work ---------------------------------------------------------------------------------------

        private async Task PreviewAsync()
        {
            if (_plan == null || _running != null || !(_previewFor.SelectedItem is TableItem item) || !ReadOptions()) return;
            _running = new CancellationTokenSource();
            Busy(true);
            try
            {
                var token = _running.Token;
                var data = await Task.Run(() => _service.Preview(_plan, item.Plan, PreviewRows, token));
                if (IsDisposed) return;
                _preview.DataSource = data;
                foreach (DataGridViewColumn c in _preview.Columns) { c.SortMode = DataGridViewColumnSortMode.NotSortable; c.Width = 130; }
                Say("Sample rows only. Nothing has been written.");
            }
            catch (OperationCanceledException) { if (!IsDisposed) Say("Preview canceled."); }
            catch (Exception ex) { if (!IsDisposed) Say(Describe(ex), true); }
            finally { _running = null; if (!IsDisposed) Busy(false); }
        }

        private async Task RunAsync()
        {
            if (_plan == null || _running != null || !ReadOptions()) return;
            if (_plan.Validate().Count > 0) { ShowProblems(); return; }
            if (!ConfirmDelete()) return;

            _running = new CancellationTokenSource();
            Busy(true);
            _progress.Value = 0;
            _progress.Visible = true;
            var progress = new Progress<RunProgress>(p =>
            {
                if (IsDisposed || _running == null || _running.IsCancellationRequested) return;
                Say(p.Message + "... " + p.Done.ToString("N0") + " of " + p.Total.ToString("N0") + " rows");
                _progress.Value = p.Total == 0 ? 0 : (int)Math.Min(1000, p.Done * 1000 / p.Total);
            });
            try
            {
                var token = _running.Token;
                var result = await Task.Run(() => _service.Run(_plan, progress, token));
                _running = null;
                if (IsDisposed) return;
                ShowPlan();
                Say(Summary(result));
            }
            catch (OperationCanceledException) { _running = null; if (!IsDisposed) Say("Canceled. Nothing was changed."); }
            catch (Exception ex) { _running = null; if (!IsDisposed) Say("Nothing was changed. " + Describe(ex), true); }
            finally { _running = null; if (!IsDisposed) { Busy(false); _progress.Visible = false; } }
        }

        private bool ConfirmDelete()
        {
            var clears = _plan.Tables.Where(p => p.Clear && p.Table.RowCount > 0).ToList();
            if (clears.Count == 0) return true;
            var shown = clears.Take(15).Select(p => "    " + p.Table.FullName + "  (" + p.Table.RowCount.ToString("N0") + " rows)");
            var more = clears.Count > 15 ? Environment.NewLine + "    and " + (clears.Count - 15) + " more" : "";
            return MessageBox.Show(this,
                "This permanently deletes every row in:" + Environment.NewLine + Environment.NewLine
                + string.Join(Environment.NewLine, shown) + more + Environment.NewLine + Environment.NewLine
                + "Database: " + _plan.Database.Database + Environment.NewLine + "Server: " + _plan.Database.Server + Environment.NewLine + Environment.NewLine
                + "Delete these rows and generate new data?",
                Title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private static string Summary(RunResult r)
        {
            var text = new StringBuilder("Done in " + r.Elapsed.TotalSeconds.ToString("0.0") + " seconds.");
            foreach (var t in r.Tables)
                text.AppendLine().Append(t.Table.FullName).Append(": ").Append(t.Inserted.ToString("N0")).Append(" added")
                    .Append(t.Deleted > 0 ? ", " + t.Deleted.ToString("N0") + " deleted" : "");
            foreach (var n in r.Notes) text.AppendLine().Append(n);
            return text.ToString();
        }

        private void Busy(bool busy)
        {
            _options.Enabled = _tabs.Enabled = !busy;
            _generate.Enabled = !busy && _plan.Validate().Count == 0;
            _close.Text = busy ? "Cancel" : "Close";
            UseWaitCursor = busy;
        }

        private void Say(string text, bool error = false)
        {
            // A read-only box only shows its ForeColor when its BackColor is set too.
            _status.BackColor = BackColor;
            _status.ForeColor = error ? Color.Firebrick : ForeColor;
            _status.ScrollBars = text.Length > 300 || text.Count(ch => ch == '\n') > 3 ? ScrollBars.Vertical : ScrollBars.None;
            _status.Text = text;
        }

        private static string Describe(Exception ex) => ex is AggregateException a ? Describe(a.GetBaseException()) : ex.Message;

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing mid-run cancels first. The transaction rolls back before the dialog can go away.
            if (_running != null) { _running.Cancel(); e.Cancel = true; Say("Canceling..."); }
            base.OnFormClosing(e);
        }
    }
}
