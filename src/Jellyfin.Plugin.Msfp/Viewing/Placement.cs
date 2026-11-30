using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// Where a paired server's title goes among this server's own (DESIGN-NOTES,
/// "Step 4"): films and series held by no one here into the library the
/// owner chose for their kind (the first of that kind by default), an
/// episode into the owner's series of that show, under the owner's season
/// of its number when the owner has one with a folder or holds an episode
/// of it, else under a season the plugin makes. The rules alone, without
/// Jellyfin, for <see cref="StandIns"/> and the tests.
/// </summary>
internal static class Placement
{
    /// <summary>How long after Jellyfin writes a stand-in season's image beside the owner's files the plugin still takes it for Jellyfin's (and moves it).</summary>
    public static readonly TimeSpan JustWritten = TimeSpan.FromSeconds(15);

    /// <summary>A library of Jellyfin's: its ID, name, kind, and whether it's one the plugin made.</summary>
    internal sealed record LibraryInfo(string Id, string Name, CollectionTypeOptions? Kind, bool Ours);

    /// <summary>A season of the owner's series: its ID, number, whether it has a folder, whether it's one the plugin made.</summary>
    internal sealed record SeasonInfo(Guid Id, int? Number, bool Folder, bool StandIn);

    /// <summary>Whose season a paired server's episode goes under.</summary>
    internal enum SeasonWay
    {
        /// <summary>The owner's season of that number (its folder's, or Jellyfin's that holds one of the owner's episodes).</summary>
        Owner,

        /// <summary>Jellyfin's, not made yet: the owner holds an episode of that season and Jellyfin has no season item for it (its next refresh of the series makes it).</summary>
        Jellyfin,

        /// <summary>A season the plugin makes, with no file: nobody here holds an episode of it.</summary>
        Plugin,
    }

    /// <summary>
    /// The library a kind of title goes into: the one the owner chose, when
    /// it's still there and of that kind; else the first of that kind by
    /// name that Jellyfin has made (ready: a library whose folders are all
    /// empty is never made, and titles put there would wait for ever), or
    /// the first by name when none is; never one of the plugin's own. Null
    /// when this server has none of that kind.
    /// </summary>
    public static LibraryInfo? Choose(IEnumerable<LibraryInfo> libraries, CollectionTypeOptions kind, string? chosen, Func<LibraryInfo, bool>? ready = null)
    {
        var mine = Mine(libraries, kind);
        return mine.FirstOrDefault(l => !string.IsNullOrEmpty(chosen) && SameId(l.Id, chosen))
            ?? (ready is null ? null : mine.FirstOrDefault(ready))
            ?? mine.FirstOrDefault();
    }

    /// <summary>
    /// The owner's libraries of a kind, in a stable order: by name, then ID
    /// (never Jellyfin's order, which a library added or renamed changes),
    /// so that "the first" stays the same one.
    /// </summary>
    public static List<LibraryInfo> Mine(IEnumerable<LibraryInfo> libraries, CollectionTypeOptions kind) =>
        libraries.Where(l => !l.Ours && l.Kind == kind)
            .OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ThenBy(l => l.Name, StringComparer.Ordinal)
            .ThenBy(l => Guid.TryParse(l.Id, out var g) ? g.ToString("N") : l.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The TMDB↔TheTVDB links of series this server knows of (the owner's
    /// and the plugin's stand-ins alike): a show two paired servers key
    /// differently is the same show here. The first link of a TMDB ID kept.
    /// </summary>
    public static Dictionary<long, long> Links(IEnumerable<(long Tmdb, long Tvdb)> series)
    {
        var links = new Dictionary<long, long>();
        foreach (var (tmdb, tvdb) in series)
        {
            if (tmdb > 0 && tvdb > 0)
            {
                links.TryAdd(tmdb, tvdb);
            }
        }

        return links;
    }

    /// <summary>
    /// Where an episode of season <paramref name="number"/> goes in the
    /// owner's series: under the owner's season of that number with a
    /// folder; else, when the owner holds an episode of that season
    /// (<paramref name="held"/>), under Jellyfin's season of that number, or
    /// Jellyfin's to come; else under the plugin's own season (nothing is
    /// then written beside the owner's files for it). The season's ID is
    /// the owner's season's, or empty.
    /// </summary>
    public static (SeasonWay Way, Guid Season) SeasonFor(int number, IEnumerable<SeasonInfo> seasons, IReadOnlySet<int> held)
    {
        var own = seasons.Where(s => !s.StandIn && s.Number == number).ToList();
        if (own.FirstOrDefault(s => s.Folder) is { } folder)
        {
            return (SeasonWay.Owner, folder.Id);
        }

        if (!held.Contains(number))
        {
            return (SeasonWay.Plugin, Guid.Empty);
        }

        return own.Count > 0 ? (SeasonWay.Owner, own[0].Id) : (SeasonWay.Jellyfin, Guid.Empty);
    }

    /// <summary>
    /// The owner's series a paired server's series goes into, by TMDB then
    /// TheTVDB ID: of the owner's series with that ID, the one holding most
    /// of the owner's episodes (the first on a tie). Null when the owner
    /// holds no series with either ID.
    /// </summary>
    public static T? SeriesFor<T>(long tmdb, long tvdb, IReadOnlyList<(T Series, long Tmdb, long Tvdb, int Episodes)> owned)
        where T : class
    {
        foreach (var match in new Func<(T Series, long Tmdb, long Tvdb, int Episodes), bool>[] { o => tmdb > 0 && o.Tmdb == tmdb, o => tvdb > 0 && o.Tvdb == tvdb })
        {
            var best = owned.Where(match).Select((o, i) => (o, i)).OrderByDescending(x => x.o.Episodes).ThenBy(x => x.i).FirstOrDefault();
            if (best.o.Series is not null)
            {
                return best.o.Series;
            }
        }

        return null;
    }

    /// <summary>
    /// Whether an image of a stand-in season is one Jellyfin just wrote into
    /// the owner's series folder: Jellyfin saves the images of a season with
    /// no folder there, named season01-poster.jpg, season-specials-banner.png
    /// and so on, when the library saves artwork into media folders. Only
    /// one written within <see cref="JustWritten"/>: an older one there is
    /// the owner's own (an artwork tool's, say), which Jellyfin shows as it
    /// finds it and the plugin leaves.
    /// </summary>
    public static bool WrittenBeside(string imagePath, string seriesFolder, int? season, DateTime writtenUtc, DateTime nowUtc) =>
        SeasonImageBeside(imagePath, seriesFolder, season) && writtenUtc <= nowUtc.AddSeconds(5) && nowUtc - writtenUtc <= JustWritten;

    /// <summary>
    /// Whether a path is one Jellyfin saves a season's image at in its
    /// series' folder (season02-poster.jpg, season-specials-fanart1.png…),
    /// whenever it was written.
    /// </summary>
    public static bool SeasonImageBeside(string imagePath, string seriesFolder, int? season)
    {
        if (string.IsNullOrEmpty(seriesFolder) || string.IsNullOrEmpty(imagePath))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(imagePath);
        return dir is not null && string.Equals(Path.TrimEndingDirectorySeparator(dir), Path.TrimEndingDirectorySeparator(seriesFolder), StringComparison.Ordinal)
            && SeasonImageName(Path.GetFileName(imagePath), season);
    }

    /// <summary>Whether a file name is one Jellyfin gives a season's image beside its series' files: season{NN}-{poster,fanart*,landscape,banner,logo}.ext.</summary>
    public static bool SeasonImageName(string fileName, int? season)
    {
        if (season is not { } n || n < 0 || string.IsNullOrEmpty(fileName) || Path.GetExtension(fileName).Length < 2)
        {
            return false;
        }

        var marker = n == 0 ? "-specials" : n.ToString("00", CultureInfo.InvariantCulture);
        var name = Path.GetFileNameWithoutExtension(fileName);
        var kinds = new[] { "poster", "fanart", "landscape", "banner", "logo" };
        return kinds.Any(k => name.StartsWith("season" + marker + "-" + k, StringComparison.Ordinal)
            && name[("season" + marker + "-" + k).Length..].All(char.IsAsciiDigit));
    }

    /// <summary>
    /// The name an image moved into a season's metadata folder takes: its
    /// type's own (<see cref="InternalName"/>), the next number when one of
    /// the season's other images is there (<paramref name="taken"/>, by
    /// name); a file no image of the season points to is overwritten.
    /// </summary>
    public static string FreeInternalName(ImageType type, string extension, Func<string, bool> taken)
    {
        for (var i = 0; ; i++)
        {
            var name = type == ImageType.Backdrop || i == 0
                ? InternalName(type, i, extension)
                : Path.GetFileNameWithoutExtension(InternalName(type, 0, extension)) + i.ToString(CultureInfo.InvariantCulture) + extension.ToLowerInvariant();
            if (!taken(name))
            {
                return name;
            }
        }
    }

    /// <summary>
    /// What an image moved in leaves stale in the metadata folder: the
    /// files of the same name in another format (poster.jpg beside the new
    /// poster.png) that no image of the season points to.
    /// </summary>
    public static IEnumerable<string> Stale(IEnumerable<string> files, string moved, IReadOnlySet<string> referenced)
    {
        var stem = Path.GetFileNameWithoutExtension(moved);
        return files.Where(f => !string.Equals(f, moved, StringComparison.Ordinal) && !referenced.Contains(f)
            && string.Equals(Path.GetFileNameWithoutExtension(f), stem, StringComparison.Ordinal)
            && string.Equals(Path.GetDirectoryName(f), Path.GetDirectoryName(moved), StringComparison.Ordinal));
    }

    /// <summary>The name Jellyfin's own metadata folder gives an image of that type (backdrops numbered from the second), with its extension.</summary>
    public static string InternalName(ImageType type, int index, string extension)
    {
        var name = type switch
        {
            ImageType.Primary => "poster",
            ImageType.Backdrop => index > 0 ? "backdrop" + index.ToString(CultureInfo.InvariantCulture) : "backdrop",
            ImageType.Thumb => "landscape",
            ImageType.Banner => "banner",
            ImageType.Logo => "logo",
            ImageType.Art => "clearart",
            ImageType.Disc => "disc",
            _ => type.ToString().ToLowerInvariant(),
        };
        return name + extension.ToLowerInvariant();
    }

    private static bool SameId(string a, string b) =>
        Guid.TryParse(a, out var x) && Guid.TryParse(b, out var y) ? x == y : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
