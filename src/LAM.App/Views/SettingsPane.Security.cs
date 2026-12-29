using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LAM.App.Services;
using LAM.Core.Model;
using LAM.Core.Riot;
using LAM.Core.Vault;
using LAM.Core.Windows;
using Microsoft.Win32;

namespace LAM.App.Views;

public partial class SettingsPane : UserControl
{
    // ---- security actions (formerly in SettingsWindow) ---------------------

    private async Task ToggleHelloAsync(bool currentlyEnrolled)
    {
        var owner = Window.GetWindow(this);

        if (currentlyEnrolled)
        {
            try
            {
                await _services.Hello.RemoveAsync();
                _vault.Settings.WindowsHelloEnabled = false;
                Save();
                Render();
                Say(T("Windows Hello removed.", "Windows Hello removido."));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Dialog.Say(owner, "Windows Hello", ex.Message);
            }
            return;
        }

        if (!await HelloUnlock.IsAvailableAsync())
        {
            Dialog.Say(
                owner,
                "Windows Hello",
                T("Windows Hello is not set up on this PC. Add a PIN, fingerprint or face in Windows Settings first.",
                  "O Windows Hello não está configurado neste PC. Adicione um PIN, digital ou rosto nas Configurações do Windows primeiro."));
            return;
        }

        try
        {
            await _services.Hello.EnrollAsync(_vault);
            _vault.Settings.WindowsHelloEnabled = true;
            Save();
            Render();
            Say(T("Windows Hello enabled.", "Windows Hello ativado."));
        }
        catch (Exception ex) when (ex is HelloUnlockException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Dialog.Say(owner, "Windows Hello", ex.Message);
        }
    }

    private void ChangeMasterPassword()
    {
        var owner = Window.GetWindow(this);

        // Require the current master password first so someone with brief access to an unlocked
        // session (or AutoUnlock) cannot silently lock the owner out of their own vault.
        var verifyPrompt = new PassphraseWindow(
            T("Current master password", "Senha mestra atual"),
            T("Confirm your current master password before choosing a new one.",
              "Confirme sua senha mestra atual antes de definir uma nova."),
            confirm: false) { Owner = owner };

        if (verifyPrompt.ShowDialog() != true || verifyPrompt.Passphrase is null) return;

        try
        {
            using var current = SecretBuffer.FromString(verifyPrompt.Passphrase);
            using var verified = _services.Repository.Unlock(current);
        }
        catch (VaultAuthenticationException)
        {
            Dialog.Say(
                owner,
                T("Wrong password", "Senha incorreta"),
                T("That does not match your current master password. Nothing was changed.",
                  "Essa não é a sua senha mestra atual. Nada foi alterado."));
            return;
        }
        catch (Exception ex)
        {
            Dialog.Say(owner, T("Master password", "Senha mestra"), ex.Message);
            return;
        }

        var prompt = new PassphraseWindow(
            T("Change master password", "Alterar senha mestra"),
            T("Enter a new master password. The vault is re-encrypted immediately and the old password stops working.",
              "Digite a nova senha mestra. O cofre é atualizado na hora e a senha antiga deixa de funcionar."),
            confirm: true) { Owner = owner };

        if (prompt.ShowDialog() != true || prompt.Passphrase is null) return;

        try
        {
            using var password = SecretBuffer.FromString(prompt.Passphrase);
            _vault.ChangeMasterPassword(password);

            if (_services.AutoUnlock.IsEnabled)
                _services.AutoUnlock.Enable(_vault);
        }
        catch (Exception ex)
        {
            Dialog.Say(
                owner,
                T("Could not change password", "Não foi possível alterar a senha"),
                ex.Message);
            return;
        }

        if (_services.Hello.IsEnrolled)
        {
            Dialog.Say(
                owner,
                T("Master password", "Senha mestra"),
                T("Master password changed.\n\nWindows Hello has to be re-enabled because it was tied to your old password. Doing that now.",
                  "Senha mestra alterada.\n\nO Windows Hello precisa ser reativado porque estava ligado à senha antiga. Fazendo isso agora."));

            _ = ReEnrollHelloAsync(owner);
        }
        else
        {
            Dialog.Say(
                owner,
                T("Master password", "Senha mestra"),
                T("Master password changed.", "Senha mestra alterada."));
        }
    }

    private async Task ReEnrollHelloAsync(Window? owner)
    {
        try
        {
            await _services.Hello.RemoveAsync();
            await _services.Hello.EnrollAsync(_vault);
            Save();
        }
        catch (Exception ex) when (ex is HelloUnlockException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!_vault.IsLocked)
            {
                _vault.Settings.WindowsHelloEnabled = false;
                Save();
            }
            Dialog.Say(
                owner,
                "Windows Hello",
                ex.Message + "\n\n" + T(
                    "Hello has been turned off; your master password still works.",
                    "O Windows Hello foi desligado; sua senha mestra continua funcionando."));
        }
        finally
        {
            if (!_vault.IsLocked) Render();
        }
    }

    // ---- League settings profile -------------------------------------------

    private void SaveGameSettings()
    {
        var owner = Window.GetWindow(this);
        var result = _services.GameSettings.Save();
        Render();
        Dialog.Say(owner, T("League settings", "Configurações do League"), result.Message);
    }

    private void RevertGameSettings()
    {
        var owner = Window.GetWindow(this);
        var answer = Dialog.Confirm(
            owner,
            T("Revert settings", "Restaurar originais"),
            T("Put League's settings back as they were before this app first changed them?\n\nClose League first.",
              "Voltar as configurações do League exatamente como eram antes do aplicativo mexer nelas?\n\nFeche o League antes."),
            T("Revert settings", "Restaurar"));

        if (!answer) return;

        var result = _services.GameSettings.RevertToPristine();
        Dialog.Say(owner, T("League settings", "Configurações do League"), result.Message);
    }

}
