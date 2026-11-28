using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Msfp.Configuration;

/// <summary>What the operator sets in the plugin's page.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// This server's own address as peers reach it, https://host[:port]
    /// (MSFP core section 5.2). Empty: federation is off. Another address
    /// than before is a move, which the engine announces to the peers.
    /// </summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>The name peers show for this server. Empty: the address's host.</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>
    /// The pins (MSFP core section 3.2) of the certificates this server's
    /// address serves, one per line. Empty: the engine reads the certificate
    /// served at this server's own address and names that one's pin.
    /// </summary>
    public string CertificatePins { get; set; } = string.Empty;

    /// <summary>
    /// Whether the plugin may connect, for a peer, to this machine itself
    /// (loopback): only to pair with a server on the same machine. Link-local
    /// (a cloud's metadata service), unspecified, multicast and reserved
    /// addresses stay refused whatever this says (MSFP core section 3.3).
    /// </summary>
    public bool AllowLoopback { get; set; }

    /// <summary>
    /// Serves the discovery document at /.well-known/msfp (MSFP core section
    /// 11). Off by default: a server that serves it tells anyone it
    /// federates.
    /// </summary>
    public bool Discovery { get; set; }

    /// <summary>
    /// Transcodes at once on this server: the server's own users' and peers'
    /// together. At the limit a peer's transcode is refused (server busy);
    /// the server's own users never are. Direct play and remux don't count.
    /// 0: no transcode for peers.
    /// </summary>
    public int TranscodesAtOnce { get; set; } = 2;

    /// <summary>
    /// Whether this server burns a subtitle into the picture when a paired
    /// server's play asks it (a transcode's burnSubtitle). Off by default:
    /// such a play is refused (409 delivery-refused).
    /// </summary>
    public bool BurnSubtitles { get; set; }

    /// <summary>
    /// Whether paired servers' theme songs and videos are shown as Jellyfin's
    /// theme media of their titles. Off by default: a theme plays on a
    /// title's page without the viewer asking, and each is a playback on the
    /// paired server, which so learns which page was opened.
    /// </summary>
    public bool PeersThemes { get; set; }

    /// <summary>
    /// The library (its Jellyfin item ID) paired servers' films go into.
    /// Empty, or a library that's gone: the first films library.
    /// </summary>
    public string PeersFilmsLibrary { get; set; } = string.Empty;

    /// <summary>
    /// The library (its Jellyfin item ID) paired servers' series go into,
    /// those of a series of yours aside (their episodes go into yours).
    /// Empty, or a library that's gone: the first series library.
    /// </summary>
    public string PeersSeriesLibrary { get; set; } = string.Empty;

    /// <summary>
    /// A TMDB key of the owner's (an API key or a read access token), used
    /// instead of the plugin's own to identify titles. Empty: the plugin's.
    /// </summary>
    public string TmdbKey { get; set; } = string.Empty;
}
