using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Msfp.Playback;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Msfp.Protocol;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// What a viewer's device needs made of a copy's picture, for the paired
/// server to convert it (the PeersConvert setting): the bitrate and height
/// it is made within, and the audio track played.
/// </summary>
/// <param name="Kbps">The most the stream may take, kbit/s, a whole 1,000.</param>
/// <param name="MaxHeight">The tallest picture (one of MSFP's heights); 0 for the copy's own.</param>
/// <param name="AudioTrack">The audio track's ID; "" for the copy's default.</param>
internal sealed record PeerConversion(int Kbps, int MaxHeight, string AudioTrack)
{
    // The reasons that make Jellyfin convert the picture itself; the others
    // (the container, the audio) leave it as it is.
    private const TranscodeReason Picture = TranscodeReason.VideoProfileNotSupported | TranscodeReason.VideoRangeTypeNotSupported
        | TranscodeReason.VideoLevelNotSupported | TranscodeReason.VideoResolutionNotSupported | TranscodeReason.VideoBitDepthNotSupported
        | TranscodeReason.VideoFramerateNotSupported | TranscodeReason.VideoRotationNotSupported | TranscodeReason.RefFramesNotSupported
        | TranscodeReason.AnamorphicVideoNotSupported | TranscodeReason.InterlacedVideoNotSupported | TranscodeReason.VideoBitrateNotSupported
        | TranscodeReason.ContainerBitrateExceedsLimit;

    /// <summary>
    /// What a device needs of a copy, by Jellyfin's own decision on the
    /// copy's source as a plain file; null when the paired server isn't
    /// asked: the device plays the picture as it is (the container and the
    /// audio alone are changed here, which costs little), it doesn't take
    /// H.264, its bitrate limit is under what MSFP can ask, or the subtitle
    /// picked must be drawn into the picture, which is done here.
    /// </summary>
    /// <param name="source">The source, this call's own (Jellyfin changes it), its default tracks set for the user.</param>
    /// <param name="copy">The copy.</param>
    /// <param name="tracks">The copy's track IDs by their Index in the source.</param>
    /// <param name="options">The request's options, without the source.</param>
    /// <param name="transcoder">What this server's ffmpeg can do.</param>
    /// <param name="log">A log for Jellyfin's decision.</param>
    internal static PeerConversion? Of(MediaSourceInfo source, Copy copy, IReadOnlyDictionary<int, string> tracks, MediaOptions options, ITranscoderSupport transcoder, ILogger log)
    {
        if (copy.Video is not { } v || !options.AllowVideoStreamCopy)
        {
            // Asked not to copy the picture: Jellyfin converts whatever it reads.
            return null;
        }

        options.MediaSources = [source];
        options.EnableDirectStream = false; // As Jellyfin's PlaybackInfo does.
        if (new StreamBuilder(transcoder, log).GetOptimalVideoStream(options) is not { PlayMethod: PlayMethod.Transcode } made
            || !made.VideoCodecs.Contains("h264", StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var codecPlayed = made.VideoCodecs.Contains(v.Codec, StringComparer.OrdinalIgnoreCase);
        if ((made.TranscodeReasons & Picture) == 0 && (codecPlayed || (made.TranscodeReasons & TranscodeReason.VideoCodecNotSupported) == 0))
        {
            return null;
        }

        if (made.SubtitleStreamIndex is { } si and >= 0 && source.MediaStreams.FirstOrDefault(s => s.Index == si) is not null
            && (made.SubtitleDeliveryMethod == SubtitleDeliveryMethod.Encode || made.AlwaysBurnInSubtitleWhenTranscoding))
        {
            return null;
        }

        var height = HeightWithin(v, made, options.GetMaxBitrate(false), source.Bitrate);
        var kbps = Orders.DefaultKbps(height > 0 ? Math.Min(height, v.Height) : v.Height);
        if (options.GetMaxBitrate(false) is > 0 and var limit)
        {
            kbps = (int)Math.Min(kbps, limit / 1000);
        }

        if (source.Bitrate is > 0 and var bps)
        {
            // No more than the copy's own rate is worth in H.264.
            var worth = v.Codec switch { "h264" => 1.0, "hevc" or "vp9" => 1.7, "av1" => 2.0, _ => 1.0 };
            kbps = (int)Math.Min(kbps, Math.Ceiling(bps * worth / 1_000_000) * 1000);
        }

        kbps = kbps / 1000 * 1000;
        var audio = made.AudioStreamIndex is { } ai && tracks.TryGetValue(ai, out var track) && track.StartsWith('a') ? track : string.Empty;
        return kbps < 1000 ? null : new PeerConversion(kbps, height, audio);
    }

    // The height asked: within the device's largest picture and H.264 level,
    // and what its bitrate limit carries (Jellyfin's own table); 0 when that
    // is the copy's.
    private static int HeightWithin(VideoStream v, StreamInfo made, long? limit, int? bitrate)
    {
        double height = v.Height;
        if (made.MaxHeight is > 0 and var mh)
        {
            height = Math.Min(height, mh);
        }

        var perWidth = v.Width > 0 ? (double)v.Height / v.Width : 9.0 / 16;
        if (made.MaxWidth is > 0 and var mw)
        {
            height = Math.Min(height, mw * perWidth);
        }

        if (made.GetTargetVideoLevel("h264") is > 0 and < 50)
        {
            height = Math.Min(height, 1080);
        }

        if (limit is > 0 and var l)
        {
            var most = (int)Math.Min(l, int.MaxValue);
            var size = ResolutionNormalizer.Normalize(bitrate, most, most, null, null, null);
            if (size.MaxWidth is > 0 and var w)
            {
                height = Math.Min(height, w * perWidth);
            }
        }

        return height < v.Height ? Video.StepHeight((int)Math.Round(height)) : 0;
    }
}
