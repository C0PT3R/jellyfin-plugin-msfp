using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Msfp;

namespace Jellyfin.Plugin.Msfp.Federation;

/// <summary>
/// Reads every library a peer offers (where its titles go is the operator's
/// choice of a destination for each, Destinations): the libraries it offers
/// are asked once paired (every minute while it offers none), and again
/// every 30 minutes, and the engine is told to read them all. Reading a
/// library not shown costs its titles' list only, and tells the page what
/// it holds.
/// </summary>
public sealed class WantsKeeper : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(30);

    private readonly EngineHost _host;
    private readonly Viewing.Destinations _destinations;
    private readonly ILogger<WantsKeeper> _log;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _applied = new(StringComparer.Ordinal);

    public WantsKeeper(EngineHost host, Viewing.Destinations destinations, ILogger<WantsKeeper> log)
    {
        _host = host;
        _destinations = destinations;
        _log = log;
    }

    /// <summary>Forgets a peer whose pairing ended.</summary>
    public void Forget(string peer) => _applied.TryRemove(peer, out _);

    /// <summary>Reads every library a peer offers now, in the background (it was just paired).</summary>
    public void Apply(string peer)
    {
        _applied.TryRemove(peer, out _);
        _ = Task.Run(() => ApplyAsync(peer, CancellationToken.None));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                if (_host.Engine is { } engine)
                {
                    foreach (var p in await engine.PeersAsync(stoppingToken).ConfigureAwait(false))
                    {
                        if (p.State == PeerState.Paired && (!_applied.TryGetValue(p.Id, out var at) || DateTimeOffset.UtcNow - at > Every))
                        {
                            await ApplyAsync(p.Id, stoppingToken).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _log.LogWarning(e, "MSFP: the libraries to read couldn't be checked");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private async Task ApplyAsync(string peer, CancellationToken ct)
    {
        // Before the update has made what was read each library's
        // destination (StandIns' first pass), what was read stays.
        if (_host.Engine is not { } engine || !_destinations.Known)
        {
            return;
        }

        _applied[peer] = DateTimeOffset.UtcNow;
        try
        {
            var theirs = await engine.TheirLibrariesAsync(peer, ct).ConfigureAwait(false);
            var all = theirs.Where(l => !l.Gone).Select(l => l.Id).Order(StringComparer.Ordinal).ToList();
            var now = theirs.Where(l => l.Wanted && !l.Gone).Select(l => l.Id).Order(StringComparer.Ordinal).ToList();
            if (all.Count == 0)
            {
                // Nothing offered yet (a pairing just made): asked again
                // in a minute, not in 30.
                _applied.TryRemove(peer, out _);
                return;
            }

            if (!all.SequenceEqual(now))
            {
                await engine.SetWantsAsync(peer, all, ct).ConfigureAwait(false);
            }
        }
        catch (MsfpException e)
        {
            _log.LogInformation("MSFP: the libraries {Peer} offers couldn't be read: {Code}", peer, e.Code);
        }
    }
}
