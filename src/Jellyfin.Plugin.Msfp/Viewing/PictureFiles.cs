using System;
using System.IO;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// Where a play's PGS tracks served apart are kept while it lives: Jellyfin's
/// ffmpeg reads an external picture track from disk only. One folder per
/// play, named by its handle (never its secret), gone with it.
/// </summary>
internal static class PictureFiles
{
    private static string Root => Path.Combine(Plugin.Instance?.DataFolderPath ?? Path.GetTempPath(), "playing");

    /// <summary>
    /// A track's file, there once fetched (<see cref="RemotePlays.PictureReadyAsync"/>):
    /// the one Jellyfin's ffmpeg draws into the picture, on the video's clock
    /// (<see cref="Playback.Pgs.On"/>), or the track as it is, for a client that draws it.
    /// </summary>
    public static string Of(PlayToken play, string track, bool drawn) => Path.Combine(Root, play.Handle, track + (drawn ? ".drawn.sup" : ".sup"));

    /// <summary>A play's files, gone with it.</summary>
    public static void Forget(PlayToken play) => Delete(Path.Combine(Root, play.Handle));

    /// <summary>What an earlier run left.</summary>
    public static void ForgetAll() => Delete(Root);

    private static void Delete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Still read (Windows): deleted at the next start.
        }
    }
}
