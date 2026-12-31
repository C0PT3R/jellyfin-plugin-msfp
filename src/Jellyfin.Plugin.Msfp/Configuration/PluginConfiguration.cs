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
    /// Whether the paired server holding a title is asked to convert its
    /// picture when the viewer's device can't play it as it is, instead of
    /// this server reading the file whole and converting it. Off by default:
    /// the paired server then learns what the device needs. This server
    /// still converts when the paired one can't.
    /// </summary>
    public bool PeersConvert { get; set; }

    /// <summary>
    /// Whether a title that several of the paired servers' libraries hold,
    /// going into different libraries here, is shown only once (in the first
    /// of them, the operator's own before the plugin's), and a title this
    /// server holds in any library not added; else shown in each library it
    /// goes into, a title being not added only where that library holds it.
    /// On by default, as before destinations were chosen per library.
    /// </summary>
    public bool PeersTitlesOnce { get; set; } = true;

    /// <summary>
    /// Before 0.13: the library (its Jellyfin item ID) all paired servers'
    /// films went into (empty: the first films library). Read once by the
    /// update, which makes it each library's destination; unused after.
    /// </summary>
    public string PeersFilmsLibrary { get; set; } = string.Empty;

    /// <summary>
    /// Before 0.13: the library all paired servers' series went into (empty:
    /// the first series library). Read once by the update, as
    /// <see cref="PeersFilmsLibrary"/>.
    /// </summary>
    public string PeersSeriesLibrary { get; set; } = string.Empty;

    /// <summary>
    /// A TMDB key of the owner's (an API key or a read access token), used
    /// instead of the plugin's own to identify titles. Empty: the plugin's.
    /// </summary>
    public string TmdbKey { get; set; } = string.Empty;
}
