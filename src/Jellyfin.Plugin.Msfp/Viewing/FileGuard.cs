using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Msfp;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// What the plugin's file route serves of a paired server's bytes, at
/// Jellyfin's own origin: its type from the plugin's own map of the copy's
/// container, never the paired server's; headers that keep a browser from
/// reading it as a page; and its first bytes checked against that container
/// before anything is sent, so that Jellyfin's ffmpeg, which picks its
/// reader by the bytes, never reads a playlist (#EXTM3U, ffconcat, a
/// manifest) that would make it fetch addresses on this machine's network.
/// </summary>
internal static class FileGuard
{
    /// <summary>How many bytes the check needs at most (two MPEG-TS packets' sync bytes).</summary>
    public const int HeadBytes = 189;

    private static bool At(ReadOnlySpan<byte> head, int offset, ReadOnlySpan<byte> magic) =>
        head.Length >= offset + magic.Length && head.Slice(offset, magic.Length).SequenceEqual(magic);

    /// <summary>The headers every answer of the plugin's routes carries: never sniffed, never run as a page.</summary>
    public static void Harden(HttpResponse response)
    {
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["Content-Security-Policy"] = "sandbox; default-src 'none'";
    }

    /// <summary>The type a copy is served as: fixed per container (video or audio as the copy's media type says), else application/octet-stream.</summary>
    public static string FileType(string mediaType)
    {
        var audio = mediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
        return StandInStreams.Container(mediaType) switch
        {
            "mp4" => audio ? "audio/mp4" : "video/mp4",
            "mov" => "video/quicktime",
            "3gp" => audio ? "audio/3gpp" : "video/3gpp",
            "3g2" => audio ? "audio/3gpp2" : "video/3gpp2",
            "mkv" => audio ? "audio/x-matroska" : "video/x-matroska",
            "webm" => audio ? "audio/webm" : "video/webm",
            "ts" => "video/mp2t",
            "avi" => "video/x-msvideo",
            "mpeg" => audio ? "audio/mpeg" : "video/mpeg",
            "ogg" => audio ? "audio/ogg" : "video/ogg",
            "flv" => "video/x-flv",
            "flac" => "audio/flac",
            "wav" => "audio/wav",
            "aiff" => "audio/aiff",
            "aac" => "audio/aac",
            _ => "application/octet-stream",
        };
    }

    /// <summary>
    /// Whether a file's first bytes are of its container (null: more bytes
    /// are needed; <paramref name="complete"/> when there are no more). A
    /// text playlist or manifest is refused whatever the container: #EXT
    /// (HLS), ffconcat, an XML document (DASH, SMIL), an SDP. A container
    /// the plugin doesn't know is checked for those alone.
    /// </summary>
    public static bool? Matches(string? container, ReadOnlySpan<byte> head, bool complete)
    {
        // A text head, after a byte order mark and blanks.
        var text = head;
        if (text.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            text = text[3..];
        }

        var blanks = 0;
        while (blanks < text.Length && text[blanks] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            blanks++;
        }

        text = text[blanks..];
        if (text.Length < 8 && !complete && head.Length < HeadBytes)
        {
            return null;
        }

        if (text.StartsWith("#EXT"u8) || text.StartsWith("ffconcat"u8) || text.StartsWith("<"u8) || text.StartsWith("v=0"u8))
        {
            return false;
        }

        int need = container switch
        {
            "ts" => HeadBytes,
            null => 0,
            _ => 12,
        };
        if (head.Length < need && !complete)
        {
            return null;
        }

        return container switch
        {
            "mkv" or "webm" => At(head, 0, [0x1A, 0x45, 0xDF, 0xA3]),
            "mp4" or "mov" or "3gp" or "3g2" => At(head, 4, "ftyp"u8) || At(head, 4, "moov"u8) || At(head, 4, "mdat"u8) || At(head, 4, "free"u8) || At(head, 4, "skip"u8) || At(head, 4, "wide"u8) || At(head, 4, "pnot"u8),

            // 188-byte packets, or 192 with a timestamp first (M2TS).
            "ts" => (At(head, 0, [0x47]) && (head.Length < 189 || head[188] == 0x47)) || (At(head, 4, [0x47]) && (head.Length < 197 || head[196] == 0x47)),
            "avi" => At(head, 0, "RIFF"u8) && At(head, 8, "AVI "u8),
            "wav" => At(head, 0, "RIFF"u8) && At(head, 8, "WAVE"u8),
            "aiff" => At(head, 0, "FORM"u8),
            "ogg" => At(head, 0, "OggS"u8),
            "flac" => At(head, 0, "fLaC"u8),
            "flv" => At(head, 0, "FLV"u8),
            "mpeg" => At(head, 0, [0x00, 0x00, 0x01, 0xBA]) || At(head, 0, [0x00, 0x00, 0x01, 0xB3]) || At(head, 0, "ID3"u8) || (head.Length > 1 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0),
            "aac" => At(head, 0, "ADIF"u8) || At(head, 0, "ID3"u8) || (head.Length > 1 && head[0] == 0xFF && (head[1] & 0xF6) == 0xF0),
            _ => true,
        };
    }
}

/// <summary>A copy's bytes refused at the plugin's file route: not of its container (<see cref="FileGuard"/>).</summary>
internal sealed class FileRefusedException() : Exception("msfp: a paired server's file isn't of its container");

/// <summary>
/// The engine's answer of a copy's file, guarded (<see cref="FileGuard"/>):
/// the type the plugin's map gives, and an answer that starts at the
/// file's first byte held until its first bytes are checked (nothing is
/// sent of one refused, <see cref="FileRefusedException"/>).
/// </summary>
internal sealed class GuardedSink(IResponseSink inner, string type, string? container) : IResponseSink, IETagSink, IHeaderSink
{
    private readonly MemoryStream _head = new();
    private int _status;
    private long _length;
    private string _range = string.Empty;
    private bool _holding;
    private bool _passed;

    public void SetETag(string etag) => (inner as IETagSink)?.SetETag(etag);

    public void SetHeader(string name, string value) => (inner as IHeaderSink)?.SetHeader(name, value);

    public void Start(int status, string contentType, long length, string contentRange)
    {
        (_status, _length, _range) = (status, length, contentRange);
        _holding = status == 200 || (status == 206 && contentRange.StartsWith("bytes 0-", StringComparison.Ordinal));
        if (!_holding)
        {
            inner.Start(status, type, length, contentRange);
            _passed = true;
        }
    }

    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct)
    {
        if (_passed)
        {
            await inner.WriteAsync(data, ct).ConfigureAwait(false);
            return;
        }

        _head.Write(data.Span);
        await DecideAsync(false, ct).ConfigureAwait(false);
    }

    /// <summary>The answer's end: what was held checked as it is, then sent.</summary>
    public ValueTask CompleteAsync(CancellationToken ct) => _passed || !_holding ? ValueTask.CompletedTask : DecideAsync(true, ct);

    private async ValueTask DecideAsync(bool complete, CancellationToken ct)
    {
        var head = _head.GetBuffer().AsMemory(0, (int)_head.Length);
        if (head.Length == 0 && complete)
        {
            inner.Start(_status, type, _length, _range);
            _passed = true;
            return;
        }

        switch (FileGuard.Matches(container, head.Span, complete))
        {
            case null:
                return;
            case false:
                throw new FileRefusedException();
        }

        inner.Start(_status, type, _length, _range);
        _passed = true;
        await inner.WriteAsync(head, ct).ConfigureAwait(false);
    }
}
