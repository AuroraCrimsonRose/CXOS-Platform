// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/kconfig.h */
/* Aurora Tejeda / CATX Systems */
/*
 * Kernel configuration: /System/Config/kernel.xkco, an X Data document read
 * once at boot.
 *
 *   kernel_stack_kib = 8      // each kernel stack: 8 to 32 KiB, a multiple of 4
 *   max_threads      = 8      // threads alive at once: 4 to 256
 *   max_handles      = 1024   // open handles per process: 16 to 4096
 *   memory_quota_mib = 16     // default SYS_VM_MAP quota per process: 1 to 64 MiB
 *   self_tests       = true   // run the self-tests at boot (ktest.c)
 *
 * Every key is optional; an absent key keeps its built-in default. The file is
 * checked WHOLE before any of it is applied: a syntax error, an unknown key, a
 * value of the wrong kind or out of range refuses the entire file, logs where,
 * and the kernel boots on its built-in defaults. A typo is never half-applied -
 * which matters for exactly the settings a kernel reads before it can ask
 * anyone what was meant.
 *
 * Read with the X Data reader linked in from os/std/xdata.xfxn (xdata.h). The
 * build checks the same file with `cxk check-xdata` before staging it.
 */
#ifndef KCONFIG_H
#define KCONFIG_H

#include <stdint.h>

#define KCONFIG_PATH "/System/Config/kernel.xkco"
#define KCONFIG_CAP  4096        /* largest file read; bigger is refused */

struct kconfig {
    uint32_t kernel_stack;       /* bytes */
    uint32_t max_threads;
    uint32_t max_handles;
    uint32_t memory_quota;       /* bytes */
    uint32_t chaos_permille;     /* yields in a thousand race-point arrivals; 0 none */
    uint32_t chaos_seed;         /* the chaos sequence's seed; 0: from the generator */
    uint32_t self_tests;         /* 1: the boot runs the self-tests; 0: it does not */
};

/* the built-in values, used for anything the file does not set */
void kconfig_defaults(struct kconfig *out);

/* Check and read a document. On success returns 0 and fills *out (defaults
   first, then what the file sets). On failure returns nonzero, leaves *out
   untouched, and sets *err_at to the byte offset and *why to a message.
   Touches nothing else, so the self-tests can run it on any text. */
int kconfig_parse(const char *s, uint32_t len, struct kconfig *out,
                  uint32_t *err_at, const char **why);

/* Read KCONFIG_PATH, and apply it or refuse it. Logs either way. Call once,
   after the system volume is mounted and before anything creates a thread. */
void kconfig_load(void);

/* Whether this boot runs the self-tests: the applied file's self_tests, or the
   built-in value (on) when no file was applied. */
int kconfig_self_tests(void);

#endif
