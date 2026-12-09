// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/sync/rmutex.h */
/* Aurora Tejeda / CATX Systems */
/*
 * A lock its holder may take again, and that sleeps (2.8a′4b).
 *
 * The storage lock's (drivers/storage/hardware/disk.h). It was a recursive
 * spinlock (rspin.h), held by a CPU with interrupts off, which is right only
 * while nothing under it blocks: a disk driver waiting for its interrupt
 * must switch away, and with the CPU as the holder the next thread on that
 * CPU would find the lock "already its own". Here the holder is a thread,
 * as in Serenity's Mutex (Kernel/Locking/Mutex.cpp) and Haiku's
 * recursive_lock (src/system/kernel/locks/lock.cpp): it may block while
 * holding it, and a thread that finds it taken blocks in line rather than
 * spinning.
 *
 * - Interrupts are off from the first take to the last give back, as they
 *   were: what it covers was written for that, and a holder's block keeps
 *   them off for it (the thread switched to has its own).
 * - Given back with others waiting, it goes to the first of them directly
 *   (the hand-off), so a holder taking it again at once cannot starve them.
 * - Waits are not cut short by a kill (thread_block_prepare_hard): a thread
 *   of a dying process still needs the lock to finish the file call it is in.
 * - Outermost in the lock order: the first take goes through a spinlock of
 *   the lock's rank, so with CXK_LOCK_CHECK one taken with any spinlock
 *   held panics, and a holder that blocks with one held panics at the
 *   switch (lockorder_assert_switch). Inner takes only count.
 * - `broken` is the crash path's, as rspin's: kpanic writes the crash record
 *   whatever the lock's state, so from then on every take and give does
 *   nothing.
 *
 * Before the scheduler is up a block returns at once, so a contended take
 * polls; nothing contends then.
 */
#ifndef CXK_RMUTEX_H
#define CXK_RMUTEX_H
#include <stdint.h>
#include "sync/spinlock.h"

struct rmutex_waiter;

struct rmutex {
    spinlock_t            l;        /* the fields below, and the line */
    volatile int32_t      owner;    /* the holding thread's id + 1, 0 for none */
    uint32_t              depth;    /* takes by the owner not yet given back */
    uint32_t              flags;    /* the interrupt state before the first take */
    struct rmutex_waiter *head, *tail;
    uint32_t              waits;    /* takes that found it held: blocked in line */
    volatile uint32_t     broken;
};
#define RMUTEX_INIT(rank) { SPINLOCK_INIT(rank), 0, 0, 0, 0, 0, 0, 0 }

void rmutex_lock(struct rmutex *m);
void rmutex_unlock(struct rmutex *m);
int  rmutex_held(const struct rmutex *m);   /* by the current thread */
void rmutex_break(struct rmutex *m);

#endif
