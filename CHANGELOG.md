# Changelog

What changed in each release of MSFP Federation for Jellyfin, for the
owners of the servers it runs on. Each release's notes on GitHub are its
section here.

## 0.15.0 (2026-12-31)

**New setting: Let paired servers convert their videos for your
viewers** (Settings, off by default). When a device can't play a paired
server's video as it is, that server converts it, within the transcodes
it allows yours, and sends the smaller result: less work for your
server, less to download. When it can't, your server converts, as
before. The other server needs no update.

**Fixed:** text subtitles didn't show while a paired server was
converting for you (its bitrate cap, for instance).

**Fixed:** image subtitles (PGS) didn't show either in that case, nor
when they are a file of their own beside the video. The first time one
is picked, the play waits a few seconds while your server fetches it.

**Fixed:** behind an HTTPS reverse proxy missing from Jellyfin's known
proxies, plays were given an `http://` address: sent unencrypted, or not
playing at all.

## 0.14.0 (2026-12-28)

**The picture of a title nobody else knows** (a home video, say) now
follows its owner's: replaced, added or removed there, it changes on the
paired servers too, at their next reading. It was fetched once and never
again. Both servers need this version.

**Fixed:** an extra kept in several libraries could be missing on a
paired server. It now always comes with its film or series, and shows
where they do.

**Fixed:** names in scripts that need joining characters (Persian,
say), and flags in names, are no longer altered on their way to a
paired server.

**Fixed:** a play whose answer was lost on the way is asked for once
more, and never starts twice on the other server.

**Fixed:** a paired server's list cut short is no longer taken for the
whole list: the one read before stays until the next reading.

**Fixed:** a server's request to join yours through a group could take
up to 10 minutes to show.

**Fixed:** confirming a paired server's new key confirms the one whose
fingerprint you compared. If yet another key arrived in the meantime, it
was the one confirmed; now nothing is, and you compare again.

**Fixed:** a server that left a group could stay listed as a member.

**Groups with a long history** are read much faster.

## 0.13.1 (2026-12-23)

**Fixed:** when a paired server's series took the place of your own (its
library removed from Jellyfin), your users' favourites of its seasons and
what they watched of its episodes didn't come back: the paired series
had only its TMDB ID, and Jellyfin keeps users' data of a series and its
episodes under TheTVDB's and IMDb's IDs. Paired series now have them.
Films and series favourites were never affected.

**Fixed:** what came back from a title that went showed only after
Jellyfin restarted. It now shows at once.

If you already switched with 0.13.0, the lost data is still kept by
Jellyfin: after the update, "Refresh metadata" with "Search for missing
metadata" on each paired series brings it back.

## 0.13.0 (2026-12-12)

**You choose where each paired server's library goes.** Every library a
paired server offers is now read, and listed in its window (and a
group's settings) with how many films and series it holds. For each
kind you pick a destination: one of your libraries, one made by the
plugin, a new library (made at once, under the name you give it), or not
shown. A new library waits for your choice, marked on the server's row,
and nothing of it is shown until then. The plugin no longer makes a
library by itself, and keeps the ones it made until you remove them, or
uninstall it.

**A title in several libraries is shown only once** by default: in the
first library it goes into, yours before the plugin's, and not at all if
you have it already. A setting under "Their titles on your server" shows
it in each library it goes into instead.

At the first start after the update, each library shown before goes on
into the library its titles were in, so nothing moves and your users
keep what they watched; a library that wasn't shown is set to not shown,
and any other waits for your choice.

Going back to 0.12 keeps your users' titles, what they watched and
playback, but not your choices: 0.12 then shows every library the
paired servers offer, until you untick them again on its page, and each
title only once. Coming back to 0.13 restores your choices.

**A paired server's title shows once Jellyfin has its details**, its
name and pictures, instead of as a blank card until then. Jellyfin looks
titles up one at a time: when thousands arrive at once, they appear over
a few hours, the first within minutes.

**A new look for the plugin's page**, now in the dashboard's own menu.
Every list has the same rows, with a picture for each server and group,
and the windows the same layout. Questions are asked in the page's own
window, never the browser's, with a fingerprint to compare shown in
large letters. Messages appear at the bottom of the screen, above the
windows too, and an action that fails always says so. "Their titles" is
a tab of its own (it covers groups too): the libraries waiting for your
choice, the setting, and each server's titles in a table you can filter.
The words are the same everywhere: an operator manages a server, you
send and use invites, transcodes are transcodes, and a server you know
through a group is invited individually.

**Fixed:**
- Saving a setting no longer cuts off every playback in progress.
- The identifications you chose are kept when a library stops being
  offered, or the last pairing ends.
- One title TMDB can't answer for no longer stops identifying the rest.
- Uninstalling the plugin takes paired servers' titles out of your
  libraries, and removes the libraries it made.
- Titles of a kind were not placed while the library they go into had no
  folder item yet.

## 0.12.0 (2026-11-29)

**Paired servers' titles are in your own libraries.** A film or a series
you don't have goes into your films or series library (the first one;
the plugin's page lets you choose another), among your own titles. An
episode of a series you have goes into your series, under your season of
its number, so a series you hold in part shows once, its episodes in
order. A season only paired servers have is one of the plugin's, with no
file: nothing is written beside your files for it (Jellyfin saves a
season's poster into the series' folder when the library saves artwork
into media folders; the plugin moves it straight into Jellyfin's own
metadata folder).

At the first start after the update, every title of the two libraries
"Films from paired servers" and "Series from paired servers" moves into
yours, keeping what your users did with it (watched, position,
favourites), its previews and extras; the two libraries are then
removed. Your users see the titles as they see the library, or the
series, they are in. A server with no films library (or no series
library) still gets the plugin's own for that kind, as before.

**What each paired server provides** is listed on the plugin's page, for
you alone: on your users' screens their titles look like your own.

**Users with a parental limit see only the paired servers you trust.**
A user with a maximum parental rating no longer gets a paired server's
titles unless you trust that server: **Trusted for users with a parental
limit**, under **Manage…** for a pairing and under a group's
**Settings…** for every server the group pairs you with. It's off by
default, so after the update these users see no paired server's titles
until you switch it on. From a trusted server they see the titles rated
within their limit; a title with no rating yet (its metadata hasn't come,
or it's a title TMDB doesn't know) stays hidden from them. They're hidden
everywhere (libraries, search, home rows) and can't be played; titles
already on your server are hidden from them at the plugin's first pass
after the update, two minutes after Jellyfin starts (until then they can
still be listed, not played). Users without a maximum rating see
everything as before. To hide them, the
plugin gives these titles the custom rating `1001` (above every rating
system's highest); you can rate a trusted server's unrated title yourself
in Jellyfin's metadata editor to show it.

**Jellyfin 12.0 or later** (was 12.2): the plugin is built against
Jellyfin 12.0 and checked on 12.0 to 12.4.

**MSFP Media.** The plugin moves to msfp-dotnet 0.11.0-preview: MSFP's
media language is now MSFP Media version 0 (its own specification, which
MSFP carries between servers). Servers on this draft and on the one
before (this plugin 0.11.x, msfp-dotnet 0.8, msfp-go 0.10 and earlier)
stay paired, but don't understand each other on every point (drafts
aren't compatible with each other): update every server you pair with
(this plugin, Overfin, msfp-go 0.12, msfp-dotnet 0.11). What changes for
you:

- A paired server's viewers playing your titles without naming a
  delivery get MPEG-TS, and a copy above the bitrate cap of their
  pairing (or group) is converted to stay within it.
- A conversion your server doesn't make (a codec, keeping HDR, a burned
  subtitle) is refused as such, so their server asks for another one;
  what can't be made even as the simplest form is refused as not
  playable.
- A paused viewer of a paired server shows as paused in Jellyfin's
  dashboard.
- Picking another audio track while a paired server converts a title
  replaces the playback there instead of stopping it first, so a pairing
  with one stream left doesn't refuse it.

**Your files stay yours.** When your library saves artwork into media
folders, Jellyfin writes a paired server's season poster into your
series' folder, over a `season03-poster.jpg` of yours if there is one;
the plugin keeps a copy of your season images and puts yours back right
after moving Jellyfin's out. Nothing of yours is ever under a folder of
the plugin's when it deletes one (an episode you add to a season only a
paired server had included). The library chosen for paired servers'
titles stays chosen when you add another (by default, the first by
name), and moving them there finishes at the next pass if it was cut
off.

**Fixed:**

- Paired servers' films or series no longer wait for ever when your first
  library of that kind by name has only empty folders: by default they go
  to the first library Jellyfin has made. A library you pick yourself is
  kept, made or not.
- When a paired server's title you then got yourself had been marked by
  a user on both (a favourite on each, say), the titles' upkeep stopped
  there; their watched state and favourites are now merged onto yours.
- A paired server's file is served at your server's address only as the
  video or audio type the plugin knows for its container, with headers
  that keep a browser from running it as a page, and its first bytes are
  checked: a playlist passed off as a film is refused before Jellyfin's
  ffmpeg reads it.
- A paired server's subtitle track can't fill your server's memory
  (16 MiB of text, 128 MiB of pictures at most).
- Users without "Allow media playback" can't play paired servers'
  titles, and a playback report only reaches the reporting user's play.
- With msfp-dotnet 0.11.0-preview: a paired server can't fill your
  server with titles (a million at most, a whole list kept only once
  read to its end), its playlists, subtitles and fonts arrive at a pace
  that can't hold your server's slots, and a playback a viewer left is
  ended at its next request. Paired servers' files keep their headers
  that stop a browser running them on the federation route too.

## 0.11.1 (2026-11-24)

**Fixed:** after an update from 0.10.x, titles from paired servers
couldn't be played ("this client isn't compatible with the media"): they
were kept as 0.10.x had read them, without their copies, and 0.11.0 only
asked what changed since. At its first start, 0.11.1 reads each paired
server's titles whole again, once. Like 0.11.0, not compatible with
servers on 0.10.x or older.

**Fixed:** a paired server's file whose audio track or container Jellyfin
had to change was converted in full, its picture too: the picture had no
bitrate, and Jellyfin copies a picture as it is only when it knows one.
It now has the file's overall bitrate, so Jellyfin repackages the file as
it would its own.

## 0.11.0 (2026-11-24)

**Not compatible with 0.10.x or older:** pairings with a server on an
older version (or on the older MSFP draft) stop working until both
servers run 0.11.0 or later. Pairings, groups and settings are kept.

On MSFP's revised version 0 (msfp-spec proposals 16 and 17, msfp-dotnet's
revision): titles from paired servers are described, chosen and played
as your own files are.

### Before you update

- **Pairings stop working until both sides update.** A server still on
  0.10 or before (or on an Overfin or msfp-dotnet of the older draft)
  can't be read by 0.11.0, nor read it: its entry on the plugin's page
  says "Titles not read" and why. Your pairings, groups and settings are
  kept; titles come back once both servers run 0.11.0 or later.
- Titles from paired servers already on your server move out of the old
  "Paired servers" channel once, at the first start: their IDs, watched
  state, positions, favourites and dates are kept, and their names,
  overviews and pictures are fetched again.

### Added

- Each version of a title you share is described to paired servers by
  its file's facts (formats, every track, colour, chapters, skip markers),
  read once from the file's headers with Jellyfin's ffprobe. **Import a
  header read…** (This server) takes a read made for Overfin on the same
  libraries instead of reading every file again.
- A paired server's titles show their picture, audio and subtitle tracks
  before anyone plays them, one version per copy, and get Jellyfin's
  metadata like your own films and episodes.
- Special features and trailers of paired servers' titles, under the
  title they belong to. Their theme songs and videos with **Play paired
  servers' theme songs and videos** (Settings), off by default.
- Seek-bar previews of a paired server's title from its first play.
- "Recently added" shows a paired server's title from the day your server
  first saw it.
- Series that TMDB doesn't know but Jellyfin places on TheTVDB are
  shared, and, where you switch it on per server or group, titles neither
  knows (their name, year and picture).
- Per server and per group: downloads and scans by its viewers, 0 (none)
  by default.
- **Burn subtitles into the picture for paired servers** (Settings), off
  by default.
- The plugin page says why a paired server's titles couldn't be read, in
  one line ("it didn't answer", "it runs an older draft of the protocol
  and needs to update"...).
- [SECURITY.md](SECURITY.md): the plugin's security rules, and what
  paired servers learn.

### Changed

- Your viewers' plays of a paired server's title: the file is read as it
  is, by byte ranges, and Jellyfin plays or converts it here as a local
  file, so the paired server learns little of their devices. It converts
  for you only when the file is above your pairing's bitrate cap, made of
  several parts, or refused as a file.
- Paired servers' plays here: what is made is exactly what was asked, by
  Jellyfin's own transcoder, and checked; anything else is refused.
- Films and episodes from paired servers are ordinary library items, no
  longer in the plugin's channel.

### Removed

- Films in several files are no longer shared (until a later release).

## 0.10.1 (2026-11-21)

Titles from paired servers behave more like your own: series count their
episodes, and subtitles and the quality menu work as for a local file.

### Fixed

- Subtitles from a paired server start as a local file's own would: off
  unless your subtitle settings, or the file, say otherwise. Jellyfin
  turned them on, as it does any subtitle file put beside a video.
- Their tracks are named as Jellyfin names a local file's, in your
  language ("English - WEBVTT - External"), without the paired server's
  own label beside it ("Français - French").
- The player's quality menu says "Auto 120 Mbps" for a paired server's
  title as for a local one: Jellyfin guessed its picture's bitrate from
  its width (8 Mbit/s for 720p) when the file states none, which also made
  it convert for a viewer limited below that. The plugin gives Jellyfin
  the file's real share instead, and players see none, as for the local
  file.
- A series from paired servers now shows how many of its episodes are
  left to watch, its watched percentage and its watched mark, as its
  seasons do; its whole list of episodes and "Next up" work again. The
  series and its seasons were made in the plugin's channel, and Jellyfin
  counts no episodes for an item from a channel; they are now ordinary
  library items (those made before are moved at the next pass). Only
  films and episodes stay in the channel, for their Play button.
- This is also the likely cause of seasons and series from paired
  servers disappearing and coming back, without the seek-bar previews
  their episodes had: on the test servers, they now stay through library
  scans and metadata refreshes.

## 0.10.0 (2026-11-21)

The Federation page reads better and keeps itself up to date
(msfp-dotnet 0.7.1-preview).

### Changed

- A group's window: under its name, a row of short badges (what you share,
  its streams, how new members are accepted), each opening **Settings…**;
  then tabs **Members**, **Waiting for you**, **Invites** and **Banned**.
- One **Settings…** window for a group: what you share with it and its
  limits, what you show from it, how new members are accepted, and for
  the owner its name and invites a day. The three **Change…** windows are
  gone.
- Invites can be copied again, at any time: **Copy** on each one not used
  yet, under Individual and in a group's **Invites** tab.
- The page updates by itself when something happens (a server asking,
  accepted, gone), without reloading it.
- In a member's **More…**, **Ban…** comes last.
- **Invite a server** and **Create a group** look the same as **Use a code**.
- Libraries are listed by their name alone.
- Windows keep their title and buttons in place; only what is between them
  scrolls.

## 0.9.0 (2026-11-21)

A group is managed as a whole, like a server, and invites come from where
they belong (msfp-dotnet 0.7.0-preview).

### Changed

- The tabs **Individual** and **Groups**. "Make a code" is gone: **Invite a
  server** under Individual, **Invite…** on a group.
- A server that used an invite to one of your groups waits in that group,
  under "Waiting for you", not among your servers.
- A group's window shows what you share with it, what you show from it and
  how new members are accepted, each with **Change…**. Members have no
  sharing window of their own; **Invite individually** is in a member's
  **More…**.
- **What you show from a group** is one choice for the whole group: every
  member's libraries, all shown unless you untick them.
- **Create a group** and **Use a code** for a group invite ask what you share
  with the group, and its limits, from the start.
- New members: one checkbox, **Automatically accept new members**, in each
  group's **Settings…**, off by default. On, a new member is accepted at
  once: there are no waiting days any more.

## 0.8.0 (2026-11-21)

Servers you pair with yourself and servers you know through a group are
told apart: MSFP's relations (msfp-dotnet 0.6.0-preview).

### Changed

- **Servers** lists the servers you paired with directly, those you asked,
  and those asking you. Servers you know only through a group are under
  that group, each with its own "Manage…".
- Joining a group no longer pairs you directly with the server that
  invited you: you are paired through the group.
- A server you know through a group can ask to pair with you directly:
  "Accept" or "Refuse" on its row. You can ask too, with "Pair directly" in
  its window; its fingerprint is shown, to compare if you like.
- "Unpair" ends only the direct pairing: a server still in one of your
  groups stays paired through it.
- Leaving a group unpairs you from the servers you knew only through it;
  tick those you want to stay paired with, and their owners are asked.
  Dissolving a group can let each member choose to stay paired.
- "Block…" ends everything with a server and keeps it out of all your
  groups. Ending a pairing in any other way no longer keeps a server out.

### Fixed

- The plugin's files said version 0.5.3 since that release, whatever the
  plugin's version: the assembly and file versions were set by hand and
  no longer followed it. They now come from the plugin's version.

## 0.7.0 (2026-11-21)

### Added

- Ending a pairing that is this server's only one through a group now
  says so first, naming the group. Afterwards nothing from that group
  would reach this server, and nothing from this server would reach the
  group. The window offers to open the group instead, to leave it. A
  group in that state shows "No way in" in the Groups list and in its
  window.
- A way back into such a group: a new code for it, from a member, used
  under Servers. This server is a member already, so nobody adds it again;
  once that member's operator accepts, the group reaches it again.

### Changed

- Asking a member to pair, in a group this server has no way into, is
  refused with the reason. Before, the request was kept as sent but never
  arrived.
- msfp-dotnet 0.5.0-preview.

### Fixed

- After Jellyfin restarted, or updated the plugin, while the plugin was
  still opening its MSFP side (a settings change, a large library's first
  reading), the old MSFP side could keep running beside the new one. Jellyfin
  stops each plugin within a bounded time, and the plugin waited for the
  opening to finish first. The plugin now stops its MSFP side at once, and
  never opens one once Jellyfin has stopped it.
- A group's owner could be locked out of its own group: after naming an
  admin who was leaving at the same moment, the owner's next changes
  (settings, invitations, dissolving) could be held forever. Fixed in
  msfp-dotnet.

## 0.6.3 (2026-11-21)

### Fixed

- After a paired server's key was stolen and replaced, its group events
  (a member leaving, a ban, a new name) could take up to 10 minutes to
  reach the other members. They now arrive as soon as each member has
  moved to its new key.

### Changed

- msfp-dotnet 0.4.1-preview.

## 0.6.2 (2026-11-21)

### Fixed

- A library shared only with a group showed none of its titles to the
  group's members: its titles were never identified. They are now, as for
  a library shared with a server.
- Playing a paired server's title in the 30 seconds after a pairing ended
  could fail with "No paired server could play this title now", though
  another paired server held it: the plugin tried only the servers its
  last pass had found. It now looks again when one of them isn't paired
  any more.
- A film whose file sits directly in a library's folder (no folder of its
  own) was held under Identification "to check", even with a TMDB tag in
  its file name: the plugin compared the library folder's name with the
  film's. It now goes by the file's name there.

## 0.6.1 (2026-11-21)

### Changed

- The configuration page is redesigned. Its tabs are Servers, Groups,
  Identification, This server and Settings.
- Servers and groups are compact lists, each with its status in a colored
  badge (paired, waiting for you, new key to confirm, can't be called…) and
  only the button it needs now. Everything else about a server is in one
  window: what you share with it, what you show of it, what its viewers
  may use, its key, its titles, and ending the pairing.
- "Make a code" and "Use a code" are buttons; codes not used yet are listed,
  and can be withdrawn.
- The titles waiting for identification are a compact table (one line
  each: the folder, why, the best match), and the ones you chose are folded
  under "Your choices".
- Plainer words: library kinds as words, dates in your format, no doubled
  messages; a peer's titles link to TMDB.

## 0.6.0 (2026-11-20)

### Added

- Groups (MSFP's groups part): under the new Groups tab, create a group,
  invite servers with a code, answer members' requests to pair, share
  with the group as with one server (one pool of streams and conversions
  for all its members), name admins and an heir, give the group away,
  ban, block, leave or dissolve.
- Pairing codes can serve up to 100 servers and work up to 30 days, and
  can invite to a group. A group's code says so before it's used.

### Changed

- MSFP is version 0 now (it was numbered 1): servers still on the former
  numbering can't talk to this one until they're updated too. Codes made
  before no longer work.
- msfp-dotnet 0.4.0-preview.

## 0.5.3 (2026-11-20)

### Added

- The plugin has a logo, the MSFP logo: in Jellyfin's plugin catalog and
  among the installed plugins.

## 0.5.2 (2026-11-20)

### Changed

- The configuration page is in tabs: Peers, Settings, This server and
  Titles. Help texts are shorter, the rarely needed settings are under
  "Advanced", and the controls are Jellyfin's own (dark text areas,
  checkboxes, a red button for the stolen key and for ending a pairing).
- The dialogs (Offered, Read, Limits, Titles read, Check) have a title
  bar and their buttons at the bottom. The titles read from a paired
  server are shown as a table, and reading every library ticks them all.

## 0.5.1 (2026-11-20)

### Fixed

- Playing a paired server's title for a moment no longer marks it as
  watched: it now has its runtime from its first play, so Jellyfin marks
  it watched past 90%, and keeps the position in between, as for your
  own titles.

### Changed

- The "Titles read…" dialog says how many titles were read from a paired
  server, by kind, and pages through them 1,000 at a time (it showed only
  the first 1,000).

## 0.5.0 (2026-11-20)

### Added

- The audio language of a paired server's title can be changed while it
  plays, also when the paired server converts the stream (which then
  carries one audio track): the plugin plays it again with the chosen
  track, at the same position. A track picked on the title's page before
  pressing Play is now honoured too.
- What your users watched, half-watched or marked favourite on a paired
  server's title carries over when you get that title yourself.

### Changed

- No more empty "Paired servers" tile in My Media: the plugin's channel
  stays out of every user's list. Its titles are where they were, in the
  two libraries the plugin makes.

### Fixed

- Several viewers of one title at the same time (a watch party, or a
  playback left over) no longer lose their playbacks after 2 minutes:
  each one's progress now reaches the paired server.
- A long pause no longer ends the playback, even with clients that report
  seldom while paused (Kodi's add-on): every playback a viewer is still
  on is reported each minute.
- A playback the paired server ended (its owner, the pairing, a library
  no longer shared) is let go of at once.
- Paired servers' titles play right after Jellyfin starts; before, they
  failed for its first 2 minutes.

## 0.4.0 (2026-11-20)

### Added

- Skip markers (intro, credits) both ways: yours are sent with your
  titles, and paired servers' show on theirs.
- A film stored in several files is shared, as one stream, when its
  parts match.
- Paired servers' playbacks show in Jellyfin's dashboard, one session
  each.

### Changed

- A remux that Jellyfin turns into a full conversion now counts as a
  conversion, and is stopped when none is left for that paired server.

### Fixed

- Picture subtitles (PGS) chosen by a viewer's settings no longer stop
  the playback.

## 0.3.0 (2026-11-20)

The first release. Early: try it on a test server first.

### Added

- Pairing with other MSFP servers, by a one-time code exchanged between
  owners, with limits for each pairing (streams, conversions, bitrate).
- Sharing the libraries you choose with each paired server. Your titles
  are identified against TMDB before they are shared, and the ones the
  plugin isn't sure of wait for you on its page.
- Their viewers playing your titles: the file as it is when their device
  can play it, converted by Jellyfin when it can't, with subtitles (text
  and pictures) and seek-bar previews.
- A limit on conversions at once on your server, your own users and
  paired servers together; your own users are never refused.
- Paired servers' films and series in two libraries the plugin makes,
  with their subtitles and previews, played from the best copy first and
  from the next server when one is busy.
