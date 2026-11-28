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
    public static readonly TimeSpan JustWritten = TimeSpan.FromMinutes(2);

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
    /// it's still there and of that kind; else the first of that kind as
    /// Jellyfin lists them; never one of the plugin's own. Null when this
    /// server has none of that kind.
    /// </summary>
    public static LibraryInfo? Choose(IEnumerable<LibraryInfo> libraries, CollectionTypeOptions kind, string? chosen)
    {
        var mine = libraries.Where(l => !l.Ours && l.Kind == kind).ToList();
        return mine.FirstOrDefault(l => !string.IsNullOrEmpty(chosen) && SameId(l.Id, chosen)) ?? mine.FirstOrDefault();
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
    public static bool WrittenBeside(string imagePath, string seriesFolder, int? season, DateTime writtenUtc, DateTime nowUtc)
    {
        if (season is not { } n || n < 0 || string.IsNullOrEmpty(seriesFolder) || string.IsNullOrEmpty(imagePath))
        {
            return false;
        }

        var dir = Path.GetDirectoryName(imagePath);
        if (dir is null || !string.Equals(Path.TrimEndingDirectorySeparator(dir), Path.TrimEndingDirectorySeparator(seriesFolder), StringComparison.Ordinal))
        {
            return false;
        }

        var marker = n == 0 ? "-specials" : n.ToString("00", CultureInfo.InvariantCulture);
        var name = Path.GetFileNameWithoutExtension(imagePath);
        var kinds = new[] { "poster", "fanart", "landscape", "banner", "logo" };
        var ours = kinds.Any(k => name.StartsWith("season" + marker + "-" + k, StringComparison.Ordinal)
            && name[("season" + marker + "-" + k).Length..].All(char.IsAsciiDigit));
        return ours && writtenUtc <= nowUtc.AddSeconds(5) && nowUtc - writtenUtc <= JustWritten;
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
