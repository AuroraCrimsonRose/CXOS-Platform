// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/video/bootmode.c */
/* Aurora Tejeda / CATX Systems */
/* The boot mode record on disk, and SYS_BOOT_MODE (see bootmode.h). */

#include "drivers/video/bootmode.h"
#include "drivers/video/bootmoderec.h"
#include "cpu/systable.h"   /* syscall_boot_mode */
#include "boot/cxbi.h"
#include "disk.h"
#include "partition.h"
#include "logging.h"
#include "format.h"
#include "config.h"
#include "cxk_abi.h"
#include "cpu/sched.h"
#include "cpu/proc.h"      /* proc.trust */
#include "cpu/usermode.h"   /* user_ptr_writable, user_copy_out */

static int have_area;
static uint8_t area_disk;
static uint64_t area_lba;
static uint8_t sector[BM_SECTOR];      /* under the storage lock */
static struct cxk_boot_mode rec;       /* as on disk; under the storage lock */
static uint32_t boot_found, boot_w, boot_h;   /* what this boot found (bm_boot) */

/* This boot's mode, as the loader set it: 0 x 0 with no framebuffer. */
static void boot_size(uint32_t *w, uint32_t *h) {
    const struct cxk_boot_info *b = cxbi();
    *w = b->fb_addr ? b->fb_width : 0;
    *h = b->fb_addr ? b->fb_height : 0;
}

/* The BOOTCFG area on the one disk this boot may write, as crashlog.c finds
   its own: on any other disk every write would be refused. */
static void find_area(void) {
#if !CXK_ALLOW_DISK_WRITE
    klog("BOOTMODE", SEV_INFO, "boot mode not stored: this build writes to no disk");
    return;
#endif
    int home = disk_write_home();
    for (unsigned i = 0; i < disk_count(); i++) {
        const struct disk *d = disk_get(i);
        if (!d) continue;
        if (home != DISK_WRITES_ANY && d->id != home) continue;
        struct partition p;
        if (part_find_type(d->id, PART_TYPE_CXBOOTCFG, &p) != 0 || p.sectors < 1) continue;
        have_area = 1;
        area_disk = d->id;
        area_lba = p.start_lba;
        return;
    }
}

/* Storage lock held. */
static int write_rec(void) {
    bm_seal(sector, &rec);
    int r = disk_write(area_disk, area_lba, 1, sector);
    if (r == DISK_OK) r = disk_flush(area_disk);
    return r;
}

static void log_mode(const char *what, uint32_t w, uint32_t h) {
    char line[80];
    size_t n = 0;
    while (*what && n < sizeof line - 24) line[n++] = *what++;
    line[n++] = ' ';
    n += fmt_u32(line + n, w);
    line[n++] = 'x';
    n += fmt_u32(line + n, h);
    line[n] = 0;
    klog("BOOTMODE", SEV_INFO, line);
}

void bootmode_boot(void) {
    uint32_t w, h;
    boot_size(&w, &h);
    /* said every boot, so a log (the rig's, cxk verify-bootmode) shows what
       the loader set and why */
    if (!w) klog("BOOTMODE", SEV_INFO, "no framebuffer this boot");
    else if (cxbi()->flags & CXBI_FLAG_MODE_STORED) log_mode("this boot's mode, as stored:", w, h);
    else log_mode("this boot's mode, the loader's own choice:", w, h);
    find_area();
    if (!have_area) return;
    storage_lock();
    if (disk_read(area_disk, area_lba, 1, sector) != DISK_OK) {
        storage_unlock();
        have_area = 0;
        klog("BOOTMODE", SEV_WARN, "boot mode record unreadable, not used");
        return;
    }
    bm_read(sector, &rec);
    uint32_t tw = rec.width, th = rec.height;
    boot_found = bm_boot(&rec, w, h);
    int r = boot_found == BM_BOOT_SAME ? DISK_OK : write_rec();
    storage_unlock();
    if (boot_found != BM_BOOT_SAME) { boot_w = tw; boot_h = th; }
    if (r != DISK_OK) klog("BOOTMODE", SEV_WARN, "boot mode record not written");
    if (boot_found == BM_BOOT_TRYING)
        log_mode("mode on trial, kept only if kept this boot:", tw, th);
    else if (boot_found == BM_BOOT_NOT_KEPT)
        log_mode("mode never kept, back from", tw, th);
    else if (boot_found == BM_BOOT_NOT_SET)
        log_mode("mode not set by the loader, back from", tw, th);
}

static int offered(uint32_t w, uint32_t h) {
    for (uint32_t i = 0; i < cxbi_mode_count(); i++) {
        const struct cxk_video_mode *m = cxbi_mode(i);
        if (m->width == w && m->height == h) return 1;
    }
    return 0;
}

static int platform_caller(void) {
    struct proc *p = thread_proc(thread_current_id());
    return p && p->trust == PROC_TRUST_PLATFORM;
}

static void info_fill(struct boot_mode_info *bi) {
    for (unsigned i = 0; i < sizeof *bi; i++) ((uint8_t *)bi)[i] = 0;
    boot_size(&bi->width, &bi->height);
    storage_lock();
    if (have_area) {
        bi->flags |= BOOTMODE_F_RECORD;
        bi->state = rec.state;
        bi->stored_width = rec.width;
        bi->stored_height = rec.height;
        bi->kept_width = rec.kept_width;
        bi->kept_height = rec.kept_height;
    }
    storage_unlock();
    if (cxbi()->flags & CXBI_FLAG_MODE_STORED) bi->flags |= BOOTMODE_F_STORED;
    bi->boot = boot_found;
    bi->boot_width = boot_w;
    bi->boot_height = boot_h;
    bi->count = cxbi_mode_count();
    for (uint32_t i = 0; i < bi->count && i < BOOT_MODES_MAX; i++) {
        bi->mode_width[i] = cxbi_mode(i)->width;
        bi->mode_height[i] = cxbi_mode(i)->height;
    }
}

int syscall_boot_mode(uint32_t op, uint32_t width, uint32_t height, uint64_t uinfo) {
    if (op == BOOTMODE_QUERY) {
        if (!user_ptr_writable(uinfo, sizeof(struct boot_mode_info))) return E_BAD_ADDRESS;
        struct boot_mode_info bi;
        info_fill(&bi);
        return user_copy_out(uinfo, &bi, sizeof bi) == 0 ? E_OK : E_BAD_ADDRESS;
    }
    if (op != BOOTMODE_STORE && op != BOOTMODE_KEEP) return E_INVALID_ARGS;
    if (!platform_caller()) {
        klog_u32("GRANT", SEV_WARN, "boot mode DENIED for pid ", (uint32_t)thread_current_pid(),
                 LOG_COLOR_VALUE, " (not platform-signed)");
        return E_ACCESS_DENIED;
    }
    if (op == BOOTMODE_STORE && (width || height) && !offered(width, height)) return E_INVALID_ARGS;
    if (!have_area) return E_NOT_FOUND;
    uint32_t cw, ch;
    boot_size(&cw, &ch);
    storage_lock();
    struct cxk_boot_mode was = rec;
    int rc = E_OK;
    if (op == BOOTMODE_STORE) bm_store(&rec, width, height, cw, ch);
    else if (bm_keep(&rec) != 0) rc = E_INVALID_ARGS;
    if (rc == E_OK && write_rec() != DISK_OK) { rec = was; rc = E_IO; }
    struct cxk_boot_mode now = rec;
    storage_unlock();
    /* what the next boot will do, said (2.8c5c2: `cxk verify-bootmode` sees
       a trial kept by the session's Settings by it) */
    if (rc == E_OK) {
        if (op == BOOTMODE_KEEP) log_mode("the trial's mode kept:", now.width, now.height);
        else if (now.state == CXBM_KEPT) log_mode("mode kept for the next boot:", now.width, now.height);
        else if (now.state == CXBM_TRIAL) log_mode("mode on trial from the next boot:", now.width, now.height);
        else klog("BOOTMODE", SEV_INFO, "the loader chooses the mode from the next boot");
    }
    return rc;
}

int bootmode_save(uint8_t out[16]) {
    if (!have_area) return -1;
    storage_lock();
    int r = disk_read(area_disk, area_lba, 1, sector);   /* as written, not as kept here */
    for (int i = 0; i < 16; i++) out[i] = sector[i];
    storage_unlock();
    return r;
}

int bootmode_restore(const uint8_t in[16]) {
    if (!have_area) return -1;
    storage_lock();
    for (uint32_t i = 0; i < BM_SECTOR; i++) sector[i] = i < 16 ? in[i] : 0;
    bm_read(sector, &rec);
    int r = disk_write(area_disk, area_lba, 1, sector);
    if (r == DISK_OK) r = disk_flush(area_disk);
    storage_unlock();
    return r;
}
