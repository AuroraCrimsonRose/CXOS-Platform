// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/lib/time/wall.c */
/* Aurora Tejeda / CATX Systems */
/* The wall clock's arithmetic: wall.h. */
#include "wall.h"
#include "cxk_abi.h"    /* CLOCK_SRC_*, CLOCK_SLEW_PPM */

/* A slew applies one nanosecond every this many: 2000 at 500 ppm. */
#define SLEW_EVERY (1000000u / CLOCK_SLEW_PPM)

static uint64_t since(const struct wall *w, uint64_t mono) {
    return mono > w->at ? mono - w->at : 0;
}

/* The part of the slew applied between `at` and `mono`. */
static int64_t slewed(const struct wall *w, uint64_t mono) {
    if (w->slew == 0) return 0;
    uint64_t room = since(w, mono) / SLEW_EVERY;
    uint64_t mag = w->slew < 0 ? (uint64_t)-w->slew : (uint64_t)w->slew;
    uint64_t done = room < mag ? room : mag;
    return w->slew < 0 ? -(int64_t)done : (int64_t)done;
}

/* Fold what has passed into `base`, so `at` is `mono`. */
static void rebase(struct wall *w, uint64_t mono) {
    int64_t s = slewed(w, mono);
    w->base += (int64_t)since(w, mono) + s;
    w->slew -= s;
    w->at = mono;
}

void wall_init(struct wall *w) {
    w->base = 0; w->at = 0; w->slew = 0;
    w->rtc_offset = 0; w->source = CLOCK_SRC_NONE; w->offset_told = 0;
}

void wall_start(struct wall *w, uint64_t mono, int64_t ns) {
    wall_init(w);
    w->base = ns; w->at = mono; w->source = CLOCK_SRC_RTC;
}

int64_t wall_at(const struct wall *w, uint64_t mono) {
    if (w->source == CLOCK_SRC_NONE) return 0;
    return w->base + (int64_t)since(w, mono) + slewed(w, mono);
}

int64_t wall_slew_left(const struct wall *w, uint64_t mono) {
    return w->slew - slewed(w, mono);
}

void wall_set(struct wall *w, uint64_t mono, int64_t ns) {
    w->base = ns; w->at = mono; w->slew = 0;
    w->source = CLOCK_SRC_SET;
}

void wall_slew(struct wall *w, uint64_t mono, int64_t delta) {
    rebase(w, mono);
    w->slew = delta;
}

int wall_rtc_offset(struct wall *w, uint64_t mono, int32_t offset) {
    int reread = !w->offset_told && w->source == CLOCK_SRC_RTC;
    if (reread) {
        /* the boot read the clock as UTC; it was `offset` ahead */
        rebase(w, mono);
        w->base -= ((int64_t)offset - w->rtc_offset) * WALL_NS;
    }
    w->rtc_offset = offset;
    w->offset_told = 1;
    return !reread;
}

int64_t wall_rtc_target(const struct wall *w, uint64_t mono) {
    int64_t ns = wall_at(w, mono) + wall_slew_left(w, mono);
    return ns / WALL_NS + w->rtc_offset;
}
