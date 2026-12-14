# MediaHealth for Emby

An Emby plugin that checks movie and TV files for problems and fixes the ones it safely can.

## What it checks

| Problem | How it is found | Fixed by the plugin? |
|---|---|---|
| Contents changed but size and date didn't (bit rot, bad disk or copy) | XXH64 checksum saved on the first full read, compared on later checks | No: replace from a good copy |
| Damaged copy (blocks of zeros) | every 64 KiB block during the full read (or, with checksums off, a small read every 16 MiB); one run of 4 MiB, 4 MiB in total, or 3 runs of 1 MiB+ is flagged | No: replace the file |
| Can't be opened, no video, empty, missing | ffprobe | No |
| Start or end won't play (cut-short download) | decodes 6 s at the start and 6 s from 20 s before the end | No: replace the file |
| Wrong pixel shape (squished on a Roku) | the H.264/HEVC header's sample aspect ratio (ffmpeg `trace_headers`) against the container's | **Yes**, by stream copy, no re-encode |
| Pixel shape a hair off square (19999:20000) | same | **Yes** |
| Unusual picture shape | display aspect under 1.2 or over 2.8 | No: check by eye |
| Matched to a title from another year | the nearest folder named like `Title (1986)` against Emby's year (the show's year for episodes) | No: use Identify in Emby |
| Very short / very low bitrate | under 2 minutes / under 250 kbit/s | No |

Checks only read the files. With **Keep a checksum of every file** (on by default) the first check reads each file in
full and saves its checksum; that works on any storage, not only ones with their own checksums (like ZFS). A file whose
size and date are unchanged is later only re-read and compared, with no decode tests; a changed file gets every check
again and a new checksum. Reads for the damage check are capped (30 MB/s by default), and a run waits while anyone is
playing something. A run goes until every due file is checked, unless a time limit is set; the next run then carries on. Changed files are checked again;
unchanged ones after 90 days.

## Fixes and backups

Fixes work like SubRemover's rewrites: the fixed copy is written next to the file (`.mediahealth-tmp`), checked
(same tracks, same length, the new pixel shape in both the container and the video header), the original is backed up
(`Movie.mkv.mediahealth.bak` next to it, or a backup folder), then the copy takes its place. A crash part-way is cleaned
up at the next run. The Backups tab restores a file; a restored file is never fixed again automatically. Backups older
than 30 days (setting) are deleted at the start of a run, and only come off the list once their file is really gone.
Run logs (`MediaHealth-*.txt` in Emby's log folder) are kept 30 days.

Fixes run only from the **Fix ticked files** button, unless **Fix wrong pixel shapes during the scheduled run** is on.

## Tasks

- **Check media health**: every 30 days (Emby has no monthly trigger; change it under Scheduled Tasks), and the Check now button.
- **Fix or restore chosen media**: started by the page's buttons.

## Build

```
dotnet build src/Emby.MediaHealth/Emby.MediaHealth.csproj -c Release
dotnet test -c Release
```

The tests run real ffmpeg (on PATH, or `MEDIAHEALTH_FFMPEG_DIR`) on generated videos, including a Kranks-style file
that is fixed and restored.
