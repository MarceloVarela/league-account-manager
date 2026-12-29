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
    // ---- accounts ----------------------------------------------------------

    private void OnAddAccount(object sender, RoutedEventArgs e)
    {
        var vault = RequireVault();
        if (vault is null) return;

        var account = new AccountEntry { Region = vault.Document.Accounts.LastOrDefault()?.Region ?? "BR" };
        var editor = new AccountEditorWindow(account, isNew: true) { Owner = this };

        if (editor.ShowDialog() != true) return;

        vault.Document.Accounts.Add(account);
        vault.Save();
        _model.ApplyFilter();
        UpdateEmptyHint();
        _model.Status = "Added " + account.DisplayRiotId + ".";
    }

    private void OnDismissWarning(object sender, RoutedEventArgs e)
    {
        // The plate sits inside the card, whose own click opens the account — swallow it, or
        // dismissing a warning would also open a window.
        e.Handled = true;

        if (sender is not Button { Tag: AccountTile tile }) return;

        var vault = RequireVault();
        if (vault is null || !tile.DismissWarning()) return;

        vault.Save();

        // Refresh, not ApplyFilter: tiles are reused now, so re-running the whole filter would
        // rebuild the grid for a change to one card.
        tile.Refresh();

        _model.Status = "Hidden on " + tile.Title + ". Restore it from the card menu.";
    }

    private void RestoreWarnings(AccountTile tile)
    {
        var vault = RequireVault();
        if (vault is null) return;

        tile.RestoreWarnings();
        vault.Save();
        tile.Refresh();

        _model.Status = "Warnings restored for " + tile.Title + ".";
    }

    private void OnCardMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AccountTile tile }) return;
        e.Handled = true;

        var pt = LanguageSwitcher.IsPortuguese;
        var menu = new ContextMenu();

        menu.Items.Add(MenuItemFor(
            tile.Account.IsFavourite
                ? (pt ? "Desafixar" : "Unpin")
                : (pt ? "Fixar no início" : "Pin to front"),
            () => ToggleFavourite(tile)));
        menu.Items.Add(MenuItemFor(pt ? "Copiar senha" : "Copy password", () => CopyPassword(tile)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor(pt ? "Editar…" : "Edit…", () => EditAccount(tile)));
        menu.Items.Add(MenuItemFor(pt ? "Ficha de recuperação…" : "Recovery sheet…", () => ShowRecoverySheet(tile)));
        menu.Items.Add(MenuItemFor(pt ? "Atualizar elo e nível" : "Refresh rank and level", async () => await RefreshOneAsync(tile)));
        menu.Items.Add(MenuItemFor(pt ? "Estimar idade da conta" : "Estimate account age", async () => await EstimateAgeAsync(tile)));
        menu.Items.Add(new Separator());
        if (tile.HasDismissedWarnings)
            menu.Items.Add(MenuItemFor(pt ? "Mostrar avisos ocultos" : "Show hidden warnings", () => RestoreWarnings(tile)));

        menu.Items.Add(MenuItemFor(pt ? "Esquecer sessão salva" : "Forget saved session", () => ForgetSession(tile)));
        menu.Items.Add(MenuItemFor(pt ? "Mover para lixeira…" : "Move to trash…", () => RemoveAccount(tile)));

        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
    }

    private static MenuItem MenuItemFor(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    private void EditAccount(AccountTile tile)
    {
        var vault = RequireVault();
        if (vault is null) return;

        var editor = new AccountEditorWindow(tile.Account, isNew: false) { Owner = this };
        if (editor.ShowDialog() != true) return;

        vault.Save();
        tile.Refresh();
        _model.ApplyFilter();
        _model.Status = "Saved changes to " + tile.Account.DisplayRiotId + ".";
    }

    private void ShowRecoverySheet(AccountTile tile)
        => new RecoverySheetWindow(tile.Account, _services.Catalogue.ChampionName) { Owner = this }.ShowDialog();

    private void ForgetSession(AccountTile tile)
    {
        var vault = RequireVault();
        if (vault is null) return;

        tile.Account.Session = null;
        vault.Save();
        tile.Refresh();
        _model.Status = "Forgot the saved session — the next sign-in will type the password.";
    }

    /// <summary>
    /// Moves an account to the trash rather than destroying it.
    ///
    /// This used to delete outright, and its own warning text spelled out why that was the wrong
    /// default: it took the password, the saved session and the entire recovery dossier — the only
    /// things here that cannot be rebuilt by signing in again. Now it is reversible, and purging is
    /// a second, deliberate act from the Vault window.
    /// </summary>
    private void RemoveAccount(AccountTile tile)
    {
        var vault = RequireVault();
        if (vault is null) return;

        var answer = Dialog.Confirm(
            this,
            "Move to trash",
            "Move " + tile.Account.DisplayRiotId + " to the trash?\n\n" +
            "It disappears from the grid but keeps its password and recovery details, and can be " +
            "restored from Vault. The Riot account itself is untouched.",
            "Move to trash");

        if (!answer) return;

        tile.Account.DeletedUtc = DateTimeOffset.UtcNow;
        vault.Save();
        _model.ApplyFilter();
        UpdateEmptyHint();
        _model.Status = "Moved " + tile.Account.DisplayRiotId + " to the trash — restore it from Vault.";
    }

    /// <summary>Copies the stored password, kept out of clipboard history and cleared shortly after.</summary>
    private void CopyPassword(AccountTile tile)
    {
        if (tile.Account.Password is not { IsEmpty: false } password)
        {
            _model.Status = "No password stored for " + tile.Account.DisplayRiotId + ".";
            return;
        }

        _model.Status = SecretClipboard.CopySecret(password.Value)
            ? "Password copied — kept out of clipboard history and cleared in "
              + (int)SecretClipboard.DefaultLifetime.TotalSeconds + "s."
            : "Could not reach the clipboard — another program may be holding it.";
    }

    private void ToggleFavourite(AccountTile tile)
    {
        var vault = RequireVault();
        if (vault is null) return;

        tile.Account.IsFavourite = !tile.Account.IsFavourite;
        vault.Save();
        _model.ApplyFilter();
        _model.Status = tile.Account.IsFavourite
            ? tile.Account.DisplayRiotId + " pinned to the front."
            : tile.Account.DisplayRiotId + " unpinned.";
    }

    // ---- drag to reorder ---------------------------------------------------

    private const string AccountDragFormat = "HextechManager.AccountTile";
    private Point _cardDragStart;
    private AccountTile? _cardDragTile;

    /// <summary>
    /// Arms a possible card drag. A press that lands on one of the card's buttons (sign in, favourite,
    /// the menu) is left alone, so reordering never competes with the card's own controls — only a
    /// press on the card body arms a drag, and only once it actually moves (see <see cref="OnCardDragMove"/>).
    /// </summary>
    private void OnCardDragButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountTile tile } root
            || StartedOnButton(e.OriginalSource as DependencyObject, root))
        {
            _cardDragTile = null;
            return;
        }

        _cardDragStart = e.GetPosition(null);
        _cardDragTile = tile;
    }

    /// <summary>Starts the drag once the pointer has moved past the system threshold.</summary>
    private void OnCardDragMove(object sender, MouseEventArgs e)
    {
        if (_cardDragTile is null || e.LeftButton != MouseButtonState.Pressed) return;

        var now = e.GetPosition(null);
        if (Math.Abs(now.X - _cardDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(now.Y - _cardDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var dragged = _cardDragTile;
        _cardDragTile = null;

        var source = (UIElement)sender;
        source.Opacity = 0.4;   // a plain "this is the one moving" cue; no adorner needed
        try
        {
            DragDrop.DoDragDrop(source, new DataObject(AccountDragFormat, dragged), DragDropEffects.Move);
        }
        finally
        {
            source.Opacity = 1.0;
        }
    }

    private void OnCardDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(AccountDragFormat) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnCardDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: AccountTile target }) return;
        if (e.Data.GetData(AccountDragFormat) is not AccountTile dragged) return;

        _model.MoveAccount(dragged.Account, target.Account);
        e.Handled = true;
    }

    /// <summary>True when the press landed on a button inside the card rather than on its body.</summary>
    private static bool StartedOnButton(DependencyObject? source, DependencyObject cardRoot)
    {
        var node = source;
        while (node is not null && node != cardRoot)
        {
            if (node is System.Windows.Controls.Primitives.ButtonBase) return true;

            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

}
