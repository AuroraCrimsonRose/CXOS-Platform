// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/cpu/vcache.h */
/* Aurora Tejeda / CATX Systems */
/*
 * The verified-image cache: which files on disk hold an image whose signature
 * has already been checked, so launching one again by path need not hash it
 * and run the RSA check a second time (2.8a′4b; XNU's load_code_signature
 * keeps the same verdict on the vnode).
 *
 * WHAT IT REMEMBERS is integrity only - "these bytes are what their signer
 * signed". WHO signed them, and whether this machine believes that key, is
 * asked fresh on every launch (keyvault_trust_of), so a key taken out of the
 * vault stops being believed at the next launch, cached or not.
 *
 * WHY A HIT CAN BE BELIEVED. An entry is a file id, its size and the disk
 * sectors its extents cover (cxfs_entry_spans). Every write to any disk passes
 * through disk.c's write_locked, which calls vcache_disk_written BEFORE it
 * writes: every entry whose sectors it touches is dropped, and a counter of
 * writes moves on. A launch takes the counter (vcache_begin) before it reads
 * the entry and the bytes, and then
 *   - is told "known" only if NO disk write at all has happened since, and an
 *     entry for that id has the same size and sectors as the entry it read:
 *     so the bytes it holds were read from sectors nothing has written since
 *     they were verified, and none was written while it read them;
 *   - may remember its own verification only if no disk write has happened
 *     since either: otherwise it may have verified a mix of old and new bytes
 *     that no file ever held, or bytes already overwritten.
 * Ring 3 cannot write a disk any other way: the storage controllers are bound
 * by the kernel at boot (devtree_bind_group(DG_STORAGE)), and a bound device
 * cannot be opened by a driver process (devtree_hold). Disks are never
 * removed from the registry, so a disk id never comes to mean another disk.
 *
 * Its state is under the storage lock, which every disk write already holds.
 */
#ifndef VCACHE_H
#define VCACHE_H

#include <stdint.h>
#include "cxfs.h"

#define VCACHE_ENTRIES 16

/* The write counter now: take it before reading the entry and the file. */
uint64_t vcache_begin(void);

/* 1 if the bytes just read for file `id`, whose entry read as `e`, are known
   to be what was verified, given `gen` from vcache_begin; 0 otherwise. */
int vcache_known(uint64_t gen, uint32_t id, const struct cxfs_entry *e);

/* After verifying the bytes read for `id` (entry `e`): remember it, unless a
   disk write since `gen` means they may not be what the disk holds. */
void vcache_remember(uint64_t gen, uint32_t id, const struct cxfs_entry *e);

/* disk.c, before every write, with the storage lock held. */
void vcache_disk_written(uint8_t disk, uint64_t lba, uint64_t count);

/* For the self-tests: entries held, and "known" answers given since boot. */
uint32_t vcache_count(void);
uint32_t vcache_hits(void);
void     vcache_forget_all(void);

#endif /* VCACHE_H */
