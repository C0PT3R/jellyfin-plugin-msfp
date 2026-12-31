using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Msfp.Viewing;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging.Abstractions;
using Msfp;
using Xunit;
using Copy = Msfp.Protocol.Copy;
using CopyAudio = Msfp.Protocol.CopyAudio;
using CopySubtitle = Msfp.Protocol.CopySubtitle;
using ServedSubtitle = Msfp.Protocol.ServedSubtitle;
using Limits = Msfp.Limits;
using VideoStream = Msfp.Protocol.VideoStream;

namespace Jellyfin.Plugin.Msfp.Tests;

/// <summary>
/// The PeersConvert setting: when the paired server is asked to convert a
/// copy for the viewer's device, what it is asked, and how Jellyfin is told
/// of the stream it makes.
/// </summary>
public class PeerConversionTests
{
    private sealed class Ffmpeg : ITranscoderSupport
    {
        public bool CanEncodeToAudioCodec(string codec) => true;

        public bool CanEncodeToSubtitleCodec(string codec) => true;

        public bool CanExtractSubtitles(string codec) => true;
    }

    // An hour at the bitrate given, its picture s0, two audio tracks and three subtitle tracks.
    private static Copy C(string codec = "hevc", int width = 1920, int height = 1080, int kbps = 8000, string audio = "aac") =>
        new("x", 3_600_000, "video/matroska", kbps * 1000L / 8 * 3600, "ex", [new CopyAudio("a1", audio) { Default = true, Channels = 2, Language = "en" }, new CopyAudio("a2", "aac") { Channels = 2, Language = "fr" }])
        {
            Video = new VideoStream(codec, width, height),
            SubtitleTracks = [new CopySubtitle("s3", "subrip") { Language = "en" }, new CopySubtitle("s4", "hdmv_pgs_subtitle") { Language = "en" }, new CopySubtitle("s5", "ass") { Language = "en" }],
        };

    private static MediaSourceInfo Source(Copy c) => new()
    {
        Id = "id",
        Protocol = MediaProtocol.Http,
        Container = "mkv",
        Bitrate = StandInStreams.Bitrate(c),
        RunTimeTicks = c.DurationMs * TimeSpan.TicksPerMillisecond,
        SupportsDirectPlay = true,
        SupportsDirectStream = true,
        SupportsTranscoding = true,
        MediaStreams = StandInStreams.Of(c, _ => null, _ => string.Empty).Streams,
    };

    // A browser's: H.264 and AAC in MKV as they are, else H.264 in HLS; text subtitles beside.
    private static DeviceProfile Browser(string transcodesTo = "h264", params ProfileCondition[] h264) => new()
    {
        MaxStreamingBitrate = 120_000_000,
        DirectPlayProfiles = [new DirectPlayProfile { Type = DlnaProfileType.Video, Container = "mkv", VideoCodec = "h264", AudioCodec = "aac" }],
        TranscodingProfiles = [new TranscodingProfile { Type = DlnaProfileType.Video, Container = "ts", Protocol = MediaStreamProtocol.hls, VideoCodec = transcodesTo, AudioCodec = "aac", Context = EncodingContext.Streaming }],
        CodecProfiles = h264.Length == 0 ? [] : [new CodecProfile { Type = CodecType.Video, Codec = "h264", Conditions = h264 }],
        SubtitleProfiles = [new SubtitleProfile { Format = "vtt", Method = SubtitleDeliveryMethod.External }],
    };

    private static PeerConversion? Need(Copy c, DeviceProfile? profile = null, int? limit = null, int? audio = null, int? subtitle = -1, bool copying = true) =>
        PeerConversion.Of(Source(c), c, StandIns.TracksOf(c), new MediaOptions
        {
            Context = EncodingContext.Streaming,
            ItemId = Guid.NewGuid(),
            Profile = profile ?? Browser(),
            MediaSourceId = "id",
            AudioStreamIndex = audio,
            SubtitleStreamIndex = subtitle,
            MaxBitrate = limit,
            AllowVideoStreamCopy = copying,
        }, new Ffmpeg(), NullLogger.Instance);

    [Fact]
    public void NotAskedWhenTheDevicePlaysThePicture()
    {
        Assert.Null(Need(C("h264")));
        Assert.Null(Need(C("h264"), limit: 20_000_000));

        // The audio or the container alone: changed here, the picture copied.
        Assert.Null(Need(C("h264", audio: "dts")));
        var mp4 = Browser();
        mp4.DirectPlayProfiles[0].Container = "mp4";
        Assert.Null(Need(C("h264"), mp4));

        // Played inside HLS though not in the file's container: copied too.
        Assert.Null(Need(C("hevc"), Browser("hevc,h264")));
    }

    [Fact]
    public void AskedForACodecTheDeviceDoesntPlay()
    {
        var need = Need(C("hevc", kbps: 4000));
        Assert.NotNull(need);
        Assert.Equal("a1", need.AudioTrack);
        Assert.Equal(0, need.MaxHeight);

        // No more than the copy is worth in H.264 (4,000 × 1.7), nor than its height needs.
        Assert.Equal(7000, need.Kbps);
        Assert.Equal(16_000, Need(C("hevc", kbps: 40_000))!.Kbps);
    }

    [Fact]
    public void AskedForALowerQualityWithinIt()
    {
        var need = Need(C("h264"), limit: 2_500_000);
        Assert.NotNull(need);
        Assert.Equal(2000, need.Kbps);
        Assert.Equal(480, need.MaxHeight);

        // The device's level: 1080 lines at most.
        var level = new ProfileCondition(ProfileConditionType.LessThanEqual, ProfileConditionValue.VideoLevel, "41");
        Assert.Equal(1080, Need(C("hevc", 3840, 2160, 40_000), Browser("h264", level))!.MaxHeight);
        Assert.Equal(0, Need(C("hevc", 3840, 2160, 40_000))!.MaxHeight);

        // Below MSFP's lowest: here.
        Assert.Null(Need(C("h264"), limit: 700_000));
    }

    [Fact]
    public void ConvertedHereWhenThePairedServerCantHelp()
    {
        // The picture may not be copied: Jellyfin converts whatever it reads.
        Assert.Null(Need(C("hevc"), copying: false));

        // The device takes no H.264.
        Assert.Null(Need(C("hevc"), Browser("vp9")));

        // A subtitle drawn into the picture (PGS, for a browser); a text one isn't.
        var tracks = StandIns.TracksOf(C());
        Assert.Null(Need(C(), subtitle: tracks.First(t => t.Value == "s4").Key));
        Assert.NotNull(Need(C(), subtitle: tracks.First(t => t.Value == "s3").Key));
    }

    [Fact]
    public void TheAudioTrackPicked()
    {
        var index = StandIns.TracksOf(C()).First(t => t.Value == "a2").Key;
        Assert.Equal("a2", Need(C(), audio: index)!.AudioTrack);
    }

    [Fact]
    public void WhatThePairedServerIsAsked()
    {
        var holder = new Holder("p", "movie/tmdb/603", [C()]);
        var file = new HandOver.Choice(holder, holder.Best, Way.File, null);
        var asked = HandOver.Converted(file, new PeerConversion(6000, 720, "a2"), new HandOver.PeerState(true, false, 0), c => c == "aac");
        Assert.Equal(Way.Hls, asked.Way);
        Assert.Equal("transcode", asked.Asked!.Delivery);
        Assert.Equal("a2", asked.Asked.AudioTrack);
        Assert.Equal(("h264", 720, 6000, "copy"), (asked.Asked.Transcode!.VideoCodec, asked.Asked.Transcode.MaxHeight, asked.Asked.Transcode.MaxBitrateKbps, asked.Asked.Transcode.AudioCodec));

        // The pairing's cap still holds.
        var capped = HandOver.Converted(file, new PeerConversion(6000, 720, "a2"), new HandOver.PeerState(true, false, 4000), _ => false);
        Assert.Equal(4000, capped.Asked!.Transcode!.MaxBitrateKbps);
        Assert.Equal("aac", capped.Asked.Transcode.AudioCodec);
    }

    [Fact]
    public void AServerLendingNoTranscodeIsntAsked()
    {
        Assert.False(RemotePlays.State("a", new Limits { Streams = 2, Transcodes = 0 }, 0, false, false).Converts);
        Assert.True(RemotePlays.State("a", new Limits { Streams = 2, Transcodes = 1 }, 0, false, false).Converts);
        Assert.True(RemotePlays.State("a", null, 0, false, false).Converts);
    }

    // The stream's own two come first of those without a path (Jellyfin's
    // ffmpeg finds a stream by its place), each track at the stand-in's Index.
    [Fact]
    public void TheConvertedSourceListsEveryTrackAtItsIndex()
    {
        var copy = C("hevc", 3840, 2160);
        var tracks = StandIns.TracksOf(copy);
        var conversion = new PeerConversion(6000, 720, "a2");
        var play = new PlayTokens().Mint(Guid.NewGuid(), Guid.NewGuid(), "p", "k", copy, Way.Hls,
            HandOver.HlsAsk("k", copy, 0, false, "a2", _ => false, conversion), tracks, conversion);
        var playback = new RemotePlayback
        {
            Id = "r", Peer = "p", Method = "transcode", Protocol = "hls", AudioTrack = "a2", MaxBitrateKbps = 6000,
            Subtitles = [new ServedSubtitle("s3", "text"), new ServedSubtitle("s4", "picture")],
        };
        var source = RemotePlays.HlsSource(new Movie { Id = Guid.NewGuid() }, play, playback, "http://127.0.0.1:8096");
        Assert.Equal(play.Handle, source.Id);

        // Each at the place its Index says: jellyfin-web looks there.
        Assert.Equal(Enumerable.Range(0, source.MediaStreams.Count), source.MediaStreams.Select(s => s.Index));
        var listed = source.MediaStreams.Where(s => s.Type != MediaStreamType.Data).ToList();
        Assert.Equal(tracks.Keys.Order(), listed.Select(s => s.Index));
        var inStream = source.MediaStreams.Where(s => s.Path is null).ToList();
        Assert.Equal((MediaStreamType.Video, "h264", 1280, 720), (inStream[0].Type, inStream[0].Codec, inStream[0].Width!.Value, inStream[0].Height!.Value));
        Assert.True(inStream[0].BitRate < 6_000_000);
        Assert.Equal("a2", tracks[inStream[1].Index]);
        Assert.Equal(2, inStream.Count);

        // Text beside; PGS and ASS only by going back to the file.
        var subtitles = listed.Where(s => s.Type == MediaStreamType.Subtitle).ToDictionary(s => tracks[s.Index]);
        Assert.True(subtitles["s3"].IsExternal);
        Assert.All(new[] { "s4", "s5" }, id => Assert.False(subtitles[id].IsExternal || subtitles[id].SupportsExternalStream));
    }
    // Under the pairing's cap the plain file can't be had: PGS comes beside,
    // as PGS, from disk.
    [Fact]
    public void UnderACapPgsIsBesideFromDisk()
    {
        var copy = C("hevc", 3840, 2160);
        var play = new PlayTokens().Mint(Guid.NewGuid(), Guid.NewGuid(), "p", "k", copy, Way.Hls, HandOver.HlsAsk("k", copy, 2000, false, "a1", _ => false), StandIns.TracksOf(copy));
        var playback = new RemotePlayback
        {
            Id = "r", Peer = "p", Method = "transcode", Protocol = "hls", AudioTrack = "a1", MaxBitrateKbps = 2000,
            Subtitles = [new ServedSubtitle("s3", "text"), new ServedSubtitle("s4", "picture")],
        };
        var beside = RemotePlays.HlsSource(new Movie { Id = Guid.NewGuid() }, play, playback, "http://127.0.0.1:8096").MediaStreams.Where(s => s.IsExternal).ToList();
        Assert.Equal(["webvtt", "PGSSUB"], beside.Select(s => s.Codec));
        Assert.StartsWith("http://", beside[0].Path, StringComparison.Ordinal);
        Assert.Equal(PictureFiles.Of(play, "s4", drawn: true), beside[1].Path);
        Assert.False(beside[1].IsTextSubtitleStream);

        // The size its playlist gives, where Jellyfin draws it.
        var size = RemotePlays.SizeIn("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2000000,CODECS=\"avc1.64001F,mp4a.40.2\",RESOLUTION=1280x720,VIDEO-RANGE=SDR\nv0.m3u8\n");
        Assert.Equal((1280, 720), size);
        Assert.Null(RemotePlays.SizeIn("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=2000000\nv0.m3u8\n"));
        var video = RemotePlays.HlsSource(new Movie { Id = Guid.NewGuid() }, play, playback, "http://127.0.0.1:8096", size).MediaStreams.Single(s => s.Type == MediaStreamType.Video);
        Assert.Equal((1280, 720), (video.Width!.Value, video.Height!.Value));
    }
}
