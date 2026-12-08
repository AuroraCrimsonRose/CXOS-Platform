// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/test/host/test_cxfs.c */
/* Aurora Tejeda / CATX Systems */
/*
 * CXFS on the host: what the fuzz target (fuzz_cxfs.c) found, kept.
 *
 * Every input the fuzzer crashed on is a file in regress/cxfs, and the corpus
 * it grows from is corpus/cxfs; this replays all of them through cxfs_one,
 * the same body the fuzzer runs, so a fixed bug that comes back fails here
 * in seconds without a fuzzing run. The real seeds are also held to reaching
 * the code: a harness that stopped mounting them would pass every input.
 */
#include "khost.h"
#include "cxfs_one.h"
#include "hostdisk.h"
#include "drivers/storage/filesys/cxfs.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

static const char *const inputs[] = {
#include "cxfs_inputs.h"
    NULL
};

static uint8_t *load(const char *path, size_t *size) {
    FILE *f = fopen(path, "rb");
    if (!f) return NULL;
    fseek(f, 0, SEEK_END);
    long n = ftell(f);
    fseek(f, 0, SEEK_SET);
    uint8_t *buf = malloc(n > 0 ? (size_t)n : 1);
    if (buf && fread(buf, 1, (size_t)n, f) != (size_t)n) { free(buf); buf = NULL; }
    fclose(f);
    *size = (size_t)n;
    return buf;
}

static const char *base_name(const char *p) {
    const char *b = p;
    for (; *p; p++) if (*p == '/' || *p == '\\') b = p + 1;
    return b;
}

/* Every regression input and every corpus input: no sanitizer report, no
   broken rule. */
KH_TEST(cxfs_inputs_all_hold) {
    int n = 0, regress = 0;
    for (int i = 0; inputs[i]; i++) {
        size_t size;
        uint8_t *buf = load(inputs[i], &size);
        if (!buf) { kh_fail(__FILE__, __LINE__, inputs[i]); continue; }
        const char *broken = cxfs_one(buf, size);
        if (broken) {
            printf("    %s: %s\n", base_name(inputs[i]), broken);
            KH_CHECK(broken == NULL);
        }
        if (strstr(inputs[i], "regress")) regress++;
        free(buf);
        n++;
    }
    KH_CHECK(n >= 3);                       /* the seeds are there */
    KH_CHECK_EQ(regress, CXFS_NREGRESS);   /* and the list is the directory */
    hd_reset();
}

/* The volume the build installs mounts both ways and its files read back:
   the target reaches the code it is meant to. */
KH_TEST(cxfs_real_seed_reaches_the_code) {
    int seen = 0;
    for (int i = 0; inputs[i]; i++) {
        if (!strstr(inputs[i], "real-partition-meta")) continue;
        size_t size;
        uint8_t *buf = load(inputs[i], &size);
        KH_CHECK(buf != NULL);
        if (!buf) continue;
        KH_CHECK(cxfs_one(buf, size) == NULL);
        KH_CHECK(cxfs_one_last.mounted_root);
        KH_CHECK(cxfs_one_last.mounted_second);
        KH_CHECK(cxfs_one_last.listed >= 4);
        KH_CHECK(cxfs_one_last.files_read >= 1);
        KH_CHECK_EQ(cxfs_one_last.written_back, 2);
        free(buf);
        seen++;
    }
    KH_CHECK_EQ(seen, 1);
    hd_reset();
}

/* Reads by extent (roadmap 2.8a′4b): a file in several extents, its size not a
   whole number of blocks, read whole and at offsets across its extents' ends,
   gives back what was written and nothing past what was asked; and a run of
   whole blocks inside one extent is one request, not one a block. */
#define EX_DISK   0x30
#define EX_BLOCKS 256u
#define EX_SPB    (CXFS_BLOCK_SIZE / 512u)
static uint32_t ex_data_start;
static int      ex_reqs, ex_blocks;
static void ex_count(uint8_t id, uint64_t lba, uint32_t count, int write, int rc) {
    (void)rc;
    if (id != EX_DISK || write || lba < (uint64_t)ex_data_start * EX_SPB) return;
    ex_reqs++;
    ex_blocks += (int)(count / EX_SPB);
}
static uint8_t ex_want[64 * 1024], ex_got[64 * 1024 + 64];

KH_TEST(cxfs_reads_by_extent) {
    hd_reset();
    KH_CHECK_EQ(hd_attach(EX_DISK, (uint64_t)EX_BLOCKS * EX_SPB), 0);
    cxfs_set_disk(EX_DISK);
    KH_CHECK_EQ(cxfs_format_at(0, EX_BLOCKS), 0);
    KH_CHECK_EQ(cxfs_mount_at(0), 0);
    struct cxfs_superblock sb;
    hd_peek(EX_DISK, 0, &sb, sizeof sb);
    ex_data_start = sb.data_start;

    /* Two files grown in turn, so each lands in several extents. */
    int a = cxfs_create_entry(sb.root_id, "a", CXFS_TYPE_FILE);
    int b = cxfs_create_entry(sb.root_id, "b", CXFS_TYPE_FILE);
    KH_CHECK(a >= 0 && b >= 0);
    if (a < 0 || b < 0) { hd_reset(); return; }
    for (uint32_t i = 0; i < sizeof ex_want; i++) ex_want[i] = (uint8_t)(i * 7u + (i >> 9));
    static const uint32_t piece[] = { 4096, 3 * 4096, 2 * 4096 + 100, 5000, 4 * 4096 };
    uint32_t size = 0;
    for (unsigned p = 0; p < sizeof piece / sizeof piece[0]; p++) {
        KH_CHECK_EQ(cxfs_write_at((uint32_t)a, size, ex_want + size, piece[p]), (int)piece[p]);
        KH_CHECK_EQ(cxfs_write_at((uint32_t)b, (uint64_t)p * 4096, ex_want, 4096), 4096);
        size += piece[p];
    }
    struct cxfs_entry e;
    KH_CHECK_EQ(cxfs_read_entry((uint32_t)a, &e), 0);
    int extents = 0;
    for (int i = 0; i < CXFS_MAX_EXTENTS; i++) extents += e.extent_len[i] != 0;
    KH_CHECK(extents >= 3);                /* the shape this test is about */
    KH_CHECK_EQ((uint32_t)e.size, size);

    /* Whole: every byte, nothing past the size, at most two requests an
       extent (its whole blocks, then a partial last one). */
    memset(ex_got, 0xA5, sizeof ex_got);
    ex_reqs = ex_blocks = 0;
    hd_watch(ex_count);
    KH_CHECK_EQ(cxfs_read_file((uint32_t)a, ex_got, sizeof ex_got), (int)size);
    hd_watch(NULL);
    KH_CHECK(memcmp(ex_got, ex_want, size) == 0);
    KH_CHECK(ex_got[size] == 0xA5);
    KH_CHECK(ex_reqs <= extents + 1);
    KH_CHECK_EQ(ex_blocks, (int)((size + CXFS_BLOCK_SIZE - 1) / CXFS_BLOCK_SIZE));

    /* A capacity short of the size: exactly that much, nothing past it. */
    memset(ex_got, 0xA5, sizeof ex_got);
    KH_CHECK_EQ(cxfs_read_file((uint32_t)a, ex_got, 3 * 4096 + 17), 3 * 4096 + 17);
    KH_CHECK(memcmp(ex_got, ex_want, 3 * 4096 + 17) == 0);
    KH_CHECK(ex_got[3 * 4096 + 17] == 0xA5);

    /* At offsets: aligned and not, across extents' ends, to the end. */
    static const uint32_t at[][2] = {
        { 0, 4 * 4096 }, { 4096, 3 * 4096 }, { 100, 9000 }, { 4096 * 3 - 1, 2 },
        { 4096 * 2, 6 * 4096 }, { 7, 30000 }, { 4096 * 6, 40000 }, { 5, 1 },
    };
    for (unsigned k = 0; k < sizeof at / sizeof at[0]; k++) {
        uint32_t off = at[k][0], len = at[k][1];
        uint32_t expect = off >= size ? 0 : (len > size - off ? size - off : len);
        memset(ex_got, 0xA5, sizeof ex_got);
        KH_CHECK_EQ(cxfs_read_at((uint32_t)a, off, ex_got, len), (int)expect);
        KH_CHECK(memcmp(ex_got, ex_want + off, expect) == 0);
        KH_CHECK(ex_got[expect] == 0xA5);
    }

    /* Whole blocks inside one extent: one request. The second extent holds
       file blocks 1 to 3 (the first piece is one block, then file b's). */
    ex_reqs = ex_blocks = 0;
    hd_watch(ex_count);
    KH_CHECK_EQ(cxfs_read_at((uint32_t)a, 4096, ex_got, 3 * 4096), 3 * 4096);
    hd_watch(NULL);
    KH_CHECK_EQ(ex_reqs, 1);
    KH_CHECK_EQ(ex_blocks, 3);
    hd_reset();
}

/* The oracle itself: a volume that fits its superblock but not its device is
   refused, and one past block 0 is never read for it. */
KH_TEST(cxfs_volume_larger_than_its_device_is_refused) {
    for (int i = 0; inputs[i]; i++) {
        if (!strstr(inputs[i], "real-wholedisk-meta")) continue;
        size_t size;
        uint8_t *buf = load(inputs[i], &size);
        KH_CHECK(buf != NULL);
        if (!buf) continue;
        KH_CHECK(cxfs_one(buf, size) == NULL);
        KH_CHECK(cxfs_one_last.mounted_root);
        /* one sector short of the volume */
        uint32_t sectors = (uint32_t)buf[0] | (uint32_t)buf[1] << 8 |
                           (uint32_t)buf[2] << 16 | (uint32_t)buf[3] << 24;
        sectors -= 1;
        for (int b = 0; b < 4; b++) buf[b] = (uint8_t)(sectors >> (8 * b));
        KH_CHECK(cxfs_one(buf, size) == NULL);
        KH_CHECK(!cxfs_one_last.mounted_root);
        KH_CHECK(!cxfs_one_last.mounted_second);
        free(buf);
    }
    hd_reset();
}
