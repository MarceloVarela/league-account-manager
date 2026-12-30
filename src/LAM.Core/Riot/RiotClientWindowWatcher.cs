using System.Diagnostics;

namespace LAM.Core.Riot;

/// <summary>
/// Watches for the League client window to appear and politely closes the Riot Client UI window
/// so it does not linger in the background.
///
/// Only sends <see cref="Process.CloseMainWindow"/> to the Riot Client shell windows
/// (<c>Riot Client</c> and <c>RiotClientUx</c>). Never kills <c>RiotClientServices</c>, League,
/// or Vanguard.
/// </summary>
public sealed class RiotClientWindowWatcher : IDisposable
{
    private static readonly string[] LeagueWindowProcesses = ["LeagueClientUx"];
    private static readonly string[] RiotWindowProcesses = ["Riot Client", "RiotClientUx"];

    private readonly Func<bool> _isEnabled;
    private readonly Action<string>? _trace;
    private readonly TimeSpan _pollInterval;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private bool _closedForCurrentLeague;

    public RiotClientWindowWatcher(
        Func<bool> isEnabled,
        Action<string>? trace = null,
        TimeSpan? pollInterval = null)
    {
        _isEnabled = isEnabled;
        _trace = trace;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (_isEnabled())
                {
                    await StepAsync(cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    _closedForCurrentLeague = false;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _trace?.Invoke("riot client watcher error: " + ex.Message);
            }

            try
            {
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task StepAsync(CancellationToken cancellationToken)
    {
        var leagueOpen = HasOpenWindow(LeagueWindowProcesses);
        if (!leagueOpen)
        {
            _closedForCurrentLeague = false;
            return;
        }

        if (_closedForCurrentLeague) return;

        if (!HasOpenWindow(RiotWindowProcesses))
        {
            _closedForCurrentLeague = true;
            return;
        }

        // Send a polite close to the Riot Client window, retrying briefly if the UI is still settling.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var sent = CloseOpenWindows(RiotWindowProcesses);
            if (!sent) break;

            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
            if (!HasOpenWindow(RiotWindowProcesses))
            {
                _trace?.Invoke("closed Riot Client window after League opened");
                break;
            }
        }

        _closedForCurrentLeague = true;
    }

    private static bool HasOpenWindow(string[] processNames)
    {
        foreach (var name in processNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            var found = false;
            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited && process.MainWindowHandle != IntPtr.Zero)
                        found = true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                finally
                {
                    process.Dispose();
                }
            }

            if (found) return true;
        }

        return false;
    }

    private static bool CloseOpenWindows(string[] processNames)
    {
        var sentAny = false;

        foreach (var name in processNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            foreach (var process in processes)
            {
                try
                {
                    if (!process.HasExited && process.MainWindowHandle != IntPtr.Zero)
                    {
                        if (process.CloseMainWindow())
                            sentAny = true;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        return sentAny;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
        _cts.Dispose();
    }
}
