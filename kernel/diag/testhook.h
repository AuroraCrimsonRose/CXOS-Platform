// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/diag/testhook.h */
/* Aurora Tejeda / CATX Systems */
/*
 * The self-tests' hooks into the kernel (roadmap Phase 1, step 6;
 * safety/CX_SAFETY.md §7). Three of them:
 *
 *   Failing the Nth allocation. A test arms a set of allocation sites and a
 *   number N; the Nth call the ARMING THREAD makes at any of them fails, as
 *   if memory had run out, and every other call goes through. Only the
 *   arming thread counts, so a timer or a helper allocating meanwhile neither
 *   takes the failure nor moves N. A sweep runs one operation with N = 1, 2,
 *   ... until a run finishes without reaching N: every allocation the
 *   operation makes has then failed once, each on its own run.
 *
 *   Live counts. A snapshot of what the kernel holds (free and reserved
 *   pages, heap bytes and blocks, kernel stacks, threads, each object cache,
 *   each object type, and for one process and one job their handles, mapped
 *   bytes and charges). Taken before and after an operation that should
 *   leave nothing behind, two snapshots must be the same.
 *
 *   Race points. A named place in kernel code where a test can park the
 *   thread that reaches it (the test then acts, and releases it) or have that
 *   thread call a function of the test's (a close, a kill) right there. A
 *   point fires once per arming. It must be reached holding no spinlock: a
 *   point under one would park the lock with it, and is a panic
 *   (spin_held, sync/spinlock.h). Interrupts may be off, as they are for a
 *   syscall's whole body; a park yields, and each thread keeps its own.
 *
 *   Chaos (roadmap 1.7c). While armed, every arrival at a chosen set of
 *   race points draws from a small generator seeded with a 32-bit number
 *   and, so many times in a thousand, yields one to three times there, so
 *   other threads run where the point stands. The draws are a function of
 *   the seed alone (chaos_draw), and the seed is printed: a run that went
 *   red replays its decisions from that number. Not the kernel's random
 *   numbers (random.h): fast, replayable, and for nothing secret.
 *
 * XNU names its injection points the same way, as stages with one armed at
 * a time (osfmk/kern/upsi.h, check_for_failure_injection in debug.c), there
 * to panic or hang at boot rather than to test a path. Serenity reads its
 * heap's numbers in one call (Kernel/Heap/kmalloc.cpp, get_kmalloc_stats).
 * No fault injection was found in WRK-v1.2 or Haiku's kernel by search; the
 * fail-the-Nth idea is Linux's fail_nth, from memory (not indexed).
 *
 * With CXK_TEST_HOOKS 0 (config.h) the sites compile to nothing, and the
 * functions a test calls report that the hooks are missing.
 */

#ifndef CXK_DIAG_TESTHOOK_H
#define CXK_DIAG_TESTHOOK_H

#include <stdint.h>
#ifndef CXK_HOST_TEST
#include "config.h"
#endif

/* ---- failing the Nth allocation ---- */

enum fault_site {
    FAULT_KMALLOC = 1u << 0,   /* kmalloc: NULL */
    FAULT_OCACHE  = 1u << 1,   /* ocache_alloc: NULL */
    FAULT_PMM     = 1u << 2,   /* pmm_alloc, _pages, _pages_low: 0 (never pmm_alloc_reserved) */
    FAULT_KSTACK  = 1u << 3,   /* kstack_alloc: 0 */
    FAULT_VMMAP   = 1u << 4,   /* vm_map_object, past its argument checks: E_NO_MEMORY */
    FAULT_ALL     = 0x1Fu
};

#if CXK_TEST_HOOKS && !defined(CXK_HOST_TEST)
extern volatile int fault_armed;
int fault_hit_slow(uint32_t site);
/* At an allocation site: 1 if this call is to fail. */
static inline int fault_hit(uint32_t site) {
    return fault_armed ? fault_hit_slow(site) : 0;
}
#else
static inline int fault_hit(uint32_t site) { (void)site; return 0; }
#endif

/* The current thread's Nth call (from 1) at any of `sites` fails. -1 if the
   hooks are not built in, or N is 0. Replaces any earlier arming. */
int      fault_arm(uint32_t sites, uint32_t nth);
/* Stop counting. Returns the calls counted at the armed sites. */
uint32_t fault_disarm(void);
/* Did the armed call fail (since the last fault_arm)? */
int      fault_fired(void);

/* ---- a user page gone between the check and the copy (1.9e4) ----
   While armed, a copy of the arming thread's that touches the armed page
   fails as the hardware's recovery makes it fail when the page is unmapped
   after the range check passed. The page stays mapped, so a syscall that
   reads or writes it where it lies, instead of through the copy, succeeds:
   the test sees that as a wrong answer rather than the boot as a panic. */

#if CXK_TEST_HOOKS && !defined(CXK_HOST_TEST)
extern volatile int ucopy_gone_armed;
int ucopy_gone_slow(uint64_t uaddr, uint64_t len);
/* In a copy, after the range check: 1 if it is to fail. */
static inline int ucopy_gone(uint64_t uaddr, uint64_t len) {
    return ucopy_gone_armed ? ucopy_gone_slow(uaddr, len) : 0;
}
#else
static inline int ucopy_gone(uint64_t uaddr, uint64_t len) { (void)uaddr; (void)len; return 0; }
#endif

/* Copies touching the page at `page` fail. -1 if the hooks are not built in. */
int      ucopy_gone_arm(uint64_t page);
/* Stop. Returns the copies failed. */
uint32_t ucopy_gone_disarm(void);
/* The copies failed since the arming. */
uint32_t ucopy_gone_hits(void);

/* ---- live counts ---- */

#define LIVE_CACHES 32

struct ocache;
struct job;

struct live_counts {
    uint32_t pages_free, pages_reserved;
    uint32_t heap_bytes, heap_blocks;
    uint32_t kstacks, threads, procs, jobs;
    uint32_t types[24];                    /* kobj_live per type, below KOBJ_TYPE_MAX */
    uint32_t ncache;
    struct { const struct ocache *c; uint32_t live; } cache[LIVE_CACHES];
    int      pid;                          /* -1: no process */
    uint32_t handles;
    uint64_t mapped;
    const struct job *job;                 /* NULL: no job */
    uint64_t job_mem;
    uint32_t job_threads, job_procs;
};

/* A snapshot; `pid` -1 and `job` NULL leave those parts out. */
void     live_take(struct live_counts *s, int pid, const struct job *job);
/* How many counts differ; with `log`, a line for each, naming it, so a leak
   says what leaked. */
uint32_t live_diff(const struct live_counts *before, const struct live_counts *after, int log);

/* ---- race points ---- */

enum race_point {
    RP_SELFTEST = 0,           /* reached only by the hooks' own self-test */
    RP_FUTEX_READ,             /* futex_wait: the word faulted in and keyed, not yet read */
    RP_FUTEX_WOKEN,            /* futex_wait: its block over, futex_lock not yet retaken */
    RP_IPC_REPLY_COPY,         /* reply_on: the call REPLYING, its bytes not yet read */
    RP_QUEUE_WOKEN,            /* kqueue_wait: the queue seen ready, the wait lock not yet taken */
    RP_SPAWN_TAKE,             /* proc_start: the named handles checked by the syscall, not yet taken */
    RP_SEED_WRITTEN,           /* crashlog_seed_write: the seed written and flushed, not yet read back */
    RP_VM_ROOM,                /* vm_map_object, vm_map_stack, vm_charge: room seen, the space's lock not yet taken */
    RP_EP_CREATE,              /* ep_create: called, ipc_lock not yet taken for the quota */
    RP_VM_UNMAP,               /* vm_unmap, vm_unmap_stack: the region dying, its pages not yet unmapped */
    RP_COUNT
};
#define RP_ALL ((1u << RP_COUNT) - 1u)

enum race_action {
    RACE_PARK = 1,             /* the thread waits there until race_release */
    RACE_CALL = 2              /* the thread calls fn(ctx) there, then goes on */
};

#if CXK_TEST_HOOKS && !defined(CXK_HOST_TEST)
extern volatile uint32_t race_armed_mask, race_chaos_mask;
void race_point_slow(enum race_point p);
/* In kernel code, at the named place. */
static inline void race_point(enum race_point p) {
    if ((race_armed_mask | race_chaos_mask) & (1u << p)) race_point_slow(p);
}
#else
static inline void race_point(enum race_point p) { (void)p; }
#endif

/* Arm `p`: the Nth arrival (from 1) of thread `tid` (-1: any thread) does
   `act`. -1 if the hooks are not built in or the arguments are bad. */
int  race_arm(enum race_point p, int tid, uint32_t nth, enum race_action act,
              void (*fn)(void *ctx), void *ctx);
/* Wait until a thread is parked at `p`, at most `ms`: its id, or -1. */
int  race_wait_parked(enum race_point p, uint32_t ms);
/* Let a parked thread go on; disarms `p` either way. */
void race_release(enum race_point p);
/* Arrivals at `p` since it was armed. */
uint32_t race_arrivals(enum race_point p);

/* ---- chaos ---- */

/* The next draw of a chaos generator whose state is *s (splitmix64), for
   the hooks and for a test's own copy of the sequence. Arrival k draws the
   k-th number; it yields when the number mod 1000 is below the rate, and
   then 1 + (number >> 32) % 3 times. */
static inline uint64_t chaos_draw(uint64_t *s) {
    uint64_t z = (*s += 0x9E3779B97F4A7C15ull);
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBull;
    return z ^ (z >> 31);
}

/* Arm chaos at the points in `points` (bits of enum race_point, RP_ALL for
   every one) at `permille` (1 to 1000) yields in a thousand arrivals, from
   `seed`; replaces any chaos armed before, and starts its sequence over.
   -1 if the hooks are not built in or the arguments are bad. */
int      chaos_arm(uint32_t seed, uint32_t points, uint32_t permille);
void     chaos_disarm(void);
/* Yields chaos made at `p` since it was armed. */
uint32_t chaos_yields(enum race_point p);
/* The boot's own chaos, from kernel.xkco (kconfig.c): arms it, and is
   remembered, so a test that arms its own puts it back with chaos_restore
   (the same seed, its sequence from the start). permille 0: none. */
int      chaos_configure(uint32_t seed, uint32_t permille);
void     chaos_restore(void);

#endif
