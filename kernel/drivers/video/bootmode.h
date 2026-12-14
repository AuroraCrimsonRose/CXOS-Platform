// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/video/bootmode.h */
/* Aurora Tejeda / CATX Systems */
/*
 * The display mode at the next boot (2.8c5c1): the boot mode record in the
 * BOOTCFG area of the boot disk, which the BIOS loader reads before it sets a
 * mode (boot/vbe.asm), and SYS_BOOT_MODE, by which a user stores one. How the
 * record moves is bootmoderec.h's; this is its disk and its call.
 */

#ifndef DRIVERS_VIDEO_BOOTMODE_H
#define DRIVERS_VIDEO_BOOTMODE_H

#include <stdint.h>

/* Find the area and move the record for this boot (bm_boot): a trial
   starts, or a trial never kept goes back. After the disks are found and
   before the self-tests. */
void bootmode_boot(void);

/* SYS_BOOT_MODE. */
int syscall_boot_mode(uint32_t op, uint32_t width, uint32_t height, uint64_t uinfo);

/* For the self-tests: the record as read from disk now, and its 16 bytes put back
   exactly (a test that stores must leave the next boot as it found it). -> 0,
   or a DISK_ERR_* / -1 with no area. */
int bootmode_save(uint8_t out[16]);
int bootmode_restore(const uint8_t in[16]);

#endif
