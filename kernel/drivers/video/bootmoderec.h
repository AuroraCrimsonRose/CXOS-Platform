// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/video/bootmoderec.h */
/* Aurora Tejeda / CATX Systems */
/*
 * The boot mode record (abi/cxk_boot.h struct cxk_boot_mode, 2.8c5c1): what
 * it means and how it moves, with no disk in sight, so the host tests can hold
 * every step (test_bootmode.c). bootmode.c reads and writes the sector.
 *
 * A stored mode is on trial for one boot (TRIAL), is TRYING once that boot
 * has started in it, and becomes KEPT only when kept during that boot. A
 * boot that finds the record still TRYING, or a TRIAL mode the loader could
 * not set, goes back to the mode kept before: nobody said they could see the
 * new one (Android's and ChromeOS's boot counting, for a mode).
 */

#ifndef DRIVERS_VIDEO_BOOTMODEREC_H
#define DRIVERS_VIDEO_BOOTMODEREC_H

#include <stdint.h>
#include "cxk_boot.h"

#define BM_SECTOR 512u

/* What a boot found (bm_boot). */
#define BM_BOOT_SAME        0u   /* nothing on trial */
#define BM_BOOT_TRYING      1u   /* the stored mode is on trial this boot */
#define BM_BOOT_NOT_KEPT    2u   /* last boot's trial was never kept: back */
#define BM_BOOT_NOT_SET     3u   /* the loader did not set the stored mode: back */

/* The record in `sector`, or none (CXBM_NONE, all sizes 0) when it is not a
   whole record of this version: a state past CXBM_TRYING, or a state that
   names a mode with an empty size. */
void bm_read(const uint8_t *sector, struct cxk_boot_mode *r);

/* `r` as a sector: its 16 bytes, magic and version set, then zeros. */
void bm_seal(uint8_t *sector, const struct cxk_boot_mode *r);

/* A boot in `width` x `height` (0 x 0: no framebuffer) moves the record;
   -> BM_BOOT_*. Anything but BM_BOOT_SAME changed it, to be written. */
uint32_t bm_boot(struct cxk_boot_mode *r, uint32_t width, uint32_t height);

/* The user stores `width` x `height` for the next boot, this boot being in
   cur_w x cur_h. 0 x 0 is the loader's own list (Defaults). The mode now
   needs no trial and is kept at once; any other goes on trial, to go back to
   the mode kept before (the one now, unless the one now is itself on trial).
   Whether the firmware offers it is the caller's to check. */
void bm_store(struct cxk_boot_mode *r, uint32_t width, uint32_t height,
              uint32_t cur_w, uint32_t cur_h);

/* The user can see the mode on trial: kept. -> 0, or -1 with nothing on
   trial (and `r` as it was). */
int bm_keep(struct cxk_boot_mode *r);

#endif
