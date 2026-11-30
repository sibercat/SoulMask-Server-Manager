using System.IO.Compression;

namespace SoulMaskServerManager.Services;

/// <summary>What a backup zip actually holds.</summary>
public enum BackupContents { World, SettingsOnly, Unreadable }

public class BackupService
{
    private readonly string _serverFilesDir;
    private readonly string _backupsDir;
    private readonly FileLogger _logger;

    private System.Threading.Timer? _timer;
    private DateTime _nextBackupTime = DateTime.MaxValue;
    private bool _enabled;
    private int _intervalHours;
    private int _keepCount;

    // A manual backup and the timer must not overlap: both would ask the game
    // for the same snapshot file.
    private readonly SemaphoreSlim _backupLock = new(1, 1);

    // Name the game writes its snapshot under (Worlds\Dedicated\<map>\<name>.db).
    // Fixed, so a file left behind by an interrupted backup is recognised and removed.
    private const string SnapshotName = "ManagerBackupSnapshot";
    private static readonly TimeSpan SnapshotTimeout = TimeSpan.FromMinutes(3);

    public event EventHandler<string>? BackupCreated;
    public event EventHandler<string>? BackupFailed;
    /// <summary>Progress and fallbacks worth showing in the console.</summary>
    public event EventHandler<string>? StatusMessage;

    /// <summary>Current server state — decides whether the game must make the world snapshot.</summary>
    public Func<ServerState>? GetServerState { get; set; }
    /// <summary>Sends a console command over EchoPort; null if the server didn't answer.</summary>
    public Func<string, Task<string?>>? SendServerCommand { get; set; }

    public BackupService(string rootDir, FileLogger logger)
    {
        _serverFilesDir = Path.Combine(rootDir, "ServerFiles");
        _backupsDir     = Path.Combine(rootDir, "Backups");
        _logger         = logger;
        Directory.CreateDirectory(_backupsDir);
    }

    public void Configure(bool enabled, int intervalHours, int keepCount)
    {
        _enabled       = enabled;
        _intervalHours = Math.Max(1, intervalHours);
        _keepCount     = Math.Max(1, keepCount);

        _timer?.Dispose();
        if (!enabled) { _nextBackupTime = DateTime.MaxValue; return; }

        _nextBackupTime = DateTime.Now.AddHours(_intervalHours);
        _timer = new System.Threading.Timer(OnTimerTick, null,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    private async void OnTimerTick(object? _)
    {
        if (_enabled && DateTime.Now >= _nextBackupTime)
        {
            _nextBackupTime = DateTime.Now.AddHours(_intervalHours);
            await CreateBackupAsync();
        }
    }

    // ── Create ────────────────────────────────────────────────────────

    /// <summary>
    /// Zips WS\Saved (minus logs). While the server runs, the world lives in the
    /// game's memory and world.db is locked and only rewritten on autosave, so
    /// the world comes from a snapshot the game writes on request ("bk").
    ///
    /// Earlier versions skipped any file they couldn't open and still reported
    /// success — every backup taken while the server ran silently had no world.
    /// Now a world or account database that can't be backed up fails the backup.
    /// </summary>
    public async Task<string?> CreateBackupAsync(string? preservePath = null)
    {
        string savedDir = Path.Combine(_serverFilesDir, "WS", "Saved");
        if (!Directory.Exists(savedDir))
        {
            Fail("Saved folder not found — server has not been run yet.");
            return null;
        }

        await _backupLock.WaitAsync();
        string? snapshot = null;
        var tempFiles = new List<string>();
        // Named after taking the lock — a backup that waited for another one
        // would otherwise reuse its timestamp and collide on the final rename.
        string timestamp  = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string backupPath = Path.Combine(_backupsDir, $"SoulMaskBackup_{timestamp}.zip");
        for (int n = 2; File.Exists(backupPath); n++)
            backupPath = Path.Combine(_backupsDir, $"SoulMaskBackup_{timestamp}_{n}.zip");
        // Written under a temporary name and renamed once verified, so an
        // interrupted backup never shows up in the list as a real one.
        string partialPath = backupPath + ".partial";

        try
        {
            Directory.CreateDirectory(_backupsDir);
            var state = GetServerState?.Invoke() ?? ServerState.Stopped;

            if (state == ServerState.Running)
            {
                var (path, problem) = await TakeGameSnapshotAsync(savedDir);
                snapshot = path;
                if (snapshot == null)
                    Status($"The game couldn't make a world snapshot ({problem}) — backing up the world " +
                           "as the server last saved it instead.");
            }

            var worldDbs = Directory.GetFiles(savedDir, "world.db", SearchOption.AllDirectories)
                                    .Where(f => IsUnder(f, Path.Combine(savedDir, "Worlds")))
                                    .ToList();

            await Task.Run(() =>
            {
                using (var archive = ZipFile.Open(partialPath, ZipArchiveMode.Create))
                {
                    foreach (string file in Directory.GetFiles(savedDir, "*", SearchOption.AllDirectories))
                    {
                        if (IsUnder(file, Path.Combine(savedDir, "Logs"))) continue;
                        if (snapshot != null && PathEquals(file, snapshot)) continue;   // goes in as world.db

                        string entryName = Path.GetRelativePath(savedDir, file).Replace('\\', '/');
                        bool isDatabase  = file.EndsWith(".db", StringComparison.OrdinalIgnoreCase);

                        try
                        {
                            string source = file;
                            if (snapshot != null && PathEquals(file, Path.Combine(Path.GetDirectoryName(snapshot)!, "world.db")))
                                source = snapshot;   // the game's fresh, consistent copy of this world
                            else if (isDatabase && state != ServerState.Stopped && state != ServerState.NotInstalled)
                                source = CopyWhileUnchanged(file, tempFiles);   // the server may write it mid-copy

                            AddFile(archive, source, entryName, File.GetLastWriteTime(file));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // Losing a crash report is fine; losing the world is not
                            if (isDatabase)
                                throw new IOException($"Couldn't read {entryName}: {ex.Message}", ex);
                            _logger.Warning($"Backup skipped {entryName}: {ex.Message}");
                        }
                    }
                }

                // Belt and braces: never hand back a backup that lost the world
                if (worldDbs.Count > 0 && Inspect(partialPath) != BackupContents.World)
                    throw new IOException("the finished backup did not contain the world — discarded.");

                File.Move(partialPath, backupPath);
            });

            _logger.Info($"Backup created: {backupPath}");
            CleanOldBackups(preservePath);
            BackupCreated?.Invoke(this, backupPath);
            return backupPath;
        }
        catch (Exception ex)
        {
            _logger.Error("Backup failed.", ex);
            TryDelete(partialPath);
            Fail(ex.Message);
            return null;
        }
        finally
        {
            if (snapshot != null) TryDelete(snapshot);
            foreach (var f in tempFiles) TryDelete(f);
            _backupLock.Release();
        }
    }

    /// <summary>
    /// Asks the game to write its in-memory world to a database file ("SaveWorld 0"
    /// then "bk"), and waits for it to finish. Measured on a real server: the file
    /// appears within ~8 s and passes SQLite's integrity check.
    /// </summary>
    private async Task<(string? Path, string? Problem)> TakeGameSnapshotAsync(string savedDir)
    {
        if (SendServerCommand == null) return (null, "no console connection");

        string worldsDir = Path.Combine(savedDir, "Worlds");
        if (!Directory.Exists(worldsDir)) return (null, "no Worlds folder");

        // A leftover from an interrupted backup must not be taken for this one
        foreach (var old in Directory.GetFiles(worldsDir, SnapshotName + ".db", SearchOption.AllDirectories))
            TryDelete(old);

        Status("Asking the server for a world snapshot...");
        if (await SendServerCommand("SaveWorld 0") == null)
            return (null, "the server's console port (EchoPort) did not answer");
        if (await SendServerCommand($"bk {SnapshotName}") == null)
            return (null, "the server's console port (EchoPort) did not answer");

        var deadline = DateTime.UtcNow + SnapshotTimeout;
        while (DateTime.UtcNow < deadline)
        {
            string? file = Directory.GetFiles(worldsDir, SnapshotName + ".db", SearchOption.AllDirectories)
                                    .FirstOrDefault();
            if (file != null && IsFinishedDatabase(file))
                return (file, null);
            await Task.Delay(1000);
        }
        return (null, $"no snapshot after {SnapshotTimeout.TotalMinutes:0} minutes");
    }

    /// <summary>
    /// True once the game has closed the file (a share-read open fails while
    /// anything still has it open for writing) and it looks like a database.
    /// </summary>
    private static bool IsFinishedDatabase(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return HasSqliteHeader(fs);
        }
        catch (IOException) { return false; }
    }

    private static bool HasSqliteHeader(Stream s)
    {
        if (s.Length < 512) return false;
        var header = new byte[16];
        s.ReadExactly(header);
        return header.AsSpan().SequenceEqual("SQLite format 3\0"u8);
    }

    /// <summary>
    /// Copies a database the server may write at any moment (e.g. its autosave)
    /// and keeps the copy only if the file didn't change while it was read —
    /// otherwise the copy could mix old and new pages.
    /// </summary>
    private string CopyWhileUnchanged(string file, List<string> tempFiles)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            var before = (new FileInfo(file).Length, File.GetLastWriteTimeUtc(file));
            string temp = Path.Combine(_backupsDir, $".copy-{Guid.NewGuid():N}.db");
            tempFiles.Add(temp);

            using (var src = OpenShared(file))
            using (var dst = File.Create(temp))
            {
                src.CopyTo(dst);
            }

            var after = (new FileInfo(file).Length, File.GetLastWriteTimeUtc(file));
            bool valid;
            using (var check = File.OpenRead(temp)) valid = HasSqliteHeader(check);
            if (before == after && valid) return temp;

            _logger.Info($"{Path.GetFileName(file)} changed while being copied — retrying ({attempt}/5).");
            Thread.Sleep(2000);
        }
        throw new IOException($"{Path.GetFileName(file)} kept changing while being copied.");
    }

    // ZipFile.CreateEntryFromFile opens with FileShare.Read, which fails on any
    // file the server has open for writing. That was the original bug.
    private static FileStream OpenShared(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static void AddFile(ZipArchive archive, string source, string entryName, DateTime lastWrite)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = lastWrite;
        using var src = OpenShared(source);
        using var dst = entry.Open();
        src.CopyTo(dst);
    }

    /// <summary>
    /// Reads a backup's file list. A backup without a world database is not a
    /// usable save — restoring one would replace the world with nothing.
    /// </summary>
    public static BackupContents Inspect(string zipPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            // Older backups stored backslash paths; normalise both
            bool hasWorld = archive.Entries.Any(e =>
            {
                string name = e.FullName.Replace('\\', '/');
                return e.Length > 0 &&
                       name.StartsWith("Worlds/", StringComparison.OrdinalIgnoreCase) &&
                       name.EndsWith("/world.db", StringComparison.OrdinalIgnoreCase);
            });
            return hasWorld ? BackupContents.World : BackupContents.SettingsOnly;
        }
        catch { return BackupContents.Unreadable; }
    }

    // ── Restore ───────────────────────────────────────────────────────

    public async Task<(bool Ok, string? Error)> RestoreBackupAsync(string backupPath)
    {
        // Restore replaces the whole Saved folder — a world-less backup would delete the world
        if (Inspect(backupPath) != BackupContents.World)
            return (false, "This backup does not contain a world save.");

        string savedDir = Path.Combine(_serverFilesDir, "WS", "Saved");
        // Extract next to Saved so the final swap is a same-volume Directory.Move
        string tempDir = Path.Combine(_serverFilesDir, "WS", "_restore_tmp");
        try
        {
            // 1. Extract FIRST — a missing/corrupt zip fails here, before the
            //    live save is touched.
            await Task.Run(() =>
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
                ZipFile.ExtractToDirectory(backupPath, tempDir);
            });

            // 2. Safety backup of the current state. Pass backupPath so the
            //    retention cleanup can't delete the zip being restored. If it
            //    can't be made, stop — overwriting without one is how saves get lost.
            if (Directory.Exists(savedDir) &&
                await CreateBackupAsync(preservePath: backupPath) == null)
                return (false, "Couldn't make a safety backup of the current save first.");

            // 3. Swap the extracted files into place.
            await Task.Run(() =>
            {
                if (Directory.Exists(savedDir))
                    Directory.Delete(savedDir, recursive: true);
                Directory.Move(tempDir, savedDir);
            });

            _logger.Info($"Backup restored from: {backupPath}");
            return (true, null);
        }
        catch (Exception ex)
        {
            _logger.Error("Restore failed.", ex);
            return (false, ex.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch { /* best effort */ }
        }
    }

    // ── List / delete ─────────────────────────────────────────────────

    public List<(string Path, DateTime Date, long SizeBytes)> GetBackups()
    {
        if (!Directory.Exists(_backupsDir)) return [];
        return Directory.GetFiles(_backupsDir, "*.zip")
            .Select(f => (f, File.GetLastWriteTime(f), new FileInfo(f).Length))
            .OrderByDescending(x => x.Item2)
            .ToList();
    }

    public bool DeleteBackup(string path)
    {
        try { File.Delete(path); return true; }
        catch (Exception ex) { _logger.Error("Failed to delete backup.", ex); return false; }
    }

    private void CleanOldBackups(string? preservePath = null)
    {
        var backups = GetBackups();
        foreach (var (path, _, _) in backups.Skip(_keepCount))
        {
            if (preservePath != null &&
                string.Equals(path, preservePath, StringComparison.OrdinalIgnoreCase))
                continue;
            try { File.Delete(path); _logger.Info($"Deleted old backup: {path}"); }
            catch { /* best effort */ }
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private void Fail(string reason)
    {
        _logger.Warning($"Backup failed: {reason}");
        BackupFailed?.Invoke(this, reason);
    }

    private void Status(string message)
    {
        _logger.Info(message);
        StatusMessage?.Invoke(this, message);
    }

    private static bool IsUnder(string file, string dir) =>
        Path.GetFullPath(file).StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar,
                                          StringComparison.OrdinalIgnoreCase);

    private static bool PathEquals(string a, string b) =>
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    public DateTime NextBackupTime => _nextBackupTime;
    public string BackupsDirectory => _backupsDir;

    public void Dispose() => _timer?.Dispose();
}
