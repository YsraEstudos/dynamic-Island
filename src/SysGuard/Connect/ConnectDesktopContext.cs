using System.Drawing;
using System.Windows.Forms;

namespace SysGuard.Connect;

internal sealed class ConnectDesktopContext : ApplicationContext
{
    private readonly ConnectSettings _settings;
    private readonly ConnectIdentity _identity;
    private readonly PeerStore _peers;
    private readonly ConnectAgent _agent;
    private readonly Control _dispatcher = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _activation;
    private readonly NotifyIcon? _tray;
    private readonly ContextMenuStrip? _menu;
    private DevicesForm? _devices;
    private volatile bool _exiting;
    private bool _exitAfterWindowCloses;

    public ConnectDesktopContext(string activationName, ConnectSettings settings, ConnectIdentity identity,
        PeerStore peers, ConnectAgent agent, bool background, string? file)
    {
        _settings = settings;
        _identity = identity;
        _peers = peers;
        _agent = agent;
        _ = _dispatcher.Handle;
        _activation = ConnectActivationPipe.ListenAsync(activationName, OnActivation, _stop.Token);

        if (background)
        {
            _menu = new ContextMenuStrip();
            _menu.Items.Add("Dispositivos", null, (_, _) => ShowDevices(null));
            _menu.Items.Add("Sair do Guardion Connect", null, (_, _) => ExitThread());
            _tray = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "Guardion Connect",
                ContextMenuStrip = _menu,
                Visible = true,
            };
            _tray.DoubleClick += (_, _) => ShowDevices(null);
        }
        else
        {
            ShowDevices(file);
        }
    }

    private void OnActivation(string? file)
    {
        if (_exiting) return;
        _dispatcher.BeginInvoke(new Action(() => ShowDevices(file)));
    }

    private void ShowDevices(string? file)
    {
        if (_exiting) return;
        if (_devices is null)
        {
            var window = new DevicesForm(_settings, _identity, _peers, file, _agent);
            _devices = window;
            window.FormClosed += (_, _) =>
            {
                _devices = null;
                if (_tray is null || _exitAfterWindowCloses) ExitThread();
            };
            window.Show();
        }
        else if (file is not null)
        {
            _devices.SelectExplorerFile(file);
        }

        if (_devices.WindowState == FormWindowState.Minimized)
            _devices.WindowState = FormWindowState.Normal;
        _devices.Activate();
    }

    protected override void ExitThreadCore()
    {
        if (_exiting) return;
        if (_devices is { } window)
        {
            _exitAfterWindowCloses = true;
            window.Close();
            return;
        }
        _exiting = true;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _exiting = true;
            _stop.Cancel();
            try { _activation.Wait(TimeSpan.FromSeconds(3)); }
            catch (AggregateException) { /* encerramento do pipe */ }
            _devices?.Dispose();
            _tray?.Dispose();
            _menu?.Dispose();
            _dispatcher.Dispose();
            _stop.Dispose();
        }
        base.Dispose(disposing);
    }
}
