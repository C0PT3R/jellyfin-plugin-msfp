using System;
using System.Collections.Generic;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Msfp.Viewing;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Msfp.Tests;

/// <summary>Where paired servers' titles go among the owner's own (step 4).</summary>
public class PlacementTests
{
    private static readonly Guid A = Guid.Parse("a0000000000000000000000000000001");
    private static readonly Guid B = Guid.Parse("b0000000000000000000000000000002");
    private static readonly Guid C = Guid.Parse("c0000000000000000000000000000003");

    private static readonly Placement.LibraryInfo[] Libraries =
    [
        new("11111111111111111111111111111111", "Series from paired servers", CollectionTypeOptions.tvshows, true),
        new("22222222222222222222222222222222", "Music", CollectionTypeOptions.music, false),
        new("33333333333333333333333333333333", "Films", CollectionTypeOptions.movies, false),
        new("44444444444444444444444444444444", "Shows", CollectionTypeOptions.tvshows, false),
        new("55555555555555555555555555555555", "Kids' shows", CollectionTypeOptions.tvshows, false),
        new("66666666666666666666666666666666", "Mixed", null, false),
    ];

    // A library whose folders are all empty is never made by Jellyfin
    // (live check 2026-11-29): the default passes over it to the first one
    // made; with none made, the first by name; the owner's own choice is
    // kept, made or not.
    [Fact]
    public void TheDefaultPassesOverALibraryJellyfinHasntMade()
    {
        bool NotKids(Placement.LibraryInfo l) => l.Name != "Kids' shows";
        Assert.Equal("Shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, null, NotKids)?.Name);
        Assert.Equal("Kids' shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, null, _ => false)?.Name);
        Assert.Equal("Kids' shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, "55555555555555555555555555555555", NotKids)?.Name);
        Assert.Equal("Kids' shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, null, _ => true)?.Name);
    }

    [Fact]
    public void TheFirstLibraryOfAKindByDefaultNeverThePluginsOwn()
    {
        // The first by name, not as Jellyfin lists them.
        Assert.Equal("Kids' shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, null)?.Name);
        Assert.Equal("Kids' shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, string.Empty)?.Name);
        Assert.Equal("Films", Placement.Choose(Libraries, CollectionTypeOptions.movies, null)?.Name);
    }

    [Fact]
    public void TheFirstStaysTheSameWhateverJellyfinsOrder()
    {
        var reversed = new List<Placement.LibraryInfo>(Libraries);
        reversed.Reverse();
        Assert.Equal("Kids' shows", Placement.Choose(reversed, CollectionTypeOptions.tvshows, null)?.Name);

        // Two of one name: by ID.
        Placement.LibraryInfo[] twins =
        [
            new("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "Shows", CollectionTypeOptions.tvshows, false),
            new("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "Shows", CollectionTypeOptions.tvshows, false),
        ];
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Placement.Choose(twins, CollectionTypeOptions.tvshows, null)?.Id);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Placement.Choose([twins[1], twins[0]], CollectionTypeOptions.tvshows, null)?.Id);
        Assert.Equal(["Kids' shows", "Shows"], Placement.Mine(Libraries, CollectionTypeOptions.tvshows).ConvertAll(l => l.Name));
    }

    [Fact]
    public void TheChosenLibraryWhenItIsStillThereAndOfThatKind()
    {
        Assert.Equal("Shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, "44444444444444444444444444444444")?.Name);

        // Jellyfin's IDs come with or without dashes, any case.
        Assert.Equal("Shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, "44444444-4444-4444-4444-444444444444")?.Name);

        // Removed, of another kind, or the plugin's own: the first instead.
        Assert.Equal("Kids' shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, "77777777777777777777777777777777")?.Name);
        Assert.Equal("Kids' shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, "33333333333333333333333333333333")?.Name);
        Assert.Equal("Kids' shows", Placement.Choose(Libraries, CollectionTypeOptions.tvshows, "11111111111111111111111111111111")?.Name);
    }

    [Fact]
    public void NoLibraryOfThatKindNoChoice()
    {
        // Mixed libraries aren't films or series libraries.
        Assert.Null(Placement.Choose([Libraries[0], Libraries[5]], CollectionTypeOptions.tvshows, null));
        Assert.Null(Placement.Choose([], CollectionTypeOptions.movies, null));
    }

    [Fact]
    public void AnEpisodeGoesUnderTheOwnersSeasonWithAFolder()
    {
        var seasons = new List<Placement.SeasonInfo> { new(A, 1, true, false), new(B, 2, false, true) };
        Assert.Equal((Placement.SeasonWay.Owner, A), Placement.SeasonFor(1, seasons, new HashSet<int> { 1 }));

        // A season folder of the owner's with none of their episodes left in it is still theirs.
        Assert.Equal((Placement.SeasonWay.Owner, A), Placement.SeasonFor(1, seasons, new HashSet<int>()));
    }

    [Fact]
    public void AnEpisodeGoesUnderJellyfinsSeasonWhenTheOwnerHoldsOneOfIt()
    {
        // A flat series: Jellyfin's season of that number, no folder.
        var seasons = new List<Placement.SeasonInfo> { new(A, 1, false, false) };
        Assert.Equal((Placement.SeasonWay.Owner, A), Placement.SeasonFor(1, seasons, new HashSet<int> { 1 }));

        // No season item for it yet (or only the plugin's, to be dropped): Jellyfin's to come.
        Assert.Equal((Placement.SeasonWay.Jellyfin, Guid.Empty), Placement.SeasonFor(2, seasons, new HashSet<int> { 1, 2 }));
        Assert.Equal((Placement.SeasonWay.Jellyfin, Guid.Empty), Placement.SeasonFor(2, [new(B, 2, false, true)], new HashSet<int> { 2 }));
    }

    [Fact]
    public void ASeasonNobodyHereHoldsIsThePlugins()
    {
        var seasons = new List<Placement.SeasonInfo> { new(A, 1, true, false), new(B, 2, false, true), new(C, 3, false, false) };
        Assert.Equal((Placement.SeasonWay.Plugin, Guid.Empty), Placement.SeasonFor(2, seasons, new HashSet<int> { 1 }));
        Assert.Equal((Placement.SeasonWay.Plugin, Guid.Empty), Placement.SeasonFor(4, seasons, new HashSet<int> { 1 }));

        // Jellyfin's own season with none of the owner's episodes (a flat
        // series' whose file was removed, a missing-episodes one): the plugin's.
        Assert.Equal((Placement.SeasonWay.Plugin, Guid.Empty), Placement.SeasonFor(3, seasons, new HashSet<int> { 1 }));

        // Specials too.
        Assert.Equal((Placement.SeasonWay.Plugin, Guid.Empty), Placement.SeasonFor(0, seasons, new HashSet<int> { 1 }));
    }

    [Fact]
    public void TheOwnersSeriesByTmdbThenTvdbTheOneWithMostEpisodes()
    {
        var owned = new List<(string Series, long Tmdb, long Tvdb, int Episodes)>
        {
            ("Severance, first library", 95396, 371980, 2),
            ("Severance, second library", 95396, 371980, 5),
            ("Dark", 0, 334824, 1),
            ("Chernobyl", 87108, 0, 3),
        };
        Assert.Equal("Severance, second library", Placement.SeriesFor(95396, 0, owned));
        Assert.Equal("Severance, second library", Placement.SeriesFor(0, 371980, owned));
        Assert.Equal("Dark", Placement.SeriesFor(70523, 334824, owned));
        Assert.Equal("Chernobyl", Placement.SeriesFor(87108, 360893, owned));
        Assert.Null(Placement.SeriesFor(1399, 121361, owned));
        Assert.Null(Placement.SeriesFor(0, 0, owned));

        // A tie: the first.
        owned.Add(("Chernobyl again", 87108, 0, 3));
        Assert.Equal("Chernobyl", Placement.SeriesFor(87108, 0, owned));
    }

    [Theory]
    [InlineData("/media/tv/Severance (2022)/season02-poster.jpg", 2, true)]
    [InlineData("/media/tv/Severance (2022)/season02-fanart.png", 2, true)]
    [InlineData("/media/tv/Severance (2022)/season02-fanart1.jpg", 2, true)]
    [InlineData("/media/tv/Severance (2022)/season02-banner.jpg", 2, true)]
    [InlineData("/media/tv/Severance (2022)/season02-landscape.webp", 2, true)]
    [InlineData("/media/tv/Severance (2022)/season-specials-poster.jpg", 0, true)]
    [InlineData("/media/tv/Severance (2022)/season12-poster.jpg", 12, true)]
    [InlineData("/media/tv/Severance (2022)/season01-poster.jpg", 2, false)]
    [InlineData("/media/tv/Severance (2022)/poster.jpg", 2, false)]
    [InlineData("/media/tv/Severance (2022)/season02-posterx.jpg", 2, false)]
    [InlineData("/media/tv/Severance (2022)/Season 02/poster.jpg", 2, false)]
    [InlineData("/media/tv/Other/season02-poster.jpg", 2, false)]
    [InlineData("/config/metadata/library/ab/abcd/poster.jpg", 2, false)]
    public void AnImageJellyfinWroteBesideTheOwnersFilesForASeason(string path, int season, bool beside)
    {
        var now = new DateTime(2026, 11, 28, 20, 0, 0, DateTimeKind.Utc);
        Assert.Equal(beside, Placement.WrittenBeside(path, "/media/tv/Severance (2022)", season, now.AddSeconds(-1), now));
        Assert.Equal(beside, Placement.WrittenBeside(path, "/media/tv/Severance (2022)/", season, now.AddSeconds(-1), now));
    }

    [Fact]
    public void AnOlderImageThereIsTheOwners()
    {
        var now = new DateTime(2026, 11, 28, 20, 0, 0, DateTimeKind.Utc);
        const string Path = "/media/tv/Severance (2022)/season02-poster.jpg";
        Assert.True(Placement.WrittenBeside(Path, "/media/tv/Severance (2022)", 2, now - Placement.JustWritten, now));
        Assert.False(Placement.WrittenBeside(Path, "/media/tv/Severance (2022)", 2, now - Placement.JustWritten - TimeSpan.FromSeconds(1), now));
        Assert.False(Placement.WrittenBeside(Path, "/media/tv/Severance (2022)", 2, now.AddDays(-30), now));

        // A clock ahead: not taken for one just written.
        Assert.False(Placement.WrittenBeside(Path, "/media/tv/Severance (2022)", 2, now.AddMinutes(10), now));

        // No number, no folder.
        Assert.False(Placement.WrittenBeside(Path, "/media/tv/Severance (2022)", null, now, now));
        Assert.False(Placement.WrittenBeside(Path, string.Empty, 2, now, now));
    }

    [Theory]
    [InlineData(ImageType.Primary, 0, ".jpg", "poster.jpg")]
    [InlineData(ImageType.Backdrop, 0, ".JPG", "backdrop.jpg")]
    [InlineData(ImageType.Backdrop, 2, ".png", "backdrop2.png")]
    [InlineData(ImageType.Thumb, 0, ".webp", "landscape.webp")]
    [InlineData(ImageType.Banner, 0, ".jpg", "banner.jpg")]
    [InlineData(ImageType.Logo, 0, ".png", "logo.png")]
    public void ImagesMovedTakeJellyfinsOwnNames(ImageType type, int index, string extension, string name) =>
        Assert.Equal(name, Placement.InternalName(type, index, extension));

    [Fact]
    public void ImagesJellyfinJustWroteAreTakenWithinFifteenSeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(15), Placement.JustWritten);
        var now = new DateTime(2026, 11, 29, 20, 0, 0, DateTimeKind.Utc);
        const string Path = "/media/tv/Severance (2022)/season02-poster.jpg";
        Assert.True(Placement.WrittenBeside(Path, "/media/tv/Severance (2022)", 2, now.AddSeconds(-14), now));
        Assert.False(Placement.WrittenBeside(Path, "/media/tv/Severance (2022)", 2, now.AddSeconds(-16), now));

        // Whenever written, for a pass's retry.
        Assert.True(Placement.SeasonImageBeside(Path, "/media/tv/Severance (2022)", 2));
        Assert.False(Placement.SeasonImageBeside(Path, "/media/tv/Severance (2022)", 3));
        Assert.False(Placement.SeasonImageBeside("/media/tv/Other/season02-poster.jpg", "/media/tv/Severance (2022)", 2));
    }

    [Theory]
    [InlineData("season03-poster.jpg", 3, true)]
    [InlineData("season03-fanart2.png", 3, true)]
    [InlineData("season03-banner.jpg", 3, true)]
    [InlineData("season03-landscape.jpg", 3, true)]
    [InlineData("season03-logo.png", 3, true)]
    [InlineData("season-specials-poster.jpg", 0, true)]
    [InlineData("season03-poster", 3, false)]
    [InlineData("season03-clearart.png", 3, false)]
    [InlineData("season04-poster.jpg", 3, false)]
    [InlineData("season03-poster.jpg", null, false)]
    public void TheOwnersSeasonImagesByName(string name, int? season, bool ours) =>
        Assert.Equal(ours, Placement.SeasonImageName(name, season));

    [Fact]
    public void AnImageMovedInTakesAFreeName()
    {
        // Another of the season's backdrops is backdrop.jpg: the next.
        Assert.Equal("backdrop1.jpg", Placement.FreeInternalName(ImageType.Backdrop, ".jpg", n => n == "backdrop.jpg"));
        Assert.Equal("backdrop.jpg", Placement.FreeInternalName(ImageType.Backdrop, ".jpg", _ => false));
        Assert.Equal("poster.png", Placement.FreeInternalName(ImageType.Primary, ".PNG", _ => false));
        Assert.Equal("poster1.png", Placement.FreeInternalName(ImageType.Primary, ".png", n => n == "poster.png"));
    }

    [Fact]
    public void AStaleImageOfAnotherFormatGoes()
    {
        var files = new[] { "/m/ab/poster.jpg", "/m/ab/poster.png", "/m/ab/backdrop.jpg", "/m/ab/poster1.jpg", "/m/cd/poster.jpg" };
        Assert.Equal(["/m/ab/poster.jpg"], Placement.Stale(files, "/m/ab/poster.png", new HashSet<string> { "/m/ab/poster.png", "/m/ab/backdrop.jpg" }));

        // One the season still points to stays.
        Assert.Empty(Placement.Stale(files, "/m/ab/poster.png", new HashSet<string> { "/m/ab/poster.jpg" }));
    }

    [Fact]
    public void LinksFromTheOwnersSeriesAndTheStandIns()
    {
        var links = Placement.Links([(95396, 371980), (0, 121361), (1399, 0), (95396, 999), (70523, 334824)]);
        Assert.Equal(371980, links[95396]);
        Assert.Equal(334824, links[70523]);
        Assert.Equal(2, links.Count);
    }
}
