using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

// Both namespaces define Application; the tray needs the WPF one to read a packed resource.
using Application = System.Windows.Application;

namespace LAM.App.Services;

/// <summary>
/// The notification-area icon, and the minimise-to-tray behaviour that gives it a purpose.
///
/// WPF has no tray icon of its own, so this wraps the WinForms <see cref="NotifyIcon"/> — the only
/// supported route, and the reason the project enables WindowsForms. Nothing else from that stack is
/// used: the flyout and the balloon are ordinary WPF windows.
///
/// The icon is the 16px SIMPLIFIED cut, not a scaled-down crest. The handoff is explicit that the
/// filigree loses definition below 32px, and the tray is the one place the app is drawn that small.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _quickSwapItem;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _appearItem;
    private readonly ToolStripMenuItem _lockItem;
    private readonly ToolStripMenuItem _exitItem;

    public event Action? Activated;
    public event Action? OpenRequested;
    public event Action? LockRequested;
    public event Action? ExitRequested;

    /// <summary>Raised when the status submenu is used. Null mode means the submenu is unavailable.</summary>
    public event Action<LAM.Core.Stealth.StealthMode>? StealthModeRequested;

    /// <summary>Reads the current mode so the menu can tick it. Null while stealth is switched off.</summary>
    public Func<LAM.Core.Stealth.StealthMode?>? StealthMode { get; set; }

    public TrayIcon()
    {
        _icon = new NotifyIcon
        {
            Text = "Hextech Manager",
            Visible = true,
            Icon = LoadIcon(),
        };

        // Left click raises the flyout; the menu carries the rest, because a tray icon whose only
        // gesture is a click is undiscoverable.
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) Activated?.Invoke();
        };

        var menu = new ContextMenuStrip();
        _quickSwapItem = new ToolStripMenuItem("", null, (_, _) => Activated?.Invoke());
        _openItem = new ToolStripMenuItem("", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add(_quickSwapItem);
        menu.Items.Add(_openItem);

        // Appear as: the whole point of putting it here is changing status without leaving the game,
        // so it sits one right-click away rather than behind the app window.
        _appearItem = new ToolStripMenuItem("");

        foreach (var mode in new[]
                 {
                     LAM.Core.Stealth.StealthMode.Online,
                     LAM.Core.Stealth.StealthMode.Offline,
                     LAM.Core.Stealth.StealthMode.Mobile,
                 })
        {
            var captured = mode;

            _appearItem.DropDownItems.Add(new ToolStripMenuItem(
                mode.ToString(), null, (_, _) => StealthModeRequested?.Invoke(captured)));
        }

        // Ticked and enabled state are decided when it opens, because both depend on settings that
        // can change while the icon is just sitting there.
        _appearItem.DropDownOpening += (_, _) =>
        {
            var current = StealthMode?.Invoke();

            _appearItem.Enabled = current is not null;

            foreach (ToolStripMenuItem item in _appearItem.DropDownItems)
            {
                item.Checked = current is not null
                               && string.Equals(item.Text, current.ToString(), StringComparison.Ordinal);
            }
        };

        menu.Items.Add(_appearItem);
        menu.Items.Add(new ToolStripSeparator());
        _lockItem = new ToolStripMenuItem("", null, (_, _) => LockRequested?.Invoke());
        _exitItem = new ToolStripMenuItem("", null, (_, _) => ExitRequested?.Invoke());
        menu.Items.Add(_lockItem);
        menu.Items.Add(_exitItem);

        RefreshLanguage();
        _icon.ContextMenuStrip = menu;
    }

    public void RefreshLanguage()
    {
        var pt = LanguageSwitcher.IsPortuguese;
        _quickSwapItem.Text = pt ? "Troca rápida" : "Quick swap";
        _openItem.Text = pt ? "Abrir gerenciador" : "Open manager";
        _appearItem.Text = pt ? "Aparecer como" : "Appear as";
        _lockItem.Text = pt ? "Trancar cofre" : "Lock vault";
        _exitItem.Text = pt ? "Sair" : "Exit";
    }

    private static Icon LoadIcon()
    {
        try
        {
            using var stream = Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/hextech.ico"))?.Stream;

            if (stream is not null) return new Icon(stream, new Size(16, 16));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            // Fall through: a missing icon must not stop the app from reaching the tray at all.
        }

        return SystemIcons.Application;
    }

    /// <summary>The "you're in" notification. Silent, because a login the user just asked for is not news.</summary>
    public void Notify(string title, string message)
    {
        _icon.BalloonTipTitle = title;
        _icon.BalloonTipText = message;
        _icon.BalloonTipIcon = ToolTipIcon.None;
        _icon.ShowBalloonTip(4000);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.ContextMenuStrip?.Dispose();
        _icon.ContextMenuStrip = null;
        var icon = _icon.Icon;
        _icon.Icon = null;
        if (icon is not null && !ReferenceEquals(icon, SystemIcons.Application)) icon.Dispose();
        _icon.Dispose();
    }
}
