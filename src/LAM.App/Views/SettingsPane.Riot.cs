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
    // ---- Riot Client path & API key ----------------------------------------

    private void BrowseRiotClient()
    {
        var owner = Window.GetWindow(this);
        var dialog = new OpenFileDialog
        {
            Title = T("Find RiotClientServices.exe", "Localizar RiotClientServices.exe"),
            Filter = "RiotClientServices.exe|RiotClientServices.exe|Programs (*.exe)|*.exe",
        };

        if (dialog.ShowDialog(owner) != true) return;

        _vault.Settings.RiotClientPathOverride = dialog.FileName;
        Save();
        Render();
        Say(T("Riot Client path saved (applies on next restart).",
              "Caminho do Riot Client salvo (passa a valer ao reabrir o app)."));
    }

    private void ClearRiotClientOverride()
    {
        _vault.Settings.RiotClientPathOverride = null;
        Save();
        Render();
        Say(T("Riot Client path reset to automatic detection.",
              "Caminho do Riot Client voltou para detecção automática."));
    }

    private void OnSaveApiKey(object sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Password.Trim();
        _vault.Settings.RiotApiKey = string.IsNullOrEmpty(key) ? null : new SecretText(key);
        Save();
        KeyTestResult.SetResourceReference(TextBlock.ForegroundProperty, "MutedText");
        KeyTestResult.Text = string.IsNullOrEmpty(key)
            ? T("API key cleared.", "Chave removida.")
            : T("API key saved in the vault.", "Chave salva no cofre.");
    }

    private void OnClearApiKey(object sender, RoutedEventArgs e)
    {
        ApiKeyBox.Password = string.Empty;
        _vault.Settings.RiotApiKey = null;
        Save();
        KeyTestResult.SetResourceReference(TextBlock.ForegroundProperty, "MutedText");
        KeyTestResult.Text = T("API key cleared.", "Chave removida.");
    }

    private async void OnTestApiKey(object sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Password.Trim();

        if (string.IsNullOrEmpty(key))
        {
            KeyTestResult.SetResourceReference(TextBlock.ForegroundProperty, "MutedText");
            KeyTestResult.Text = T("No key entered.", "Nenhuma chave digitada.");
            return;
        }

        TestKeyButton.IsEnabled = false;
        KeyTestResult.SetResourceReference(TextBlock.ForegroundProperty, "MutedText");
        KeyTestResult.Text = T("Checking with Riot…", "Testando com a Riot…");

        try
        {
            using var client = new RiotApiClient(new SecretText(key), http: null, trace: _services.Trace);
            var region = _vault.Document.Accounts.FirstOrDefault()?.Region ?? "BR";
            var result = await client.TestKeyAsync(region, CancellationToken.None);

            KeyTestResult.Text = result.Message;
            KeyTestResult.SetResourceReference(
                TextBlock.ForegroundProperty, result.Ok ? "Ok" : "WarnFg");
        }
        catch (Exception ex)
        {
            KeyTestResult.Text = T("Could not check the key: ", "Não foi possível testar a chave: ") + ex.Message;
            KeyTestResult.SetResourceReference(TextBlock.ForegroundProperty, "WarnFg");
        }
        finally
        {
            TestKeyButton.IsEnabled = true;
        }
    }

    // ---- diagnostics -------------------------------------------------------

    private void OnRefreshDiagnostics(object sender, RoutedEventArgs e) => UpdateDiagnostics();

    private void UpdateDiagnostics()
    {
        var paths = _services.RiotPaths;
        var yaml = _services.Yaml;
        var text = new StringBuilder();

        void Line(string label, string value) => text.AppendLine(label.PadRight(24) + value);

        Line("Riot Client", paths.ClientServicesExe + (paths.ClientExists ? T("  [found]", "  [encontrado]") : T("  [MISSING]", "  [NÃO ENCONTRADO]")));
        Line(T("League install", "Pasta do League"), paths.LeagueInstallDirectory ?? T("(not registered)", "(não registrada)"));
        Line(T("Settings file", "Arquivo de config"), File.Exists(paths.ClientSettingsFile) ? T("found", "encontrado") : T("missing", "ausente"));
        Line(T("Session file", "Arquivo de sessão"), File.Exists(paths.PrivateSettingsFile) ? T("found", "encontrado") : T("missing", "ausente"));

        var session = yaml.ReadPrivateSettings();
        var cookies = RiotYamlService.DescribeCookies(session);
        Line(T("Cookies stored", "Cookies salvos"), cookies.Count == 0 ? T("(none)", "(nenhum)") : string.Join(", ", cookies));
        Line(T("Resumable session", "Sessão reutilizável"), RiotYamlService.ContainsSession(session) ? T("yes", "sim") : T("no", "não"));

        var (region, locale) = yaml.ReadRegionAndLocale();
        Line(T("Client region", "Região do cliente"), (region ?? "?") + " / " + (locale ?? "?"));

        text.AppendLine();
        Line(T("Game running", "Partida aberta"), _services.Processes.IsGameInProgress()
            ? T("YES — sign-in would be refused", "SIM — troca bloqueada para evitar penalidade")
            : T("no", "não"));
        Line(T("Client running", "Cliente aberto"), _services.Processes.IsClientRunning() ? T("yes", "sim") : T("no", "não"));
        Line(T("Never touched", "Nunca tocados"), string.Join(", ", RiotProcessManager.ProtectedProcesses) + "  (Vanguard)");

        text.AppendLine();
        Line(T("Running elevated", "Como administrador"), ElevationInfo.IsElevated ? T("yes", "sim") : T("no", "não"));

        var layers = ElevationInfo.RiotCompatibilityLayers();
        if (layers.Count == 0)
        {
            Line(T("Riot compat flags", "Compatibilidade Riot"), T("(none)", "(nenhuma)"));
        }
        else
        {
            text.AppendLine("  " + T("Riot compatibility flags", "Sinalizadores de compatibilidade Riot"));
            foreach (var layer in layers) text.AppendLine("    " + layer);
        }

        text.AppendLine();
        Line(T("Vault folder", "Pasta do cofre"), Shorten(_services.Paths.Root));
        Line(T("Sign-in log", "Registro de login"), _services.Trace.Path_ is null ? T("(not writable)", "(sem gravação)") : Shorten(_services.Trace.Path_));
        Line(T("Machine-bound", "Vinculado ao PC"), _vault.BindToMachine ? T("yes", "sim") : T("no", "não"));

        DiagnosticsText.Text = text.ToString().TrimEnd();
    }

    // ---- stealth helpers ---------------------------------------------------

    private SettingRowView StealthCertificateRow()
    {
        var info = _services.DescribeStealthCertificate();
        var when = info.NotAfter?.ToString("d MMM yyyy") ?? string.Empty;

        return info.Status switch
        {
            LAM.Core.Stealth.StealthCertificateStatus.Expired => SettingRowView.Readout(
                T("stealth certificate", "certificado invisível"),
                T("renew it, or the friends list can see you online", "renove ou seus amigos vão ver você online"),
                T("EXPIRED ", "EXPIRADO ") + when),
            LAM.Core.Stealth.StealthCertificateStatus.ExpiringSoon => SettingRowView.Readout(
                T("stealth certificate", "certificado invisível"),
                T("renew soon, or appear-offline will stop working", "renove em breve para o modo invisível continuar funcionando"),
                T("expires ", "vence em ") + when),
            LAM.Core.Stealth.StealthCertificateStatus.Valid => SettingRowView.Readout(
                T("stealth certificate", "certificado invisível"),
                T("what appear-offline presents to the League client", "certificado local usado no modo invisível"),
                T("valid to ", "válido até ") + when),
            _ => SettingRowView.Readout(
                T("stealth certificate", "certificado invisível"),
                T("no certificate shipped in this build", "nenhum certificado incluído nesta versão"),
                T("unavailable", "indisponível")),
        };
    }

    private static string StealthNote()
        => LAM.Core.Stealth.StealthEndpoints.Configured
            ? T("your friends list is told you are offline", "seus amigos veem você como desconectado")
            : T("unavailable in this build — no certificate is configured", "indisponível nesta versão — sem certificado");

    private static string StealthTip()
        => LAM.Core.Stealth.StealthEndpoints.Configured
            ? T("Stands between the League client and Riot's chat server on this machine and rewrites your status. It reads no game memory and never touches anti-cheat.",
                "Fica entre o League e o servidor de chat no seu PC para esconder seu status. Não lê memória do jogo nem mexe no Vanguard.")
            : T("This build has no stealth certificate configured.", "Esta versão não possui certificado de modo invisível.");

    private static string Shorten(string path)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.StartsWith(profile, StringComparison.OrdinalIgnoreCase)
            ? "~" + path[profile.Length..]
            : path;
    }
}

public sealed record SettingGroupView(string Title, IReadOnlyList<SettingRowView> Rows);

/// <summary>One row: a toggle, read-only value, single action, double action, or number input.</summary>
public sealed class SettingRowView : INotifyPropertyChanged
{
    private bool _isOn;
    private Action<bool>? _changed;

    private string _numberText = string.Empty;
    private int _numberValue;
    private int _min;
    private int _max;
    private Action<int>? _numberCommitted;

    private SettingRowView(string label, string note) { Label = label; Note = note; }

    public static SettingRowView Toggle(
        string label, string note, bool on, Action<bool> changed,
        bool enabled = true, string? tip = null)
        => new(label, note)
        {
            IsToggle = true,
            _isOn = on,
            _changed = changed,
            IsEnabled = enabled,
            Tip = tip,
        };

    public static SettingRowView Readout(string label, string note, string value)
        => new(label, note) { IsValue = true, Value = value };

    public static SettingRowView Press(
        string label, string note, string actionLabel, Action run,
        bool enabled = true, string? tip = null)
        => new(label, note)
        {
            IsAction = true,
            ActionLabel = actionLabel,
            Action = new Relay(run),
            IsEnabled = enabled,
            Tip = tip,
        };

    public static SettingRowView DoublePress(
        string label, string note,
        string primaryLabel, Action primaryRun,
        string secondaryLabel, Action secondaryRun,
        bool hasSecondary = true, bool secondaryEnabled = true)
        => new(label, note)
        {
            IsDoubleAction = true,
            ActionLabel = primaryLabel,
            Action = new Relay(primaryRun),
            SecondaryActionLabel = secondaryLabel,
            SecondaryAction = new Relay(secondaryRun),
            HasSecondaryAction = hasSecondary,
            SecondaryEnabled = secondaryEnabled,
        };

    public static SettingRowView Number(
        string label, string note, int initialValue, int min, int max, Action<int> committed,
        bool enabled = true)
        => new(label, note)
        {
            IsNumber = true,
            _numberValue = initialValue,
            _numberText = initialValue.ToString(),
            _min = min,
            _max = max,
            _numberCommitted = committed,
            IsEnabled = enabled,
        };

    public string Label { get; }
    public string Note { get; }

    public bool IsToggle { get; private init; }
    public bool IsValue { get; private init; }
    public bool IsAction { get; private init; }
    public bool IsDoubleAction { get; private init; }
    public bool IsNumber { get; private init; }

    public bool IsEnabled { get; private init; } = true;
    public string? Tip { get; private init; }
    public string Value { get; private init; } = string.Empty;

    public string ActionLabel { get; private init; } = string.Empty;
    public ICommand? Action { get; private init; }

    public string SecondaryActionLabel { get; private init; } = string.Empty;
    public ICommand? SecondaryAction { get; private init; }
    public bool HasSecondaryAction { get; private init; }
    public bool SecondaryEnabled { get; private init; } = true;

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value) return;
            _isOn = value;
            _changed?.Invoke(value);
            OnPropertyChanged();
        }
    }

    public string NumberText
    {
        get => _numberText;
        set
        {
            if (_numberText == value) return;
            _numberText = value;
            OnPropertyChanged();
        }
    }

    public void CommitNumber()
    {
        var parsed = int.TryParse(_numberText?.Trim(), out var v)
            ? Math.Clamp(v, _min, _max)
            : _numberValue;

        var changed = parsed != _numberValue;
        _numberValue = parsed;
        NumberText = parsed.ToString();

        if (changed) _numberCommitted?.Invoke(parsed);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private sealed class Relay : ICommand
    {
        private readonly Action _run;
        public Relay(Action run) => _run = run;
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _run();
        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}
