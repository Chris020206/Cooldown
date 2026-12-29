using System.Drawing;
using System.Windows.Forms;

namespace Cooldown.Desktop.Services;

/// <summary>
/// The icon in the notification area: opens the window, quits the app and shows notifications.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly Icon _icon;

    public TrayIconService(Action open, Action exit)
    {
        using var stream = System.Windows.Application.GetResourceStream(
            new Uri("pack://application:,,,/Cooldown.Desktop;component/Assets/cooldown.ico")).Stream;
        _icon = new Icon(stream, SystemInformation.SmallIconSize);

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Cooldown", null, (_, _) => open());
        menu.Items.Add("Exit", null, (_, _) => exit());

        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "Cooldown.gg",
            ContextMenuStrip = menu,
            Visible = true
        };
        _notifyIcon.DoubleClick += (_, _) => open();
        _notifyIcon.BalloonTipClicked += (_, _) => open();
    }

    public void SetStatus(string status) => _notifyIcon.Text = status.Length > 63 ? status[..63] : status;

    public void Show(string title, string message) => _notifyIcon.ShowBalloonTip(3000, title, message, ToolTipIcon.None);

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Dispose();
        _icon.Dispose();
    }
}
