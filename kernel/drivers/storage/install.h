// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/storage/install.h */
/* Aurora Tejeda / CATX Systems */
/*
 * First-boot install (hybrid model). A CXK disk ships with a SYSTEM partition
 * that is zeroed (no filesystem yet) and a STAGE partition (type 0xCA) holding
 * the /System payload behind a small manifest. On first boot the kernel formats
 * the SYSTEM partition as CXFS, creates /System, and copies the staged files in
 * using its own filesystem driver - so there is ONE CXFS implementation and the
 * disk becomes self-populating. On later boots the SYSTEM partition mounts and
 * install is skipped.
 *
 * ---- staging payload format (XSTG, little-endian) in the STAGE partition ----
 *   sectors 0 .. manifest_sectors-1 (header + manifest):
 *     0   4   magic            "XSTG"
 *     4   2   version          (3)
 *     6   2   file_count
 *     8   2   manifest_sectors 1 .. XSTG_MAX_SECTORS
 *     10  6   reserved
 *     16  ..  entries (file_count), 80 bytes each, running on across the
 *             manifest's sectors:
 *         0   64  name           target PATH relative to the root, NUL-padded
 *                                (e.g. "Shared/Programs/hi.xuex"). Missing
 *                                parent directories are created. A name with
 *                                no '/' lands in the root.
 *         64  4   start_sector   blob location, sectors from the partition start
 *         68  8   reserved
 *         76  4   size_bytes     blob length in bytes
 *   sector start_sector.. : each file's raw bytes (sector-aligned).
 *
 * Version 1 was a single sector - at most 10 files - and the disk outgrew it.
 * Version 2 (48-byte entries, 32-byte names, 16 sectors: 170 files) was
 * outgrown by the time zones (2.8c5e2): a file a zone, and names such as
 * "System/Zones/America/Argentina/Buenos_Aires.xtz".
 */

#ifndef INSTALL_H
#define INSTALL_H

#include <stdint.h>

#define XSTG_VERSION      3u
#define XSTG_MAX_SECTORS  128u    /* (128*512 - 16) / 80 = 819 files */
#define XSTG_NAME_LEN     64u
#define XSTG_ENTRY_SIZE   80u

enum cxk_install_result {
    CXK_INSTALL_MOUNTED    = 0,   /* SYSTEM already had a filesystem; mounted it */
    CXK_INSTALL_DONE       = 1,   /* formatted + populated /System this boot */
    CXK_INSTALL_NO_SYSTEM  = -1,  /* no CXFS partition found */
    CXK_INSTALL_FORMAT_ERR = -2,  /* format/mount of SYSTEM failed */
    CXK_INSTALL_STAGE_ERR  = -3   /* staging payload missing/!corrupt (formatted but empty) */
};

/* Ensure the SYSTEM partition is a mounted CXFS volume: mount it if it already
   has one, otherwise format it and populate /System from the STAGE partition.
   Leaves CXFS mounted on success. Returns a cxk_install_result. */
int cxk_install_first_boot(uint8_t disk_id);

/* The disk CXOS booted from: the one whose XBPT disk_id is `want`, the id the
   loader read it by (CXBI boot_disk_id). Its id, or a CXK_BOOT_DISK_* below.
   Only reads. This is the disk the install fills and, with automatic install
   off, the only disk the kernel writes (CXK_AUTO_INSTALL, config.h). Not the
   first disk carrying CXOS: a machine's own drive with CXOS on it can come
   before the stick that booted, and would have been taken for it. */
#define CXK_BOOT_DISK_NONE     (-1)   /* no disk carries that id */
#define CXK_BOOT_DISK_UNNAMED  (-2)   /* the loader gave no id */
#define CXK_BOOT_DISK_TWICE    (-3)   /* two disks carry it: the same image twice */
int cxk_find_boot_disk(uint64_t want);

/* Point CXFS at `id`, cxk_find_boot_disk's answer (taken, not asked again, so
   the install fills the disk the write guard opened), and run the first-boot
   install on it. Returns a cxk_install_result; NO_SYSTEM if id < 0. */
int cxk_install_boot_disk(int id);

/* Put every drive that is not the boot drive under /Drives, and mount each
   CXFS volume it holds inside its drive's directory, named by the volume's own
   label: /Drives/HDD1/Data. Returns how many volumes were mounted. Safe to
   call with no extra drives; a drive whose filesystem this kernel does not
   recognise gets its directory and no volumes, which is not an error. */
int cxk_mount_extra_volumes(uint8_t boot_disk_id);

#endif