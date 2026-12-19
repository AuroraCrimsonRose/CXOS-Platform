// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/char/wallclock.h */
/* Aurora Tejeda / CATX Systems */
/*
 * The wall clock (2.8c5e1): read from the hardware clock once at boot, then
 * kept on the monotonic clock (lib/time/wall.h), set or slewed by a
 * platform-signed program (SYS_CLOCK_SET), and written back to the hardware
 * clock when it changes. Everything that wants the date reads it here, never
 * the hardware clock: one clock, and no port I/O on a read.
 *
 * Locking: one spinlock (LR_WALL), nothing taken under it; the hardware clock
 * is written after it is dropped.
 */
#ifndef CXK_WALLCLOCK_H
#define CXK_WALLCLOCK_H

#include <stdint.h>
#include "lib/time/wall.h"

struct clock_info;

/* Read the hardware clock and start from it; after the monotonic clock is
   calibrated. */
void     wallclock_init(void);
/* ns since 1970 UTC, or 0 if the time is not known. */
int64_t  wallclock_now_ns(void);
/* whole seconds since 1970 UTC, or 0. */
uint64_t wallclock_now_s(void);
/* SYS_CLOCK's fields but ticks. */
void     wallclock_info(struct clock_info *ci);
/* SYS_CLOCK_SET once the caller is known to be allowed: E_OK or E_*. */
int      wallclock_op(uint32_t op, int64_t value);
/* How many CLOCK_OP_RTC_OFFSETs have been taken since boot: the session's
   self-test sees its display server tell the hardware clock's offset
   (2.8c5e3a). */
uint32_t wallclock_offsets_told(void);

/* For the self-tests: the state as it is, and put back exactly (the hardware
   clock written to match). */
void     wallclock_test_save(struct wall *w);
void     wallclock_test_load(const struct wall *w);

#endif
