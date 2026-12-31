# MediaHealth for Emby

An Emby plugin that checks movie and TV files for problems and fixes the ones it safely can.

## What it checks

| Problem | How it is found | Fixed by the plugin? |
|---|---|---|
| Contents changed but size and date didn't (bit rot, bad disk or copy) | XXH64 checksum saved on the first full read, compared on later checks | No: replace from a good copy |
| Copy differs from the original (bad copy or move) | A newly checked file with the same name and size as a file on record, at another path or at the path it was moved from (kept 180 days), but a different checksum. Needs "Keep a checksum of every file" | No: keep the good one and copy it again |
| Damaged copy (blocks of zeros) | every 64 KiB block during the full read (or, with checksums off, a small read every 16 MiB); one run of 4 MiB, 4 MiB in total, or 3 runs of 1 MiB+ is flagged | No: replace the file |
| Can't be opened, no video, empty, missing | ffprobe | No |
| Start or end won't play (cut-short download) | decodes 6 s at the start and 6 s from 20 s before the picture's end. A start that gives no picture is tried again over 30 s and a minute in before it is called damage | No: replace the file |
| Silent sound runs on after the picture ends | where the last picture and the last sound packets are, then the loudest sample after the picture on every audio track (ffmpeg `volumedetect`); silent at or below -50 dB (setting) | **Yes**: the file is cut where the picture ends, by stream copy |
| Sound carries on after the picture ends | same, when any track has sound there | No, never trimmed: play the end |
| Wrong pixel shape (squished on a Roku) | the H.264/HEVC header's sample aspect ratio (ffmpeg `trace_headers`) against the container's | **Yes**, by stream copy, no re-encode |
| Pixel shape a hair off square (19999:20000, 481:480) | same | **Yes**, set to 1:1 |
| Unusual picture shape | display aspect under 1.2 or over 2.8 | No: check by eye |
| A 3D copy that Emby doesn't know is 3D | in 3 or more of 5 frames the top half of the picture matches the bottom half (or the left the right); gone once Emby's 3D format is set | No: set the 3D format in Emby |
| Matched to a title from another year | the nearest folder named like `Title (1986)` against Emby's year (the show's year for episodes) | **Yes**, from the button, when Emby's year is the right one: the folder is renamed to Emby's year. A wrong match is fixed with Identify in Emby |
| Matched to a different title than the folder's | the folder's title against Emby's title, original title and sort title, when the year fits; accents, punctuation, "the", and "III" against "3" don't count | **Yes**, from the button, when Emby's title is the right one: the folder is renamed to Emby's title. A wrong match is fixed with Identify in Emby |
| Metadata file (.nfo) can't be read | the .nfo named like the video, and movie.nfo: empty, only zeros, or XML that doesn't parse. A plain-text .nfo is left alone | **Yes**, from the button: the bad .nfo is backed up and removed, and Emby is asked to write a new one (it does when the library has Nfo ticked under Metadata savers) |
| The show's tvshow.nfo can't be read | the same test on tvshow.nfo in the show's folder, once per show (listed on its first episode) || **Yes**, same as the row above |
| Episode number in the file name differs from Emby's | `S02E05`, `S02E05-E06` or `2x05` in the file name against Emby's season and episode | No: Identify, or rename the file |
| Episode Emby couldn't number | Emby has no episode number for the file | No: rename like `Show S01E02.mkv` |
| Episode is in another season's folder | `Season 02` against Emby's season; specials are left alone | No: move the file |
| The same episode twice | two files Emby has as the same episode of a show. Copies that differ in a version word (Remastered, 1080p...), picture size or picture shape are two versions and are not listed | No, and nothing is ever deleted: look at both |
| Very short / very low bitrate | under 1 minute / under 250 kbit/s | No |

Checks only read the files. With **Keep a checksum of every file** (on by default) the first check reads each file in
full and saves its checksum; that works on any storage, not only ones with their own checksums (like ZFS). A file whose
size and date are unchanged is later only re-read and compared, with no decode tests; a changed file gets every check
again and a new checksum. Reads are capped (30 MB/s by default). A run waits while anyone is playing something: no new file is
started, and a file that is half read stops where it is. ffmpeg and ffprobe run at below-normal priority, and a fix
copies its file at about the same cap (ffmpeg's `-readrate`, worked out from the file's bitrate). A run goes until every due file is checked, unless a time limit is set; the next run then carries on. Changed files are checked again;
unchanged ones after 90 days.

## Fixes and backups

Two fixes rewrite the video, both stream copies with no re-encode:

- **Pixel shape.** A value a hair off square goes to 1:1. Two values within 1% of each other that are not square
  (41:45 in the file, 4320:4739 in the video) are the same shape spelled twice and are not listed at all. Two values further apart are set to the file's, but
  only from the Fix button after a look by eye, never during the scheduled run.
- **Silent end.** When the sound runs on 5 seconds or more after the last picture and all of it is silent on every
  audio track, the file is cut where the picture ends. The silence is measured again right before the cut. An end
  with sound in it is listed and left alone.

- **Folder named with the wrong year or title** (button only). When Emby's match is right and the folder's name is not,
  the folder is renamed to Emby's year, or to Emby's title and year, together with the files in it that carry the old
  name (the video, its subtitles, its .nfo, backup files). Nothing is rewritten or deleted, so there is no backup:
  renaming back undoes it, and the run log lists every old and new name. Emby is then asked to scan the library.
  Another plugin that remembers files by path (SubTools' backup list, for one) will not know the new names.

- **Wrong match** (button only). For "matched to a title from another year" and "matched to a different title" the
  plugin asks Emby's own metadata search (the one Identify uses) for the title the file or folder name asks for. An
  answer with that title and the folder's year is shown on the finding's line as "Suggested match", with a link to
  look it up. **Re-match ticked files to the suggested match** has Emby match the item to it and fetch its metadata
  again, as Identify does. No file is renamed.

A fix asked for while a check is running starts at once: the check gives up the file it is reading, does the fix,
and reads that file again. The line at the top of the page says what is being fixed. A Fix button is greyed out until
a file in its group is ticked, and it only acts on the ticked files of its own group. An .nfo finding shows the
file's full path and a **Show contents** button (a browser can't open a file on a share by a link).

Fixes work like SubRemover's rewrites: the fixed copy is written next to the file (`.mediahealth-tmp`), checked
(same tracks; for a pixel shape the same length and the new shape in both the container and the video header; for a
trim the whole picture still there), the original is backed up
(`Movie.mkv.mediahealth.bak` next to it, or a backup folder), then the copy takes its place. A crash part-way is cleaned
up at the next run. The Backups tab restores a file; a restored file is never fixed again automatically (a Fix click still works). Backups older
than 30 days (setting) are deleted at the start of a run, and only come off the list once their file is really gone.
Run logs (`MediaHealth-*.txt` in the `MediaHealth-logs` folder next to the plugin's settings) are kept 30 days.

## Notifications

With **Send a notification when a run finds new problems** on (the default), a check run that finds something new
sends one message at its end through Emby's own notifications: the files with problems they didn't have before (the
first 10 by name, the rest counted) and fixes that failed. To get it, open Emby's Settings → Notifications, press Add,
pick the notifier (email, Pushover, Telegram...), and tick **MediaHealth found problems** under Plugins. A run that
finds nothing new sends nothing.

Fixes run only from the **Fix ticked files** button, unless **Fix wrong pixel shapes during the scheduled run** or
**Trim silent sound that runs on after the picture ends during the scheduled run** is on (both off by default).

## Tasks

- **Check media health**: every 30 days (Emby has no monthly trigger; change it under Scheduled Tasks), and the Check now button. While a check or a fix runs, the page shows a **Stop** button: what was checked so far is kept, and a half-done fix leaves the original file as it was.
- **Fix or restore chosen media**: started by the page's buttons.
- **Check for MediaHealth updates**: daily at 5 AM.

## Updates

The plugin updates itself from this repository's [releases](https://github.com/Snake98bm/Emby.MediaHealth/releases),
the same way SubTools and AudioRemover do. Once a day it asks GitHub for the newest release; with **Install updates
automatically** on (the default) it downloads `Emby.MediaHealth.dll`, checks its size, SHA-256 and version, and puts
it in the plugins folder, keeping a copy of the old DLL. The new version starts working when Emby restarts; with
**Restart Emby after an update is installed** on, the plugin restarts Emby itself once nothing is playing, recording
or running. **Update to beta versions** (off by default) also takes pre-releases, which are tags with a dash such as
`v0.3.0-beta.1`.

To install by hand, copy `Emby.MediaHealth.dll` from a release into Emby's `plugins` folder and restart Emby.

## Build

```
dotnet build src/Emby.MediaHealth/Emby.MediaHealth.csproj -c Release
dotnet test -c Release
```

The tests run real ffmpeg (on PATH, or `MEDIAHEALTH_FFMPEG_DIR`) on generated videos, including a Kranks-style file
that is fixed and restored.

## Logs tab and backup clean-up (0.2.12)

- **Logs tab**: every check and fix run's log can be read on the page, newest first, with "Only warnings and errors", "Hide detail lines", Copy path and Download. "Keep run logs for (days)" is on this tab.
- **Backups tab**: holds the backup settings, lists backups with the date first, and has "Look for backup files on no list". That finds `.mediahealth.bak` files next to videos that are on no restore list. Nothing is deleted until files are ticked and "Delete ticked files" is clicked. A backup whose video is missing or empty is never deleted there, and nothing is looked for or deleted while a fix is running.
- **Problems tab**: each group has "Select all" and "Mark ticked as fine".
- Tabs are in the order Problems, Settings, Updates, Backups, Logs.

## 0.2.13

- **Start the check** (Settings): every day, every week (Sunday) or every month, with a start hour. A run only reads new files, changed files and files due for their re-check. Start times set by hand in Emby's Scheduled Tasks are left alone until this setting is changed.
- **Copy differs from the original**: see the checks table. A moved file is compared with the checksum it had at its old path (kept 180 days).
- **Estimated finish**: the status line says about how long the running check still needs, and the "Now" line says when a pixel-shape or trim fix should finish.
- A file matched to its own name (Orientation Day.avi in a folder named for the set) is no longer listed as a title mismatch.

## 0.2.14

- A show whose folder has no year in its name ("Shows\The Middle" matched as Malcolm in the Middle) is now held against Emby's title for the show, and gets a suggested match.
- A show's wrong match is listed once, on the show's first episode, not on every episode.
- Wrong matches and episode numbering problems are listed at the start of a run for every file Emby has, also for files the check has not read yet.

## 0.2.15

- **Report a file** tab: for a file with a problem MediaHealth didn't list (or a false alarm). Paste the file's path, say what is wrong, and it makes a text with what Emby, MediaHealth and ffprobe say about that one file, to post on the forum. "Remove names" replaces folder names, the file name, titles, ids, server and user names by stand-ins; the year, episode number and size words stay. Nothing is sent anywhere by the plugin.

## 0.2.16

- **Deep check** (Settings tab, off by default): decodes each film from start to end, once per file, to find damage in the middle that the start and end tests can't see. Two levels: **Keyframes only** (light on the processor, the disk sets the pace: about 2 to 4 minutes for a 1080p film) and **Full decode** (every picture and all sound: about 10 minutes for a 1080p film, about 50 for 4K). It keeps to the read speed limit, works at low priority, and stands still while anyone is watching, carrying on from where it stopped. Findings are listed only, with roughly how far into the film the first error is.
- The deep check also lists a film whose picture stops long before its sound does.
- A time limit per file for the deep check (180 minutes as installed); a file that runs into it is listed as "ran out of time", not as damaged.

## 0.2.17

Fewer findings that aren't problems, from the first full list on a real library (263 files listed, most of them fine):

- **A two-episode file** ("S01E01-E02", "1x17 & 1x18") that Emby lists under either of its numbers is no longer listed.
- **Same title, other number**: when Emby's title for the episode is the one in the file name, the file is the right episode and only its number is old (TheTVDB renumbers seasons and Emby follows). These get their own group, "File name has an older episode number", with a **rename fix**: the file takes Emby's number, with its .nfo, subtitles, .bif and backups. A season is done together, so S12E16 can become E17 while the old E17 becomes E18. A file is left alone when the number it needs belongs to a file that isn't moving.
- **Titles differ too**: the line now says so, because there Emby may be showing the wrong episode. No rename is offered for those.
- **Extras and dated recordings** ("s01extra01", anything under an Extras folder, "2026_12_06" recordings) are no longer listed as episodes without a number.
- **The same episode twice** is not listed for two files whose names give different titles (one of them is a wrong match, not a copy).
- A film whose folder year is two years off Emby's, with the very same title, is no longer a wrong-year match.
- Findings that come from Emby's own data are written to the run log, and the list shows Emby's size for a file that hasn't been read yet (it said 0 GiB).

## 0.2.18

- **Drop-down lists** on the page are easier to read: options are black on white and the chosen one is white on green. Before, on a light Emby theme the chosen row looked like the unselected one.
- **Time left right from the start**: a check used to show no estimate for its first 5 minutes. Now it shows one from the pace of the run before, and switches to its own pace after 5 minutes. On a first run it says the estimate comes after about 5 minutes.
- **The same episode twice** now says which copy looks like the higher quality one (the full-length one, else the larger picture, else more data for each second) and each line shows the file's size. A new button, **Delete ticked files (the other copy stays)**, removes the copy you tick. It never deletes a file whose other copy is ticked too, missing or empty.
- **Damaged files can be deleted from the list**: the groups that say "replace the file" (blocks of zeros, can't be opened, empty, no video, start or end won't play, deep check damage, very short) have a **Delete ticked files** button. A film in a folder of its own takes the folder with it, once no other video, no backup and no file over 100 MB is left there. An episode leaves its season folder alone, and a library's own folder is never removed.
- Both deletes ask first, are from the button only (never part of a scheduled run), and keep the deleted file as a backup the way the Backups tab is set, so **Restore** brings it back until backups are cleaned up. With backups set to None the file is gone at once.
- **Every line shows the file's name with its extension** above the full path.
- **Re-match**: the item's name and year are now set to the suggested title before Emby fetches, because a metadata provider with no id of its own searched by the old name and found the old film again. The finding also stays listed, marked "Re-match asked", until Emby really shows the new title; before, it left the list the moment Emby was asked.

## 0.2.19

- **Time left goes by the last hour**, not the whole run: a check that ran fast all night and slow all morning showed the average of the two, which was neither. When the last hour and the run's average are far apart, both are shown, as a range.
- **Specials named without a number** are no longer listed as the same episode twice when their names differ: a film and its "Introduction", or another film Emby gave the same number (11 Babylon 5 files).

## 0.2.20

- **Libraries to check** (Settings): a tick box for each Emby library. Untick one to leave it out, for example Live TV recordings. Files in a library that is left out are not read, and what was listed for them comes off the Problems tab at the next run. With every box ticked, libraries added later are checked too.
- **Check new files when Emby adds them** (Settings, off as installed): about five minutes after Emby has added the last new movie or episode, the check starts by itself and reads only the files it has never read. Several files added together make one run. Re-checks of older files stay with the scheduled run.
- **Three buttons on every row**: Mark as fine, **Check if playable** (reads that one file again now and says whether it opens and its start and end play), and, in the groups whose fix is a delete, **Delete file** (asks first, keeps a backup like the group's delete button).
- **Check ticked again** on every group, for several files at once: after you put a new copy in place, or when a share was offline during the check.
- **Why a file can't be opened**: the finding now quotes what ffprobe said and what it most likely means (the file starts with zeros, an MP4 whose index is missing because the copy stopped early, not a Matroska file, no right to read it, the share didn't answer), where it used to say only "ffprobe can't read it".

## 0.2.21

- **TV recordings (.ts) are no longer listed as "won't play at the start" or as 3D.** A recording's clock starts at hours, not zero, and the start test and the 3D test asked ffmpeg for a point far past the end of the file: 0 frames, or the same last frame five times. Both now count from the file's own start. The line "Invalid frame dimensions 0x0" that a recording gives before its first picture header no longer counts as a decode error. Files listed for these reasons are read again by themselves at the next run, once.
- **Skip these file types** (Settings): enter `.ts` to leave TV recordings out of the check altogether, wherever they are. Several types are separated by spaces or commas.

## 0.5.0

Two fixes that were refused by their own after-check (forum report):

- **Pixel shape on MP4**: frame sizes like 1916x1036 came out a hair off square again (28801:28800, 32767:32766) and the fixed copy was thrown away. ffmpeg's `-aspect` option rounds the shape to numbers up to 255. The fix now leaves that option out when it can't carry the shape exactly, and tries the other way before giving up.
- **Silent end trim**: "its picture ends at 0.0s" on a copy that was fine. When no picture was found in the copy's last half minute (another track keeps the file long, or cover art is listed as the first video), that was taken for no picture at all. The last picture is now looked for, and cover art is never taken for the film's video in any test.

## 0.7.2

- **The update check asked for a restart of Emby every day** when Emby kept running the old version after an update, for example because a second copy of MediaHealth's DLL is in the plugins folder. It now asks once. When Emby was restarted and the old version still runs, the Updates tab says so and no restart is asked for.
- The Emby log says when an update is in place and waits for a restart.

## 0.7.1

- **Deep check, keyframes only**: some good films (a run of Doctor Who episodes) were listed as damaged with thousands of lines like "mmco: unref short failure" and "number of reference frames exceeds max". Leaving out the pictures between the keyframes causes those lines by itself. Such a film is now decoded once more with every picture, and it is only listed when that finds something. Files already listed this way are looked at again at the next check, without a click.
- **A film that can never be opened** because of a bad spot on the disk, or that is cut off in its first few hundred bytes, was taken for a drive that is away and skipped at every run. When the same read error comes back on a second try while the library can be read, it is now listed.
- **A share that goes away in the instant a fixed copy takes the video's place**: MediaHealth keeps on record which video was left half way, and puts its original back (or its backup on the Backups tab) as soon as the share is there again.

## 0.7.0

Fewer wrong findings:

- **A drive or share that drops out is no longer read as damage.** A file that can't be opened just now is skipped and tried again at the next run, in the play tests, the deep check and the check for missing files. When several files in a row are gone from one library, none of them is listed. What was on record is kept.
- **TV recordings in the deep check**: a recording that starts or stops in the middle of a picture is no longer listed as damaged, and a jump in its clock no longer counts as missing picture or low quality.
- **Deep check, keyframes only**: films with few full pictures, Theora films and films cut out of a longer one are no longer listed as cut short.
- **A sound track this server's ffmpeg can't decode** gets a note of its own instead of "won't play".
- **A file that is still being copied** is left for the next run (with "Check new files" on, for a run 15 minutes later).
- **The year on a folder** only counts when it is the film's or show's own folder, not a collection's. Disc images and disc folders are left out.

Found where it was missed:

- **Full decode** finds a picture that stops long before the sound, and lost pictures after a pause for playback.
- **"Mark as fine" belongs to the file it was given to.** A new copy with the same problem is listed again.
- A test that ran out of time is made again at the next run.

Safer fixes, deletes and restores:

- **Keep this much free on the drive** (Backups tab, 100 GB): a fix that would leave less isn't started.
- A second copy of an episode is only deleted when the copy that stays has been checked. If it hasn't, it is checked first.
- A year or title rename only touches the film's or show's own folder, never a library folder or one that holds other titles.
- Backups follow a film whose folder was renamed or moved, also for Restore and the clean-up. The backup of a film that is damaged or missing is kept past its date.
- Restore refuses when the film's drive or folder can't be reached. Half-made backup copies are cleaned up after a crash.
- Unticking a library, or a filter on the path, hides its files instead of forgetting them.
- The page answers while a check looks through the library. "Counts as silent" can't be saved empty or above -20 dB.
- The file report leaves out more names when names are removed.

## 0.6.7

- **The check picks up again after any restart of Emby.** Until now a running check was only started again when MediaHealth's own update restarted Emby. Now a check that is cut off by any restart (another plugin's update, a reboot, a crash) starts again two minutes after Emby is back and carries on with the files that are left. A check you stop yourself, with Stop on the page or in Emby's Scheduled Tasks, is not started again.

## 0.6.6

- **Shape comparison pictures are fetched ahead.** For every file listed under "Unusual picture shape" (the first 12), the page fetches the ten pictures in the background as soon as the list shows, two at a time, so "Compare shapes side by side" opens with them ready. The server keeps the pictures it made in memory (150 at most), so opening the page again doesn't read the files again.

## 0.6.5

- **Shape comparison: make it big.** Click a picture or "Make big" and the comparison fills the window, every shape side by side in one row at the same height, with the arrows and the "Set to" buttons. Esc, Close or a click beside the pictures goes back. The pictures are fetched larger (up to 1280 across) so they stay sharp.
- **AVI files: "Make MKV at 4:3".** An AVI can't hold a picture shape, so until now it only got a preview. The button under the comparison now copies its video and sound into an MKV with the shape set. Nothing is re-encoded. The copy is checked against the AVI (tracks, length, where the picture ends, sound and picture in step) before the AVI is moved to the backup, and Restore puts the AVI back and removes the MKV. The MKV keeps the file's name, so subtitles, the .nfo and pictures named after it still fit. Emby sees it as a new file, so a library scan is asked for. It needs backups to be on, and it isn't offered for an AVI that holds H.264 or HEVC with B-frames, where a plain copy would get the picture timing wrong.
- **Deletes have their own queue.** A delete no longer waits behind a fix or a re-check of another file: deletes are done one by one beside whatever else runs, and the page shows them on a "Delete" line of their own. With a backup folder they used to wait in the fix queue, because each copies its file to the folder first. A delete still waits when its own file is being fixed, checked or restored at that moment.
- **Shape comparison: ten moments, fetched at once.** Ten moments of the film instead of five, all fetched when the comparison is opened (two at a time), so the arrows switch without a wait.

## 0.6.4

- **TMDB key: the long "API Read Access Token" works too.** 0.6.3 only took the short 32-character "API Key". Either one can go in the Settings box now.

## 0.6.3

- **Unusual picture shape: compare side by side, then set it.** Each row has "Compare shapes side by side": one picture from the file, shown as it plays now and at 4:3 (and at 16:9 for a DVD-size picture). Under the one that looks right is a button that sets that shape in the file: a copy without re-encoding, checked, with the original kept as a backup. MKV, MP4 and MOV only; an AVI gets the preview alone. Never done by a scheduled run.
- **"Check if playable" says what it is doing.** It is an automatic test, nothing opens or plays. The row now shows "Waiting to be checked again (2 ahead of it)", then "Being checked again now", then the result with its time, and the button greys out while it waits.
- **A Play button on every row.** It plays the item in the browser. Findings that name a moment in the file (sound after the picture's end, deep check errors) start ten seconds before that moment and say so: "Play from 1:42:07".
- **Episode number differs from Emby's: pick who is right.** After a look at the file, tick the rows and press "Emby is right: rename ticked files to Emby's number" (a whole season together, renaming back undoes it) or "File name is right: set Emby to the file's number" (Emby fetches that episode again; same season only, no file is renamed).
- **25 pictures a second: the film's length is compared with its listed runtime (optional).** Emby replaces a film's listed runtime with the file's own length, so there is nothing in Emby to compare with. With a free TMDB key under Settings, MediaHealth asks TMDB for the listed runtime of each film at 25 pictures a second, once: 4% short means it very likely plays fast (whatever the country), the same length means it doesn't and the note goes away, anything else (another cut) leaves the country rule as it was. Only the film's TMDB or IMDb id is sent. Without a key nothing is asked and the note works as in 0.6.2.
- **25 pictures a second: shows with no country in Emby.** Emby often has no country for a show, so its 25 pictures a second episodes got no note. With the TMDB key, MediaHealth asks where such a show comes from, once per show.
- **Shape comparison: five moments.** Arrows step through five moments of the film (15 to 75% in), both pictures changing together, each fetched when asked for.
- **Fixed: deep check listing a whole file as cut short.** When the read stops before the end ("partial file", an I/O error), the deep check waits a moment and reads on from there, twice at most, before it lists anything. A share that stalled no longer looks like a damaged film; a file that really ends there still is listed.
- **Fixed: a bonus item listed as "The same episode twice".** An extra about an episode ("s06extra01 - ...", or a file in an Extras or Featurettes folder) that Emby numbered as that episode is no longer taken for a second copy of it. Pairs listed for it drop off at the next run.

## 0.6.2

- **New note: "Probably sped up to 25 pictures a second".** A film or show shot at 24 that was put out for European TV by playing it faster runs about 4% short and sounds a little higher. MediaHealth lists a file when it runs at 25 (or 50) pictures a second and Emby says the title was made only in countries where film and TV run at 24 (the United States, Canada, Japan and a few more). A title made or co-made elsewhere, or with no country in Emby, is left alone. It is a note under "Short or low quality": nothing is fixed, because slowing it down would mean re-encoding the sound. It comes from what Emby knows, so no file is read again for it.
- **Fixed: a trim or pixel-shape fix refused a good copy** with "its picture ends at ...s, earlier than the original's", then worked on a later try. The check after the fix looked for the last picture with a jump to the end of the copy, and on some files that came back short. Before a copy is refused for that reason, its picture is now read from start to end once.
- **Fixed: old files with Vorbis sound listed under "Picture errors near start or end"** although they play ("Not a Vorbis I audio packet"). That is the sound track skipping its first packets, like the MP3 "Header missing" of old AVIs, and no longer counts. Files listed for it are read again by themselves at the next run and drop off.

## 0.6.1

- **The status box is stacked**: what you just asked for, the check, the counts and the last fixes each have a line of their own.
- **Episode rename says why on the row.** A file that could not be renamed now shows the reason on its own line on the page. When a ticked file is stuck behind another ticked file that could not move, it says so and points at that file, instead of "which isn't being renamed".
- **One click, one send.** After a Fix, Rename or Re-match click the ticks come off and the button greys out at once, so a second click can't send the same files again while the first is being answered.
- **Clearer wording on the .nfo groups.** The button now reads "Replace the ticked .nfo files (videos are not touched)" and the text says it is the small .nfo text file that is removed, not the video.

Fixes from a full code review of 0.6.0:

- **Restore never deletes a newer copy.** When the file there isn't the one MediaHealth wrote, it is kept next to the restored one as `.mediahealth-newer`, and the log says so. A restore that fails leaves everything as it was, waits for a fix of the same file, and a click on Restore outlives an Emby restart.
- **A new copy put in place during a fix is left alone**, whatever the backup setting.
- **Fixed files keep what they had**: subtitles that were off stay off, Dolby Vision in MP4 stays marked, MKV cover pictures stay covers, MP4 and MOV chapters and timecode come through once, and an MP4 that starts fast over the web still does. A read error during the copy stops it, and where the picture ends is compared with the original.
- **SubTools and AudioRemover.** MediaHealth reads their records, so a video they changed after a fix keeps its true original as the backup.
- **Backup folder**: MediaHealth uses a `MediaHealth` folder of its own in it, refuses an empty setting, a folder inside a library, or one whose share isn't mounted, and never checks backups as if they were videos. Copying to or from it no longer holds up the page.
- **Backups follow a moved or renamed folder.** Their age counts from the last fix that relied on them, and a backup whose video is missing or empty stays.
- **After a crash or power cut**: a video left missing in the middle of a swap is put back when Emby starts, a half-done episode rename is finished or undone, and the record of checks and backups has a second copy to fall back to.
- **Backups set to None** leaves an original from an earlier fix alone.
- **A restored file can be fixed, renamed or deleted from the page again**; only the scheduled run leaves it alone, and only until another file takes its place.
- **Deletes**: a second copy stays when the other one is on the damaged list. Only a film's own folder is removed with it, never a season's, and never one that holds another plugin's backup.
- **"Check if playable" compares with the first checksum**, so a file whose contents changed by themselves stays listed.
- **Episode rename** keeps the encoding of the .nfo and backs it up.
- **Run logs have a folder of their own**, because Emby empties its log folder after a few days.
- A check started for new files can no longer cut the next full check down to new files, and the deep check stops when the scan ends on an error. On Linux a fixed file keeps its group when the owner can't be set.

## 0.6.0

- **Job queues.** The scan, the deep check, re-checks ("Check if playable", "Check ticked again") and fixes each have a queue of their own and work beside each other. A click no longer stops the scan in the middle of a file, and a long deep check no longer holds up normal checking: the scan reads a file without it and hands the file to the deep check queue.
- **"Heavy NAS jobs at once"** (Settings, default 2) is how many of the four queues may read the NAS at the same moment. The others wait for a free slot, and a job you clicked goes ahead of the scan and the deep check. The read speed limit is shared by the jobs that run. Two rewrites of a video (pixel shape, trim) never run together, and two jobs never work on the same file: the scan lets go of a file when a fix or re-check wants it.
- **Deletes, renames, re-match and .nfo fixes are in no queue**: they are done at once, whatever else runs.
- **A status line per queue** at the top of the page, each with its own "Next" list.
- **Every queue saves its place every 30 seconds** (it was 2 minutes), and fixes and re-checks that were waiting or in hand when Emby stopped start again two minutes after it is back (a delete never does: it takes a fresh click). A re-check no longer holds up an update's restart.
- **"Run the queues side by side"** (Settings, on). Off: everything goes one after the other, with the deep check inside the scan, as before.
- **"Check all listed files again"** on the Problems tab reads every listed file again, one by one, behind anything you click yourself. A file that is gone (and that Emby no longer lists) comes off the list at once, as long as its share can be seen; a file that was replaced gets its new result.
- Stop also drops what waits in the fix and re-check queues.

## 0.5.2

- **Settings: one "What to check" section.** The library list comes first, then the choice of movies and TV episodes with a line saying how the two work together. Collections and Playlists are no longer on the list: they hold no files of their own.
- **Order of checking.** Arrows on the library list set which library is checked first. Within a library the files go by folder name.
- **Problems are sorted by kind**: Can't access, Won't play or damaged, Labeled wrong, Picture and sound, Short or low quality, and Not finished.
- **A file with more than one problem is marked** with a colored bar and a line saying how many problems it has and which the others are. Mark as fine still clears only the one kind on that file.
- **A fix or delete first makes sure it is still the same file.** Before a pixel-shape fix, a trim or a delete starts, the file's size and date are compared with what the check recorded. If a new copy was put in its place since, nothing is done to it: the line on the page says so and the file is checked again.
- **An empty .nfo has its own group**, "Metadata file (.nfo) is empty", apart from one that is there but can't be read. The fix is the same. Findings already on the list move over by themselves.
- **Fixed: a click made while another fix or re-check was running could sit waiting.** With no full check running, a second "Check if playable" or Fix click was only picked up at the next click after the first had ended. It is now taken as soon as the one in hand is done, and shows on the "Next" list meanwhile.

## 0.5.1

- **An update no longer waits for a running check before it restarts Emby** (with "Restart Emby after an update" on). A check only reads and saves as it goes, so it is stopped by the restart and started again two minutes after Emby is back. A fix, restore, delete or backup clean-up is still never cut short, and it still waits while someone is watching or recording.
- **Deletes and other quick fixes no longer wait in line.** A delete, a folder or episode rename, a re-match or an .nfo fix takes a moment, so it is now done at once on its own, also while a pixel-shape fix or a "check again" of another file is running. Fixes that copy or read a whole video (pixel shape, silent end, check again) still go one after the other.
- **"Next" list.** Under the line that says what is being done now, the page lists what is waiting, in order.
- **"Check again" says so.** The line at the top read "Fixing 1 of 16 (checking it again)" although a re-check only reads the file. It now reads "Checking again, 1 of 16".
- **The page no longer jumps while you use it.** The lists are redrawn only when something in them changed, and the row you are looking at stays where it is on the screen.
