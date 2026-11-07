using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SoulMaskServerManager.Services;

public class ServerManager
{
    private readonly string _serverFilesDir;
    private readonly FileLogger _logger;

    private Process? _serverProcess;
    private ServerState _state = ServerState.NotInstalled;
    private bool _isStopping;
    private int _restartAttempts;
    private ServerConfiguration? _lastConfig;

    // Crash detection config
    private bool _crashDetectionEnabled = true;
    private bool _autoRestart           = true;
    private int  _maxRestartAttempts    = 3;

    // Load detection
    private CancellationTokenSource? _loadWatcherCts;
    private string LogPath => Path.Combine(_serverFilesDir, "WS", "Saved", "Logs", "WS.log");
    private const string LoadedMarker = "logSoulmaskSession: [SERVER_LIST] registe server soulmask session succeed.";
    /// <summary>How long to wait for the log marker before falling back to an EchoPort probe.</summary>
    private static readonly TimeSpan EchoPortFallbackDelay = TimeSpan.FromMinutes(5);

    // Live server output, read from WS.log — the same lines the server's own
    // console window prints, so that window can stay hidden.
    private CancellationTokenSource? _logStreamCts;
    /// <summary>How much of an existing log to show when attaching to a running server.</summary>
    private const long RecentLogBytes = 64 * 1024;

    // AttachConsole is process-wide: only one console can be attached at a time,
    // and every instance in the cluster shares this process.
    private static readonly object ConsoleAttachLock = new();

    // ── Events ───────────────────────────────────────────────────────
    public event EventHandler<ServerState>? StateChanged;
    public event EventHandler<string>? OutputReceived;
    /// <summary>Complete lines appended to WS.log (may be several lines per event).</summary>
    public event EventHandler<string>? ServerLogReceived;
    public event EventHandler? CrashDetected;
    public event EventHandler? AutoRestarted;

    // ── Properties ───────────────────────────────────────────────────
    public ServerState State => _state;
    public bool IsRunning    => _state == ServerState.Running;
    public int  ProcessId    => _serverProcess?.Id ?? 0;

    /// <summary>
    /// Called once at startup. Attaches to an already-running server process if found,
    /// otherwise sets Stopped/NotInstalled based on whether the exe exists.
    /// Matches CheckInitialState() pattern from reference project.
    /// </summary>
    public void InitializeState()
    {
        try
        {
            // Check if server is already running (e.g. launcher restarted)
            var shipping = FindShippingProcess();

            if (shipping != null)
            {
                _serverProcess = shipping;
                _serverProcess.EnableRaisingEvents = true;
                _serverProcess.Exited += OnExited;
                _logger.Info($"Attached to existing server process (PID {shipping.Id}).");
                SetState(ServerState.Running);
                StartLogStream(includeRecent: true);
                return;
            }
        }
        catch { /* process enumeration failed — fall through */ }

        SetState(IsServerInstalled ? ServerState.Stopped : ServerState.NotInstalled);
    }

    // Run WSServer-Win64-Shipping.exe directly (not the wrapper WSServer.exe) so Steam DLLs
    // are resolved correctly on machines without a Steam client installed.
    // IsServerInstalled checks WSServer.exe as the install marker (placed by SteamCMD).
    private string ServerExe => Path.Combine(_serverFilesDir, "WS", "Binaries", "Win64", "WSServer-Win64-Shipping.exe");
    public bool IsServerInstalled => File.Exists(Path.Combine(_serverFilesDir, "WSServer.exe"));

    public ServerManager(string rootDir, FileLogger logger)
    {
        _serverFilesDir = Path.Combine(rootDir, "ServerFiles");
        _logger         = logger;
    }

    // ── Start ────────────────────────────────────────────────────────

    public void Start(ServerConfiguration cfg)
    {
        if (_state is ServerState.Running or ServerState.Starting) return;

        _lastConfig      = cfg;
        _isStopping      = false;
        _restartAttempts = 0;

        ConfigureCrashDetection(cfg.EnableCrashDetection, cfg.AutoRestart, cfg.MaxRestartAttempts);
        DoStart(cfg);
    }

    private void DoStart(ServerConfiguration cfg)
    {
        // Reset the stop flag here (not just in Start) so crash detection works
        // after RestartAsync and auto-restarts, which call DoStart directly.
        _isStopping = false;

        // Cancel any previous load watcher
        _loadWatcherCts?.Cancel();
        _loadWatcherCts = new CancellationTokenSource();

        SetState(ServerState.Starting);
        string args = BuildLaunchArgs(cfg);
        _logger.Info($"Starting server: {ServerExe} {args}");
        Emit($"Starting SoulMask server...");
        Emit($"Args: {args}");

        // Set SteamAppId env var so the shipping exe finds Steam — inherited by child process.
        Environment.SetEnvironmentVariable("SteamAppId", "2646460");

        // UseShellExecute=true: server gets its own console window and writes -log to WS/Saved/Logs/WS.log.
        // Hidden (not CREATE_NO_WINDOW): the console must still exist, because a
        // graceful stop sends Ctrl+C by attaching to it.
        var psi = new ProcessStartInfo
        {
            FileName         = ServerExe,
            Arguments        = args,
            UseShellExecute  = true,
            WorkingDirectory = Path.GetDirectoryName(ServerExe),
            WindowStyle      = cfg.ShowServerConsole ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden
        };

        // Follow the log from the start of this run (before launch, so the
        // previous run's tail is skipped even if the server is quick to write).
        StartLogStream(includeRecent: false);

        _serverProcess = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _serverProcess.Exited += OnExited;

        _serverProcess.Start();
        _logger.Info($"Server process started (PID {_serverProcess.Id}).");

        ApplyPriority(cfg.ProcessPriority);
        ApplyCpuAffinity(cfg.UseAllCores, cfg.CpuAffinity);

        // Belt and braces: if the server opens its console later in startup and
        // ignores the hidden start, hide it once it appears.
        if (!cfg.ShowServerConsole)
            _ = EnforceConsoleHiddenAsync(_serverProcess.Id, _loadWatcherCts.Token);

        // Watch WS.log for the "session registered" line instead of setting Running immediately.
        // State stays Starting until the server has fully loaded.
        _ = WatchForServerLoadedAsync(cfg.EchoPort, _loadWatcherCts.Token);
    }

    // ── Load Detection ───────────────────────────────────────────────

    private async Task WatchForServerLoadedAsync(int echoPort, CancellationToken ct)
    {
        Emit("Waiting for server to finish loading (watching WS.log)...");

        // Skip whatever is already in WS.log — otherwise the PREVIOUS run's
        // "loaded" marker would immediately mark this run as Running.
        var tailer = new LogTailer(LogPath, skipExistingContent: true);

        var launchUtc     = DateTime.UtcNow;
        var deadline      = launchUtc.AddMinutes(15);
        var lastProbe     = launchUtc;
        var lastHeartbeat = launchUtc;
        bool noticedRotation = false;

        try
        {
            while (!ct.IsCancellationRequested && _state == ServerState.Starting)
            {
                string text = tailer.ReadNew();

                if (tailer.RotationDetected && !noticedRotation)
                {
                    // Expected on every restart: Unreal rotates WS.log at startup.
                    noticedRotation = true;
                    _logger.Info("WS.log was rotated by the server — following the new file.");
                }

                if (text.Length > 0 && ContainsLoadedMarker(text))
                {
                    _logger.Info("Server fully loaded (session registered in Steam).");
                    Emit("Server fully loaded and registered.");
                    SetState(ServerState.Running);
                    return;
                }

                // Last-resort signal, deliberately late. Measured on a real server:
                // EchoPort starts listening at ~35 s but the session marker lands at
                // ~49 s, so probing early would report Running while the world is
                // still loading. This only exists to recover if the marker never
                // appears at all (e.g. a future game update changes the wording),
                // in which case it beats sitting at Starting for the full timeout.
                if (DateTime.UtcNow - launchUtc > EchoPortFallbackDelay &&
                    DateTime.UtcNow - lastProbe > TimeSpan.FromSeconds(15))
                {
                    lastProbe = DateTime.UtcNow;
                    if (await IsEchoPortOpenAsync(echoPort, ct).ConfigureAwait(false))
                    {
                        _logger.Warning($"Load marker never appeared, but EchoPort {echoPort} is accepting " +
                                        "connections — marking as Running.");
                        Emit("Server is responding on EchoPort — marking as Running.");
                        SetState(ServerState.Running);
                        return;
                    }
                }

                // Progress heartbeat so a slow world load doesn't look like a hang
                if (DateTime.UtcNow - lastHeartbeat > TimeSpan.FromSeconds(30))
                {
                    lastHeartbeat = DateTime.UtcNow;
                    Emit($"Still loading... ({(int)(DateTime.UtcNow - launchUtc).TotalSeconds}s elapsed)");
                }

                if (DateTime.UtcNow > deadline)
                {
                    _logger.Warning("Server load timeout (15 min) — marking as Running.");
                    Emit("Server load timeout — showing as Running.");
                    SetState(ServerState.Running);
                    return;
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.Warning($"Log watcher error: {ex.Message} — marking server as Running anyway.");
            if (!ct.IsCancellationRequested && _state == ServerState.Starting)
            {
                Emit("Log watcher error — showing as Running.");
                SetState(ServerState.Running);
            }
        }
    }

    /// <summary>Matches the load marker loosely so a log-format tweak doesn't break detection.</summary>
    private static bool ContainsLoadedMarker(string text) =>
        text.Contains("registe server soulmask session succeed",  StringComparison.OrdinalIgnoreCase) ||
        text.Contains("register server soulmask session succeed", StringComparison.OrdinalIgnoreCase);

    private static async Task<bool> IsEchoPortOpenAsync(int port, CancellationToken ct)
    {
        try
        {
            using var client  = new System.Net.Sockets.TcpClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(2000);
            await client.ConnectAsync(System.Net.IPAddress.Loopback, port, timeout.Token)
                        .ConfigureAwait(false);
            return client.Connected;
        }
        catch { return false; }
    }

    // ── Stop ─────────────────────────────────────────────────────────

    public async Task StopAsync(RconClient? rcon = null, ServerConfiguration? cfg = null)
    {
        if (_state is ServerState.Stopped or ServerState.NotInstalled) return;

        _isStopping = true;
        _loadWatcherCts?.Cancel();
        SetState(ServerState.Stopping);
        Emit("Stopping server...");

        // 1. Try EchoPort save
        if (rcon != null && cfg != null)
        {
            Emit("Sending world save via EchoPort...");
            await rcon.SaveWorldAsync("127.0.0.1", cfg.EchoPort);
            await Task.Delay(3000);
        }

        // 2. Graceful Ctrl+C to the shipping process
        var shipping = FindShippingProcess();
        if (shipping != null)
        {
            Emit("Sending graceful shutdown signal...");
            SendCtrlC(shipping.Id);
            // Measured on an empty world: 5.7 s and 7.3 s from Ctrl+C to exit. The
            // old 8 s limit left almost no margin before a bigger world got
            // force-killed mid-shutdown. WaitForExit returns as soon as it exits.
            await Task.Run(() => shipping.WaitForExit(30_000));
        }

        // 3. Force-kill the launcher process if still alive
        await KillProcessAsync(_serverProcess);

        // 4. Force-kill any remaining shipping process
        if (shipping != null && !shipping.HasExited)
            await KillProcessAsync(shipping);

        StopLogStream();   // after exit, so the shutdown lines are included
        SetState(ServerState.Stopped);
        Emit("Server stopped.");
        _logger.Info("Server stopped by user.");
    }

    public async Task RestartAsync(RconClient? rcon, ServerConfiguration cfg)
    {
        await StopAsync(rcon, cfg);
        await Task.Delay(2000);
        DoStart(cfg);
    }

    // ── Crash Detection ──────────────────────────────────────────────

    public void ConfigureCrashDetection(bool enabled, bool autoRestart, int maxAttempts)
    {
        _crashDetectionEnabled = enabled;
        _autoRestart           = autoRestart;
        _maxRestartAttempts    = maxAttempts;
    }

    private void OnExited(object? sender, EventArgs e)
    {
        if (_isStopping) return; // Expected stop — don't treat as crash

        _loadWatcherCts?.Cancel();
        StopLogStream();   // final read keeps the server's last lines before the crash
        _logger.Warning("Server process exited unexpectedly.");
        Emit("Server process exited unexpectedly!");

        if (_crashDetectionEnabled)
        {
            CrashDetected?.Invoke(this, EventArgs.Empty);
            SetState(ServerState.Crashed);

            if (_autoRestart && _lastConfig != null && _restartAttempts < _maxRestartAttempts)
            {
                _restartAttempts++;
                Emit($"Auto-restarting... attempt {_restartAttempts}/{_maxRestartAttempts}");
                _logger.Info($"Auto-restart attempt {_restartAttempts}/{_maxRestartAttempts}");
                var cfg = _lastConfig;
                _ = Task.Run(async () =>
                {
                    await Task.Delay(5000);
                    // Skip if the user started/stopped the server during the delay
                    if (_isStopping || _state is ServerState.Running or ServerState.Starting) return;
                    DoStart(cfg);
                    AutoRestarted?.Invoke(this, EventArgs.Empty);
                });
            }
            else
            {
                Emit("Max restart attempts reached or auto-restart disabled.");
                SetState(ServerState.Stopped);
            }
        }
        else
        {
            SetState(ServerState.Stopped);
        }
    }

    // ── Server output (WS.log) ───────────────────────────────────────

    private void StartLogStream(bool includeRecent)
    {
        _logStreamCts?.Cancel();
        var cts = _logStreamCts = new CancellationTokenSource();
        var tailer = includeRecent
            ? LogTailer.FromTail(LogPath, RecentLogBytes)
            : new LogTailer(LogPath, skipExistingContent: true);
        _ = Task.Run(() => StreamLogAsync(tailer, cts.Token));
    }

    private void StopLogStream() => _logStreamCts?.Cancel();

    private async Task StreamLogAsync(LogTailer tailer, CancellationToken ct)
    {
        while (true)
        {
            bool stopping = ct.IsCancellationRequested;

            // ReadNew returns the trailing partial line too (and repeats it next
            // time, completed) — only pass on whole lines so none appear twice.
            string text = tailer.ReadNew();
            int lastNewline = text.LastIndexOf('\n');
            if (lastNewline >= 0)
            {
                try { ServerLogReceived?.Invoke(this, text[..(lastNewline + 1)]); }
                catch { /* a UI that's closing must not kill the reader */ }
            }

            // One last read after cancellation, so the final lines — a crash's
            // error, the shutdown sequence — still reach the manager.
            if (stopping) return;

            try { await Task.Delay(1000, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    // ── Server console window ────────────────────────────────────────

    /// <summary>
    /// Shows or hides the running server's own console window. Returns false if
    /// it couldn't be changed — no server, no console yet, or a terminal host
    /// (e.g. Windows Terminal) that doesn't let another process hide it.
    /// </summary>
    public bool SetConsoleVisible(bool visible)
    {
        if (_serverProcess == null) return false;
        try
        {
            if (_serverProcess.HasExited) return false;
            return TrySetConsoleVisible(_serverProcess.Id, visible);
        }
        catch { return false; }
    }

    private static bool TrySetConsoleVisible(int pid, bool visible)
    {
        lock (ConsoleAttachLock)
        {
            try
            {
                NativeMethods.FreeConsole();
                if (!NativeMethods.AttachConsole(pid)) return false;
                try
                {
                    IntPtr hwnd = NativeMethods.GetConsoleWindow();
                    if (hwnd == IntPtr.Zero) return false;
                    NativeMethods.ShowWindow(hwnd, visible ? NativeMethods.SW_SHOWNOACTIVATE : NativeMethods.SW_HIDE);
                    return NativeMethods.IsWindowVisible(hwnd) == visible;
                }
                finally { NativeMethods.FreeConsole(); }
            }
            catch { return false; }
        }
    }

    /// <summary>
    /// Hides the console once it exists. The hidden start normally covers this,
    /// but a process that opens its console itself later in startup may not
    /// honour it.
    /// </summary>
    private async Task EnforceConsoleHiddenAsync(int pid, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        try
        {
            while (!ct.IsCancellationRequested && DateTime.UtcNow < until)
            {
                if (TrySetConsoleVisible(pid, visible: false)) return;
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    // ── Helpers ──────────────────────────────────────────────────────


    private Process? FindShippingProcess()
    {
        try
        {
            // Match only the process whose exe path is under this instance's ServerFiles dir.
            // Without this check, a second manager instance would attach to the first
            // manager's server process (GetProcessesByName returns ALL matching processes
            // on the machine regardless of which folder they were launched from).
            string expectedExe = Path.GetFullPath(ServerExe);
            foreach (string name in new[] { "WSServer-Win64-Shipping", "WSServer" })
            {
                var match = Process.GetProcessesByName(name).FirstOrDefault(p =>
                {
                    try { return string.Equals(Path.GetFullPath(p.MainModule!.FileName), expectedExe, StringComparison.OrdinalIgnoreCase); }
                    catch { return false; }
                });
                if (match != null) return match;
            }
        }
        catch { /* fall through */ }
        return null;
    }

    private static async Task KillProcessAsync(Process? proc)
    {
        if (proc == null || proc.HasExited) return;
        try
        {
            proc.Kill(entireProcessTree: true);
            await Task.Run(() => proc.WaitForExit(5000));
        }
        catch { /* already gone */ }
    }

    private static bool SendCtrlC(int pid)
    {
        // Shares the process-wide console attachment with the show/hide code —
        // a scheduled restart can stop one instance from a timer thread while
        // another instance is hiding its console.
        lock (ConsoleAttachLock)
        {
            try
            {
                NativeMethods.FreeConsole();
                if (!NativeMethods.AttachConsole(pid)) return false;
                NativeMethods.SetConsoleCtrlHandler(null, true);
                NativeMethods.GenerateConsoleCtrlEvent(NativeMethods.CTRL_C_EVENT, 0);
                Thread.Sleep(500);
                NativeMethods.FreeConsole();
                NativeMethods.SetConsoleCtrlHandler(null, false);
                return true;
            }
            catch { return false; }
        }
    }

    private void ApplyPriority(string priority)
    {
        if (_serverProcess == null || _serverProcess.HasExited) return;
        try
        {
            _serverProcess.PriorityClass = priority switch
            {
                "AboveNormal" => ProcessPriorityClass.AboveNormal,
                "High"        => ProcessPriorityClass.High,
                _             => ProcessPriorityClass.Normal
            };
        }
        catch { /* Process may have ended */ }
    }

    private void ApplyCpuAffinity(bool useAll, string affinityMask)
    {
        if (_serverProcess == null || _serverProcess.HasExited) return;
        if (useAll || string.IsNullOrWhiteSpace(affinityMask)) return;
        try
        {
            // Unsigned: a mask that includes core 64 sets the top bit, which a
            // signed parse saw as negative and silently skipped.
            if (ulong.TryParse(affinityMask, out ulong mask) && mask != 0)
                _serverProcess.ProcessorAffinity = (IntPtr)unchecked((long)mask);
        }
        catch { /* Not critical */ }
    }

    private static string BuildLaunchArgs(ServerConfiguration cfg)
    {
        // Guide format: WSServer-Win64-Shipping.exe Level01_Main -server -forcepassthrough
        //               -UTF8Output -log -PORT=8777 -QueryPort=27015 -EchoPort=18888
        //               -SteamServerName="name" -MaxPlayers=20 -PSW="pw" -adminpsw="pw" -pve
        var sb = new StringBuilder();

        // Level name is positional arg #1 (required)
        sb.Append(string.IsNullOrWhiteSpace(cfg.MapName) ? "Level01_Main" : cfg.MapName);

        // Required flags
        sb.Append(" -server");
        sb.Append(" -forcepassthrough");
        sb.Append(" -UTF8Output");
        sb.Append(" -log");

        // Network
        sb.Append($" -PORT={cfg.GamePort}");
        sb.Append($" -QueryPort={cfg.QueryPort}");
        sb.Append($" -EchoPort={cfg.EchoPort}");

        // Multi-homed machines: listen on one specific local address
        if (!string.IsNullOrWhiteSpace(cfg.MultihomeIp))
            sb.Append($" -MULTIHOME={cfg.MultihomeIp.Trim()}");

        // Identity — embedded quotes would break the quoted args, so strip them
        sb.Append($" -SteamServerName=\"{StripQuotes(cfg.ServerName)}\"");
        sb.Append($" -MaxPlayers={cfg.MaxPlayers}");

        if (!string.IsNullOrWhiteSpace(cfg.ServerPassword))
            sb.Append($" -PSW=\"{StripQuotes(cfg.ServerPassword)}\"");

        if (!string.IsNullOrWhiteSpace(cfg.AdminPassword))
            sb.Append($" -adminpsw=\"{StripQuotes(cfg.AdminPassword)}\"");

        if (cfg.PveMode)
            sb.Append(" -pve");

        // RCON (optional — requires password + bind address)
        if (cfg.RconEnabled && !string.IsNullOrWhiteSpace(cfg.RconPassword))
        {
            sb.Append($" -rconpsw=\"{StripQuotes(cfg.RconPassword)}\"");
            sb.Append($" -rconaddr={cfg.RconAddress}");
            sb.Append($" -rconport={cfg.RconPort}");
        }

        // Server permissions bitmask — persists ban/mute/whitelist state across restarts.
        // Without this, all permission lists are disabled on every server restart.
        if (cfg.ServerPermissionMask > 0)
            sb.Append($" -serverpm={cfg.ServerPermissionMask}");

        // Cluster args
        if (cfg.ClusterRole != ClusterRole.Standalone)
        {
            sb.Append($" -serverid={cfg.ClusterId}");
            if (cfg.ClusterRole == ClusterRole.MainServer)
                sb.Append($" -mainserverport={cfg.ClusterMainPort}");
            else if (cfg.ClusterRole == ClusterRole.ClientServer && !string.IsNullOrWhiteSpace(cfg.ClusterClientConnect))
                sb.Append($" -clientserverconnect={cfg.ClusterClientConnect.Trim()}");
        }

        // Mods — must use backslash-escaped quotes so the server exe receives them literally
        if (cfg.Mods.Count > 0)
            sb.Append($" -mod=\\\"{string.Join(",", cfg.Mods)}\\\"");

        if (!string.IsNullOrWhiteSpace(cfg.CustomLaunchArgs))
            sb.Append($" {cfg.CustomLaunchArgs.Trim()}");

        return sb.ToString();
    }

    private static string StripQuotes(string s) => s.Replace("\"", "");

    private void SetState(ServerState s)
    {
        // A server that made it back to Running has recovered — give future
        // crashes a fresh restart budget instead of exhausting it over weeks.
        if (s == ServerState.Running) _restartAttempts = 0;
        _state = s;
        StateChanged?.Invoke(this, s);
    }


    private void Emit(string msg) => OutputReceived?.Invoke(this, msg);
}
