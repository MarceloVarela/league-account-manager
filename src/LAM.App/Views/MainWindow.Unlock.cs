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
    // ---- unlocking ---------------------------------------------------------

    private void OnMasterPasswordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnUnlock(sender, e);
    }

    private void OnUnlock(object sender, RoutedEventArgs e)
    {
        ShowLockError(null);

        var creating = !_services.Paths.VaultExists;
        var entered = MasterPasswordBox.Password;

        if (string.IsNullOrEmpty(entered))
        {
            ShowLockError("Enter your master password.");
            return;
        }

        if (creating)
        {
            if (entered.Length < 8)
            {
                ShowLockError("Use at least 8 characters. This is the only thing protecting every account you store.");
                return;
            }

            if (entered != ConfirmPasswordBox.Password)
            {
                ShowLockError("The two passwords do not match.");
                return;
            }
        }

        using var password = SecretBuffer.FromString(entered);

        try
        {
            var vault = creating
                ? _services.Repository.Create(password, bindToMachine: true)
                : _services.Repository.Unlock(password);

            OpenVault(vault);
        }
        catch (VaultAuthenticationException ex)
        {
            ShowLockError(ex.Message);
        }
        catch (VaultProfileMismatchException ex)
        {
            ShowLockError(ex.Message);
        }
        catch (VaultFormatException ex)
        {
            ShowLockError(ex.Message);
        }
        finally
        {
            MasterPasswordBox.Clear();
            ConfirmPasswordBox.Clear();
        }
    }

    private async void OnUnlockWithHello(object sender, RoutedEventArgs e) => await TryHelloAsync(silentOnCancel: false);

    private async Task TryHelloAsync(bool silentOnCancel)
    {
        try
        {
            using var key = await _services.Hello.UnlockKeyAsync();
            OpenVault(_services.Repository.UnlockWithKey(key));
        }
        catch (HelloUnlockException ex)
        {
            // A gone/mismatched/corrupt enrolment is fixable by re-enrolling; remember it so the
            // master-password unlock that follows can offer that in one click. A cancelled gesture or
            // an unresponsive TPM is not — re-enrolling the latter would just fail at the same step.
            if (ex.Kind is HelloFailureKind.CredentialGone
                        or HelloFailureKind.KeyMismatch
                        or HelloFailureKind.Corrupt)
                _helloCredentialLikelyGone = true;

            if (!silentOnCancel) ShowLockError(ex.Message);
        }
        catch (VaultAuthenticationException ex)
        {
            ShowLockError(ex.Message);
        }
        catch (VaultProfileMismatchException ex)
        {
            ShowLockError(ex.Message);
        }
        catch (VaultFormatException ex)
        {
            // UnlockWithKey re-reads vault.dat, so a damaged file surfaces here as well as on the
            // password path. Anything uncaught lands in the global handler, which is how a Hello
            // failure came to be reported as "Something went wrong" with an empty body.
            ShowLockError(ex.Message);
        }
    }

    private void OpenVault(UnlockedVault vault)
    {
        vault.Locked += OnVaultLocked;
        if (!_services.AutoUnlock.IsEnabled)
            vault.StartIdleTimer();

        // The vault's own setting is authoritative; re-apply in case it disagrees with the mirror
        // (another machine, a restored backup) and put the mirror back in step.
        var theme = vault.Settings.UseDarkTheme ? AppTheme.Dark : AppTheme.Light;
        ThemeSwitcher.Apply(theme);
        ThemePreference.Write(_services.Paths.Root, theme);

        var lang = LanguagePreference.FromCode(vault.Settings.Language);
        LanguageSwitcher.Apply(lang);
        LanguagePreference.Write(_services.Paths.Root, lang);

        _lastCloseToTraySetting = vault.Settings.CloseToTray;

        // Mirror the two numbers the lock screen needs before anything can be decrypted. Written on
        // unlock rather than on every save: they change rarely, and a count one session out of date
        // is better than touching the disk on every edit.
        LockScreenFacts.Write(
            _services.Paths.Root,
            vault.Document.Live.Count(),
            vault.Settings.AutoLockMinutes);

        _model.SetVault(vault);
        _model.Status = LanguageSwitcher.T("Vault unlocked.", "Cofre desbloqueado.");
        UpdateEmptyHint();

        // A vault with accounts but no Hello enrolment: offer it once, since it is the whole point
        // of having chosen "master password + Hello".
        _ = OfferHelloEnrolmentAsync(vault);
        if (!_watchSignedInStarted)
        {
            _watchSignedInStarted = true;
            _ = WatchSignedInAccountAsync();
        }
    }

    private bool _watchSignedInStarted;

    private async Task OfferHelloEnrolmentAsync(UnlockedVault vault)
    {
        // Re-enrol path: hello.bin is present but a Hello attempt just found its key gone (a TPM
        // reset). This comes first — the gate below would otherwise read the stale file as "set up"
        // and offer nothing, which is why a wiped credential looked like Hello was simply broken.
        if (_services.AutoUnlock.IsEnabled) return;

        var reEnrol = _helloCredentialLikelyGone && _services.Hello.IsEnrolled;
        _helloCredentialLikelyGone = false;

        if (!reEnrol && (vault.Settings.WindowsHelloEnabled || _services.Hello.IsEnrolled)) return;
        if (!await HelloUnlock.IsAvailableAsync()) return;

        var answer = Dialog.Confirm(
            this,
            "Windows Hello",
            reEnrol
                ? "Windows Hello lost its stored key — this happens when the PC's TPM security chip " +
                  "resets. Your master password still works. Re-enable Hello so you can use it again?"
                : "Unlock with Windows Hello from now on?\n\n" +
                  "Your master password keeps working — Hello is just a faster way in, and it never leaves this machine.",
            reEnrol ? "Re-enable Hello" : "Enable Hello");

        if (!answer) return;

        try
        {
            // EnrollAsync requests the credential with ReplaceExisting, so a fresh key overwrites any
            // dead one; hello.bin is only rewritten on success, so a cancelled re-enrol leaves the old
            // file untouched and we simply offer again next time.
            await _services.Hello.EnrollAsync(vault);
            vault.Settings.WindowsHelloEnabled = true;
            vault.Save();
            _model.Status = reEnrol ? "Windows Hello re-enabled." : "Windows Hello enabled.";
        }
        catch (HelloUnlockException ex)
        {
            Dialog.Say(
                this,
                "Windows Hello",
                ex.Message);
        }
    }

    private void OnVaultLocked(object? sender, VaultLockReason reason)
    {
        _services.Capture.CancelBackgroundEnrichment();
        SecretClipboard.ClearNow();

        if (Dispatcher.HasShutdownStarted) return;

        Dispatcher.Invoke(() =>
        {
            // Close every owned window (account editor, detail, recovery sheet) so secrets cannot
            // remain visible on screen after an auto-lock or workstation lock.
            foreach (Window child in OwnedWindows.Cast<Window>().ToList())
            {
                if (ReferenceEquals(child, _flyout)) continue;
                try { child.Close(); } catch (InvalidOperationException) { }
            }

            if (_flyout is { IsVisible: true }) _flyout.Hide();
            PaneHost.Content = null;

            _model.SetVault(null);
            _model.Status = string.Empty;
            MasterPasswordBox.Clear();

            // Re-render rather than assign: writing prose here is what used to replace the design's
            // lowercase copy with sentence-case English for the rest of the session.
            ShowLockError(null);
            RenderLockPanel(true, reason);

            MasterPasswordBox.Focus();
        });
    }

    private void OnLock(object sender, RoutedEventArgs e) => LockVault(VaultLockReason.Requested);

    private void LockVault(VaultLockReason reason)
    {
        var vault = _model.Vault;
        if (vault is null || vault.IsLocked) return;

        try { vault.Save(); }
        catch (Exception) { /* locking must not be blocked by a failed save */ }

        vault.Lock(reason);
    }

    /// <summary>
    /// Fills the lock panel.
    ///
    /// Single entry point on purpose. The copy used to be written in two places — once at load and
    /// again on every lock — and the second one quietly replaced the design's lowercase register with
    /// sentence-case English that then never went away.
    /// </summary>
    private void RenderLockPanel(bool exists, VaultLockReason? reason)
    {
        var pt = LanguageSwitcher.IsPortuguese;
        LockTitle.Text = exists
            ? (pt ? "COFRE TRANCADO" : "VAULT LOCKED")
            : (pt ? "NOVO COFRE" : "NEW VAULT");
        UnlockButton.Content = exists
            ? (pt ? "DESBLOQUEAR COFRE" : "UNLOCK THE VAULT")
            : (pt ? "CRIAR COFRE" : "CREATE THE VAULT");

        var facts = LockScreenFacts.Read(_services.Paths.Root);

        if (!exists)
        {
            LockSubtitle.Text = pt
                ? "escolha uma senha mestra. ela protege todas as contas salvas aqui e não tem recuperação."
                : "pick a master password. it encrypts every account you store here, and there is no reset.";
        }
        else
        {
            // The count comes from the mirror file, so an unread vault simply omits it rather than
            // claiming zero.
            var lead = pt
                ? (facts.AccountCount > 0
                    ? facts.AccountCount + " contas protegidas localmente. "
                    : "contas protegidas localmente. ")
                : (facts.AccountCount > 0
                    ? facts.AccountCount + " accounts sealed in AES-GCM. "
                    : "accounts sealed in AES-GCM. ");

            LockSubtitle.Text = reason switch
            {
                VaultLockReason.Idle => lead + (pt ? "trancado por inatividade. voltar?" : "locked after a spell of nothing. back in?"),
                VaultLockReason.WorkstationLocked => lead + (pt ? "você bloqueou o Windows, então o cofre trancou também." : "you locked windows, so it locked too."),
                _ => lead + (pt ? "digite a senha mestra para entrar." : "drop the master password and let's go."),
            };
        }

        LockFooter.Text = pt
            ? (facts.IdleMinutes > 0
                ? "TRANCA SOZINHO APÓS " + facts.IdleMinutes + " MIN SEM USO"
                : "TRANCA SOZINHO QUANDO OCIOSO")
              + " \u00b7 NADA SAI DESTE PC"
            : (facts.IdleMinutes > 0
                ? "AUTO-LOCKS AFTER " + facts.IdleMinutes + " MIN IDLE"
                : "AUTO-LOCKS WHEN IDLE")
              + " \u00b7 NOTHING LEAVES THIS MACHINE";
    }

    private void ShowLockError(string? message)
    {
        LockError.Text = message ?? string.Empty;
        LockErrorPlate.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

}
