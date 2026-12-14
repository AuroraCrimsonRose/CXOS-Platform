// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/video/bootmoderec.c */
/* Aurora Tejeda / CATX Systems */
/* The boot mode record and how it moves (see bootmoderec.h). */

#include "drivers/video/bootmoderec.h"

static uint16_t rd16(const uint8_t *p) { return (uint16_t)(p[0] | (p[1] << 8)); }
static void wr16(uint8_t *p, uint16_t v) { p[0] = (uint8_t)v; p[1] = (uint8_t)(v >> 8); }

static void none(struct cxk_boot_mode *r) {
    r->magic = CXBM_MAGIC;
    r->version = CXBM_VERSION;
    r->state = CXBM_NONE;
    r->width = r->height = r->kept_width = r->kept_height = 0;
}

void bm_read(const uint8_t *s, struct cxk_boot_mode *r) {
    uint32_t magic = (uint32_t)rd16(s) | ((uint32_t)rd16(s + 2) << 16);
    none(r);
    if (magic != CXBM_MAGIC || rd16(s + 4) != CXBM_VERSION) return;
    uint16_t state = rd16(s + 6);
    uint16_t w = rd16(s + 8), h = rd16(s + 10), kw = rd16(s + 12), kh = rd16(s + 14);
    if (state > CXBM_TRYING) return;
    if (state != CXBM_NONE && (!w || !h)) return;
    if ((kw == 0) != (kh == 0)) return;           /* half a size is no size */
    r->state = state;
    if (state == CXBM_NONE) return;
    r->width = w; r->height = h;
    r->kept_width = kw; r->kept_height = kh;
}

void bm_seal(uint8_t *s, const struct cxk_boot_mode *r) {
    for (uint32_t i = 0; i < BM_SECTOR; i++) s[i] = 0;
    wr16(s, (uint16_t)CXBM_MAGIC);
    wr16(s + 2, (uint16_t)(CXBM_MAGIC >> 16));
    wr16(s + 4, CXBM_VERSION);
    wr16(s + 6, r->state);
    wr16(s + 8, r->width);
    wr16(s + 10, r->height);
    wr16(s + 12, r->kept_width);
    wr16(s + 14, r->kept_height);
}

/* Back to the mode kept before the trial: kept, or the loader's list. */
static void back(struct cxk_boot_mode *r) {
    uint16_t kw = r->kept_width, kh = r->kept_height;
    none(r);
    if (!kw || !kh) return;
    r->state = CXBM_KEPT;
    r->width = r->kept_width = kw;
    r->height = r->kept_height = kh;
}

uint32_t bm_boot(struct cxk_boot_mode *r, uint32_t width, uint32_t height) {
    if (r->state == CXBM_TRYING) { back(r); return BM_BOOT_NOT_KEPT; }
    if (r->state != CXBM_TRIAL) return BM_BOOT_SAME;
    if (width != r->width || height != r->height) { back(r); return BM_BOOT_NOT_SET; }
    r->state = CXBM_TRYING;
    return BM_BOOT_TRYING;
}

void bm_store(struct cxk_boot_mode *r, uint32_t width, uint32_t height,
              uint32_t cur_w, uint32_t cur_h) {
    if (!width || !height) { none(r); return; }
    if (width == cur_w && height == cur_h) {
        none(r);
        r->state = CXBM_KEPT;
        r->width = r->kept_width = (uint16_t)width;
        r->height = r->kept_height = (uint16_t)height;
        return;
    }
    /* what a failed trial goes back to: the mode now, unless the mode now is
       on trial itself, which nobody has said they can see */
    uint16_t kw = (uint16_t)cur_w, kh = (uint16_t)cur_h;
    if (r->state == CXBM_TRYING) { kw = r->kept_width; kh = r->kept_height; }
    if (!kw || !kh) kw = kh = 0;
    none(r);
    r->state = CXBM_TRIAL;
    r->width = (uint16_t)width;
    r->height = (uint16_t)height;
    r->kept_width = kw;
    r->kept_height = kh;
}

int bm_keep(struct cxk_boot_mode *r) {
    if (r->state != CXBM_TRYING) return -1;
    r->state = CXBM_KEPT;
    r->kept_width = r->width;
    r->kept_height = r->height;
    return 0;
}
