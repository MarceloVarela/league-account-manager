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

/// <summary>
/// Full application settings inside the Settings tab — including every option that previously lived
/// in the separate Advanced dialog (idle lock, Windows Hello, master password, machine binding,
/// sign-in strategy, client timeout, League settings profile, portable export/import, Riot Client
/// path override, Riot API key and live diagnostics).
/// </summary>
public partial class SettingsPane : UserControl
{
    private readonly UnlockedVault _vault;
    private readonly AppServices _services;

    /// <summary>Raised when an import adds or updates accounts so the main grid refreshes.</summary>
    public event Action? AccountsChanged;

    public SettingsPane(UnlockedVault vault, AppServices services)
    {
        InitializeComponent();

        _vault = vault;
        _services = services;

        Loaded += (_, _) =>
        {
            LanguageSwitcher.LanguageChanged += OnLanguageChanged;
            ApiKeyBox.Password = _vault.Settings.RiotApiKey?.Value ?? string.Empty;
            Render();
        };
        Unloaded += (_, _) => LanguageSwitcher.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged(AppLanguage _) => Render();

    private static string T(string en, string pt) => LanguageSwitcher.T(en, pt);

    private void Say(string message) => StatusText.Text = message;

    private bool Save()
    {
        try
        {
            _vault.Save();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.Security.Cryptography.CryptographicException
                                       or InvalidOperationException)
        {
            _services.Trace.Write("settings save failed: " + ex.Message);
            Say(T("Could not save (" + ex.GetType().Name + ").", "Não foi possível salvar (" + ex.GetType().Name + ")."));
            return false;
        }
    }

    private void Render()
    {
        var settings = _vault.Settings;
        var backups = _services.Repository.ListBackups();

        var health = VaultHealth.Inspect(
            _vault.Document, backups, DateTimeOffset.UtcNow,
            _services.Repository.Paths.BackupDirectory,
            Path.GetDirectoryName(_services.Repository.Paths.VaultFile));

        var startupOn = WindowsStartup.IsEnabled();
        var startupMinimized = startupOn
            ? WindowsStartup.IsMinimizedArgumentSet()
            : settings.StartWithWindowsMinimized;

        var helloEnrolled = _services.Hello.IsEnrolled;
        var hasCustomClientPath = !string.IsNullOrWhiteSpace(settings.RiotClientPathOverride);
        var savedProfile = _services.GameSettings.SavedAtUtc;

        LeftGroups.ItemsSource = new List<SettingGroupView>
        {
            new(T("VAULT & SECURITY", "COFRE E SEGURANÇA"),
            [
                SettingRowView.Toggle(
                    T("require master password", "pedir senha mestra ao abrir"),
                    T("off opens straight in on this Windows user (still encrypted on disk)",
                      "desligado abre direto neste usuário do Windows (continua protegido no disco)"),
                    !_services.AutoUnlock.IsEnabled,
                    on =>
                    {
                        try
                        {
                            if (on)
                            {
                                _services.AutoUnlock.Disable();
                                _vault.StartIdleTimer();
                            }
                            else
                            {
                                _services.AutoUnlock.Enable(_vault);
                                _vault.StopIdleTimer();
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                                       or System.Security.Cryptography.CryptographicException
                                                       or InvalidOperationException)
                        {
                            Say(T("Could not update auto-unlock: ", "Não foi possível alterar o desbloqueio automático: ") + ex.Message);
                        }
                        Render();
                    }),
                SettingRowView.Number(
                    T("idle lock (minutes)", "trancar por inatividade (minutos)"),
                    T("0 disables the idle timer", "0 desativa o bloqueio automático por inatividade"),
                    settings.AutoLockMinutes, 0, 720,
                    value =>
                    {
                        settings.AutoLockMinutes = value;
                        Save();
                        if (!_services.AutoUnlock.IsEnabled) _vault.StartIdleTimer();
                        Say(value == 0
                            ? T("Idle lock disabled.", "Bloqueio por inatividade desativado.")
                            : T($"Idle lock set to {value} min.", $"Bloqueio por inatividade ajustado para {value} min."));
                    }),
                SettingRowView.Toggle(
                    T("lock when Windows locks", "trancar quando o Windows bloquear"),
                    T("clears the key from memory", "limpa a chave da memória"),
                    settings.LockOnWorkstationLock,
                    on => { settings.LockOnWorkstationLock = on; Save(); }),
                SettingRowView.Toggle(
                    T("lock on minimise", "trancar ao minimizar"),
                    T("for a shared desk", "ideal para computador compartilhado"),
                    settings.LockOnMinimize,
                    on => { settings.LockOnMinimize = on; Save(); }),
                SettingRowView.Toggle(
                    T("stop typing if another window takes focus", "parar de digitar se outra janela abrir"),
                    T("stops your password being typed into whatever you alt-tabbed to",
                      "evita digitar a senha no lugar errado se você trocar de janela"),
                    settings.AbortTypingOnFocusLoss,
                    on => { settings.AbortTypingOnFocusLoss = on; Save(); }),
                SettingRowView.Press(
                    "windows hello",
                    helloEnrolled
                        ? T("enabled — master password still works", "ativado — a senha mestra continua funcionando")
                        : T("unlock with Windows PIN, face or fingerprint", "desbloqueie com PIN, rosto ou digital do Windows"),
                    helloEnrolled ? T("remove", "remover") : T("enable", "ativar"),
                    () => _ = ToggleHelloAsync(helloEnrolled)),
                SettingRowView.Press(
                    T("master password", "senha mestra"),
                    T("re-encrypts the vault immediately — there is no reset",
                      "atualiza a proteção do cofre na hora — anote em lugar seguro"),
                    T("change…", "alterar…"),
                    ChangeMasterPassword),
                SettingRowView.Toggle(
                    T("bind vault to this Windows profile", "vincular cofre a este perfil do Windows"),
                    T("on: a copied vault.dat will not open on another PC",
                      "ligado: uma cópia do arquivo do cofre só abre neste computador"),
                    _vault.BindToMachine,
                    on =>
                    {
                        _vault.SetMachineBinding(on);
                        Say(on
                            ? T("Vault bound to this Windows profile.", "Cofre vinculado a este perfil do Windows.")
                            : T("Machine binding removed.", "Vínculo com este perfil removido."));
                        UpdateDiagnostics();
                    }),
            ]),

            new(T("DATA & BACKUP", "DADOS E BACKUP"),
            [
                SettingRowView.Readout(
                    T("vault file", "arquivo do cofre"),
                    T("encrypted locally on disk", "protegido localmente no disco"),
                    Shorten(_services.Repository.Paths.VaultFile)),
                SettingRowView.DoublePress(
                    T("portable vault (.lamvault)", "cofre portátil (.lamvault)"),
                    T("encrypted with a passphrase so you can move accounts to another PC",
                      "salva ou traz contas protegidas por senha para levar a outro computador"),
                    T("export…", "exportar…"), ExportVault,
                    T("import…", "importar…"), ImportVault),
                SettingRowView.Number(
                    T("automatic backups to keep", "cópias automáticas para manter"),
                    T("a copy is taken before every save (0 to 200)",
                      "uma cópia é feita antes de cada salvamento (0 a 200)"),
                    settings.BackupsToKeep, 0, 200,
                    value =>
                    {
                        settings.BackupsToKeep = value;
                        Save();
                        Say(T($"Keeping up to {value} backups.", $"Mantendo até {value} cópias automáticas."));
                    }),
                SettingRowView.Readout(
                    T("backups", "cópias de segurança"),
                    backups.Count == 0
                        ? T("taken before every save", "feitas antes de cada salvamento")
                        : T("newest ", "mais recente ") + backups.Max(b => b.LastWriteTime).ToString("d MMM HH:mm"),
                    backups.Count + T(" kept", " salvas")),
                SettingRowView.DoublePress(
                    T("folders", "pastas"),
                    T("open the vault or backup folder on disk", "abre a pasta do cofre ou das cópias de segurança"),
                    T("backups", "backups"), OpenBackups,
                    T("vault", "cofre"), OpenVaultFolder),
                SettingRowView.Readout(
                    T("health", "saúde do cofre"),
                    T("checked locally, nothing sent anywhere", "verificado localmente, nada é enviado"),
                    health.Count == 0 ? T("all clear", "tudo certo") : health.Count + T(" to look at", " para revisar")),
            ]),

            new(T("CLIENT", "CLIENTE"),
            [
                SettingRowView.DoublePress(
                    T("riot client path", "caminho do Riot Client"),
                    hasCustomClientPath
                        ? Shorten(settings.RiotClientPathOverride!)
                        : T("auto: ", "automático: ") + Shorten(_services.RiotPaths.ClientServicesExe),
                    T("browse…", "procurar…"), BrowseRiotClient,
                    T("auto", "automático"), ClearRiotClientOverride,
                    hasSecondary: hasCustomClientPath),
                SettingRowView.Readout(
                    T("league install", "pasta do League"),
                    T("where the lockfile is read from", "onde ficam os arquivos do jogo"),
                    Shorten(_services.RiotPaths.LeagueInstallDirectory ?? T("not found", "não encontrada"))),
                SettingRowView.Readout(
                    T("integrity", "permissão"),
                    T("must match the client, or input is refused", "precisa combinar com o cliente da Riot"),
                    ElevationInfo.IsElevated ? T("elevated", "administrador") : "normal"),
                SettingRowView.Readout(
                    T("access", "acesso"),
                    T("no injection, no memory reads", "sem leitura de memória do jogo"),
                    "lcu only"),
            ]),
        };

        RightGroups.ItemsSource = new List<SettingGroupView>
        {
            new(T("APP & LOGIN", "APLICATIVO E ACESSO"),
            [
                SettingRowView.Toggle(
                    T("start automatically with Windows", "abrir automaticamente com o Windows"),
                    T("launches Hextech Manager when you sign in to Windows",
                      "abre o Hextech Manager sozinho quando o computador liga"),
                    startupOn,
                    on =>
                    {
                        if (!WindowsStartup.SetEnabled(on, settings.StartWithWindowsMinimized))
                        {
                            Say(T("Could not update Windows startup.", "Não foi possível alterar a inicialização do Windows."));
                        }
                        else
                        {
                            Say(on
                                ? (settings.StartWithWindowsMinimized
                                    ? T("Will start automatically hidden in the tray.", "Vai abrir sozinho escondido na bandeja ao ligar o PC.")
                                    : T("Will open automatically on Windows startup.", "Vai abrir a janela sozinho ao ligar o PC."))
                                : T("Removed from Windows startup.", "Removido da inicialização do Windows."));
                        }
                        Render();
                    }),
                SettingRowView.Toggle(
                    T("start hidden in tray", "iniciar escondido na bandeja"),
                    T("when auto-start is on, open beside the clock instead of showing the window",
                      "com a abertura automática ligada, inicia perto do relógio sem abrir a janela na tela"),
                    startupMinimized,
                    on =>
                    {
                        settings.StartWithWindowsMinimized = on;
                        Save();
                        if (WindowsStartup.IsEnabled())
                            WindowsStartup.SetEnabled(true, on);
                        Say(on
                            ? T("Startup mode: hidden in tray.", "Modo de inicialização: escondido na bandeja.")
                            : T("Startup mode: open window on screen.", "Modo de inicialização: abrir janela na tela."));
                    },
                    enabled: startupOn),
                SettingRowView.Press(
                    T("how to sign in", "como entrar na conta"),
                    StrategyNote(settings.Strategy),
                    StrategyLabel(settings.Strategy),
                    () =>
                    {
                        settings.Strategy = settings.Strategy switch
                        {
                            StrategyPreference.PreferSessionSwap => StrategyPreference.AlwaysAutofill,
                            StrategyPreference.AlwaysAutofill => StrategyPreference.SessionSwapOnly,
                            _ => StrategyPreference.PreferSessionSwap,
                        };
                        Save();
                        Render();
                    }),
                SettingRowView.Toggle(
                    T("launch League after sign-in", "abrir o League após entrar"),
                    T("starts the game for you automatically", "abre o jogo automaticamente depois do login"),
                    settings.LaunchGameAfterSignIn,
                    on => { settings.LaunchGameAfterSignIn = on; Save(); }),
                SettingRowView.Toggle(
                    T("close Riot Client after League opens", "fechar Riot Client após abrir o League"),
                    T("closes only the Riot Client window once League is up",
                      "fecha só a janela do Riot Client quando o League abrir"),
                    settings.CloseRiotClientAfterLeagueOpens,
                    on => { settings.CloseRiotClientAfterLeagueOpens = on; Save(); }),
                SettingRowView.Number(
                    T("client wait timeout (sec)", "espera máxima pelo cliente (seg)"),
                    T("raise if the Riot Client starts slowly (10 to 600)",
                      "aumente se o cliente da Riot demorar para abrir (10 a 600)"),
                    settings.LoginWindowTimeoutSeconds, 10, 600,
                    value =>
                    {
                        settings.LoginWindowTimeoutSeconds = value;
                        Save();
                        Say(T($"Client timeout set to {value}s.", $"Espera máxima ajustada para {value}s."));
                    }),
                SettingRowView.Toggle(
                    T("keep League keybinds across accounts", "manter teclas e opções do League"),
                    T("restores your saved hotkeys, HUD and video settings after sign-in",
                      "restaura suas teclas, interface e vídeo salvos ao trocar de conta"),
                    settings.CarryGameSettings,
                    on => { settings.CarryGameSettings = on; Save(); }),
                SettingRowView.DoublePress(
                    T("League settings profile", "perfil de configurações do League"),
                    savedProfile is { } saved
                        ? T("saved " + saved.LocalDateTime.ToString("d MMM yyyy HH:mm") + " — close League before saving",
                            "salvo em " + saved.LocalDateTime.ToString("dd/MM/yyyy HH:mm") + " — feche o League antes de salvar")
                        : T("no profile saved yet — close League before saving",
                            "nenhum perfil salvo — feche o League antes de salvar"),
                    T("save current", "salvar atuais"), SaveGameSettings,
                    T("revert", "restaurar"), RevertGameSettings),
                SettingRowView.Toggle(
                    T("quick swap in background", "troca rápida em segundo plano"),
                    T("signs in from quick swap without bringing Hextech Manager onto your desktop",
                      "ao trocar pelo acesso rápido, faz o login sem abrir a janela na tela"),
                    settings.QuickSwapInBackground,
                    on => { settings.QuickSwapInBackground = on; Save(); }),
                SettingRowView.Toggle(
                    T("hide to tray after sign-in", "fechar para a bandeja após entrar"),
                    T("hides Hextech Manager back to the tray as soon as League signs in",
                      "esconde o Hextech Manager de volta perto do relógio assim que o LoL logar"),
                    settings.HideToTrayAfterSignIn,
                    on =>
                    {
                        settings.HideToTrayAfterSignIn = on;
                        if (on && settings.MinimizeAfterSignIn)
                            settings.MinimizeAfterSignIn = false;
                        Save();
                        Render();
                    }),
                SettingRowView.Toggle(
                    T("minimize after sign-in", "minimizar na barra após entrar"),
                    T("drops to the taskbar once you're in", "vai para a barra de tarefas depois de entrar"),
                    settings.MinimizeAfterSignIn,
                    on =>
                    {
                        settings.MinimizeAfterSignIn = on;
                        if (on && settings.HideToTrayAfterSignIn)
                            settings.HideToTrayAfterSignIn = false;
                        Save();
                        Render();
                    }),
                SettingRowView.Toggle(
                    T("minimize to tray", "minimizar para a bandeja"),
                    T("keeps it out of the taskbar", "mantém o ícone ao lado do relógio"),
                    settings.MinimizeToTray,
                    on => { settings.MinimizeToTray = on; Save(); }),
                SettingRowView.Toggle(
                    T("keep running in background on close", "deixar aberto na bandeja ao fechar"),
                    T("clicking X hides to tray instead of exiting (use tray Exit to quit)",
                      "clicar no X esconde na bandeja em vez de encerrar (use Sair no ícone para fechar)"),
                    settings.CloseToTray,
                    on => { settings.CloseToTray = on; Save(); }),
                SettingRowView.Toggle(
                    T("dark theme", "tema escuro"),
                    T("the accent lifts so it stays readable on dark", "cores ajustadas para leitura no escuro"),
                    settings.UseDarkTheme,
                    on =>
                    {
                        settings.UseDarkTheme = on;
                        Save();
                        var theme = on ? AppTheme.Dark : AppTheme.Light;
                        ThemeSwitcher.Apply(theme);
                        ThemePreference.Write(_services.Paths.Root, theme);
                    }),
                SettingRowView.Press(
                    T("language", "idioma"),
                    T("switch interface between English and Portuguese", "alterna a interface entre inglês e português"),
                    LanguageSwitcher.IsPortuguese ? "PT" : "EN",
                    () =>
                    {
                        var next = LanguageSwitcher.Toggle();
                        settings.Language = LanguagePreference.ToCode(next);
                        Save();
                        LanguagePreference.Write(_services.Paths.Root, next);
                    }),
                SettingRowView.Readout(
                    T("quick swap hotkey", "atalho de troca rápida"),
                    T("raises the flyout from anywhere (Enter or 1–9)", "abre a lista de contas de qualquer tela (Enter ou 1–9)"),
                    "alt + \\"),
                SettingRowView.Toggle(
                    T("hide names while streaming", "ocultar nomes ao transmitir"),
                    T("redacts when capture software runs", "esconde os nomes quando um gravador estiver aberto"),
                    settings.RedactWhileStreaming,
                    on => { settings.RedactWhileStreaming = on; Save(); }),
            ]),

            new(T("STEALTH", "MODO INVISÍVEL"),
            [
                SettingRowView.Toggle(
                    T("stealth login", "modo invisível"),
                    StealthNote(),
                    settings.StealthLogin,
                    on => { settings.StealthLogin = on; Save(); },
                    enabled: LAM.Core.Stealth.StealthEndpoints.Configured,
                    tip: StealthTip()),
                SettingRowView.Press(
                    T("appear as", "aparecer como"),
                    T("what the friends list is told while stealth is on", "como seus amigos veem você no modo invisível"),
                    settings.StealthMode.ToString().ToLowerInvariant(),
                    () =>
                    {
                        settings.StealthMode = settings.StealthMode switch
                        {
                            LAM.Core.Stealth.StealthMode.Offline => LAM.Core.Stealth.StealthMode.Mobile,
                            LAM.Core.Stealth.StealthMode.Mobile => LAM.Core.Stealth.StealthMode.Online,
                            _ => LAM.Core.Stealth.StealthMode.Offline,
                        };
                        Save();
                        Render();
                    }),
                SettingRowView.Toggle(
                    T("lobby chat while hidden", "chat de saguão no modo invisível"),
                    T("keeps champion select and lobby chat working", "mantém o chat do saguão e seleção funcionando"),
                    settings.LobbyChat,
                    on => { settings.LobbyChat = on; Save(); },
                    enabled: LAM.Core.Stealth.StealthEndpoints.Configured),
                StealthCertificateRow(),
            ]),
        };

        // Inline Riot API Key card strings
        ApiSectionTitle.Text = T("RIOT API KEY", "CHAVE DA API RIOT");
        ApiSectionNote.Text = T(
            "Optional. Rank, wallet and collection are read from the League client automatically. A key is only needed to refresh accounts you are NOT currently signed into.",
            "Opcional. Elo, carteira e skins são lidos direto do League ao entrar. A chave só serve para atualizar contas em que você NÃO está logado.");
        SaveKeyButton.Content = T("save", "salvar");
        TestKeyButton.Content = T("test", "testar");
        ClearKeyButton.Content = T("clear", "limpar");

        // Inline Diagnostics card strings
        DiagnosticsTitle.Text = T("DIAGNOSTICS", "DIAGNÓSTICO");
        RecheckButton.Content = T("re-check", "rechecar");
        UpdateDiagnostics();

        Say(health.Count == 0
            ? T("Vault healthy. " + _vault.Document.Live.Count() + " accounts stored.",
                "Cofre saudável. " + _vault.Document.Live.Count() + " contas salvas.")
            : string.Join("   ·   ", health.Take(3).Select(h => h.Title.ToUpperInvariant())));
    }

    private static string StrategyLabel(StrategyPreference strategy) => strategy switch
    {
        StrategyPreference.AlwaysAutofill => T("always type", "sempre digitar"),
        StrategyPreference.SessionSwapOnly => T("session only", "só sessão salva"),
        _ => T("saved session", "sessão salva"),
    };

    private static string StrategyNote(StrategyPreference strategy) => strategy switch
    {
        StrategyPreference.AlwaysAutofill => T(
            "types username and password on every sign-in",
            "digita usuário e senha toda vez que entrar"),
        StrategyPreference.SessionSwapOnly => T(
            "never types — refuses sign-in if the saved session expired",
            "nunca digita — só entra se a sessão salva ainda estiver válida"),
        _ => T(
            "instant sign-in from saved session; types only if Riot expires it",
            "entrada direta pela sessão salva; só digita se a Riot expirar a sessão"),
    };

    // ---- number boxes ------------------------------------------------------

    private void OnNumberBoxLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: SettingRowView row })
            row.CommitNumber();
    }

    private void OnNumberBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (sender is TextBox { DataContext: SettingRowView row } box)
        {
            row.CommitNumber();
            Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

}
