using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace LAM.App.Services;

/// <summary>
/// Copies a secret to the clipboard so that it does not outlive its use.
/// </summary>
public static class SecretClipboard
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(45);

    /// <summary>Documented format names Windows honours to keep an entry out of history and the cloud.</summary>
    private const string ExcludeFromHistory = "ExcludeClipboardContentFromMonitorProcessing";
    private const string CanIncludeInHistory = "CanIncludeInClipboardHistory";
    private const string CanUploadToCloud = "CanUploadToCloudClipboard";

    private static readonly object Gate = new();
    private static CancellationTokenSource? _pendingClear;
    private static string? _activeSecret;

    /// <summary>
    /// Puts a secret on the clipboard, excluded from history and cloud sync, and clears it after a delay.
    /// </summary>
    public static bool CopySecret(string secret, TimeSpan? lifetime = null)
    {
        if (!TrySetSecret(secret)) return false;

        CancellationToken token;
        lock (Gate)
        {
            _pendingClear?.Cancel();
            _pendingClear?.Dispose();
            _pendingClear = new CancellationTokenSource();
            _activeSecret = secret;
            token = _pendingClear.Token;
        }

        var window = lifetime ?? DefaultLifetime;
        _ = ClearAfterAsync(secret, window, token);

        return true;
    }

    /// <summary>
    /// Immediately clears the clipboard if it still holds the last secret copied by this app.
    /// Called when the vault locks or the app exits so secrets never linger.
    /// </summary>
    public static void ClearNow()
    {
        string? secret;
        lock (Gate)
        {
            _pendingClear?.Cancel();
            _pendingClear?.Dispose();
            _pendingClear = null;
            secret = _activeSecret;
            _activeSecret = null;
        }

        if (secret is null) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        try
        {
            if (dispatcher.CheckAccess()) ClearIfMatches(secret);
            else dispatcher.Invoke(() => ClearIfMatches(secret));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
                                       or InvalidOperationException
                                       or TaskCanceledException)
        {
            // Best effort during lock or shutdown.
        }
    }

    private static bool TrySetSecret(string secret)
    {
        try
        {
            // Windows expects 4-byte DWORDs (0 = false, 1 = true) for clipboard history/cloud flags.
            using var excludeFlag = new MemoryStream(BitConverter.GetBytes(1));
            using var disableHistory = new MemoryStream(BitConverter.GetBytes(0));
            using var disableCloud = new MemoryStream(BitConverter.GetBytes(0));

            var data = new DataObject();
            data.SetText(secret);
            data.SetData(ExcludeFromHistory, excludeFlag, autoConvert: false);
            data.SetData(CanIncludeInHistory, disableHistory, autoConvert: false);
            data.SetData(CanUploadToCloud, disableCloud, autoConvert: false);

            Clipboard.SetDataObject(data, copy: true);
            return true;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task ClearAfterAsync(string secret, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(lifetime, cancellationToken);
        }
        catch (TaskCanceledException)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;

        try
        {
            await dispatcher.InvokeAsync(() => ClearIfMatches(secret));
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException
                                       or InvalidOperationException
                                       or TaskCanceledException)
        {
            // A clipboard we cannot read is one we should not clear.
        }
        finally
        {
            lock (Gate)
            {
                if (_activeSecret == secret) _activeSecret = null;
            }
        }
    }

    private static void ClearIfMatches(string secret)
    {
        if (!Clipboard.ContainsText()) return;
        if (Clipboard.GetText() != secret) return;

        Clipboard.Clear();
    }
}
