using System.Runtime.InteropServices;
using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Imaging = System.Drawing.Imaging;
using WinForms = System.Windows.Forms;

namespace Island.App.Shell;

/// <summary>
/// Notification-area icon with a context menu (Settings, Reset position, Pause island and
/// Guardion Connect actions). There is no Quit action: the island cannot be closed from the tray.
/// The Connect items are served by <see cref="SysGuardHost"/>. Must be created and disposed on the UI thread.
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
    private readonly Drawing.Icon _icon;
    private readonly IntPtr _iconHandle;
    private bool _isPaused;
    private bool _disposed;

    public TrayIconService(Action openSettings, Action resetPosition, Action<bool> setPaused,
        Action? openConnectDevices = null, Action? openConnectPreview = null, Action? openConnectDoctor = null,
        Action? restartAsAdmin = null,
        Action? openMentalSite = null, Action? stopMentalSite = null)
    {
        _openSettings = openSettings ?? throw new ArgumentNullException(nameof(openSettings));
        _resetPosition = resetPosition ?? throw new ArgumentNullException(nameof(resetPosition));
        _setPaused = setPaused ?? throw new ArgumentNullException(nameof(setPaused));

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
