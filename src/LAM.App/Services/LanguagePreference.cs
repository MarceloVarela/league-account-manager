using System;
using System.IO;

namespace LAM.App.Services;

/// <summary>
/// Remembers the chosen UI language outside the vault so the lock screen opens in the user's
/// preferred language before anything is decrypted. Mirrors <c>AppSettings.Language</c>.
/// </summary>
public static class LanguagePreference
{
    private const string FileName = "language";

    public static AppLanguage Read(string vaultRoot)
    {
        try
        {
            var path = Path.Combine(vaultRoot, FileName);
            if (!File.Exists(path)) return AppLanguage.English;

            return FromCode(File.ReadAllText(path).Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return AppLanguage.English;
        }
    }

    public static void Write(string vaultRoot, AppLanguage language)
    {
        try
        {
            Directory.CreateDirectory(vaultRoot);
            File.WriteAllText(Path.Combine(vaultRoot, FileName), ToCode(language));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static AppLanguage FromCode(string? code)
        => string.Equals(code, "pt", StringComparison.OrdinalIgnoreCase)
            ? AppLanguage.Portuguese
            : AppLanguage.English;

    public static string ToCode(AppLanguage language)
        => language == AppLanguage.Portuguese ? "pt" : "en";
}
