// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/cpu/exec.h */
/* Aurora Tejeda / CATX Systems */
/*
 * cxex_exec: the executive launcher - the kernel-to-ring-3 handoff for a signed
 * CXEX image. Verifies the image against the embedded trusted key, creates a
 * fresh address space, loads the image's sections into it, sets up a user
 * stack, and drops to ring 3 at the image's entry point. Returns when the image
 * SYS_EXITs.
 *
 * This is the BLOCKING form (runs on the calling kernel thread, start to exit).
 * Concurrent scheduler-managed processes - each in its own space with CR3
 * switched on context switch - are a separate step on top of this.
 */

#ifndef EXEC_H
#define EXEC_H

#include <stdint.h>
#include <stddef.h>

struct endpoint;   /* cpu/ipc.h */
struct job;        /* cpu/job.h */

/* Verify, load, and run a CXEX image in ring 3 until it exits.
   Returns the image's exit code (>=0), or a negative cxex_exec error. */
int cxex_exec(const uint8_t *file, size_t len, const char *name);

/* Same verification and type policy, but the CALLER supplies the authority and
   the broker rather than caps_for() deciding.
 *
 * The two differ because the launcher differs, not because the image does.
 * cxex_exec is the kernel starting something by itself, with nobody to
 * attenuate from, so policy comes from the image's own tier: caps_for() gives
 * an .xoex GRANT_OS_BASELINE and an .xuex nothing. cxex_exec_as is a ring-3
 * process asking for a launch, where the ABI's rule (CX_ABI.md section 5) is
 * attenuation - a spawner passes a subset of its own set and can never
 * amplify. Running caps_for() here instead would make every program loaded
 * from disk capability-less and unable to so much as print.
 *
 * The verification is identical either way: the signature is what says the
 * image may run at all, never what it may do. The process is in `job`, or
 * with NULL in the caller's, and starts with the handles `hs` names (NULL:
 * none), taken from the caller only once the image has passed.
 *
 * `intact`, if not NULL, says in both directions whether the bytes are what
 * their signer signed: 1 on the way in means the verified-image cache knows
 * they are (cpu/vcache.h), so they are not hashed again; on the way out it is
 * 1 if they were found intact - whether or not the launch then went ahead -
 * so the caller may remember it. NULL: verify, report nothing. */
struct spawn_hset;
int cxex_exec_as(const uint8_t *file, size_t len, uint32_t caps, struct endpoint *broker,
                 uint32_t broker_grant, const char *args, uint32_t args_len, int32_t *handle,
                 const struct spawn_hset *hs, struct job *job, const char *name, int *intact);

/* Turn a keyvault_trust_of result into the trust an image is admitted at, or a
   negative refusal. Identity on a release kernel; a DEV_UNSIGNED build also
   admits an unsigned image (and nothing else extra). See exec.c. */
int exec_admit(int verified);

enum cxex_exec_result {
    CXEX_EXEC_VERIFY_FAILED = -1,   /* signature/identity check failed */
    CXEX_EXEC_BAD_TYPE      = -2,   /* not an OS/USER executable */
    CXEX_EXEC_NOSPACE       = -3,   /* address space creation failed */
    CXEX_EXEC_LOAD_FAILED   = -4,   /* cxex_load failed */
    CXEX_EXEC_NOMEM         = -5    /* user stack allocation failed */
};

#endif