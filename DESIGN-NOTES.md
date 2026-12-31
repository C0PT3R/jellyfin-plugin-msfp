# Design notes: showing peer titles in Jellyfin

A journal, kept as written: the options weighed in 2026-11 and what was
built at each step. Since 0.11.0 (MSFP's revision) much of it is
superseded; the last section says what. How the plugin works today is in
[TECHNICAL.md](TECHNICAL.md).

The first sections were notes only, nothing built yet. The plugin reads paired peers' catalogs
(`libraries` and `titles`), and the engine (msfp-dotnet) keeps them in the
plugin's storage. How
Jellyfin's users would then see and play those titles is still an open
question. These notes list the options, with what was checked against
Jellyfin 12.2.

## What every option has to deal with

- **A peer's catalog carries keys, not metadata.** A title is
  `movie/tmdb/949` plus a kind, a library, language tags, its best copy's
  height and HDR, and IMDb and TVDB IDs: no name, no overview, no
  artwork. The names and pictures have to come from TMDB,
  which Jellyfin's own TMDb provider already knows how to do from a TMDB
  ID.
- **Playing is a call, not a file.** MSFP `play` starts a playback on the
  owning server and gives a ticket. Then `progress` is sent at most every 45
  seconds, then `stop`. A playback counts against the pairing's `streams`
  limit, and it ends after 2 minutes without progress or a media request.
  Anything that reads the media without calling `play` can't work. Anything
  that calls `play` for something other than a person watching uses up the
  peer's limits.
- **Previews.** MSFP version 1 has preview sheets (video sections 5.5
  and 7): the engine relays a peer's, re-encoded, but only with an
  `ISheetEncoder` (.NET has no JPEG codec), which the plugin doesn't give
  yet. See the last section.

## Option 1: `.strm` and `.nfo` stand-ins in a normal library

The plugin writes, for each peer title, a folder with:

- a `.strm` file whose one line is a URL on the plugin's own endpoint, for
  example `http://localhost:8096/Msfp/Stream/<peer>/<title key>`;
- an `.nfo` naming the TMDB ID (`<uniqueid type="tmdb">`).

The library is the operator's ordinary Jellyfin library type, pointed at
the plugin's folder. At play time the plugin's endpoint calls MSFP `play`,
relays the owning server's stream, sends `progress` while the stream is
read, and sends `stop` when the client goes.

**Checked in a throwaway Jellyfin 12.2 container** (jellyfin/jellyfin:12.2,
a `.strm` pointing at a logging HTTP server):

- **Library scan:** the `.strm` URL was **not** requested, not even with
  "extract trickplay images during library scan" and "extract chapter
  images during library scan" turned on for that library. Metadata came
  from the `.nfo`, and the item had no media streams.
- **Trickplay task ("Generate Trickplay Images"):** with trickplay on for
  the library, the task made tiles for real files in another library
  (ffmpeg run on `file:` paths). It did **not** request the `.strm` URL,
  even after the item had been probed once.
- **"Extract Chapter Images" and "Media Segment Scan":** no request either.
- **A full metadata refresh of the item:** no request.
- **PlaybackInfo (the start of playback):** one `GET` with
  `Range: bytes=0-` and `User-Agent: Lavf/62.12.103`, from ffprobe. The
  item then had its streams (two audio tracks, with languages).

So Jellyfin 12.2 probes a `.strm` only at playback, never in a scan or in
the preview and chapter tasks. That is what MSFP needs. To be safe, turn
trickplay and chapter images off for the plugin's library: Dashboard >
Libraries > the library > "Enable trickplay image extraction" and "Enable
chapter image extraction" off. In the API these are
`LibraryOptions.EnableTrickplayImageExtraction`,
`ExtractTrickplayImagesDuringLibraryScan`, `EnableChapterImageExtraction`
and `ExtractChapterImagesDuringLibraryScan`, all `false`.

Trade-offs:

- **For:**
  - Titles appear in ordinary libraries, with search, the home sections,
    collections, watched state and every client.
  - Jellyfin's own TMDb provider fills names and artwork from the `.nfo`'s
    TMDB ID.
  - It works on any platform Jellyfin runs on.
- **Against:**
  - **The playback probe is itself a request to the URL.** If the plugin's
    endpoint answers it by calling `play`, every probe is a playback on the
    peer (it counts against `streams`, and it may make the peer start a
    transcode). The endpoint has to tell the probe from playback, or answer
    the probe without the peer. A cleaner route is an `IMediaSourceProvider`
    (it exists in Jellyfin.Controller 12.2, beside `ISupportsMediaProbe`
    and `IDirectStreamProvider`): it gives Jellyfin the media source,
    streams included, from the peer's `play` answer. Not tried.
  - The stream reaches Jellyfin as a remote URL, and Jellyfin may transcode
    it again. The owning server already chose direct, remux or transcode for
    a coarsened device. The right capabilities have to be passed in `play`.
  - **Stop.** A relayed HTTP stream ends when the client stops reading, but
    pauses look like idle reads. Progress has to come from Jellyfin's
    playback events (`ISessionManager`), not from the relay.
  - **Before first play, items have no languages.** Their streams are
    filled only by the first probe. The peer's `audio` and `subtitles` tags
    could go into the `.nfo` as `streamdetails`; whether Jellyfin 12.2 reads
    those wasn't checked.
  - **Files to keep in step.** The plugin writes and deletes folders as
    catalogs change, and each change sets off a scan.
  - The same title held locally and by a peer shows twice, unless the
    plugin leaves out keys the server holds itself.

## Option 2: a Jellyfin channel (`IChannel`)

The plugin registers a channel per peer, or one for all peers, whose items
are the peer's titles. `IRequiresMediaInfoCallback.GetChannelItemMediaInfo`
is called at play time and returns the media source. That is where MSFP
`play` fits: no files and no probe ahead of time.
`ISupportsLatestMedia` can feed the home screen's "latest" row. These
interfaces are in Jellyfin.Controller 12.2.

Trade-offs:

- **For:**
  - No files and no scans.
  - Playback goes through a call made for it, so `play` happens only when
    someone plays.
  - Nothing is probed or read in the background.
- **Against:**
  - **Channel items live under "Channels"**, apart from the libraries: not
    in the library views or collections. Search reaches them only partly,
    and some clients show channels poorly.
  - **The plugin must supply the metadata itself** (name, overview, images,
    year). That means its own TMDB lookups (a key, a cache, care for TMDB's
    limits), or calls into Jellyfin's provider manager for TMDB IDs that
    aren't in a library.
  - Series, seasons and episodes have to be built as nested channel
    folders. Watched state works per channel item, but next-up and series
    features are weaker than in a TV library.
  - There is no place for local and peer copies of one title to meet.

## Option 3: a FUSE mount (Linux), from a sidecar

A separate process mounts a file system in which each peer title is a
real-looking file (`Film (2000).mkv`). Each read becomes an HTTP range
request on the owning server's stream (MSFP's `file` protocol, media
section 1). Jellyfin sees ordinary files in an ordinary library. The owner
accepts Linux only.

Trade-offs:

- **For:**
  - It is the most "native" option for Jellyfin: files, probing, direct
    play, every client.
  - No playback code in Jellyfin.
- **Against:**
  - **A read is not a play.** MSFP gives media only through a ticket from
    `play`, and a ticket lives only while its playback is live. The file
    system would have to call `play` on open (or on first read), keep the
    playback alive with `progress`, and `stop` on close. But the kernel's
    open and read calls don't say who is reading or why:
    - a scan's ffprobe, a trickplay task, chapter images and a person
      watching all look alike;
    - the `streams` limit is spent on background reads;
    - `progress` positions are byte offsets, not times.
  - **Scans and previews read files.** ffprobe on every new file at scan
    time (unlike `.strm`), and trickplay and chapter tasks reading whole
    files. All of this turns into playbacks and traffic on the peer. They
    must be switched off for that library, and a slip costs the peer
    bandwidth.
  - **HLS can't be a file.** Only MSFP's `file` protocol maps onto reads.
    When the owning server can only transcode (HLS), there's no file to
    show.
  - **Privileges.** The container needs `/dev/fuse` (`--device /dev/fuse`),
    usually `CAP_SYS_ADMIN` or a FUSE-capable runtime, `user_allow_other`
    so Jellyfin's user can read the mount, and mount propagation into
    Jellyfin's container. That is a second process to ship and run.
  - **Latency.** Every seek is a range request across the internet, and
    kernel read-ahead and page-cache sizes interact badly with that.

## Previews from the owning server

Jellyfin.Controller 12.2's public `ITrickplayManager` has
`GetTrickplayDirectory(item, tileWidth, tileHeight, width, saveWithMedia)`,
`SaveTrickplayInfo(info)`, `GetTrickplayManifest(item)` and
`GetTrickplayTilePathAsync(...)`, beside `RefreshTrickplayDataAsync`,
which makes tiles with ffmpeg. From that surface it looks possible for a
plugin to write tiles it got from elsewhere into the item's trickplay
directory and register them with `SaveTrickplayInfo`. That would give a
stand-in item seek-bar previews without reading its video. It wasn't
tried. MSFP version 1 sends them: a `play` answer may carry `trickplay`,
and its sheets are fetched under the playback's ticket (video sections 5.5
and 6.2); the engine relays them re-encoded through an `ISheetEncoder`,
which the plugin would have to give (SkiaSharp, which Jellyfin ships, is
one way; not tried). As the owning server, the plugin sends Jellyfin's
own trickplay (since 2026-11-19).

## Leaning, not a decision

Option 1 with an `IMediaSourceProvider` (no probe of the URL, media
source from `play`) looks like the best fit: library integration, TMDB
metadata for free, `play` called only at playback. Option 2 is the
simplest to get right, and the furthest from how users browse. Option 3
fights MSFP's play model.

## Step 1 built, 2026-11-19

Stand-ins as decided (msfp:// paths, the plugin's channel, a saved source
of their own, streams from the catalog), in the two libraries the plugin
makes; see TECHNICAL.md, "Paired servers' titles". Tried live with two
Jellyfin 12.2 servers running the plugin:
- films and episodes appear with TMDB's names, pictures and summaries,
  in search and in the "Recently Added" rows; episodes at TMDB's place;
- nothing for a film or an episode the server holds; a series held in
  part shows in both libraries;
- a title gone from the peer goes, and comes back as the same item,
  watched state kept; a copy got locally replaces the stand-in;
- federation off empties the libraries, back on fills them.
Learned: on a new server the channel's item doesn't exist until Jellyfin
lists its channels, and refreshing a stand-in fails without it: the
plugin asks the channel manager first. A season gets its name from its
path unless given one. Streams saved before the first refresh of an
episode were lost again once; the next pass saves them again.
Not done: playing (step 2); a stand-in's watched state doesn't carry
over to a local copy that replaces it.

## Step 2 built, 2026-11-19

Playing a stand-in: MSFP `play` on the holders best copy first, the next
on a refusal; the source handed to Jellyfin is the plugin's loopback
relay (`FetchAsync`), probed by the plugin; progress and stop from
Jellyfin's events and the source's close; 3 idle minutes stop it. Tried
live with three Jellyfin 12.2 servers: a film and an episode played
direct from the peer and remuxed to HLS by Jellyfin for the client;
jellyfin-web plays; stop and close reach the peer; a peer at its stream
limit is skipped for the next one (480p copy); with none left, the
playback fails ("busy" in the log); an abandoned playback ends at both
ends. Learned: Jellyfin's probe of a live stream keeps one video and one
audio track only (live TV): the plugin probes the relay itself
(IMediaEncoder) and hands over every stream.

## Subtitles from paired servers, 2026-11-19

Text tracks from the play answer as external WebVTT tracks, served whole
at the relay (parts joined, doubles dropped). Learned: Jellyfin hands an
external stream's own URL to the client when `SupportsExternalStream`
(the loopback relay, which the client can't reach): off, it serves them
at its own subtitle route; that route reads the item's saved source, not
the live stream's, so the plugin saves the playback's streams as the
stand-in's source while it plays. Tried live: English and French tracks,
a cue across two parts kept once, tags removed; shown in jellyfin-web;
burned in by Jellyfin's ffmpeg (reading the relay) for a device asking
for it. PGS from the peer not done.

## Audio choice, 2026-11-19

`play` carries the Jellyfin user's audio and subtitle language settings
(read from the request opening the source). Tried live with a paired
server capping the bitrate, so that it transcodes: French wished gave its
French track, English its English one; Jellyfin named the one track from
the answer. Languages are written as files write them ("fre", not
"fra"). After a playback, the stand-in's saved source returns to the
catalog's at the next pass (30 seconds). Also the first live test of a
converted (HLS) stream from a paired server: it plays.

## Previews from paired servers, 2026-11-19

The engine's ISheetEncoder given (SkiaSharp, Jellyfin's own, 3.119.4 in
12.2, compiled against and not shipped); a playback's sheets kept as the
stand-in's trickplay (GetTrickplayDirectory, SaveTrickplayInfo), fetched
in the background. Learned: Jellyfin's trickplay manifest skips remote
sources, so the stand-in's saved source isn't marked remote (the live
one is). Tried live: A's 320 px set (24 tiles, 10 s) kept on B, listed
with the item, shown on jellyfin-web's seek bar; playback unchanged.
To check per Jellyfin version: the SkiaSharp each ships.

## Busy message, 2026-11-19

An exception while opening a source is a 500, which jellyfin-web shows as
"There was an error processing the request". Jellyfin sets ErrorCode only
before opening. The plugin registers an MVC exception filter
(IConfigureOptions<MvcOptions>) that answers its own PairedBusyException
with PlaybackInfoResponse { ErrorCode = RateLimitExceeded }: jellyfin-web
shows "This media cannot be played at this time due to rate limits." (fr:
"Ce média ne peut pas être lu à cause de la limite de débit."). Tried
live with both holders at 0 streams. Other clients: not tried.

## Kodi, 2026-11-19 (Jellyfin for Kodi 2.2.0, Kodi 21)

Tried live against the stand-ins of step 2: Kodi syncs both libraries
(films, a series split between the server's own library and the paired
one), plays a film and an episode from the paired server; Kodi's stop
reaches the paired server about 2 seconds later (Jellyfin's
playback-stopped event; the spike's lost stop doesn't recur).
Limit: the add-on treats every source that requires closing as live TV
(`playutils.py`: RequiresClosing -> Protocol "LiveTV" -> `live.m3u8`):
no total time, no seeking (`canseek` false), one audio track. Without
RequiresClosing it would direct play the source's path instead, the
plugin's loopback relay, which a Kodi elsewhere can't reach. So nothing
to change on the plugin's side; the fix belongs in the add-on (tell a
channel item's opened source from live TV). Tried 2026-11-20: in the
add-on's `transcode()`, `live` only when the source is also
`IsInfiniteStream` (the "LiveTV" protocol stays, which keeps it from
direct playing the loopback path): Kodi gets `master.m3u8`, the total
time, and seeks. Not yet proposed upstream. A 12-second episode failed
in Kodi (Jellyfin's live HLS of a clip shorter than its segments); a
60-second one played. Kodi itself crashed twice on its known "two
concurrent busydialogs" bug when driven over JSON-RPC.

## PGS subtitles, 2026-11-19

Both ways. Learned: Jellyfin numbers external subtitle files before the
file's own streams, so an embedded track's ffmpeg number is its count
among the streams inside the file, not Jellyfin's index; Jellyfin reads
an external PGS track from disk only (an http path fails), unlike text,
which it converts from http; burning in, Jellyfin seeks the subtitle
input too, so a set that started before the seek point isn't shown
(any external PGS, not the plugin's). Tried live with a generated PGS
track (3 subtitles, one inside the 10-second overlap of two parts):
all six display sets through, once, payloads unchanged; burned in by
jellyfin-web's playback at 1:55; the playback's files removed at its
end. MSFP's conformance check M7 (a PGS part) not run again.

## Skip markers, 2026-11-20

Both ways, through Jellyfin's media segments. Learned: Jellyfin lists a
segment only when its provider ID (the MD5 of the provider's name, UTF-16,
as a GUID) is one of the registered segment providers, which come from
the service container (not from the plugin's types): the plugin
registers "MSFP Federation" there, finding nothing itself, and saves the
markers of each playback under it. Tried live: an intro and credits on a
12.2 server's film, sent with play, kept for the 12.4 server's stand-in;
jellyfin-web 12.4 shows "Skip Intro" and skips to its end.

## Films in several files, 2026-11-20

Decided (owner, 2026-11-20): copy-only join. MSFP serves a copy of
several files as one HLS stream; Jellyfin plays parts one after the
other and can't. The plugin joins them with Jellyfin's ffmpeg (concat
demuxer, `-c copy`, HLS EVENT playlist, ENDLIST at the end; MSFP's
subset allows both), only when the parts match and the device takes them
as they are; refused otherwise. Jellyfin's RunTimeTicks of a film in
parts is the first part's: the copy's duration is the parts' sum.
Tried live: two 90-second parts played on a 12.4 server as one
3-minute film, part 2 at its place after a seek; parts of two sizes
refused with the reason in the log; the folder removed at the end.

## Peers' playbacks in Jellyfin's dashboard, 2026-11-20

A session per playback (LogSessionActivity with no user, device ID
msfp-<handle>, the one the plugin's HLS requests already use), then
OnPlaybackStart / OnPlaybackProgress / OnPlaybackStopped and
ReportSessionEnded. With no user, Jellyfin keeps no watched state for
anyone. Tried live on 12.2: two paired playbacks (direct, remux) shown as
"Server B / MSFP 0.3.0" with artwork, method and position; gone at the
stop. Not seen on the remux's card: Jellyfin's transcode details.
Learned on the way (remux check): Jellyfin makes no session for the
plugin's API-key HLS requests; the job's ffmpeg command is read instead.

## MSFP's revision, 0.11.0 (2026-11-23)

MSFP's revised version 0 (msfp-spec proposals 16 and 17) describes each
copy by its facts and has the viewer's server name the delivery. The
viewer side was rebuilt on it (migration plan, phases 5 to 7); what that
supersedes above:

- **The channel.** Stand-ins are ordinary library items since 0.11.0:
  Jellyfin fetched no metadata for a channel item that shows its sources
  (needed for the decision engine below). A stand-in that plays is a
  shortcut without a target, so that Jellyfin's trickplay and
  chapter-image tasks leave it alone. Those made in the channel move out
  once, keeping their IDs and users' data.
- **The source opened at play, the relay, the probe through it.** Each
  stand-in carries one source per copy from the catalog, with every
  stream written as Jellyfin's own probe would. The play is decided at
  PlaybackInfo by an MVC filter: the copy is read as a plain file behind a
  per-play token, and Jellyfin direct plays, remuxes or converts it here
  as a local file; the paired server's HLS (as a live stream, through
  the relay) only where a plain file can't be had or shouldn't be.
- **The audio switch filter.** Gone: with the plain file, Jellyfin
  switches the file's own tracks; with HLS, another track is a new play.
- **Previews from the next open.** The copy's layout is registered from
  the catalog; the sheets are fetched at the first play's start.
- **Kodi as live TV.** The add-on took sources that must be closed for
  live channels; a plain-file play's source isn't one. Not tried with
  Kodi since.
- **Films in several files.** Not shared this release (the join is
  unused).
- **Watching a remux for re-encoding.** Replaced by the check of what
  Jellyfin makes against the order, refused on a difference.

## Step 4: paired servers' titles among the owner's own (2026-11-28)

Until 0.11, the titles were in two libraries the plugin made, and a
series held in part showed twice: the owner's, and the plugin's with the
episodes the owner lacks. Now they are among the owner's own (what that
supersedes above: the two libraries, but for a server with no library of
a kind). Checked first in a throwaway spike on Jellyfin 12.0 and 12.4,
then live with the build:

- **A scan keeps them.** A folder's scan deletes a child it didn't find
  on disk only when the child has a file path (`Folder.cs`, the
  `IsFileProtocol` test before `DeleteItem`, the same in 12.0 to 12.4 and
  master); an `msfp://` stand-in has none, so scans, refreshes and every
  scheduled task leave it in the owner's library.
- **Where they go.** A film or a series nobody here holds goes into the
  library the owner chose for its kind (by default the first Jellyfin has
  made, passing over one whose folders are all empty); an episode
  of a series the owner holds into that series, under the owner's season
  of its number when it has a folder or holds one of the owner's
  episodes, else under a season of the plugin's with no file.
- **Seasons.** A season with no folder under a series with one gets its
  images saved into the series' folder when the library saves artwork
  into media folders (`ImageSaver`, "season is virtual under a physical
  series"): Jellyfin's own seasons and the plugin's alike, whatever their
  path. The spike, which let Jellyfin make the seasons, found
  `season02-poster.jpg` in the owner's folders for a season only a paired
  server had. Seasons of the plugin's alone don't avoid it; no setting
  of Jellyfin's stops it for one item. The plugin moves such an image
  (written within 15 seconds, named as Jellyfin names it there, at an
  image update) into the season's own metadata folder as soon as Jellyfin
  saves the item, and Jellyfin keeps showing it from there. Measured: the
  file is in the owner's folder for about a quarter of a second, at a
  season's first metadata and at a "replace all images" refresh; at none
  of the others. Jellyfin writes it with `FileMode.Create`, over a file
  of that name the owner had (an artwork tool's `season03-poster.jpg` for
  a season they don't hold): the file's time can't tell the owner's from
  Jellyfin's, so the plugin copies the owner's own images of that season
  into its data folder (at each pass, and before the season is made) and
  puts the one written over back right after moving Jellyfin's out (the
  review of 2026-11-29, finding 1). An image of the plugin's season that
  points into the series' folder is always Jellyfin's (its local image
  provider doesn't read a season of Remote location): one a move missed
  is moved at the next pass, whatever its age.
  The plugin's season rather than Jellyfin's: it has the number, so
  Jellyfin makes none of its own (its season refresh also drops a
  season of its own with that number and none of the owner's episodes),
  and the same item comes back with the same ID as the 0.11 plugin
  series' season, moved.
- **Moves.** Jellyfin works out a saved item's ancestors (the library
  it's in, which users' access goes by), not its children's: a moved
  series' seasons and episodes are saved again after it, or a user with
  that library alone sees the series with none of its episodes (spike,
  S14).
- **A season handed over.** When the owner gets an episode of a season
  only the plugin had, Jellyfin first places the new file in the
  plugin's season (by its number), and an episode's ancestors include its
  season: deleting the plugin's season would have deleted the owner's
  new episode with it. The plugin takes the season's number off (saved,
  named `msfp-released`), then lets the episode go of its season:
  Jellyfin finds an episode's season by number (`FindSeasonId`, the
  series' season pass), and would otherwise put it back before the
  season goes. Just before deleting any stand-in folder the plugin asks
  again what is under it, and keeps it when one of the owner's files is
  (finding 2). Jellyfin's next refresh gives the episode its own (seen live, a season
  folder and a flat series, both ways, the same IDs back when the file
  goes). What Jellyfin made there with no file (missing episodes) goes
  with the plugin's season and comes back at that refresh.
- **A library removed.** Jellyfin keeps a removed library's items until
  its next scan, and never deletes a stand-in series under its folder:
  the plugin moves it to the next library of that kind at its next pass.
  Stand-in episodes in the owner's series go with it at that scan and are
  made again, with the same IDs and users' data, in the next one.
- **Missing episodes** (TheTVDB plugin's): a stand-in counts as a real
  episode for Jellyfin's `RemoveObsoleteEpisodes`, so no number shows
  twice and no paired episode shows as missing.
- **Jellyfin 12.0.** The plugin compiled against Jellyfin 12.0's packages
  with no change: 12.0 is the minimum since.
- **Reviewed 2026-11-29** (plugin-review, findings 1 to 15). Fixed: the
  owner's season images (1), the season handed over (2), a move cut off
  done again at the next pass and run on the plugin's lifetime (3),
  TheTVDB↔TMDB links from the owner's series too (4), `not-started` and
  `first-segment-failed` back to `delivery-refused` with the command line
  found more surely (5), clashing user data merged and a failing item
  skipped (6), favourites back on a series or season made again (7), the
  old library kept while anything of the owner's is in it (8), a
  transcode's place given back once (11), a detached playback stopped
  when its replacement never opens (12), a choice during a pass applied
  at its end (13), "the first" library by name (14), the image move's
  names and retries (15). Not changed: finding 9 (refuted as lasting),
  and finding 10: MSFP's carrier refuses a capability list at the read
  (`PlayReader.Capabilities` is off for MSFP), so a play with
  `capabilities` never reaches the plugin, and a play with no delivery is
  the baseline.
- **Paired servers converting (2026-12-31)**, checked between two real
  servers and in jellyfin-web. Two findings on Jellyfin's live streams:
  a later request (a subtitle track's) finds the source by its ID, and
  one with the stand-in's ID gets the saved source, so the live one
  carries the play's handle and only the client's answer shows the
  stand-in's; and jellyfin-web takes `MediaStreams[DefaultSubtitleStreamIndex]`,
  by place, so each track must be listed at its index.
- **PGS again (2026-12-31).** Lost in the migration (phase 6): nothing
  wrote the file, and the format was compared as `pgs`. Found live once
  it was back: with `-copyts`, a stream starting at 10 seconds had its
  subtitles drawn 10 seconds early; a seek counted from the track's first
  subtitle; and a 1920x1080 said for a 1280x720 stream put them below the
  picture. Checked by frames at 0:43 and 25:16, both ways, and in
  jellyfin-web.
