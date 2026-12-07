// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/cpu/vcache.c */
/* Aurora Tejeda / CATX Systems */
/* The verified-image cache. Why a hit can be believed: vcache.h. */

#include "vcache.h"
#include "disk.h"

struct vc_entry {
    int      used;
    uint32_t id;
    uint64_t size;
    int      nspans;
    struct cxfs_span spans[CXFS_MAX_EXTENTS];
};

/* All of it under the storage lock (recursive), which write_locked holds
   when it calls vcache_disk_written. */
static struct vc_entry entries[VCACHE_ENTRIES];
static uint32_t next_slot;
static uint64_t writes;          /* disk writes so far: the generation */
static uint32_t hits;

uint64_t vcache_begin(void) {
    storage_lock();
    uint64_t g = writes;
    storage_unlock();
    return g;
}

static int same_spans(const struct vc_entry *v, const struct cxfs_span *s, int n) {
    if (v->nspans != n) return 0;
    for (int i = 0; i < n; i++)
        if (v->spans[i].disk != s[i].disk || v->spans[i].lba != s[i].lba ||
            v->spans[i].count != s[i].count) return 0;
    return 1;
}

int vcache_known(uint64_t gen, uint32_t id, const struct cxfs_entry *e) {
    struct cxfs_span s[CXFS_MAX_EXTENTS];
    int n = cxfs_entry_spans(id, e, s);
    if (n < 0) return 0;
    int known = 0;
    storage_lock();
    if (writes == gen) {
        for (int i = 0; i < VCACHE_ENTRIES; i++) {
            const struct vc_entry *v = &entries[i];
            if (v->used && v->id == id && v->size == e->size && same_spans(v, s, n)) {
                known = 1;
                hits++;
                break;
            }
        }
    }
    storage_unlock();
    return known;
}

void vcache_remember(uint64_t gen, uint32_t id, const struct cxfs_entry *e) {
    struct cxfs_span s[CXFS_MAX_EXTENTS];
    int n = cxfs_entry_spans(id, e, s);
    if (n < 0) return;
    storage_lock();
    if (writes == gen) {
        /* one entry an id: a stale one for it goes */
        struct vc_entry *slot = 0;
        for (int i = 0; i < VCACHE_ENTRIES; i++)
            if (entries[i].used && entries[i].id == id) { slot = &entries[i]; break; }
        if (!slot) {
            slot = &entries[next_slot];
            next_slot = (next_slot + 1) % VCACHE_ENTRIES;
        }
        slot->used = 1;
        slot->id = id;
        slot->size = e->size;
        slot->nspans = n;
        for (int i = 0; i < n; i++) slot->spans[i] = s[i];
    }
    storage_unlock();
}

void vcache_disk_written(uint8_t disk, uint64_t lba, uint64_t count) {
    storage_lock();
    writes++;
    for (int i = 0; i < VCACHE_ENTRIES; i++) {
        struct vc_entry *v = &entries[i];
        if (!v->used) continue;
        for (int k = 0; k < v->nspans; k++) {
            const struct cxfs_span *sp = &v->spans[k];
            if (sp->disk == disk && lba < sp->lba + sp->count && sp->lba < lba + count) {
                v->used = 0;
                break;
            }
        }
    }
    storage_unlock();
}

uint32_t vcache_count(void) {
    storage_lock();
    uint32_t n = 0;
    for (int i = 0; i < VCACHE_ENTRIES; i++) n += entries[i].used ? 1u : 0u;
    storage_unlock();
    return n;
}

uint32_t vcache_hits(void) {
    storage_lock();
    uint32_t n = hits;
    storage_unlock();
    return n;
}

void vcache_forget_all(void) {
    storage_lock();
    for (int i = 0; i < VCACHE_ENTRIES; i++) entries[i].used = 0;
    next_slot = 0;
    storage_unlock();
}
