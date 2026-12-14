// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/test/host/test_bootmode.c */
/* Aurora Tejeda / CATX Systems */
/* The boot mode record (drivers/video/bootmoderec.h, 2.8c5c1): a stored mode
   is tried once and goes back unless kept, and anything that is not a whole
   record is none. */
#include "khost.h"
#include "drivers/video/bootmoderec.h"
#include <string.h>

static struct cxk_boot_mode mk(uint16_t state, uint16_t w, uint16_t h, uint16_t kw, uint16_t kh) {
    struct cxk_boot_mode r = { CXBM_MAGIC, CXBM_VERSION, state, w, h, kw, kh };
    return r;
}

#define CHECK_REC(r, st, w, h, kw, kh) do {                       \
    KH_CHECK_EQ((r).state, (st)); KH_CHECK_EQ((r).width, (w));     \
    KH_CHECK_EQ((r).height, (h)); KH_CHECK_EQ((r).kept_width, (kw)); \
    KH_CHECK_EQ((r).kept_height, (kh)); } while (0)

KH_TEST(bootmode_round_trip_and_layout) {
    uint8_t s[BM_SECTOR];
    struct cxk_boot_mode r = mk(CXBM_TRIAL, 1280, 1024, 1024, 768), back;
    memset(s, 0xEE, sizeof s);
    bm_seal(s, &r);
    /* the loader reads these offsets (boot/vbe.asm BM_*) */
    KH_CHECK_EQ(memcmp(s, "CXBM", 4), 0);
    KH_CHECK_EQ(s[4], 1); KH_CHECK_EQ(s[6], CXBM_TRIAL);
    KH_CHECK_EQ(s[8] | (s[9] << 8), 1280); KH_CHECK_EQ(s[10] | (s[11] << 8), 1024);
    KH_CHECK_EQ(s[12] | (s[13] << 8), 1024); KH_CHECK_EQ(s[14] | (s[15] << 8), 768);
    for (unsigned i = 16; i < BM_SECTOR; i++) KH_CHECK_EQ(s[i], 0);
    bm_read(s, &back);
    CHECK_REC(back, CXBM_TRIAL, 1280, 1024, 1024, 768);
}

KH_TEST(bootmode_anything_not_whole_is_none) {
    uint8_t s[BM_SECTOR];
    struct cxk_boot_mode r = mk(CXBM_KEPT, 800, 600, 800, 600), back;
    memset(s, 0, sizeof s);
    bm_read(s, &back);                                   /* a new disk: zero */
    CHECK_REC(back, CXBM_NONE, 0, 0, 0, 0);
    bm_seal(s, &r); s[0] ^= 1; bm_read(s, &back);        /* magic */
    CHECK_REC(back, CXBM_NONE, 0, 0, 0, 0);
    bm_seal(s, &r); s[4] = 2; bm_read(s, &back);         /* a newer version */
    CHECK_REC(back, CXBM_NONE, 0, 0, 0, 0);
    bm_seal(s, &r); s[6] = 4; bm_read(s, &back);         /* a state past TRYING */
    CHECK_REC(back, CXBM_NONE, 0, 0, 0, 0);
    bm_seal(s, &r); s[8] = s[9] = 0; bm_read(s, &back);  /* a mode 0 wide */
    CHECK_REC(back, CXBM_NONE, 0, 0, 0, 0);
    bm_seal(s, &r); s[14] = s[15] = 0; bm_read(s, &back);/* half a kept size */
    CHECK_REC(back, CXBM_NONE, 0, 0, 0, 0);
}

KH_TEST(bootmode_a_trial_kept_stays) {
    struct cxk_boot_mode r = mk(CXBM_KEPT, 1024, 768, 1024, 768);
    bm_store(&r, 1280, 1024, 1024, 768);
    CHECK_REC(r, CXBM_TRIAL, 1280, 1024, 1024, 768);
    KH_CHECK_EQ(bm_boot(&r, 1280, 1024), BM_BOOT_TRYING);   /* the loader set it */
    CHECK_REC(r, CXBM_TRYING, 1280, 1024, 1024, 768);
    KH_CHECK_EQ(bm_keep(&r), 0);
    CHECK_REC(r, CXBM_KEPT, 1280, 1024, 1280, 1024);
    KH_CHECK_EQ(bm_boot(&r, 1280, 1024), BM_BOOT_SAME);
    CHECK_REC(r, CXBM_KEPT, 1280, 1024, 1280, 1024);
    KH_CHECK_EQ(bm_keep(&r), -1);                            /* nothing on trial */
    CHECK_REC(r, CXBM_KEPT, 1280, 1024, 1280, 1024);
}

KH_TEST(bootmode_a_trial_not_kept_goes_back) {
    struct cxk_boot_mode r = mk(CXBM_KEPT, 1024, 768, 1024, 768);
    bm_store(&r, 1280, 1024, 1024, 768);
    KH_CHECK_EQ(bm_boot(&r, 1280, 1024), BM_BOOT_TRYING);
    /* nobody kept it: the next boot (in 1024 x 768, the loader read TRYING) */
    KH_CHECK_EQ(bm_boot(&r, 1024, 768), BM_BOOT_NOT_KEPT);
    CHECK_REC(r, CXBM_KEPT, 1024, 768, 1024, 768);
    KH_CHECK_EQ(bm_boot(&r, 1024, 768), BM_BOOT_SAME);

    /* from the loader's own list, back to it */
    r = mk(CXBM_NONE, 0, 0, 0, 0);
    bm_store(&r, 800, 600, 0, 0);                            /* no framebuffer now */
    CHECK_REC(r, CXBM_TRIAL, 800, 600, 0, 0);
    KH_CHECK_EQ(bm_boot(&r, 800, 600), BM_BOOT_TRYING);
    KH_CHECK_EQ(bm_boot(&r, 1024, 768), BM_BOOT_NOT_KEPT);
    CHECK_REC(r, CXBM_NONE, 0, 0, 0, 0);
}

KH_TEST(bootmode_a_trial_the_loader_could_not_set_goes_back) {
    struct cxk_boot_mode r = mk(CXBM_KEPT, 1024, 768, 1024, 768);
    bm_store(&r, 1600, 1200, 1024, 768);
    KH_CHECK_EQ(bm_boot(&r, 1024, 768), BM_BOOT_NOT_SET);
    CHECK_REC(r, CXBM_KEPT, 1024, 768, 1024, 768);
    KH_CHECK_EQ(bm_keep(&r), -1);
}

KH_TEST(bootmode_storing_during_a_trial_keeps_the_old_way_back) {
    struct cxk_boot_mode r = mk(CXBM_TRIAL, 1280, 1024, 1024, 768);
    KH_CHECK_EQ(bm_boot(&r, 1280, 1024), BM_BOOT_TRYING);
    /* another mode, chosen while looking at one nobody kept: back is still
       the mode kept before, not this one */
    bm_store(&r, 800, 600, 1280, 1024);
    CHECK_REC(r, CXBM_TRIAL, 800, 600, 1024, 768);
    /* storing the mode one is in needs no trial, and is kept at once */
    r = mk(CXBM_TRIAL, 1280, 1024, 1024, 768);
    KH_CHECK_EQ(bm_boot(&r, 1280, 1024), BM_BOOT_TRYING);
    bm_store(&r, 1280, 1024, 1280, 1024);
    CHECK_REC(r, CXBM_KEPT, 1280, 1024, 1280, 1024);
    /* Defaults: the loader's list, with no trial */
    bm_store(&r, 0, 0, 1280, 1024);
    CHECK_REC(r, CXBM_NONE, 0, 0, 0, 0);
    KH_CHECK_EQ(bm_boot(&r, 1024, 768), BM_BOOT_SAME);
}
