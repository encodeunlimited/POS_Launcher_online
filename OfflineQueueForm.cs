using System;
using System.Windows.Forms;
using Color = System.Drawing.Color;
using Font = System.Drawing.Font;
using FontStyle = System.Drawing.FontStyle;

namespace POS_launcher;

/// <summary>
/// Modal inspector for viewing, manually syncing, retrying, or deleting queued
/// offline transactions and clearing the local HTTP page cache.
/// </summary>
public sealed class OfflineQueueForm : Form
{
    private readonly OfflineStore _store;
    private readonly OfflineSyncEngine? _syncEngine;
    private readonly OfflinePathDetector? _pathDetector;
    private readonly DataGridView _grid;
    private readonly Label _lblCounts;

    public OfflineQueueForm(OfflineStore store, OfflineSyncEngine? syncEngine, OfflinePathDetector? pathDetector = null)
    {
        _store = store;
        _syncEngine = syncEngine;
        _pathDetector = pathDetector;

        Text = "Offline Sync Queue & Cache";
        Width = 860;
        Height = 520;
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new System.Drawing.Size(700, 420);
        BackColor = Color.FromArgb(248, 249, 250);
        Font = new Font("Segoe UI", 9.25f, FontStyle.Regular);
        TopMost = true;

        _lblCounts = new Label
        {
            Left = 16,
            Top = 14,
            Width = 810,
            Height = 24,
            Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 41, 59)
        };
        Controls.Add(_lblCounts);

        _grid = new DataGridView
        {
            Left = 16,
            Top = 44,
            Width = Width - 48,
            Height = Height - 140,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            RowHeadersVisible = false,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };

        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Id", HeaderText = "ID", FillWeight = 8 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Created", HeaderText = "Created", FillWeight = 18 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Endpoint", HeaderText = "Endpoint", FillWeight = 18 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Summary", HeaderText = "Summary", FillWeight = 28 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Status", HeaderText = "Status", FillWeight = 10 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Retries", HeaderText = "Retries", FillWeight = 7 });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Error", HeaderText = "Last Error", FillWeight = 21 });
        Controls.Add(_grid);

        var btnPanel = new FlowLayoutPanel
        {
            Left = 16,
            Top = Height - 84,
            Width = Width - 48,
            Height = 40,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };

        Button MakeBtn(string text, Color bg, Color fg, EventHandler onClick)
        {
            var b = new Button
            {
                Text = text,
                AutoSize = true,
                MinimumSize = new System.Drawing.Size(96, 32),
                Padding = new Padding(8, 0, 8, 0),
                Margin = new Padding(0, 0, 8, 0),
                BackColor = bg,
                ForeColor = fg,
                FlatStyle = FlatStyle.Flat,
                Cursor = Cursors.Hand,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold)
            };
            b.FlatAppearance.BorderSize = 0;
            b.Click += onClick;
            return b;
        }

        btnPanel.Controls.Add(MakeBtn("Sync Now", Color.FromArgb(2, 132, 199), Color.White, async (s, e) =>
        {
            if (_syncEngine == null)
            {
                MessageBox.Show("Sync engine is only active while Offline Sync is running.", "Offline Sync",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            await _syncEngine.SyncNowAsync();
            LoadRows();
        }));

        btnPanel.Controls.Add(MakeBtn("Retry Failed", Color.FromArgb(217, 119, 6), Color.White, async (s, e) =>
        {
            _store.RetryFailed();
            if (_syncEngine != null)
            {
                await _syncEngine.SyncNowAsync();
            }
            LoadRows();
        }));

        btnPanel.Controls.Add(MakeBtn("Delete Selected", Color.FromArgb(220, 38, 38), Color.White, (s, e) =>
        {
            if (_grid.SelectedRows.Count == 0) return;
            if (!long.TryParse(_grid.SelectedRows[0].Cells["Id"].Value?.ToString(), out long id)) return;
            if (MessageBox.Show($"Delete queued item #{id} permanently?", "Confirm Delete",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
            {
                _store.DeleteTransaction(id);
                _syncEngine?.NotifyQueueChanged();
                LoadRows();
            }
        }));

        btnPanel.Controls.Add(MakeBtn("Clear Page Cache", Color.FromArgb(100, 116, 139), Color.White, (s, e) =>
        {
            _store.ClearHttpCache();
            MessageBox.Show("Cached offline pages cleared.", "Cache Cleared",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }));

        btnPanel.Controls.Add(MakeBtn("Learned Paths", Color.FromArgb(79, 70, 229), Color.White, (s, e) => ShowLearnedPathsDialog()));

        btnPanel.Controls.Add(MakeBtn("Refresh", Color.FromArgb(226, 232, 240), Color.FromArgb(30, 41, 59), (s, e) => LoadRows()));
        btnPanel.Controls.Add(MakeBtn("Close", Color.FromArgb(226, 232, 240), Color.FromArgb(30, 41, 59), (s, e) => Close()));

        Controls.Add(btnPanel);
        LoadRows();
    }

    private void LoadRows()
    {
        var (pending, failed, synced) = _store.GetCounts();
        _lblCounts.Text = $"Pending: {pending}   |   Failed: {failed}   |   Synced: {synced}";

        _grid.Rows.Clear();
        foreach (var tx in _store.GetRecentTransactions(200))
        {
            string createdDisplay = DateTime.TryParse(tx.CreatedAt, out var dt)
                ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : tx.CreatedAt;

            int idx = _grid.Rows.Add(
                tx.Id,
                createdDisplay,
                $"{tx.Method} {tx.PathAndQuery}",
                tx.Summary,
                tx.Status,
                tx.RetryCount,
                tx.LastError ?? ""
            );

            var row = _grid.Rows[idx];
            if (tx.Status == "failed")
                row.DefaultCellStyle.ForeColor = Color.FromArgb(185, 28, 28);
            else if (tx.Status == "pending")
                row.DefaultCellStyle.ForeColor = Color.FromArgb(180, 83, 9);
            else
                row.DefaultCellStyle.ForeColor = Color.FromArgb(21, 128, 61);
        }
    }

    private void ShowLearnedPathsDialog()
    {
        using var dlg = new Form
        {
            Text = "Auto-Learned & Discovered Paths",
            Width = 720,
            Height = 420,
            StartPosition = FormStartPosition.CenterParent,
            BackColor = Color.FromArgb(248, 249, 250),
            Font = new Font("Segoe UI", 9.25f, FontStyle.Regular),
            TopMost = true
        };

        var grid = new DataGridView
        {
            Left = 14,
            Top = 14,
            Width = dlg.ClientSize.Width - 28,
            Height = dlg.ClientSize.Height - 70,
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            RowHeadersVisible = false,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle
        };
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Host", FillWeight = 22 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Kind", FillWeight = 14 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Path", FillWeight = 34 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Source", FillWeight = 18 });
        grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "Hits", FillWeight = 12 });

        void Populate()
        {
            grid.Rows.Clear();
            foreach (var entry in _store.GetAllLearnedPaths())
            {
                grid.Rows.Add(entry.Host, entry.Kind, entry.Path, entry.Source, entry.Hits);
            }
        }
        Populate();

        var btnClear = new Button
        {
            Text = "Clear Learned",
            Left = 14,
            Top = dlg.ClientSize.Height - 44,
            Width = 120,
            Height = 30,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
            BackColor = Color.FromArgb(220, 38, 38),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnClear.FlatAppearance.BorderSize = 0;
        btnClear.Click += (s, e) =>
        {
            if (MessageBox.Show("Clear all auto-learned paths?", "Confirm Clear",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
            {
                if (_pathDetector != null) _pathDetector.ClearLearned();
                else _store.ClearLearnedPaths();
                Populate();
            }
        };

        var btnClose = new Button
        {
            Text = "Close",
            Left = dlg.ClientSize.Width - 114,
            Top = dlg.ClientSize.Height - 44,
            Width = 100,
            Height = 30,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            BackColor = Color.FromArgb(226, 232, 240),
            ForeColor = Color.FromArgb(30, 41, 59),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnClose.FlatAppearance.BorderSize = 0;
        btnClose.Click += (s, e) => dlg.Close();

        dlg.Controls.Add(grid);
        dlg.Controls.Add(btnClear);
        dlg.Controls.Add(btnClose);
        dlg.ShowDialog(this);
    }
}
