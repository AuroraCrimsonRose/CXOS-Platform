// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/sync/rmutex.c */
/* Aurora Tejeda / CATX Systems */
/* A recursive lock that sleeps (rmutex.h). */
#include "sync/rmutex.h"
#include "cpu/sched.h"
#include "drivers/char/timer.h"
#include "panic.h"

/* On the waiter's stack, in line from its take until it is given the lock. */
struct rmutex_waiter {
    struct rmutex_waiter *next;
    int                   tid;
    volatile uint32_t     granted;
};

int rmutex_held(const struct rmutex *m) {
    return __atomic_load_n(&m->owner, __ATOMIC_RELAXED) == thread_current_id() + 1;
}

void rmutex_lock(struct rmutex *m) {
    if (__atomic_load_n(&m->broken, __ATOMIC_RELAXED)) return;
    uint32_t f = arch_irq_save();
    if (rmutex_held(m)) { m->depth++; return; }   /* interrupts were off: f is "off" */
    int me = thread_current_id();
    uint32_t s = spin_lock(&m->l);                /* the lock order's check */
    if (m->owner == 0) {
        m->owner = me + 1;
    } else {
        struct rmutex_waiter w = { 0, me, 0 };
        if (m->tail) m->tail->next = &w; else m->head = &w;
        m->tail = &w;
        m->waits++;
        /* Blocked under the spinlock, so the hand-off's wake, made under it,
           lands after this and is not lost (sched.h). A kill's wake or one
           left over from before only brings it back to look again. */
        while (!w.granted) {
            thread_block_prepare_hard(TIMER_NEVER);
            spin_unlock(&m->l, s);
            thread_block_finish();
            s = spin_lock(&m->l);
        }
    }
    m->depth = 1;
    m->flags = f;
    spin_unlock(&m->l, s);                        /* off: taken with them off */
}

void rmutex_unlock(struct rmutex *m) {
    if (__atomic_load_n(&m->broken, __ATOMIC_RELAXED)) return;
    if (!rmutex_held(m)) kpanic("rmutex: given back by a thread that does not hold it");
    if (--m->depth) return;
    uint32_t f = m->flags;
    uint32_t s = spin_lock(&m->l);
    struct rmutex_waiter *w = m->head;
    if (w) {
        /* The hand-off: the first in line holds it from here. Its record is
           on its stack, read before the wake and never after. */
        m->head = w->next;
        if (!m->head) m->tail = 0;
        int tid = w->tid;
        m->owner = tid + 1;
        w->granted = 1;
        thread_unblock(tid);
    } else {
        m->owner = 0;
    }
    spin_unlock(&m->l, s);
    arch_irq_restore(f);
}

void rmutex_break(struct rmutex *m) {
    __atomic_store_n(&m->broken, 1u, __ATOMIC_RELAXED);
}
