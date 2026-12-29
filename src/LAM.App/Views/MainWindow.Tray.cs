using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LAM.App.Services;
using LAM.App.ViewModels;
using LAM.Core.Login;
using LAM.Core.Model;
using LAM.Core.Riot;
using LAM.Core.Vault;
using Microsoft.Win32;

namespace LAM.App.Views;

public partial class MainWindow : Window
{
    // ---- tray and quick swap -----------------------------------------------

    /// <summary>
    /// The live stealth session, if a sign-in started one.
    ///
    /// Held here rather than inside the login task because the client keeps its chat connection open
    /// for as long as it runs — tearing the proxy down when the sign-in finished would kill chat a
    /// few seconds after the user got in.
    /// </summary>
    private LAM.Core.Stealth.StealthSession? _stealth;

    private TrayIcon? _tray;
    private GlobalHotkey? _hotkey;
    private QuickSwapFlyout? _flyout;

    // Set for the single programmatic minimise that "minimize after sign-in" performs, so that one
    // minimise lands on the taskbar and leaves the vault unlocked — OnStateChanged reads and clears
    // it to skip the hide-to-tray and lock-on-minimise branches that a manual minimise still runs.
    private bool _minimizeToTaskbarPending;

    // Set when a Hello unlock attempt failed because its stored key is gone (a TPM reset wipes it
    // while hello.bin stays on disk). Read once after the master-password unlock to offer re-enrol.
    private bool _helloCredentialLikelyGone;

    private void SetUpTray()
    {
        _tray = new TrayIcon();

        _tray.Activated += ShowQuickSwap;

        // Only offer the submenu when stealth is actually running; ticking a mode that cannot take
        // effect would be a lie.
        _tray.StealthMode = () => _model.Vault?.Settings is { StealthLogin: true } settings
            ? settings.StealthMode
            : null;

        _tray.StealthModeRequested += mode => _ = ApplyStealthModeAsync(mode);
        _tray.OpenRequested += RestoreFromTray;
        _tray.LockRequested += () => LockVault(VaultLockReason.Requested);
        _tray.ExitRequested += () =>
        {
            _forceExit = true;
            if (_flyout is not null) _flyout.IsShuttingDown = true;
            Application.Current.Shutdown();
        };

        Loaded += (_, _) =>
        {
            _hotkey = new GlobalHotkey();
            _hotkey.Pressed += ShowQuickSwap;
            _hotkey.Attach(this);

            // A hotkey another app already owns is a lost convenience, not a fault: say so once in
            // the status line rather than raising a dialog at startup.
            if (!_hotkey.IsRegistered)
                _model.Status = "alt + \\ is taken by another app - quick swap is on the tray icon";
        };

        _services.Capture.EnrichmentCompleted += account =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.Invoke(() =>
            {
                var vault = _model.Vault;
                if (vault is not null && !vault.IsLocked)
                {
                    try { vault.Save(); }
                    catch (Exception ex)
                    {
                        _services.Trace.Write("save after background enrichment failed: " + ex.Message);
                        _model.Status = LanguageSwitcher.T("Could not save captured account data.", "Não foi possível salvar os dados capturados.");
                    }
                }

                var tile = _model.VisibleAccounts.FirstOrDefault(t => ReferenceEquals(t.Account, account));
                tile?.Refresh();
                _model.ApplyFilter();
                UpdateChrome();
            });
        };

        _services.Orchestrator.StealthStarted += session =>
        {
            // One at a time: a second sign-in replaces the first, and the old client is already gone.
            _stealth?.Dispose();
            _stealth = session;

            // The fake friend can ask for a mode too, and it must land in the same place as the tray
            // and the settings pane or the three would disagree.
            session.ModeRequested += mode =>
            {
                if (!Dispatcher.HasShutdownStarted)
                    Dispatcher.Invoke(() => _ = ApplyStealthModeAsync(mode));
            };
        };

        Closed += (_, _) =>
        {
            _services.Capture.CancelBackgroundEnrichment();
            _riotWindowWatcher.Dispose();
            _stealth?.Dispose();
            _hotkey?.Dispose();
            _tray?.Dispose();

            if (_flyout is not null)
            {
                _flyout.IsShuttingDown = true;
                _flyout.Close();
            }
        };
    }

    private async Task ApplyStealthModeAsync(LAM.Core.Stealth.StealthMode mode)
    {
        var vault = _model.Vault;
        if (vault is null || vault.IsLocked) return;

        vault.Settings.StealthMode = mode;

        var saved = true;
        try { vault.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
        {
            saved = false;
            _services.Trace.Write("stealth mode save failed: " + ex.Message);
            _model.Status = "Could not save the stealth mode.";
        }

        if (_stealth is not null) await _stealth.RefreshPresenceAsync();

        if (saved) _model.Status = "Appearing " + mode.ToString().ToLowerInvariant() + ".";
    }

    private void RestoreFromTray() => BringToFront();

    /// <summary>
    /// Brings the window to the foreground — the single "show me" path shared by the tray, quick swap,
    /// and a second launch of the exe (<see cref="App"/>'s single-instance guard).
    ///
    /// Un-hides (it may be hidden in the tray), un-minimizes, and focuses. The brief topmost flip is
    /// the dependency-free way to clear whatever had the foreground — a game, usually; paired with the
    /// second instance's AllowSetForegroundWindow grant, it reliably wins the foreground even when the
    /// request originates from another process.
    /// </summary>
    internal void BringToFront()
    {
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;

        Activate();

        var wasTopmost = Topmost;
        Topmost = true;
        Topmost = wasTopmost;

        Focus();
    }

    private void ShowQuickSwap()
    {
        var vault = _model.Vault;

        // Kept and re-shown, not recreated: a hotkey-raised panel has to feel instant or it is slower
        // than alt-tabbing to the manager, which is the whole reason it exists.
        if (_flyout is null)
        {
            _flyout = new QuickSwapFlyout();
            _flyout.SignInRequested += async tile =>
            {
                if (_model.Vault?.Settings.QuickSwapInBackground != true)
                    RestoreFromTray();
                await SignInAsync(tile);
            };
            _flyout.OpenManagerRequested += RestoreFromTray;
            _flyout.LockRequested += () => LockVault(VaultLockReason.Requested);
        }

        if (_flyout.IsVisible)
        {
            _flyout.Hide();
            return;
        }

        _flyout.ShowNear(
            vault is { IsLocked: false } ? _model.VisibleAccounts : [],
            vault is null || vault.IsLocked);
    }

}
