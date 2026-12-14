namespace SoulMaskServerManager.Forms;

partial class MainForm
{
    private async void BtnServerAction_Click(object? sender, EventArgs e)
    {
        // An install/update is in progress — the button reads "Cancel".
        // _serverManager.State is still Stopped/NotInstalled here, so without
        // this guard the click would start a second install (or the server).
        if (_isInstalling)
        {
            _installCts?.Cancel();
            return;
        }

        switch (_serverManager.State)
        {
            case ServerState.NotInstalled:
                await InstallServerAsync(validate: false);
                break;

            // Crashed shows "Start Server" — it used to run the installer instead
            case ServerState.Stopped:
            case ServerState.Crashed:
                StartServer();
                break;

            case ServerState.Running:
            case ServerState.Starting:
                await StopServerAsync();
                break;
        }
    }

    private async void BtnUpdate_Click(object? sender, EventArgs e)
    {
        if (_serverManager.IsRunning)
        {
            MessageBox.Show("Stop the server before updating.", "Server Running",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        await InstallServerAsync(validate: true);
    }

    private async void BtnRestart_Click(object? sender, EventArgs e)
    {
        if (MessageBox.Show("Restart the server now?", "Confirm Restart",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        AppendConsole("[UI] Restarting server...", ThemeManager.StateStarting);
        await _serverManager.RestartAsync(_rconClient, _config);
    }

    // ── Install / Update ─────────────────────────────────────────────
    private async Task InstallServerAsync(bool validate)
    {
        // If this is a fresh install (not validate/update), check if a sibling instance
        // already has server files we can copy instead of downloading 5+ GB again.
        string? copySource = null;
        if (!validate)
            copySource = FindInstalledSiblingServerFiles();

        if (copySource != null)
        {
            string siblingName = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(copySource))!);
            var choice = MessageBox.Show(
                $"'{siblingName}' already has server files installed.\n\n" +
                $"Copy files from it instead of re-downloading (~5 GB)?\n\n" +
                $"• Yes — fast local copy (seconds/minutes)\n" +
                $"• No  — download fresh via SteamCMD",
                "Copy Existing Files?", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);

            if (choice == DialogResult.Cancel) return;
            if (choice == DialogResult.No) copySource = null;
        }

        _installCts   = new CancellationTokenSource();
        _isInstalling = true;
        UpdateServerState(ServerState.Installing);
        progressBar.Visible = true;
        progressBar.Value   = 0;
        lblProgress.Visible = true;

        try
        {
            if (copySource != null)
            {
                AppendConsole($"Copying server files from existing instance...", ThemeManager.StateInstalling);
                await _steamCmd.CopyFromInstanceAsync(copySource, _installCts.Token);
            }
            else
            {
                AppendConsole(validate ? "Validating/updating server files..." : "Starting server installation...",
                    ThemeManager.StateInstalling);
                await _steamCmd.InstallOrUpdateServerAsync(validate, _installCts.Token);
            }

            progressBar.Value  = 100;
            lblProgress.Text   = "Complete!";
            AppendConsole("Installation complete!", ThemeManager.StateRunning);

            _serverManager.InitializeState();
            UpdateServerState(_serverManager.State);
        }
        catch (OperationCanceledException)
        {
            AppendConsole("Installation cancelled.", Color.Gray);
            // Re-check what's actually on disk — a cancelled *update* still has
            // an installed server, so don't blindly show NotInstalled.
            _serverManager.InitializeState();
            UpdateServerState(_serverManager.State);
        }
        catch (Exception ex)
        {
            AppendConsole($"Installation failed: {ex.Message}", ThemeManager.StateCrashed);
            _logger.Error("Installation failed.", ex);
            _serverManager.InitializeState();
            UpdateServerState(_serverManager.State);
        }
        finally
        {
            progressBar.Visible = false;
            lblProgress.Visible = false;
            _installCts   = null;
            _isInstalling = false;
        }
    }

    /// <summary>
    /// Scans sibling instance directories (same parent as RootDir) for an already-installed
    /// server and returns the first ServerFiles path found, or null if none exists.
    /// </summary>
    private string? FindInstalledSiblingServerFiles()
    {
        try
        {
            string? parent = Path.GetDirectoryName(RootDir);
            if (parent == null) return null;

            foreach (var dir in Directory.GetDirectories(parent).OrderBy(d => d))
            {
                if (string.Equals(dir, RootDir, StringComparison.OrdinalIgnoreCase)) continue;

                string candidate = Path.Combine(dir, "ServerFiles", "WSServer.exe");
                if (File.Exists(candidate))
                    return Path.GetDirectoryName(candidate)!; // returns the ServerFiles dir
            }
        }
        catch { /* non-fatal */ }
        return null;
    }

    // ── Start ─────────────────────────────────────────────────────────
    /// <param name="interactive">
    /// False for auto-start: nobody is at the keyboard, so problems are logged
    /// to the console instead of shown in message boxes, and the cluster
    /// start-order reminder is skipped (the configured delays handle the order).
    /// </param>
    private void StartServer(bool interactive = true)
    {
        if (!_steamCmd.IsServerInstalled)
        {
            if (interactive)
                MessageBox.Show("Server files are not installed. Use 'Install Server' first.",
                    "Not Installed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            else
                AppendConsole("[Auto-start] Skipped — server files are not installed.", ThemeManager.StateStopped);
            return;
        }

        // A manual start runs with what's on screen (saved below); an unattended
        // one only with the saved settings — an edit still marked "Unsaved" must
        // not go live with nobody there to see it.
        if (interactive)
            ConfirmMapChange();

        // -MULTIHOME must be an IPv4 address; a wrong one stops the server binding its ports
        string multihome = interactive ? ParseMultihome(cmbMultihome.Text) : _config.MultihomeIp.Trim();
        if (multihome.Length > 0)
        {
            if (!IsIPv4(multihome))
            {
                if (interactive)
                    MessageBox.Show($"Listen IP '{multihome}' is not a valid IPv4 address.\n\n" +
                                    "Fix it on the Settings tab (or choose \"All addresses\").",
                        "Invalid Listen IP", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                else
                    AppendConsole($"[Auto-start] Skipped — Listen IP '{multihome}' is not a valid IPv4 address.",
                        ThemeManager.StateStopped);
                return;
            }

            if (interactive && !IsLocalAddress(multihome) && MessageBox.Show(
                    $"{multihome} is not an address of this machine right now.\n\n" +
                    "The server won't be reachable on it and may fail to start.\nStart anyway?",
                    "Listen IP Not Found", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;
        }

        // Cluster startup order warning
        if (interactive && _config.ClusterRole == Models.ClusterRole.ClientServer)
        {
            if (MessageBox.Show(
                "This server is configured as a Cluster Client.\n\n" +
                "START ORDER: Make sure the Main Server is already running before starting this one.\n" +
                "Client servers will not accept player connections until the Main Server is online.\n\n" +
                "STOP ORDER: Always stop Client Servers before stopping the Main Server.\n" +
                "Stopping Main while clients are connected may cause it to hang.\n\n" +
                "Continue?",
                "Cluster Start Order", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes)
                return;
        }

        // Save current settings before starting
        if (interactive)
        {
            BuildConfigFromUi();
            _configManager.SaveSettings(_config);
            SetDirty(false);   // they're saved now — the close prompt mustn't ask about them
        }

        // Update the managed keys in Game.ini without clobbering manual edits
        // made in the Config Editor tab.
        _configManager.ApplyManagedGameIniValues(_config);

        _serverManager.ConfigureCrashDetection(
            _config.EnableCrashDetection,
            _config.AutoRestart,
            _config.MaxRestartAttempts);

        AppendConsole("[UI] Starting server...", ThemeManager.StateStarting);
        _serverManager.Start(_config);

        if (_config.EnableDiscordWebhook && _config.NotifyOnStart)
            _ = _discordService.NotifyServerStarted(_config.DiscordWebhookUrl, _config.ServerName);

        // Unattended: the saved schedule/backup settings were applied at load
        if (interactive)
        {
            ApplyScheduleFromUi();
            ApplyBackupFromUi();
        }
    }

    // ── Map change ────────────────────────────────────────────────────

    private static string MapDisplayName(string map) => map switch
    {
        "Level01_Main"     => "Cloud Mist Forest (Level01_Main)",
        "DLC_Level01_Main" => "Shifting Sands (DLC_Level01_Main)",
        _                  => map
    };

    /// <summary>
    /// The map decides which world the server loads, so a change is confirmed
    /// — and says whether that map already has a world or will get a new one.
    /// A user's map was switched by the mouse wheel and the next scheduled
    /// restart quietly loaded an empty Shifting Sands world.
    /// Choosing No puts the box back to the saved map.
    /// </summary>
    private void ConfirmMapChange()
    {
        string newMap = cmbMap.SelectedItem?.ToString() ?? "Level01_Main";
        string oldMap = string.IsNullOrWhiteSpace(_config.MapName) ? "Level01_Main" : _config.MapName.Trim();
        if (newMap == oldMap) return;

        bool hasWorld = File.Exists(Path.Combine(_configManager.ServerFilesDir,
            "WS", "Saved", "Worlds", "Dedicated", newMap, "world.db"));

        var answer = MessageBox.Show(
            $"Switch the map from {MapDisplayName(oldMap)}\nto {MapDisplayName(newMap)}?\n\n" +
            (hasWorld
                ? $"The server will load the existing {newMap} world."
                : $"There is no {newMap} world yet — the server will create a new, empty one.") +
            $"\nThe {oldMap} world is kept on disk but won't be loaded.\n\n" +
            "This takes effect the next time the server starts or restarts,\n" +
            "including scheduled restarts.\n\n" +
            $"Yes — switch to {newMap}\nNo — keep {oldMap}",
            "Change Map?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

        if (answer != DialogResult.Yes)
            cmbMap.SelectedIndex = Math.Max(0, cmbMap.Items.IndexOf(oldMap));
    }

    // ── Auto-start ────────────────────────────────────────────────────

    /// <summary>
    /// Called once by the cluster window after it opens. Starts this server
    /// after its configured delay if "Start this server when the manager opens"
    /// is ticked. Each instance has its own delay, so a cluster comes up in
    /// sequence instead of all loading at once.
    /// </summary>
    public async Task RunAutoStartAsync()
    {
        if (!_config.AutoStartOnLaunch) return;

        try
        {
            int delay = _config.AutoStartDelaySeconds;
            if (delay > 0)
            {
                AppendConsole($"[Auto-start] Starting in {delay} s. To cancel, untick \"Start this server " +
                              "when the manager opens\" on the Automation tab.", ThemeManager.StateStarting);
                await Task.Delay(TimeSpan.FromSeconds(delay));
            }

            if (IsDisposed) return;   // instance removed or renamed during the wait

            // Unticking the box during the wait cancels — no Save needed
            if (!chkAutoStart.Checked)
            {
                AppendConsole("[Auto-start] Cancelled.", Color.Gray);
                return;
            }

            if (_isInstalling || _serverManager.State is not (ServerState.Stopped or ServerState.Crashed))
            {
                AppendConsole(_serverManager.State switch
                {
                    _ when _isInstalling                         => "[Auto-start] Skipped — an install or update is in progress.",
                    ServerState.NotInstalled                     => "[Auto-start] Skipped — server files are not installed.",
                    ServerState.Running or ServerState.Starting  => "[Auto-start] Server is already running.",
                    _                                            => "[Auto-start] Skipped — the server is stopping."
                }, Color.Gray);
                return;
            }

            // Right after a reboot the network may not have this address yet.
            // Give it a couple of minutes rather than failing to bind.
            string multihome = _config.MultihomeIp.Trim();   // the saved setting, as StartServer uses
            if (IsIPv4(multihome) && !IsLocalAddress(multihome))
            {
                AppendConsole($"[Auto-start] Waiting for {multihome} to come up...", ThemeManager.StateStarting);
                var giveUp = DateTime.UtcNow.AddMinutes(2);
                while (!IsLocalAddress(multihome) && DateTime.UtcNow < giveUp)
                    await Task.Delay(5000);
                if (IsDisposed) return;
                if (!IsLocalAddress(multihome))
                    AppendConsole($"[Auto-start] {multihome} still isn't on this machine — starting anyway.",
                        ThemeManager.StateStopped);
            }

            AppendConsole("[Auto-start] Starting server.", ThemeManager.StateStarting);
            StartServer(interactive: false);
        }
        catch (Exception ex)
        {
            _logger.Error("Auto-start failed.", ex);
            AppendConsole($"[Auto-start] Failed: {ex.Message}", ThemeManager.StateCrashed);
        }
    }

    // ── Listen IP (-MULTIHOME) ────────────────────────────────────────

    private const string MultihomeAll = "All addresses (default)";

    /// <summary>
    /// Fills the Listen IP list with this machine's IPv4 addresses, labelled by
    /// adapter, and selects the saved one — or shows it as typed if it isn't
    /// on this machine (e.g. a config copied from another server).
    /// </summary>
    private void PopulateMultihomeChoices(string savedIp)
    {
        cmbMultihome.Items.Clear();
        cmbMultihome.Items.Add(MultihomeAll);
        foreach (var (ip, adapter) in GetLocalIPv4Addresses())
            cmbMultihome.Items.Add($"{ip}  ({adapter})");

        savedIp = savedIp.Trim();
        if (savedIp.Length == 0)
        {
            cmbMultihome.SelectedIndex = 0;
            return;
        }

        for (int i = 1; i < cmbMultihome.Items.Count; i++)
        {
            if (ParseMultihome(cmbMultihome.Items[i]!.ToString()!) == savedIp)
            {
                cmbMultihome.SelectedIndex = i;
                return;
            }
        }
        cmbMultihome.SelectedIndex = -1;
        cmbMultihome.Text = savedIp;
    }

    /// <summary>"192.168.1.5  (Ethernet)" → "192.168.1.5"; "All addresses" → "".</summary>
    private static string ParseMultihome(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text == MultihomeAll) return "";
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
    }

    private static bool IsIPv4(string text) =>
        System.Net.IPAddress.TryParse(text, out var addr) &&
        addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
        text.Count(c => c == '.') == 3;   // TryParse also accepts "10" or "10.1"

    private static bool IsLocalAddress(string ip) =>
        GetLocalIPv4Addresses().Any(a => a.Ip == ip);

    private static List<(string Ip, string Adapter)> GetLocalIPv4Addresses()
    {
        var list = new List<(string Ip, string Adapter)>();
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                    nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                    continue;

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        list.Add((ua.Address.ToString(), nic.Name));
            }
        }
        catch { /* adapter enumeration can fail on locked-down hosts */ }
        return list;
    }

    // ── Stop ──────────────────────────────────────────────────────────
    private async Task StopServerAsync()
    {
        AppendConsole("[UI] Stopping server...", ThemeManager.StateStopped);
        await _serverManager.StopAsync(_rconClient, _config);

        if (_config.EnableDiscordWebhook && _config.NotifyOnStop)
            await _discordService.NotifyServerStopped(_config.DiscordWebhookUrl, _config.ServerName);
    }

    // ── Save Settings ─────────────────────────────────────────────────
    private void BtnSaveSettings_Click(object? sender, EventArgs e)
    {
        string multihome = ParseMultihome(cmbMultihome.Text);
        if (multihome.Length > 0 && !IsIPv4(multihome))
        {
            MessageBox.Show($"Listen IP '{multihome}' is not a valid IPv4 address.\n\n" +
                            "Pick one from the list, type an address like 192.168.1.10,\n" +
                            "or choose \"All addresses\".",
                "Invalid Listen IP", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            cmbMultihome.Focus();
            return;
        }

        ConfirmMapChange();
        BuildConfigFromUi();
        _configManager.SaveSettings(_config);
        SetDirty(false);
        AppendConsole("[Settings] Settings saved.", Color.FromArgb(78, 201, 176));

        // Apply services with new config immediately
        _serverManager.ConfigureCrashDetection(
            _config.EnableCrashDetection, _config.AutoRestart, _config.MaxRestartAttempts);
        ApplyScheduleFromUi();
        ApplyBackupFromUi();
    }

    private void ApplyScheduleFromUi()
    {
        int[] intervalMap = [1, 2, 4, 6, 12, 24];
        int backupHours = intervalMap[Math.Clamp(cmbBackupInterval.SelectedIndex, 0, intervalMap.Length - 1)];

        _scheduleService.Configure(
            chkScheduleEnabled.Checked,
            rdoFixedTimes.Checked,
            (int)numIntervalHours.Value,
            txtFixedTimes.Text,
            (int)numWarningMins.Value);
    }

    private void ApplyBackupFromUi()
    {
        int[] intervalMap = [1, 2, 4, 6, 12, 24];
        int hours = intervalMap[Math.Clamp(cmbBackupInterval.SelectedIndex, 0, intervalMap.Length - 1)];
        _backupService.Configure(chkAutoBackup.Checked, hours, (int)numBackupKeep.Value);
    }

    private void RdoRestartMode_Changed(object? sender, EventArgs e)
    {
        txtFixedTimes.Enabled = rdoFixedTimes.Checked;
        numIntervalHours.Enabled = rdoInterval.Checked;
    }
}
