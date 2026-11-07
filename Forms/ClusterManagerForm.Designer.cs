#nullable enable
using SoulMaskServerManager.Helpers;
namespace SoulMaskServerManager.Forms;

partial class ClusterManagerForm
{
    private System.ComponentModel.IContainer? components = null;

    protected MenuStrip menuStrip;
    protected ToolStripMenuItem menuFile, menuHelp, menuHelpAbout, menuCheckUpdates;
    protected ToolStripMenuItem menuAddInstance, menuRenameInstance, menuRemoveInstance, menuExit;
    protected ToolStripMenuItem menuOptions, menuMinimizeToTray, menuStartMinimized;
    protected NotifyIcon trayIcon;
    protected ContextMenuStrip trayMenu;
    protected ToolStripMenuItem trayMenuOpen, trayMenuExit;
    protected DarkTabControl tcInstances;
    protected StatusStrip statusStrip;
    protected ToolStripStatusLabel lblUpdate;

    protected override void Dispose(bool disposing)
    {
        if (disposing && components != null) components.Dispose();
        base.Dispose(disposing);
    }

    private void InitializeComponent()
    {
        components = new System.ComponentModel.Container();
        SuspendLayout();

        Text          = $"SoulMask Server Manager  v{Application.ProductVersion}";
        Size          = new Size(1280, 820);
        MinimumSize   = new Size(1100, 700);
        StartPosition = FormStartPosition.CenterScreen;
        Font          = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
        Icon          = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;

        // ── Menu ─────────────────────────────────────────────────────
        menuStrip = new MenuStrip();

        menuFile   = new ToolStripMenuItem("File");
        menuHelp   = new ToolStripMenuItem("Help");

        menuAddInstance    = new ToolStripMenuItem("Add Server Instance…");
        menuRenameInstance = new ToolStripMenuItem("Rename Current Instance…");
        menuRemoveInstance = new ToolStripMenuItem("Remove Current Instance…");
        menuExit           = new ToolStripMenuItem("Exit");

        menuFile.DropDownItems.AddRange([
            menuAddInstance,
            menuRenameInstance,
            menuRemoveInstance,
            new ToolStripSeparator(),
            menuExit
        ]);

        menuCheckUpdates = new ToolStripMenuItem("Check for Updates…");
        menuHelpAbout    = new ToolStripMenuItem("About");
        menuHelp.DropDownItems.AddRange([menuCheckUpdates, new ToolStripSeparator(), menuHelpAbout]);

        menuOptions        = new ToolStripMenuItem("Options");
        menuMinimizeToTray = new ToolStripMenuItem("Minimize to System Tray") { CheckOnClick = true };
        menuStartMinimized = new ToolStripMenuItem("Start Minimized")         { CheckOnClick = true };
        menuOptions.DropDownItems.AddRange([menuMinimizeToTray, menuStartMinimized]);

        menuStrip.Items.AddRange([menuFile, menuOptions, menuHelp]);

        // ── Tray icon (shown while "Minimize to System Tray" is on) ──
        trayMenuOpen = new ToolStripMenuItem("Open") { Font = new Font("Segoe UI", 9f, FontStyle.Bold) };
        trayMenuExit = new ToolStripMenuItem("Exit");
        trayMenu = new ContextMenuStrip(components);
        trayMenu.Items.AddRange([trayMenuOpen, new ToolStripSeparator(), trayMenuExit]);

        trayIcon = new NotifyIcon(components)
        {
            Icon             = Icon,
            Text             = "SoulMask Server Manager",
            ContextMenuStrip = trayMenu,
            Visible          = false
        };

        // ── Tab control — one tab per server instance ─────────────────
        tcInstances = new DarkTabControl
        {
            Dock     = DockStyle.Fill,
            Font     = new Font("Segoe UI", 10f, FontStyle.Bold),
            Padding  = new Point(18, 6),
            ItemSize = new Size(180, 32)
        };

        // ── Status strip — shows all instances at a glance ───────────
        statusStrip = new StatusStrip { SizingGrip = false };

        // Update notice — right-aligned so instance labels (re)added on the
        // left by SyncStatusStripOrder never displace it
        lblUpdate = new ToolStripStatusLabel
        {
            Alignment       = ToolStripItemAlignment.Right,
            Visible         = false,
            IsLink          = true,
            LinkColor       = Color.FromArgb(255, 152, 0),
            ActiveLinkColor = Color.FromArgb(255, 193, 7),
            ToolTipText     = "Click to open the GitHub releases page"
        };
        statusStrip.Items.Add(lblUpdate);

        Controls.Add(tcInstances);
        Controls.Add(statusStrip);
        Controls.Add(menuStrip);
        MainMenuStrip = menuStrip;

        ResumeLayout(false);
        PerformLayout();
    }
}
