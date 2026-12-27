using System;
using System.Linq;
using System.Windows;

namespace LAM.App.Services;

public enum AppLanguage { English, Portuguese }

/// <summary>
/// Swaps UI language dictionaries at runtime and notifies code-behind views so switching between
/// English and Portuguese takes effect immediately without restarting the app.
/// </summary>
public static class LanguageSwitcher
{
    private const string EnSource = "Languages/En.xaml";
    private const string PtSource = "Languages/Pt.xaml";

    public static AppLanguage Current { get; private set; } = AppLanguage.English;

    public static event Action<AppLanguage>? LanguageChanged;

    public static bool IsPortuguese => Current == AppLanguage.Portuguese;

    public static string T(string en, string pt) => IsPortuguese ? pt : en;

    public static void Apply(AppLanguage language)
    {
        var dictionaries = Application.Current?.Resources.MergedDictionaries;
        if (dictionaries is null)
        {
            Current = language;
            return;
        }

        var wanted = language == AppLanguage.Portuguese ? PtSource : EnSource;

        var existing = dictionaries.FirstOrDefault(d =>
            d.Source is not null &&
            (d.Source.OriginalString.EndsWith("Languages/En.xaml", StringComparison.OrdinalIgnoreCase) ||
             d.Source.OriginalString.EndsWith("Languages/Pt.xaml", StringComparison.OrdinalIgnoreCase)));

        if (existing?.Source?.OriginalString.EndsWith(wanted, StringComparison.OrdinalIgnoreCase) == true
            && Current == language)
        {
            return;
        }

        var replacement = new ResourceDictionary
        {
            Source = new Uri(wanted, UriKind.Relative),
        };

        if (existing is not null)
        {
            var index = dictionaries.IndexOf(existing);
            dictionaries.RemoveAt(index);
            dictionaries.Insert(index, replacement);
        }
        else
        {
            dictionaries.Add(replacement);
        }

        Current = language;
        LanguageChanged?.Invoke(language);
    }

    public static AppLanguage Toggle()
    {
        var next = Current == AppLanguage.English ? AppLanguage.Portuguese : AppLanguage.English;
        Apply(next);
        return next;
    }
}
