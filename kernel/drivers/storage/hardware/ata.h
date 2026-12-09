// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /CXLite/kernel/drivers/ata.h */
/* Aurora Tejeda */
/*
 * ATA disk driver (28-bit LBA): bus-master DMA where the controller and the
 * drive allow it, programmed I/O otherwise.
 *
 * Talks to the legacy ATA/IDE ports directly. Works when the controller is
 * in IDE/legacy mode (the emulator default). Reads/writes 512-byte sectors.
 * A PCI IDE function in compatibility mode gives each channel its bus-master
 * ports (the driver "ide-bm", bound by the device tree); a drive whose
 * IDENTIFY shows a DMA mode selected then moves its sectors by DMA through a
 * 64 KB bounce buffer per channel (roadmap 2.8a′4b).
 *
 * Drive select: 0 = primary master, 1 = primary slave.
 * (Boot disk = master, filesystem disk = slave in our config.)
 */

#ifndef ATA_H
#define ATA_H

#include <stdint.h>

#define ATA_SECTOR_SIZE 512

/* No init call: the device tree binds the legacy channels (the platform
   node "pc-ata", DG_STORAGE, kmain.c), probing the drives once. */

/* read `count` sectors starting at LBA `lba` from `drive` into `buffer`.
   buffer must be at least count*512 bytes. returns 0 on success, -1 on error. */
int ata_read(uint8_t drive, uint32_t lba, uint8_t count, void *buffer);

/* write `count` sectors starting at LBA `lba` to `drive` from `buffer`.
   returns 0 on success, -1 on error. */
int ata_write(uint8_t drive, uint32_t lba, uint8_t count, const void *buffer);

/* FLUSH CACHE: commit the drive's write cache. ata_write already issues this
   after every transfer, so this is redundant on this backend - it exists so a
   caller can ASK for durability rather than depend on which driver it got. */
int ata_flush(uint8_t drive);

/* is the given drive present? (set when the channels are bound) */
int ata_present(uint8_t drive);

/* IDENTIFY info captured at probe time (valid only if ata_present(drive)). */
const char *ata_model(uint8_t drive);    /* model string ("" if absent) */
uint32_t    ata_sectors(uint8_t drive);
int         ata_is_ssd(uint8_t drive);   /* 1 if solid-state (rotation rate=1) */  /* total 28-bit LBA sectors (0 if absent) */

/* 1 if this drive's transfers go by bus-master DMA (a channel with
   bus-master ports, a DMA mode selected, and no DMA failure since). */
int ata_dma_used(uint8_t drive);

/* PCI IDE functions taken by "ide-bm" (0 or 1), for the device-tree test. */
unsigned ata_bm_count(void);

/* 1 if the firmware selected a DMA mode on this drive (IDENTIFY). */
int ata_dma_mode_selected(uint8_t drive);

/* DMA transfers that failed and were done again by PIO since boot. */
unsigned ata_dma_failures(void);
/* DMA transfers since boot by how they were waited for: woken by the
   channel's interrupt, asleep and ended without it (a lost interrupt: the
   timer's wake), and polled (no block could switch away). */
void ata_dma_waits(unsigned *woken, unsigned *late, unsigned *polled);

/* ata_read by programmed I/O whatever the drive's mode, for the self-test
   that holds the DMA path to it. The caller holds the storage lock. */
int ata_read_pio(uint8_t drive, uint32_t lba, uint8_t count, void *buffer);

/* A physical region descriptor: up to 64 KB (a count of 0 is 64 KB), never
   crossing a 64 KB boundary; bit 15 of flags ends the table. */
struct ata_prd {
    uint32_t addr;
    uint16_t bytes;
    uint16_t flags;
};
#define ATA_PRD_EOT 0x8000u

/* The descriptors for `bytes` at physical `phys`, split at each 64 KB
   boundary, into out[0..max): their number, or 0 if more than max are
   needed or bytes is 0. */
unsigned ata_prd_build(uint32_t phys, uint32_t bytes, struct ata_prd *out, unsigned max);

#endif