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
    // ---- export / import / folders -----------------------------------------

    private void ExportVault()
    {
        var owner = Window.GetWindow(this);

        var dialog = new SaveFileDialog
        {
            Title = T("Export vault", "Exportar cofre"),
            Filter = "Hextech Manager vault (*.lamvault)|*.lamvault",
            FileName = "accounts-" + DateTime.Now.ToString("yyyy-MM-dd") + ".lamvault",
        };

        if (dialog.ShowDialog(owner) != true) return;

        var prompt = new PassphraseWindow(
            T("Export passphrase", "Senha da exportação"),
            T("This file is not tied to your PC, so this passphrase is the only thing protecting it. Use a strong one.",
              "Este arquivo pode abrir em qualquer PC, então esta senha é o que o protege. Escolha uma senha forte."),
            confirm: true) { Owner = owner };

        if (prompt.ShowDialog() != true || prompt.Passphrase is null) return;

        using var passphrase = SecretBuffer.FromString(prompt.Passphrase);

        try
        {
            _vault.ExportTo(dialog.FileName, passphrase);
            Dialog.Say(
                owner,
                T("Export", "Exportar"),
                T($"Exported {_vault.Document.Accounts.Count} accounts.",
                  $"{_vault.Document.Accounts.Count} contas exportadas com sucesso."));
        }
        catch (Exception ex)
        {
            Dialog.Say(owner, T("Export failed", "Erro ao exportar"), ex.Message);
        }
    }

    private void ImportVault()
    {
        var owner = Window.GetWindow(this);

        var dialog = new OpenFileDialog
        {
            Title = T("Import vault", "Importar cofre"),
            Filter = "Hextech Manager vault (*.lamvault)|*.lamvault|All files (*.*)|*.*",
        };

        if (dialog.ShowDialog(owner) != true) return;

        var prompt = new PassphraseWindow(
            T("Import passphrase", "Senha da importação"),
            T("Enter the passphrase this export was made with.", "Digite a senha usada ao exportar este arquivo."),
            confirm: false) { Owner = owner };

        if (prompt.ShowDialog() != true || prompt.Passphrase is null) return;

        using var passphrase = SecretBuffer.FromString(prompt.Passphrase);

        VaultDocument imported;
        try
        {
            imported = UnlockedVault.ReadExport(dialog.FileName, passphrase);
        }
        catch (Exception ex)
        {
            Dialog.Say(owner, T("Import failed", "Erro ao importar"), ex.Message);
            return;
        }

        var importedAccounts = (imported.Accounts ?? [])
            .Where(a => a is not null)
            .GroupBy(a => a.Id == Guid.Empty ? Guid.NewGuid() : a.Id)
            .Select(g =>
            {
                var entry = g.Last();
                if (entry.Id == Guid.Empty) entry.Id = g.Key;
                entry.Identity ??= new IdentitySnapshot();
                entry.Recovery ??= new RecoveryInfo();
                entry.Tags ??= [];
                entry.PasswordHistory ??= [];
                return entry;
            })
            .ToList();

        var existingIds = _vault.Document.Accounts.Select(a => a.Id).ToHashSet();
        var added = 0;
        var updated = 0;

        foreach (var account in importedAccounts)
        {
            if (existingIds.Contains(account.Id)) updated++;
            else added++;
        }

        var answer = Dialog.Confirm(
            owner,
            T("Import", "Importar"),
            T($"This export holds {importedAccounts.Count} accounts.\n\n{added} will be added, {updated} will update existing accounts.\n\nContinue?",
              $"Este arquivo tem {importedAccounts.Count} contas.\n\n{added} serão adicionadas e {updated} vão atualizar contas já existentes.\n\nContinuar?"),
            T("Import accounts", "Importar contas"));

        if (!answer) return;

        foreach (var account in importedAccounts)
        {
            _vault.Document.Accounts.RemoveAll(a => a.Id == account.Id);
            _vault.Document.Accounts.Add(account);
        }

        if (!Save())
        {
            Dialog.Say(
                owner,
                T("Import failed", "Erro ao importar"),
                T("Accounts were merged in memory, but the vault could not be saved to disk.",
                  "As contas foram mescladas na memória, mas não foi possível salvar o cofre no disco."));
            return;
        }

        AccountsChanged?.Invoke();
        Render();

        Dialog.Say(
            owner,
            T("Import", "Importar"),
            T($"Imported {importedAccounts.Count} accounts.", $"{importedAccounts.Count} contas importadas."));
    }

    private void OpenBackups() => OpenFolder(_services.Repository.Paths.BackupDirectory);

    private void OpenVaultFolder() => OpenFolder(_services.Paths.Root);

    private void OpenFolder(string folder)
    {
        try
        {
            var fullPath = Path.GetFullPath(folder);
            Directory.CreateDirectory(fullPath);
            var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            info.ArgumentList.Add(fullPath);
            Process.Start(info);
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception
                                       or UnauthorizedAccessException)
        {
            Say(T("Could not open ", "Não foi possível abrir ") + folder);
        }
    }

}
