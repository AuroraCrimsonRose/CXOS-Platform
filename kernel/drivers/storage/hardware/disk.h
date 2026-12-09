// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /CXLite/kernel/drivers/disk.h */
/* Aurora Tejeda */
/*
 * Unified disk registry.
 *
 * Sits above the individual storage drivers (ATA PIO, AHCI, and later NVMe,
 * USB mass storage, ...). Each driver registers the disks it finds; the
 * registry assigns a stable name (HDD0, SSD0, EXT-HDD0, ...) and a hex ID,
 * and provides ONE read/write interface that dispatches to the owning driver.
 *
 * The rest of the kernel (CXFS, the shell) talks to disks by ID or name and
 * never needs to know which driver is underneath. New storage types just call
 * disk_register() and appear automatically.
 */

/* ====================================================================
 * THE BLOCK-DEVICE CONTRACT (engineering §8)
 *
 * Frozen here before the VFS and block cache start depending on whatever the
 * current backends happen to do. Every driver registering through
 * disk_register() promises all of this, and ATA, AHCI and USB mass storage
 * are held to it by test_disk_contract in ktest.c.
 *
 *   Sector size        512 bytes, always, for every medium - including
 *                      CD-ROM, whose native 2048-byte blocks the driver
 *                      presents as four 512-byte sectors. `sectors` in struct
 *                      disk is a count of these, so capacity is
 *                      sectors * 512 and nothing above needs to ask.
 *
 *   LBA width          64 bits at this interface. Each backend narrows it and
 *                      REFUSES rather than truncates what it cannot address:
 *                      ATA here is LBA28 (the top nibble goes in the
 *                      drive-select register), so its ceiling is 0x0FFFFFFF,
 *                      128 GB; AHCI is LBA48. A request past a backend's
 *                      limit is DISK_ERR_BOUNDS, never a transfer aimed
 *                      somewhere else - which is what the pre-Phase-1 cast to
 *                      32 bits did, landing writes on real but wrong sectors.
 *                      The generic check is here, against the capacity the
 *                      registry already holds, so every backend refuses an
 *                      unreachable sector and not just the one whose own
 *                      limit happens to be narrowest.
 *
 *   Max transfer       Unlimited at this interface: disk_read/disk_write
 *                      split requests into DISK_XFER_MAX (128) sector pieces
 *                      and loop. Callers do not chunk. The figure is not
 *                      arbitrary - it is AHCI's 64 KB bounce buffer, and it
 *                      is also inside ATA's 8-bit sector count, so one
 *                      constant satisfies both.
 *
 *   Alignment          None. A buffer at any address works. This is the one
 *                      promise that costs something: AHCI DMAs through its
 *                      own physically contiguous bounce buffer and memcpys to
 *                      the caller, precisely so a caller never has to know
 *                      whether its buffer is contiguous in physical memory.
 *                      NT exposes the opposite choice and makes the caller
 *                      conform - STORAGE_ADAPTER_DESCRIPTOR carries
 *                      AlignmentMask, MaximumTransferLength and
 *                      MaximumPhysicalPages for the caller to query
 *                      (ntddstor.h:645). That is the better design once there
 *                      are enough backends for the weakest one to be a real
 *                      cost; it is the wrong trade at three.
 *
 *   Buffers            Kernel virtual addresses, no DMA properties required
 *                      (see Alignment). A user pointer is never passed here:
 *                      the syscall layer copies through the kernel first.
 *
 *   Synchronous        Every call completes, or fails, before it returns.
 *                      There is no queue, no completion callback and no
 *                      in-flight state, so a caller may reuse its buffer
 *                      immediately. Introducing async means a new entry
 *                      point, not a changed meaning for these.
 *
 *   Ordering           A write that returned DISK_OK is readable by the next
 *                      read. There is no write cache in this layer, but the
 *                      DEVICE may have one, so a returned write is not by
 *                      itself durable across power loss.
 *
 *   Durability         disk_flush() is how a caller asks for it, and it is a
 *                      separate operation on purpose. It used to be absent,
 *                      and the result was that ata_write issued FLUSH CACHE
 *                      after every transfer while AHCI and USB issued nothing
 *                      - so whether a write survived a power cut depended on
 *                      which cable the disk was on. Write, then flush, then
 *                      treat it as committed; a backend that cannot flush
 *                      returns an error rather than pretending.
 *
 *   Error codes        The disk_err enum below, never a bare -1. Distinct
 *                      causes stay distinct: BOUNDS (outside the device) is
 *                      not PARAMS (a nonsense request) is not NO_DEVICE (no
 *                      such disk) is not TIMEOUT (hardware silent) is not
 *                      FAULT (hardware refused). Callers may branch on them.
 *
 *   Lifetime           A registration lasts for the boot. Ids and names are
 *                      stable from disk_register() until shutdown, and
 *                      `const struct disk *` handed out by disk_get() and
 *                      friends stays valid for the same span.
 *
 *                      There is deliberately NO disk_unregister(): removal is
 *                      not implemented, so pulling a USB disk leaves a
 *                      registered entry whose transfers fail with TIMEOUT or
 *                      NO_DEVICE. Stated rather than discovered, because a
 *                      caching layer written against this must not assume
 *                      a device it holds an id for is still physically there.
 *                      Adding hotplug means adding removal notification
 *                      here, and every holder of an id becomes a holder of a
 *                      reference - the same problem IPC endpoints already
 *                      solved by counting (security §7).
 * ==================================================================== */

#ifndef DISK_H
#define DISK_H

#include <stdint.h>

/* Sector size, in bytes. Fixed for every medium - see the contract above. */
#define DISK_SECTOR_SIZE 512u

#define DISK_MAX        16
#define DISK_NAME_LEN   16

/* which driver communicates with this disk */
enum disk_driver {
    DISK_DRV_ATA = 0,    /* legacy PIO ATA  */
    DISK_DRV_AHCI,       /* AHCI SATA       */
    DISK_DRV_NVME,       /* (future)        */
    DISK_DRV_USB         /* USB mass storage (future) */
};

/* the kind of medium (drives the name prefix) */
enum disk_media {
    DISK_MEDIA_HDD = 0,  /* rotating disk      -> HDD  */
    DISK_MEDIA_SSD,      /* solid-state        -> SSD  */
    DISK_MEDIA_NVME,     /* nvme               -> NVME */
    DISK_MEDIA_CDROM,    /* optical            -> CDROM*/
    DISK_MEDIA_FDD,      /* floppy             -> FDD  */
    DISK_MEDIA_GENERIC   /* unknown mass store -> USB  */
};

/* how it's attached (USB-attached devices get an EXT- prefix) */
enum disk_attach {
    DISK_ATTACH_INTERNAL = 0,
    DISK_ATTACH_USB              /* external / USB-attached -> EXT- prefix */
};

/* disk operation result codes. 0 = success; negative = error. The drivers
   return these so failures are diagnosable (not just a generic -1). */
enum disk_err {
    DISK_OK            =  0,    /* success */
    DISK_ERR_GENERIC   = -1,    /* unspecified failure */
    DISK_ERR_NO_DEVICE = -2,    /* no such disk / not present */
    DISK_ERR_TIMEOUT   = -3,    /* hardware did not respond in time */
    DISK_ERR_NOT_READY = -4,    /* device busy / not ready */
    DISK_ERR_FAULT     = -5,    /* device reported an error (ERR/DF/TFES) */
    DISK_ERR_BOUNDS    = -6,    /* LBA/count outside the device */
    DISK_ERR_PARAMS    = -7,    /* bad arguments (null buffer, zero count) */
    DISK_ERR_DENIED    = -8     /* write refused: not this system's disk (disk_restrict_writes) */
};

struct disk {
    uint8_t  id;                      /* numeric id (shown as hex) */
    char     name[DISK_NAME_LEN];     /* assigned: HDD0, EXT-CDROM0, ... */
    enum disk_driver driver;
    enum disk_media  media;
    enum disk_attach attach;
    uint8_t  unit;                    /* driver-local index (ata drive / ahci port) */
    uint64_t sectors;                 /* capacity in 512-byte sectors */
    char     model[44];
};

/* called by drivers at boot to register a discovered disk. returns the new
   disk's id, or -1 if the table is full. */
int disk_register(enum disk_driver driver, uint8_t unit,
                  enum disk_media media, enum disk_attach attach,
                  const char *model, uint64_t sectors);

unsigned        disk_count(void);
const struct disk *disk_get(unsigned i);            /* by table index */
const struct disk *disk_find_by_id(uint8_t id);     /* by hex id */
const struct disk *disk_find_by_name(const char *name);

/* ---- the storage lock (1.9e3) ----------------------------------------------
 * One lock for the disks, their drivers and CXFS above them: a controller's
 * registers and buffers, CXFS's block buffers and its `vol`, and a file
 * syscall's look-then-change all count on being the only one inside. Every
 * disk_read, disk_write and disk_flush takes it, every public CXFS call
 * takes it, and the file syscalls hold it across the whole call. A
 * recursive lock held by a thread, that sleeps (sync/rmutex.h, 2.8a′4b):
 * those calls call each other, and a driver under it may block for its
 * device's interrupt (ATA DMA), letting other threads run on its CPU;
 * one that finds it taken blocks in line. Interrupts stay off while it is
 * held, as when it spun. Outermost in the lock order (LR_STORAGE), and so
 * never taken with a spinlock held: a CXFS read copies into user memory,
 * whose fault takes the address space's lock, and a close goes through
 * the handle table; neither is held across a disk transfer.
 * Held across a device's wait, never across one for another thread:
 * SYS_FILE_LOCK's wait gives it back first.
 * One per volume and one per controller wait for the VFS (Phase 3).
 * storage_break is the crash path's: the record goes to disk whatever the
 * lock's state. */
void storage_lock(void);
void storage_unlock(void);
int  storage_held(void);     /* by the current thread */
uint32_t storage_waits(void); /* takes that found it held and blocked in line */
void storage_break(void);
int  storage_may_block(void);  /* a driver may block for its device now (rmutex.h) */

/* The storage lock for the rest of the enclosing block, given back on every
   way out of it (clang's cleanup attribute), so no early return can leave it
   held. */
static inline void storage_scope_end(int *unused) { (void)unused; storage_unlock(); }
#define STORAGE_LOCKED() \
    __attribute__((cleanup(storage_scope_end), unused)) int storage_scope_ = (storage_lock(), 0)

/* unified block I/O - dispatches to the owning driver. returns a disk_err
   code (DISK_OK on success, negative DISK_ERR_* on failure). */
int disk_read (uint8_t id, uint64_t lba, uint32_t count, void *buf);
int disk_write(uint8_t id, uint64_t lba, uint32_t count, const void *buf);

/* Commit everything already written to `id` to stable media. Returns DISK_OK
   when the device confirmed it, or an error - never a quiet success from a
   backend that cannot flush, because a caller that believes a lie here loses
   data it was told was safe. See the Durability note above. */
int disk_flush(uint8_t id);

/* ---- which disks may be written ---------------------------------------------
 * A machine CXOS boots on may have disks of its own, and with automatic
 * install off (CXK_AUTO_INSTALL, config.h) the kernel writes to none of them.
 * After disk_restrict_writes(home), disk_write to any disk but `home` returns
 * DISK_ERR_DENIED without reaching the driver; home < 0 refuses every write.
 * Checked here, under every caller, so a filesystem, the crash log or a later
 * driver cannot reach another disk by forgetting to ask. Reads are not
 * restricted. Until it is called, every disk may be written.
 *
 * One way: a later call replaces `home`, but nothing lifts the restriction -
 * DISK_WRITES_ANY, like any id that is not a registered disk, is taken as -1
 * and refuses everything. A mistake here closes the disks rather than opening
 * them. */
#define DISK_WRITES_ANY (-2)
void disk_restrict_writes(int home);

/* The disk writes are restricted to, -1 if every write is refused, or
   DISK_WRITES_ANY if they are not restricted. */
int disk_write_home(void);

/* For a panic about to write to `id` (diag/crashlog.h): put the disk back in
   a state that takes a new command, if the panic may have interrupted one.
   Returns 1 if a reset was needed and done, 0 if none was needed, or a
   disk_err code. Only USB is handled; an ATA or AHCI command a panic
   interrupted is not recovered from yet, and returns 0 here. */
int disk_panic_reset(uint8_t id);

/* For the crash-log test only (`cxk verify-crashlog`): leave a transfer to
   `id` half done, as a panic in the middle of one would. DISK_OK if one was
   left; DISK_ERR_NO_DEVICE where there is nothing to interrupt (not USB). */
int disk_test_interrupt(uint8_t id);

/* human-readable text for a disk_err code (e.g. "timeout", "not ready"). */
const char *disk_err_str(int err);

/* human-readable capacity (e.g. "16 MB", "476 GB") into buf */
void disk_capacity_str(uint64_t sectors, char *buf, int cap);

/* driver name string for display ("ATA", "AHCI", ...) */
const char *disk_driver_name(enum disk_driver d);

#endif