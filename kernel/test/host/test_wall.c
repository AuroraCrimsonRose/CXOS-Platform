// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/test/host/test_wall.c */
/* Aurora Tejeda / CATX Systems */
/* lib/time/wall.h: the wall clock kept on the monotonic one (2.8c5e1), and
   lib/time/rtcfmt.h: the PC clock's field formats. */
#include "khost.h"
#include "lib/time/wall.h"
#include "lib/time/rtcfmt.h"
#include "cxk_abi.h"

#define S  1000000000ll
#define MS 1000000ll
#define T0 (1800000000ll * S)   /* 2027-01-15 */

/* Nothing known reads 0; a start advances exactly as the monotonic clock. */
KH_TEST(wall_unknown_then_as_the_monotonic_clock) {
    struct wall w;
    wall_init(&w);
    KH_CHECK(wall_at(&w, 5 * S) == 0);
    KH_CHECK(w.source == CLOCK_SRC_NONE);
    wall_start(&w, 5 * S, T0);
    KH_CHECK(w.source == CLOCK_SRC_RTC);
    KH_CHECK(wall_at(&w, 5 * S) == T0);
    KH_CHECK(wall_at(&w, 5 * S + 1) == T0 + 1);
    KH_CHECK(wall_at(&w, 3605 * S) == T0 + 3600 * S);
    KH_CHECK(wall_slew_left(&w, 3605 * S) == 0);
}

/* A set steps the clock, back as well as forward, and drops a slew. */
KH_TEST(wall_set_steps_and_drops_the_slew) {
    struct wall w;
    wall_start(&w, 0, T0);
    wall_slew(&w, 1 * S, 300 * MS);
    wall_set(&w, 2 * S, T0 - 3600 * S);
    KH_CHECK(w.source == CLOCK_SRC_SET);
    KH_CHECK(wall_at(&w, 2 * S) == T0 - 3600 * S);
    KH_CHECK(wall_at(&w, 12 * S) == T0 - 3590 * S);
    KH_CHECK(wall_slew_left(&w, 12 * S) == 0);
}

/* A slew runs at 500 ppm, never more, and stops at what was asked. */
KH_TEST(wall_slew_at_500_ppm_then_stops) {
    struct wall w;
    wall_start(&w, 0, T0);
    wall_slew(&w, 0, 100 * MS);
    KH_CHECK(wall_at(&w, 1 * S) == T0 + 1 * S + 500000);      /* 0.5 ms a second */
    KH_CHECK(wall_slew_left(&w, 1 * S) == 100 * MS - 500000);
    KH_CHECK(wall_at(&w, 200 * S) == T0 + 200 * S + 100 * MS);  /* done at 200 s */
    KH_CHECK(wall_at(&w, 500 * S) == T0 + 500 * S + 100 * MS);
    KH_CHECK(wall_slew_left(&w, 500 * S) == 0);
    /* back: the clock runs slow, never backwards */
    wall_start(&w, 0, T0);
    wall_slew(&w, 0, -100 * MS);
    KH_CHECK(wall_at(&w, 1 * S) == T0 + 1 * S - 500000);
    KH_CHECK(wall_at(&w, 300 * S) == T0 + 300 * S - 100 * MS);
    int64_t last = wall_at(&w, 0);
    for (uint64_t t = 1; t < 250 * S; t += 7 * MS + 13) {
        int64_t now = wall_at(&w, t);
        KH_CHECK(now >= last);
        last = now;
    }
}

/* A second slew takes the place of what is left of the first, keeping what
   was applied: the clock does not jump when it is asked. */
KH_TEST(wall_a_new_slew_replaces_what_is_left) {
    struct wall w;
    wall_start(&w, 0, T0);
    wall_slew(&w, 0, 100 * MS);
    int64_t before = wall_at(&w, 10 * S);           /* 5 ms applied */
    wall_slew(&w, 10 * S, -20 * MS);
    KH_CHECK(wall_at(&w, 10 * S) == before);
    KH_CHECK(before == T0 + 10 * S + 5 * MS);
    KH_CHECK(wall_slew_left(&w, 10 * S) == -20 * MS);
    KH_CHECK(wall_at(&w, 110 * S) == T0 + 110 * S + 5 * MS - 20 * MS);
}

/* The first offset since boot says the reading was local time, and moves the
   clock back to UTC; a later one (summer time) leaves it and asks for the
   hardware clock to be written. */
KH_TEST(wall_the_first_offset_rereads_the_boot) {
    struct wall w;
    wall_start(&w, 0, T0);
    KH_CHECK(wall_rtc_offset(&w, 10 * S, 3600) == 0);
    KH_CHECK(wall_at(&w, 10 * S) == T0 + 10 * S - 3600 * S);
    KH_CHECK(wall_rtc_target(&w, 10 * S) == T0 / S + 10);     /* the clock's own reading */
    KH_CHECK(wall_rtc_offset(&w, 20 * S, 7200) == 1);
    KH_CHECK(wall_at(&w, 20 * S) == T0 + 20 * S - 3600 * S);
    KH_CHECK(wall_rtc_target(&w, 20 * S) == T0 / S + 20 + 3600);
    /* UTC said first: nothing moves */
    wall_start(&w, 0, T0);
    KH_CHECK(wall_rtc_offset(&w, 0, 0) == 0);
    KH_CHECK(wall_at(&w, 0) == T0);
}

/* A clock set before any offset is right already: the offset only says how
   to write the hardware clock. Unknown, it is not written (the caller's
   test) and does not move. */
KH_TEST(wall_an_offset_after_a_set_moves_nothing) {
    struct wall w;
    wall_start(&w, 0, T0);
    wall_set(&w, 1 * S, T0 + 50 * S);
    KH_CHECK(wall_rtc_offset(&w, 1 * S, -18000) == 1);
    KH_CHECK(wall_at(&w, 1 * S) == T0 + 50 * S);
    KH_CHECK(wall_rtc_target(&w, 1 * S) == T0 / S + 50 - 18000);
    wall_init(&w);
    KH_CHECK(wall_rtc_offset(&w, 1 * S, 3600) == 1);
    KH_CHECK(wall_at(&w, 1 * S) == 0);
}

/* The hardware clock is written with where a slew is going. */
KH_TEST(wall_the_rtc_target_includes_the_slew) {
    struct wall w;
    wall_start(&w, 0, T0);
    wall_slew(&w, 0, 900 * MS);
    KH_CHECK(wall_rtc_target(&w, 0) == T0 / S);          /* 0.9 s on: same second */
    wall_slew(&w, 0, 1 * S);
    KH_CHECK(wall_rtc_target(&w, 0) == T0 / S + 1);
}

/* 12 hours: 12 AM is midnight and 12 PM noon (the reader once took 12 PM for
   0 and 12 AM for 12); every hour goes out and comes back in every format. */
KH_TEST(rtcfmt_twelve_hours_and_bcd) {
    KH_CHECK(rtcfmt_hour_in(0x12, 0, 0) == 0);     /* 12 AM, BCD */
    KH_CHECK(rtcfmt_hour_in(0x92, 0, 0) == 12);    /* 12 PM */
    KH_CHECK(rtcfmt_hour_in(0x81, 0, 0) == 13);    /* 1 PM */
    KH_CHECK(rtcfmt_hour_in(0x91, 0, 0) == 23);    /* 11 PM */
    KH_CHECK(rtcfmt_hour_in(0x11, 0, 0) == 11);    /* 11 AM */
    KH_CHECK(rtcfmt_hour_in(12, 1, 0) == 0);       /* binary 12 AM */
    KH_CHECK(rtcfmt_hour_in(0x80 | 12, 1, 0) == 12);
    KH_CHECK(rtcfmt_hour_in(0x23, 0, 1) == 23);    /* 24 hours, BCD */
    KH_CHECK(rtcfmt_hour_out(0, 0, 0) == 0x12);
    KH_CHECK(rtcfmt_hour_out(12, 0, 0) == 0x92);
    KH_CHECK(rtcfmt_hour_out(23, 0, 0) == 0x91);
    KH_CHECK(rtcfmt_hour_out(23, 0, 1) == 0x23);
    for (int binary = 0; binary < 2; binary++)
        for (int h24 = 0; h24 < 2; h24++)
            for (uint8_t h = 0; h < 24; h++)
                KH_CHECK(rtcfmt_hour_in(rtcfmt_hour_out(h, binary, h24), binary, h24) == h);
    for (uint8_t v = 0; v < 100; v++) {
        KH_CHECK(rtcfmt_from_bcd(rtcfmt_to_bcd(v)) == v);
        KH_CHECK(rtcfmt_field_in(rtcfmt_field_out(v, 0), 0) == v);
        KH_CHECK(rtcfmt_field_out(v, 1) == v);
    }
    KH_CHECK(rtcfmt_to_bcd(59) == 0x59);
}
