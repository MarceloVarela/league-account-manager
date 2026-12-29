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
    private readonly AppServices _services;
    private readonly MainViewModel _model = new();
    private readonly RiotClientWindowWatcher _riotWindowWatcher;
    private CancellationTokenSource? _loginCancellation;
    private bool _lastCloseRiotClientSetting = true;
    private bool _lastCloseToTraySetting = true;
    private bool _forceExit;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();

        _services = new AppServices();
        DataContext = _model;
        _riotWindowWatcher = new RiotClientWindowWatcher(
            () =>
            {
                var vault = _model.Vault;
                if (vault is not null && !vault.IsLocked)
                    _lastCloseRiotClientSetting = vault.Settings.CloseRiotClientAfterLeagueOpens;
                return _lastCloseRiotClientSetting;
            },
            _services.Trace.Write);

        // Before anything paints. The lock screen is drawn long before the vault is open, so reading
        // the palette from the encrypted settings would mean opening light and flipping at unlock.
        ThemeSwitcher.Apply(ThemePreference.Read(_services.Paths.Root));
        LanguageSwitcher.Apply(LanguagePreference.Read(_services.Paths.Root));
        LanguageSwitcher.LanguageChanged += OnLanguageChanged;

        Loaded += OnLoaded;
        Closing += OnClosing;

        // The hint text depends on the filtered list, so keep it in step with the list itself
        // rather than remembering to update it at every call site that re-filters.
        // Status messages become toasts. The status bar keeps the standing facts (account count,
        // client state); transient news belongs in the corner where the design puts it.
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.Status)) ShowToast(_model.Status);
        };

        _model.VisibleAccounts.CollectionChanged += (_, _) =>
        {
            UpdateEmptyHint();
            LoadIcons();
            NumberTheCards();
            UpdateChrome();
        };

        // Any interaction counts as activity, so the idle lock only fires when the app really has
        // been sitting untouched.
        PreviewMouseDown += (_, _) => _model.Vault?.Touch();
        PreviewKeyDown += (_, _) => _model.Vault?.Touch();

        SystemEvents.SessionSwitch += OnSessionSwitch;
        StateChanged += OnStateChanged;

        SetUpTray();

        // "/" focuses search, the way it does everywhere else.
        PreviewKeyDown += OnGlobalKey;

        if (App.StartMinimized)
        {
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }
    }

    // ---- lifecycle ---------------------------------------------------------

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var exists = _services.Paths.VaultExists;

        RenderLockPanel(exists, null);

        ConfirmPanel.Visibility = exists ? Visibility.Collapsed : Visibility.Visible;

        if (exists && _services.AutoUnlock.IsEnabled)
        {
            using var key = _services.AutoUnlock.TryUnlockKey();
            if (key is not null)
            {
                try
                {
                    var vault = _services.Repository.UnlockWithKey(key);
                    OpenVault(vault);
                    if (App.StartMinimized) Hide();
                    return;
                }
                catch (Exception ex) when (ex is VaultAuthenticationException or VaultFormatException or VaultProfileMismatchException or IOException)
                {
                    // Fall through to the normal lock screen if the stored key no longer matches.
                }
            }
        }

        if (App.StartMinimized)
        {
            ShowInTaskbar = true;
            WindowState = WindowState.Normal;
        }

        if (exists && _services.Hello.IsEnrolled && await HelloUnlock.IsAvailableAsync())
        {
            HelloButton.Visibility = Visibility.Visible;
            HelloDivider.Visibility = Visibility.Visible;
            // Offer Hello straight away — it is the intended everyday path.
            await TryHelloAsync(silentOnCancel: true);
        }

        MasterPasswordBox.Focus();
    }

    /// <summary>
    /// Asks the client which account is signed in, so the matching card can be marked.
    ///
    /// Polled rather than read once: the answer changes whenever an account is switched, including
    /// switches made outside this app.
    /// </summary>
    private async Task WatchSignedInAccountAsync()
    {
        while (!_closing)
        {
            try
            {
                var reading = await _services.Identity.TryReadAsync(
                    TimeSpan.FromSeconds(3), CancellationToken.None);

                _model.SetSignedInAccount(reading?.Puuid);
            }
            catch (Exception)
            {
                _model.SetSignedInAccount(null);
            }

            await Task.Delay(TimeSpan.FromSeconds(15));
        }
    }

    // ---- window chrome -----------------------------------------------------
    //
    // The window is frameless via WindowChrome, so the caption buttons are ordinary Buttons and have
    // to do the work the OS would otherwise do.

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        var next = LanguageSwitcher.Toggle();
        LanguagePreference.Write(_services.Paths.Root, next);

        var vault = _model.Vault;
        if (vault is not null && !vault.IsLocked)
        {
            vault.Settings.Language = LanguagePreference.ToCode(next);
            try { vault.Save(); } catch (Exception) { }
        }
    }

    private void OnLanguageChanged(AppLanguage _)
    {
        _model.NotifyLanguageChanged();
        UpdateChrome();
        UpdateEmptyHint();
        _tray?.RefreshLanguage();
        if (_model.IsLocked)
            RenderLockPanel(_services.Paths.VaultExists, null);
    }

    private void OnMinimise(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximise(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        UpdateMaximiseGlyph();
    }

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// Keeps the maximise glyph honest.
    ///
    /// The state changes without the button being pressed — a double-click on the caption, a drag to
    /// the top of the screen, Win+Up — so the glyph is driven from the state rather than toggled.
    /// </summary>
    private void UpdateMaximiseGlyph()
    {
        if (MaximiseButton is null) return;

        MaximiseButton.Content = WindowState == WindowState.Maximized ? "❐" : "□";
        MaximiseButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximise";
    }

    // ---- navigation --------------------------------------------------------

    /// <summary>
    /// Switches pane. The toolbar belongs to Accounts alone, so it comes and goes with it.
    /// </summary>
    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        // Fires during InitializeComponent, before the rest of the tree exists.
        if (AccountsPane is null || PaneHost is null) return;

        var accounts = TabAccounts.IsChecked == true;

        AccountsPane.Visibility = accounts ? Visibility.Visible : Visibility.Collapsed;
        AccountsToolbar.Visibility = accounts ? Visibility.Visible : Visibility.Collapsed;
        PaneHost.Visibility = accounts ? Visibility.Collapsed : Visibility.Visible;

        if (accounts)
        {
            PaneHost.Content = null;
            UpdateEmptyHint();
            return;
        }

        var vault = _model.Vault;
        if (vault is null) return;

        PaneHost.Content = true switch
        {
            _ when TabFleet.IsChecked == true => new FleetPane(vault.Document.Accounts, _services),
            _ when TabLoot.IsChecked == true => new LootPane(vault.Document.Accounts, _services),
            _ => CreateSettingsPane(vault),
        };
    }

    private SettingsPane CreateSettingsPane(UnlockedVault vault)
    {
        var pane = new SettingsPane(vault, _services);
        pane.AccountsChanged += () =>
        {
            _model.ApplyFilter();
            UpdateChrome();
        };
        return pane;
    }

    private void OnAddAccountTile(object sender, MouseButtonEventArgs e) => OnAddAccount(sender, e);

    private void OnCycleSort(object sender, RoutedEventArgs e) => _model.CycleSort();

    private void OnGameFilter(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string game }) _model.GameFilter = game;
    }

    /// <summary>The icon frame swallows its click, so filling an icon is never a sign-in.</summary>
    private void OnIconClicked(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>
    /// Gives each visible card its part code.
    ///
    /// Assigned by position rather than stored: the rail is a drawing convention, not a property of
    /// the account, and a stored code would go stale the moment the list was filtered or reordered.
    /// </summary>
    private void NumberTheCards()
    {
        for (var i = 0; i < _model.VisibleAccounts.Count; i++)
            _model.VisibleAccounts[i].PartCode = "ACC-" + (i + 1).ToString("00");
    }

    private System.Windows.Threading.DispatcherTimer? _toastTimer;

    /// <summary>The design's one rise: 8px up and fade in, 180ms ease-out.</summary>
    private static System.Windows.Media.Animation.Storyboard BuildRise()
    {
        var fade = new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180));
        System.Windows.Media.Animation.Storyboard.SetTargetProperty(
            fade, new PropertyPath(OpacityProperty));

        var slide = new System.Windows.Media.Animation.DoubleAnimation(8, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
            },
        };
        System.Windows.Media.Animation.Storyboard.SetTargetProperty(
            slide, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));

        var board = new System.Windows.Media.Animation.Storyboard();
        board.Children.Add(fade);
        board.Children.Add(slide);
        return board;
    }

    /// <summary>
    /// Shows a transient message.
    ///
    /// The previous timer is always cancelled first, so a burst of messages replaces rather than
    /// stacks — two toasts fading independently is how a tidy corner becomes a mess.
    /// </summary>
    private void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        ToastText.Text = message.ToUpperInvariant();
        Toast.Visibility = Visibility.Visible;

        // Its own storyboard, deliberately. Storyboard.SetTarget mutates the resource in place, so
        // retargeting the shared RamRise would make any two surfaces animating at once fight over one
        // object — and it throws outright if the resource is ever frozen.
        Toast.BeginStoryboard(BuildRise());

        _toastTimer?.Stop();
        _toastTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(2600),
        };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer?.Stop();
            Toast.Visibility = Visibility.Collapsed;
        };
        _toastTimer.Start();
    }

    /// <summary>Fills the chrome bands that are not data-bound.</summary>
    private void UpdateChrome()
    {
        var vault = _model.Vault;
        var accounts = vault?.Document.Live.ToList() ?? [];

        VersionText.Text = "v" + (System.Reflection.Assembly.GetExecutingAssembly()
            .GetName().Version?.ToString(3) ?? "1.0.0");

        var regions = accounts.Select(a => a.Region)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        var pt = LanguageSwitcher.IsPortuguese;

        StatusLeft.Text = accounts.Count == 0
            ? (pt ? "COFRE VAZIO · NENHUMA CONTA SALVA · SOMENTE LOCAL"
                  : "EMPTY VAULT · NOTHING STORED YET · LOCAL ONLY")
            : (pt ? accounts.Count + " CONTAS · " + regions + " REGIÕES · COFRE PROTEGIDO · SOMENTE LOCAL"
                  : accounts.Count + " ACCOUNTS · " + regions + " REGIONS · VAULT ENCRYPTED (AES-GCM) · LOCAL ONLY");

        var lockfile = _services.RiotPaths.LeagueLockfile;
        var clientUp = lockfile is not null && System.IO.File.Exists(lockfile);

        ClientDot.Visibility = clientUp ? Visibility.Visible : Visibility.Collapsed;
        StatusRight.Text = clientUp
            ? (pt ? "CLIENTE DO LEAGUE DETECTADO" : "LEAGUE CLIENT DETECTED · LCU ONLY")
            : (pt ? "LEAGUE NÃO ESTÁ ABERTO" : "LEAGUE CLIENT NOT RUNNING");

        var newest = accounts
            .Select(a => a.Identity.ClientStats?.CapturedUtc)
            .Where(when => when is not null)
            .DefaultIfEmpty(null)
            .Max();

        SyncedText.Text = newest is { } stamp
            ? (pt ? "ATUALIZADO " : "SYNCED ") + stamp.LocalDateTime.ToString("d MMM").ToUpperInvariant()
            : (pt ? "NUNCA ATUALIZADO" : "NEVER SYNCED");
    }

    private void OnGlobalKey(object sender, KeyEventArgs e)
    {
        if (_model.IsLocked || _model.IsBusy) return;

        // Not while typing, or "/" could never be entered into a search or a note.
        if (e.OriginalSource is TextBox or PasswordBox) return;

        if (e.Key == Key.Oem2 || e.Key == Key.Divide)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var vault = _model.Vault;
        if (vault is not null && !vault.IsLocked)
            _lastCloseToTraySetting = vault.Settings.CloseToTray;

        if (!_forceExit && _lastCloseToTraySetting)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        _closing = true;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        LanguageSwitcher.LanguageChanged -= OnLanguageChanged;
        _loginCancellation?.Cancel();
        _model.Vault?.Dispose();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        var vault = _model.Vault;
        if (vault is null || vault.IsLocked) return;
        if (!vault.Settings.LockOnWorkstationLock) return;

        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff
            or SessionSwitchReason.RemoteDisconnect)
        {
            Dispatcher.Invoke(() => LockVault(VaultLockReason.WorkstationLocked));
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        UpdateMaximiseGlyph();

        var vault = _model.Vault;
        if (WindowState != WindowState.Minimized) return;

        // The "minimize after sign-in" minimise is meant to sit on the taskbar with the vault still
        // open, so it opts out of both branches below exactly once.
        if (_minimizeToTaskbarPending)
        {
            _minimizeToTaskbarPending = false;
            return;
        }

        if (vault is { IsLocked: false } && vault.Settings.LockOnMinimize)
            LockVault(VaultLockReason.Requested);

        // Hiding is what takes it off the taskbar; minimising alone only shrinks it. Order matters:
        // lock first, so a vault set to lock on minimise is already locked before it disappears.
        if (vault?.Settings.MinimizeToTray == true) Hide();
    }

    // ---- helpers -----------------------------------------------------------

    private UnlockedVault? RequireVault()
    {
        var vault = _model.Vault;
        if (vault is not null && !vault.IsLocked) return vault;

        _model.SetVault(null);
        return null;
    }

    /// <summary>
    /// Shows the icons already on disk, and quietly fetches any that are missing.
    ///
    /// Cached ones are applied synchronously so the grid never flickers; the download runs detached
    /// because an account list must not wait on Riot's CDN, and an icon that arrives late simply
    /// appears on the next refresh.
    /// </summary>
    private void LoadIcons()
    {
        var tiles = _model.VisibleAccounts.ToList();
        foreach (var tile in tiles) tile.LoadIcon(_services.Icons);

        var missing = tiles
            .Where(t => !t.HasIcon && t.Account.Identity.ProfileIconId is > 0)
            .ToList();

        if (missing.Count == 0) return;

        _ = Task.Run(async () =>
        {
            var fetched = false;

            foreach (var tile in missing)
            {
                var id = tile.Account.Identity.ProfileIconId!.Value;
                if (await _services.Icons.GetIconPathAsync(id, CancellationToken.None) is not null)
                    fetched = true;
            }

            if (fetched)
                Dispatcher.Invoke(() => { foreach (var tile in missing) tile.LoadIcon(_services.Icons); });
        });
    }

    private void UpdateEmptyHint()
    {
        var vault = _model.Vault;
        if (vault is null || vault.IsLocked)
        {
            EmptyHint.Visibility = Visibility.Collapsed;
            return;
        }

        if (vault.Document.Accounts.Count == 0)
        {
            EmptyHint.Text = "No accounts yet.\n\nClick \"Add account\" to store your first one. " +
                             "The first sign-in types the password; after that it is instant.";
            EmptyHint.Visibility = Visibility.Visible;
        }
        else if (_model.VisibleAccounts.Count == 0)
        {
            EmptyHint.Text = "Nothing matches that search.";
            EmptyHint.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyHint.Visibility = Visibility.Collapsed;
        }
    }
}
