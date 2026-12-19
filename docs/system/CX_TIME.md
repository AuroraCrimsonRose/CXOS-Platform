# Time of day and time zones
### CX Design Spec: Aurora Tejeda / CATX Systems

The kernel keeps one wall clock, in UTC (`kernel/CX_SYSCALLS_IPC.md`, "The
wall clock"; roadmap 2.8c5e1). Everything local to a place, its offset, its
summer time and its abbreviation, is the X library's, from the tz database
(roadmap 2.8c5e2). The session's zone and the hardware clock's offset are
2.8c5e3a; the Date & Time page 2.8c5e3b (b1 the zone, the hours and the
clock; b2 the region's hours from CLDR and the date and time set by
hand), the taskbar's clock 2.8c5e3c.

## The tz database

`vendor/tzdata/` is IANA's tz database, unmodified and public domain: the
nine data files zic is given for the system's zones (`africa` ...
`southamerica`, `etcetera`, `backward`), `zone1970.tab` and `iso3166.tab`
(regions and their countries, for choosing a zone), `version`, `LICENSE`.
Not vendored: `backzone` (pre-1970 history of zones merged into others),
the leap-second files (the wall clock has no leap seconds), `factory`, the
the code. Its release, hash and signature are in `THIRD-PARTY-NOTICES.md`.
`zone1970.tab` is staged as it is beside the zones
(`/System/Zones/zone1970.tab`), for Settings to list them.

## The region's hours: CLDR

Whether a place shows the time of day in 12 or 24 hours is CLDR's, not
the tz database's: `vendor/cldr/timeData.json` (CLDR 49, Unicode License
v3; `THIRD-PARTY-NOTICES.md`) gives each region its preferred hour cycle
(UTS #35, "Time Data": `h` and `K` 12 hours, `H` and `k` 24). A zone's
region is the first country `zone1970.tab` names for it, the one of its
most populous city (Zurich's CH,DE,LI is Switzerland's); a country CLDR
does not list (Antarctica, Tokelau) and every zone the table does not
(`Etc/UTC`) take the world's, `001` (24), as ICU falls back.
`cxk tz build --hours` (`TzHours.cs`) joins the two into
`/System/Zones/hours.tab`: comment lines, then `*` and the world's hours,
then a line a zone, its name and 12 or 24, a tab between (6407 bytes, 145
of 312 zones 12-hour, at most 8192). `std/zones.xfxn`'s `tz_hours(name)`
reads it by a zone's own name (a link's is its zone's, `tz_name`), and
takes the world's 24 when it cannot read it or it is out of form
(`tz_hours_parse`, which refuses what `TzHours.Read` refuses). The
display server says it with the zone (`DS_OP_TIME`), so a client
showing the time reads no table.

To move to a new release: verify the tarball's signature, replace the
files, update the notices row, and run the host tests and the CI
container's Differential tests. `TzTests` and the two Differential tests
count the zones and links of the release they were written for (344 and
253 in 2026f); a new release changes the counts, which is the point.

## Compiling: `cxk tz build`

`devkit/CXEX.Build/Time/`: `TzSource` reads the source as zic does (the
full keywords, the forms the database uses; anything else is an error
with its file and line), `TzCompiler` follows the reference zic's
`outzone` and `writezone` era by era (each rule's moment in UTC from the
standard offset and the saving in force before it; the rules before an
era's start only set what is in force at it; transitions sorted, then
those the wall clock meets before the one ahead folded, and those that
change nothing dropped). Explicit transitions run to 2037, or to the last
year a rule of the zone's last line names (Morocco's run to 2087); a zone
whose last line keeps two rules to `max` carries them as its tail, applied
after.

The build writes `/System/Zones/<Area>/<City>.xtz`, a file per zone, and
`/System/Zones/links.xtzl`, every link name with the zone it ends at
(chains resolved). Staged with `cxk image --stage-dir`; 344 zones need
XSTG v3's 64-byte names and 800-file manifest.

## XTZ and XTZL

Both are little-endian and versioned together (`versions.json` `xtz`); the
layouts are in `Xtz.cs`'s comments. A reader checks a file whole before
using any of it, in one order, with one sentence for each rule a file can
break; the DevKit's (`Xtz.Read`, `Xtzl.Read`) and the X library's
(`tz_parse`, `tzl_parse`) give the same sentence for the same file.

| Ceiling | |
|---|---|
| a file | 5488 bytes (`TZ_FILE_MAX`): 512 transitions, 64 types, 256 bytes of abbreviations; 2026f's largest is 2963 bytes, 310 transitions |
| offsets | within 25 hours; a tail rule's time within 167 hours, as zic allows |
| transitions | rising, within 2^37 s of 1970 |
| names | 47 bytes, parts of letters, digits, `_`, `-`, `+` joined by `/`, none `.` or `..` |
| the links table | 512 links, 16384 bytes |

## The X library

`os/std/tzone.xfxn` is pure (no system calls): `tz_parse`, `tz_lookup`
(the tail's latest rule at or before a time, else the last transition at
or before it, else type 0), `tz_utoff` / `tz_isdst` / `tz_abbr`,
`tz_local` and `tz_civil_of` (seconds to a proleptic Gregorian date and
time, with the weekday), `tzl_parse` / `tzl_find`. `os/std/zones.xfxn`
reads from the disk: `tz_load(&zone, "Europe/Dublin")` takes a zone's name
or a link's, and refuses a name not made as the database makes them, so
none reaches outside `/System/Zones`.

## The session's zone and the hardware clock

`/Shared/Config/time.xuco` (`std/settings.xfxn`, `settings_time`):
`zone`, a zone's name or a link's (`tz_name_ok`; default `Etc/UTC`);
`hours`, `auto`, `12` or `24` (`auto`: as the region shows them, `hours.tab`);
`hardware_clock`, `utc` (the default) or `local`, for a machine shared with
Windows, which keeps the PC's clock in local time. A value the store
would refuse is kept out when read.

The display server reads it at its start (`dsv_time_load`) and keeps the
kernel told how far the hardware clock is ahead of UTC (`SYS_CLOCK_SET`,
`CLOCK_OP_RTC_OFFSET`; the server is platform-signed): 0 for a clock
keeping UTC or a zone with no file, else the zone's offset now
(`dsv_rtc_offset`). Its first look tells the kernel whatever it holds,
since the kernel's first offset says what the boot's reading meant; a
clock still as the boot read it (`CLOCK_SRC_RTC`, no offset told) is local
time taken for UTC, so the moment is the reading less the zone's offset
there, wrong only within an offset of a change. Then it looks again just
past each minute of the wall clock (every change since 1970 is on a
minute), and tells the kernel again when it holds another offset: a
summer-time change, or anyone else's (`dsv_time_tick`). A test's server
works the offset out and tells no kernel (`tm_live`).

## The Date & Time page

The zone, the hours and the hardware clock are the display server's to
change (`DS_OP_TIME`, `win_time_ask`, 2.8c5e3b1): asking is anybody's,
changing a platform-signed app's alone (Settings). The zone's name, up to
47 bytes, goes in `ds_req.arg` and comes back in `ds_rep.text`, both
`DS_TEXT_LEN` (48) bytes; "" keeps the zone. The server refuses what the
store would (`settings_time_ok`), and a zone it cannot read whole
(`tz_load`, `E_NOT_FOUND`); then it saves `time.xuco`, and only then
takes the new zone, so a change that cannot be saved changes nothing. The
hardware clock's offset is worked out again at once (`dsv_time_now`),
and the kernel told if it holds another. The reply says the hours the
zone's region shows (`ds_rep.ev.c`, `tz_hours`) and the local date and
time now (`win` days since 1970, `freed` seconds into the day).

The clock is set by hand the same way (2.8c5e3b2, `win_time_set`;
`DS_OP_TIME` flags 2, the platform's alone): a local date and time in
the zone in force, `ds_req.w` days since 1970 and `h` seconds into the
day. The server finds the moment it names (`tz_utc_of`: of a local time
two moments have, the hour a clock goes back, the earlier; one none has,
the hour a clock skips, at the offset before the skip, so as far past it
as it was into it, as `mktime` takes a time of unknown summer time),
refuses one the kernel's clock would (`E_OUT_OF_RANGE`, 2000 to 2099
UTC), and gives the kernel the rest (`CLOCK_OP_SET`); then it works out
the hardware clock's offset again and its next look from the new time.
A test's server keeps the moment and sets nothing (`tm_live`). The
kernel steps the clock, as `settimeofday` does; the NTS client to come
will slew it.

Settings' Date & Time page (`page.time`) shows the zone in force, then
chooses it by region, then city: a list of the nine regions of
`zone1970.tab` and UTC (`Etc/UTC`, one row), a field to find a city by
part of its name (letters of either case alike), and sixteen rows of the
region's cities that have it, sorted, with a line when more have it or
none does. Sixteen rows, not the region's every city (America has 121):
a list that long costs Settings' ui more nodes and text than it has and
its page the time to draw (Aurora, 2026-12-19). A row's text is the name
past its region, `_` a space; a zone the table does not list (a link)
chooses no row. Then the hours (as the region shows them, 12, 24), a line saying which
the zone's region shows (CLDR's, as the server says it; nothing shows
the time yet, so nothing reads `hours` until the taskbar's clock,
2.8c5e3c), what the PC's clock keeps (UTC, or local time as Windows
keeps it), Revert and the date and time set by hand: two fields, the date
as 2027-03-14 and the time as 13:30 or 13:30:15, in the zone in force,
filled with the server's local time when the window opens and after
each setting, and Set the clock; a date or time that is none, or outside
2000 to 2099, is said so under them and nothing is set. Then Revert and
Defaults (UTC, the region's hours, a clock keeping UTC), which do not
touch the clock. No option has a command of its own: Settings' Shortcuts page
shows at most 32 commands (`SG_CROWS`), and Settings has 31.

## How it is held

- **zic and zdump** (`TzZdumpDiffTests`, CI container): the host's zic
  compiles `vendor/tzdata`, its zdump lists every change of offset, summer
  time or abbreviation from 1800 to 2100 in every zone, and our files must
  give each at the same second, no more and no fewer.
- **X against C#** (`TzCheckDiffTests`, CI container): `os/xc/tzcheck.xfxn`
  and `cxk tz check` list every zone (either side of each transition and
  tail moment, twice a year 1800-2200, local date and time and weekday)
  and every link byte for byte, and the X reader refuses each of `TzTests`'
  broken files for the DevKit's reason.
- **Host** (`TzTests`): known moments (a wall-clock, a UTC and a
  standard-time rule, Ireland's negative saving, Lord Howe's half hour,
  Troll's two hours, Samoa's skipped day, the tail), every refusal, the
  calendar, the links, what zic refuses.
- **Boot** (xtest "time zones: read whole, UTC to local", 9233-9240): the
  files the install put on the disk, by name and by link, every link's
  zone read whole, a broken copy refused.
- **The page** (2.8c5e3b1): xtest "time: asked of the server"
  (9252-9259) holds `DS_OP_TIME`'s every refusal and what it takes;
  "settings: Date & Time, the whole way" (9260-9266) drives the page by
  its keys: Europe's first cities and the line saying there are more, Asia
  and "tok" to Tokyo, a find with no city, the 12-hour radio, the clock
  keeping local time (Tokyo's offset), Revert, Defaults.
- **The region's hours and the clock set by hand** (2.8c5e3b2):
  `TzTests` (host) hold the join (New York, Kolkata and Sydney 12;
  London, Tokyo, Zurich and Casey 24; 145 of 312), its sort, the file
  read back, and every refusal of `timeData.json`, `zone1970.tab` and
  `hours.tab`; xtest "time zones: local to UTC, region hours"
  (9268-9271) holds `tz_utc_of` (New York's skipped and repeated hours,
  Lord Howe's half hours, every hour of 2026 in New York back to itself)
  and `tz_hours` on the installed table and every table out of form;
  "time: asked of the server" (9272-9274) the region's hours in the
  reply, the local time now, the clock set (a skipped and a repeated
  hour, 2000's first and 2099's last seconds) and refused (past them, a
  second past a day, a client not the platform's); the page test
  (9275-9276) the region's line, a date and time typed and set, and a
  time that is none said.
- **The session** (2.8c5e3a): xtest "time: the zone and the hardware
  clock's offset" (9241-9251) holds `time.xuco`, the offset in Tokyo, Ireland
  and New York (as read), and the look each minute with made-up times;
  the kernel's "display server: the session goes on with no window open"
  sees the real server tell the kernel at its start (step 2), and put
  back an offset the kernel was given within its next minute (step 9).
