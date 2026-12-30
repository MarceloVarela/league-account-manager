using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace LAM.Core.Vault;

/// <summary>
/// Optional passwordless startup for the current Windows user profile.
///
/// Stores a DPAPI-protected copy of the vault key in <c>autounlock.bin</c> so the app can open
/// straight into the accounts grid without prompting for the master password. The vault itself
/// stays fully encrypted with AES-256-GCM and the master password always continues to work.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AutoUnlock
{
    private readonly VaultPaths _paths;

    public AutoUnlock(VaultPaths paths) => _paths = paths;

    public bool IsEnabled => File.Exists(_paths.AutoUnlockFile);

    public void Enable(UnlockedVault vault)
    {
        var sealedKey = vault.UseKey(key => DpapiProtector.Protect(key.Span));
        _paths.EnsureCreated();
        File.WriteAllBytes(_paths.AutoUnlockFile, sealedKey);
    }

    public void Disable()
    {
        try
        {
            if (File.Exists(_paths.AutoUnlockFile))
                File.Delete(_paths.AutoUnlockFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Releases the vault key if passwordless unlock is enabled for this Windows user.
    /// Returns null on any mismatch or error so the caller falls back cleanly to the lock screen.
    /// </summary>
    public SecretBuffer? TryUnlockKey()
    {
        if (!IsEnabled) return null;

        try
        {
            var blob = File.ReadAllBytes(_paths.AutoUnlockFile);
            if (blob.Length == 0) return null;

            var plain = DpapiProtector.Unprotect(blob);
            return new SecretBuffer(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
