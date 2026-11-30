using System;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Globalization;
using User = Jellyfin.Database.Implementations.Entities.User;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// Paired servers' titles and users with a parental rating limit (decision
/// of 2026-11-29): such a user gets a stand-in only when a server holding
/// it is trusted (<see cref="Federation.Trusted"/>) and it has a rating.
///
/// Jellyfin has no hook for every listing (browsing, search, home rows,
/// "next up", suggestions, counts): it filters them in its database by
/// each item's stored rating score. So a stand-in to hide carries a custom
/// rating of its own, <see cref="Hidden"/>, a score above every rating
/// system's highest (Jellyfin reads a number as a score, 12.0 to 12.4):
/// every user with a maximum parental rating loses it everywhere, users
/// without one see it as before (Jellyfin checks no score for them). The
/// hand-over refuses it besides, by trust and rating as here, whatever its
/// stored score.
/// </summary>
internal static class Kids
{
    /// <summary>The custom rating that hides a stand-in from users with a parental limit.</summary>
    internal const string Hidden = "1001";

    /// <summary>Whether a user has a parental rating limit.</summary>
    internal static bool Limited(User user) => user.MaxParentalRatingScore.HasValue;

    /// <summary>
    /// Whether a user blocks items of this kind with no rating (Jellyfin's
    /// "Block items with no or unrecognized rating information"), which
    /// <see cref="Hidden"/> would otherwise rate for them.
    /// </summary>
    internal static bool BlocksUnrated(User user, BaseItem item) =>
        Array.IndexOf(Jellyfin.Data.UserEntityExtensions.GetPreferenceValues<Jellyfin.Data.Enums.UnratedItem>(user, Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockUnratedItems), item.GetBlockUnratedType()) >= 0;

    /// <summary>
    /// Whether a user may play a stand-in, by this rule: without a limit,
    /// as Jellyfin decides (one blocking unrated items doesn't get an
    /// unrated one); with one, held by a trusted server and rated.
    /// </summary>
    internal static bool MayPlay(User user, BaseItem item, bool trustedHolder, bool rated) =>
        Limited(user) ? Shown(trustedHolder, rated) : rated || !BlocksUnrated(user, item);

    /// <summary>
    /// Whether a stand-in has a rating Jellyfin knows: the owner's custom
    /// one (not the plugin's <see cref="Hidden"/>), else its official
    /// rating or the one it inherits (an episode its series'). An extra is
    /// rated as the title it belongs to.
    /// </summary>
    internal static bool Rated(BaseItem item, ILocalizationManager localization, ILibraryManager? library = null)
    {
        if (!item.OwnerId.Equals(Guid.Empty) && library?.GetItemById(item.OwnerId) is { } owner)
        {
            item = owner;
        }

        return Known(item.CustomRating == Hidden ? null : item.CustomRating, localization) || Known(item.OfficialRatingForComparison, localization);
    }

    private static bool Known(string? rating, ILocalizationManager localization) =>
        !string.IsNullOrWhiteSpace(rating) && localization.GetRatingScore(rating) is not null;

    /// <summary>Whether limited users may get a stand-in: a server holding it trusted, and it rated.</summary>
    internal static bool Shown(bool trustedHolder, bool rated) => trustedHolder && rated;

    /// <summary>
    /// Marks a stand-in hidden from limited users or not, its stored score
    /// computed again (Jellyfin 12.0 doesn't when an item is saved). A
    /// custom rating of the owner's on a shown stand-in is kept. True when
    /// it is to be saved.
    /// </summary>
    internal static bool Mark(BaseItem item, bool shown)
    {
        var changed = false;
        if (!shown && item.CustomRating != Hidden)
        {
            item.CustomRating = Hidden;
            changed = true;
        }
        else if (shown && item.CustomRating == Hidden)
        {
            item.CustomRating = null;
            changed = true;
        }

        return item.OnMetadataChanged() != MediaBrowser.Controller.Library.ItemUpdateType.None || changed;
    }
}
