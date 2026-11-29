using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Msfp.Playback;
using Jellyfin.Plugin.Msfp.Viewing;
using Msfp;
using Xunit;
using Copy = Msfp.Protocol.Copy;
using CopyAudio = Msfp.Protocol.CopyAudio;

namespace Jellyfin.Plugin.Msfp.Tests;

/// <summary>The fixes of the 2026-11-29 reviews (plugin-review, plugin-security-review).</summary>
public class ReviewFixesTests
{
    // ---- The owner's season images (review 1) ----

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "msfp-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public void TheOwnersSeasonImageIsPutBackAfterJellyfinWritesOverIt()
    {
        var root = TempDir();
        try
        {
            var series = Path.Combine(root, "Severance (2022)");
            Directory.CreateDirectory(series);
            var poster = Path.Combine(series, "season03-poster.jpg");
            File.WriteAllText(poster, "the owner's poster");
            var then = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(poster, then);
            File.WriteAllText(Path.Combine(series, "season02-poster.jpg"), "season 2, not this one's");
            File.SetLastWriteTimeUtc(Path.Combine(series, "season02-poster.jpg"), then);

            var copies = new SeasonImages(Path.Combine(root, "store"));
            copies.Keep(series, 3, new HashSet<string>(), DateTime.UtcNow);

            // Jellyfin writes over it (FileMode.Create), the plugin moves its file out.
            File.WriteAllText(poster, "TMDB's poster");
            File.Move(poster, Path.Combine(root, "moved.jpg"));
            Assert.True(copies.Restore(poster));
            Assert.Equal("the owner's poster", File.ReadAllText(poster));
            Assert.Equal(then, File.GetLastWriteTimeUtc(poster));

            // Never over a file that's there again, nor one never copied.
            Assert.False(copies.Restore(poster));
            Assert.False(copies.Restore(Path.Combine(series, "season02-poster.jpg")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void JellyfinsOwnWritesAreNeverTakenForTheOwners()
    {
        var root = TempDir();
        try
        {
            var series = Path.Combine(root, "s");
            Directory.CreateDirectory(series);
            var store = Path.Combine(root, "store");
            var copies = new SeasonImages(store);

            // Just written (Jellyfin's, about to be moved), or pointed to by
            // the plugin's season (Jellyfin's, a move missed it): not copied.
            var fresh = Path.Combine(series, "season01-poster.jpg");
            File.WriteAllText(fresh, "Jellyfin's");
            var pointed = Path.Combine(series, "season01-fanart.jpg");
            File.WriteAllText(pointed, "Jellyfin's too");
            File.SetLastWriteTimeUtc(pointed, DateTime.UtcNow.AddHours(-1));
            copies.Keep(series, 1, new HashSet<string> { pointed }, DateTime.UtcNow);
            File.Delete(fresh);
            File.Delete(pointed);
            Assert.False(copies.Restore(fresh));
            Assert.False(copies.Restore(pointed));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ACopyFollowsTheOwnersChangesAndGoesWithTheirFile()
    {
        var root = TempDir();
        try
        {
            var series = Path.Combine(root, "s");
            Directory.CreateDirectory(series);
            var store = Path.Combine(root, "store");
            var copies = new SeasonImages(store);
            var banner = Path.Combine(series, "season04-banner.png");
            File.WriteAllText(banner, "v1");
            File.SetLastWriteTimeUtc(banner, DateTime.UtcNow.AddDays(-2));
            copies.Keep(series, 4, new HashSet<string>(), DateTime.UtcNow);

            // The owner's tool replaced it: the new one is copied.
            File.WriteAllText(banner, "v2, longer");
            File.SetLastWriteTimeUtc(banner, DateTime.UtcNow.AddDays(-1));
            copies.Keep(series, 4, new HashSet<string>(), DateTime.UtcNow);
            File.Delete(banner);
            Assert.True(copies.Restore(banner));
            Assert.Equal("v2, longer", File.ReadAllText(banner));
            Assert.Single(Directory.GetFiles(store, "*.png"));

            // The owner removed it: its copy goes.
            File.Delete(banner);
            copies.Keep(series, 4, new HashSet<string>(), DateTime.UtcNow);
            Assert.False(copies.Restore(banner));
            Assert.Empty(Directory.GetFiles(store, "*.png"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    // ---- User data moved onto the owner's item (review 6) ----

    private static UserData Row(Guid user, bool played = false, int count = 0, long position = 0, DateTime? last = null, bool favourite = false) => new()
    {
        CustomDataKey = "Series-tmdb-95396",
        ItemId = Guid.NewGuid(),
        Item = null,
        UserId = user,
        User = null,
        Played = played,
        PlayCount = count,
        PlaybackPositionTicks = position,
        LastPlayedDate = last,
        IsFavorite = favourite,
    };

    [Fact]
    public void ClashingRowsMergeTheMostWatchedAndTheLatestPosition()
    {
        var user = Guid.NewGuid();
        var kept = Row(user, played: false, count: 1, position: 100, last: new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        var other = Row(user, played: true, count: 3, position: 900, last: new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc), favourite: true);
        UserDataMerge.Into(kept, other);
        Assert.True(kept.Played);
        Assert.Equal(3, kept.PlayCount);
        Assert.Equal(900, kept.PlaybackPositionTicks);
        Assert.Equal(new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc), kept.LastPlayedDate);
        Assert.True(kept.IsFavorite);

        // The kept row played later: its position stays, the counts merge.
        var later = Row(user, count: 2, position: 50, last: new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc));
        UserDataMerge.Into(later, Row(user, played: true, count: 5, position: 700, last: new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal((true, 5, 50L), (later.Played, later.PlayCount, later.PlaybackPositionTicks));
        Assert.Equal(new DateTime(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc), later.LastPlayedDate);

        // A favourite on the owner's alone stays one.
        var fav = Row(user, favourite: true);
        UserDataMerge.Into(fav, Row(user));
        Assert.True(fav.IsFavorite);
    }

    // ---- A transcode's place when replaced (review 11) ----

    [Fact]
    public void APlaceIsGivenBackOnceWhateverEndsFirst()
    {
        // The replacing play refused while the old one goes on: its again.
        var place = new TranscodePlace();
        Assert.True(place.TakeOver());
        Assert.False(place.TakeOver());
        Assert.True(place.GiveBack());
        Assert.True(place.End());

        // The old one ended while the replacing play was refused: the
        // replacing play gives it (GiveBack false), the old one doesn't.
        place = new TranscodePlace();
        Assert.True(place.TakeOver());
        Assert.False(place.End());
        Assert.False(place.GiveBack());

        // The old one ended before: no take-over (it gave its place).
        place = new TranscodePlace();
        Assert.True(place.End());
        Assert.False(place.TakeOver());
        Assert.False(place.End());
    }

    // ---- The plain file's bytes (security 1, 2) ----

    [Theory]
    [InlineData("video/x-matroska", "video/x-matroska")]
    [InlineData("video/matroska", "video/x-matroska")]
    [InlineData("audio/x-matroska", "audio/x-matroska")]
    [InlineData("video/mp4", "video/mp4")]
    [InlineData("video/mp2t", "video/mp2t")]
    [InlineData("text/html", "application/octet-stream")]
    [InlineData("image/svg+xml", "application/octet-stream")]
    [InlineData("application/vnd.apple.mpegurl", "application/octet-stream")]
    public void TheFileIsServedAsThePluginsMapSays(string declared, string served) =>
        Assert.Equal(served, FileGuard.FileType(declared));

    [Fact]
    public void TheFirstBytesMustBeOfTheContainer()
    {
        byte[] Mp4() => [0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m'];
        Assert.True(FileGuard.Matches("mp4", Mp4(), false));
        Assert.True(FileGuard.Matches("mkv", new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 1, 2, 3, 4, 5, 6, 7, 8 }, false));
        Assert.False(FileGuard.Matches("mkv", Mp4(), false));
        Assert.False(FileGuard.Matches("mp4", new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 1, 2, 3, 4, 5, 6, 7, 8 }, false));

        // MPEG-TS: two packets' sync bytes.
        var ts = new byte[189];
        ts[0] = ts[188] = 0x47;
        Assert.True(FileGuard.Matches("ts", ts, false));
        ts[188] = 0;
        Assert.False(FileGuard.Matches("ts", ts, false));
        Assert.Null(FileGuard.Matches("ts", ts.AsSpan(0, 100), false));

        // Too few yet: wait; at the end, as it is.
        Assert.Null(FileGuard.Matches("mp4", Mp4().AsSpan(0, 6), false));
        Assert.False(FileGuard.Matches("mp4", Mp4().AsSpan(0, 6), true));
    }

    [Theory]
    [InlineData("#EXTM3U\n#EXT-X-VERSION:3\nhttp://192.168.1.1/cgi?x=.ts\n")]
    [InlineData("﻿#EXTM3U\n")]
    [InlineData("  \n#EXTINF:10,\n")]
    [InlineData("ffconcat version 1.0\nfile http://169.254.169.254/x\n")]
    [InlineData("<?xml version=\"1.0\"?><MPD></MPD>")]
    [InlineData("v=0\no=- 0 0 IN IP4 10.0.0.1\n")]
    public void APlaylistIsRefusedWhateverTheContainer(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text.PadRight(200));
        foreach (var container in new string?[] { "mkv", "mp4", "ts", "avi", null })
        {
            Assert.False(FileGuard.Matches(container, bytes, false));
        }
    }

    [Fact]
    public void AContainerThePluginDoesntKnowIsCheckedForPlaylistsAlone() =>
        Assert.True(FileGuard.Matches(null, Encoding.ASCII.GetBytes("RIFF....something else entirely"), false));

    private sealed class Recorded : IResponseSink
    {
        public (int Status, string Type, long Length, string Range)? Started { get; private set; }

        public MemoryStream Body { get; } = new();

        public void Start(int status, string contentType, long length, string contentRange) => Started = (status, contentType, length, contentRange);

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            Assert.NotNull(Started);
            Body.Write(data.Span);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task AFileIsHeldUntilItsFirstBytesAreChecked()
    {
        var inner = new Recorded();
        var sink = new GuardedSink(inner, "video/x-matroska", "mkv");
        sink.Start(200, "text/html", 16, string.Empty);
        Assert.Null(inner.Started);
        await sink.WriteAsync(new byte[] { 0x1A, 0x45 }, CancellationToken.None);
        Assert.Null(inner.Started);
        await sink.WriteAsync(new byte[] { 0xDF, 0xA3, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 }, CancellationToken.None);
        Assert.Equal((200, "video/x-matroska", 16L, string.Empty), inner.Started);
        await sink.WriteAsync(new byte[] { 13 }, CancellationToken.None);
        await sink.CompleteAsync(CancellationToken.None);
        Assert.Equal(17, inner.Body.Length);

        // A playlist: nothing sent, refused.
        inner = new Recorded();
        sink = new GuardedSink(inner, "video/x-matroska", "mkv");
        sink.Start(206, "application/vnd.apple.mpegurl", 300, "bytes 0-299/300");
        await Assert.ThrowsAsync<FileRefusedException>(async () => await sink.WriteAsync(Encoding.ASCII.GetBytes("#EXTM3U\n#EXTINF:10,\nhttp://10.0.0.1/a.ts\n"), CancellationToken.None));
        Assert.Null(inner.Started);

        // A range further in: passed, as the plugin's type.
        inner = new Recorded();
        sink = new GuardedSink(inner, "video/x-matroska", "mkv");
        sink.Start(206, "text/html", 10, "bytes 100-109/300");
        Assert.Equal("video/x-matroska", inner.Started?.Type);
        await sink.WriteAsync(new byte[10], CancellationToken.None);
        Assert.Equal(10, inner.Body.Length);

        // A file shorter than the check: checked at its end.
        inner = new Recorded();
        sink = new GuardedSink(inner, "video/x-matroska", "mkv");
        sink.Start(200, string.Empty, 4, string.Empty);
        await sink.WriteAsync(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }, CancellationToken.None);
        Assert.Null(inner.Started);
        await sink.CompleteAsync(CancellationToken.None);
        Assert.Equal(4, inner.Body.Length);
    }

    // ---- A subtitle track's bounds (security 3) ----

    [Fact]
    public void ATracksPartsAreBounded()
    {
        Assert.Equal(1, Subtitles.PartsOf(0));
        Assert.Equal(1, Subtitles.PartsOf(-5));
        Assert.Equal(30, Subtitles.PartsOf(60 * 60_000));
        Assert.Equal(Subtitles.MaxParts, Subtitles.PartsOf(100L * 24 * 3600 * 1000));
        Assert.Equal(16L << 20, Subtitles.MaxText);
        Assert.Equal(128L << 20, Subtitles.MaxPictures);
    }

    [Fact]
    public async Task ATracksBytesTogetherAreBounded()
    {
        var budget = new Subtitles.Budget(10);
        var a = new Subtitles.MemorySink(budget);
        var b = new Subtitles.MemorySink(budget);
        await a.WriteAsync(new byte[6], CancellationToken.None);
        await b.WriteAsync(new byte[4], CancellationToken.None);
        Assert.False(budget.Over);
        await Assert.ThrowsAsync<Subtitles.TooLargeException>(async () => await a.WriteAsync(new byte[1], CancellationToken.None));
        Assert.True(budget.Over);
    }

    // ---- Jellyfin's log of a job (review 5) ----

    [Fact]
    public void ACommandLineIsReadInJellyfinsLogOfItsJob()
    {
        const string Stem = "0123456789abcdef0123456789abcdef";
        var log = "{\"Protocol\":\"Http\",\"Id\":\"x\"}\n\n/usr/lib/jellyfin-ffmpeg/ffmpeg -analyzeduration 200M -i \"http://127.0.0.1:8096/Msfp/File/t\" -map 0:0 -map 0:1 -codec:v:0 copy -codec:a:0 copy -f hls \"/cache/transcodes/"
            + Stem + ".m3u8\"\n\nffmpeg version 7.1\n";
        var args = DeliveryRules.CommandLineIn(log, "/usr/lib/jellyfin-ffmpeg/ffmpeg", Stem);
        Assert.NotNull(args);
        Assert.StartsWith("-analyzeduration", args, StringComparison.Ordinal);
        Assert.True(Made.Parse(args!).VideoCopied);

        // Another delivery's job, another encoder: none.
        Assert.Null(DeliveryRules.CommandLineIn(log, "/usr/lib/jellyfin-ffmpeg/ffmpeg", "fedcba9876543210fedcba9876543210"));
        Assert.Null(DeliveryRules.CommandLineIn(log, "/usr/bin/ffmpeg", Stem));
        Assert.Null(DeliveryRules.CommandLineIn(log, string.Empty, Stem));
    }

    [Fact]
    public void JellyfinNotSeenStartingIsADeliveryRefusedNotBusy()
    {
        // Asked again lower (a transcode) rather than the server counted busy.
        Assert.Equal(MsfpError.DeliveryRefused, new DeliveryRefusedException("not-started").ToMsfp().Code);
        Assert.Equal(MsfpError.DeliveryRefused, new DeliveryRefusedException("first-segment-failed").ToMsfp().Code);
    }

    // ---- The viewer's side: a replaced playback, the user (review 12, security lows) ----

    private static Copy C() => new("c1", 60_000, "video/matroska", 1000, "e1", [new CopyAudio("a1", "aac")]);

    [Fact]
    public void APlayDroppedBeforeItOpensHandsItsReplacedPlaybackBackOnce()
    {
        var now = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        var tokens = new PlayTokens(() => now);
        var dropped = new List<string>();
        tokens.Dropped = t => dropped.Add(PlayTokens.TakeReplaced(t)?.Playback.Id ?? "none");
        var play = tokens.Mint(Guid.NewGuid(), Guid.NewGuid(), "p", "k", C(), Way.Hls);
        play.Replaced = (new RemotePlayback { Id = "old", Peer = "p" }, 5000);

        // Never opened: it lapses, its replaced playback handed back.
        now += PlayTokens.Lapse + TimeSpan.FromSeconds(1);
        tokens.Sweep();
        Assert.Equal(["old"], dropped);

        // Dropped again: nothing more.
        tokens.Drop(play);
        Assert.Equal(["old"], dropped);
        Assert.Null(PlayTokens.TakeReplaced(play));
    }

    [Fact]
    public void AReportOfAnotherUsersHandleFindsNothing()
    {
        var tokens = new PlayTokens();
        var user = Guid.NewGuid();
        var item = Guid.NewGuid();
        var play = tokens.Mint(user, item, "p", "k", C(), Way.File);
        Assert.Same(play, tokens.OfHandle(play.Handle, user, item));
        Assert.Null(tokens.OfHandle(play.Handle, Guid.NewGuid(), item));
    }

    [Fact]
    public void AUserWithoutMediaPlaybackPlaysNothingOfPairedServers()
    {
        var user = new User("viewer", "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "Jellyfin.Server.Implementations.Users.DefaultPasswordResetProvider");
        user.AddDefaultPermissions();
        Assert.True(HandOverFilter.MayPlay(user));
        user.SetPermission(PermissionKind.EnableMediaPlayback, false);
        Assert.False(HandOverFilter.MayPlay(user));
    }
}
