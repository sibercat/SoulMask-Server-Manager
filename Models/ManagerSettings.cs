namespace SoulMaskServerManager.Models;

/// <summary>
/// Settings for the manager window itself, shared by every server instance.
/// Stored in SoulMaskServer\_manager.json (per-instance settings live in each
/// instance's launcher_settings.json).
/// </summary>
public class ManagerSettings
{
    public bool MinimizeToTray { get; set; } = false;
    public bool StartMinimized { get; set; } = false;
}
