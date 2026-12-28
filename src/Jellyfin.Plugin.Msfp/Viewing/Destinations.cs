using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Msfp.Protocol;
using Title = Msfp.Title;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// Where one of a paired server's libraries goes on this server, for each
/// kind of title it holds: null while the operator hasn't chosen (its
/// titles wait), empty for not shown, else the ID of the Jellyfin library
/// its titles go into (one of the operator's, or one the plugin made).
/// </summary>
public sealed class LibraryDestination
{
    /// <summary>The paired server.</summary>
    public string Peer { get; set; } = string.Empty;

    /// <summary>Its public ID of the library.</summary>
    public string Library { get; set; } = string.Empty;

    /// <summary>Where its films go: null not chosen, "" not shown, else a library's ID.</summary>
    public string? Films { get; set; }

    /// <summary>Where its series go: null not chosen, "" not shown, else a library's ID.</summary>
    public string? Series { get; set; }
}

/// <summary>How many films and series a paired server's library holds, as read of it.</summary>
public sealed record HeldCounts(int Films, int Series);

/// <summary>
/// The operator's choice of a destination for each paired server's library
/// (one choice per library, wherever the page shows it: the server's window
/// and each group's), kept in the plugin's data folder (destinations.json).
/// No file yet: the update from the version with one library per kind has
/// yet to fill it (StandIns' first pass).
/// </summary>
public sealed class Destinations
{
    private readonly ILogger<Destinations> _log;
    private readonly object _lock = new();
    private List<LibraryDestination>? _all;

    public Destinations(ILogger<Destinations> log)
    {
        _log = log;
    }

    private static string? FilePath => Plugin.Instance is { } p ? Path.Combine(p.DataFolderPath, "destinations.json") : null;

    /// <summary>Whether the choices were ever saved (false before the update fills them).</summary>
    public bool Known => FilePath is { } path && File.Exists(path);

    /// <summary>Every choice made.</summary>
    public IReadOnlyList<LibraryDestination> All()
    {
        lock (_lock)
        {
            return Load().Select(Copy).ToList();
        }
    }

    /// <summary>Where a paired server's library's titles of a kind go: null not chosen, "" not shown, else a library's ID.</summary>
    internal string? Of(string peer, string library, StandIns.Shelf shelf)
    {
        lock (_lock)
        {
            var d = Load().FirstOrDefault(x => x.Peer == peer && x.Library == library);
            return d is null ? null : shelf == StandIns.Shelf.Films ? d.Films : d.Series;
        }
    }

    /// <summary>Sets these choices, each replacing the library's earlier one.</summary>
    public void Set(IEnumerable<LibraryDestination> choices)
    {
        lock (_lock)
        {
            var all = Load();
            foreach (var c in choices)
            {
                if (c.Peer.Length == 0 || c.Library.Length == 0)
                {
                    continue;
                }

                all.RemoveAll(x => x.Peer == c.Peer && x.Library == c.Library);
                all.Add(Copy(c));
            }

            Save(all);
        }
    }

    /// <summary>Forgets a paired server's choices (its pairing ended).</summary>
    public void Forget(string peer)
    {
        lock (_lock)
        {
            var all = Load();
            if (all.RemoveAll(x => x.Peer == peer) > 0)
            {
                Save(all);
            }
        }
    }

    /// <summary>
    /// The titles of each destination library (by its ID), the paired
    /// servers' titles split by where their library goes for their kind: a
    /// film's, its library's films destination; a series' and an episode's,
    /// its series destination; an extra's, its owner's (the library an extra
    /// is listed under may be another than its film's: OMLP listing 3.5).
    /// Titles of a library not shown or not chosen yet go nowhere.
    /// </summary>
    internal static Dictionary<string, List<(string Peer, IEnumerable<Title> Titles)>> Split(
        IEnumerable<(string Peer, IEnumerable<Title> Titles)> peers, Func<string, string, StandIns.Shelf, string?> choice)
    {
        var byDestination = new Dictionary<string, Dictionary<string, List<Title>>>(StringComparer.Ordinal);
        foreach (var (peer, read) in peers)
        {
            var titles = read.ToList();
            var libraries = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var t in titles)
            {
                libraries[t.Key] = t.Libraries?.FirstOrDefault();
            }

            foreach (var t in titles)
            {
                if (ShelfOf(t) is not { } shelf || LibraryOf(t, libraries) is not { Length: > 0 } library
                    || choice(peer, library, shelf) is not { Length: > 0 } destination)
                {
                    continue;
                }

                if (!byDestination.TryGetValue(destination, out var byPeer))
                {
                    byDestination[destination] = byPeer = new Dictionary<string, List<Title>>(StringComparer.Ordinal);
                }

                if (!byPeer.TryGetValue(peer, out var list))
                {
                    byPeer[peer] = list = [];
                }

                list.Add(t);
            }
        }

        return byDestination.ToDictionary(
            d => d.Key,
            d => d.Value.Select(p => (p.Key, (IEnumerable<Title>)p.Value)).ToList(),
            StringComparer.Ordinal);
    }

    /// <summary>What a paired server's libraries hold, by library: its films, and its series (an episode's series counted once).</summary>
    internal static Dictionary<string, HeldCounts> Counts(IEnumerable<Title> titles)
    {
        var films = new Dictionary<string, int>(StringComparer.Ordinal);
        var series = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var t in titles)
        {
            if (t.Libraries?.FirstOrDefault() is not { Length: > 0 } library || !VideoKey.TryParse(t.Key, out var k))
            {
                continue;
            }

            if (k.Kind == "movie")
            {
                films[library] = films.GetValueOrDefault(library) + 1;
            }
            else if (k.Kind is "series" or "episode")
            {
                if (!series.TryGetValue(library, out var set))
                {
                    series[library] = set = new HashSet<string>(StringComparer.Ordinal);
                }

                set.Add(k.Series);
            }
        }

        return films.Keys.Union(series.Keys).ToDictionary(
            l => l,
            l => new HeldCounts(films.GetValueOrDefault(l), series.TryGetValue(l, out var s) ? s.Count : 0),
            StringComparer.Ordinal);
    }

    /// <summary>
    /// Whether a library waits for the operator's choice: it holds a kind of
    /// title with no destination chosen for it.
    /// </summary>
    internal static bool Waits(HeldCounts held, string? films, string? series) =>
        (held.Films > 0 && films is null) || (held.Series > 0 && series is null);

    /// <summary>
    /// The stand-ins of each destination library, in the order given (the
    /// operator's libraries first, by name; then the plugin's). A title
    /// goes into every destination its libraries go into, or only into the
    /// first of them (<paramref name="once"/>). Shown once, what this server
    /// holds anywhere isn't added (<paramref name="all"/>); shown in each,
    /// only what the destination itself holds isn't (<paramref name="heldIn"/>).
    /// In each destination but its first, a title's stand-in is at its path
    /// in that destination (<see cref="Wanted.InPath"/>).
    /// </summary>
    internal static List<(string Destination, Wanted Wanted)> Plan(
        Dictionary<string, List<(string Peer, IEnumerable<Title> Titles)>> routed,
        IReadOnlyList<string> order,
        bool once,
        Held all,
        Func<string, Held> heldIn,
        IReadOnlyDictionary<long, long>? links,
        bool themes)
    {
        var parts = order.Where(routed.ContainsKey)
            .Select(d => (Destination: d, Wanted: Wanted.Of(routed[d], once ? all : heldIn(d), links, themes)))
            .ToList();

        // The first destination of each film and series.
        var first = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (d, w) in parts)
        {
            foreach (var path in Titles(w))
            {
                first.TryAdd(path, d);
            }
        }

        if (!once)
        {
            return parts
                .Select(p => (p.Destination, p.Wanted.Rebased(Titles(p.Wanted).Where(t => first[t] != p.Destination).ToHashSet(StringComparer.Ordinal), p.Destination)))
                .ToList();
        }

        // Once: the stand-ins of every destination's titles together (one
        // per title, with all its holders), each in its title's first
        // destination. A series the destinations alone key otherwise (a
        // tvdb series joined to a tmdb one only by another server's
        // titles) goes into the first holding one of its IDs.
        var whole = Wanted.Of(Union(order.Where(routed.ContainsKey).SelectMany(d => routed[d])), all, links, themes);
        var into = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var path in Titles(whole))
        {
            var d = first.GetValueOrDefault(path) ?? FirstHolding(parts, whole.Series.GetValueOrDefault(path)) ?? parts.FirstOrDefault().Destination;
            if (d is null)
            {
                continue;
            }

            if (!into.TryGetValue(d, out var set))
            {
                into[d] = set = new HashSet<string>(StringComparer.Ordinal);
            }

            set.Add(path);
        }

        return parts.Where(p => into.ContainsKey(p.Destination)).Select(p => (p.Destination, whole.Subset(into[p.Destination]))).ToList();
    }

    // A Wanted's films and its series with an episode.
    private static IEnumerable<string> Titles(Wanted w) =>
        w.Films.Keys.Concat(w.Series.Where(s => s.Value.Episodes.Count > 0).Select(s => s.Key));

    private static string? FirstHolding(List<(string Destination, Wanted Wanted)> parts, WantedSeries? series) =>
        series is null ? null : parts.FirstOrDefault(p => p.Wanted.Series.Values.Any(s =>
            s.Episodes.Count > 0 && ((series.Tmdb > 0 && s.Tmdb == series.Tmdb) || (series.Tvdb > 0 && s.Tvdb == series.Tvdb)))).Destination;

    // Each paired server's titles across destinations, as one list per server.
    private static List<(string Peer, IEnumerable<Title> Titles)> Union(IEnumerable<(string Peer, IEnumerable<Title> Titles)> lists) =>
        lists.GroupBy(l => l.Peer, StringComparer.Ordinal)
            .Select(g => (g.Key, (IEnumerable<Title>)g.SelectMany(l => l.Titles).ToList()))
            .ToList();

    // The library a title goes by: its own; an extra's, its owner's.
    private static string? LibraryOf(Title t, Dictionary<string, string?> libraries) =>
        VideoKey.TryParse(t.Key, out var k) && k.Kind == "extra" && k.Parent is { } parent && libraries.TryGetValue(parent.ToString(), out var owner)
            ? owner : libraries[t.Key];

    // A title's kind as a destination is chosen for it: an extra's, its owner's.
    private static StandIns.Shelf? ShelfOf(Title t)
    {
        if (!VideoKey.TryParse(t.Key, out var k))
        {
            return null;
        }

        var kind = k.Kind == "extra" ? k.Parent?.Kind : k.Kind;
        return kind switch
        {
            "movie" => StandIns.Shelf.Films,
            "series" or "season" or "episode" => StandIns.Shelf.Series,
            _ => null,
        };
    }

    private static LibraryDestination Copy(LibraryDestination d) => new() { Peer = d.Peer, Library = d.Library, Films = d.Films, Series = d.Series };

    private List<LibraryDestination> Load()
    {
        if (_all is not null)
        {
            return _all;
        }

        _all = [];
        if (FilePath is { } path && File.Exists(path))
        {
            try
            {
                _all = JsonSerializer.Deserialize<List<LibraryDestination>>(File.ReadAllBytes(path)) ?? [];
            }
            catch (JsonException e)
            {
                _log.LogWarning(e, "MSFP: destinations.json couldn't be read; every paired server's library waits for a choice");
            }
        }

        return _all;
    }

    private void Save(List<LibraryDestination> all)
    {
        _all = all;
        if (FilePath is not { } path)
        {
            return;
        }

        var sorted = all.OrderBy(x => x.Peer, StringComparer.Ordinal).ThenBy(x => x.Library, StringComparer.Ordinal).ToList();
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(sorted));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
