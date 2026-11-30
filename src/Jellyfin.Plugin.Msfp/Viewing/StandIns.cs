using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Msfp.Federation;
using Jellyfin.Plugin.Msfp.Identification;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Msfp;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// The paired servers' titles in this server's Jellyfin (DESIGN-NOTES,
/// "Step 4"), among the owner's own: a stand-in for each film and episode
/// read of a paired server that this server doesn't hold itself. A film or a
/// series nobody here holds goes into the library the owner chose for its
/// kind (the first films or series library by default; <see
/// cref="Placement"/>); an episode of a series the owner holds goes into the
/// owner's series, under the owner's season of its number when it has a
/// folder or holds one of the owner's episodes, else under a season the
/// plugin makes, with no file, so that Jellyfin writes nothing beside the
/// owner's files for it. Only a server with no library of a kind gets one of
/// the plugin's own for it, "Films from paired servers" or "Series from
/// paired servers"; an earlier version's two are emptied into the owner's
/// libraries and removed. A stand-in has no
/// file: an msfp:// path from its key (Jellyfin takes it for a remote item,
/// which clients offer to play), marked as a shortcut with no target (no
/// task of Jellyfin's reads it), one source per copy of the holder with the
/// best copy, each with its streams as Jellyfin's reading of the file would
/// give them (StandInStreams), the
/// copy's length, size, chapters and skip markers, the day this server
/// first saw the title (FirstSeen), and Jellyfin's own metadata from its
/// TMDB or TheTVDB ID; a local title the owner's name, year and image,
/// never looked up elsewhere.
///
/// Kept in step 30 seconds after a reading of a peer's catalog, a pairing's
/// end or a change of the libraries settles, and every hour. A stand-in
/// goes when no paired server lists it any more, when this server holds
/// the title itself, or when its servers haven't been heard from for 7 days
/// (back at their next reading). Federation off removes the stand-ins; the
/// plugin's own libraries, where there are any, stay.
/// </summary>
public sealed class StandIns : IHostedService, IDisposable
{
    /// <summary>How long a paired server unheard of keeps its titles here.</summary>
    public static readonly TimeSpan Unheard = TimeSpan.FromDays(7);

    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan Every = TimeSpan.FromHours(1);

    private readonly ILibraryManager _library;
    private readonly IMediaStreamRepository _streams;
    private readonly IProviderManager _providers;
    private readonly IFileSystem _fs;
    private readonly ILocalizationManager _localization;
    private readonly IServerConfigurationManager _server;
    private readonly EngineHost _host;
    private readonly Identifier _identifier;
    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly MediaBrowser.Controller.Chapters.IChapterManager _chapters;
    private readonly MediaBrowser.Controller.MediaSegments.IMediaSegmentManager _segments;
    private readonly PeerPreviews _previews;
    private readonly ILibraryMonitor _monitor;
    private readonly Microsoft.EntityFrameworkCore.IDbContextFactory<Jellyfin.Database.Implementations.JellyfinDbContext> _db;
    private readonly Trusted _trust;
    private readonly ILogger<StandIns> _log;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _running = new(1, 1);
    private int _again;
    private SeasonImages? _seasonImages;
    private Timer? _settle;
    private Timer? _every;

    public StandIns(
        ILibraryManager library,
        IMediaStreamRepository streams,
        IProviderManager providers,
        IFileSystem fs,
        ILocalizationManager localization,
        IServerConfigurationManager server,
        EngineHost host,
        Identifier identifier,
        IUserDataManager userData,
        IUserManager users,
        MediaBrowser.Controller.Chapters.IChapterManager chapters,
        MediaBrowser.Controller.MediaSegments.IMediaSegmentManager segments,
        PeerPreviews previews,
        ILibraryMonitor monitor,
        Microsoft.EntityFrameworkCore.IDbContextFactory<Jellyfin.Database.Implementations.JellyfinDbContext> db,
        Trusted trust,
        ILogger<StandIns> log)
    {
        _trust = trust;
        _db = db;
        _previews = previews;
        _monitor = monitor;
        _chapters = chapters;
        _segments = segments;
        _library = library;
        _streams = streams;
        _providers = providers;
        _fs = fs;
        _localization = localization;
        _server = server;
        _host = host;
        _identifier = identifier;
        _userData = userData;
        _users = users;
        _log = log;
    }

    /// <summary>The two libraries, films then series.</summary>
    internal enum Shelf
    {
        Films,
        Series,
    }

    private volatile Wanted? _wanted;

    // At the last pass: each stand-in's holders, and the paired servers
    // trusted for users with a parental limit (Kids).
    private volatile Trust? _trustNow;

    /// <summary>
    /// A film's or an episode's copies, by its stand-in's path, as the last
    /// pass found them: the paired servers holding it, best copy first; null
    /// when none.
    /// </summary>
    internal Playable? CopyOf(string path) => CopyOf(_wanted, path);

    internal static Playable? CopyOf(Wanted? w, string path) =>
        w is not null && w.ByPath.TryGetValue(path, out var p) ? p : null;

    /// <summary>
    /// <see cref="CopyOf"/> for a playback: the copies are taken from the
    /// catalogs as stored, as a pass takes them, when the last pass is
    /// behind: before the first one since Jellyfin started (2 minutes, or a
    /// catalog read), and when a server it found has stopped being paired
    /// (the next pass comes 30 seconds after; a server paired since may
    /// hold the title).
    /// </summary>
    internal async Task<Playable?> CopyOfAsync(string path, CancellationToken ct)
    {
        if (_host.Engine is not { } engine)
        {
            return CopyOf(path);
        }

        var cached = CopyOf(path);
        if (cached is not null)
        {
            var paired = (await engine.PeersAsync(ct).ConfigureAwait(false))
                .Where(p => p.State == PeerState.Paired).Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            if (Fresh(cached, paired))
            {
                return cached;
            }
        }

        var wanted = Wanted.Of(await LivePeersAsync(engine, ct).ConfigureAwait(false), Held(), Links(), Themes);
        lock (_lock)
        {
            _wanted ??= wanted;
        }

        return CopyOf(wanted, path);
    }

    /// <summary>The skip markers of a stand-in's best copy, as Jellyfin's segments (the provider's answer, <see cref="PairedSegments"/>).</summary>
    internal IReadOnlyList<MediaBrowser.Model.MediaSegments.MediaSegmentDto> SegmentsOf(Guid itemId) =>
        _library.GetItemById(itemId) is { Path: { } path } && CopyOf(path)?.Chosen is { } h
            ? PairedSegments.Wanted(StandInStreams.Segments(h.Best)).Select(m => new MediaBrowser.Model.MediaSegments.MediaSegmentDto
            {
                ItemId = itemId,
                Type = m.Type,
                StartTicks = m.StartTicks,
                EndTicks = m.EndTicks,
            }).ToList()
            : [];

    /// <summary>Whether the operator lets paired servers' theme songs and videos in (off by default).</summary>
    internal static bool Themes => Plugin.Instance?.Configuration.PeersThemes == true;

    /// <summary>Whether every server a copy names is still paired.</summary>
    internal static bool Fresh(Playable copy, IReadOnlySet<string> paired) => copy.Holders.All(h => paired.Contains(h.Peer));

    /// <summary>What the page shows: where the titles go and how many there are.</summary>
    public StandInStatus Status { get; private set; } = new();

    /// <summary>The folder a library's stand-ins are under (with a README: Jellyfin gives an empty folder no item).</summary>
    internal static string FolderOf(string dataFolder, Shelf shelf) =>
        Path.Combine(dataFolder, "paired", shelf == Shelf.Films ? "films" : "series");

    /// <summary>Whether a Jellyfin library is one of the plugin's two, by its folders.</summary>
    public static bool IsOurs(VirtualFolderInfo folder) =>
        Plugin.Instance is { } p && (folder.Locations ?? []).Any(l =>
            SamePath(l, FolderOf(p.DataFolderPath, Shelf.Films)) || SamePath(l, FolderOf(p.DataFolderPath, Shelf.Series)));

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded += Changed;
        _library.ItemRemoved += Changed;
        _library.ItemUpdated += Updated;
        _host.Events += Event;
        _identifier.Identities.Changed += IdentitiesChanged;
        _trust.Changed += TrustChanged;
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += SettingsSaved;
        }

        _every = new Timer(_ => Run(), null, TimeSpan.FromMinutes(2), Every);

        // Stand-ins an earlier version made in its channel, which is gone:
        // out of it at once, before a scan or a channel refresh of Jellyfin's
        // deletes the items of a channel no longer installed.
        _ = Task.Run(() =>
        {
            try
            {
                MoveOutOfChannel();
            }
            catch (Exception e)
            {
                _log.LogError(e, "MSFP: taking the paired servers' titles out of the old channel failed (the next pass does it)");
            }
        });
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded -= Changed;
        _library.ItemRemoved -= Changed;
        _library.ItemUpdated -= Updated;
        _host.Events -= Event;
        _identifier.Identities.Changed -= IdentitiesChanged;
        _trust.Changed -= TrustChanged;
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= SettingsSaved;
        }

        _every?.Change(Timeout.Infinite, Timeout.Infinite);
        _settle?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _every?.Dispose();
        _settle?.Dispose();
        _running.Dispose();
    }

    /// <summary>Keeps the stand-ins in step soon: once things settle.</summary>
    public void Soon()
    {
        lock (_lock)
        {
            _settle ??= new Timer(_ => Run(), null, Timeout.Infinite, Timeout.Infinite);
            _settle.Change(Settle, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// The owner's libraries a kind can go into, for the page: films
    /// libraries or series libraries, the plugin's own left out, by name
    /// (the default is the first Jellyfin has made, Placement.Choose).
    /// </summary>
    internal IReadOnlyList<Placement.LibraryInfo> LibrariesFor(Shelf shelf)
    {
        var kind = shelf == Shelf.Films ? CollectionTypeOptions.movies : CollectionTypeOptions.tvshows;
        return Placement.Mine(_library.GetVirtualFolders().Select(Info), kind);
    }

    /// <summary>
    /// What each paired server provides here, for the owner (decision 4):
    /// the films and series the last pass placed, each under every server
    /// holding a copy of it, a series with how many of its episodes that
    /// server holds and whether they went into the owner's own series.
    /// Names as Jellyfin's metadata gives them (a local title's, its
    /// owner's).
    /// </summary>
    internal async Task<IReadOnlyList<PeerTitles>> TitlesAsync(CancellationToken ct)
    {
        if (_wanted is not { } wanted || _host.Engine is not { } engine)
        {
            return [];
        }

        var names = (await engine.PeersAsync(ct).ConfigureAwait(false)).ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        var owned = OwnedSeries();
        var byPeer = new Dictionary<string, PeerTitles>(StringComparer.Ordinal);
        PeerTitles Of(string peer)
        {
            if (!byPeer.TryGetValue(peer, out var t))
            {
                byPeer[peer] = t = new PeerTitles { Id = peer, Name = names.GetValueOrDefault(peer) ?? peer };
            }

            return t;
        }

        foreach (var f in wanted.Films.Values)
        {
            var item = _library.GetItemById(_library.GetNewItemId(f.Path, typeof(Movie)));
            var title = new PairedTitle
            {
                Name = item is { Name.Length: > 0 } && !Unnamed(item) ? item.Name : f.Local?.Name ?? "TMDB " + Wanted.Number(f.Tmdb),
                Year = item?.ProductionYear ?? (f.Local?.Year is > 0 and var y ? y : null),
            };
            foreach (var peer in f.Copy.Holders.Select(h => h.Peer).Distinct())
            {
                Of(peer).Films.Add(title);
            }
        }

        foreach (var w in wanted.Series.Values.Where(s => s.Episodes.Count > 0))
        {
            var own = w.Local is null ? Placement.SeriesFor(w.Tmdb, w.Tvdb, owned) : null;
            var item = own ?? _library.GetItemById(_library.GetNewItemId(w.Path, typeof(Series)));
            var name = item is { Name.Length: > 0 } && !Unnamed(item) ? item.Name : w.Local?.Name ?? (w.Tmdb > 0 ? "TMDB " + Wanted.Number(w.Tmdb) : "TheTVDB " + Wanted.Number(w.Tvdb));
            foreach (var g in w.Episodes.Values.SelectMany(e => e.Copy.Holders.Select(h => h.Peer).Distinct()).GroupBy(p => p, StringComparer.Ordinal))
            {
                Of(g.Key).Series.Add(new PairedTitle { Name = name, Year = item?.ProductionYear, Episodes = g.Count(), Yours = own is not null });
            }
        }

        var list = byPeer.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var p in list)
        {
            p.Films.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
            p.Series.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));
        }

        return list;
    }

    /// <summary>Makes a library again that its owner removed, then keeps it in step.</summary>
    internal async Task MakeAgainAsync(CancellationToken ct)
    {
        var made = Made();
        made.Films = made.Series = false;
        SaveMade(made);
        await KeepAsync(ct).ConfigureAwait(false);
    }

    // This server's own titles changed: what it holds may have.
    private void Changed(object? sender, ItemChangeEventArgs e)
    {
        if (!PairedSources.IsStandIn(e.Item) && e.Item is Movie or Series or Episode)
        {
            Soon();
        }
    }

    private void IdentitiesChanged(object? sender, EventArgs e) => Soon();

    private void TrustChanged(object? sender, EventArgs e) => Soon();

    // A season of the plugin's in the owner's series, its images just
    // saved: Jellyfin saves a season with no folder's images into its
    // series' folder when the library saves artwork into media folders
    // (ImageSaver, "season is virtual under a physical series"), the
    // plugin's season too, over a file of that name that was there (an
    // artwork tool's). Such an image is moved at once into the season's
    // own metadata folder, where Jellyfin keeps an image of what has no
    // folder, and the owner's file put back from the plugin's copy of it
    // (SeasonImages), so that nothing of Jellyfin's stays beside the
    // owner's files for a season they don't hold. Only an image save, of
    // a file written within 15 seconds; one that couldn't be moved is moved
    // at the next pass.
    private void Updated(object? sender, ItemChangeEventArgs e)
    {
        Rerate(e.Item);
        if (!e.UpdateReason.HasFlag(ItemUpdateType.ImageUpdate)
            || e.Item is not Season season || !PairedSources.IsStandIn(season) || season.Series is not { IsFileProtocol: true, Path: { Length: > 0 } seriesFolder } series)
        {
            return;
        }

        if (MoveSeasonImages(season, seriesFolder, justWritten: true) > 0)
        {
            // Saved again once Jellyfin's own save of it is done.
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    await _library.UpdateItemAsync(season, season.GetParent() ?? series, ItemUpdateType.ImageUpdate, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "MSFP: a paired server's season couldn't be saved with its images moved");
                }
            });
        }
    }

    // A stand-in just saved by Jellyfin (its metadata came, with or without
    // a rating; a full replace of its metadata emptied its custom rating):
    // marked again for users with a parental limit, by the last pass's
    // holders and trust; a series or a season changed, a pass soon for
    // what is under it. Its own save comes back here and changes nothing.
    private void Rerate(BaseItem item)
    {
        if (_trustNow is not { } now || !PairedSources.IsStandIn(item))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (await RateAsync(item, now, CancellationToken.None).ConfigureAwait(false) && item is Folder)
                {
                    Soon();
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "MSFP: a paired server's title couldn't be shown or hidden again for users with a parental limit (the next pass does it)");
            }
        });
    }

    // The plugin's copies of the owner's season images (SeasonImages).
    private SeasonImages? Copies() =>
        _seasonImages ??= Plugin.Instance is { } p ? new SeasonImages(Path.Combine(p.DataFolderPath, "paired", "season-images")) : null;

    // The images of a plugin's season that Jellyfin saved in its series'
    // folder, moved into the season's metadata folder (a free name there,
    // a stale one of another format removed), the owner's file of that
    // name put back. Just written: as Jellyfin saves the item (within 15
    // seconds); else every one there (a pass: one a move missed). The
    // count moved.
    private int MoveSeasonImages(Season season, string seriesFolder, bool justWritten)
    {
        var moved = 0;
        try
        {
            var now = DateTime.UtcNow;
            var dir = season.GetInternalMetadataPath();
            var referenced = season.ImageInfos.Where(i => i.IsLocalFile).Select(i => i.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var image in season.ImageInfos.Where(i => i.IsLocalFile).ToList())
            {
                if (!File.Exists(image.Path)
                    || !(justWritten
                        ? Placement.WrittenBeside(image.Path, seriesFolder, season.IndexNumber, File.GetLastWriteTimeUtc(image.Path), now)
                        : Placement.SeasonImageBeside(image.Path, seriesFolder, season.IndexNumber)))
                {
                    continue;
                }

                Directory.CreateDirectory(dir);
                var from = image.Path;
                var to = Path.Combine(dir, Placement.FreeInternalName(image.Type, Path.GetExtension(from), n => referenced.Contains(Path.Combine(dir, n))));
                _monitor.ReportFileSystemChangeBeginning(from);
                try
                {
                    File.Move(from, to, true);
                    try
                    {
                        if (Copies()?.Restore(from) == true)
                        {
                            _log.LogInformation("MSFP: {Path}, the owner's, put back after Jellyfin wrote over it for a season of a paired server", from);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _log.LogWarning(ex, "MSFP: the owner's {Path} couldn't be put back (its copy is kept in the plugin's data folder, paired/season-images)", from);
                    }
                }
                finally
                {
                    _monitor.ReportFileSystemChangeComplete(from, false);
                }

                _log.LogInformation("MSFP: {Path}, saved by Jellyfin for a season of a paired server, moved out of the series' folder", from);
                referenced.Remove(from);
                referenced.Add(to);
                image.Path = to;
                image.DateModified = File.GetLastWriteTimeUtc(to);
                foreach (var stale in Placement.Stale(Directory.EnumerateFiles(dir), to, referenced).ToList())
                {
                    File.Delete(stale);
                }

                moved++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "MSFP: an image Jellyfin saved for a paired server's season couldn't be moved out of {Folder} (the next pass tries again)", seriesFolder);
        }

        return moved;
    }

    // At a pass, a plugin's season in the owner's series with a folder:
    // an image a move missed moved now, and the owner's own images of that
    // season copied (before Jellyfin's first save of the season's images,
    // or a "replace all images" of the series, writes over them).
    private async Task KeepSeasonImagesAsync(Season season, Series series, int number, CancellationToken ct)
    {
        if (series is not { IsFileProtocol: true, Path: { Length: > 0 } folder })
        {
            return;
        }

        if (MoveSeasonImages(season, folder, justWritten: false) > 0)
        {
            await _library.UpdateItemAsync(season, series, ItemUpdateType.ImageUpdate, ct).ConfigureAwait(false);
        }

        try
        {
            var jellyfins = season.ImageInfos.Where(i => i.IsLocalFile).Select(i => i.Path).ToHashSet(StringComparer.Ordinal);
            Copies()?.Keep(folder, number, jellyfins, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "MSFP: the owner's season images in {Folder} couldn't be copied", folder);
        }
    }

    // The settings saved: themes may have been let in or out.
    private void SettingsSaved(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e) => Soon();

    private void Event(MsfpEvent e)
    {
        if (e is CatalogReadEnded { Error: null } or PeerEnded or PeerGone or PeerSuspended or PeerResumed)
        {
            Soon();
        }
    }

    private void Run()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await KeepAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _log.LogError(e, "MSFP: keeping the paired servers' titles failed");
            }
        });
    }

    /// <summary>One pass: the libraries made, the stand-ins as the catalogs and this server's titles say.</summary>
    internal async Task KeepAsync(CancellationToken ct)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return;
        }

        if (!await _running.WaitAsync(0, ct).ConfigureAwait(false))
        {
            // A pass is running: another at its end (a library chosen
            // meanwhile, made again, a catalog read).
            Interlocked.Exchange(ref _again, 1);
            return;
        }

        try
        {
            List<(string Peer, IEnumerable<Title> Titles)> peers;
            var trusted = new HashSet<string>(StringComparer.Ordinal);
            if (_host.Engine is { } engine)
            {
                peers = await LivePeersAsync(engine, ct).ConfigureAwait(false);
                trusted = _trust.Of(await engine.PeersAsync(ct).ConfigureAwait(false));
            }
            else if (_host.Problem.Length > 0)
            {
                // Federation off: the libraries empty, kept.
                peers = [];
            }
            else
            {
                // Opening again (the settings were saved): the next pass.
                return;
            }

            var wanted = Wanted.Of(peers, Held(), Links(), Themes);
            _wanted = wanted;
            var films = TargetOf(plugin, Shelf.Films);
            var series = TargetOf(plugin, Shelf.Series);
            var counts = new StandInStatus
            {
                Films = films.Status,
                Series = series.Status,
                FilmsName = films.Name,
                SeriesName = series.Name,
                FilmsOurs = films.Ours,
                SeriesOurs = series.Ours,
            };

            // "Recently added": when this server first saw each title.
            var seenFile = FirstSeen.PathIn(plugin.DataFolderPath);
            var seen = FirstSeen.Load(seenFile);
            if (!seen.Existed)
            {
                var before = Existing([BaseItemKind.Movie, BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode]).Values.ToList();
                foreach (var item in before)
                {
                    seen.Seed(item.Path!, item.DateCreated);
                }

                // An update: the paired servers were read before.
                if (before.Count > 0)
                {
                    seen.Read(peers.Select(p => p.Peer));
                }
            }

            var pass = new Pass(seen, DateTime.UtcNow);
            if (films.Folder is { } ff)
            {
                counts.FilmCount = await KeepFilmsAsync(ff, wanted, pass, ct).ConfigureAwait(false);
            }

            if (series.Folder is { } sf)
            {
                (counts.SeriesCount, counts.EpisodeCount) = await KeepSeriesAsync(sf, wanted, pass, ct).ConfigureAwait(false);
            }

            counts.ExtraCount = await KeepExtrasAsync(wanted, ct).ConfigureAwait(false);
            var trust = new Trust(wanted.Holders(), trusted);
            _trustNow = trust;
            await KeepRatingsAsync(trust, ct).ConfigureAwait(false);
            await RemoveOldLibrariesAsync(plugin, films, series).ConfigureAwait(false);

            // Only once their titles are dated: a first reading's count as old.
            seen.Read(peers.Where(p => p.Titles.Any()).Select(p => p.Peer));
            seen.Prune(pass.Now);
            seen.Save(seenFile);
            counts.Kept = DateTimeOffset.UtcNow;
            Status = counts;
        }
        finally
        {
            _running.Release();
            if (Interlocked.Exchange(ref _again, 0) == 1)
            {
                Run();
            }
        }
    }

    // A pass's clock and records of when titles were first seen.
    private sealed record Pass(FirstSeen Seen, DateTime Now);

    // Each stand-in's holders by its path, and the trusted servers: whether a trusted one holds a stand-in.
    private sealed record Trust(Dictionary<string, HashSet<string>> Holders, HashSet<string> Trusted)
    {
        public bool Holds(string? path) => path is not null && Holders.TryGetValue(path, out var peers) && peers.Overlaps(Trusted);
    }

    // The paired servers heard from within 7 days, each with the titles read of it.
    private async Task<List<(string Peer, IEnumerable<Title> Titles)>> LivePeersAsync(MsfpEngine engine, CancellationToken ct)
    {
        var store = _host.Store;
        var peers = new List<(string, IEnumerable<Title>)>();
        if (store is null)
        {
            return peers;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var p in await engine.PeersAsync(ct).ConfigureAwait(false))
        {
            if (p.State != PeerState.Paired || now - (p.Seen ?? p.Paired ?? p.Created) > Unheard)
            {
                continue;
            }

            var titles = new List<Title>();
            var after = string.Empty;
            while (true)
            {
                var page = await store.ReadAsync(tx => tx.PeerTitlesAsync(p.Id, after, 5000), ct).ConfigureAwait(false);
                titles.AddRange(page);
                if (page.Count < 5000)
                {
                    break;
                }

                after = page[^1].Key;
            }

            peers.Add((p.Id, titles));
        }

        return peers;
    }

    // What this server holds itself, by TMDB and TheTVDB: the plugin's
    // identity of a title where there is one (the libraries offered),
    // Jellyfin's IDs otherwise; a series' episodes by TMDB's or TheTVDB's ID
    // where known (the identity's map, Jellyfin's IDs), by their numbers
    // otherwise.
    private Held Held()
    {
        var held = new Held();
        var identities = _identifier.Identities;
        var seriesIds = new Dictionary<Guid, (long Tmdb, long Tvdb, TitleIdentity? Identity)>();
        foreach (var item in _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
            Recursive = true,
            IsVirtualItem = false,
        }))
        {
            if (PairedSources.IsStandIn(item))
            {
                continue;
            }

            var identity = identities.Of(item.Id);
            var tmdb = identity?.Taken ?? Catalog.JellyfinCatalogSource.TmdbId(item.GetProviderId(MetadataProvider.Tmdb)) ?? 0;
            if (item is Movie)
            {
                if (tmdb > 0)
                {
                    held.Films.Add(tmdb);
                }

                continue;
            }

            var tvdb = Catalog.JellyfinCatalogSource.TmdbId(item.GetProviderId(MetadataProvider.Tvdb)) ?? 0;
            if (tmdb > 0 || tvdb > 0)
            {
                seriesIds[item.Id] = (tmdb, tvdb, identity);
            }
        }

        foreach (var item in _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false,
        }))
        {
            if (item is not Episode e || PairedSources.IsStandIn(e) || !seriesIds.TryGetValue(e.SeriesId, out var s)
                || e.ParentIndexNumber is not { } season || e.IndexNumber is not { } first)
            {
                continue;
            }

            var sides = new List<HeldSeries>();
            if (s.Tmdb > 0)
            {
                sides.Add(held.SeriesOf(s.Tmdb));
            }

            if (s.Tvdb > 0)
            {
                sides.Add(held.TvdbSeriesOf(s.Tvdb));
            }

            var tvdbEpisode = Catalog.JellyfinCatalogSource.TmdbId(e.GetProviderId(MetadataProvider.Tvdb));
            var tmdbEpisode = Catalog.JellyfinCatalogSource.TmdbId(e.GetProviderId(MetadataProvider.Tmdb));
            var last = e.IndexNumberEnd is { } end && end > first && end - first < 16 ? end : first;
            foreach (var hs in sides)
            {
                if (tvdbEpisode is { } tv)
                {
                    hs.TvdbEpisodeIds.Add(tv);
                }

                if (tmdbEpisode is { } tm && last == first)
                {
                    hs.EpisodeIds.Add(tm);
                }

                for (var n = first; n <= last; n++)
                {
                    if (s.Identity?.Episodes.TryGetValue(TitleIdentity.EpisodeKey(season, n), out var mapped) == true)
                    {
                        hs.EpisodeIds.Add(mapped.EpisodeId);
                    }
                    else
                    {
                        hs.Numbers.Add((season, n));
                    }
                }
            }
        }

        return held;
    }

    // The TMDB↔TheTVDB links of the series here, the owner's (their
    // identity's TMDB title, as Held() takes it, else Jellyfin's) and the
    // stand-ins' (Jellyfin's metadata): a series another paired server keys
    // under tvdb is the same show (MSFP video section 4.3), also once the
    // stand-in series of a show the owner holds is gone.
    private Dictionary<long, long> Links()
    {
        var identities = _identifier.Identities;
        var pairs = new List<(long, long)>();
        foreach (var item in _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Series], Recursive = true }))
        {
            var standIn = PairedSources.IsStandIn(item);
            var tmdb = (standIn ? null : identities.Of(item.Id)?.Taken) ?? Catalog.JellyfinCatalogSource.TmdbId(item.GetProviderId(MetadataProvider.Tmdb)) ?? 0;
            var tvdb = Catalog.JellyfinCatalogSource.TmdbId(item.GetProviderId(MetadataProvider.Tvdb)) ?? 0;
            pairs.Add((tmdb, tvdb));
        }

        return Placement.Links(pairs);
    }

    // Where a kind's titles held by no one here go: a library's first
    // folder, how it is ("ready", "making" until its first scan,
    // "removed"), its name, whether it is one of the plugin's.
    private sealed record Target(Folder? Folder, string Status, string Name, bool Ours);

    /// <summary>A Jellyfin library as <see cref="Placement"/> sees it.</summary>
    internal static Placement.LibraryInfo Info(VirtualFolderInfo f) => new(f.ItemId ?? string.Empty, f.Name ?? string.Empty, f.CollectionType, IsOurs(f));

    /// <summary>The library the owner chose for a kind (empty: the first), as the configuration says.</summary>
    internal static string ChosenFor(Plugin plugin, Shelf shelf) =>
        (shelf == Shelf.Films ? plugin.Configuration.PeersFilmsLibrary : plugin.Configuration.PeersSeriesLibrary) ?? string.Empty;

    // The owner's library for a kind (their choice, else the first of that
    // kind Jellyfin has made: one whose folders are all empty never is), at
    // its first folder; one of the plugin's own only when this server has
    // none of that kind.
    private Target TargetOf(Plugin plugin, Shelf shelf)
    {
        var folders = _library.GetVirtualFolders();
        var kind = shelf == Shelf.Films ? CollectionTypeOptions.movies : CollectionTypeOptions.tvshows;
        Folder? FirstFolder(VirtualFolderInfo library) =>
            (library.Locations ?? []).Select(l => _library.FindByPath(l, true)).OfType<Folder>().FirstOrDefault();
        bool Ready(Placement.LibraryInfo l) => folders.FirstOrDefault(f => f.ItemId == l.Id) is { } f && FirstFolder(f) is not null;
        if (Placement.Choose(folders.Select(Info), kind, ChosenFor(plugin, shelf), Ready) is { } pick
            && folders.FirstOrDefault(f => f.ItemId == pick.Id) is { } library)
        {
            var folder = FirstFolder(library);
            return new Target(folder, folder is null ? "making" : "ready", library.Name ?? string.Empty, false);
        }

        var (f, status, name) = Library(plugin, shelf);
        return new Target(f, status, name, true);
    }

    // The plugin's own library of a kind, once the owner has one of that
    // kind and none of the paired servers' titles is left in it (they moved
    // at this pass): removed, as an update from 0.11 does once. Made again
    // only if the owner's libraries of that kind all go.
    private async Task RemoveOldLibrariesAsync(Plugin plugin, Target films, Target series)
    {
        var removals = new List<(Shelf Shelf, Target Target, string Dir, VirtualFolderInfo Old)>();
        foreach (var (shelf, target) in new[] { (Shelf.Films, films), (Shelf.Series, series) })
        {
            var dir = FolderOf(plugin.DataFolderPath, shelf);
            if (target.Ours || _library.GetVirtualFolders().FirstOrDefault(f => (f.Locations ?? []).Any(l => SamePath(l, dir))) is not { } old)
            {
                continue;
            }

            // The owner's own folder added to it (another location), or a
            // file of theirs in it: the library is theirs too, kept.
            if ((old.Locations ?? []).Any(l => !SamePath(l, dir)))
            {
                continue;
            }

            var under = _library.FindByPath(dir, true) is Folder folder
                ? _library.GetItemList(new InternalItemsQuery { AncestorIds = [folder.Id], Recursive = true })
                : [];
            if (under.Any(PairedSources.IsStandIn) || under.Any(i => i.IsFileProtocol && !string.IsNullOrEmpty(i.Path)))
            {
                continue;
            }

            removals.Add((shelf, target, dir, old));
        }

        // Jellyfin's refresh after the last only: two at once both redraw
        // the libraries' collage, and one fails on the other's file.
        for (var i = 0; i < removals.Count; i++)
        {
            var (shelf, target, dir, old) = removals[i];

            // Not "made" first: a restart in between then leaves a library
            // removed at the next pass, never one taken for removed by its
            // owner.
            var made = Made();
            if (shelf == Shelf.Films)
            {
                made.Films = false;
            }
            else
            {
                made.Series = false;
            }

            SaveMade(made);
            _log.LogInformation("MSFP: library {Name} removed, the paired servers' titles being in {Target} now", old.Name, target.Name);
            await _library.RemoveVirtualFolder(old.Name, i == removals.Count - 1).ConfigureAwait(false);
            try
            {
                Directory.Delete(dir, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Its README only: left.
            }
        }
    }

    // A library of the plugin's, when this server has none of that kind:
    // found by its folder, made when it never was; one its owner removed
    // isn't made again (the page offers to).
    private (Folder? Folder, string Status, string Name) Library(Plugin plugin, Shelf shelf)
    {
        var dir = FolderOf(plugin.DataFolderPath, shelf);
        Directory.CreateDirectory(dir);
        var readme = Path.Combine(dir, "README.txt");
        if (!File.Exists(readme))
        {
            File.WriteAllText(readme, "Titles from the servers this one is paired with (MSFP Federation plugin). Kept by the plugin: nothing to put here.\n");
        }

        var existing = _library.GetVirtualFolders().FirstOrDefault(f => (f.Locations ?? []).Any(l => SamePath(l, dir)));
        var made = Made();
        if (existing is null)
        {
            if (shelf == Shelf.Films ? made.Films : made.Series)
            {
                return (null, "removed", string.Empty);
            }

            var name = Names.Of(shelf, _server.Configuration.UICulture);
            var options = new LibraryOptions
            {
                PathInfos = [new MediaPathInfo(dir)],
                EnableRealtimeMonitor = false,
                EnableTrickplayImageExtraction = false,
                ExtractTrickplayImagesDuringLibraryScan = false,
                EnableChapterImageExtraction = false,
                ExtractChapterImagesDuringLibraryScan = false,
                SaveLocalMetadata = false,
                PreferredMetadataLanguage = _server.Configuration.PreferredMetadataLanguage,
                MetadataCountryCode = _server.Configuration.MetadataCountryCode,
            };
            _library.AddVirtualFolder(name, shelf == Shelf.Films ? CollectionTypeOptions.movies : CollectionTypeOptions.tvshows, options, true).GetAwaiter().GetResult();
            if (shelf == Shelf.Films)
            {
                made.Films = true;
            }
            else
            {
                made.Series = true;
            }

            SaveMade(made);
            _log.LogInformation("MSFP: library {Name} made for the paired servers' titles", name);
            return (null, "making", name);
        }

        // Its folder's item comes with the library's first scan.
        return _library.FindByPath(dir, true) is Folder folder ? (folder, "ready", existing.Name ?? string.Empty) : (null, "making", existing.Name ?? string.Empty);
    }

    private async Task<int> KeepFilmsAsync(Folder library, Wanted wanted, Pass pass, CancellationToken ct)
    {
        var existing = Existing([BaseItemKind.Movie]);
        var created = new List<Guid>();
        foreach (var f in wanted.Films.Values)
        {
            var path = f.Path;
            var date = pass.Seen.Of(path, f.Copy.Holders.Select(h => h.Peer), pass.Now);
            if (!existing.Remove(path, out var item))
            {
                var movie = new Movie { Id = _library.GetNewItemId(path, typeof(Movie)), Path = path };
                Prepare(movie, library.Id, date);
                if (f.Local is null)
                {
                    movie.SetProviderId(MetadataProvider.Tmdb, Wanted.Number(f.Tmdb));
                }

                movie.PresentationUniqueKey = movie.CreatePresentationUniqueKey();
                _library.CreateItem(movie, library);
                await movie.ReattachUserDataAsync(ct).ConfigureAwait(false);
                if (f.Local is null)
                {
                    created.Add(movie.Id);
                }

                item = movie;
            }
            else
            {
                // In another library (an earlier version's, the one chosen
                // before, one removed): moved, as it is.
                if (item.ParentId != library.Id)
                {
                    await MoveAsync(item, library, ct).ConfigureAwait(false);
                }

                if ((await OutOfChannelAsync(item, library, ct).ConfigureAwait(false) || Unnamed(item)) && f.Local is null)
                {
                    // Its metadata never came (TMDB unreachable, the old
                    // channel, which had Jellyfin give it none): asked again.
                    created.Add(item.Id);
                }
            }

            await DescribeAsync(item, library, f.Copy, date, f.Local, ct).ConfigureAwait(false);
        }

        await RemoveAsync(existing.Values, ct).ConfigureAwait(false);
        Refresh(created);
        return wanted.Films.Count;
    }

    private async Task<(int Series, int Episodes)> KeepSeriesAsync(Folder library, Wanted wanted, Pass pass, CancellationToken ct)
    {
        var existing = Existing([BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Episode]);
        var owned = OwnedSeries();
        var created = new List<Guid>();

        // The owner's series Jellyfin is to make a season in, or to drop one
        // of its own from, at its next refresh of the series.
        var refresh = new HashSet<Guid>();
        var episodes = 0;
        try
        {
            foreach (var w in wanted.Series.Values)
            {
                if (w.Episodes.Count == 0)
                {
                    continue;
                }

                // The owner's series of that show, when there is one: the
                // episodes go into it. A stand-in series of the same show (an
                // earlier version's, or from before the owner held it) is left
                // in `existing`, removed at the end once its seasons and
                // episodes are out of it.
                var own = w.Local is null ? Placement.SeriesFor(w.Tmdb, w.Tvdb, owned) : null;
                var series = own ?? await KeepStandInSeriesAsync(library, w, existing, pass, created, ct).ConfigureAwait(false);
                List<Placement.SeasonInfo> ownSeasons = own is null ? [] : SeasonsOf(own);
                HashSet<int> held = own is null ? [] : HeldSeasons(own);

                var places = new Dictionary<int, (BaseItem Parent, Season? Season)>();
                foreach (var (path, e) in w.Episodes)
                {
                    if (!places.TryGetValue(e.Season, out var place))
                    {
                        place = await PlaceAsync(series, own is not null, w, e.Season, ownSeasons, held, existing, pass, created, refresh, ct).ConfigureAwait(false);
                        places[e.Season] = place;
                    }

                    var (parent, season) = place;
                    var seasonId = season?.Id ?? Guid.Empty;
                    var date = pass.Seen.Of(path, e.Copy.Holders.Select(h => h.Peer), pass.Now);
                    existing.Remove(path, out var item);
                    if (item is Episode renumbered && (renumbered.ParentIndexNumber != e.Season || renumbered.IndexNumber != e.Episode))
                    {
                        // Moved (TMDB's place, another numbering): made again at its new place, its user data kept.
                        Remove([renumbered]);
                        item = null;
                    }

                    if (item is not Episode episode)
                    {
                        episode = new Episode
                        {
                            Id = _library.GetNewItemId(path, typeof(Episode)),
                            Path = path,
                            IndexNumber = e.Episode,
                            ParentIndexNumber = e.Season,
                            SeasonId = seasonId,
                            SeasonName = season?.Name,
                            SeriesId = series.Id,
                            SeriesName = series.Name,
                        };
                        Prepare(episode, parent.Id, date);
                        SetIds(episode, e.Ids);
                        Keys(episode, series);
                        _library.CreateItem(episode, parent);
                        await episode.ReattachUserDataAsync(ct).ConfigureAwait(false);
                        if (w.Local is null)
                        {
                            created.Add(episode.Id);
                        }
                    }
                    else
                    {
                        // Out of the old channel; its metadata asked again when
                        // it never came (the channel had Jellyfin give it none).
                        var unread = MoveOut(episode);
                        if ((unread || Unnamed(episode)) && w.Local is null)
                        {
                            created.Add(episode.Id);
                        }

                        if (episode.ParentId != parent.Id || episode.SeriesId != series.Id || episode.SeasonId != seasonId)
                        {
                            // Elsewhere (an earlier version's library, the
                            // plugin's series of a show the owner now holds,
                            // another season): moved, as it is.
                            episode.SeriesId = series.Id;
                            episode.SeriesName = series.Name;
                            episode.SeasonId = seasonId;
                            episode.SeasonName = season?.Name;
                            Keys(episode, series);
                            await MoveAsync(episode, parent, ct).ConfigureAwait(false);
                        }
                        else if (Keys(episode, series) | unread)
                        {
                            await _library.UpdateItemAsync(episode, parent, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
                        }
                    }

                    var local = w.Local is null ? null : w.Local with { Name = EpisodeName(e), Year = 0, Image = false };
                    await DescribeAsync(episode, parent, e.Copy, date, local, ct).ConfigureAwait(false);
                    episodes++;
                }
            }

            // Episodes first, then their seasons and series; a folder's children
            // read again (those moved out of it stay).
            var gone = existing.Values.OrderBy(i => i is Episode ? 0 : i is Season ? 1 : 2).ToList();
            foreach (var folder in gone.OfType<Folder>().ToList())
            {
                folder.Children = null;
                if (!await ReleaseAsync(folder, gone, refresh, ct).ConfigureAwait(false))
                {
                    gone.Remove(folder);
                }
            }

            await RemoveAsync(gone, ct).ConfigureAwait(false);
        }
        finally
        {
            // Whatever stopped the pass: what it made gets its metadata, and
            // the owner's series their seasons (an episode let go of the
            // plugin's season gets its own).
            Refresh(created);
            foreach (var id in refresh)
            {
                _providers.QueueRefresh(id, new MetadataRefreshOptions(new DirectoryService(_fs)), RefreshPriority.Normal);
            }
        }

        return (wanted.Series.Values.Count(s => s.Episodes.Count > 0), episodes);
    }

    // Before a stand-in series or season goes: Jellyfin deletes with an item
    // everything that has it among its ancestors, and an episode's include
    // its season (Episode.GetAncestorIds). An episode file of the owner's
    // that Jellyfin put in the plugin's season (a flat series' new file, by
    // its number) is let go of it first, its season left for Jellyfin's
    // next refresh of the series to give. The season's number is taken off
    // it before (saved, under a name Jellyfin matches nothing by): Jellyfin
    // finds an episode's season by its number (an episode's refresh, the
    // series' season pass), and would put the episode back in it before it
    // goes. What Jellyfin made there with no file (TheTVDB plugin's missing
    // episodes and their seasons) goes with it, made again by that refresh.
    // Any other file of the owner's under it, or one of the paired servers'
    // still wanted: the folder stays this pass, as it was. True when it can
    // go (Remove checks again just before).
    private async Task<bool> ReleaseAsync(Folder folder, List<BaseItem> gone, HashSet<Guid> refresh, CancellationToken ct)
    {
        var going = gone.Select(i => i.Id).ToHashSet();
        var keep = false;
        var release = new List<(Episode Episode, BaseItem Parent)>();
        foreach (var under in _library.GetItemList(new InternalItemsQuery { AncestorIds = [folder.Id], Recursive = true }))
        {
            if (going.Contains(under.Id))
            {
                continue;
            }

            var series = under is IHasSeries h ? h.SeriesId : Guid.Empty;
            if (under.IsFileProtocol)
            {
                if (_library.GetItemById(under.Id) is Episode { } episode
                    && episode.SeasonId == folder.Id && episode.ParentId != folder.Id && episode.GetParent() is { } parent)
                {
                    release.Add((episode, parent));
                    continue;
                }
            }
            else if (!PairedSources.IsStandIn(under))
            {
                // Jellyfin's own, with no file: made again by its refresh
                // of the owner's series (none when the series goes too).
                if (series != Guid.Empty && series != folder.Id)
                {
                    refresh.Add(series);
                }

                continue;
            }

            _log.LogWarning("MSFP: {Folder} kept for now: {Path} is still under it", folder.Path, under.Path ?? under.Name);
            keep = true;
        }

        if (keep)
        {
            return false;
        }

        if (release.Count > 0 && folder is Season season && season.IndexNumber is not null)
        {
            season.IndexNumber = null;
            season.Name = Released;
            await _library.UpdateItemAsync(season, season.GetParent() ?? folder, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }

        foreach (var (episode, parent) in release)
        {
            _log.LogInformation("MSFP: {Path} let go of a paired server's season, Jellyfin's to come", episode.Path);
            episode.SeasonId = Guid.Empty;
            episode.SeasonName = null;
            await _library.UpdateItemAsync(episode, parent, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
            refresh.Add(episode.SeriesId);
        }

        return true;
    }

    /// <summary>The name of a plugin's season about to go, its number taken off (one no season of Jellyfin's has).</summary>
    internal const string Released = "msfp-released";

    // Whether an item of the owner's (a file's, not a paired server's) is
    // under a stand-in folder now, just before it is deleted: Jellyfin's
    // delete would take it along (its ancestors).
    private bool OwnersUnder(Folder folder) =>
        _library.GetItemList(new InternalItemsQuery { AncestorIds = [folder.Id], Recursive = true })
            .Any(i => i.IsFileProtocol && !string.IsNullOrEmpty(i.Path) && !PairedSources.IsStandIn(i));

    // A series nobody here holds: the plugin's own stand-in, in the library
    // its kind goes into (moved there when it is elsewhere), its IDs, a
    // local title's description, its day.
    private async Task<Series> KeepStandInSeriesAsync(Folder library, WantedSeries w, Dictionary<string, BaseItem> existing, Pass pass, List<Guid> created, CancellationToken ct)
    {
        var holders = w.Episodes.Values.SelectMany(e => e.Copy.Holders.Select(h => h.Peer)).Distinct().ToList();
        var seriesDate = pass.Seen.Of(w.Path, holders, pass.Now);
        if (!existing.Remove(w.Path, out var seriesItem) || seriesItem is not Series series)
        {
            series = new Series { Id = _library.GetNewItemId(w.Path, typeof(Series)), Path = w.Path };
            Prepare(series, library.Id, seriesDate);
            SetIds(series, w);
            series.PresentationUniqueKey = series.CreatePresentationUniqueKey();
            _library.CreateItem(series, library);

            // Made again (its library removed, the old libraries' items
            // deleted by a scan): its users' favourites back.
            await series.ReattachUserDataAsync(ct).ConfigureAwait(false);
            if (w.Local is null)
            {
                created.Add(series.Id);
            }
        }
        else
        {
            // Elsewhere, or moved by a pass cut off before its seasons and
            // episodes were saved again (they'd stay in the old library):
            // moved, its children saved.
            if (series.ParentId != library.Id || ChildrenBehind(series, library))
            {
                await MoveAsync(series, library, ct).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(series.Name) && w.Local is null)
            {
                created.Add(series.Id);
            }
        }

        await OutOfChannelAsync(series, library, ct).ConfigureAwait(false);
        await KeepIdsAsync(series, library, w, ct).ConfigureAwait(false);
        await DescribeLocalAsync(series, library, w.Local, ct).ConfigureAwait(false);
        await DateAsync(series, library, seriesDate, ct).ConfigureAwait(false);
        return series;
    }

    // Where a season's paired episodes go (Placement.SeasonFor): in the
    // owner's series, under the owner's season (the series itself when that
    // season has no folder, as Jellyfin keeps a flat series' episodes), or
    // under the series with Jellyfin's season to come; else under the
    // plugin's own season of that number, made or moved here.
    private async Task<(BaseItem Parent, Season? Season)> PlaceAsync(Series series, bool owners, WantedSeries w, int number, List<Placement.SeasonInfo> ownSeasons, HashSet<int> held, Dictionary<string, BaseItem> existing, Pass pass, List<Guid> created, HashSet<Guid> refresh, CancellationToken ct)
    {
        if (owners)
        {
            var (way, id) = Placement.SeasonFor(number, ownSeasons, held);
            if (way == Placement.SeasonWay.Owner && _library.GetItemById(id) is Season own)
            {
                return (own.IsFileProtocol ? own : series, own);
            }

            if (way != Placement.SeasonWay.Plugin)
            {
                // The owner holds an episode of it and Jellyfin has no
                // season for it yet (the plugin's own, if there was one,
                // goes at the end of this pass): its refresh makes it.
                refresh.Add(series.Id);
                return (series, null);
            }

            if (ownSeasons.Any(s => !s.StandIn && s.Number == number))
            {
                // A season of Jellyfin's with none of the owner's episodes
                // left: its next refresh drops it, the plugin's having the
                // number.
                refresh.Add(series.Id);
            }
        }

        var season = await KeepSeasonAsync(series, w, number, existing, pass, created, ct).ConfigureAwait(false);
        return (season, season);
    }

    // The plugin's season of a series: made when it isn't there, moved when
    // it is under another series (the plugin's own of a show the owner now
    // holds), named as Jellyfin names its own, dated.
    private async Task<Season> KeepSeasonAsync(Series series, WantedSeries w, int number, Dictionary<string, BaseItem> existing, Pass pass, List<Guid> created, CancellationToken ct)
    {
        var seasonPath = Wanted.SeasonPath(w.Path, number);
        var inSeason = w.Episodes.Values.Where(x => x.Season == number).SelectMany(x => x.Copy.Holders.Select(h => h.Peer)).Distinct().ToList();
        var seasonDate = pass.Seen.Of(seasonPath, inSeason, pass.Now);
        if (!existing.Remove(seasonPath, out var seasonItem) || seasonItem is not Season s)
        {
            s = new Season
            {
                Id = _library.GetNewItemId(seasonPath, typeof(Season)),
                Path = seasonPath,
                IndexNumber = number,
                SeriesId = series.Id,
                SeriesName = series.Name,
            };
            Prepare(s, series.Id, seasonDate);

            // Named as Jellyfin names its own (else by its path's end, "s1").
            s.Name = SeasonName(number);
            if (w.Local is not null)
            {
                s.IsLocked = true;
            }

            Keys(s, series);

            // The owner's own images of that season, copied before
            // Jellyfin's first save of the season's writes over them.
            await KeepSeasonImagesAsync(s, series, number, ct).ConfigureAwait(false);
            _library.CreateItem(s, series);
            await s.ReattachUserDataAsync(ct).ConfigureAwait(false);
            if (w.Local is null)
            {
                created.Add(s.Id);
            }
        }
        else
        {
            // Its number taken off at a pass that let an episode go of it
            // (ReleaseAsync), and wanted again: as it was.
            var renumbered = s.IndexNumber != number;
            if (renumbered)
            {
                s.IndexNumber = number;
                s.Name = SeasonName(number);
            }

            if (s.ParentId != series.Id || s.SeriesId != series.Id)
            {
                s.SeriesId = series.Id;
                s.SeriesName = series.Name;
                Keys(s, series);
                await MoveAsync(s, series, ct).ConfigureAwait(false);
            }
            else if ((s.Name != SeasonName(number) && s.Name == Path.GetFileName(seasonPath)) | Keys(s, series) | renumbered)
            {
                if (s.Name == Path.GetFileName(seasonPath))
                {
                    s.Name = SeasonName(number);
                }

                await _library.UpdateItemAsync(s, series, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
            }

            await KeepSeasonImagesAsync(s, series, number, ct).ConfigureAwait(false);
        }

        await OutOfChannelAsync(s, series, ct).ConfigureAwait(false);
        await DateAsync(s, series, seasonDate, ct).ConfigureAwait(false);
        return s;
    }

    // Whether some of a stand-in folder's children aren't under the folder
    // it is in, as their saved ancestors say (a move cut off before they
    // were saved again): users with that library alone wouldn't see them.
    private bool ChildrenBehind(Folder item, Folder parent)
    {
        var children = _library.GetItemList(new InternalItemsQuery { AncestorIds = [item.Id], Recursive = true });
        if (children.Count == 0)
        {
            return false;
        }

        var placed = _library.GetItemList(new InternalItemsQuery { AncestorIds = [parent.Id], ItemIds = children.Select(c => c.Id).ToArray(), Recursive = true }).Count;
        return placed < children.Count;
    }

    // A stand-in under another parent than it should be: moved, as it is
    // (its ID, user data, sources, previews, extras). Jellyfin works out a
    // saved item's ancestors, not its children's: a moved series' or
    // season's children are saved again after it, parents first, else they
    // stay in the library it left (spike, S14).
    private async Task MoveAsync(BaseItem item, BaseItem parent, CancellationToken ct)
    {
        item.ParentId = parent.Id;
        await _library.UpdateItemAsync(item, parent, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        if (item is Folder folder)
        {
            folder.Children = null;
            foreach (var child in folder.GetRecursiveChildren().OrderBy(c => c is Season ? 0 : 1))
            {
                await _library.UpdateItemAsync(child, child.GetParent() ?? folder, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
            }
        }
    }

    // The owner's series (none of the plugin's), with the IDs a paired
    // server's series is matched by (the plugin's identity's TMDB title, as
    // Held() takes it, else Jellyfin's) and how many of the owner's
    // episodes each holds.
    private List<(Series Series, long Tmdb, long Tvdb, int Episodes)> OwnedSeries()
    {
        var counts = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false,
        }).Where(i => !PairedSources.IsStandIn(i)).OfType<Episode>().GroupBy(e => e.SeriesId).ToDictionary(g => g.Key, g => g.Count());
        var identities = _identifier.Identities;
        var owned = new List<(Series, long, long, int)>();
        foreach (var item in _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Series],
            Recursive = true,
            IsVirtualItem = false,
        }))
        {
            if (item is not Series s || PairedSources.IsStandIn(s))
            {
                continue;
            }

            var tmdb = identities.Of(s.Id)?.Taken ?? Catalog.JellyfinCatalogSource.TmdbId(s.GetProviderId(MetadataProvider.Tmdb)) ?? 0;
            var tvdb = Catalog.JellyfinCatalogSource.TmdbId(s.GetProviderId(MetadataProvider.Tvdb)) ?? 0;
            if (tmdb > 0 || tvdb > 0)
            {
                owned.Add((s, tmdb, tvdb, counts.GetValueOrDefault(s.Id)));
            }
        }

        return owned;
    }

    // An owner's series' seasons, the plugin's included.
    private List<Placement.SeasonInfo> SeasonsOf(Series series) =>
        _library.GetItemList(new InternalItemsQuery { ParentId = series.Id, IncludeItemTypes = [BaseItemKind.Season] })
            .OfType<Season>()
            .Select(s => new Placement.SeasonInfo(s.Id, s.IndexNumber, s.IsFileProtocol, PairedSources.IsStandIn(s)))
            .ToList();

    // The seasons the owner holds an episode of in their series.
    private HashSet<int> HeldSeasons(Series series) =>
        _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            Recursive = true,
            IsVirtualItem = false,
            AncestorIds = [series.Id],
        }).OfType<Episode>().Where(e => !PairedSources.IsStandIn(e) && e.ParentIndexNumber is not null)
            .Select(e => e.ParentIndexNumber!.Value).ToHashSet();

    // The extras: Jellyfin's extras of the stand-ins they belong to (their
    // OwnerId, their type), shortcuts with no target like a film,
    // described from their copies like one; named by their type and number,
    // never looked up elsewhere. Those no longer wanted (their owner gone,
    // themes turned off) removed.
    private async Task<int> KeepExtrasAsync(Wanted wanted, CancellationToken ct)
    {
        var existing = new Dictionary<string, BaseItem>(StringComparer.Ordinal);
        foreach (var item in _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Video, BaseItemKind.Audio, BaseItemKind.Trailer],
            HasOwnerId = true,
        }))
        {
            if (PairedSources.IsStandIn(item))
            {
                existing.TryAdd(item.Path!, item);
            }
        }

        var kept = 0;
        var language = _server.Configuration.UICulture;
        foreach (var x in wanted.Extras.Values)
        {
            if (OwnerOf(x) is not { } owner)
            {
                continue;
            }

            var type = ExtraNames.TypeOf(x.Type);
            var name = ExtraNames.Of(x.Type, x.Number, language);
            var audio = x.Type == "themesong";
            if (!existing.Remove(x.Path, out var item) || (item is MediaBrowser.Controller.Entities.Audio.Audio) != audio)
            {
                if (item is not null)
                {
                    Remove([item]);
                }

                BaseItem made = audio
                    ? new MediaBrowser.Controller.Entities.Audio.Audio { Id = _library.GetNewItemId(x.Path, typeof(MediaBrowser.Controller.Entities.Audio.Audio)) }
                    : new Video { Id = _library.GetNewItemId(x.Path, typeof(Video)) };
                made.Path = x.Path;
                made.OwnerId = owner.Id;
                made.ExtraType = type;
                made.Name = name;
                made.IsLocked = true;
                Unread(made);
                made.DateCreated = owner.DateCreated;
                made.DateModified = DateTime.UtcNow;
                Kids.Mark(made, shown: false);

                // Its own: Jellyfin's lists for a user group items by it, and
                // extras without one came as one (spike 0e's empty special features).
                made.PresentationUniqueKey = made.CreatePresentationUniqueKey();
                _library.CreateItem(made, null);
                item = made;
            }
            else if (MoveOut(item) | item.OwnerId != owner.Id || item.ExtraType != type || item.Name != name || !item.IsLocked || string.IsNullOrEmpty(item.PresentationUniqueKey))
            {
                item.PresentationUniqueKey = item.CreatePresentationUniqueKey();
                item.OwnerId = owner.Id;
                item.ExtraType = type;
                item.Name = name;
                item.IsLocked = true;
                await _library.UpdateItemAsync(item, owner, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
            }

            await DescribeAsync(item, owner, x.Copy, owner.DateCreated, null, ct).ConfigureAwait(false);
            kept++;
        }

        Remove(existing.Values);
        return kept;
    }

    // Users with a parental limit (Kids): every stand-in marked hidden from
    // them or not, by its holders' trust and its rating; series first, then
    // seasons, then what plays, as an episode's stored score follows its
    // series' and season's. One no longer wanted is hidden.
    private async Task KeepRatingsAsync(Trust trust, CancellationToken ct)
    {
        var items = Existing([BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Movie, BaseItemKind.Episode]).Values
            .OrderBy(i => i is Series ? 0 : i is Season ? 1 : 2).ToList();
        items.AddRange(_library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Video, BaseItemKind.Audio, BaseItemKind.Trailer],
            HasOwnerId = true,
        }).Where(PairedSources.IsStandIn));

        var saved = 0;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (await RateAsync(item, trust, ct).ConfigureAwait(false))
            {
                saved++;
            }
        }

        if (saved > 0)
        {
            _log.LogInformation("MSFP: {Count} paired servers' titles shown or hidden again for users with a parental limit", saved);
        }
    }

    // A stand-in marked for users with a parental limit, saved when that changed. True when saved.
    private async Task<bool> RateAsync(BaseItem item, Trust trust, CancellationToken ct)
    {
        if (!Kids.Mark(item, Kids.Shown(trust.Holds(item.Path), Kids.Rated(item, _localization, _library))))
        {
            return false;
        }

        var parent = (BaseItem?)item.GetParent() ?? (item.OwnerId.Equals(Guid.Empty) ? null : _library.GetItemById(item.OwnerId));
        await _library.UpdateItemAsync(item, parent!, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        return true;
    }

    // The stand-in an extra belongs to, once made: by its path, as its ID is made.
    private BaseItem? OwnerOf(WantedExtra x)
    {
        foreach (var type in new[] { typeof(Movie), typeof(Series), typeof(Season) })
        {
            if (_library.GetItemById(_library.GetNewItemId(x.Owner, type)) is { } owner && owner.Path == x.Owner)
            {
                return owner;
            }
        }

        return null;
    }

    // A season's or an episode's keys to its series, which Jellyfin's
    // metadata refresh sets otherwise (a local title gets none): without
    // them, the series lists none of its episodes. True when they changed.
    private static bool Keys(BaseItem item, Series series)
    {
        var key = series.GetPresentationUniqueKey();
        var changed = false;
        if (item is Season season && season.SeriesPresentationUniqueKey != key)
        {
            season.SeriesPresentationUniqueKey = key;
            changed = true;
        }
        else if (item is Episode episode && episode.SeriesPresentationUniqueKey != key)
        {
            episode.SeriesPresentationUniqueKey = key;
            changed = true;
        }

        if (string.IsNullOrEmpty(item.PresentationUniqueKey))
        {
            item.PresentationUniqueKey = item.CreatePresentationUniqueKey();
            changed = true;
        }

        return changed;
    }

    // A stand-in whose metadata never came: no name, or the end of its path
    // (Jellyfin's name for an item before its metadata: "782", "e1").
    internal static bool Unnamed(BaseItem item) =>
        string.IsNullOrEmpty(item.Name) || (item.Path is { } p && item.Name == p[(p.LastIndexOf('/') + 1)..]);

    // A local series' episode has no name of its own: its numbers name it (MSFP video section 3.10).
    private static string EpisodeName(WantedEpisode e) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"S{e.Season:00}E{e.Episode:00}");

    // The stand-ins of these kinds wherever they are (the owner's
    // libraries, an earlier version's, one removed), by path.
    private Dictionary<string, BaseItem> Existing(BaseItemKind[] kinds)
    {
        var all = new Dictionary<string, BaseItem>(StringComparer.Ordinal);
        foreach (var item in _library.GetItemList(new InternalItemsQuery
        {
            Recursive = true,
            IncludeItemTypes = kinds,
        }))
        {
            if (PairedSources.IsStandIn(item))
            {
                all.TryAdd(item.Path!, item);
            }
        }

        return all;
    }

    // A new stand-in: a library item like a local one (Jellyfin gives a
    // channel's films and episodes no metadata, and counts no episodes for a
    // channel's series), what plays a shortcut with no target.
    // Hidden from users with a parental limit until the pass's end says
    // otherwise (Kids): it has no rating yet.
    private static void Prepare(BaseItem item, Guid parent, DateTime created)
    {
        item.ParentId = parent;
        Unread(item);
        item.DateCreated = created;
        item.DateModified = DateTime.UtcNow;
        item.Name = string.Empty;
        Kids.Mark(item, shown: false);
    }

    // "Recently added" as this server first saw the title (FirstSeen).
    private async Task DateAsync(BaseItem item, BaseItem parent, DateTime date, CancellationToken ct)
    {
        if (item.DateCreated != date)
        {
            item.DateCreated = date;
            await _library.UpdateItemAsync(item, parent, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A stand-in as it must be: in no channel (earlier versions made them
    /// in the plugin's), and what plays (a film, an episode, an extra) a
    /// shortcut with no target, as a .strm file without one: Jellyfin's
    /// tasks that read a file (trickplay, chapter images, media probe, image
    /// extraction) leave it alone, and its trickplay (a paired server's
    /// previews) isn't pruned for its library not extracting any. True when
    /// it changed.
    /// </summary>
    internal static bool Unread(BaseItem item)
    {
        var changed = false;
        if (!item.ChannelId.Equals(Guid.Empty))
        {
            item.ChannelId = Guid.Empty;
            changed = true;
        }

        if (item is Video or MediaBrowser.Controller.Entities.Audio.Audio && (!item.IsShortcut || item.ShortcutPath is not null))
        {
            item.IsShortcut = true;
            item.ShortcutPath = null;
            changed = true;
        }

        return changed;
    }

    // A stand-in made by an earlier version in the channel, or before
    // stand-ins were shortcuts: as it must be now, saved. True when it
    // changed (a film or an episode then gets its metadata, which Jellyfin
    // gave none in the channel).
    private async Task<bool> OutOfChannelAsync(BaseItem item, BaseItem parent, CancellationToken ct)
    {
        if (!MoveOut(item))
        {
            return false;
        }

        await _library.UpdateItemAsync(item, parent, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        return true;
    }

    // Unread, and the sources an earlier version saved in the item's channel
    // metadata folder (where Jellyfin reads a channel item's) removed: nothing
    // reads them now. The folder goes when nothing else is in it (a local
    // title's image may be).
    private bool MoveOut(BaseItem item)
    {
        var old = item.ChannelId.Equals(Guid.Empty) ? null : Path.Combine(item.GetInternalMetadataPath(), "channelmediasourceinfos.json");
        if (!Unread(item))
        {
            return false;
        }

        if (old is not null && File.Exists(old))
        {
            File.Delete(old);
            var dir = Path.GetDirectoryName(old)!;
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir);
            }
        }

        return true;
    }

    // At start: every stand-in still in the old channel out of it, kept as
    // it is (its ID, watched state, dates, sources, extras, previews); its
    // metadata comes at the next pass.
    private void MoveOutOfChannel()
    {
        var channel = _library.GetNewItemId("Channel " + OldChannelName, typeof(MediaBrowser.Controller.Channels.Channel));
        var moved = 0;
        foreach (var item in _library.GetItemList(new InternalItemsQuery { ChannelIds = [channel] }))
        {
            if (!PairedSources.IsStandIn(item) || !MoveOut(item))
            {
                continue;
            }

            var parent = item.GetParent() ?? (item.OwnerId.Equals(Guid.Empty) ? null : _library.GetItemById(item.OwnerId));
            _library.UpdateItemAsync(item, parent!, ItemUpdateType.MetadataEdit, CancellationToken.None).GetAwaiter().GetResult();
            moved++;
        }

        if (moved > 0)
        {
            _log.LogInformation("MSFP: {Count} titles of paired servers taken out of the plugin's old channel", moved);
        }
    }

    /// <summary>The name of the channel earlier versions made the stand-ins in (its item's ID comes from it).</summary>
    internal const string OldChannelName = "Paired servers";

    private string SeasonName(int season) => season == 0
        ? new LibraryOptions().SeasonZeroDisplayName
        : string.Format(System.Globalization.CultureInfo.CurrentCulture, _localization.GetLocalizedString("NameSeasonNumber"), season);

    // A series' IDs: TMDB's, TheTVDB's (Jellyfin's TMDB provider finds a
    // series by it too), IMDb's.
    private static void SetIds(Series series, WantedSeries w)
    {
        if (w.Local is not null)
        {
            return;
        }

        if (w.Tmdb > 0)
        {
            series.SetProviderId(MetadataProvider.Tmdb, Wanted.Number(w.Tmdb));
        }

        if (w.Tvdb > 0)
        {
            series.SetProviderId(MetadataProvider.Tvdb, Wanted.Number(w.Tvdb));
        }

        if (w.Ids.TryGetValue("imdb", out var imdb))
        {
            series.SetProviderId(MetadataProvider.Imdb, imdb);
        }
    }

    // A series' IDs where the stand-in lacks one the catalogs now give
    // (a tvdb series now known to TMDB, say): added, never removed
    // (Jellyfin's metadata adds its own).
    private async Task KeepIdsAsync(Series series, BaseItem parent, WantedSeries w, CancellationToken ct)
    {
        var before = string.Join(',', series.ProviderIds.OrderBy(p => p.Key).Select(p => p.Key + "=" + p.Value));
        if (w.Tmdb > 0 && string.IsNullOrEmpty(series.GetProviderId(MetadataProvider.Tmdb)))
        {
            series.SetProviderId(MetadataProvider.Tmdb, Wanted.Number(w.Tmdb));
        }

        if (w.Tvdb > 0 && string.IsNullOrEmpty(series.GetProviderId(MetadataProvider.Tvdb)))
        {
            series.SetProviderId(MetadataProvider.Tvdb, Wanted.Number(w.Tvdb));
        }

        if (before != string.Join(',', series.ProviderIds.OrderBy(p => p.Key).Select(p => p.Key + "=" + p.Value)))
        {
            await _library.UpdateItemAsync(series, parent, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }
    }

    // An episode's IDs: TMDB's, TheTVDB's and IMDb's of it.
    private static void SetIds(BaseItem item, Dictionary<string, string> ids)
    {
        if (ids.TryGetValue("tmdb", out var tmdb))
        {
            item.SetProviderId(MetadataProvider.Tmdb, tmdb);
        }

        if (ids.TryGetValue("tvdb", out var tvdb))
        {
            item.SetProviderId(MetadataProvider.Tvdb, tvdb);
        }

        if (ids.TryGetValue("imdb", out var imdb))
        {
            item.SetProviderId(MetadataProvider.Imdb, imdb);
        }
    }

    // A film's or an episode's description from its holder's copies, at
    // every pass (one saved right after an item was made was lost once):
    // one source per copy, best first, each with its streams; the item's
    // length, size, container, picture size and 3D from the best; its
    // chapters and skip markers; its day; a local title's description.
    private async Task DescribeAsync(BaseItem item, BaseItem parent, Playable copy, DateTime date, LocalTitle? local, CancellationToken ct)
    {
        if (copy.Chosen is not { } holder)
        {
            return;
        }

        var best = holder.Best;
        var options = _library.GetLibraryOptions(item);
        var hasSegments = false;
        try
        {
            hasSegments = await PairedSegments.SaveAsync(_segments, item, options, StandInStreams.Segments(best), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogInformation(e, "MSFP: the skip markers of {Path} couldn't be kept", item.Path);
        }

        // The best copy's streams, which Jellyfin shows as the item's source.
        var sources = Sources(item, holder, hasSegments);
        _streams.SaveMediaStreams(item.Id, sources[0].MediaStreams.ToList(), CancellationToken.None);
        SaveChapters(item, best);
        try
        {
            await _previews.RegisterAsync(item, best).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _log.LogInformation(e, "MSFP: the previews of {Path} couldn't be registered", item.Path);
        }

        var changed = false;
        void Set<T>(T now, T was, Action<T> set)
        {
            if (!EqualityComparer<T>.Default.Equals(now, was))
            {
                set(now);
                changed = true;
            }
        }

        Set<long?>(StandInStreams.DurationMs(best) is > 0 and var ms ? ms * TimeSpan.TicksPerMillisecond : item.RunTimeTicks, item.RunTimeTicks, v => item.RunTimeTicks = v);
        Set<long?>(best.Size, item.Size, v => item.Size = v);
        Set(StandInStreams.ItemContainer(best.MediaType), item.Container, v => item.Container = v);
        Set(StandInStreams.Bitrate(best), item.TotalBitrate, v => item.TotalBitrate = v);
        Set(best.Video?.Width ?? 0, item.Width, v => item.Width = v);
        Set(best.Video?.Height ?? 0, item.Height, v => item.Height = v);
        if (item is Video video)
        {
            Set(StandInStreams.ThreeD(best.ThreeD), video.Video3DFormat, v => video.Video3DFormat = v);
        }

        Set(date, item.DateCreated, v => item.DateCreated = v);
        if (changed)
        {
            await _library.UpdateItemAsync(item, parent, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }

        await DescribeLocalAsync(item, parent, local, ct).ConfigureAwait(false);
    }

    // A local title's description, the owner's (MSFP video section 3.10):
    // its name and year, its image fetched once (re-encoded by the engine),
    // the item locked so that Jellyfin never looks it up elsewhere.
    private async Task DescribeLocalAsync(BaseItem item, BaseItem parent, LocalTitle? local, CancellationToken ct)
    {
        if (local is null)
        {
            return;
        }

        int? year = local.Year is >= 1800 and <= 9999 ? local.Year : null;
        if (item.Name != local.Name || item.ProductionYear != year || !item.IsLocked)
        {
            item.Name = local.Name;
            item.ProductionYear = year;
            item.IsLocked = true;
            await _library.UpdateItemAsync(item, parent, ItemUpdateType.MetadataEdit, ct).ConfigureAwait(false);
        }

        if (!local.Image || item.HasImage(ImageType.Primary, 0) || _host.Engine is not { } engine)
        {
            return;
        }

        try
        {
            var (image, format) = await engine.TitleImageAsync(local.Peer, local.Key, ct).ConfigureAwait(false);
            using var stream = new MemoryStream(image);
            await _providers.SaveImage(item, stream, "image/" + format, ImageType.Primary, null, ct).ConfigureAwait(false);
            await _library.UpdateItemAsync(item, parent, ItemUpdateType.ImageUpdate, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Asked again at a next pass.
            _log.LogInformation("MSFP: the image of a paired server's local title couldn't be fetched: {Message}", e.Message);
        }
    }

    // The holder's copies as the stand-in's sources, best first, each named
    // by its label.
    private List<MediaSourceInfo> Sources(BaseItem item, Holder holder, bool hasSegments)
    {
        var labels = StandInStreams.Labels(holder.Copies);
        var sources = new List<MediaSourceInfo>();
        for (var i = 0; i < holder.Copies.Count; i++)
        {
            var c = holder.Copies[i];
            var id = PairedSources.SourceIdOf(item, holder.Peer, c.Id, i == 0);
            var built = StandInStreams.Of(c, Three, s => SubtitlePath(item, id, s.Id));
            foreach (var st in built.Streams)
            {
                StandInStreams.Localize(st, _localization.GetLocalizedString, l => _localization.GetLanguageDisplayName(l));
            }

            sources.Add(PairedSources.SourceOf(item, id, labels[i], c, built.Streams, hasSegments));
        }

        return sources;
    }

    /// <summary>
    /// A source for one play of a holder's copy (<see cref="RemotePlays"/>):
    /// as the stand-in's saved one for that copy (its label, streams and
    /// length), with the ID given, the subtitle tracks beside the file read
    /// where <paramref name="external"/> says; and the copy's track IDs by
    /// the Index Jellyfin shows them at.
    /// </summary>
    internal (MediaSourceInfo Source, Dictionary<int, string> Tracks) SourceFor(BaseItem item, Holder holder, global::Msfp.Protocol.Copy copy, string id, Func<global::Msfp.Protocol.CopySubtitle, string> external)
    {
        var labels = StandInStreams.Labels(holder.Copies);
        var at = Math.Max(0, holder.Copies.ToList().FindIndex(c => c.Id == copy.Id));
        var built = StandInStreams.Of(copy, Three, external);
        foreach (var st in built.Streams)
        {
            StandInStreams.Localize(st, _localization.GetLocalizedString, l => _localization.GetLanguageDisplayName(l));
        }

        var source = PairedSources.SourceOf(item, id, labels[Math.Min(at, labels.Count - 1)], copy, built.Streams, StandInStreams.Segments(copy).Count > 0);
        return (source, built.Tracks.ToDictionary(kv => kv.Value, kv => kv.Key));
    }

    /// <summary>The copy's track IDs by the Index the stand-in's saved source shows them at.</summary>
    internal static Dictionary<int, string> TracksOf(global::Msfp.Protocol.Copy copy) =>
        StandInStreams.Of(copy, _ => null, _ => string.Empty).Tracks.ToDictionary(kv => kv.Value, kv => kv.Key);

    // Where Jellyfin reads a subtitle track beside a copy's file: the
    // plugin's route on its own loopback, which fetches it from the paired
    // server during a playback (migration phase 6).
    private string SubtitlePath(BaseItem item, string sourceId, string track)
    {
        var net = _server.GetConfiguration<MediaBrowser.Common.Net.NetworkConfiguration>("network");
        var baseUrl = (net.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (baseUrl.Length > 0 && !baseUrl.StartsWith('/'))
        {
            baseUrl = "/" + baseUrl;
        }

        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"http://127.0.0.1:{net.InternalHttpPort}{baseUrl}/Msfp/Subtitle/{item.Id:N}/{sourceId}/{track}");
    }

    // The best copy's chapters, as a local file's (no images), when they changed.
    private void SaveChapters(BaseItem item, global::Msfp.Protocol.Copy best)
    {
        var name = _localization.GetLocalizedString("ChapterNameValue");
        var wanted = StandInStreams.Chapters(best, n => string.Format(System.Globalization.CultureInfo.CurrentCulture, name, n));
        var had = _chapters.GetChapters(item.Id);
        if (had.Count == wanted.Count && had.Zip(wanted).All(p => p.First.StartPositionTicks == p.Second.StartPositionTicks && p.First.Name == p.Second.Name))
        {
            return;
        }

        _chapters.SaveChapters(item, wanted);
    }

    // A language tag of the catalog (BCP 47) as Jellyfin writes a stream's ("fra").
    private string? Three(string tag)
    {
        var two = tag.Split('-')[0];
        return Identification.Languages.Terminology(tag) is { Length: > 0 } three ? three
            : two.Length == 3 ? two.ToLowerInvariant()
            : _localization.FindLanguageInfo(two)?.ThreeLetterISOLanguageName;
    }

    private void Remove(IEnumerable<BaseItem> items)
    {
        foreach (var item in items)
        {
            if (item is Folder folder && OwnersUnder(folder))
            {
                _log.LogWarning("MSFP: {Folder} kept for now: one of the owner's files is under it", folder.Path);
                continue;
            }

            _library.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false }, false);
        }
    }

    // Stand-ins gone at the end of a pass, most often because this server
    // now holds the title: what users did with them (watched, position,
    // favourite) goes to the local items sharing their user data keys.
    // Jellyfin keeps a deleted item's user data, detached, but reattaches
    // it only to a new item or within one folder; the local copy is in
    // another library and was usually added before. Its own merge picks,
    // per user, the latest played.
    private async Task RemoveAsync(IEnumerable<BaseItem> items, CancellationToken ct)
    {
        var gone = items.ToList();
        if (gone.Count == 0)
        {
            return;
        }

        var keys = gone.SelectMany(i => i.GetUserDataKeys()).ToHashSet(StringComparer.Ordinal);
        var kinds = gone.Select(i => i.GetBaseItemKind()).Distinct().ToArray();
        Remove(gone);
        foreach (var local in _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = kinds,
            Recursive = true,
            IsVirtualItem = false,
        }))
        {
            // On the item Jellyfin keeps in memory, which its answers read
            // (a list gives copies). Then saved again per user as Jellyfin
            // saves user data, for its own cache and its clients' updates.
            if (!PairedSources.IsStandIn(local) && local.GetUserDataKeys().Any(keys.Contains)
                && _library.GetItemById(local.Id) is { } held)
            {
                // A user's row of a key the item already has (both
                // favourited) merged into it first: the reattaching would
                // fail whole on it. One item failing stops nothing else.
                try
                {
                    await UserDataMerge.MergeClashesAsync(_db, held.Id, held.GetUserDataKeys().ToArray(), ct).ConfigureAwait(false);
                    await held.ReattachUserDataAsync(ct).ConfigureAwait(false);
                    foreach (var userId in (held.UserData ?? []).Select(d => d.UserId).Distinct())
                    {
                        if (_users.GetUserById(userId) is { } user && _userData.GetUserData(user, held) is { } data)
                        {
                            _userData.SaveUserData(user, held, data, UserDataSaveReason.Import, ct);
                        }
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _log.LogWarning(e, "MSFP: what users did with a paired server's title couldn't be moved onto {Name}", held.Name);
                }
            }
        }
    }

    // New stand-ins get Jellyfin's metadata at once, names included (never
    // local titles: they are the owner's).
    private void Refresh(List<Guid> items)
    {
        foreach (var id in items)
        {
            _providers.QueueRefresh(id, new MetadataRefreshOptions(new DirectoryService(_fs))
            {
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllMetadata = true,
            }, RefreshPriority.Normal);
        }

        if (items.Count > 0)
        {
            _log.LogInformation("MSFP: {Count} titles of paired servers getting their metadata", items.Count);
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);

    // Which libraries the plugin made, in its data folder: one its owner
    // removed stays removed.
    private sealed class MadeLibraries
    {
        public bool Films { get; set; }

        public bool Series { get; set; }
    }

    private static string MadePath() => Path.Combine(Plugin.Instance!.DataFolderPath, "paired", "libraries.json");

    private static MadeLibraries Made()
    {
        try
        {
            return File.Exists(MadePath()) ? JsonSerializer.Deserialize<MadeLibraries>(File.ReadAllBytes(MadePath())) ?? new() : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private static void SaveMade(MadeLibraries made)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(MadePath())!);
        File.WriteAllBytes(MadePath(), JsonSerializer.SerializeToUtf8Bytes(made));
    }
}

/// <summary>The paired servers' titles here, for the page.</summary>
public sealed class StandInStatus
{
    /// <summary>"ready", "making" (until its first scan), "removed" (one of the plugin's, by its owner), or "" before the first pass.</summary>
    public string Films { get; set; } = string.Empty;

    public string Series { get; set; } = string.Empty;

    public string FilmsName { get; set; } = string.Empty;

    public string SeriesName { get; set; } = string.Empty;

    /// <summary>Whether the films go into a library of the plugin's own (this server has no films library).</summary>
    public bool FilmsOurs { get; set; }

    /// <summary>Whether the series go into a library of the plugin's own (this server has no series library).</summary>
    public bool SeriesOurs { get; set; }

    public int FilmCount { get; set; }

    public int SeriesCount { get; set; }

    public int EpisodeCount { get; set; }

    /// <summary>The extras shown under them (trailers, featurettes, themes when let in…).</summary>
    public int ExtraCount { get; set; }

    public DateTimeOffset? Kept { get; set; }
}

/// <summary>What one paired server provides here, for the page.</summary>
public sealed class PeerTitles
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public List<PairedTitle> Films { get; } = [];

    public List<PairedTitle> Series { get; } = [];
}

/// <summary>A film or a series a paired server provides.</summary>
public sealed class PairedTitle
{
    public string Name { get; set; } = string.Empty;

    public int? Year { get; set; }

    /// <summary>A series: how many of its episodes that server provides.</summary>
    public int Episodes { get; set; }

    /// <summary>A series: whether they went into the owner's own series.</summary>
    public bool Yours { get; set; }
}
