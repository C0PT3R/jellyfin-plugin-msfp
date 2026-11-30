using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Data;
using Jellyfin.Plugin.Msfp.Federation;
using Jellyfin.Plugin.Msfp.Viewing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Msfp;
using Xunit;
using Copy = Msfp.Protocol.Copy;
using CopyAudio = Msfp.Protocol.CopyAudio;
using User = Jellyfin.Database.Implementations.Entities.User;
using VideoStream = Msfp.Protocol.VideoStream;
using VideoTitle = Msfp.VideoTitle;

namespace Jellyfin.Plugin.Msfp.Tests;

/// <summary>
/// Users with a parental rating limit and paired servers' titles (decision
/// of 2026-11-29): nothing from a server the operator doesn't trust, a
/// trusted one's rated titles only; users without a limit as before. The
/// stand-ins are checked as Jellyfin checks them: its own item check
/// (IsParentalAllowed) and the stored score its database filters listings by.
/// </summary>
public class KidsTests
{
    static KidsTests()
    {
        BaseItem.LocalizationManager = Ratings.Instance;
    }

    private static ILocalizationManager Loc => Ratings.Instance;

    // A child limited to "G" (score 0), another to "PG-13", and an adult with no limit.
    private static User Kid(int max = 0) => new("kid", "auth", "reset") { MaxParentalRatingScore = max };

    private static User Adult() => new("adult", "auth", "reset");

    private static Copy C(string id) =>
        new(id, 60_000, "video/matroska", 1000, "e" + id, [new CopyAudio("a1", "aac")]) { Video = new VideoStream("h264", 1920, 1080) };

    private static VideoTitle T(string key) => new() { Key = key, Copies = [C("v1")] };

    private static Movie Film(string path, string? rating) =>
        new() { Id = Guid.NewGuid(), Path = path, OfficialRating = rating, PreferredMetadataCountryCode = "us" };

    // As Jellyfin's database filters a listing for a user with a limit
    // (BaseItemRepository, MaxParentalRating): by the stored score; an
    // unrated item passes. No limit: no filter.
    private static bool Listed(BaseItem item, User user) =>
        user.MaxParentalRatingScore is not { } max
        || item.InheritedParentalRatingValue is not { } score
        || score < max
        || (score == max && (item.InheritedParentalRatingSubValue ?? 0) <= (user.MaxParentalRatingSubScore ?? 0));

    private static bool Sees(BaseItem item, User user) => item.IsParentalAllowed(user, true) && Listed(item, user);

    // A pass over the stand-ins, as StandIns' end of pass marks them.
    private static void Pass(Wanted w, IReadOnlySet<string> trusted, IEnumerable<BaseItem> items)
    {
        var holders = w.Holders();
        foreach (var item in items)
        {
            var held = holders.TryGetValue(item.Path!, out var peers) && peers.Overlaps(trusted);
            Kids.Mark(item, Kids.Shown(held, Kids.Rated(item, Loc)));
        }
    }

    private static (Wanted W, Movie Untrusted, Movie Rated, Movie Unrated) Library()
    {
        var w = Wanted.Of(
            [("stranger", [T("movie/tmdb/1")]), ("friend", [T("movie/tmdb/2"), T("movie/tmdb/3")])],
            new Held());
        return (w, Film("msfp://paired/movie/tmdb/1", "G"), Film("msfp://paired/movie/tmdb/2", "G"), Film("msfp://paired/movie/tmdb/3", null));
    }

    [Fact]
    public void ALimitedUserSeesNothingFromAnUntrustedServer()
    {
        var (w, untrusted, rated, unrated) = Library();
        Pass(w, new HashSet<string>(), [untrusted, rated, unrated]);
        foreach (var item in new[] { untrusted, rated, unrated })
        {
            Assert.False(Sees(item, Kid()));
            Assert.False(Sees(item, Kid(13)));
            Assert.Equal(Kids.Hidden, item.CustomRating);
        }
    }

    [Fact]
    public void ALimitedUserSeesATrustedServersRatedTitlesButNotItsUnratedOnes()
    {
        var (w, untrusted, rated, unrated) = Library();
        Pass(w, new HashSet<string> { "friend" }, [untrusted, rated, unrated]);
        Assert.True(Sees(rated, Kid()));
        Assert.False(Sees(unrated, Kid()));
        Assert.False(Sees(untrusted, Kid()));

        // Within the limit only, as any title.
        var r = Film("msfp://paired/movie/tmdb/2", "R");
        Pass(w, new HashSet<string> { "friend" }, [r]);
        Assert.False(Sees(r, Kid(13)));
        Assert.True(Sees(r, Adult()));

        // Its rating came (Jellyfin's metadata): shown at the next marking.
        unrated.OfficialRating = "PG";
        Pass(w, new HashSet<string> { "friend" }, [unrated]);
        Assert.True(Sees(unrated, Kid(13)));
        Assert.False(Sees(unrated, Kid()));
    }

    [Fact]
    public void AUserWithoutALimitSeesEverythingAsBefore()
    {
        var (w, untrusted, rated, unrated) = Library();
        foreach (var trusted in new[] { new HashSet<string>(), new HashSet<string> { "friend" } })
        {
            Pass(w, trusted, [untrusted, rated, unrated]);
            Assert.All(new[] { untrusted, rated, unrated }, i => Assert.True(Sees(i, Adult())));
        }

        // Their official rating, what clients show, is never touched.
        Assert.Equal("G", untrusted.OfficialRating);
        Assert.Null(unrated.OfficialRating);
    }

    [Fact]
    public void TrustTakenBackHidesAgainAndAnOwnersCustomRatingIsKept()
    {
        var (w, _, rated, unrated) = Library();
        Pass(w, new HashSet<string> { "friend" }, [rated]);
        Assert.Null(rated.CustomRating);
        Pass(w, new HashSet<string>(), [rated]);
        Assert.False(Sees(rated, Kid()));

        // The owner rated an unrated title of a trusted server by hand: it is shown, the rating kept.
        unrated.CustomRating = "G";
        Pass(w, new HashSet<string> { "friend" }, [unrated]);
        Assert.Equal("G", unrated.CustomRating);
        Assert.True(Sees(unrated, Kid()));

        // Nothing changed: nothing to save.
        Assert.False(Kids.Mark(unrated, true));
    }

    [Fact]
    public void ANewStandInIsHiddenUntilMarkedShown()
    {
        var film = Film("msfp://paired/movie/tmdb/2", null);
        Assert.True(Kids.Mark(film, shown: false));
        Assert.Equal(1001, film.InheritedParentalRatingValue);
        Assert.False(Sees(film, Kid()));

        // The highest score of every rating system (XXX, 1000) is below it.
        Assert.False(Sees(film, Kid(1000)));
        Assert.True(Sees(film, Adult()));
    }

    [Fact]
    public void ASeriesAndItsSeasonsAreHeldByTheirEpisodesHolders()
    {
        var w = Wanted.Of(
            [("stranger", [T("series/tmdb/9/s1/e1")]), ("friend", [T("series/tmdb/9/s2/e1")])],
            new Held());
        var h = w.Holders();
        Assert.Equal(["friend", "stranger"], h["msfp://paired/series/tmdb/9"].Order());
        Assert.Equal(["stranger"], h["msfp://paired/series/tmdb/9/s1"]);
        Assert.Equal(["friend"], h["msfp://paired/series/tmdb/9/s2"]);
    }

    [Fact]
    public void PlayIsRefusedFromAnUntrustedServerToALimitedUser()
    {
        var title = new Playable { Path = "msfp://paired/movie/tmdb/1" };
        title.Add("stranger", new VideoTitle { Key = "movie/tmdb/1", Copies = [C("best")] });
        title.Add("friend", new VideoTitle { Key = "movie/tmdb/1", Copies = [C("other")] });
        HandOver.PeerState State(string p) => new(true, false, 0, Trusted: p == "friend");
        HandOver.PeerState Untrusted(string p) => new(true, false, 0);

        // Limited: only the trusted holder, none of them, not held.
        Assert.Equal("friend", HandOver.Choose(title, null, State, trustedOnly: true).Holder.Peer);
        Assert.Equal(HandOver.Failure.NotHeld, HandOver.Choose(title, null, Untrusted, trustedOnly: true).Failure);

        // Busy trusted holder: busy, never the untrusted one.
        HandOver.PeerState Busy(string p) => new(p != "friend", false, 0, Trusted: p == "friend");
        Assert.Equal(HandOver.Failure.Busy, HandOver.Choose(title, null, Busy, trustedOnly: true).Failure);

        // No limit: as before, whatever the trust.
        Assert.Equal(HandOver.Failure.None, HandOver.Choose(title, null, Untrusted).Failure);
        Assert.True(Kids.Limited(Kid()));
        Assert.False(Kids.Limited(Adult()));
    }

    [Fact]
    public void TheGateAtPlayFollowsTheSameRule()
    {
        var film = Film("msfp://paired/movie/tmdb/2", null);
        Assert.False(Kids.MayPlay(Kid(), film, trustedHolder: false, rated: true));
        Assert.False(Kids.MayPlay(Kid(), film, trustedHolder: true, rated: false));
        Assert.True(Kids.MayPlay(Kid(), film, trustedHolder: true, rated: true));
        Assert.True(Kids.MayPlay(Adult(), film, trustedHolder: false, rated: false));

        // No limit but blocking unrated films: an unrated one stays refused
        // at play, as Jellyfin refused it before the plugin rated it hidden.
        var strict = Adult();
        strict.SetPreference(Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockUnratedItems, ["Movie"]);
        Assert.False(Kids.MayPlay(strict, film, trustedHolder: true, rated: false));
        Assert.True(Kids.MayPlay(strict, film, trustedHolder: false, rated: true));
    }

    [Fact]
    public void TrustIsOffByDefaultPerPairingAndPerGroupAndKept()
    {
        var dir = Directory.CreateTempSubdirectory("msfp-trusted-");
        try
        {
            var path = Path.Combine(dir.FullName, "trusted.json");
            var t = new Trusted(NullLogger<Trusted>.Instance, path);
            var direct = Peer("p1");
            var viaGroup = Peer("p2", "g1");
            Assert.False(t.Of(direct) || t.Of(viaGroup));

            var changed = 0;
            t.Changed += (_, _) => changed++;
            t.SetPeer("p1", true);
            t.SetGroup("g1", true);
            t.SetGroup("g1", true);
            Assert.Equal(2, changed);
            Assert.True(t.Of(direct) && t.Of(viaGroup));
            Assert.False(t.Peer("p2"));

            // Read back from its file.
            var again = new Trusted(NullLogger<Trusted>.Instance, path);
            Assert.Equal(["p1", "p2"], again.Of([direct, viaGroup, Peer("p3", "g2")]).Order());

            // Unreadable: nothing trusted.
            File.WriteAllText(path, "{");
            Assert.False(new Trusted(NullLogger<Trusted>.Instance, path).Of(direct));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static PeerView Peer(string id, params string[] groups) =>
        new() { Id = id, Name = id, Address = "https://" + id + ".example.org", Fingerprint = "f", Groups = groups };

    // Jellyfin's rating lookup as far as these tests go: a number is a
    // score (LocalizationManager.GetRatingScore, 12.0 to 12.4), a few US
    // ratings, the rest unknown.
    public class Ratings : DispatchProxy
    {
        public static readonly ILocalizationManager Instance = Make();

        private static ILocalizationManager Make() => Create<ILocalizationManager, Ratings>();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(ILocalizationManager.GetRatingScore))
            {
                throw new NotSupportedException(targetMethod?.Name);
            }

            var rating = ((string)args![0]!).TrimEnd('+');
            if (int.TryParse(rating, out var n))
            {
                return new ParentalRatingScore(n, null);
            }

            return rating switch
            {
                "G" => new ParentalRatingScore(0, 0),
                "PG" => new ParentalRatingScore(10, 0),
                "PG-13" => new ParentalRatingScore(13, 0),
                "R" => new ParentalRatingScore(17, 0),
                "XXX" => new ParentalRatingScore(1000, null),
                _ => null,
            };
        }
    }
}
