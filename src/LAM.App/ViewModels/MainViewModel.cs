using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using LAM.App.Services;
using LAM.Core.Model;
using LAM.Core.Riot;
using LAM.Core.Vault;

namespace LAM.App.ViewModels;

/// <summary>How the grid is ordered. Rank matters most with a pile of smurfs.</summary>
public enum AccountSort
{
    LastUsed,
    Rank,
    Level,
    Name,
    Region,
    Manual,   // a user-arranged order; appended so the stored int values of the others never shift
}

/// <summary>State for the main window: locked or not, the visible accounts, and what is happening.</summary>
public sealed class MainViewModel : INotifyPropertyChanged
{
    /// <summary>Tier order, worst to best, for sorting. Unranked sinks below Iron.</summary>
    private static readonly string[] TierOrder =
    [
        "UNRANKED", "IRON", "BRONZE", "SILVER", "GOLD", "PLATINUM",
        "EMERALD", "DIAMOND", "MASTER", "GRANDMASTER", "CHALLENGER",
    ];

    private static readonly string[] DivisionOrder = ["IV", "III", "II", "I"];

    private UnlockedVault? _vault;
    private string _searchText = string.Empty;
    private string _status = string.Empty;
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private string? _busyDetail;
    private bool _busyIsTyping;
    private AccountSort _sort = AccountSort.LastUsed;
    private string _regionFilter = AllRegions;
    private string? _signedInAccountId;

    public const string AllRegions = "All regions";

    public ObservableCollection<AccountTile> VisibleAccounts { get; } = [];

    /// <summary>
    /// What the accounts grid renders: every visible card, then the add tile.
    ///
    /// One collection rather than a card list plus a trailing control, so the tile flows as the next
    /// cell of the same grid. That is what keeps a single account from sitting alone in an empty row
    /// — a failure mode the design calls out by name.
    /// </summary>
    public ObservableCollection<object> GridItems { get; } = [];

    /// <summary>
    /// One tile per account, kept across filters so icons are decoded once. Reference-keyed: the
    /// account object is the identity, and it survives edits to every field on it.
    /// </summary>
    private readonly Dictionary<AccountEntry, AccountTile> _tiles = new(ReferenceEqualityComparer.Instance);

    public IReadOnlyList<AccountSort> SortOptions { get; } = Enum.GetValues<AccountSort>();

    public AccountSort Sort
    {
        get => _sort;
        set
        {
            if (_sort == value) return;
            _sort = value;
            PersistSort();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SortLabel));
            ApplyFilter();
        }
    }

    /// <summary>Remembers the chosen sort so a custom arrangement (or any sort) survives a relaunch.</summary>
    private void PersistSort()
    {
        if (_vault is not { IsLocked: false }) return;
        _vault.Settings.AccountSortMode = (int)_sort;
        _vault.Save();
    }

    /// <summary>
    /// The sort key as the toolbar button shows it.
    ///
    /// Only the three the design names are in the cycle; Level and Region stay reachable in the enum
    /// but are not part of the button's rotation.
    /// </summary>
    public string SortLabel => _sort switch
    {
        AccountSort.Rank => LanguageSwitcher.T("RANK", "ELO"),
        AccountSort.Name => LanguageSwitcher.T("NAME", "NOME"),
        AccountSort.Level => LanguageSwitcher.T("LEVEL", "NÍVEL"),
        AccountSort.Region => LanguageSwitcher.T("REGION", "REGIÃO"),
        AccountSort.Manual => LanguageSwitcher.T("CUSTOM", "MANUAL"),
        _ => LanguageSwitcher.T("LAST USED", "ÚLTIMA USADA"),
    };

    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(SortLabel));
        OnPropertyChanged(nameof(AccountCountText));
        foreach (var tile in _tiles.Values) tile.Refresh();
    }

    /// <summary>
    /// Advances the sort: last used -> rank -> name -> custom -> last used. Custom is also set by
    /// dragging a card; keeping it in the cycle lets a saved arrangement be returned to without
    /// re-dragging. (The Sort setter already raises SortLabel and persists the choice.)
    /// </summary>
    public void CycleSort()
        => Sort = _sort switch
        {
            AccountSort.LastUsed => AccountSort.Rank,
            AccountSort.Rank => AccountSort.Name,
            AccountSort.Name => AccountSort.Manual,
            _ => AccountSort.LastUsed,
        };

    /// <summary>
    /// Which game the grid is showing.
    ///
    /// The app reads League only, so VALORANT selects a filter that matches nothing today rather
    /// than pretending otherwise — the segment is drawn because the design draws it, and it tells
    /// the truth when pressed.
    /// </summary>
    public string GameFilter
    {
        get => _gameFilter;
        set { if (_gameFilter == value) return; _gameFilter = value; OnPropertyChanged(); ApplyFilter(); }
    }

    public const string AllGames = "ALL";

    private string _gameFilter = AllGames;

    public string RegionFilter
    {
        get => _regionFilter;
        set { if (_regionFilter == value) return; _regionFilter = value; OnPropertyChanged(); ApplyFilter(); }
    }

    /// <summary>Regions actually in use, so the filter never offers an empty choice.</summary>
    public IReadOnlyList<string> RegionOptions
    {
        get
        {
            if (_vault is null || _vault.IsLocked) return [AllRegions];

            var regions = _vault.Document.Live
                .Select(a => a.Region)
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(r => r, StringComparer.OrdinalIgnoreCase);

            return new[] { AllRegions }.Concat(regions).ToList();
        }
    }

    /// <summary>
    /// The account the client is signed into right now, by durable id.
    ///
    /// Worth showing prominently: with a dozen smurfs, "which one am I on?" is the first question
    /// every single time, and the client is the only thing that actually knows.
    /// </summary>
    public void SetSignedInAccount(string? riotAccountId)
    {
        if (_signedInAccountId == riotAccountId) return;
        _signedInAccountId = riotAccountId;
        MarkFlags();
    }

    public bool IsLocked => _vault is null || _vault.IsLocked;

    public bool IsUnlocked => !IsLocked;

    public UnlockedVault? Vault => _vault;

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (_searchText == value) return;
            _searchText = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SearchIsEmpty));
            ApplyFilter();
        }
    }

    /// <summary>Drives the search placeholder — WPF has no native one.</summary>
    public bool SearchIsEmpty => string.IsNullOrEmpty(_searchText);

    public string Status
    {
        get => _status;
        set { _status = value; OnPropertyChanged(); }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsNotBusy)); }
    }

    public bool IsNotBusy => !_isBusy;

    public string BusyMessage
    {
        get => _busyMessage;
        private set { _busyMessage = value; OnPropertyChanged(); }
    }

    public string? BusyDetail
    {
        get => _busyDetail;
        private set { _busyDetail = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasBusyDetail)); }
    }

    public bool HasBusyDetail => !string.IsNullOrWhiteSpace(_busyDetail);

    /// <summary>
    /// True while keystrokes are being sent. The overlay uses it to show the "don't touch anything"
    /// warning only when it is actually true — a warning shown during an instant login would train
    /// you to ignore it.
    /// </summary>
    public bool BusyIsTyping
    {
        get => _busyIsTyping;
        private set { _busyIsTyping = value; OnPropertyChanged(); }
    }

    // The counts beside each nav tab. Bound as Tag on the NavTab template; without these three the
    // mono count run renders empty on every tab, which is what shipped.
    public int AccountCount => _vault?.Document.Live.Count() ?? 0;

    /// <summary>Accounts the fleet view can actually say anything about.</summary>
    public int FleetCount => _vault?.Document.Live.Count(HasCollection) ?? 0;

    /// <summary>Distinct loot rows across every account — what the Loot tab will list.</summary>
    public int LootCount => _vault?.Document.Live
        .Where(a => a.Identity.Loot is { IsEmpty: false })
        .Sum(a => a.Identity.Loot!.Items.Count) ?? 0;

    private static bool HasCollection(AccountEntry account)
        => account.Identity.OwnedSkinIds.Length > 0 || account.Identity.OwnedChampionIds.Length > 0;

    /// <summary>The design's phrasing: "9 OF 9 SHOWN", or the empty case.</summary>
    public string AccountCountText
    {
        get
        {
            if (_vault is null || _vault.IsLocked) return string.Empty;

            var total = _vault.Document.Live.Count();
            var shown = VisibleAccounts.Count;

            return total == 0 ? "NO ACCOUNTS YET" : shown + " OF " + total + " SHOWN";
        }
    }

    public void SetVault(UnlockedVault? vault)
    {
        _vault = vault;

        // Restore the sort the user left on — a hand-arranged "custom" order above all, which would
        // otherwise be invisible because the grid reset to "last used" on every launch.
        if (vault is { IsLocked: false })
        {
            var saved = vault.Settings.AccountSortMode;
            _sort = Enum.IsDefined(typeof(AccountSort), saved) ? (AccountSort)saved : AccountSort.LastUsed;
        }

        OnPropertyChanged(nameof(IsLocked));
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(Sort));
        OnPropertyChanged(nameof(SortLabel));
        ApplyFilter();
    }

    /// <summary>
    /// Moves one account card to sit next to another, arranging the grid by hand. Reorders the stored
    /// <see cref="VaultDocument.Accounts"/> list (which is the manual order), switches to the custom
    /// sort so the change is visible, saves, and refreshes.
    ///
    /// Operates on the full list, so it is correct even when a search or region filter is hiding some
    /// cards: the dragged account simply takes a position relative to the target within the whole list.
    /// </summary>
    public void MoveAccount(AccountEntry dragged, AccountEntry target)
    {
        if (_vault is not { IsLocked: false }) return;
        if (ReferenceEquals(dragged, target)) return;

        var list = _vault.Document.Accounts;
        var from = list.IndexOf(dragged);
        var to = list.IndexOf(target);
        if (from < 0 || to < 0 || from == to) return;

        // Dragging a card onto one further along drops it after that card; onto one before it, ahead
        // of it — the direction a person expects from where they let go.
        var forward = from < to;
        list.RemoveAt(from);
        var idx = list.IndexOf(target);
        list.Insert(forward ? idx + 1 : idx, dragged);

        _sort = AccountSort.Manual;
        _vault.Settings.AccountSortMode = (int)AccountSort.Manual;
        _vault.Save();

        OnPropertyChanged(nameof(Sort));
        OnPropertyChanged(nameof(SortLabel));
        ApplyFilter();
    }

    public void BeginBusy(string message, bool isTyping = false)
    {
        BusyMessage = message;
        BusyDetail = null;
        BusyIsTyping = isTyping;
        IsBusy = true;
    }

    public void UpdateBusy(string detail, bool isTyping)
    {
        BusyDetail = detail;
        BusyIsTyping = isTyping;
    }

    public void EndBusy(string? status = null)
    {
        IsBusy = false;
        BusyIsTyping = false;
        BusyDetail = null;
        if (status is not null) Status = status;
    }

    /// <summary>
    /// Rebuilds the visible list from the search box.
    ///
    /// Sorted most-recently-used first, with never-used accounts after them, because with a large
    /// collection the one you want next is nearly always one you used recently.
    /// </summary>
    public void ApplyFilter()
    {
        VisibleAccounts.Clear();

        if (_vault is null || _vault.IsLocked)
        {
            OnPropertyChanged(nameof(AccountCountText));
            return;
        }

        // Decided once per refresh: every card must agree, and asking the OS for a process list
        // per card would be wasteful for an answer that cannot differ between them.
        AccountTile.RedactNames = _vault.Settings.RedactWhileStreaming
                                  && LAM.Core.Model.StreamerMode.CaptureSoftwareRunning();

        var matches = _vault.Document.Search(_searchText);

        // League-only today, so VALORANT legitimately matches nothing. Saying "0 of 9 shown" is
        // more honest than hiding a segment the design puts on screen.
        if (string.Equals(_gameFilter, "VALORANT", StringComparison.Ordinal))
            matches = matches.Where(_ => false);

        if (!string.Equals(_regionFilter, AllRegions, StringComparison.Ordinal))
            matches = matches.Where(a => string.Equals(a.Region, _regionFilter, StringComparison.OrdinalIgnoreCase));

        // Favourites first, then whatever sort is chosen. Pinning has to survive the sort or it is
        // not pinning — with dozens of accounts the two or three you actually play should never be
        // somewhere down a scroll. The one exception is a custom arrangement: there, where you put a
        // card is where it stays, so the pin yields to your own order.
        var ordered = _sort == AccountSort.Manual
            ? Order(matches).ToList()
            : Order(matches).OrderByDescending(a => a.IsFavourite).ToList();

        // Tiles are REUSED across filters, keyed by the account they wrap.
        //
        // Rebuilding them discarded and re-decoded every profile icon on each keystroke, and it also
        // meant no card could ever update in place — the grid only appeared to work because it was
        // being thrown away and rebuilt. Reuse is what lets a rank refresh or a LIVE badge repaint
        // without the grid reshuffling under the pointer.
        foreach (var account in ordered)
        {
            if (!_tiles.TryGetValue(account, out var tile))
            {
                tile = new AccountTile(account);
                _tiles[account] = tile;
            }

            VisibleAccounts.Add(tile);
        }

        // Drop tiles for accounts that are gone entirely, so a long session does not accumulate them.
        if (_tiles.Count > ordered.Count)
        {
            var live = ordered.ToHashSet();

            foreach (var stale in _tiles.Keys.Where(a => !live.Contains(a)).ToList())
            {
                if (!_vault.Document.Live.Contains(stale)) _tiles.Remove(stale);
            }
        }

        GridItems.Clear();
        foreach (var tile in VisibleAccounts) GridItems.Add(tile);
        GridItems.Add(AddAccountTile.Instance);

        MarkFlags();
        OnPropertyChanged(nameof(AccountCountText));
        OnPropertyChanged(nameof(AccountCount));
        OnPropertyChanged(nameof(FleetCount));
        OnPropertyChanged(nameof(LootCount));
        OnPropertyChanged(nameof(RegionOptions));
    }

    private IEnumerable<AccountEntry> Order(IEnumerable<AccountEntry> accounts) => _sort switch
    {
        // Highest rank first — the useful direction when picking an account to play.
        AccountSort.Rank => accounts
            .OrderByDescending(a => RankWeight(a.Identity.SoloRank))
            .ThenByDescending(a => a.Identity.SoloRank?.LeaguePoints ?? 0)
            .ThenBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase),

        AccountSort.Level => accounts
            .OrderByDescending(a => a.Identity.SummonerLevel ?? 0)
            .ThenBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase),

        AccountSort.Name => accounts
            .OrderBy(a => a.DisplayRiotId, StringComparer.CurrentCultureIgnoreCase),

        AccountSort.Region => accounts
            .OrderBy(a => a.Region, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase),

        // The order you arranged by hand: the stored Accounts-list order, which Search preserves.
        AccountSort.Manual => accounts,

        // Most recently used first, with never-used last: with a large collection the one you want
        // next is nearly always one you used recently.
        _ => accounts
            .OrderByDescending(a => a.LastUsedUtc ?? DateTimeOffset.MinValue)
            .ThenBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase),
    };

    /// <summary>Ranks as a single comparable number: tier first, then division within it.</summary>
    private static int RankWeight(RankInfo? rank)
    {
        if (rank is null || !rank.IsRanked) return 0;

        var tier = Array.FindIndex(TierOrder, t => string.Equals(t, rank.Tier, StringComparison.OrdinalIgnoreCase));
        if (tier < 0) tier = 0;

        var division = rank.Division is null
            ? 0
            : Math.Max(0, Array.FindIndex(DivisionOrder, d => string.Equals(d, rank.Division, StringComparison.OrdinalIgnoreCase)));

        return tier * 10 + division;
    }

    /// <summary>
    /// Marks which card is signed in, and which entries are the same account saved twice.
    ///
    /// Duplicates are matched on the durable account id rather than the label — two entries called
    /// "smurf" and "smurf2" pointing at one account is exactly the case that is invisible otherwise.
    /// </summary>
    private void MarkFlags()
    {
        var duplicates = VisibleAccounts
            .Select(t => t.Account.Identity.RiotAccountId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .GroupBy(id => id!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var tile in VisibleAccounts)
        {
            var id = tile.Account.Identity.RiotAccountId;

            tile.SetDuplicate(id is not null && duplicates.Contains(id));
            tile.SetSignedIn(id is not null
                             && _signedInAccountId is not null
                             && string.Equals(id, _signedInAccountId, StringComparison.OrdinalIgnoreCase));
        }
    }

    public void RefreshTile(AccountEntry account)
    {
        var tile = VisibleAccounts.FirstOrDefault(t => t.Account.Id == account.Id);
        tile?.Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
