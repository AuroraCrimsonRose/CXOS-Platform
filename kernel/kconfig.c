// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/kconfig.c */
/* Aurora Tejeda / CATX Systems */
/* Kernel configuration - see kconfig.h. */

#include "kconfig.h"
#include "xdata.h"
#include "sched.h"
#include "vmregion.h"
#include "proc.h"
#include "cxfs.h"
#include "disk.h"             /* storage_lock: the X Data reader's */
#include "logging.h"
#include "color.h"
#include "format.h"
#include "random.h"
#include "diag/testhook.h"     /* chaos_configure */
#include "arch/cpu_ops.h"      /* arch_cycles32 */

#define KIB 1024u
#define MIB (1024u * 1024u)

static void chaos_boot(const struct kconfig *c);

void kconfig_defaults(struct kconfig *out) {
    out->kernel_stack = THREAD_STACK_DEFAULT;
    out->max_threads  = THREAD_LIMIT_DEFAULT;
    out->max_handles  = HTAB_LIMIT_DEFAULT;
    out->memory_quota = VM_DEFAULT_QUOTA;
    out->chaos_permille = 0;
    out->chaos_seed   = 0;
    out->self_tests   = 1;
}

/* What kconfig_load applied: the built-in value until it applies a file. */
static int self_tests_on = 1;
int kconfig_self_tests(void) { return self_tests_on; }

/* One integer setting: read it, range-check it, or say why not. */
static int setting(const char *s, struct xd_val *v, uint32_t lo, uint32_t hi,
                   uint32_t *out, const char **why, const char *range_msg) {
    uint32_t u;
    int32_t rc = xd_u32(s, v, &u);
    if (rc == XD_E_TYPE)  { *why = "must be a whole number"; return -1; }
    if (rc != XD_OK || u < lo || u > hi) { *why = range_msg; return -1; }
    *out = u;
    return 0;
}

static int parse(const char *s, uint32_t len, struct kconfig *out,
                 uint32_t *err_at, const char **why) {
    int32_t rc = xd_check(s, len);
    if (rc != XD_OK) { *err_at = xd_err_at; *why = xd_strerror(rc); return rc; }

    /* into a copy, so a refusal leaves the caller's values exactly as they were */
    struct kconfig c;
    kconfig_defaults(&c);

    struct xd_val root, k, v;
    xd_root(s, len, &root);
    for (uint32_t i = 0; xd_entry_at(s, &root, i, &k, &v) == 1; i++) {
        uint32_t n;
        *err_at = v.at;
        if (xd_sym_is(s, &k, "kernel_stack_kib")) {
            if (setting(s, &v, 8, 32, &n, why, "kernel_stack_kib must be 8 to 32") < 0) return -1;
            if (n % 4) { *why = "kernel_stack_kib must be a multiple of 4"; return -1; }
            c.kernel_stack = n * KIB;
        } else if (xd_sym_is(s, &k, "max_threads")) {
            if (setting(s, &v, THREAD_LIMIT_MIN, THREAD_LIMIT_MAX, &n, why,
                        "max_threads must be 4 to 256") < 0) return -1;
            c.max_threads = n;
        } else if (xd_sym_is(s, &k, "max_handles")) {
            if (setting(s, &v, HTAB_LIMIT_MIN, HTAB_MAX_SLOTS, &n, why,
                        "max_handles must be 16 to 4096") < 0) return -1;
            c.max_handles = n;
        } else if (xd_sym_is(s, &k, "memory_quota_mib")) {
            if (setting(s, &v, 1, 64, &n, why, "memory_quota_mib must be 1 to 64") < 0) return -1;
            c.memory_quota = n * MIB;
        } else if (xd_sym_is(s, &k, "chaos_permille")) {
            if (setting(s, &v, 0, 1000, &n, why, "chaos_permille must be 0 to 1000") < 0) return -1;
            c.chaos_permille = n;
        } else if (xd_sym_is(s, &k, "chaos_seed")) {
            if (setting(s, &v, 0, 0xFFFFFFFFu, &n, why, "chaos_seed must fit 32 bits") < 0) return -1;
            c.chaos_seed = n;
        } else if (xd_sym_is(s, &k, "self_tests")) {
            if (xd_bool(s, &v, &n) != XD_OK) { *why = "self_tests must be true or false"; return -1; }
            c.self_tests = n;
        } else {
            *err_at = k.at;
            *why = "unknown key";
            return -1;
        }
    }

    *out = c;
    return 0;
}

/* The X Data reader keeps its place in globals (xdata.h): one reader at a
   time, under the storage lock, as keylayout.c's. */
int kconfig_parse(const char *s, uint32_t len, struct kconfig *out,
                  uint32_t *err_at, const char **why) {
    storage_lock();
    int rc = parse(s, len, out, err_at, why);
    storage_unlock();
    return rc;
}

/* "line N: why" for the log */
static void log_where(const char *s, uint32_t at, const char *why) {
    char line[96];
    uint32_t p = 0;
    const char *pre = "line ";
    while (*pre) line[p++] = *pre++;
    p += (uint32_t)fmt_u32(line + p, xd_line(s, at));
    line[p++] = ':'; line[p++] = ' ';
    while (*why && p < sizeof(line) - 1) line[p++] = *why++;
    line[p] = 0;
    klog_child(line);
}

void kconfig_load(void) {
    static char text[KCONFIG_CAP];

    struct cxfs_entry e;
    if (cxfs_stat_path(KCONFIG_PATH, &e) != 0) {
        klog("KCONFIG", SEV_INFO, "no " KCONFIG_PATH " - built-in defaults");
        return;
    }
    if (e.size > KCONFIG_CAP) {
        klog("KCONFIG", SEV_WARN, KCONFIG_PATH " refused - built-in defaults used");
        klog_child_u32("larger than the limit in bytes: ", KCONFIG_CAP, LOG_COLOR_VALUE, "");
        return;
    }
    int n = cxfs_read_path(KCONFIG_PATH, text, KCONFIG_CAP);
    if (n < 0 || (uint32_t)n != (uint32_t)e.size) {
        klog("KCONFIG", SEV_WARN, KCONFIG_PATH " unreadable - built-in defaults used");
        return;
    }

    struct kconfig c;
    uint32_t at = 0;
    const char *why = "";
    if (kconfig_parse(text, (uint32_t)n, &c, &at, &why) != 0) {
        klog("KCONFIG", SEV_WARN, KCONFIG_PATH " refused - built-in defaults used");
        log_where(text, at, why);
        return;
    }

    if (sched_configure(c.max_threads, c.kernel_stack) != 0) {
        /* only possible if something already made more threads than the new
           limit allows - which is kmain calling this too late */
        klog("KCONFIG", SEV_WARN, "thread limit below threads already running - not applied");
        return;
    }
    vm_set_default_quota(c.memory_quota);
    proc_set_handle_limit(c.max_handles);
    self_tests_on = (int)c.self_tests;

    klog("KCONFIG", SEV_OK, KCONFIG_PATH " applied");
    klog_child_u32("kernel stack KiB: ", c.kernel_stack / KIB, LOG_COLOR_VALUE, "");
    klog_child_u32("max threads: ", c.max_threads, LOG_COLOR_VALUE, "");
    klog_child_u32("max handles: ", c.max_handles, LOG_COLOR_VALUE, "");
    klog_child_u32("memory quota MiB: ", c.memory_quota / MIB, LOG_COLOR_VALUE, "");
    klog_child(c.self_tests ? "self-tests: on" : "self-tests: off");
    chaos_boot(&c);
}

/* Seeded yields at every race point for the rest of the boot (testhook.h),
   when the file asks for them. The seed is printed, so a red run replays:
   put it in the file as chaos_seed. Taken from the generator when the file
   gives none; chaos is no secret, so an unseeded generator's place is
   taken by the cycle counter, and the line says so. */
static void chaos_boot(const struct kconfig *c) {
    if (!c->chaos_permille) return;
    uint32_t seed = c->chaos_seed;
    const char *from = "kernel.xkco";
    if (!seed) {
        from = "the generator";
        if (random_bytes(&seed, sizeof seed) != 0) { seed = arch_cycles32(); from = "the cycle counter (unseeded)"; }
        if (!seed) seed = 1;
    }
    if (chaos_configure(seed, c->chaos_permille) != 0) {
        klog("CHAOS", SEV_WARN, "chaos asked for, but this kernel has no test hooks");
        return;
    }
    char line[64];
    uint32_t p = 0;
    const char *pre = "seed 0x";
    while (*pre) line[p++] = *pre++;
    p += (uint32_t)fmt_hex(line + p, seed, 8, 1);
    pre = ", from ";
    while (*pre) line[p++] = *pre++;
    while (*from && p < sizeof line - 1) line[p++] = *from++;
    line[p] = 0;
    klog_u32("CHAOS", SEV_WARN, "on at every race point, yields per thousand ", c->chaos_permille, LOG_COLOR_VALUE, "");
    klog_child(line);
    klog_child("replay: that seed as chaos_seed in kernel.xkco");
}
