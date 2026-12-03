using System.Net;

namespace LAM.Core.Riot;

/// <summary>
/// Starts League through the Riot Client's own loopback API, so launching does not depend on finding
/// and clicking a Play button whose label changes with the client's display language — which is what
/// broke launching on a Portuguese ("Jogar") client.
///
/// Best-effort by design: when the Riot Client cannot be reached, or the route is not available on
/// this client version, the caller falls back to clicking Play. The POST targets the <b>Riot Client</b>
/// (via <see cref="RiotPaths.RiotClientLockfile"/>), not the League client — League does not exist yet
/// at the moment Play would be pressed. This mirrors how <see cref="LcuIdentityProbe"/> already reads
/// the Riot Client's region through the same lockfile and <see cref="RiotLocalApiClient"/>.
/// </summary>
public sealed class RiotClientLauncher
{
    /// <summary>The Riot Client product-launch route; POSTing it starts League on the live patchline.</summary>
    public const string LaunchRoute = "/product-launcher/v1/products/league_of_legends/patchlines/live";

    private readonly RiotPaths _paths;

    public RiotClientLauncher(RiotPaths paths) => _paths = paths;

    /// <summary>
    /// Asks the Riot Client to launch League. Returns the HTTP status of the POST, or null when the
    /// Riot Client lockfile is absent or the client could not be reached.
    /// </summary>
    public async Task<HttpStatusCode?> TryLaunchLeagueAsync(CancellationToken cancellationToken)
    {
        var lockfile = Lockfile.Read(_paths.RiotClientLockfile);
        if (lockfile is null) return null;

        using var client = new RiotLocalApiClient(lockfile);
        return await client.TryPostAsync(LaunchRoute, content: null, cancellationToken);
    }
}
