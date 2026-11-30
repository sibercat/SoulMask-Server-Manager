namespace SoulMaskServerManager.Forms;

partial class MainForm
{
    private async Task CreateBackupAsync()
    {
        btnCreateBackup.Enabled     = false;
        btnCreateBackupNow2.Enabled = false;
        AppendConsole("[Backup] Creating backup...", Color.FromArgb(156, 110, 201));

        // The BackupCreated / BackupFailed handlers report the outcome (and the
        // reason) for manual and scheduled backups alike.
        await _backupService.CreateBackupAsync();

        btnCreateBackup.Enabled     = true;
        btnCreateBackupNow2.Enabled = true;
    }

    private async Task RestoreBackupAsync()
    {
        if (dgvBackups.SelectedRows.Count == 0) return;
        string path = dgvBackups.SelectedRows[0].Tag?.ToString() ?? "";
        if (!File.Exists(path)) return;

        if (_serverManager.IsRunning)
        {
            MessageBox.Show("Stop the server before restoring a backup.",
                "Server Running", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Restore replaces the whole Saved folder, so a backup without a world
        // would replace the world with nothing.
        switch (BackupService.Inspect(path))
        {
            case BackupContents.SettingsOnly:
                MessageBox.Show(
                    $"{Path.GetFileName(path)} does not contain a world save — only settings.\n\n" +
                    "Restoring it would DELETE your current world, so it has been blocked.\n\n" +
                    "Backups like this were made by versions before 1.4.1 while the server was\n" +
                    "running. Pick a backup marked \"World + settings\" instead.",
                    "No World in This Backup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            case BackupContents.Unreadable:
                MessageBox.Show($"{Path.GetFileName(path)} could not be read — the file may be damaged.",
                    "Unreadable Backup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
        }

        var confirm = MessageBox.Show(
            $"Restore backup:\n{Path.GetFileName(path)}\n\nThis will overwrite your current save data. A safety backup will be created first.",
            "Confirm Restore", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (confirm != DialogResult.Yes) return;

        btnRestoreBackup.Enabled = false;
        AppendConsole($"[Backup] Restoring {Path.GetFileName(path)}...", Color.FromArgb(156, 110, 201));

        var (ok, error) = await _backupService.RestoreBackupAsync(path);
        AppendConsole(
            ok ? "[Backup] Restore complete." : $"[Backup] Restore failed — nothing was changed. {error}",
            ok ? Color.FromArgb(78, 201, 176) : ThemeManager.StateStopped);

        btnRestoreBackup.Enabled = true;
        RefreshBackupList();
    }

    private void DeleteSelectedBackup()
    {
        if (dgvBackups.SelectedRows.Count == 0) return;
        string path = dgvBackups.SelectedRows[0].Tag?.ToString() ?? "";

        if (MessageBox.Show($"Delete backup:\n{Path.GetFileName(path)}?",
            "Confirm Delete", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        if (_backupService.DeleteBackup(path))
        {
            AppendConsole($"[Backup] Deleted: {Path.GetFileName(path)}", Color.Gray);
            RefreshBackupList();
        }
    }

    public void RefreshBackupList()
    {
        this.InvokeIfRequired(() =>
        {
            dgvBackups.Rows.Clear();
            foreach (var (path, date, size) in _backupService.GetBackups())
            {
                string sizeStr = size > 1_048_576
                    ? $"{size / 1_048_576.0:F1} MB"
                    : $"{size / 1024.0:F0} KB";

                var contents = BackupService.Inspect(path);
                int idx = dgvBackups.Rows.Add(
                    date.ToString("yyyy-MM-dd  HH:mm:ss"),
                    sizeStr,
                    contents switch
                    {
                        BackupContents.World        => "World + settings",
                        BackupContents.SettingsOnly => "⚠ Settings only — NO WORLD",
                        _                           => "⚠ Unreadable"
                    },
                    Path.GetFileName(path));
                dgvBackups.Rows[idx].Tag = path;
                if (contents != BackupContents.World)
                    dgvBackups.Rows[idx].Cells["Contents"].Style.ForeColor = Color.FromArgb(255, 152, 0);
            }
        });
    }

    private void DgvBackups_SelectionChanged(object? sender, EventArgs e)
    {
        bool sel = dgvBackups.SelectedRows.Count > 0;
        btnRestoreBackup.Enabled = sel;
        btnDeleteBackup.Enabled  = sel;
    }
}
