// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/lib/time/wall.h */
/* Aurora Tejeda / CATX Systems */
/*
 * The wall clock's arithmetic (2.8c5e1): nanoseconds since 1970 UTC, held as
 * a time on the monotonic clock, so it is read without touching hardware and
 * advances exactly as the monotonic clock does, but for a slew. No locks, no
 * hardware: drivers/char/wallclock.c holds one under its lock and passes in
 * the monotonic time.
 *
 * A slew moves the clock by a few hundred milliseconds without a jump, at
 * CLOCK_SLEW_PPM: the clock runs that much fast or slow until the whole of it
 * is applied, as BSD's adjtime does (and NTP's 500 ppm limit), so it never
 * goes back and a second is never shorter than 0.9995 s.
 *
 * The hardware clock may keep local time (Haiku's real_time_clock.cpp,
 * `sIsGMT`, for a machine shared with Windows): `rtc_offset` is how far ahead
 * of UTC it is. The kernel cannot know that when it reads the clock at boot,
 * so it reads it as UTC; the first offset given after boot says what that
 * reading meant and moves the clock if nothing has set it since. Any later
 * offset (a summer time change) leaves the wall clock alone and says the
 * hardware clock must be written again.
 */
#ifndef CXK_WALL_H
#define CXK_WALL_H

#include <stdint.h>

struct wall {
    int64_t  base;          /* the wall clock at `at`, ns since 1970 UTC */
    uint64_t at;            /* the monotonic time `base` was taken at */
    int64_t  slew;          /* the slew still to apply as of `at`, ns */
    int32_t  rtc_offset;    /* seconds the hardware clock is ahead of UTC */
    uint8_t  source;        /* CLOCK_SRC_* */
    uint8_t  offset_told;   /* an offset has been given since boot */
};

#define WALL_NS 1000000000ll

/* Nothing known: reads 0 until wall_start or wall_set. */
void    wall_init(struct wall *w);
/* The hardware clock's reading at boot, `ns` since 1970 as if it kept UTC. */
void    wall_start(struct wall *w, uint64_t mono, int64_t ns);
/* The wall clock at monotonic time `mono` (at or after the last change);
   0 while nothing is known. */
int64_t wall_at(const struct wall *w, uint64_t mono);
/* The part of the slew not yet applied at `mono`. */
int64_t wall_slew_left(const struct wall *w, uint64_t mono);
/* Set at once to `ns`; any slew dropped. */
void    wall_set(struct wall *w, uint64_t mono, int64_t ns);
/* Move by `delta` ns from `mono` on, in place of any slew not yet applied.
   The caller bounds `delta` and has a known clock. */
void    wall_slew(struct wall *w, uint64_t mono, int64_t delta);
/* The hardware clock is `offset` seconds ahead of UTC. Returns 1 if it must
   be written again (wall_rtc_target), 0 if the boot's reading was taken to
   mean this and the wall clock moved instead. */
int     wall_rtc_offset(struct wall *w, uint64_t mono, int32_t offset);
/* The hardware clock's time for `mono`, in whole seconds since 1970 as it
   keeps them: the time the wall clock is going to once its slew is done,
   plus the offset. */
int64_t wall_rtc_target(const struct wall *w, uint64_t mono);

#endif
