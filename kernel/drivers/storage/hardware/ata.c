// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /CXLite/kernel/drivers/ata.c */
/* Aurora Tejeda */
/* ATA driver - primary + secondary channels, 28-bit LBA, 512-byte sectors, by
 * bus-master DMA where the channel and drive allow it, else programmed I/O.
 *
 * Drive numbering:
 *   0 = primary master    (ports 0x1F0, drive byte 0xE0)
 *   1 = primary slave     (ports 0x1F0, drive byte 0xF0)
 *   2 = secondary master  (ports 0x170, drive byte 0xE0)
 *   3 = secondary slave   (ports 0x170, drive byte 0xF0)
 *
 * SATA controllers in IDE/legacy mode map their ports across both channels,
 * so a drive on "SATA4" may land on the secondary channel - hence we probe
 * both. (AHCI mode would hide drives from these legacy ports entirely.)
 */

#include "ata.h"
#include "timer.h"
#include "disk.h"
#include "drivers/devtree.h"
#include "logging.h"
#include "drivers/iowin.h"
#include "pci.h"
#include "arch/paging.h"
#include "string.h"
#include "memman/dma.h"
#include "cpu/sched.h"
#include "arch/irq.h"

/* each channel's eight command-block registers, at the legacy ports. A PCI IDE
   controller in native mode names its own in its BARs; only these windows
   would change. (The device-control ports, 0x3F6 and 0x376, are not used.) */
static struct iowin chan[2] = { IOWIN_PORTS(0x1F0, 8), IOWIN_PORTS(0x170, 8) };

/* register offsets within a channel's window */
#define REG_DATA       0       /* read/write data (16-bit) */
#define REG_ERROR      1
#define REG_SECCOUNT   2
#define REG_LBA_LO     3
#define REG_LBA_MID    4
#define REG_LBA_HI     5
#define REG_DRIVE      6       /* drive/head select */
#define REG_STATUS     7       /* read: status / write: command */
#define REG_COMMAND    7

/* status register bits */
#define ATA_SR_BSY      0x80
#define ATA_SR_DRDY     0x40
#define ATA_SR_DRQ      0x08
#define ATA_SR_ERR      0x01

/* commands */
#define ATA_CMD_READ     0x20
#define ATA_CMD_WRITE    0x30
#define ATA_CMD_FLUSH    0xE7
#define ATA_CMD_IDENTIFY 0xEC

#define ATA_DRIVE_COUNT 4

static int      drive_present[ATA_DRIVE_COUNT] = { 0, 0, 0, 0 };
static char     drive_model[ATA_DRIVE_COUNT][41];
static uint32_t drive_sectors[ATA_DRIVE_COUNT] = { 0, 0, 0, 0 };
static uint8_t  drive_ssd[ATA_DRIVE_COUNT] = { 0, 0, 0, 0 };  /* 1 = solid-state */
static uint8_t  drive_dma[ATA_DRIVE_COUNT] = { 0, 0, 0, 0 };  /* 1 = a DMA mode selected by the firmware */
static uint8_t  drive_dma_off[ATA_DRIVE_COUNT];                 /* 1 = a DMA transfer failed: PIO from then on */
static uint16_t drive_id63[ATA_DRIVE_COUNT], drive_id88[ATA_DRIVE_COUNT];   /* for the log */

/* the channel a drive is on (0,1 -> primary; 2,3 -> secondary) */
static struct iowin *drive_chan(uint8_t drive) {
    return &chan[drive < 2 ? 0 : 1];
}
/* is this drive the slave on its channel? (odd numbers) */
static int drive_is_slave(uint8_t drive) {
    return drive & 1;
}

/* fallback spin bound retained as a safety net for the timer-off spin path */
#define ATA_TIMEOUT 1000000
/* wall-clock budget for ATA waits (ms). Generous for slow real drives. */
#define ATA_TIMEOUT_MS 3000

/* wait while BSY is set. returns DISK_OK when cleared, DISK_ERR_NO_DEVICE on a
   floating bus (0xFF), DISK_ERR_TIMEOUT if it never clears in time. */
static int ata_wait_busy(struct iowin *ch) {
    struct timeout to;
    timer_timeout_start(&to, ATA_TIMEOUT_MS);
    for (;;) {
        uint8_t s = iowin_read8(ch, REG_STATUS);
        if (s == 0xFF) return DISK_ERR_NO_DEVICE;   /* floating bus: no drive */
        if (!(s & ATA_SR_BSY)) return DISK_OK;
        if (timer_timeout_expired(&to)) return DISK_ERR_TIMEOUT;
    }
}

/* wait for DRQ. returns DISK_OK when ready, DISK_ERR_NO_DEVICE on floating bus,
   DISK_ERR_FAULT if the device sets ERR, DISK_ERR_TIMEOUT on timeout. */
static int ata_wait_drq(struct iowin *ch) {
    struct timeout to;
    timer_timeout_start(&to, ATA_TIMEOUT_MS);
    for (;;) {
        uint8_t s = iowin_read8(ch, REG_STATUS);
        if (s == 0xFF) return DISK_ERR_NO_DEVICE;
        if (s & ATA_SR_ERR) return DISK_ERR_FAULT;
        if (!(s & ATA_SR_BSY) && (s & ATA_SR_DRQ)) return DISK_OK;
        if (timer_timeout_expired(&to)) return DISK_ERR_TIMEOUT;
    }
}

/* select drive on its channel and set high LBA bits.
   0xE0 = LBA + master, 0xF0 = LBA + slave. */
static void ata_select(uint8_t drive, uint32_t lba) {
    struct iowin *ch = drive_chan(drive);
    uint8_t d = (drive_is_slave(drive) ? 0xF0 : 0xE0) | ((lba >> 24) & 0x0F);
    iowin_write8(ch, REG_DRIVE, d);
}

/* probe a single drive position; fills the info tables. */
static void ata_probe(uint8_t drive) {
    struct iowin *ch = drive_chan(drive);

    ata_select(drive, 0);
    for (int i = 0; i < 4; i++) iowin_read8(ch, REG_STATUS);   /* small delay */

    iowin_write8(ch, REG_SECCOUNT, 0);
    iowin_write8(ch, REG_LBA_LO, 0);
    iowin_write8(ch, REG_LBA_MID, 0);
    iowin_write8(ch, REG_LBA_HI, 0);
    iowin_write8(ch, REG_COMMAND, ATA_CMD_IDENTIFY);

    uint8_t status = iowin_read8(ch, REG_STATUS);
    if (status == 0 || status == 0xFF) { drive_present[drive] = 0; return; }

    if (ata_wait_busy(ch) != 0) { drive_present[drive] = 0; return; }

    /* ATA disks keep LBA_MID/HI at 0; nonzero = ATAPI/other signature */
    if (iowin_read8(ch, REG_LBA_MID) != 0 || iowin_read8(ch, REG_LBA_HI) != 0) {
        drive_present[drive] = 0;
        return;
    }

    if (ata_wait_drq(ch) == 0) {
        uint16_t id[256];
        for (int i = 0; i < 256; i++) id[i] = iowin_read16(ch, REG_DATA);

        for (int i = 0; i < 20; i++) {
            uint16_t w = id[27 + i];
            drive_model[drive][i * 2]     = (char)(w >> 8);
            drive_model[drive][i * 2 + 1] = (char)(w & 0xFF);
        }
        drive_model[drive][40] = '\0';
        for (int i = 39; i >= 0 && drive_model[drive][i] == ' '; i--)
            drive_model[drive][i] = '\0';

        drive_sectors[drive] = (uint32_t)id[60] | ((uint32_t)id[61] << 16);
        /* word 217 = nominal media rotation rate; 0x0001 = non-rotating (SSD) */
        drive_ssd[drive] = (id[217] == 0x0001) ? 1 : 0;
        /* DMA: supported (word 49 bit 8), and a mode already selected, the
           high byte of word 63 (multiword) or of word 88 (Ultra DMA, valid
           when word 53 bit 2 says so). The selection is the firmware's,
           which also set the controller's timings to match; choosing a mode
           here would need the chipset's own timing registers too. */
        drive_dma[drive] = (id[49] & 0x0100) &&
                           ((id[63] >> 8) != 0 || ((id[53] & 0x0004) && (id[88] >> 8) != 0));
        drive_id63[drive] = id[63];
        drive_id88[drive] = id[88];
        drive_present[drive] = 1;
    } else {
        drive_present[drive] = 0;
    }
}

/* The legacy channels at their fixed ports, the platform node "pc-ata"
   (devtree.c): always probed, so always bound, whether or not a drive
   answers. */
static int ata_bind(struct dev_node *n) {
    (void)n;
    for (uint8_t drive = 0; drive < ATA_DRIVE_COUNT; drive++)
        ata_probe(drive);

    /* Bridge probe results into the unified disk registry. Without this, drives
       are detected (drive_present[]) but never become disk_count()-visible
       entries, so the filesystem layer can't find them. Register each present
       drive as an internal ATA disk; media = SSD or HDD per the IDENTIFY hint. */
    for (uint8_t drive = 0; drive < ATA_DRIVE_COUNT; drive++) {
        if (!drive_present[drive]) continue;
        enum disk_media media = drive_ssd[drive] ? DISK_MEDIA_SSD : DISK_MEDIA_HDD;
        /* A full registry (DISK_MAX) refuses, and a drive that was probed but
           not registered is invisible to every layer above - so say so, rather
           than leaving the boot log's disk count to be noticed as one short. */
        if (disk_register(DISK_DRV_ATA, drive, media, DISK_ATTACH_INTERNAL,
                          drive_model[drive], (uint64_t)drive_sectors[drive]) < 0)
            klog_u32("ATA", SEV_WARN, "disk registry full, drive not registered: ",
                     (uint32_t)drive, LOG_COLOR_VALUE, "");
        if (drive_dma[drive])
            klog_u32("ATA", SEV_INFO, "a DMA mode is selected on drive ", (uint32_t)drive, LOG_COLOR_VALUE, "");
        else
            klog_u32("ATA", SEV_INFO, "no DMA mode selected, PIO; IDENTIFY words 63 and 88: ",
                     ((uint32_t)drive_id63[drive] << 16) | drive_id88[drive], LOG_COLOR_VALUE, "");
    }
    return 1;
}

/* Order 0: the internal drives take the lowest disk indices, the legacy
   channels first (kmain.c). */
static const struct dev_match ata_ids[] = {
    { DEVBUS_PLATFORM, DM_NAME, { 0, 0, 0, 0, 0 }, "pc-ata" },
};
static const struct driver ata_driver = {
    "ata", DG_STORAGE, 0, 1, ata_ids, ata_bind, 0,
};
DRIVER_DECLARE(ata_driver);

int ata_present(uint8_t drive) {
    if (drive >= ATA_DRIVE_COUNT) return 0;
    return drive_present[drive];
}

const char *ata_model(uint8_t drive) {
    if (drive >= ATA_DRIVE_COUNT || !drive_present[drive]) return "";
    return drive_model[drive];
}

int ata_is_ssd(uint8_t drive) {
    if (drive >= ATA_DRIVE_COUNT || !drive_present[drive]) return 0;
    return drive_ssd[drive];
}

uint32_t ata_sectors(uint8_t drive) {
    if (drive >= ATA_DRIVE_COUNT) return 0;
    return drive_sectors[drive];
}

/* ---- bus-master DMA (roadmap 2.8a′4b) ----
 *
 * The bus-master IDE interface (SFF-8038i; Haiku's ata_adapter.cpp
 * prepare_dma, start_dma, finish_dma): per channel a command byte (start,
 * direction), a status byte (active, error, interrupt; the last two cleared
 * by writing 1) and the physical address of a table of region descriptors.
 * One transfer: the table and direction set, the drive given READ DMA or
 * WRITE DMA, the engine started; done when the channel raises its interrupt
 * bit or goes inactive with the drive no longer busy; then the engine is
 * stopped and both statuses read.
 *
 * It is waited for by the channel's interrupt (IRQ 14 or 15 in compatibility
 * mode; Haiku's ata_adapter.cpp inthand): the thread blocks, its CPU free
 * for others, and the handler wakes it. That needs the storage lock to be
 * one that sleeps (sync/rmutex.h): it is held across the wait. Where no
 * block can switch away (before the scheduler, the crash path, a caller
 * without the lock) it polls, as the PIO path does.
 *
 * The data goes through a 64 KB bounce buffer per channel, below 4 GB and
 * physically contiguous, as AHCI's does: a caller's buffer is virtually
 * contiguous only, and disk.c never asks for more than 128 sectors. */

#define REG_BM_CMD      0
#define REG_BM_STATUS   2
#define REG_BM_PRDT     4
#define BM_CMD_START    0x01
#define BM_CMD_TO_MEM   0x08     /* the controller writes memory: a disk read */
#define BM_ST_ACTIVE    0x01
#define BM_ST_ERROR     0x02
#define BM_ST_IRQ       0x04

#define ATA_CMD_READ_DMA  0xC8
#define ATA_CMD_WRITE_DMA 0xCA

#define ATA_BOUNCE_BYTES 0x10000u                       /* 128 sectors */
#define ATA_PRD_MAX      4                              /* 64 KB spans two 64 KB pieces at most */
#define ATA_DMA_PAGES    (1u + 2u * (ATA_BOUNCE_BYTES / 4096u))   /* the tables, then two buffers */

static struct iowin bm_win[2];
static int          bm_ok[2];          /* the channel has bus-master ports */
static unsigned     bm_taken;          /* PCI IDE functions taken: one at most */
static struct ata_prd *prdt[2];
static uint32_t     prdt_phys[2];
static uint8_t     *bounce[2];
static uint32_t     bounce_phys[2];

unsigned ata_prd_build(uint32_t phys, uint32_t bytes, struct ata_prd *out, unsigned max) {
    unsigned n = 0;
    while (bytes > 0) {
        if (n == max) return 0;
        uint32_t room = 0x10000u - (phys & 0xFFFFu);
        uint32_t take = bytes < room ? bytes : room;
        out[n].addr  = phys;
        out[n].bytes = (uint16_t)take;      /* 64 KB is written as 0 */
        out[n].flags = 0;
        phys += take;
        bytes -= take;
        n++;
    }
    if (n > 0) out[n - 1].flags = ATA_PRD_EOT;
    return n;
}

/* The interrupt wait, per channel: the thread blocked on its transfer (-1
   none), whether the interrupt came during it, and whether the channel's
   line is routed to ata_irq. Counted: transfers ended by the interrupt's
   wake, ended asleep without it (a timer's wake: the interrupt lost), and
   waited by polling. */
static volatile int32_t  irq_waiter[2] = { -1, -1 };
static volatile uint32_t irq_seen[2];
static int               irq_on[2];
static unsigned          dma_woken, dma_late, dma_polled;

void ata_dma_waits(unsigned *woken, unsigned *late, unsigned *polled) {
    *woken = dma_woken; *late = dma_late; *polled = dma_polled;
}

/* The channel raised its interrupt: the drive's, through the bus-master
   status. Reading the drive's status acknowledges it whoever asked, a PIO
   command included: an edge-triggered line left asserted gives no next
   edge. The status bits themselves are ata_dma's to read and clear. */
static void ata_irq(unsigned c) {
    uint8_t s = iowin_read8(&bm_win[c], REG_BM_STATUS);
    (void)iowin_read8(&chan[c], REG_STATUS);
    if (!(s & BM_ST_IRQ)) return;
    __atomic_store_n(&irq_seen[c], 1u, __ATOMIC_RELEASE);
    int32_t t = __atomic_load_n(&irq_waiter[c], __ATOMIC_ACQUIRE);
    if (t >= 0) thread_unblock(t);
}
static void ata_irq14(struct registers *r) { (void)r; ata_irq(0); }
static void ata_irq15(struct registers *r) { (void)r; ata_irq(1); }

int ata_dma_used(uint8_t drive) {
    if (drive >= ATA_DRIVE_COUNT || !drive_present[drive]) return 0;
    return drive_dma[drive] && !drive_dma_off[drive] && bm_ok[drive < 2 ? 0 : 1];
}

unsigned ata_bm_count(void) { return bm_taken; }

int ata_dma_mode_selected(uint8_t drive) {
    return drive < ATA_DRIVE_COUNT && drive_present[drive] && drive_dma[drive];
}

/* One transfer of `count` sectors by DMA, the data already in (a write) or
   left in (a read) the channel's bounce buffer. */
static int ata_dma(uint8_t drive, uint32_t lba, uint8_t count, int to_mem) {
    unsigned c = drive < 2 ? 0 : 1;
    struct iowin *ch = drive_chan(drive);
    struct iowin *bm = &bm_win[c];
    uint32_t bytes = (uint32_t)count * ATA_SECTOR_SIZE;
    if (!ata_prd_build(bounce_phys[c], bytes, prdt[c], ATA_PRD_MAX)) return DISK_ERR_PARAMS;

    int r = ata_wait_busy(ch);
    if (r != DISK_OK) return r;
    /* Asleep for the interrupt where a block can switch away; named the
       waiter before the start, so an interrupt at once finds it. */
    int sleep = irq_on[c] && storage_may_block();
    int me = thread_current_id();
    if (sleep) {
        __atomic_store_n(&irq_seen[c], 0u, __ATOMIC_RELAXED);
        __atomic_store_n(&irq_waiter[c], me, __ATOMIC_RELEASE);
    }
    iowin_write32(bm, REG_BM_PRDT, prdt_phys[c]);
    iowin_write8(bm, REG_BM_STATUS, iowin_read8(bm, REG_BM_STATUS) | BM_ST_ERROR | BM_ST_IRQ);
    uint8_t dir = to_mem ? BM_CMD_TO_MEM : 0;
    iowin_write8(bm, REG_BM_CMD, dir);

    ata_select(drive, lba);
    iowin_write8(ch, REG_SECCOUNT, count);
    iowin_write8(ch, REG_LBA_LO,  (uint8_t)(lba & 0xFF));
    iowin_write8(ch, REG_LBA_MID, (uint8_t)((lba >> 8) & 0xFF));
    iowin_write8(ch, REG_LBA_HI,  (uint8_t)((lba >> 16) & 0xFF));
    iowin_write8(ch, REG_COMMAND, to_mem ? ATA_CMD_READ_DMA : ATA_CMD_WRITE_DMA);
    iowin_write8(bm, REG_BM_CMD, dir | BM_CMD_START);

    struct timeout to;
    timer_timeout_start(&to, ATA_TIMEOUT_MS);
    uint64_t deadline = timer_now_ns() + (uint64_t)ATA_TIMEOUT_MS * TIMER_NS_PER_TICK;
    int timed_out = 0;
    for (;;) {
        uint8_t s = iowin_read8(bm, REG_BM_STATUS);
        if (s & (BM_ST_IRQ | BM_ST_ERROR)) break;
        if (!(s & BM_ST_ACTIVE) && !(iowin_read8(ch, REG_STATUS) & ATA_SR_BSY)) break;
        if (timer_timeout_expired(&to)) { timed_out = 1; break; }
        if (sleep) {
            /* Not cut short by a kill: the engine writes this memory until
               it is stopped. An interrupt between the look above and the
               block found the thread still running; it wakes itself. */
            thread_block_prepare_hard(deadline);
            if (__atomic_load_n(&irq_seen[c], __ATOMIC_ACQUIRE)) thread_unblock(me);
            thread_block_finish();
        }
    }
    if (sleep) {
        __atomic_store_n(&irq_waiter[c], -1, __ATOMIC_RELEASE);
        /* Woken by the interrupt only if before the timer: a handler that
           noted it and woke nobody leaves the timer to end the wait. */
        if (__atomic_load_n(&irq_seen[c], __ATOMIC_ACQUIRE) && timer_now_ns() < deadline) dma_woken++;
        else dma_late++;
    } else {
        dma_polled++;
    }
    iowin_write8(bm, REG_BM_CMD, dir);                        /* stop */
    uint8_t bms = iowin_read8(bm, REG_BM_STATUS);
    iowin_write8(bm, REG_BM_STATUS, bms | BM_ST_ERROR | BM_ST_IRQ);
    r = ata_wait_busy(ch);                                    /* reading status acknowledges */
    if (timed_out) return DISK_ERR_TIMEOUT;
    if (r != DISK_OK) return r;
    uint8_t st = iowin_read8(ch, REG_STATUS);
    if ((bms & BM_ST_ERROR) || (st & ATA_SR_ERR)) return DISK_ERR_FAULT;
    return DISK_OK;
}

/* A drive whose DMA failed goes back to PIO for good, and says so once: the
   request is retried by PIO, so the caller sees the data either way. */
static unsigned dma_failures;
unsigned ata_dma_failures(void) { return dma_failures; }

static void dma_failed(uint8_t drive, int rc) {
    drive_dma_off[drive] = 1;
    dma_failures++;
    klog_u32("ATA", SEV_WARN, "DMA failed, back to PIO on drive ", (uint32_t)drive, LOG_COLOR_VALUE, "");
    (void)rc;
}

static int ata_write_pio(uint8_t drive, uint32_t lba, uint8_t count, const void *buffer);

int ata_read(uint8_t drive, uint32_t lba, uint8_t count, void *buffer) {
    if (drive >= ATA_DRIVE_COUNT || count == 0 || !buffer) return DISK_ERR_PARAMS;
    if (!drive_present[drive]) return DISK_ERR_NO_DEVICE;
    if (ata_dma_used(drive) && (uint32_t)count * ATA_SECTOR_SIZE <= ATA_BOUNCE_BYTES) {
        int r = ata_dma(drive, lba, count, 1);
        if (r == DISK_OK) {
            memcpy(buffer, bounce[drive < 2 ? 0 : 1], (size_t)count * ATA_SECTOR_SIZE);
            return DISK_OK;
        }
        dma_failed(drive, r);
    }
    return ata_read_pio(drive, lba, count, buffer);
}

int ata_write(uint8_t drive, uint32_t lba, uint8_t count, const void *buffer) {
    if (drive >= ATA_DRIVE_COUNT || count == 0 || !buffer) return DISK_ERR_PARAMS;
    if (!drive_present[drive]) return DISK_ERR_NO_DEVICE;
    if (ata_dma_used(drive) && (uint32_t)count * ATA_SECTOR_SIZE <= ATA_BOUNCE_BYTES) {
        memcpy(bounce[drive < 2 ? 0 : 1], buffer, (size_t)count * ATA_SECTOR_SIZE);
        int r = ata_dma(drive, lba, count, 0);
        if (r == DISK_OK) {
            /* as the PIO path does: durable before it returns */
            struct iowin *ch = drive_chan(drive);
            iowin_write8(ch, REG_COMMAND, ATA_CMD_FLUSH);
            return ata_wait_busy(ch);
        }
        dma_failed(drive, r);
    }
    return ata_write_pio(drive, lba, count, buffer);
}

/* The PCI IDE function: class 1, subclass 1. Its prog-if says per channel
   whether it is in native mode (bits 0 and 2), where its command ports are
   its BARs rather than the legacy ones this driver uses, and whether it can
   master the bus (bit 7). BAR4 is the bus-master block: eight ports a
   channel. A channel in native mode, or a function that cannot master the
   bus, stays PIO. */
static int ide_bm_bind(struct dev_node *n) {
    if (bm_taken) return 0;
    const struct pci_device *dev = n->pci;
    if (!(dev->prog_if & 0x80)) return 0;
    /* raw, not pci_bar_get: its size probe turns the function's decode off
       for a moment, and with it the legacy ports the drives answer on */
    uint32_t bar4 = dev->bar[4];
    if (!(bar4 & 1u) || (bar4 & 0xFFFCu) == 0) return 0;
    uint32_t bm_base = bar4 & 0xFFFCu;
    uint32_t phys = 0;
    uint8_t *mem = dma_alloc(ATA_DMA_PAGES, KVA_ATA_DMA, &phys, "ata");
    if (!mem) return 0;
    /* I/O space and bus master on: the firmware may have left the second off */
    uint32_t cmd = pci_config_read32(dev->bus, dev->slot, dev->func, 0x04);
    pci_config_write32(dev->bus, dev->slot, dev->func, 0x04, cmd | 0x01u | 0x04u);
    for (unsigned c = 0; c < 2; c++) {
        prdt[c]        = (struct ata_prd *)(mem + c * 0x800u);
        prdt_phys[c]   = phys + c * 0x800u;
        bounce[c]      = mem + 0x1000u + c * ATA_BOUNCE_BYTES;
        bounce_phys[c] = phys + 0x1000u + c * ATA_BOUNCE_BYTES;
        int native = (dev->prog_if >> (2 * c)) & 1;
        if (native || iowin_port(&bm_win[c], bm_base + 8u * c, 8) != 0) continue;
        bm_ok[c] = 1;
        /* the handler recorded before the line opens (ps2mouse.c) */
        irq_install_handler(14 + (int)c, c ? ata_irq15 : ata_irq14);
        irq_unmask(14 + (int)c);
        irq_on[c] = 1;
    }
    bm_taken = 1;
    klog_u32("ATA", SEV_INFO, "bus-master DMA channels: ", (uint32_t)(bm_ok[0] + bm_ok[1]), LOG_COLOR_VALUE, "");
    return 1;
}

/* Order 0 with the legacy channels; either may bind first, as a transfer
   asks for DMA only once both have. */
static const struct dev_match ide_bm_ids[] = {
    { DEVBUS_PCI, DM_CLASS | DM_SUB, { 0, 0, 0x01, 0x01, 0 }, 0 },
};
static const struct driver ide_bm_driver = {
    "ide-bm", DG_STORAGE, 0, 1, ide_bm_ids, ide_bm_bind, 0,
};
DRIVER_DECLARE(ide_bm_driver);

int ata_read_pio(uint8_t drive, uint32_t lba, uint8_t count, void *buffer) {
    if (drive >= ATA_DRIVE_COUNT || count == 0 || !buffer) return DISK_ERR_PARAMS;
    if (!drive_present[drive]) return DISK_ERR_NO_DEVICE;
    struct iowin *ch = drive_chan(drive);
    uint16_t *buf = (uint16_t *)buffer;

    int r = ata_wait_busy(ch);
    if (r != DISK_OK) return r;
    ata_select(drive, lba);
    iowin_write8(ch, REG_SECCOUNT, count);
    iowin_write8(ch, REG_LBA_LO,  (uint8_t)(lba & 0xFF));
    iowin_write8(ch, REG_LBA_MID, (uint8_t)((lba >> 8) & 0xFF));
    iowin_write8(ch, REG_LBA_HI,  (uint8_t)((lba >> 16) & 0xFF));
    iowin_write8(ch, REG_COMMAND, ATA_CMD_READ);

    for (int s = 0; s < count; s++) {
        r = ata_wait_drq(ch);
        if (r != DISK_OK) return r;
        for (int i = 0; i < ATA_SECTOR_SIZE / 2; i++)
            *buf++ = iowin_read16(ch, REG_DATA);
    }
    return DISK_OK;
}

static int ata_write_pio(uint8_t drive, uint32_t lba, uint8_t count, const void *buffer) {
    struct iowin *ch = drive_chan(drive);
    const uint16_t *buf = (const uint16_t *)buffer;

    int r = ata_wait_busy(ch);
    if (r != DISK_OK) return r;
    ata_select(drive, lba);
    iowin_write8(ch, REG_SECCOUNT, count);
    iowin_write8(ch, REG_LBA_LO,  (uint8_t)(lba & 0xFF));
    iowin_write8(ch, REG_LBA_MID, (uint8_t)((lba >> 8) & 0xFF));
    iowin_write8(ch, REG_LBA_HI,  (uint8_t)((lba >> 16) & 0xFF));
    iowin_write8(ch, REG_COMMAND, ATA_CMD_WRITE);

    for (int s = 0; s < count; s++) {
        r = ata_wait_drq(ch);
        if (r != DISK_OK) return r;
        for (int i = 0; i < ATA_SECTOR_SIZE / 2; i++)
            iowin_write16(ch, REG_DATA, *buf++);
    }

    iowin_write8(ch, REG_COMMAND, ATA_CMD_FLUSH);
    r = ata_wait_busy(ch);
    if (r != DISK_OK) return r;
    return DISK_OK;
}
/* Tell the drive to commit its write cache to the platter.
 *
 * ata_write already issues FLUSH CACHE after every transfer, so on this
 * backend a caller that got DISK_OK from a write is already durable. This
 * exists anyway, because durability has to be something a caller can ASK for
 * rather than something one driver happens to do - AHCI and USB did not, and a
 * guarantee that depends on which cable the disk is on is not a guarantee.
 * Both NT and XNU plumb flush as its own operation through every layer for the
 * same reason (IRP_MJ_FLUSH_BUFFERS, DKIOCSYNCHRONIZECACHE). */
int ata_flush(uint8_t drive) {
    if (drive >= ATA_DRIVE_COUNT) return DISK_ERR_PARAMS;
    if (!drive_present[drive]) return DISK_ERR_NO_DEVICE;
    struct iowin *ch = drive_chan(drive);

    int r = ata_wait_busy(ch);
    if (r != DISK_OK) return r;
    ata_select(drive, 0);
    iowin_write8(ch, REG_COMMAND, ATA_CMD_FLUSH);
    return ata_wait_busy(ch);
}
