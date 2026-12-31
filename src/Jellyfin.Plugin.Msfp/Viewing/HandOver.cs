using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Globalization;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Msfp;
using Msfp.Protocol;
using PlayRequest = Msfp.PlayRequest;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// The hand-over of a paired server's title to Jellyfin, at PlaybackInfo
/// (migration plan 4.2): everything that can fail is decided here, because
/// after it Jellyfin has handed the client its source. The paired server
/// holding the copy is chosen (the best copy first, or the one picked, on a
/// server with a stream free by its limits and this server's count; all
/// busy: Jellyfin's own "too many streams" answer), and the way: the copy
/// read as a plain file behind a per-play token (<see cref="PlayToken"/>),
/// which Jellyfin's decision engine judges as a local file, or the paired
/// server's HLS as Jellyfin's live stream where a plain file can't be had
/// (a copy of several parts, a server that refused delivery file before)
/// or shouldn't be (its bitrate above the pairing's cap: the paired server
/// converts it, decision 7).
/// </summary>
internal static partial class HandOver
{
    /// <summary>Why no play could be made.</summary>
    internal enum Failure
    {
        None,

        /// <summary>No paired server holds the title now.</summary>
        NotHeld,

        /// <summary>Every paired server holding it is busy (by its limits, our count, or a recent refusal as busy).</summary>
        Busy,
    }

    /// <summary>A choice: the holder, the copy, the way, and for HLS what to ask.</summary>
    internal sealed record Choice(Holder Holder, Copy Copy, Way Way, PlayRequest? Asked, Failure Failure = Failure.None, PeerConversion? Conversion = null)
    {
        public static Choice Failed(Failure f) => new(null!, null!, Way.File, null, f);
    }

    /// <summary>What is known of a paired server for a choice.</summary>
    /// <param name="Free">A stream is free on it: its limits and our count of plays on it, and no recent busy answer.</param>
    /// <param name="RefusedFile">It refused delivery file since its catalog was last read.</param>
    /// <param name="CapKbps">The pairing's bitrate cap (its limits for us); 0 for none.</param>
    /// <param name="Down">It didn't answer lately (its last reading, or a play, failed that way), and hasn't been read since.</param>
    /// <param name="Trusted">The operator trusts it for users with a parental limit (<see cref="Kids"/>).</param>
    /// <param name="Converts">Its limits let us have transcodes.</param>
    internal sealed record PeerState(bool Free, bool RefusedFile, int CapKbps, bool Down = false, bool Trusted = false, bool Converts = true);

    /// <summary>
    /// The play to make of a title: the holder chosen for the stand-in (its
    /// copy <paramref name="picked"/>, a source the client picked, else its
    /// best) when a stream is free on it and it isn't down; else the next
    /// such holder, its best copy; else, every free holder being down, the
    /// first of them (it may be back). The way follows the copy and the
    /// server. For a user with a parental limit (<paramref name="trustedOnly"/>),
    /// only the holders the operator trusts: none of them, the title isn't
    /// held for that user.
    /// </summary>
    /// <param name="title">The title's holders, best first.</param>
    /// <param name="picked">The copy picked (its ID on the stand-in's holder), null for none.</param>
    /// <param name="state">What is known of each holder.</param>
    /// <param name="audioTrack">The audio track asked, for HLS ("" for the copy's default).</param>
    /// <param name="audioPlayed">Whether the client plays an audio codec as it is (HLS: copied, else converted).</param>
    /// <param name="trustedOnly">Only the trusted holders (a user with a parental limit).</param>
    internal static Choice Choose(Playable title, string? picked, Func<string, PeerState> state, string audioTrack = "", Func<string, bool>? audioPlayed = null, bool trustedOnly = false)
    {
        if (title.Holders.Count == 0 || (trustedOnly && !title.Holders.Any(h => state(h.Peer).Trusted)))
        {
            return Choice.Failed(Failure.NotHeld);
        }

        foreach (var down in new[] { false, true })
        {
            foreach (var holder in title.Holders)
            {
                var s = state(holder.Peer);
                if (!s.Free || s.Down != down || (trustedOnly && !s.Trusted))
                {
                    continue;
                }

                var copy = holder == title.Chosen && picked is not null ? holder.Copies.FirstOrDefault(c => c.Id == picked) ?? holder.Best : holder.Best;
                var way = WayOf(copy, s);
                return new Choice(holder, copy, way, way == Way.Hls ? HlsAsk(holder.Key, copy, s.CapKbps, s.RefusedFile, audioTrack, audioPlayed ?? (_ => false)) : null);
            }
        }

        return Choice.Failed(Failure.Busy);
    }

    /// <summary>
    /// The way a copy plays from a server: a plain file, unless the copy has
    /// several parts, the server refused delivery file since its last
    /// reading, or the copy's bitrate is above the pairing's cap (then the
    /// server converts it, answer 7).
    /// </summary>
    internal static Way WayOf(Copy copy, PeerState s) =>
        copy.Parts is > 1 || s.RefusedFile || OverCap(copy, s.CapKbps) ? Way.Hls : Way.File;

    /// <summary>The subtitle track a conversion's address (Jellyfin's) has drawn into the picture; null for none.</summary>
    internal static int? Drawn(string? url) =>
        url is not null && url.Contains("SubtitleMethod=Encode", StringComparison.OrdinalIgnoreCase) && SubtitleIndex().Match(url) is { Success: true } m
            && int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index) ? index : null;

    /// <summary>The same address with no subtitle track.</summary>
    internal static string Undrawn(string url) => SubtitleIndex().Replace(url, m => m.Value[..^m.Groups[1].Length] + "-1");

    [System.Text.RegularExpressions.GeneratedRegex("[?&]SubtitleStreamIndex=([0-9]{1,5})", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex SubtitleIndex();

    /// <summary>
    /// The scheme the client used: https too when a reverse proxy says so
    /// that isn't among Jellyfin's known proxies (Jellyfin then leaves its
    /// header unread), so that the play's token isn't sent in clear. Never
    /// http for a request that came by https; a header made up changes only
    /// its sender's own answer.
    /// </summary>
    /// <param name="scheme">The request's, as Jellyfin has it.</param>
    /// <param name="forwarded">Its X-Forwarded-Proto: several proxies' in order, the client's first.</param>
    internal static string SchemeOf(string scheme, string? forwarded) =>
        string.Equals(forwarded?.Split(',')[0].Trim(), "https", StringComparison.OrdinalIgnoreCase) ? "https" : scheme;

    /// <summary>Whether a copy's bitrate (size × 8 / duration) is above a cap in kbit/s (0: none).</summary>
    internal static bool OverCap(Copy copy, int capKbps) =>
        capKbps > 0 && StandInStreams.Bitrate(copy) is { } bps && bps > (long)capKbps * 1000;

    /// <summary>
    /// What the paired server is asked for the HLS way: within the cap, a
    /// remux (MPEG-TS for the codecs it carries, else fMP4); above it, a
    /// conversion within the cap: H.264 (the baseline's), the audio copied
    /// when the client plays it, else AAC in two channels. With a
    /// <paramref name="conversion"/>, a conversion within it (and the cap).
    /// </summary>
    internal static PlayRequest HlsAsk(string key, Copy copy, int capKbps, bool refusedFile, string audioTrack, Func<string, bool> audioPlayed, PeerConversion? conversion = null)
    {
        _ = refusedFile;
        var audio = copy.AudioTracks.FirstOrDefault(a => a.Id == audioTrack) ?? copy.AudioTracks.FirstOrDefault(a => a.Default) ?? copy.AudioTracks.FirstOrDefault();
        var request = new PlayRequest { Title = key, VersionId = copy.Id, AudioTrack = audio?.Id ?? string.Empty, StartMs = StandInStreams.Span(copy).StartMs };
        if (conversion is null && !OverCap(copy, capKbps))
        {
            var ts = copy.Video?.Codec is null or "h264" or "hevc" or "mpeg2video";
            return request with { Delivery = global::Msfp.Protocol.Playback.DeliveryRemux, MediaType = ts ? "video/mp2t" : "video/mp4" };
        }

        var copyAudio = audio is not null && audioPlayed(audio.Codec);
        return request with
        {
            Delivery = global::Msfp.Protocol.Playback.DeliveryTranscode,
            Transcode = new TranscodeTargets
            {
                VideoCodec = "h264",
                MaxHeight = conversion?.MaxHeight ?? 0,
                MaxBitrateKbps = conversion is null ? capKbps : capKbps > 0 ? Math.Min(capKbps, conversion.Kbps) : conversion.Kbps,
                AudioCodec = copyAudio ? global::Msfp.Protocol.Names.Copy : "aac",
                AudioChannels = copyAudio ? 0 : 2,
            },
        };
    }

    /// <summary>A choice played as its paired server's conversion for the viewer's device.</summary>
    internal static Choice Converted(Choice choice, PeerConversion conversion, PeerState s, Func<string, bool> audioPlayed) => choice with
    {
        Way = Way.Hls,
        Asked = HlsAsk(choice.Holder.Key, choice.Copy, s.CapKbps, s.RefusedFile, conversion.AudioTrack, audioPlayed, conversion),
        Conversion = conversion,
    };

    /// <summary>The next step down when a paired server refuses an HLS delivery: a remux becomes a conversion, a conversion the baseline; null after it.</summary>
    internal static PlayRequest? Lower(PlayRequest asked) => asked.Delivery switch
    {
        global::Msfp.Protocol.Playback.DeliveryRemux => asked with
        {
            Delivery = global::Msfp.Protocol.Playback.DeliveryTranscode,
            MediaType = string.Empty,
            Transcode = new TranscodeTargets { VideoCodec = "h264", AudioCodec = "aac", AudioChannels = 2 },
        },
        global::Msfp.Protocol.Playback.DeliveryTranscode when asked.Transcode is { } t && (t.VideoCodec.Length > 0 || t.AudioCodec.Length > 0) =>
            asked with { Delivery = string.Empty, Transcode = null, MaxBitrateKbps = t.MaxBitrateKbps },
        _ => null,
    };

    /// <summary>The audio codecs a device profile plays inside a video (its direct-play profiles' audio codecs, Jellyfin's names).</summary>
    internal static Func<string, bool> AudioPlayedBy(DeviceProfile? profile)
    {
        var codecs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in profile?.DirectPlayProfiles ?? [])
        {
            if (p.Type == DlnaProfileType.Video)
            {
                foreach (var c in (p.AudioCodec ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    codecs.Add(c);
                }
            }
        }

        // An MSFP codec token as Jellyfin names it.
        return codec => codecs.Contains(codec) || codecs.Contains(codec switch { "ac-3" => "ac3", "e-ac-3" => "eac3", "dts" => "dca", _ => codec });
    }
}

/// <summary>
/// The PlaybackInfo filter of the hand-over (<see cref="HandOver"/>): on a
/// stand-in, the user's access checked (libraries, parental rating; with a
/// parental limit, a trusted holder and a rating, <see cref="Kids"/>), the
/// holder and the way chosen, and a play made (<see cref="PlayToken"/>);
/// Jellyfin then answers with that play's source only, its path at the
/// request's own address. Every other request goes through untouched.
/// </summary>
public sealed class HandOverFilter : IAsyncActionFilter
{
    /// <summary>Where the request carries its play to <see cref="PairedSources"/>.</summary>
    internal const string ItemKey = "msfp-play";

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IMediaSourceManager _sources;
    private readonly RemotePlays _plays;
    private readonly ILocalizationManager _localization;
    private readonly ILogger<HandOverFilter> _log;
    private readonly IMediaEncoder _encoder;
    private readonly INetworkManager _network;
    private readonly IServerConfigurationManager _config;

    public HandOverFilter(ILibraryManager library, IUserManager users, IMediaSourceManager sources, RemotePlays plays, ILocalizationManager localization, IMediaEncoder encoder, INetworkManager network, IServerConfigurationManager config, ILogger<HandOverFilter> log)
    {
        _encoder = encoder;
        _network = network;
        _config = config;
        _localization = localization;
        _library = library;
        _users = users;
        _sources = sources;
        _plays = plays;
        _log = log;
    }

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        var universal = action is { ControllerName: "UniversalAudio", ActionName: "GetUniversalAudioStream" };
        if (action is null || (!universal && action is not { ControllerName: "MediaInfo", ActionName: "GetPostedPlaybackInfo" or "GetPlaybackInfo" })
            || Arg<Guid?>(context.ActionArguments, "itemId") is not { } itemId || itemId == Guid.Empty
            || _library.GetItemById(itemId) is not { } item || !PairedSources.IsStandIn(item))
        {
            await next().ConfigureAwait(false);
            return;
        }

        if (universal)
        {
            await UniversalAsync(context, next, item).ConfigureAwait(false);
            return;
        }

        var claim = context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(claim, out var userId) || _users.GetUserById(userId) is not { } user || !Allowed(item, user)
            || !await KidsAllowedAsync(item, user).ConfigureAwait(false))
        {
            _log.LogInformation("MSFP: a paired server's title asked without access to it");
            context.Result = Refused(PlaybackErrorCode.NotAllowed);
            return;
        }

        // Jellyfin takes these from the query first, then the body.
        var args = context.ActionArguments;
        args.TryGetValue("playbackInfoDto", out var dto);
        var sourceId = Arg<string>(args, "mediaSourceId") ?? Member<string>(dto, "MediaSourceId");
        var audioIndex = Arg<int?>(args, "audioStreamIndex") ?? Member<int?>(dto, "AudioStreamIndex");
        var liveStreamId = Arg<string>(args, "liveStreamId") ?? Member<string>(dto, "LiveStreamId");

        // The play this user is on (a seek or a track picked in a
        // conversion, another PlaybackInfo of the same play, by its handle
        // or the ID its client was shown from this device): the same.
        // A live stream named is the one it is on, not an earlier play of the title.
        var device = context.HttpContext.User.FindFirst("Jellyfin-DeviceId")?.Value;
        var live = string.IsNullOrEmpty(liveStreamId) ? null : _plays.ByLiveStreamId(liveStreamId);
        if (live is null && (_plays.Tokens.OfHandle(sourceId, user.Id, item.Id) ?? _plays.Tokens.OfShown(sourceId, user.Id, item.Id, device)) is { Way: Way.File } same)
        {
            // A quality picked since, say: its paired server may be asked to
            // convert now, once.
            if (await SwitchAsync(context, same, user, item, args, dto).ConfigureAwait(false) is { } switched)
            {
                await HlsAsync(context, next, switched, args, dto).ConfigureAwait(false);
                return;
            }

            await PlainAsync(context, next, same, args, dto).ConfigureAwait(false);
            return;
        }

        // A live stream of the HLS way: kept while its audio track is the
        // one asked, and its conversion what the device needs; else closed,
        // and a new playback made.
        string? pickedBefore = null;
        string replaces = string.Empty;
        (RemotePlayback Playback, long PositionMs)? replaced = null;
        if (live is not null)
        {
            var asked = audioIndex is { } ai && live.Tracks.TryGetValue(ai, out var track) && track.StartsWith('a') ? track : null;
            var playing = live.Tracks.Where(t => t.Value == live.Playback?.AudioTrack).Select(t => (int?)t.Key).FirstOrDefault();
            var sameNeed = !Converts && live.Conversion is null;
            if (!sameNeed)
            {
                sameNeed = live.ConvertedHere || live.Playback is null || await ChoiceOfAsync(live, item).ConfigureAwait(false) is not { } now
                    || Need(context, user, item, now, args, dto, audioIndex ?? playing) == live.Conversion;
            }

            if (sameNeed && (asked is null || asked == live.Playback?.AudioTrack))
            {
                // Its own audio track said, whatever the user's settings prefer: the only one in the stream.
                SetArg(args, dto, "AudioStreamIndex", playing);
                SetArg(args, dto, "MediaSourceId", live.Handle);
                await ShowAsync(await next().ConfigureAwait(false), live, context.HttpContext.RequestAborted).ConfigureAwait(false);
                return;
            }

            _log.LogInformation("MSFP: another audio track or quality picked while a paired server converts {Key}: played again", live.Key);
            audioIndex ??= playing;
            SetArg(args, dto, "AudioStreamIndex", audioIndex);
            pickedBefore = live.Copy.Id;
            // The new play names the old one (OMLP playing 2.3): the
            // paired server ends it when the new one starts, and counts the
            // two as one meanwhile. Closing Jellyfin's live stream then
            // stops nothing there.
            replaced = _plays.Detach(live);
            replaces = replaced?.Playback.Id ?? string.Empty;
            await _sources.CloseLiveStream(liveStreamId!).ConfigureAwait(false);
            args["liveStreamId"] = null;
            SetMember(dto, "LiveStreamId", null);
            sourceId = null;
        }

        try
        {
            var title = await _plays.TitleAsync(item, CancellationToken.None).ConfigureAwait(false);
            if (title is null)
            {
                context.Result = Refused(PlaybackErrorCode.NoCompatibleStream);
                return;
            }

            var picked = pickedBefore ?? _plays.PickedCopy(item, title, sourceId);
            var tracks = _plays.TracksOf(item, title, picked);
            var audioTrack = audioIndex is { } index && tracks.TryGetValue(index, out var t) && t.StartsWith('a') ? t : string.Empty;
            var profile = Member<DeviceProfile>(dto, "DeviceProfile");
            var states = await _plays.PeerStatesAsync(CancellationToken.None).ConfigureAwait(false);
            var choice = HandOver.Choose(title, picked, p => states.TryGetValue(p, out var s) ? s : new HandOver.PeerState(true, false, 0), audioTrack, HandOver.AudioPlayedBy(profile), Kids.Limited(user));
            switch (choice.Failure)
            {
                case HandOver.Failure.NotHeld:
                    context.Result = Refused(PlaybackErrorCode.NoCompatibleStream);
                    return;
                case HandOver.Failure.Busy:
                    _log.LogInformation("MSFP: every paired server holding {Path} is busy now", item.Path);
                    context.Result = Refused(PlaybackErrorCode.RateLimitExceeded);
                    return;
            }

            // The device needs another picture: the paired server asked to
            // convert it, where the operator lets it.
            var need = Need(context, user, item, choice, args, dto, audioIndex);
            if (need is not null && states.TryGetValue(choice.Holder.Peer, out var state) && state.Converts
                && await _plays.ConvertAsync(user.Id, item, Replacing(HandOver.Converted(choice, need, state, HandOver.AudioPlayedBy(profile)), replaces), SubtitleOf(choice, args, dto, user, item), context.HttpContext.RequestAborted).ConfigureAwait(false) is { } converted)
            {
                replaced = null; // Ended by the paired server.
                converted.Shown = title.Chosen == choice.Holder ? _plays.SavedSourceId(item, title, choice) : null;
                await HlsAsync(context, next, converted, args, dto).ConfigureAwait(false);
                return;
            }

            if (choice.Way == Way.File)
            {
                var play = _plays.Mint(user.Id, item, choice);
                play.ConvertedHere = need is not null;
                play.Device = device;
                play.Shown = title.Chosen == choice.Holder ? _plays.SavedSourceId(item, title, choice) : null;
                _log.LogInformation("MSFP: {Key} handed over as a file from {Peer}", choice.Holder.Key, choice.Holder.Peer);
                await PlainAsync(context, next, play, args, dto).ConfigureAwait(false);
                return;
            }

            // The HLS way: Jellyfin opens the play's source (a live stream,
            // PairedSources gives it under the play's handle) within this
            // request.
            var hls = _plays.Mint(user.Id, item, choice with { Asked = choice.Asked! with { Replaces = replaces } });
            hls.Replaced = replaced;
            hls.Shown = title.Chosen == choice.Holder ? _plays.SavedSourceId(item, title, choice) : null;
            hls.ConvertedHere = need is not null;
            replaced = null;
            await HlsAsync(context, next, hls, args, dto).ConfigureAwait(false);
        }
        finally
        {
            // Detached for a play that wasn't made (no holder now, busy,
            // the plain file chosen): stopped, nobody reading it any more.
            if (replaced is { } left)
            {
                _plays.StopDetached(left);
            }
        }
    }

    // The HLS way: Jellyfin opens the play's source within this request. The
    // audio track played is said, as it is the only one in the stream: left
    // to the user's settings, Jellyfin could pick another.
    private async Task HlsAsync(ActionExecutingContext context, ActionExecutionDelegate next, PlayToken play, IDictionary<string, object?> args, object? dto)
    {
        _log.LogInformation("MSFP: {Key} handed over as HLS from {Peer} ({Delivery})", play.Key, play.Peer, play.Asked?.Delivery is { Length: > 0 } d ? d : "the baseline");
        context.HttpContext.Items[ItemKey] = play;
        play.Device = context.HttpContext.User.FindFirst("Jellyfin-DeviceId")?.Value;
        SetArg(args, dto, "MediaSourceId", play.Handle);
        args["liveStreamId"] = null;
        SetMember(dto, "LiveStreamId", null);
        if (play.Tracks.Where(t => t.Value == (play.Playback?.AudioTrack ?? play.Asked?.AudioTrack)).Select(t => (int?)t.Key).FirstOrDefault() is { } audio)
        {
            SetArg(args, dto, "AudioStreamIndex", audio);
        }

        play.Shown ??= play.Item.ToString("N");
        await ShowAsync(await next().ConfigureAwait(false), play, context.HttpContext.RequestAborted).ConfigureAwait(false);
    }

    // The client sees the stand-in's source for the copy (its trickplay, its
    // version); Jellyfin's own URLs in the answer keep the handle. A PGS
    // track Jellyfin is to draw into the picture is on disk before the client
    // asks for the video; not to be had, the play goes without it.
    private async Task ShowAsync(ActionExecutedContext done, PlayToken play, CancellationToken ct)
    {
        if (done.Result is not ObjectResult { Value: PlaybackInfoResponse answer })
        {
            return;
        }

        foreach (var s in answer.MediaSources.Where(s => string.Equals(s.Id, play.Handle, StringComparison.OrdinalIgnoreCase)))
        {
            if (HandOver.Drawn(s.TranscodingUrl) is { } index && !await _plays.PictureReadyAsync(play, index, drawn: true, ct).ConfigureAwait(false))
            {
                _log.LogInformation("MSFP: {Key} plays without the subtitle picked", play.Key);
                s.TranscodingUrl = HandOver.Undrawn(s.TranscodingUrl!);
                s.DefaultSubtitleStreamIndex = -1;
            }

            s.Id = play.Shown ?? s.Id;
        }
    }

    private static bool Converts => Plugin.Instance?.Configuration.PeersConvert == true;

    private static HandOver.Choice Replacing(HandOver.Choice choice, string replaces) => choice with { Asked = choice.Asked! with { Replaces = replaces } };

    // A live play's holder and copy, as a choice; null when no longer held.
    private async Task<HandOver.Choice?> ChoiceOfAsync(PlayToken play, MediaBrowser.Controller.Entities.BaseItem item) =>
        (await _plays.TitleAsync(item, CancellationToken.None).ConfigureAwait(false))?.Holders.FirstOrDefault(h => h.Peer == play.Peer) is { } holder
            ? new HandOver.Choice(holder, play.Copy, play.Way, play.Asked) : null;

    // A file being played whose device now needs its picture converted (a
    // lower quality picked): the paired server's conversion in its place;
    // null when nothing changes. Asked once per play.
    private async Task<PlayToken?> SwitchAsync(ActionExecutingContext context, PlayToken play, Jellyfin.Database.Implementations.Entities.User user, MediaBrowser.Controller.Entities.BaseItem item, IDictionary<string, object?> args, object? dto)
    {
        if (!Converts || play.ConvertedHere || await ChoiceOfAsync(play, item).ConfigureAwait(false) is not { } choice
            || Need(context, user, item, choice, args, dto, Arg<int?>(args, "audioStreamIndex") ?? Member<int?>(dto, "AudioStreamIndex")) is not { } need)
        {
            return null;
        }

        var states = await _plays.PeerStatesAsync(CancellationToken.None).ConfigureAwait(false);
        var audioPlayed = HandOver.AudioPlayedBy(Member<DeviceProfile>(dto, "DeviceProfile"));
        var converted = states.TryGetValue(play.Peer, out var s) && s.Converts
            ? await _plays.ConvertAsync(user.Id, item, Replacing(HandOver.Converted(choice, need, s, audioPlayed), play.Playback?.Id ?? string.Empty), SubtitleOf(choice, args, dto, user, item), context.HttpContext.RequestAborted).ConfigureAwait(false)
            : null;
        if (converted is null)
        {
            play.ConvertedHere = true;
            return null;
        }

        // Ended by the paired server as the conversion started.
        _plays.Detach(play);
        _plays.Tokens.Drop(play);
        converted.Shown = play.Shown;
        return converted;
    }

    // What the device needs of the choice's copy, by Jellyfin's decision with
    // this request's options (as its PlaybackInfo makes them); null when the
    // setting is off, the request can't take a live stream, or the paired
    // server needn't be asked.
    private PeerConversion? Need(ActionExecutingContext context, Jellyfin.Database.Implementations.Entities.User user, MediaBrowser.Controller.Entities.BaseItem item, HandOver.Choice choice, IDictionary<string, object?> args, object? dto, int? audioIndex)
    {
        bool Option(string name, bool absent) => Arg<bool?>(args, char.ToLowerInvariant(name[0]) + name[1..]) ?? Member<bool?>(dto, name) ?? absent;
        int? Number(string name) => Arg<int?>(args, char.ToLowerInvariant(name[0]) + name[1..]) ?? Member<int?>(dto, name);
        if (!Converts || Member<DeviceProfile>(dto, "DeviceProfile") is not { } profile || !Option("AutoOpenLiveStream", false) || !Option("EnableTranscoding", true)
            || !Jellyfin.Data.UserEntityExtensions.HasPermission(user, Jellyfin.Database.Implementations.Enums.PermissionKind.EnableVideoPlaybackTranscoding))
        {
            return null;
        }

        var limit = Number("MaxStreamingBitrate") ?? profile.MaxStreamingBitrate;
        var remote = user.RemoteClientBitrateLimit is > 0 and var own ? own : _config.Configuration.RemoteClientBitrateLimit;
        if (remote > 0 && context.HttpContext.Connection.RemoteIpAddress is { } from && !_network.IsInLocalNetwork(from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from))
        {
            limit = Math.Min(limit ?? remote, remote);
        }

        var source = _plays.FileSource(item, choice);
        _sources.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);
        return PeerConversion.Of(source, choice.Copy, StandIns.TracksOf(choice.Copy), new MediaOptions
        {
            Context = EncodingContext.Streaming,
            ItemId = item.Id,
            Profile = profile,
            MediaSourceId = source.Id,
            AudioStreamIndex = audioIndex,
            SubtitleStreamIndex = Number("SubtitleStreamIndex"),
            MaxAudioChannels = Number("MaxAudioChannels"),
            MaxBitrate = limit,
            EnableDirectPlay = Option("EnableDirectPlay", true),
            AllowVideoStreamCopy = Option("AllowVideoStreamCopy", true),
            AllowAudioStreamCopy = Option("AllowAudioStreamCopy", true),
            AlwaysBurnInSubtitleWhenTranscoding = Member<bool?>(dto, "AlwaysBurnInSubtitleWhenTranscoding") ?? false,
        }, _encoder, _log);
    }

    // The subtitle track the viewer gets (asked, else by the user's settings); null for none.
    private string? SubtitleOf(HandOver.Choice choice, IDictionary<string, object?> args, object? dto, Jellyfin.Database.Implementations.Entities.User user, MediaBrowser.Controller.Entities.BaseItem item)
    {
        var index = Arg<int?>(args, "subtitleStreamIndex") ?? Member<int?>(dto, "SubtitleStreamIndex");
        if (index is null)
        {
            var source = _plays.FileSource(item, choice);
            _sources.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);
            index = source.DefaultSubtitleStreamIndex;
        }

        return index is { } i && StandIns.TracksOf(choice.Copy).TryGetValue(i, out var track) && track.StartsWith('s') ? track : null;
    }

    // Jellyfin takes these from the query's arguments first, then the body.
    private static void SetArg(IDictionary<string, object?> args, object? dto, string name, object? value)
    {
        args[char.ToLowerInvariant(name[0]) + name[1..]] = value;
        SetMember(dto, name, value);
    }

    // Jellyfin's universal audio route (jellyfin-web's audio player: a
    // paired server's theme song), which gets its sources without the
    // PlaybackInfo action: a play of the plain file made here as there, its
    // handle the route's source, so that Jellyfin streams or converts it as a
    // local file. Its HLS way isn't offered on this route: busy or refused
    // answer 404.
    private async Task UniversalAsync(ActionExecutingContext context, ActionExecutionDelegate next, MediaBrowser.Controller.Entities.BaseItem item)
    {
        var claim = context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value;
        if (!Guid.TryParse(claim, out var userId) || _users.GetUserById(userId) is not { } user || !Allowed(item, user)
            || !await KidsAllowedAsync(item, user).ConfigureAwait(false)
            || await _plays.TitleAsync(item, CancellationToken.None).ConfigureAwait(false) is not { } title)
        {
            context.Result = new NotFoundResult();
            return;
        }

        // The same device asking again before reading (a HEAD, then the GET): the same play.
        var device = context.HttpContext.User.FindFirst("Jellyfin-DeviceId")?.Value ?? string.Empty;
        var play = _plays.Tokens.All.Where(t => t.User == user.Id && t.Item == item.Id && t.Way == Way.File && t.FirstRead is null && (t.Device ?? string.Empty) == device)
            .OrderByDescending(t => t.Made).FirstOrDefault();
        if (play is null)
        {
            var states = await _plays.PeerStatesAsync(CancellationToken.None).ConfigureAwait(false);
            var choice = HandOver.Choose(title, null, p => states.TryGetValue(p, out var s) ? s : new HandOver.PeerState(true, false, 0), trustedOnly: Kids.Limited(user));
            if (choice.Failure != HandOver.Failure.None || choice.Way != Way.File)
            {
                _log.LogInformation("MSFP: {Path} can't be played as a file now", item.Path);
                context.Result = new NotFoundResult();
                return;
            }

            play = _plays.Mint(user.Id, item, choice);
            play.Device = device;
            _log.LogInformation("MSFP: {Key} handed over as a file from {Peer} (universal audio)", choice.Holder.Key, choice.Holder.Peer);
        }

        context.HttpContext.Items[ItemKey] = play;
        context.ActionArguments["mediaSourceId"] = play.Handle;

        // When Jellyfin converts, its playlist's URLs repeat this request's
        // query: the handle goes in it, so that its segments find the play.
        var request = context.HttpContext.Request;
        if (!request.Query.ContainsKey("mediaSourceId"))
        {
            request.QueryString = request.QueryString.Add("mediaSourceId", play.Handle);
        }

        await next().ConfigureAwait(false);
    }

    // The user may see the stand-in: its parental rating and tags, and its
    // library (as Jellyfin's own checks, which earlier versions' channel
    // items passed by the channel's access alone); an extra, as the title it
    // belongs to.
    // Jellyfin's "Allow media playback" too, which it doesn't check at
    // PlaybackInfo itself: a user without it starts no play of a paired
    // server's.
    private bool Allowed(MediaBrowser.Controller.Entities.BaseItem item, Jellyfin.Database.Implementations.Entities.User user)
    {
        var title = !item.OwnerId.Equals(Guid.Empty) ? _library.GetItemById(item.OwnerId) : item;
        return MayPlay(user) && title is not null && item.IsVisibleStandalone(user) && title.IsVisibleStandalone(user)
            && _library.GetCollectionFolders(title) is { Count: > 0 } folders && folders.Any(f => f.IsVisible(user));
    }

    // A user with a parental limit gets a paired server's title only rated,
    // and held by a server the operator trusts (Kids): whatever its stored
    // score says (a full replace of its metadata emptied its custom rating,
    // a pass hasn't run since the trust changed). A play of it this user is
    // on is refused too. A user blocking unrated items, with no limit,
    // still gets no unrated one (Kids.Hidden rates it).
    private async Task<bool> KidsAllowedAsync(MediaBrowser.Controller.Entities.BaseItem item, Jellyfin.Database.Implementations.Entities.User user)
    {
        var rated = Kids.Rated(item, _localization, _library);
        if (!Kids.Limited(user))
        {
            return Kids.MayPlay(user, item, false, rated);
        }

        if (!rated || await _plays.TitleAsync(item, CancellationToken.None).ConfigureAwait(false) is not { } title)
        {
            return false;
        }

        var states = await _plays.PeerStatesAsync(CancellationToken.None).ConfigureAwait(false);
        return Kids.MayPlay(user, item, title.Holders.Any(h => states.TryGetValue(h.Peer, out var s) && s.Trusted), rated);
    }

    /// <summary>Whether a user may play at all (Jellyfin's "Allow media playback").</summary>
    internal static bool MayPlay(Jellyfin.Database.Implementations.Entities.User user) =>
        Jellyfin.Data.UserEntityExtensions.HasPermission(user, Jellyfin.Database.Implementations.Enums.PermissionKind.EnableMediaPlayback);

    // The plain file: Jellyfin's answer keeps only the play's source, its
    // path the request's own address (Jellyfin's own reads take the
    // loopback one, PairedSources).
    private async Task PlainAsync(ActionExecutingContext context, ActionExecutionDelegate next, PlayToken play, IDictionary<string, object?> args, object? dto)
    {
        context.HttpContext.Items[ItemKey] = play;
        args["mediaSourceId"] = play.Handle;
        SetMember(dto, "MediaSourceId", play.Handle);
        args["liveStreamId"] = null;
        SetMember(dto, "LiveStreamId", null);
        var done = await next().ConfigureAwait(false);
        if (done.Result is not ObjectResult { Value: PlaybackInfoResponse answer })
        {
            return;
        }

        var r = context.HttpContext.Request;
        var address = HandOver.SchemeOf(r.Scheme, r.Headers["X-Forwarded-Proto"].ToString()) + "://" + r.Host + r.PathBase + RemotePlays.FilePath(play);
        answer.MediaSources = answer.MediaSources.Where(s => string.Equals(s.Id, play.Handle, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var s in answer.MediaSources)
        {
            s.Path = address;
        }

        await ShowAsync(done, play, context.HttpContext.RequestAborted).ConfigureAwait(false);

        if (answer.MediaSources.Count == 0 && answer.ErrorCode is null)
        {
            answer.ErrorCode = PlaybackErrorCode.NoCompatibleStream;
        }
    }

    private static OkObjectResult Refused(PlaybackErrorCode code) => new(new PlaybackInfoResponse { MediaSources = [], ErrorCode = code });

    private static T? Arg<T>(IDictionary<string, object?> args, string name) =>
        args.TryGetValue(name, out var v) && v is T t ? t : default;

    // PlaybackInfoDto is Jellyfin's API's own type, which plugins can't
    // reference: its members by name.
    private static T? Member<T>(object? o, string name) =>
        o?.GetType().GetProperty(name)?.GetValue(o) is T t ? t : default;

    private static void SetMember(object? o, string name, object? value)
    {
        if (o?.GetType().GetProperty(name) is { CanWrite: true } p)
        {
            p.SetValue(o, value);
        }
    }
}

/// <summary>Adds <see cref="HandOverFilter"/> to Jellyfin's API.</summary>
public sealed class HandOverFilterSetup : IConfigureOptions<MvcOptions>
{
    /// <inheritdoc />
    public void Configure(MvcOptions options) => options.Filters.Add<HandOverFilter>();
}
