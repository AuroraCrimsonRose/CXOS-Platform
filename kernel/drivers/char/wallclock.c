// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/char/wallclock.c */
/* Aurora Tejeda / CATX Systems */
/* The wall clock: wallclock.h. */
#include "wallclock.h"
#include "timer.h"
#include "cxk_abi.h"
#include "logging.h"
#include "color.h"
#include "sync/spinlock.h"
#include "lib/time/datetime.h"
#include "platform/platform.h"

static spinlock_t wall_lock = SPINLOCK_INIT(LR_WALL);
static struct wall clock;   /* zeroed: CLOCK_SRC_NONE until wallclock_init */
static uint32_t told;       /* CLOCK_OP_RTC_OFFSETs taken */

uint32_t wallclock_offsets_told(void) { return __atomic_load_n(&told, __ATOMIC_RELAXED); }

/* Write the hardware clock with `s`, seconds as it keeps them. */
static void rtc_put(int64_t s) {
    if (s < 0) return;
    struct datetime d;
    datetime_from_epoch((uint64_t)s, &d);
    platform_wallclock_write(&d);
}

void wallclock_init(void) {
    struct datetime d;
    /* read before the lock: nothing is taken under it (LR_CMOS ranks first) */
    int have = platform_wallclock(&d) == 0 && d.year >= 2000;
    uint64_t mono = timer_now_ns();
    uint32_t f = spin_lock(&wall_lock);
    wall_init(&clock);
    if (have) wall_start(&clock, mono, (int64_t)datetime_to_epoch(&d) * WALL_NS);
    spin_unlock(&wall_lock, f);
    if (have) klog_u32("CLOCK", SEV_OK, "wall clock from the hardware clock, year ", d.year, LOG_COLOR_VALUE, "");
    else      klog("CLOCK", SEV_WARN, "no hardware clock: the time is not known until it is set");
}

int64_t wallclock_now_ns(void) {
    uint64_t mono = timer_now_ns();
    uint32_t f = spin_lock(&wall_lock);
    int64_t ns = wall_at(&clock, mono);
    spin_unlock(&wall_lock, f);
    return ns;
}

uint64_t wallclock_now_s(void) {
    int64_t ns = wallclock_now_ns();
    return ns > 0 ? (uint64_t)(ns / WALL_NS) : 0;
}

void wallclock_info(struct clock_info *ci) {
    uint64_t mono = timer_now_ns();
    uint32_t f = spin_lock(&wall_lock);
    int64_t ns = wall_at(&clock, mono);
    ci->source = clock.source;
    ci->wall_ns = ns > 0 ? (uint64_t)ns : 0;
    ci->slew_ns = wall_slew_left(&clock, mono);
    ci->rtc_offset = clock.rtc_offset;
    ci->reserved = 0;
    spin_unlock(&wall_lock, f);
}

int wallclock_op(uint32_t op, int64_t value) {
    switch (op) {
    case CLOCK_OP_SET:
        if (value < (int64_t)CLOCK_SET_MIN || value > (int64_t)CLOCK_SET_MAX) return E_OUT_OF_RANGE;
        break;
    case CLOCK_OP_SLEW:
        if (value < -(int64_t)CLOCK_SLEW_MAX || value > (int64_t)CLOCK_SLEW_MAX) return E_OUT_OF_RANGE;
        break;
    case CLOCK_OP_RTC_OFFSET:
        if (value < -(int64_t)CLOCK_RTC_OFFSET_MAX || value > (int64_t)CLOCK_RTC_OFFSET_MAX) return E_OUT_OF_RANGE;
        break;
    default:
        return E_INVALID_ARGS;
    }
    uint64_t mono = timer_now_ns();
    int write = 1, rc = E_OK;
    uint32_t f = spin_lock(&wall_lock);
    if (op == CLOCK_OP_SET) {
        wall_set(&clock, mono, value);
    } else if (op == CLOCK_OP_SLEW) {
        if (clock.source == CLOCK_SRC_NONE) rc = E_NOT_FOUND;
        else wall_slew(&clock, mono, value);
    } else {
        write = wall_rtc_offset(&clock, mono, (int32_t)value);
        __atomic_add_fetch(&told, 1, __ATOMIC_RELAXED);
    }
    /* nothing to write while the time is not known */
    if (rc != E_OK || clock.source == CLOCK_SRC_NONE) write = 0;
    int64_t rtc = write ? wall_rtc_target(&clock, mono) : 0;
    spin_unlock(&wall_lock, f);
    if (write) rtc_put(rtc);
    return rc;
}

void wallclock_test_save(struct wall *w) {
    uint32_t f = spin_lock(&wall_lock);
    *w = clock;
    spin_unlock(&wall_lock, f);
}

void wallclock_test_load(const struct wall *w) {
    uint64_t mono = timer_now_ns();
    uint32_t f = spin_lock(&wall_lock);
    clock = *w;
    int write = clock.source != CLOCK_SRC_NONE;
    int64_t rtc = write ? wall_rtc_target(&clock, mono) : 0;
    spin_unlock(&wall_lock, f);
    if (write) rtc_put(rtc);
}
