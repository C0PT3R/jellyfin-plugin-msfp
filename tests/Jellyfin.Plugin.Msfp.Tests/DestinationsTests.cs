using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Msfp.Viewing;
using Msfp;
using Xunit;
using Copy = Msfp.Protocol.Copy;
using CopyAudio = Msfp.Protocol.CopyAudio;
using VideoStream = Msfp.Protocol.VideoStream;
using VideoTitle = Msfp.VideoTitle;

namespace Jellyfin.Plugin.Msfp.Tests;

/// <summary>
/// Each paired server's library into the destination the operator chose
/// for each kind it holds (2026-12-11): titles split by destination, what a
/// library holds counted, a title shown once or in each destination, its
/// stand-in in each but the first at its path there.
/// </summary>
public class DestinationsTests
{
    private static Copy C(string id) =>
        new(id, 60_000, "video/matroska", 1000, "e" + id, [new CopyAudio("a1", "aac")]) { Video = new VideoStream("h264", 1920, 1080) };

    // A title of a library: films and episodes with a copy.
    private static VideoTitle T(string key, string library)
    {
        var playable = key.StartsWith("movie", StringComparison.Ordinal) || key.Contains("/e", StringComparison.Ordinal) || key.Contains("/x/", StringComparison.Ordinal);
        return new VideoTitle { Key = key, Libraries = [library], Copies = playable ? [C("v1")] : null, ExtraType = key.Contains("/x/", StringComparison.Ordinal) ? "trailer" : null };
    }

    private static List<(string Peer, IEnumerable<Title> Titles)> Peers(params (string Peer, VideoTitle[] Titles)[] peers) =>
        peers.Select(p => (p.Peer, p.Titles.Cast<Title>())).ToList();

    // The choices: (peer, library, kind) → destination.
    private static Func<string, string, StandIns.Shelf, string?> Choices(params (string Peer, string Library, StandIns.Shelf Shelf, string? To)[] choices) =>
        (peer, library, shelf) => choices.FirstOrDefault(c => c.Peer == peer && c.Library == library && c.Shelf == shelf).To;

    [Fact]
    public void TitlesGoWhereTheirLibraryGoesForTheirKind()
    {
        var peers = Peers(("a", [
            T("movie/tmdb/1", "anime"),
            T("series/tmdb/7/s1/e1", "anime"),
            T("movie/tmdb/1/x/Tr", "anime"),
            T("movie/tmdb/2", "docs"),
            T("movie/tmdb/3", "kids"),
        ]));
        var split = Destinations.Split(peers, Choices(
            ("a", "anime", StandIns.Shelf.Films, "F"),
            ("a", "anime", StandIns.Shelf.Series, "S"),
            ("a", "docs", StandIns.Shelf.Films, string.Empty)));

        // Docs not shown, kids not chosen yet: nowhere. An extra follows its film.
        Assert.Equal(["F", "S"], split.Keys.Order());
        Assert.Equal(["movie/tmdb/1", "movie/tmdb/1/x/Tr"], split["F"].Single().Titles.Select(t => t.Key));
        Assert.Equal(["series/tmdb/7/s1/e1"], split["S"].Single().Titles.Select(t => t.Key));
    }

    // OMLP listing 3.5: an extra may be listed under another library than
    // its film, series or season: it goes where they go all the same.
    [Fact]
    public void AnExtraGoesWithItsTitleWhateverItsLibrary()
    {
        var split = Destinations.Split(Peers(("a", [
            T("movie/tmdb/1", "anime"),
            T("movie/tmdb/1/x/Tr", "docs"),
            T("series/tmdb/7", "anime"),
            T("series/tmdb/7/s1", "anime"),
            T("series/tmdb/7/s1/x/Tr", "docs"),
            T("movie/tmdb/2", "docs"),
            T("movie/tmdb/2/x/Tr", "anime"),
        ])), Choices(
            ("a", "anime", StandIns.Shelf.Films, "F"),
            ("a", "anime", StandIns.Shelf.Series, "S"),
            ("a", "docs", StandIns.Shelf.Films, string.Empty),
            ("a", "docs", StandIns.Shelf.Series, "Other")));
        Assert.Equal(["F", "S"], split.Keys.Order());
        Assert.Equal(["movie/tmdb/1", "movie/tmdb/1/x/Tr"], split["F"].Single().Titles.Select(t => t.Key));
        Assert.Equal(["series/tmdb/7", "series/tmdb/7/s1", "series/tmdb/7/s1/x/Tr"], split["S"].Single().Titles.Select(t => t.Key));
    }

    [Fact]
    public void ALibraryIsCountedByItsFilmsAndItsSeries()
    {
        var counts = Destinations.Counts([
            T("movie/tmdb/1", "anime"),
            T("movie/tmdb/2", "anime"),
            T("series/tmdb/7", "anime"),
            T("series/tmdb/7/s1/e1", "anime"),
            T("series/tmdb/7/s1/e2", "anime"),
            T("series/tmdb/8/s1/e1", "tv"),
        ]);
        Assert.Equal(new HeldCounts(2, 1), counts["anime"]);
        Assert.Equal(new HeldCounts(0, 1), counts["tv"]);
    }

    [Theory]
    [InlineData(3, 0, null, null, true)]
    [InlineData(3, 0, "F", null, false)]
    [InlineData(3, 0, "", null, false)]
    [InlineData(3, 2, "F", null, true)]
    [InlineData(0, 2, null, "S", false)]
    [InlineData(0, 0, null, null, false)]
    public void ALibraryWaitsWhileAKindItHoldsHasNoChoice(int films, int series, string? filmsTo, string? seriesTo, bool waits) =>
        Assert.Equal(waits, Destinations.Waits(new HeldCounts(films, series), filmsTo, seriesTo));

    // Two libraries of two servers holding one film, into two libraries here.
    private static Dictionary<string, List<(string Peer, IEnumerable<Title> Titles)>> TwoWays() =>
        Destinations.Split(
            Peers(("a", [T("movie/tmdb/1", "anime"), T("movie/tmdb/2", "anime")]), ("b", [T("movie/tmdb/1", "films")])),
            Choices(("a", "anime", StandIns.Shelf.Films, "X"), ("b", "films", StandIns.Shelf.Films, "Y")));

    [Fact]
    public void ShownOnceATitleGoesIntoItsFirstDestinationWithAllItsHolders()
    {
        var plan = Destinations.Plan(TwoWays(), ["Y", "X"], once: true, new Held(), _ => new Held(), null, false);
        var y = plan.Single(p => p.Destination == "Y").Wanted;
        var x = plan.Single(p => p.Destination == "X").Wanted;
        var film = Assert.Single(y.Films.Values);
        Assert.Equal("msfp://paired/movie/tmdb/1", film.Path);
        Assert.Equal(["a", "b"], film.Copy.Holders.Select(h => h.Peer).Order());
        Assert.Equal(["msfp://paired/movie/tmdb/2"], x.Films.Keys);
    }

    [Fact]
    public void ShownInEachATitleIsInEveryDestinationAtItsPathThereButTheFirst()
    {
        var plan = Destinations.Plan(TwoWays(), ["Y", "X"], once: false, new Held(), _ => new Held(), null, false);
        var x = plan.Single(p => p.Destination == "X").Wanted;
        Assert.Equal(["msfp://paired/@X/movie/tmdb/1", "msfp://paired/movie/tmdb/2"], x.Films.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["msfp://paired/movie/tmdb/1"], plan.Single(p => p.Destination == "Y").Wanted.Films.Keys);
        Assert.Equal(["a"], x.ByPath["msfp://paired/@X/movie/tmdb/1"].Holders.Select(h => h.Peer));
        Assert.Equal("msfp://paired/@X/movie/tmdb/1", x.ByPath["msfp://paired/@X/movie/tmdb/1"].Path);
    }

    [Fact]
    public void ShownOnceWhatThisServerHoldsAnywhereIsntAdded()
    {
        var all = new Held();
        all.Films.Add(1);
        var plan = Destinations.Plan(TwoWays(), ["Y", "X"], once: true, all, _ => new Held(), null, false);
        Assert.Equal(["msfp://paired/movie/tmdb/2"], plan.SelectMany(p => p.Wanted.Films.Keys));
    }

    [Fact]
    public void ShownInEachWhatADestinationHoldsIsntAddedThereOnly()
    {
        var inY = new Held();
        inY.Films.Add(1);
        var plan = Destinations.Plan(TwoWays(), ["Y", "X"], once: false, inY, d => d == "Y" ? inY : new Held(), null, false);
        Assert.DoesNotContain(plan, p => p.Destination == "Y" && p.Wanted.Films.Count > 0);

        // Y has it: X's is the title's first stand-in, at its plain path.
        Assert.Contains("msfp://paired/movie/tmdb/1", plan.Single(p => p.Destination == "X").Wanted.Films.Keys);
    }

    [Fact]
    public void ASeriesInASecondDestinationTakesItsSeasonsEpisodesAndExtrasAlong()
    {
        var split = Destinations.Split(
            Peers(("a", [T("series/tmdb/7/s1/e1", "anime"), T("series/tmdb/7/s1/x/Sx", "anime")]), ("b", [T("series/tmdb/7/s1/e1", "tv")])),
            Choices(("a", "anime", StandIns.Shelf.Series, "X"), ("b", "tv", StandIns.Shelf.Series, "Y")));
        var plan = Destinations.Plan(split, ["Y", "X"], once: false, new Held(), _ => new Held(), null, false);
        var x = plan.Single(p => p.Destination == "X").Wanted;
        var s = Assert.Single(x.Series.Values);
        Assert.Equal("msfp://paired/@X/series/tmdb/7", s.Path);
        Assert.All(s.Episodes.Keys, k => Assert.StartsWith("msfp://paired/@X/", k, StringComparison.Ordinal));
        var extra = Assert.Single(x.Extras.Values);
        Assert.Equal(Wanted.SeasonPath(s.Path, 1), extra.Owner);
        Assert.StartsWith(extra.Owner + "/x/", extra.Path, StringComparison.Ordinal);
        Assert.Same(extra.Copy, x.ByPath[extra.Path]);
    }

    [Fact]
    public void DestinationsMergedLookEveryStandInUp()
    {
        var plan = Destinations.Plan(TwoWays(), ["Y", "X"], once: false, new Held(), _ => new Held(), null, false);
        var all = Wanted.Merge(plan.Select(p => p.Wanted));
        Assert.Equal(3, all.Films.Count);
        Assert.NotNull(StandIns.CopyOf(all, "msfp://paired/@X/movie/tmdb/1"));
        Assert.NotNull(StandIns.CopyOf(all, "msfp://paired/movie/tmdb/1"));
    }

    [Fact]
    public void ALibraryIdComesInOneForm()
    {
        var g = Guid.NewGuid();
        Assert.Equal(g.ToString("N"), StandIns.IdOf(g.ToString("D")));
        Assert.Equal(g.ToString("N"), StandIns.IdOf(g.ToString("N").ToUpperInvariant()));
        Assert.Null(StandIns.IdOf(string.Empty));
        Assert.Null(StandIns.IdOf(Guid.Empty.ToString()));
    }
}
