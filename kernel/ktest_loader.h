// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/ktest_loader.h */
/* Aurora Tejeda / CATX Systems */
/*
 * Adversarial cases for the CXEX runtime loader (kernel security review §14,
 * and the Phase 1 items in docs/planning/HARDENING_PLAN.md).
 *
 * Kept out of ktest.c because it is already 960 lines and these bring their own
 * image builder with them.
 */

#ifndef KTEST_LOADER_H
#define KTEST_LOADER_H

/* Every malformed image the loader must refuse, plus one well-formed image it
   must accept. 1 = all cases behaved, 0 = at least one did not. */
int ktest_loader_adversarial(void);

/* A read-only ring-3 page: user_ptr_readable must accept it and
   user_ptr_writable must refuse it. */
int ktest_user_ptr_writability(void);

/* SYS_SPAWN must refuse an image whose signature does not hold, asserted
   through the syscall with real user pointers. The policy function exec_admit
   has its own test, but nothing established that sys_spawn consults it - and
   the pre-fix call to proc_start left every self-test green. */
int ktest_spawn_verifies_image(void);

/* The shell from the disk, run with pipes for its input and output: `run`
   passes its streams, `a | b` joins two programs, and the end of its input
   ends it. */
int ktest_shell_pipeline(void);

/* /Shared/Programs/threads.xuex, three ways: user threads from ring 3 (1.5a).
   1 = pass (or nothing staged), 0 = fail. */
int ktest_threads(void);
int ktest_vcache_exec(void);

/* /Shared/Programs/futex.xuex: a futex waiter's process ends, and the waiter
   goes with it (1.5b2). 1 = pass (or nothing staged), 0 = fail. */
int ktest_futex(void);

/* /Shared/Programs/xtest.xuex: the X tests (1.5d2), each passed to `report`
   as a self-test of its own, then "x tests: the runner ran cleanly".
   -> how many passed; *total how many were reported (0 if nothing staged). */
int ktest_xtests(int (*report)(const char *, int), int *total);

/* displayd, started with the grants the shell would give it, on the real
   screen with the real input handle (2.4): keys injected at the driver's
   entry end it, and the screen and the keys come back. 1 = pass. */
int ktest_display_server(void);
int ktest_display_session(void);
/* /Shared/Programs/bochs.xuex on QEMU's standard VGA: a mode set, one refused
   while the screen is held, and the boot's own again (2.7a). */
int ktest_bochs_program(void);
int ktest_virtgpu_program(void);
int ktest_procman_program(void);

#endif
