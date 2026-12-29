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
    // ---- signing in --------------------------------------------------------

    /// <summary>
    /// Opens the account. Signing in is the footer button, deliberately.
    ///
    /// Signing in is not an undoable gesture — it drives the real Riot client and types a real
    /// password — so it stays behind the one control that says it will, and the whole card surface
    /// keeps the safe action. The design shows a card whose body is the login target, but the footer
    /// here was already a working "LOG IN ->" button, so nothing was advertising a behaviour it did
    /// not have; moving login onto the body only made a misclick expensive.
    /// </summary>
    private void OnCardClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountTile tile }) return;
        OpenDetail(tile);
    }

    /// <summary>
    /// The keyboard equivalent of clicking the card.
    ///
    /// A clickable Border is invisible to Tab, so the grid was mouse-only in a design that mandates a
    /// focus ring on every focusable control — the ring had nothing to draw on. Enter opens the
    /// account, matching the mouse; Space is deliberately not bound, because it is the key most often
    /// pressed while scrolling.
    /// </summary>
    private void OnCardKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender is not FrameworkElement { DataContext: AccountTile tile }) return;

        e.Handled = true;
        OpenDetail(tile);
    }

    private void OnTileKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space)) return;

        e.Handled = true;
        OnAddAccount(sender, e);
    }

    private async void OnSignInClicked(object sender, RoutedEventArgs e)
    {
        // Stop the click reaching the card underneath, or signing in would also open the window.
        e.Handled = true;

        if (sender is not Button { Tag: AccountTile tile }) return;
        await SignInAsync(tile);
    }

    private void OpenDetail(AccountTile tile)
    {
        var vault = RequireVault();
        if (vault is null) return;

        var window = new AccountDetailWindow(tile.Account, _services) { Owner = this };
        window.SignInRequested += async () => await SignInAsync(tile);

        window.ShowDialog();

        // Editing or refreshing inside the detail window mutates the account in place.
        if (!vault.IsLocked)
        {
            try { vault.Save(); }
            catch (Exception ex)
            {
                _services.Trace.Write("save after detail window failed: " + ex.Message);
                Dialog.Say(this, LanguageSwitcher.T("Could not save", "Não foi possível salvar"), ex.Message);
            }
        }
        tile.Refresh();
        _model.ApplyFilter();
    }

    private async Task SignInAsync(AccountTile tile)
    {
        if (_model.IsBusy) return;

        var vault = RequireVault();
        if (vault is null) return;

        if (!tile.CanSignIn)
        {
            Dialog.Say(
                this,
                "Nothing to sign in with",
                "This account has no saved password and no usable session, so there is nothing to sign in with. " +
                "Edit it and add the password.");
            return;
        }

        _services.Capture.CancelBackgroundEnrichment();
        _loginCancellation = new CancellationTokenSource();
        _model.BeginBusy("Signing in as " + tile.Title, isTyping: false);

        var progress = new Progress<LoginProgress>(update =>
            _model.UpdateBusy(update.Message, update.Stage == LoginStage.Typing));

        try
        {
            var result = await _services.Orchestrator.LoginAsync(
                tile.Account,
                vault.Settings,
                progress,
                RequestVerificationCodeAsync,
                _loginCancellation.Token);

            // The account was mutated in place (session, identity, last-used), so persist regardless
            // of the outcome — a captured session is worth keeping even if a later step failed.
            //
            // Saved in its own try because a save failure must not swallow the sign-in result. It
            // did once: a disposed vault key threw here and the only thing reported was
            // "Cannot access a disposed object", with the actual outcome of the login lost.
            string? saveError = null;
            try
            {
                vault.Save();
            }
            catch (Exception ex)
            {
                saveError = ex.Message;
            }

            tile.Refresh();
            _model.ApplyFilter();

            _model.EndBusy(result.Message);

            // "minimize after sign-in": get out of the way once you're in. Taskbar, not tray, and the
            // vault stays unlocked — the one-shot flag makes OnStateChanged skip hide/lock for this
            // minimise. Never Close(): that would tear down the stealth chat proxy.
            if (result.IsSuccess && vault.Settings.HideToTrayAfterSignIn)
            {
                if (IsVisible) Hide();
            }
            else if (result.IsSuccess && vault.Settings.MinimizeAfterSignIn
                     && IsVisible && WindowState != WindowState.Minimized)
            {
                _minimizeToTaskbarPending = true;
                WindowState = WindowState.Minimized;
            }

            // The design's "you're in - glhf". Only when the window is out of the way: a notification
            // about the window you are already looking at is noise.
            if (result.IsSuccess && (!IsVisible || WindowState == WindowState.Minimized))
            {
                _tray?.Notify(
                    LanguageSwitcher.T("you're in - glhf", "conta logada - bom jogo"),
                    LanguageSwitcher.T("Signed in as ", "Entrou como ") + tile.Title + ".");
            }

            if (!result.IsSuccess)
            {
                if (!IsVisible) BringToFront();
                Dialog.Say(
                    this,
                    LanguageSwitcher.T("Could not sign in", "Não foi possível entrar"),
                    result.Message);
            }

            if (saveError is not null)
            {
                // Worth its own message: the sign-in itself may have been fine, but anything learned
                // along the way — a captured session above all — has just been lost, so the next
                // sign-in will type the password again.
                if (!IsVisible) BringToFront();
                Dialog.Say(
                    this,
                    LanguageSwitcher.T("Could not save", "Não foi possível salvar"),
                    "Signed in, but the vault could not be saved, so this account's session and " +
                    "details were not kept. The next sign-in will type the password again.\n\n" + saveError);
            }
        }
        catch (OperationCanceledException)
        {
            _model.EndBusy("Sign-in cancelled.");
        }
        catch (Exception ex)
        {
            _model.EndBusy("Sign-in failed.");
            Dialog.Say(
                this,
                "Could not sign in",
                ex.Message);
        }
        finally
        {
            _loginCancellation?.Dispose();
            _loginCancellation = null;
        }
    }

    /// <summary>
    /// Shown when Riot asks for a two-factor or emailed code. Returning null cancels the sign-in.
    /// </summary>
    private Task<string?> RequestVerificationCodeAsync(VerificationPrompt prompt, CancellationToken cancellationToken)
        => Dispatcher.InvokeAsync(() =>
        {
            if (cancellationToken.IsCancellationRequested) return null;
            if (!IsVisible) BringToFront();
            var dialog = new VerificationCodeWindow(prompt) { Owner = this };
            using var registration = cancellationToken.Register(() =>
                Dispatcher.BeginInvoke(() => { try { dialog.Close(); } catch (InvalidOperationException) { } }));
            return dialog.ShowDialog() == true ? dialog.Code : null;
        }).Task;

    private void OnCancelLogin(object sender, RoutedEventArgs e) => _loginCancellation?.Cancel();

    // ---- riot api ----------------------------------------------------------

    private async void OnRefreshAll(object sender, RoutedEventArgs e)
    {
        if (_model.IsBusy) return;

        var vault = RequireVault();
        if (vault is null) return;

        var key = vault.Settings.RiotApiKey;
        if (key is null || key.IsEmpty)
        {
            Dialog.Say(
                this,
                "No API key",
                "Add a Riot API key in Settings to look up ranks and levels.\n\n" +
                "Use a Personal key from developer.riotgames.com — Development keys expire every 24 hours.");
            return;
        }

        var accounts = vault.Document.Accounts.Where(a => a.Identity.RiotAccountId is not null
                                                          || a.Identity.GameName is not null).ToList();
        if (accounts.Count == 0)
        {
            Dialog.Say(
                this,
                "Nothing to refresh",
                "None of your accounts have been signed into yet, so there is nothing to look up. " +
                "Sign in once and the client fills in the Riot ID automatically.");
            return;
        }

        _loginCancellation = new CancellationTokenSource();
        _model.BeginBusy("Refreshing ranks");

        using var client = new RiotApiClient(key, http: null, trace: _services.Trace);
        var updated = 0;
        var renamed = 0;

        try
        {
            for (var i = 0; i < accounts.Count; i++)
            {
                _model.UpdateBusy((i + 1) + " of " + accounts.Count + " — " + accounts[i].DisplayRiotId, false);

                var outcome = await client.RefreshAsync(
                    accounts[i], DateTimeOffset.UtcNow, _loginCancellation.Token);

                if (outcome.Success) updated++;
                if (outcome.Renamed) renamed++;
            }

            if (!vault.IsLocked) vault.Save();
            _model.ApplyFilter();

            var message = "Refreshed " + updated + " of " + accounts.Count + " accounts.";
            if (renamed > 0) message += "  " + renamed + " had been renamed since last time.";
            _model.EndBusy(message);
        }
        catch (OperationCanceledException)
        {
            if (!vault.IsLocked)
            {
                try { vault.Save(); } catch (Exception ex) { _services.Trace.Write("save on cancel failed: " + ex.Message); }
            }
            _model.ApplyFilter();
            _model.EndBusy("Refresh cancelled.");
        }
        catch (RiotApiKeyRejectedException ex)
        {
            _model.EndBusy("API key rejected.");
            Dialog.Say(
                this,
                "Riot API",
                ex.Message);
        }
        catch (RiotApiRateLimitedException ex)
        {
            _model.EndBusy("Rate limited.");
            Dialog.Say(
                this,
                "Riot API",
                ex.Message);
        }
        catch (Exception ex)
        {
            _model.EndBusy("Refresh failed.");
            Dialog.Say(
                this,
                "Riot API",
                ex.Message);
        }
        finally
        {
            _loginCancellation?.Dispose();
            _loginCancellation = null;
        }
    }

    private async Task RefreshOneAsync(AccountTile tile)
    {
        var vault = RequireVault();
        var key = vault?.Settings.RiotApiKey;
        if (vault is null || key is null || key.IsEmpty)
        {
            Dialog.Say(
                this,
                "No API key",
                "Add a Riot API key in Settings first.");
            return;
        }

        _model.BeginBusy("Refreshing " + tile.Title);
        using var client = new RiotApiClient(key, http: null, trace: _services.Trace);

        try
        {
            var outcome = await client.RefreshAsync(tile.Account, DateTimeOffset.UtcNow, CancellationToken.None);
            vault.Save();
            tile.Refresh();
            _model.EndBusy(outcome.Message ?? (outcome.Renamed ? "Refreshed — this account was renamed." : "Refreshed."));
        }
        catch (Exception ex)
        {
            _model.EndBusy("Refresh failed.");
            Dialog.Say(
                this,
                "Riot API",
                ex.Message);
        }
    }

    /// <summary>
    /// Works out roughly how old an account is. Costs a burst of requests, so it is a deliberate
    /// per-account action rather than part of the bulk refresh.
    /// </summary>
    private async Task EstimateAgeAsync(AccountTile tile)
    {
        var vault = RequireVault();
        var key = vault?.Settings.RiotApiKey;
        if (vault is null || key is null || key.IsEmpty)
        {
            Dialog.Say(
                this,
                "No API key",
                "Add a Riot API key in Settings first.");
            return;
        }

        if (tile.Account.Identity.RiotAccountId is null)
        {
            Dialog.Say(
                this,
                "Not enough information",
                "Sign in to this account once first, so the client can tell us its PUUID.");
            return;
        }

        _model.BeginBusy("Estimating how old " + tile.Title + " is",
            isTyping: false);
        _model.UpdateBusy("Searching match history — this takes a few seconds.", false);

        using var client = new RiotApiClient(key, http: null, trace: _services.Trace);
        try
        {
            var estimate = await client.EstimateAgeAsync(tile.Account, CancellationToken.None);
            if (estimate is null)
            {
                _model.EndBusy("No match history found for this account.");
                return;
            }

            tile.Account.Identity.OldestKnownMatchId = estimate.OldestMatchId;
            tile.Account.Identity.OldestKnownMatchUtc = estimate.OldestMatchUtc;
            tile.Account.Identity.AgeIsLowerBoundOnly = estimate.LowerBoundOnly;
            vault.Save();
            tile.Refresh();

            _model.EndBusy(estimate.Describe());
            Dialog.Say(
                this,
                "Account age",
                estimate.Describe());
        }
        catch (Exception ex)
        {
            _model.EndBusy("Could not estimate the age.");
            Dialog.Say(
                this,
                "Riot API",
                ex.Message);
        }
    }

}
