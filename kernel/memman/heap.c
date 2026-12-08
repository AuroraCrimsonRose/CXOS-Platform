// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /CXLite/kernel/memman/heap.c */
/* Aurora Tejeda */
/* Kernel heap - v1 linked-list (free-list) allocator on top of the PMM. */

#include "heap.h"
#include "arch/paging.h"
#include "pmm.h"
#include "memman/ocache.h"   /* OCACHE_WINDOW_BASE: where the heap must stop */
#include "diag/testhook.h"
#include "sync/spinlock.h"

/* Each block (free or allocated) is preceded by this header. The heap is a
   singly-linked list walked in address order via `next`. */
typedef struct block {
    size_t        size;     /* usable bytes in this block (excludes header) */
    int           free;     /* 1 = free, 0 = allocated */
    struct block *next;     /* next block by address (NULL = last) */
} block_t;

#define BLOCK_HEADER_SIZE  (sizeof(block_t))
#define MIN_SPLIT          (BLOCK_HEADER_SIZE + 16)
#define ALIGN8(x)          (((x) + 7) & ~((size_t)7))

/* v5 higher-half heap: the heap lives in KERNEL-VIRTUAL space (high), not
   identity-mapped low memory. We reserve a virtual window and grow it upward,
   mapping fresh PMM frames into it via the (recursive) paging layer. Block
   pointers are VIRTUAL addresses in this window. */
#define HEAP_VIRT_BASE  KVA_HEAP       /* arch/<arch>/paging_defs.h */

/* The list, its counts and the window's next address. Taken by the large
   path only (the size classes have their caches' locks); held across the
   frames' allocation and mapping, which take pagedb's, ranked after it. */
static spinlock_t heap_lock = SPINLOCK_INIT(LR_HEAP);

static block_t *head = 0;
static uint32_t total_bytes = 0;
static uint32_t grown_pages = 0;   /* pages heap_grow has taken: the arena never gives one back */
static uint32_t used_bytes = 0;
static uintptr_t heap_virt_next = HEAP_VIRT_BASE;   /* next free virtual address */

/* ---- size classes ----------------------------------------------------------
   Small requests come from object caches (ocache.h), one per power of two
   from KM_MIN to KM_MAX bytes, not from the list: no header before the data,
   a free checked rather than trusted, and poison between owners. A class's
   objects never straddle a page, so a small allocation is physically
   contiguous, as the list's were. Larger requests still come from the list. */
#define KM_MIN      64u
#define KM_MAX      2048u
#define KM_CLASSES  6
static struct ocache classes[KM_CLASSES];
static const char *const class_names[KM_CLASSES] = {
    "kmalloc-64", "kmalloc-128", "kmalloc-256", "kmalloc-512", "kmalloc-1024", "kmalloc-2048",
};

static int class_of(size_t size) {
    uint32_t c = KM_MIN;
    for (int i = 0; i < KM_CLASSES; i++, c <<= 1)
        if (size <= c) return i;
    return -1;
}

static struct ocache *as_class(struct ocache *c) {
    for (int i = 0; i < KM_CLASSES; i++)
        if (c == &classes[i]) return c;
    return 0;
}

/* grow the heap: allocate physical frames from the PMM, map them at the next
   kernel-virtual heap addresses, and append one big free block. Returns the new
   block (virtual pointer), or 0 if out of memory. */
static block_t *heap_grow(size_t need) {
    size_t bytes = ALIGN8(need) + BLOCK_HEADER_SIZE;
    size_t pages = (bytes + PMM_PAGE_SIZE - 1) / PMM_PAGE_SIZE;

    /* The object caches' window starts where the heap must stop. */
    if (pages > (OCACHE_WINDOW_BASE - heap_virt_next) / PMM_PAGE_SIZE) return 0;

    /* physically-contiguous frames (so the block is contiguous once mapped) */
    paddr_t phys = pmm_alloc_pages(pages);
    if (!phys) return 0;

    uintptr_t virt_base = heap_virt_next;
    for (size_t i = 0; i < pages; i++) {
        paging_map_kernel(virt_base + i * PMM_PAGE_SIZE,
                   phys      + i * PMM_PAGE_SIZE,
                   VM_WRITE);   /* kernel-only, writable */
    }
    heap_virt_next += pages * PMM_PAGE_SIZE;

    block_t *b = (block_t *)virt_base;           /* VIRTUAL pointer */
    b->size = pages * PMM_PAGE_SIZE - BLOCK_HEADER_SIZE;
    b->free = 1;
    b->next = 0;

    total_bytes += b->size;
    grown_pages += (uint32_t)pages;

    if (!head) {
        head = b;
    } else {
        block_t *cur = head;
        while (cur->next) cur = cur->next;
        cur->next = b;
    }
    return b;
}

void heap_init(void) {
    uint32_t c = KM_MIN;
    for (int i = 0; i < KM_CLASSES; i++, c <<= 1)
        ocache_init(&classes[i], class_names[i], c);
    head = 0;
    total_bytes = 0;
    grown_pages = 0;
    used_bytes = 0;
    heap_grow(PMM_PAGE_SIZE);   /* start with one page of arena */
}

/* split `b` so it holds exactly `size` usable bytes; leftover becomes a new
   free block after it (only if the leftover is worth keeping). */
static void split_block(block_t *b, size_t size) {
    if (b->size >= size + MIN_SPLIT) {
        block_t *rest = (block_t *)((uint8_t *)b + BLOCK_HEADER_SIZE + size);
        rest->size = b->size - size - BLOCK_HEADER_SIZE;
        rest->free = 1;
        rest->next = b->next;

        b->size = size;
        b->next = rest;
    }
}

void *kmalloc(size_t size) {
    if (size == 0) return 0;
    if (fault_hit(FAULT_KMALLOC)) return 0;
    int k = class_of(size);
    if (k >= 0) return ocache_alloc(&classes[k]);   /* zeroed */
    size = ALIGN8(size);
    uint32_t f = spin_lock(&heap_lock);

    /* first-fit: walk the list for a free block big enough; if nothing
       fits, grow the heap and use the new block */
    block_t *b = head;
    while (b && !(b->free && b->size >= size)) b = b->next;
    if (!b) b = heap_grow(size);
    if (b) {
        split_block(b, size);
        b->free = 0;
        used_bytes += b->size;
    }
    spin_unlock(&heap_lock, f);
    return b ? (uint8_t *)b + BLOCK_HEADER_SIZE : 0;
}

/* merge `b` with its immediate next neighbor if both are free and adjacent */
static void coalesce(block_t *b) {
    while (b->next && b->free && b->next->free &&
           (uint8_t *)b + BLOCK_HEADER_SIZE + b->size == (uint8_t *)b->next) {
        b->size += BLOCK_HEADER_SIZE + b->next->size;
        b->next = b->next->next;
    }
}

void kfree(void *ptr) {
    if (!ptr) return;

    /* From the caches' window: a size class's, or a mistake. A kernel object
       is freed through its type, never here. */
    if (ocache_in_window(ptr)) {
        struct ocache *c = as_class(ocache_owner(ptr));
        if (!c) { ocache_panic("kfree: not a kmalloc pointer"); return; }
        ocache_free(c, ptr);
        return;
    }

    block_t *b = (block_t *)((uint8_t *)ptr - BLOCK_HEADER_SIZE);
    uint32_t f = spin_lock(&heap_lock);
    if (!b->free) {               /* double-free guard */
        b->free = 1;
        used_bytes -= b->size;

        /* coalesce forward, and also try from head to merge a preceding block */
        coalesce(b);
        block_t *cur = head;
        while (cur && cur->next) {
            if (cur->free) coalesce(cur);
            cur = cur->next;
        }
    }
    spin_unlock(&heap_lock, f);
}

uint32_t heap_bytes_used(void) { return used_bytes; }
uint32_t heap_bytes_free(void) { return total_bytes - used_bytes; }
uint32_t heap_pages(void) { return grown_pages; }

uint32_t heap_allocs_live(void) {
    uint32_t n = 0;
    for (int i = 0; i < KM_CLASSES; i++) n += ocache_live(&classes[i]);
    uint32_t f = spin_lock(&heap_lock);
    for (block_t *b = head; b; b = b->next) if (!b->free) n++;
    spin_unlock(&heap_lock, f);
    return n;
}