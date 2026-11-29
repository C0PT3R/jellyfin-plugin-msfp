using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.Msfp.Viewing;

/// <summary>
/// What users did with a stand-in that went, onto the owner's item of the
/// same title, without breaking Jellyfin's key: its user data is unique by
/// item, user and key, and Jellyfin's reattaching moves every detached row
/// of the item's keys at once, failing whole when one user already has a
/// row of that key on the item (a favourite on both, say). Such a detached
/// row is merged into the item's first and removed, so the reattaching
/// meets no clash: the most watched and the latest position kept.
/// </summary>
internal static class UserDataMerge
{
    /// <summary>Jellyfin's item ID of detached user data (BaseItemRepository.PlaceholderId, the same in 12.0 to 12.4).</summary>
    internal static readonly Guid Detached = Guid.Parse("00000000-0000-0000-0000-000000000001");

    /// <summary>
    /// Merges <paramref name="other"/> into <paramref name="kept"/>: played
    /// and favourite if either is, the higher play count, the latest play's
    /// date, position and tracks; a rating and a like the kept row's, else
    /// the other's.
    /// </summary>
    public static void Into(UserData kept, UserData other)
    {
        ArgumentNullException.ThrowIfNull(kept);
        ArgumentNullException.ThrowIfNull(other);
        var otherLater = (other.LastPlayedDate ?? DateTime.MinValue) > (kept.LastPlayedDate ?? DateTime.MinValue);
        if (otherLater || (other.LastPlayedDate == kept.LastPlayedDate && kept.PlaybackPositionTicks == 0))
        {
            kept.PlaybackPositionTicks = other.PlaybackPositionTicks;
            kept.AudioStreamIndex = other.AudioStreamIndex ?? kept.AudioStreamIndex;
            kept.SubtitleStreamIndex = other.SubtitleStreamIndex ?? kept.SubtitleStreamIndex;
        }

        if (otherLater)
        {
            kept.LastPlayedDate = other.LastPlayedDate;
        }

        kept.Played |= other.Played;
        kept.PlayCount = Math.Max(kept.PlayCount, other.PlayCount);
        kept.IsFavorite |= other.IsFavorite;
        kept.Rating ??= other.Rating;
        kept.Likes ??= other.Likes;
    }

    /// <summary>
    /// The detached rows of these keys that clash with a row of the item
    /// (same user and key): merged into it, then removed. The count merged.
    /// </summary>
    public static async Task<int> MergeClashesAsync(IDbContextFactory<JellyfinDbContext> factory, Guid item, string[] keys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var detached = await db.UserData.Where(e => e.ItemId == Detached && keys.Contains(e.CustomDataKey)).ToListAsync(ct).ConfigureAwait(false);
            if (detached.Count == 0)
            {
                return 0;
            }

            var users = detached.Select(d => d.UserId).Distinct().ToArray();
            var own = await db.UserData.Where(e => e.ItemId == item && users.Contains(e.UserId)).ToListAsync(ct).ConfigureAwait(false);
            var merged = 0;
            foreach (var d in detached)
            {
                if (own.FirstOrDefault(o => o.UserId == d.UserId && o.CustomDataKey == d.CustomDataKey) is { } o)
                {
                    Into(o, d);
                    db.UserData.Remove(d);
                    merged++;
                }
            }

            if (merged > 0)
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            return merged;
        }
    }
}
