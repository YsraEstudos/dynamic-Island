using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Imaging = System.Drawing.Imaging;
using WinForms = System.Windows.Forms;

namespace Island.App.Shell;

/// <summary>
/// Notification-area icon with a context menu (Settings, Reset position, Pause island, SysGuard protection and
/// Guardion Connect actions). There is no Quit action: the island cannot be closed from the tray.
/// One tray for the fused app: the SysGuard items are the old SysGuard tray's, hosted by <see cref="SysGuardHost"/>
/// in this same process. Must be created and disposed on the UI thread.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const int IconSize = 32;

    private readonly Action _openSettings;
    private readonly Action _resetPosition;
    private readonly Action<bool> _setPaused;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _pauseItem;
    private readonly WinForms.ToolStripMenuItem _stopMentalSiteItem;
    private readonly WinForms.ToolStripMenuItem _protectionStatusItem;
    private readonly WinForms.ToolStripMenuItem _toggleProtectionItem;
    private readonly WinForms.ToolStripMenuItem _changePasswordItem;
    private readonly WinForms.ToolStripMenuItem _uninstallProtectionItem;
    private readonly WinForms.ToolStripMenuItem _repairProtectionItem;
    private readonly Action? _protectionMenuOpening;
    private readonly Drawing.Icon _icon;
    private readonly IntPtr _iconHandle;
    private bool _isPaused;
    private bool _disposed;

    public TrayIconService(Action openSettings, Action resetPosition, Action<bool> setPaused,
        Action? openConnectDevices = null, Action? openConnectPreview = null, Action? openConnectDoctor = null,
        Action? toggleProtection = null, Action? changePassword = null, Action? uninstallProtection = null,
        Action? repairProtection = null, Action? protectionMenuOpening = null,
        Action? restartAsAdmin = null,
        Action? openMentalSite = null, Action? stopMentalSite = null)
    {
        _openSettings = openSettings ?? throw new ArgumentNullException(nameof(openSettings));
        _resetPosition = resetPosition ?? throw new ArgumentNullException(nameof(resetPosition));
        _setPaused = setPaused ?? throw new ArgumentNullException(nameof(setPaused));
        _protectionMenuOpening = protectionMenuOpening;

        // App icon from Assets\AppIcon.ico (also embedded in the exe); the drawn capsule is a fallback.
        var (icon, iconHandle) = CreateIcon();
        _icon = icon;
        _iconHandle = iconHandle;

        var settingsItem = new WinForms.ToolStripMenuItem("Configurações…");
        settingsItem.Click += (_, _) => _openSettings();

        var resetItem = new WinForms.ToolStripMenuItem("Restaurar posição");
        resetItem.Click += (_, _) => _resetPosition();

        _pauseItem = new WinForms.ToolStripMenuItem("Pausar ilha") { CheckOnClick = false };
        _pauseItem.Click += (_, _) => OnPauseClicked();

        // SysGuard side of the fusion: protection status/actions and Guardion Connect, in this same tray.
        _protectionStatusItem = new WinForms.ToolStripMenuItem("Proteção do SysGuard: verificando...") { Enabled = false };
        _toggleProtectionItem = new WinForms.ToolStripMenuItem("Desativar proteção do SysGuard...") { Visible = false };
        _toggleProtectionItem.Click += (_, _) => toggleProtection?.Invoke();
        _changePasswordItem = new WinForms.ToolStripMenuItem("Alterar senha do SysGuard...") { Visible = false };
        _changePasswordItem.Click += (_, _) => changePassword?.Invoke();
        _uninstallProtectionItem = new WinForms.ToolStripMenuItem("Desinstalar proteção do SysGuard...") { Visible = false };
        _uninstallProtectionItem.Click += (_, _) => uninstallProtection?.Invoke();
        _repairProtectionItem = new WinForms.ToolStripMenuItem("Reparar instalação do SysGuard (administrador)...") { Visible = false };
        _repairProtectionItem.Click += (_, _) => repairProtection?.Invoke();

        var devicesItem = new WinForms.ToolStripMenuItem("Guardion Connect — Dispositivos...");
        devicesItem.Click += (_, _) => openConnectDevices?.Invoke();
        var previewItem = new WinForms.ToolStripMenuItem("Guardion Connect (prévia)...");
        previewItem.Click += (_, _) => openConnectPreview?.Invoke();
        var doctorItem = new WinForms.ToolStripMenuItem("Diagnóstico do Connect...");
        doctorItem.Click += (_, _) => openConnectDoctor?.Invoke();

        var openMentalSiteItem = new WinForms.ToolStripMenuItem("Abrir Rotina Blindada (HTTPS)");
        openMentalSiteItem.Click += (_, _) => openMentalSite?.Invoke();
        _stopMentalSiteItem = new WinForms.ToolStripMenuItem("Encerrar site Rotina Blindada") { Visible = false };
        _stopMentalSiteItem.Click += (_, _) => stopMentalSite?.Invoke();

        _menu = new WinForms.ContextMenuStrip();
        _menu.Items.Add(openMentalSiteItem);
        _menu.Items.Add(_stopMentalSiteItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(settingsItem);
        _menu.Items.Add(resetItem);
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_protectionStatusItem);
        _menu.Items.Add(_toggleProtectionItem);
        _menu.Items.Add(_changePasswordItem);
        _menu.Items.Add(_uninstallProtectionItem);
        _menu.Items.Add(_repairProtectionItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(devicesItem);
        _menu.Items.Add(previewItem);
        _menu.Items.Add(doctorItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        if (restartAsAdmin is not null)
        {
            // A bandeja abre em integridade média (para o arrastar-e-soltar do Explorer funcionar);
            // este item sobe a ilha elevada sob demanda, sem pedir UAC nos lançamentos normais.
            var restartAdminItem = new WinForms.ToolStripMenuItem("Reiniciar como administrador...");
            restartAdminItem.Click += (_, _) => restartAsAdmin.Invoke();
            _menu.Items.Add(restartAdminItem);
        }

        _menu.Opening += (_, _) => _protectionMenuOpening?.Invoke();

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _icon,
            Text = "Dynamic Island",
            ContextMenuStrip = _menu,
        };
        _notifyIcon.DoubleClick += (_, _) => _openSettings();
        _notifyIcon.Visible = true;
    }

    /// <summary>True when the island is paused (as shown by the menu check mark).</summary>
    public bool IsPaused => _isPaused;

    /// <summary>
    /// Re-adds the icon to the notification area. WinForms' NotifyIcon already re-creates itself on the
    /// "TaskbarCreated" broadcast; this explicit toggle is a safety net the island calls on the same signal.
    /// Idempotent, and must run on the UI thread.
    /// </summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        _notifyIcon.Visible = false;
        _notifyIcon.Visible = true;
    }

    /// <summary>Shows or hides the manual stop action for the on-demand Rotina Blindada HTTPS server.</summary>
    public void SetMentalSiteRunning(bool running)
    {
        if (_disposed) return;
        _stopMentalSiteItem.Visible = running;
    }

    /// <summary>Updates the check mark without invoking the pause callback.</summary>
    public void SetPaused(bool paused)
    {
        if (_disposed)
        {
            return;
        }

        _isPaused = paused;
        _pauseItem.Checked = paused;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip = null;
        _notifyIcon.Icon = null;
        _notifyIcon.Dispose();

        _menu.Dispose();

        // An icon drawn from a GDI handle is not owned by Icon, so that handle is released explicitly here.
        _icon.Dispose();
        if (_iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
        }
    }

    /// <summary>Updates the SysGuard protection status line. Must run on the UI thread.</summary>
    public void SetProtectionStatus(string text)
    {
        if (_disposed)
        {
            return;
        }

        _protectionStatusItem.Text = text;
    }

    /// <summary>Shows/hides the SysGuard protection actions to match service availability. Must run on the UI thread.</summary>
    public void SetProtectionActions(string toggleText, bool available, bool busy = false, bool degraded = false,
        bool canToggle = true, bool canRepair = true)
    {
        if (_disposed)
        {
            return;
        }

        _toggleProtectionItem.Text = toggleText;
        _toggleProtectionItem.Visible = available && canToggle;
        _changePasswordItem.Visible = available && canToggle;
        _uninstallProtectionItem.Visible = available;
        _repairProtectionItem.Text = degraded ? "Reaplicar proteção do SysGuard" : "Reparar proteção do SysGuard";
        _repairProtectionItem.Visible = !busy && canRepair && (!available || degraded);
    }

    private void OnPauseClicked()
    {
        if (_disposed)
        {
            return;
        }

        bool next = !_isPaused;
        SetPaused(next);
        _setPaused(next);
    }

    /// <summary>Loads the app icon; falls back to a drawn black capsule when the asset is missing or unreadable.</summary>
    private static (Drawing.Icon Icon, IntPtr HandleToDestroy) CreateIcon()
    {
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (System.IO.File.Exists(path))
        {
            try
            {
                return (new Drawing.Icon(path, IconSize, IconSize), IntPtr.Zero);
            }
            catch (Exception ex) when (ex is ArgumentException or System.IO.IOException or UnauthorizedAccessException
                                           or System.Runtime.InteropServices.COMException)
            {
                // Fall through to the drawn capsule.
            }
        }

        IntPtr handle = CreateCapsuleIconHandle();
        return (Drawing.Icon.FromHandle(handle), handle);
    }

    /// <summary>Renders a black capsule with a white outline and returns its GDI icon handle.</summary>
    private static IntPtr CreateCapsuleIconHandle()
    {
        using var bitmap = new Drawing.Bitmap(IconSize, IconSize, Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        {
            graphics.Clear(Drawing.Color.Transparent);
            graphics.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = Drawing2D.PixelOffsetMode.HighQuality;

            var bounds = new Drawing.RectangleF(1.5f, 7f, IconSize - 3f, IconSize - 14f);
            using var path = CapsulePath(bounds);
            using var fill = new Drawing.SolidBrush(Drawing.Color.Black);
            using var outline = new Drawing.Pen(Drawing.Color.White, 1.5f);

            graphics.FillPath(fill, path);
            graphics.DrawPath(outline, path);
        }

        return bitmap.GetHicon();
    }

    private static Drawing2D.GraphicsPath CapsulePath(Drawing.RectangleF rect)
    {
        float radius = rect.Height;
        var path = new Drawing2D.GraphicsPath();
        path.AddArc(rect.X, rect.Y, radius, radius, 90, 180);
        path.AddArc(rect.Right - radius, rect.Y, radius, radius, 270, 180);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}
