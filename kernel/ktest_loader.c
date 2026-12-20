// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/ktest_loader.c */
/* Aurora Tejeda / CATX Systems */
/*
 * Adversarial cases for the CXEX runtime loader, run at every boot.
 *
 * These matter more than the usual self-test. The loader is where an untrusted
 * image first becomes mapped memory, and until Phase 1 it would map whatever
 * virtual address a section named - including kernel addresses, with the USER
 * bit set. "It still boots" does not demonstrate that any of the checks added
 * there actually fire; these do, by handing the loader an image built to break
 * each rule in turn and requiring the matching refusal.
 *
 * Nothing here maps a real page. cxex_load takes its allocator and mapper
 * through cxex_load_ops, so these supply mock ops that hand back one scratch
 * page and record the calls. That is exactly what the indirection is for, and
 * it means a case that SHOULD be refused cannot damage anything if it is not -
 * the test reports the failure instead of corrupting the address space.
 */

#include <stdint.h>
#include <stddef.h>
#include "ktest_loader.h"
#include "ktest.h"             /* ktest_wanted, ktest_skip: a narrowed boot */
#include "cxex.h"
#include "cxex_load.h"
#include "cxk_abi.h"
#include "arch/cpu.h"           /* ARCH_CXEX_TARGET */
#include "pmm.h"
#include "arch/paging.h"
#include "usermode.h"
#include "heap.h"
#include "cxfs.h"
#include "cxex_verify.h"
#include "spawn.h"
#include "exec.h"
#include "ipc.h"
#include "sched.h"
#include "futex.h"             /* futex_waiting */
#include "logging.h"
#include "cxk_abi.h"
#include "syspage.h"           /* SYSPAGE_VIRT */
#include "systable.h"           /* syscall_object_wait, syscall_object_info */
#include "timer.h"              /* timer_now_ns: a wait's deadline */
#include "proc.h"               /* proc_live */
#include "drivers/input/inputdev.h" /* input_held */
#include "drivers/input/keyboard.h"
#include "drivers/input/keylayout.h"  /* keylayout_asked: the session asks at start (2.8c5d3b) */
#include "drivers/char/wallclock.h"  /* wallclock_offsets_told: and tells the clock's offset (2.8c5e3a) */
#include "drivers/input/mouse.h"
#include "diag/crashrec.h"       /* XCRL_XPART_PARTS */
#include "diag/crashlog.h"       /* crashlog_xpart: the x run's part (limits3a) */
#include "fb.h"
#include "console.h"
#include "drivers/devtree.h"        /* the Bochs display's node (2.7a) */
#include "drivers/bus/pci.h"
#include "diag/testhook.h"      /* race_arm at RP_SPAWN_TAKE, live_take */
#include "vcache.h"
#include "config.h"
#include "boot/cxbi.h"          /* the modes the loader listed: the x run's trial */
#include "drivers/video/bootmode.h"
#include "drivers/video/bootmoderec.h"

extern const struct cxex_load_ops cxex_kernel_load_ops;   /* cxex_loadk.c */


/* ---- a CXEX image, built in a buffer ------------------------------------- */

#define IMG_CAP     1024
#define IMG_SECS    2
#define IMG_BODY    (CXEX_HEADER_SIZE + IMG_SECS * CXEX_SECTION_SIZE)

/* The flags every artifact the DevKit writes carries, and which the loader now
   requires: an image declining the arch/ABI check is refused before any of the
   cases below could be reached, so every mutation keeps them. */
#define IMG_FLAGS (CXEX_FLAG_EXECUTABLE | CXEX_FLAG_REQUIRE_ARCH_MATCH | \
                   CXEX_FLAG_REQUIRE_ABI_MATCH)

static uint8_t *g_img;          /* heap, not .bss - see ktest_loader_adversarial */
static uint32_t g_img_len;

static void wr16(uint32_t off, uint16_t v) {
    g_img[off] = (uint8_t)v; g_img[off + 1] = (uint8_t)(v >> 8);
}
static void wr32(uint32_t off, uint32_t v) {
    g_img[off] = (uint8_t)v;        g_img[off + 1] = (uint8_t)(v >> 8);
    g_img[off + 2] = (uint8_t)(v >> 16); g_img[off + 3] = (uint8_t)(v >> 24);
}

/* One executable section at 0x00400000 with 64 bytes of content, laid out the
   way the DevKit writer lays one out. Every case below is one mutation of it,
   so a refusal can only be caused by the field the case changed. */
static void img_valid(void) {
    for (uint32_t i = 0; i < IMG_CAP; i++) g_img[i] = 0;

    g_img[0] = CXEX_MAGIC0; g_img[1] = CXEX_MAGIC1;
    g_img[2] = CXEX_MAGIC2; g_img[3] = CXEX_MAGIC3;
    wr16(4, 0x5545);                      /* type .xuex */
    wr16(6, CXEX_FORMAT_VERSION);         /* format version */
    wr16(8, ARCH_CXEX_TARGET);            /* arch: this kernel's */
    wr16(10, CXK_ABI_VERSION);            /* abi - the contract this kernel is */
    wr32(12, IMG_FLAGS);
    wr32(16, 0x00400000);                 /* entry */
    wr32(20, 0x00400000);                 /* load base */
    wr32(24, 0x00400000);                 /* image min */
    wr32(28, 0x00400040);                 /* image max */
    wr16(32, 1);                          /* section count */
    wr16(34, CXEX_HEADER_SIZE);           /* section offset */
    wr32(40, 0);                          /* signature offset: unsigned */
    {   /* the ABI hash: this kernel's */
        static const uint8_t abi_hash[CXEX_ABI_HASH_SIZE] = CXK_ABI_HASH;
        for (uint32_t i = 0; i < CXEX_ABI_HASH_SIZE; i++) g_img[CXEX_ABI_HASH_OFFSET + i] = abi_hash[i];
    }

    uint32_t s = CXEX_HEADER_SIZE;
    g_img[s + 0] = '.'; g_img[s + 1] = 't'; g_img[s + 2] = 'e'; g_img[s + 3] = 'x';
    g_img[s + 4] = 't';
    wr32(s + 8,  IMG_BODY);               /* file offset: after the table */
    wr32(s + 12, 0x00400000);             /* virt addr */
    wr32(s + 16, 64);                     /* file size */
    wr32(s + 20, 64);                     /* mem size */
    wr32(s + 24, CXEX_SEC_READ | CXEX_SEC_EXEC);

    for (uint32_t i = 0; i < 64; i++) g_img[IMG_BODY + i] = (uint8_t)(0x90 + (i & 7));
    g_img_len = IMG_BODY + 64;
}

/* field offsets into section 0, for the mutations */
#define SEC0        ((uint32_t)CXEX_HEADER_SIZE)
#define SEC0_FOFF   (SEC0 + 8)
#define SEC0_VADDR  (SEC0 + 12)
#define SEC0_FSIZE  (SEC0 + 16)
#define SEC0_MSIZE  (SEC0 + 20)
#define SEC0_FLAGS  (SEC0 + 24)

/* ---- mock ops ------------------------------------------------------------ */

static uint8_t *g_scratch;      /* heap, not .bss */
static uint32_t g_maps;          /* how many pages were mapped */
static uint32_t g_max_virt;      /* the highest virtual address mapped */

static void *mock_get_page(void *ctx, uint64_t *out_phys) {
    (void)ctx;
    *out_phys = 0x1000;                  /* never used: nothing is really mapped */
    for (uint32_t i = 0; i < 4096; i++) g_scratch[i] = 0;
    return g_scratch;
}

static int mock_map_page(void *ctx, uint32_t virt, uint64_t phys, uint32_t prot) {
    (void)ctx; (void)phys; (void)prot;
    g_maps++;
    if (virt > g_max_virt) g_max_virt = virt;
    return 0;
}

static uint32_t g_charged;       /* pages the loader asked to charge */
static uint32_t g_charge_maps;   /* g_maps at the moment it asked */
static int      g_charge_deny;   /* make the charge fail, as a full quota would */

/* Stands in for the quota. What it records is the part that is easy to get wrong
   and impossible to see from the outside: the loader must ask for the WHOLE bill
   before it has allocated anything, so g_charge_maps has to be 0. */
static int mock_charge(void *ctx, uint32_t pages) {
    (void)ctx;
    g_charged     = pages;
    g_charge_maps = g_maps;
    return g_charge_deny ? -1 : 0;
}

static struct cxex_load_ops mock_ops = {
    0, USER_ADDR32_END, mock_get_page, 0, mock_map_page, mock_charge
};

/* Run the loader over the image as currently built and return its result,
   resetting the mapping counters first. */
static int run_load(void) {
    g_maps = 0;
    g_max_virt = 0;
    g_charged = 0;
    g_charge_maps = 0xFFFFFFFFu;         /* "never asked", distinct from "asked at 0" */
    uint32_t entry = 0;
    return cxex_load(g_img, (size_t)g_img_len, &mock_ops, &entry);
}

/* Expect a specific refusal, and - just as important - expect NOTHING to have
   been mapped. A loader that refuses after mapping half the image has still
   put the attacker's pages in the address space. */
static int refuses(int want) {
    int rc = run_load();
    return rc == want && g_maps == 0;
}

int ktest_loader_adversarial(void) {
    int ok = 1;

    /* Heap rather than .bss, which keeps 5 KB out of the kernel image. That is
       no longer load-bearing - stage 2's budget is 512 KB now and the build
       refuses to exceed it - but a self-test has no business spending image
       space it can borrow at run time instead. */
    g_img = (uint8_t *)kmalloc(IMG_CAP);
    g_scratch = (uint8_t *)kmalloc(4096);
    if (!g_img || !g_scratch) { if (g_img) kfree(g_img); if (g_scratch) kfree(g_scratch); return 0; }

    /* The control. Without it every case below could pass by the loader
       refusing everything, which would prove nothing at all. */
    img_valid();
    uint32_t entry = 0;
    g_maps = 0; g_max_virt = 0;
    g_charged = 0; g_charge_maps = 0xFFFFFFFFu; g_charge_deny = 0;
    ok = ok && cxex_load(g_img, (size_t)g_img_len, &mock_ops, &entry) == CXEX_LOAD_OK;
    ok = ok && entry == 0x00400000 && g_maps == 1;
    /* The one-page image was charged as one page, and charged while nothing had
       been mapped yet. A charge that arrived after the pages did would be a
       count with no power to refuse anything. */
    ok = ok && g_charged == 1 && g_charge_maps == 0;

    /* A section naming a kernel address. This is the Critical finding: it used
       to be mapped, reachable from ring 3, handing ring 3 the kernel. */
    img_valid();
    wr32(SEC0_VADDR, USER_ADDR32_END);
    ok = ok && refuses(CXEX_LOAD_BAD_RANGE);

    /* Just below the limit, but long enough to cross it. */
    img_valid();
    wr32(SEC0_VADDR, USER_ADDR32_END - 0x1000);
    wr32(SEC0_MSIZE, 0x4000);
    ok = ok && refuses(CXEX_LOAD_BAD_RANGE);

    /* The kernel's own binding keeps an image off the top of the user half,
       where the stack, the arguments and the system page go: a section on the
       system page would be mapped over its stubs. Refused in the first pass,
       before anything is mapped or charged. */
    img_valid();
    wr32(SEC0_VADDR, SYSPAGE_VIRT);
    ok = ok && cxex_load(g_img, (size_t)g_img_len, &cxex_kernel_load_ops, &entry)
               == CXEX_LOAD_BAD_RANGE;

    /* virt_addr + mem_size wraps past the top of the address space. Computed in
       32 bits this lands back at a small address and looks like the user half. */
    img_valid();
    wr32(SEC0_VADDR, 0xFFFFF000u);
    wr32(SEC0_MSIZE, 0x8000);
    ok = ok && refuses(CXEX_LOAD_BAD_RANGE);

    /* file_offset + file_size past the end of the image, by wrapping. */
    img_valid();
    wr32(SEC0_FOFF, 0xFFFFFFF0u);
    ok = ok && refuses(CXEX_LOAD_OOB);

    /* ...and without wrapping. */
    img_valid();
    wr32(SEC0_FSIZE, 0x100000);
    wr32(SEC0_MSIZE, 0x100000);
    ok = ok && refuses(CXEX_LOAD_OOB);

    /* More file bytes than the section occupies in memory. */
    img_valid();
    wr32(SEC0_MSIZE, 32);                 /* file_size is still 64 */
    ok = ok && refuses(CXEX_LOAD_OOB);

    /* Writable AND executable. On x86 without PAE a writable page is executable
       regardless, so refusing the pair at load is the only enforcement there is. */
    img_valid();
    wr32(SEC0_FLAGS, CXEX_SEC_READ | CXEX_SEC_WRITE | CXEX_SEC_EXEC);
    ok = ok && refuses(CXEX_LOAD_WX);

    /* An image claiming far more memory than any program needs, which would
       otherwise drain the PMM one frame at a time before anything noticed. */
    img_valid();
    wr32(SEC0_MSIZE, 0x8000000);          /* 128 MB, past CXEX_LOAD_MAX_PAGES */
    ok = ok && refuses(CXEX_LOAD_TOO_BIG);

    /* An image that fits the global page cap but not the owner's quota. The cap
       is 64 MB and a quota is measured in a few; without this charge an image of
       any size under the cap was placed whatever the process's ceiling said. */
    img_valid();
    g_charge_deny = 1;
    ok = ok && refuses(CXEX_LOAD_QUOTA);
    g_charge_deny = 0;

    /* Section bytes reaching past signature_offset: data the signature does not
       cover, which the loader would map anyway. */
    img_valid();
    wr32(40, IMG_BODY + 8);               /* signature starts inside the section */
    wr32(12, IMG_FLAGS | CXEX_FLAG_SIGNED);
    ok = ok && refuses(CXEX_LOAD_UNSIGNED);

    /* An entry point outside the user half, even with every section in it. */
    img_valid();
    wr32(16, USER_ADDR32_END);
    ok = ok && refuses(CXEX_LOAD_BAD_RANGE);

    /* A caller that forgets va_limit must fail loudly rather than lose the
       check: this is the one mistake that silently disables everything above. */
    img_valid();
    {
        struct cxex_load_ops no_limit = mock_ops;
        no_limit.va_limit = 0;
        g_maps = 0;
        uint32_t e2 = 0;
        ok = ok && cxex_load(g_img, (size_t)g_img_len, &no_limit, &e2) == CXEX_LOAD_BAD_FORMAT;
        ok = ok && g_maps == 0;
    }

    /* ---- the contract the image was built against ----
     *
     * cxex_check_compat was written with the format and never called by
     * anything: every image declared an abi_version, set both REQUIRE_* flags
     * asking to be refused on a mismatch, and was loaded without either being
     * read. These four cases are what wiring it in actually buys.
     *
     * The first of them is what the synthetic image above USED to be - abi 1,
     * one contract behind this kernel - and it passed, which is the shape of
     * the whole problem: the only images anyone compared were the ones nobody
     * was comparing.
     */
    img_valid();
    wr16(10, CXK_ABI_VERSION - 1);
    ok = ok && refuses(CXEX_LOAD_BAD_ABI);

    /* The same version over a different definition: the hash is what catches
       an ABI edited without a bump. Its first and its last byte, so a compare
       that stops short of either end is seen. */
    img_valid();
    g_img[CXEX_ABI_HASH_OFFSET] ^= 1;
    ok = ok && refuses(CXEX_LOAD_BAD_ABI_HASH);

    img_valid();
    g_img[CXEX_ABI_HASH_OFFSET + CXEX_ABI_HASH_SIZE - 1] ^= 0x80;
    ok = ok && refuses(CXEX_LOAD_BAD_ABI_HASH);

    /* The other x86 is the case that matters: on x86-64 a signed x86-32 image
       was loaded and entered in long mode, its code read as 64-bit
       instructions. An id nothing defines is refused too. */
    img_valid();
    wr16(8, ARCH_CXEX_TARGET == CXEX_ARCH_X86_32 ? CXEX_ARCH_X86_64 : CXEX_ARCH_X86_32);
    ok = ok && refuses(CXEX_LOAD_BAD_ARCH);

    img_valid();
    wr16(8, 0);
    ok = ok && refuses(CXEX_LOAD_BAD_ARCH);

    /* And an image that declines to be checked at all. cxex_check_compat is
       gated on these two flags, so without a rule requiring them, clearing one
       is a complete opt-out of the check - the cheapest bypass there is, and
       available to anything that can get an image signed, since the signature
       covers whatever the flags say. Both flags are tested separately: one rule
       covering two conditions is one rule that can be half-written. */
    img_valid();
    wr32(12, IMG_FLAGS & ~CXEX_FLAG_REQUIRE_ABI_MATCH);
    ok = ok && refuses(CXEX_LOAD_NO_COMPAT);

    img_valid();
    wr32(12, IMG_FLAGS & ~CXEX_FLAG_REQUIRE_ARCH_MATCH);
    ok = ok && refuses(CXEX_LOAD_NO_COMPAT);

    /* ---- two sections sharing a page (2026-10-09 review §3) ----
     *
     * check_section validates one section alone, and until this landed nothing
     * compared two. Pass 2 allocates a fresh page per page with the start
     * rounded DOWN, so overlapping sections each allocate and map one: the
     * second replaces the first, the first's bytes vanish, its frame leaks,
     * and the page's protection becomes whichever section was mapped last -
     * W^X decided by section ordering rather than by the rule.
     *
     * The first case is the one that matters, and it is the one byte-granular
     * overlap checking would MISS: two sections that do not overlap in bytes
     * at all, but land in the same 4 KiB page. That is the exact shape that
     * broke the executive in Phase 1, when .rodata shared a page with .text.
     */
    {
        /* .text at 0x400000+0x100 (RX), .data at 0x400200+0x100 (RW).
           Disjoint in bytes, same page. */
        img_valid();
        wr16(32, 2);                                   /* two sections */
        /* mem_size only: the body is 64 bytes, so raising file_size would trip
           the OOB check first and this would be testing that instead. */
        wr32(SEC0_MSIZE, 0x100);

        uint32_t s1 = SEC0 + CXEX_SECTION_SIZE;
        g_img[s1 + 0] = '.'; g_img[s1 + 1] = 'd'; g_img[s1 + 2] = 'a';
        g_img[s1 + 3] = 't'; g_img[s1 + 4] = 'a';
        wr32(s1 + 8,  IMG_BODY);                       /* share the file bytes; irrelevant here */
        wr32(s1 + 12, 0x00400200);                     /* same page as section 0 */
        wr32(s1 + 16, 0x40);
        wr32(s1 + 20, 0x40);
        wr32(s1 + 24, CXEX_SEC_READ | CXEX_SEC_WRITE);
        ok = ok && refuses(CXEX_LOAD_OVERLAP);

        /* Byte-for-byte the same address: overlap at its most obvious. */
        img_valid();
        wr16(32, 2);
        s1 = SEC0 + CXEX_SECTION_SIZE;
        for (int k = 0; k < (int)CXEX_SECTION_SIZE; k++) g_img[s1 + k] = g_img[SEC0 + k];
        wr32(s1 + 24, CXEX_SEC_READ | CXEX_SEC_WRITE);
        ok = ok && refuses(CXEX_LOAD_OVERLAP);

        /* A section whose tail runs into the next section's page. */
        img_valid();
        wr16(32, 2);
        wr32(SEC0_MSIZE, 0x1800);                      /* spills into the second page */
        s1 = SEC0 + CXEX_SECTION_SIZE;
        for (int k = 0; k < (int)CXEX_SECTION_SIZE; k++) g_img[s1 + k] = g_img[SEC0 + k];
        wr32(s1 + 12, 0x00401000);                     /* the page section 0 spills into */
        wr32(s1 + 16, 0x40);
        wr32(s1 + 20, 0x40);
        ok = ok && refuses(CXEX_LOAD_OVERLAP);

        /* THE CONTROL, and the one that stops this being a check that refuses
           every multi-section image: two sections one page apart are fine, and
           both are mapped. Without this the three refusals above would pass on
           a loader that rejected any image with two sections. */
        img_valid();
        wr16(32, 2);
        wr32(SEC0_MSIZE, 0x40);
        wr32(SEC0_FSIZE, 0x40);
        s1 = SEC0 + CXEX_SECTION_SIZE;
        for (int k = 0; k < (int)CXEX_SECTION_SIZE; k++) g_img[s1 + k] = g_img[SEC0 + k];
        wr32(s1 + 12, 0x00401000);                     /* the next page along */
        wr32(s1 + 24, CXEX_SEC_READ | CXEX_SEC_WRITE);
        {
            uint32_t e3 = 0;
            g_maps = 0; g_charged = 0; g_charge_maps = 0xFFFFFFFFu; g_charge_deny = 0;
            ok = ok && cxex_load(g_img, (size_t)g_img_len, &mock_ops, &e3) == CXEX_LOAD_OK;
            ok = ok && g_maps == 2;                    /* both placed, not merged */
        }

        /* More sections than the loader will consider. The kernel had no cap
           at all where the DevKit has had one since Phase 1. */
        img_valid();
        wr16(32, (uint16_t)(CXEX_LOAD_MAX_SECTIONS + 1));
        ok = ok && refuses(CXEX_LOAD_TOO_MANY);

        /* Exactly at the cap is not refused BY the cap - it fails later, on the
           section table running off the end of the image, which is a different
           answer and the right one. The cap must be an upper bound, not an
           off-by-one that rejects the largest legal count. */
        img_valid();
        wr16(32, (uint16_t)CXEX_LOAD_MAX_SECTIONS);
        {
            int rc = run_load();
            ok = ok && rc != CXEX_LOAD_TOO_MANY && rc != CXEX_LOAD_OK && g_maps == 0;
        }
    }

    kfree(g_img);
    kfree(g_scratch);
    g_img = 0;
    g_scratch = 0;
    return ok;
}

/* ---- user pointer writability -------------------------------------------- */

int ktest_user_ptr_writability(void) {
    /* A page mapped present + user but NOT writable. The old single user_ptr_ok
       accepted this, and the kernel's write went through anyway, because ring 0
       ignored the read-only bit while CR0.WP was clear (security review §4).
       WP is set now, so that write would also fault - but this test is about the
       checks themselves, and asserts on what they answer, not on what the
       hardware would do with the result. */
    const uint32_t va = 0x00800000u;

    paddr_t frame = pmm_alloc();
    if (!frame) return 0;

    if (paging_map_user(va, frame, 0) != 0) { pmm_free(frame); return 0; }   /* no VM_WRITE */

    int ok = 1;
    ok = ok && user_ptr_readable(va, 64) == 1;
    ok = ok && user_ptr_writable(va, 64) == 0;

    /* The same page, now writable, must pass both - otherwise the check could be
       refusing everything and this test would not notice. */
    if (paging_map_user(va, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }
    ok = ok && user_ptr_readable(va, 64) == 1;
    ok = ok && user_ptr_writable(va, 64) == 1;

    /* A buffer straddling the kernel boundary is refused either way. */
    ok = ok && user_ptr_readable(USER_VLIMIT - 8, 64) == 0;
    ok = ok && user_ptr_writable(USER_VLIMIT - 8, 64) == 0;

    paging_unmap(va);
    pmm_free(frame);
    return ok;
}

/* ====================================================================
 * SYS_SPAWN verifies the image it is handed
 *
 * The 2026-10-09 review's §1 finding (GHSA-2c4w-cgcw-9732) was that sys_spawn
 * called proc_start directly and did no signature check at all, so GRANT_SPAWN
 * was the only thing between a process and unsigned ring-3 code. The fix
 * copies the image into the kernel and routes the copy through cxex_exec_as.
 *
 * Nothing pinned that. exec_admit has a test, and it covers the POLICY in
 * isolation - which verdict maps to which trust level - but it says nothing
 * about whether sys_spawn consults it. Replacing the cxex_exec_as call with
 * the pre-fix proc_start call left all 39 self-tests green, which is exactly
 * the regression this file exists to prevent elsewhere.
 *
 * So the assertion is made THROUGH the syscall, with real user pointers, and
 * on a signed image with one byte of its signed payload flipped. A tampered
 * signature is refused in every build configuration, unlike an unsigned image,
 * which a --dev build admits deliberately - so this does not quietly become
 * vacuous in the configuration that ships.
 *
 * The positive direction is asserted too, last: the image as signed starts
 * and exits 0.
 * ==================================================================== */

#define SPV_ARGS_VA   0x00900000u             /* user page for the spawn_args */
#define SPV_IMG_VA    (SPV_ARGS_VA + 0x1000u) /* user pages for the image */
#define SPV_MAX_PAGES 16                       /* 64KB of image is plenty for hi.xuex */

/* OBJINFO_JOB or OBJINFO_PROCESS on `h`, through `oi`, into the page after
   the spawn_args at `at`: the call's result. */
static int spv_info(struct object_info_args *oi, int32_t h, uint32_t topic, void *at, uint32_t cap) {
    oi->cap = cap; oi->buf = user_addr(at); oi->handle = h; oi->topic = topic;
    return syscall_object_info(user_addr(oi));
}

/* hi.xuex, as `a` describes it, spawned into a job of this thread's: with
   too little memory for it, it is refused at load and the job holds nothing
   after; with room, it runs, its pages counted while it did and given back.
   Then the refusals: a handle that is no job or lacks
   HRIGHT_ASSIGN, a killed job. 0 = pass, else the step that failed. */
static int spv_in_job(struct spawn_args *a, struct object_info_args *oi) {
    struct process_info *pi = (struct process_info *)(SPV_ARGS_VA + 0x200);
    struct job_info     *ji = (struct job_info *)(SPV_ARGS_VA + 0x400);
    struct job_limits   *jl = (struct job_limits *)(SPV_ARGS_VA + 0x500);
    struct htab *tab = thread_htab(thread_current_id());
    int32_t jh = -1, ph = -1, d = -1;
    int step;
    /* A job's counts drop as the process's threads are reaped, which on an
       AP may trail the ENDED signal (1.9e4): each read of them waits for
       the process's record to go first. */
    uint32_t live0 = proc_live();

    /* 1: one page: not even the image fits */
    jl->memory = PAGE_SIZE; jl->threads = 0; jl->priority = 0;
    jh = syscall_job_create(0, user_addr(jl));
    a->job = jh;
    ph = jh > 0 ? sys_spawn(user_addr(a)) : -1;
    step = 1; if (ph <= 0 || syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0) != E_OK
                  || spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) != (int)sizeof *pi
                  || pi->ended != PROC_NOT_STARTED) goto done;
    htab_close(tab, ph); ph = -1;
    step = 2; if (!proc_live_settles(live0) || spv_info(oi, jh, OBJINFO_JOB, ji, sizeof *ji) != (int)sizeof *ji
                  || ji->memory_limit != PAGE_SIZE || ji->memory_used != 0
                  || ji->memory_peak > PAGE_SIZE || ji->threads != 0 || ji->processes != 0
                  || ji->killed != 0) goto done;

    /* 3: four megabytes: it runs and exits 0, and gives back what it held */
    jl->memory = 4u * 1024u * 1024u;
    step = 3; if (syscall_job_set_limits(jh, user_addr(jl)) != E_OK) goto done;
    ph = sys_spawn(user_addr(a));
    if (ph <= 0 || syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0) != E_OK
        || spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) != (int)sizeof *pi
        || pi->ended != PROC_EXITED || pi->code != 0) goto done;
    htab_close(tab, ph); ph = -1;
    step = 4; if (!proc_live_settles(live0) || spv_info(oi, jh, OBJINFO_JOB, ji, sizeof *ji) != (int)sizeof *ji
                  || ji->memory_used != 0 || ji->memory_peak <= PAGE_SIZE
                  || ji->memory_peak > jl->memory || ji->threads != 0 || ji->processes != 0) goto done;

    /* 5: the refusals, before anything is read */
    a->job = 9999;
    step = 5; if (sys_spawn(user_addr(a)) != E_BAD_HANDLE) goto done;
    a->job = a->broker_endpoint;
    if (sys_spawn(user_addr(a)) != E_WRONG_TYPE) goto done;
    d = syscall_handle_duplicate(jh, HRIGHT_INSPECT | HRIGHT_KILL);
    a->job = d;
    if (d <= 0 || sys_spawn(user_addr(a)) != E_ACCESS_DENIED) goto done;

    /* 6: killed, it takes nothing more */
    a->job = jh;
    step = 6; if (syscall_job_kill(jh) != E_OK || sys_spawn(user_addr(a)) != E_CANCELED
                  || syscall_object_wait(jh, SIGNAL_JOB_ENDED, 0, 0) != E_OK) goto done;
    step = 0;

done:
    a->job = 0;
    if (ph > 0) htab_close(tab, ph);
    if (d > 0)  htab_close(tab, d);
    if (jh > 0) htab_close(tab, jh);
    return step;
}

/* 1 if `h` is a live handle in this thread's table (OBJINFO_BASIC answers). */
static int spv_live(struct object_info_args *oi, int32_t h) {
    return spv_info(oi, h, OBJINFO_BASIC, (void *)(SPV_ARGS_VA + 0x300),
                    sizeof(struct object_basic)) == (int)sizeof(struct object_basic);
}

/* Another thread of the caller, closing a named handle between the
   syscall's check and proc_start's take. */
static int32_t spv_victim;
static void spv_close(void *ctx) {
    (void)ctx;
    htab_close(thread_htab(thread_current_id()), spv_victim);
}

/* hi.xuex with handles named (ABI 27): a pipe's write end moved into slot
   ARGS_STDOUT, which the X library writes to in place of the console. With
   caps 0 the console refuses it, so its greeting in the pipe is the child
   finding the slot. First the refusals, each taking nothing: a count, a slot
   past the last or named twice, a bad handle, a copy without
   HRIGHT_DUPLICATE, rights that grow, an unreadable list, and a tampered
   image; then one closed after the syscall's check, before the take
   (1.6c3). 0 = pass, else the step that failed. */
static int spv_handles(struct spawn_args *a, struct object_info_args *oi, uint8_t *img) {
    struct process_info *pi = (struct process_info *)(SPV_ARGS_VA + 0x200);
    int32_t *ends = (int32_t *)(SPV_ARGS_VA + 0x600);
    struct spawn_handle *sh = (struct spawn_handle *)(SPV_ARGS_VA + 0x700);
    char *buf = (char *)(SPV_ARGS_VA + 0x900);
    static const char hello[] = "hi - loaded from disk";
    struct htab *tab = thread_htab(thread_current_id());
    int32_t ph = -1, d = -1;
    ends[0] = ends[1] = -1;
    spv_victim = -1;
    int step;

    /* 1: this thread was named nothing; one past the last slot is no slot */
    step = 1; if (syscall_args_handle(ARGS_STDIN) != E_NOT_FOUND
                  || syscall_args_handle(SPAWN_HANDLES_MAX - 1) != E_NOT_FOUND
                  || syscall_args_handle(SPAWN_HANDLES_MAX) != E_OUT_OF_RANGE) goto done;
    step = 2; if (syscall_pipe_create(0, user_addr(ends)) != E_OK) goto done;

    /* 3: one entry too many. Zeroed, they name slot 0 twice, so a count let
       through would be E_INVALID_ARGS instead. */
    for (uint32_t i = 0; i <= SPAWN_HANDLES_MAX; i++)
        sh[i] = (struct spawn_handle){ 0, 0, 0, 0 };
    a->handles = user_addr(sh);
    a->handle_count = SPAWN_HANDLES_MAX + 1;
    step = 3; if (sys_spawn(user_addr(a)) != E_OUT_OF_RANGE) goto done;

    /* 4-9: the write end moved in entry 0 throughout */
    sh[0] = (struct spawn_handle){ ends[1], IPC_HANDLE_MOVE, IPC_RIGHTS_SAME, SPAWN_HANDLES_MAX };
    a->handle_count = 1;
    step = 4; if (sys_spawn(user_addr(a)) != E_OUT_OF_RANGE) goto done;
    sh[0].slot = ARGS_STDOUT;
    sh[1] = (struct spawn_handle){ ends[0], IPC_HANDLE_COPY, IPC_RIGHTS_SAME, ARGS_STDOUT };
    a->handle_count = 2;
    step = 5; if (sys_spawn(user_addr(a)) != E_INVALID_ARGS) goto done;
    /* 6: checked before the image: a tampered one does not get to answer */
    sh[1].slot   = ARGS_STDIN;
    sh[1].handle = 9999;
    img[16] ^= 0xFF;
    int brc = sys_spawn(user_addr(a));
    img[16] ^= 0xFF;
    step = 6; if (brc != E_BAD_HANDLE) goto done;
    d = syscall_handle_duplicate(ends[0], HRIGHT_READ | HRIGHT_WAIT);
    sh[1].handle = d;
    step = 7; if (d <= 0 || sys_spawn(user_addr(a)) != E_ACCESS_DENIED) goto done;
    sh[1].handle = ends[0];
    sh[1].rights = HRIGHT_READ | HRIGHT_WRITE;
    step = 8; if (sys_spawn(user_addr(a)) != E_ACCESS_DENIED) goto done;
    sh[1].rights = HRIGHT_READ | HRIGHT_WAIT;
    a->handles = USER_VLIMIT;
    step = 9; if (sys_spawn(user_addr(a)) != E_BAD_ADDRESS) goto done;
    a->handles = user_addr(sh);

    /* 10: a list that passes, on an image that does not */
    img[16] ^= 0xFF;
    int rc = sys_spawn(user_addr(a));
    img[16] ^= 0xFF;
    step = 10; if (rc != CXEX_EXEC_VERIFY_FAILED) goto done;
    step = 11; if (!spv_live(oi, ends[0]) || !spv_live(oi, ends[1])) goto done;

    /* 12-13: the copied entry's handle closed after the check, before the
       take (RP_SPAWN_TAKE): refused E_BAD_HANDLE, and nothing taken - the
       moved write end is still here - nor a child or a process handle left;
       every live count as before the copy was made */
    struct live_counts lc0, lc1;
    live_take(&lc0, thread_current_pid(), 0);
    spv_victim = syscall_handle_duplicate(ends[0], HRIGHT_READ | HRIGHT_WAIT | HRIGHT_DUPLICATE);
    sh[1].handle = spv_victim;
    step = 12; if (spv_victim <= 0
                   || race_arm(RP_SPAWN_TAKE, thread_current_id(), 1, RACE_CALL, spv_close, 0) != 0) goto done;
    rc = sys_spawn(user_addr(a));
    uint32_t arrived = race_arrivals(RP_SPAWN_TAKE);
    race_release(RP_SPAWN_TAKE);
    sh[1].handle = ends[0];
    if (!arrived) { klog("KTEST", SEV_FAIL, "spawn take: point not reached"); goto done; }
    if (rc != E_BAD_HANDLE) { klog("KTEST", SEV_FAIL, "spawn take: not E_BAD_HANDLE"); goto done; }
    step = 13; if (!spv_live(oi, ends[1])) { klog("KTEST", SEV_FAIL, "spawn take: a handle was taken"); goto done; }
    live_take(&lc1, thread_current_pid(), 0);
    if (live_diff(&lc0, &lc1, 1) != 0) { klog("KTEST", SEV_FAIL, "spawn take: left something"); goto done; }

    /* 14: it runs and exits 0; the moved write end has left this table, the
       copied read end has not */
    ph = sys_spawn(user_addr(a));
    step = 14; if (ph <= 0 || syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0) != E_OK
                   || spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) != (int)sizeof *pi
                   || pi->ended != PROC_EXITED || pi->code != 0) goto done;
    step = 15; if (spv_live(oi, ends[1]) || !spv_live(oi, ends[0])) goto done;

    /* 16: what it printed is in the pipe; then 0, the write end closed with it */
    int n = syscall_file_read(ends[0], user_addr(buf), 255);
    step = 16; if (n < (int)sizeof hello - 1) goto done;
    for (uint32_t i = 0; i < sizeof hello - 1; i++) if (buf[i] != hello[i]) goto done;
    step = 17; if (syscall_file_read(ends[0], user_addr(buf), 255) != 0) goto done;
    step = 0;

done:
    race_release(RP_SPAWN_TAKE);
    a->handles = 0;
    a->handle_count = 0;
    if (ph > 0) htab_close(tab, ph);
    if (d > 0)  htab_close(tab, d);
    if (spv_victim > 0) htab_close(tab, spv_victim);   /* not closed if the point was not reached */
    if (ends[0] > 0) htab_close(tab, ends[0]);
    if (step != 0 && ends[1] > 0) htab_close(tab, ends[1]);   /* moved on a pass */
    return step;
}

/* One spawn of hi.xuex asking for `ask`, waited for; the grants its
   process held, read from the record its handle keeps, or ~0 if it did
   not run and end. */
static uint32_t spv_caps(struct spawn_args *a, struct object_info_args *oi, uint32_t ask) {
    struct htab *tab = thread_htab(thread_current_id());
    a->caps = ask;
    int32_t ph = sys_spawn(user_addr(a));
    a->caps = 0;
    if (ph <= 0) return ~0u;
    uint32_t held = ~0u;
    struct kobj *o = 0;
    if (syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0) == E_OK
        && spv_live(oi, ph)
        && (o = htab_ref(tab, ph, KOBJ_PROCESS, 0, 0)) != 0)
        held = ((struct proc *)o)->caps;          /* hdr is first */
    if (o) kobj_unref(o);
    htab_close(tab, ph);
    return held;
}

/* GRANT_INPUT (1.7a): a child asked for it keeps it; a background one loses
   it, background asked for or inherited from its parent, the rest of what it
   asked for kept. The spawner holds the grants, so attenuation is not what
   drops it. 0 = pass, else the step that failed. */
static int spv_input(struct spawn_args *a, struct object_info_args *oi) {
    int me = thread_current_id();
    struct proc *p = thread_proc(me);
    uint32_t save = thread_current_caps();
    int was_bg = p->background;
    int step;
    thread_set_caps(me, GRANT_INPUT | GRANT_CONSOLE);

    step = 1; if (spv_caps(a, oi, GRANT_INPUT | GRANT_CONSOLE) != (GRANT_INPUT | GRANT_CONSOLE)) goto done;
    step = 2; if (spv_caps(a, oi, GRANT_INPUT | GRANT_CONSOLE | SPAWN_BACKGROUND) != GRANT_CONSOLE) goto done;
    p->background = 1;                            /* as the supervisor is */
    step = 3; if (spv_caps(a, oi, GRANT_INPUT | GRANT_CONSOLE) != GRANT_CONSOLE) goto done;
    step = 0;

done:
    p->background = was_bg;
    thread_set_caps(me, save);
    return step;
}

int ktest_spawn_verifies_image(void) {
    if (!cxfs_is_mounted()) return 1;                 /* nothing mounted - skip */

    int id = cxfs_resolve("/Shared/Programs/hi.xuex", 0);
    if (id < 0) return 1;                             /* nothing staged - skip */

    struct cxfs_entry e;
    if (cxfs_read_entry((uint32_t)id, &e) != 0) return 0;
    if (e.size == 0) return 0;
    if (e.size > (uint64_t)SPV_MAX_PAGES * PAGE_SIZE) {
        klog("KTEST", SEV_WARN,
             "spawn verification untested: staged image larger than the test's window");
        return 1;
    }

    uint32_t pages = ((uint32_t)e.size + PAGE_SIZE - 1) / PAGE_SIZE;

    /* One page for the args, then as many as the image needs. The frames do not
       have to be contiguous; the mapping makes them look it. */
    paddr_t frames[SPV_MAX_PAGES + 1];
    uint32_t got = 0;
    for (uint32_t i = 0; i < pages + 1; i++) {
        frames[i] = pmm_alloc();
        if (!frames[i]) break;
        if (paging_map_user(SPV_ARGS_VA + i * PAGE_SIZE, frames[i],
                            VM_WRITE) != 0) {
            pmm_free(frames[i]);
            break;
        }
        got++;
    }
    int ok = 0;
    int h  = -1;
    if (got != pages + 1) goto done;

    uint8_t *img = (uint8_t *)SPV_IMG_VA;
    if (cxfs_read_file((uint32_t)id, img, (uint32_t)e.size) != (int)e.size) goto done;

    /* An unsigned build stages an unsigned image, and admits it on purpose.
       Tampering one would still be admitted, so there is nothing to assert -
       say so rather than passing silently. */
    if (cxex_verify_self(img, (size_t)e.size) == CXEX_VERIFY_UNSIGNED) {
        klog("KTEST", SEV_WARN,
             "spawn verification untested: staged image is unsigned (dev build)");
        ok = 1;
        goto done;
    }
    if (cxex_verify_self(img, (size_t)e.size) != CXEX_VERIFY_OK) goto done;

    h = ep_create();                       /* sys_spawn needs a RECV broker handle */
    if (h < 0) goto done;

    struct spawn_args *a = (struct spawn_args *)SPV_ARGS_VA;
    a->image           = user_addr(img);
    a->image_len       = e.size;
    a->name            = 0;
    a->broker_endpoint = h;
    a->caps            = 0;                /* attenuated to nothing: caps are not the point */
    a->args            = 0;
    a->args_len        = 0;
    a->job             = 0;                /* this thread's own job */
    a->handles         = 0;
    a->handle_count    = 0;

    /* ---- the controls ----
       Distinct codes for distinct causes, which is what stops this suite from
       passing on a sys_spawn that refuses everything with one error. They also
       prove the call plumbing reaches past the early gates, so the refusal
       below is the signature check and not a malformed request. */
    a->image_len = 0;
    ok = (sys_spawn(user_addr(a)) == E_OUT_OF_RANGE);
    a->image_len = e.size;
    if (!ok) goto done;

    /* u64 lengths (ABI 10) are compared whole: the low half alone is the
       image's true size, and would pass */
    a->image_len = (1ull << 32) + e.size;
    ok = (sys_spawn(user_addr(a)) == E_OUT_OF_RANGE);
    a->image_len = e.size;
    if (!ok) goto done;
    a->args_len = 1ull << 32;              /* with args 0: a length without a blob */
    ok = (sys_spawn(user_addr(a)) == E_INVALID_ARGS);
    a->args_len = 0;
    if (!ok) goto done;

    /* a user address is compared whole too (ABI 12): the image 4 GB up is
       unmapped, and its low half alone is the image, which would pass */
    a->image = user_addr(img) + (1ull << 32);
    ok = (sys_spawn(user_addr(a)) == E_BAD_ADDRESS);
    a->image = user_addr(img);
    if (!ok) goto done;

    a->broker_endpoint = 9999;             /* no such handle */
    ok = (sys_spawn(user_addr(a)) == E_BAD_HANDLE);
    a->broker_endpoint = h;
    if (!ok) goto done;

    a->image = USER_VLIMIT;        /* past the user half: not a user pointer */
    ok = (sys_spawn(user_addr(a)) == E_BAD_ADDRESS);
    a->image = user_addr(img);
    if (!ok) goto done;

    /* ---- the finding itself ----
       One byte of the signed payload flipped. Before the fix this spawned. */
    img[16] ^= 0xFF;
    int rc = sys_spawn(user_addr(a));
    img[16] ^= 0xFF;
    ok = (rc == CXEX_EXEC_VERIFY_FAILED);
    if (!ok) goto done;

    /* ---- and the image as signed runs, as a process handle (ABI 13) ----
       hi.xuex prints (refused: caps 0) and exits 0. Waited for through the
       handle, it says so; closed, its record goes. */
    uint32_t live0 = proc_live();
    int32_t ph = sys_spawn(user_addr(a));
    struct object_info_args *oi = (struct object_info_args *)(SPV_ARGS_VA + 0x100);
    struct process_info *pi = (struct process_info *)(SPV_ARGS_VA + 0x200);
    oi->cap = sizeof *pi; oi->buf = user_addr(pi); oi->handle = ph; oi->topic = OBJINFO_PROCESS;
    ok = ph > 0 && syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0) == E_OK
         && syscall_object_info(user_addr(oi)) == (int)sizeof *pi
         && pi->ended == PROC_EXITED && pi->code == 0;
    /* With the rights the ABI promises a spawner (ABI 14 adds HRIGHT_KILL,
       ABI 15 HRIGHT_STOP). */
    struct object_basic *ob = (struct object_basic *)(SPV_ARGS_VA + 0x300);
    oi->cap = sizeof *ob; oi->buf = user_addr(ob); oi->topic = OBJINFO_BASIC;
    ok = ok && syscall_object_info(user_addr(oi)) == (int)sizeof *ob
         && ob->rights == (HRIGHT_WAIT | HRIGHT_INSPECT | HRIGHT_KILL | HRIGHT_STOP | HRIGHT_DUPLICATE);
    if (ph > 0) htab_close(thread_htab(thread_current_id()), ph);
    ok = ok && proc_live_settles(live0);

    /* ---- and in a job (ABI 16) ---- */
    if (ok) {
        int step = spv_in_job(a, oi);
        if (step) {
            klog_u32("KTEST", SEV_ERR, "spawn into a job failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
            ok = 0;
        }
        ok = ok && proc_live_settles(live0);
    }

    /* ---- with handles named (ABI 27) ---- */
    if (ok) {
        int step = spv_handles(a, oi, img);
        if (step) {
            klog_u32("KTEST", SEV_ERR, "spawn with handles failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
            ok = 0;
        }
        ok = ok && proc_live_settles(live0);
    }

    /* ---- the keyboard's grant, foreground and background (1.7a) ---- */
    if (ok) {
        int step = spv_input(a, oi);
        if (step) {
            klog_u32("KTEST", SEV_ERR, "spawn input grant failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
            ok = 0;
        }
        ok = ok && proc_live_settles(live0);
    }

done:
    if (h >= 0) htab_close(thread_htab(thread_current_id()), h);
    for (uint32_t i = 0; i < got; i++) {
        paging_unmap(SPV_ARGS_VA + i * PAGE_SIZE);
        pmm_free(frames[i]);
    }
    return ok;
}

/* ====================================================================
 * The shell from the disk, driven through its streams (1.4c)
 * ====================================================================
 * /System/Programs/shell.xsex started as a launcher would script it: a pipe
 * holding two lines in ARGS_STDIN, a pipe's write end in ARGS_STDOUT.
 *   run hi           hi writes to the shell's output, its slot 1 copied
 *   run hi | upper   hi's output reaches upper through a pipe the shell made
 * Then the input ends, and so does the shell, with exit 0. The shell holds
 * only GRANT_SPAWN (SYS_EXEC_PATH needs it, for this thread too) and its
 * programs nothing, so the console refuses them all: each byte checked here
 * came through the pipes. A shell that never ends is killed at the deadline,
 * so a broken one is red at its step, not a hung boot.
 * The deadline is long because the disk is slow in virtual time: verify-boot
 * runs QEMU with -icount shift=6,sleep=off, every instruction 64 ns, and the
 * ATA driver polls. Loading the shell, hi twice and upper took 246 s of it
 * (measured); 60 s ran out before the first line was done. A hang that
 * idles reaches the deadline at once, since the clock jumps to it.
 * ==================================================================== */

#define SHP_VA   0x00900000u                  /* one user page, as above */
#define SHP_BUF  0x800u                       /* what is kept of the output */

/* How many times `s` occurs in the n bytes at `out`. */
static uint32_t shp_count(const char *out, uint32_t n, const char *s) {
    uint32_t k = 0, len = 0;
    while (s[len]) len++;
    for (uint32_t i = 0; i + len <= n; i++) {
        uint32_t j = 0;
        while (j < len && out[i + j] == s[j]) j++;
        if (j == len) k++;
    }
    return k;
}

int ktest_shell_pipeline(void) {
    if (!cxfs_is_mounted()) return 1;                               /* nothing mounted - skip */
    if (cxfs_resolve("/System/Programs/shell.xsex", 0) < 0) return 1;   /* nothing staged - skip */

    paddr_t frame = pmm_alloc();
    if (!frame) return 0;
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }

    struct spawn_args *a           = (struct spawn_args *)SHP_VA;
    struct object_info_args *oi    = (struct object_info_args *)(SHP_VA + 0x100);
    struct process_info *pi        = (struct process_info *)(SHP_VA + 0x200);
    char *path                     = (char *)(SHP_VA + 0x300);
    int32_t *in                    = (int32_t *)(SHP_VA + 0x380);
    int32_t *out                   = (int32_t *)(SHP_VA + 0x388);
    struct spawn_handle *sh        = (struct spawn_handle *)(SHP_VA + 0x390);
    char *script                   = (char *)(SHP_VA + 0x400);
    char *buf                      = (char *)(SHP_VA + 0x800);
    static const char shell[] = "/System/Programs/shell.xsex";
    static const char lines[] = "run hi\nrun hi | upper\n";
    struct htab *tab = thread_htab(thread_current_id());
    int32_t ph = -1;
    uint32_t got = 0;
    in[0] = in[1] = out[0] = out[1] = -1;
    uint32_t caps = thread_current_caps();
    thread_set_caps(thread_current_id(), GRANT_SPAWN);
    int step;

    for (uint32_t i = 0; i < sizeof shell; i++) path[i] = shell[i];
    for (uint32_t i = 0; i < sizeof lines; i++) script[i] = lines[i];

    /* 1: the input written whole and its writer closed, so it ends */
    step = 1; if (syscall_pipe_create(0, user_addr(in)) != E_OK || syscall_pipe_create(0, user_addr(out)) != E_OK
                  || syscall_file_write(in[1], user_addr(script), sizeof lines - 1) != (int)sizeof lines - 1) goto done;
    htab_close(tab, in[1]); in[1] = -1;

    /* 2: started, with the two ends moved in */
    sh[0] = (struct spawn_handle){ in[0],  IPC_HANDLE_MOVE, IPC_RIGHTS_SAME, ARGS_STDIN };
    sh[1] = (struct spawn_handle){ out[1], IPC_HANDLE_MOVE, IPC_RIGHTS_SAME, ARGS_STDOUT };
    a->image = 0; a->image_len = 0; a->name = user_addr(path);
    a->broker_endpoint = -1; a->caps = GRANT_SPAWN; a->args = 0; a->args_len = 0; a->job = 0;
    a->handles = user_addr(sh); a->handle_count = 2;
    ph = syscall_exec_path(user_addr(path), user_addr(a));
    step = 2;
    if (ph <= 0) {
        klog_u32("KTEST", SEV_ERR, "the shell's start refused, code -", (uint32_t)-ph, LOG_COLOR_VALUE, "");
        goto done;
    }
    in[0] = out[1] = -1;                          /* the shell's now */

    /* 3: its output until every writer has gone (the shell, and the copies
       it gave hi and upper), kept up to SHP_BUF bytes */
    uint64_t deadline = timer_now_ns() + 600000 * TIMER_NS_PER_TICK;
    step = 3;
    for (;;) {
        if (syscall_object_wait(out[0], SIGNAL_PIPE_READABLE | SIGNAL_PIPE_PEER_CLOSED, deadline, 0) != E_OK) goto done;
        uint32_t room = SHP_BUF - got;
        int n = syscall_file_read(out[0], user_addr(room ? buf + got : buf), room ? room : SHP_BUF);
        if (n < 0) goto done;
        if (n == 0) break;
        if (room) got += (uint32_t)n;
    }

    /* 4: the shell ended at the end of its input, exit 0 */
    step = 4; if (syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, deadline, 0) != E_OK
                  || spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) != (int)sizeof *pi
                  || pi->ended != PROC_EXITED || pi->code != 0) goto done;
    /* 5: `run hi`: hi wrote to the shell's output */
    step = 5; if (shp_count(buf, got, "hi - loaded from disk") != 1) goto done;
    /* 6: `run hi | upper`: through upper, and only through it */
    step = 6; if (shp_count(buf, got, "HI - LOADED FROM DISK") != 1) goto done;
    /* 7: three programs reported, each exit 0 */
    step = 7; if (shp_count(buf, got, "): exited 0") != 3 || shp_count(buf, got, "upper (pid ") != 1) goto done;
    /* 8: lines from a pipe are not echoed: they are not typing */
    step = 8; if (shp_count(buf, got, "run hi") != 0) goto done;
    step = 0;

done:
    if (step != 0) {
        klog_u32("KTEST", SEV_ERR, "shell through its streams failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
        if (ph > 0) (void)syscall_process_kill(ph);
    }
    if (ph > 0) htab_close(tab, ph);
    for (int i = 0; i < 2; i++) {
        if (in[i] > 0)  htab_close(tab, in[i]);
        if (out[i] > 0) htab_close(tab, out[i]);
    }
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    return step == 0;
}

/*
 * /Shared/Programs/threads.xuex (roadmap 1.5a), run three times from disk,
 * for what only a process's end shows (the calls are xtest.xuex's, below):
 *   threads         exits 0 through its last worker: the first thread
 *                   ended itself with 99
 *   threads exit    a worker's SYS_EXIT ends it PROC_EXITED 42, its first
 *                   thread blocked in a join with no deadline
 *   threads crash   a worker runs into its stack's guard page: PROC_CRASHED,
 *                   a page fault, the one fault, and the first thread ended
 * Each load is a disk read under icount, so the deadline is long (1.4c).
 */
static int tht_run(struct spawn_args *a, struct object_info_args *oi, struct process_info *pi,
                   char *path, char *args, const char *mode, uint32_t mode_len) {
    struct htab *tab = thread_htab(thread_current_id());
    for (uint32_t i = 0; i < mode_len; i++) args[i] = mode[i];
    a->image = 0; a->image_len = 0; a->name = user_addr(path);
    a->broker_endpoint = -1; a->caps = 0; a->job = 0;
    a->args = mode_len ? user_addr(args) : 0; a->args_len = mode_len;
    a->handles = 0; a->handle_count = 0;
    uint32_t live0 = proc_live();
    int32_t ph = syscall_exec_path(user_addr(path), user_addr(a));
    if (ph <= 0) {
        klog_u32("KTEST", SEV_ERR, "program from disk refused, code -", (uint32_t)-ph, LOG_COLOR_VALUE, "");
        return 0;
    }
    uint64_t deadline = timer_now_ns() + 300000 * TIMER_NS_PER_TICK;
    int ok = syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, deadline, 0) == E_OK
          && spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) == (int)sizeof *pi;
    if (!ok) (void)syscall_process_kill(ph);
    htab_close(tab, ph);
    /* Its record is gone too: reaped on the CPU that ran it, which may trail
       the end it signalled (1.9e4b). Left counted, the next test's baseline
       took it in and then saw it go (the X runner's step 5). */
    if (!proc_live_settles(live0)) {
        klog("KTEST", SEV_ERR, "program from disk: its process outlived it");
        ok = 0;
    }
    return ok;
}

int ktest_threads(void) {
    if (!cxfs_is_mounted()) return 1;                                   /* nothing mounted - skip */
    if (cxfs_resolve("/Shared/Programs/threads.xuex", 0) < 0) return 1;  /* nothing staged - skip */

    paddr_t frame = pmm_alloc();
    if (!frame) return 0;
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }

    struct spawn_args *a        = (struct spawn_args *)SHP_VA;
    struct object_info_args *oi = (struct object_info_args *)(SHP_VA + 0x100);
    struct process_info *pi     = (struct process_info *)(SHP_VA + 0x200);
    char *path                  = (char *)(SHP_VA + 0x300);
    char *args                  = (char *)(SHP_VA + 0x400);
    static const char prog[] = "/Shared/Programs/threads.xuex";
    uint32_t caps = thread_current_caps();
    thread_set_caps(thread_current_id(), GRANT_SPAWN);
    for (uint32_t i = 0; i < sizeof prog; i++) path[i] = prog[i];
    int step;

    /* 1: the process ended with its last thread's code: 0, not the first
       thread's 99 */
    uint32_t f0 = usermode_faults();
    step = 1; if (!tht_run(a, oi, pi, path, args, "", 0)) goto done;
    if (pi->ended != PROC_EXITED || pi->code != 0) {
        klog_u32("KTEST", SEV_ERR, "threads: ended ", pi->ended, LOG_COLOR_VALUE, "");
        klog_u32("KTEST", SEV_ERR, "threads: code ", (uint32_t)pi->code, LOG_COLOR_VALUE, "");
        goto done;
    }
    step = 2; if (usermode_faults() != f0) goto done;

    /* 3: one thread's SYS_EXIT ends them all, the blocked one too */
    static const char exit_arg[] = "exit";
    step = 3; if (!tht_run(a, oi, pi, path, args, exit_arg, sizeof exit_arg)
                  || pi->ended != PROC_EXITED || pi->code != 42) goto done;

    /* 4: a stack's guard page is a fault, and one thread's fault ends them all */
    static const char crash_arg[] = "crash";
    step = 4; if (!tht_run(a, oi, pi, path, args, crash_arg, sizeof crash_arg)
                  || pi->ended != PROC_CRASHED || pi->vector != 14) goto done;
    step = 5; if (usermode_faults() != f0 + 1) goto done;
    step = 0;

done:
    if (step != 0)
        klog_u32("KTEST", SEV_ERR, "user threads failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    return step == 0;
}

/* A changed image is verified again (2.8a′4b, cpu/vcache.h).
 *
 * End to end, through SYS_EXEC_PATH: a launch by path remembers an image it
 * verified, the next launch of the same file is told it is known (and does
 * not hash it again), and once one byte of the file has been changed a launch
 * is refused - the cache must have forgotten it, or the changed bytes would
 * run on the strength of the old verdict. A copy of threads.xuex, so nothing
 * another test launches is touched.
 *
 *   1 the copy runs   2 that launch verified it   3 it runs again
 *   4 and that launch knew it   5 a byte changed: refused
 *   6 refused again, and neither refusal was "known" (a refused image is
 *     never remembered as intact)   7 the byte put back: it runs, verified
 *     afresh
 */
#if CXK_ALLOW_DISK_WRITE
/* Launch `path` expecting a refusal; anything that starts is ended first. */
static int vce_refused(struct spawn_args *a, char *path) {
    a->image = 0; a->image_len = 0; a->name = user_addr(path);
    a->broker_endpoint = -1; a->caps = 0; a->job = 0;
    a->args = 0; a->args_len = 0; a->handles = 0; a->handle_count = 0;
    uint32_t live0 = proc_live();
    int32_t ph = syscall_exec_path(user_addr(path), user_addr(a));
    if (ph > 0) {                     /* it ran: end it before failing */
        (void)syscall_process_kill(ph);
        (void)syscall_object_wait(ph, SIGNAL_PROCESS_ENDED,
                                  timer_now_ns() + 30000 * TIMER_NS_PER_TICK, 0);
        htab_close(thread_htab(thread_current_id()), ph);
        (void)proc_live_settles(live0);
        return 0;
    }
    return ph == E_ACCESS_DENIED;
}
#endif

int ktest_vcache_exec(void) {
    if (!cxfs_is_mounted()) return 1;                                   /* nothing mounted - skip */
    int src = cxfs_resolve("/Shared/Programs/threads.xuex", 0);
    if (src < 0) return 1;                                              /* nothing staged - skip */
#if CXK_ALLOW_DISK_WRITE
    struct cxfs_entry se;
    if (cxfs_read_entry((uint32_t)src, &se) != 0 || se.size == 0 || se.size > (1u << 20)) return 0;
    uint32_t size = (uint32_t)se.size;
    uint8_t *img = (uint8_t *)kmalloc(size);
    if (!img) return 0;
    if (cxfs_read_file((uint32_t)src, img, size) != (int)size) { kfree(img); return 0; }
    /* an unsigned build launches unsigned images and has nothing to remember */
    if (cxex_verify_self(img, size) != CXEX_VERIFY_OK) {
        klog("KTEST", SEV_WARN, "verified-image cache untested: staged image is unsigned (dev build)");
        kfree(img);
        return 1;
    }

    /* in /Temp, or the root where there is none (as ktest.c's scratch_file) */
    int tmp = cxfs_resolve("/Temp", 0);
    static const char prog_temp[] = "/Temp/kt_vc.xuex", prog_root[] = "/kt_vc.xuex";
    const char *prog = tmp >= 0 ? prog_temp : prog_root;
    uint32_t prog_len = tmp >= 0 ? sizeof prog_temp : sizeof prog_root;
    int id = cxfs_resolve(prog, 0);
    if (id < 0) id = cxfs_create_entry(tmp >= 0 ? (uint32_t)tmp : 0u, "kt_vc.xuex", CXFS_TYPE_FILE);
    if (id < 0 || cxfs_write_file((uint32_t)id, img, size) != 0) {   /* 0: all of it */
        klog("KTEST", SEV_ERR, "verified-image cache: could not write the copy");
        if (id >= 0) cxfs_delete_entry((uint32_t)id);
        kfree(img);
        return 0;
    }

    paddr_t frame = pmm_alloc();
    if (!frame) { cxfs_delete_entry((uint32_t)id); kfree(img); return 0; }
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) {
        pmm_free(frame); cxfs_delete_entry((uint32_t)id); kfree(img); return 0;
    }
    struct spawn_args *a        = (struct spawn_args *)SHP_VA;
    struct object_info_args *oi = (struct object_info_args *)(SHP_VA + 0x100);
    struct process_info *pi     = (struct process_info *)(SHP_VA + 0x200);
    char *path                  = (char *)(SHP_VA + 0x300);
    char *args                  = (char *)(SHP_VA + 0x400);
    for (uint32_t i = 0; i < prog_len; i++) path[i] = prog[i];
    uint32_t caps = thread_current_caps();
    thread_set_caps(thread_current_id(), GRANT_SPAWN);
    vcache_forget_all();
    uint32_t mid = size / 2;          /* inside the signed range, past the header */
    uint8_t orig = img[mid], flip = (uint8_t)(img[mid] ^ 0xFF);
    int step;

    uint32_t h0 = vcache_hits();
    step = 1; if (!tht_run(a, oi, pi, path, args, "", 0) || pi->ended != PROC_EXITED || pi->code != 0) goto done;
    step = 2; if (vcache_hits() != h0) goto done;
    step = 3; if (!tht_run(a, oi, pi, path, args, "", 0) || pi->ended != PROC_EXITED || pi->code != 0) goto done;
    step = 4; if (vcache_hits() != h0 + 1) goto done;

    step = 5;
    if (cxfs_write_at((uint32_t)id, mid, &flip, 1) != 1) goto done;
    if (!vce_refused(a, path)) goto done;
    step = 6;
    if (!vce_refused(a, path)) goto done;
    if (vcache_hits() != h0 + 1) goto done;

    step = 7;
    if (cxfs_write_at((uint32_t)id, mid, &orig, 1) != 1) goto done;
    if (!tht_run(a, oi, pi, path, args, "", 0) || pi->ended != PROC_EXITED || pi->code != 0) goto done;
    if (vcache_hits() != h0 + 1) goto done;
    step = 0;

done:
    if (step != 0)
        klog_u32("KTEST", SEV_ERR, "verified-image cache: failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    cxfs_delete_entry((uint32_t)id);
    kfree(img);
    return step == 0;
#else
    return 1;
#endif
}

/*
 * /Shared/Programs/futex.xuex (roadmap 1.5b2), run once from disk: SYS_EXIT
 * with a worker waiting on a word ends it PROC_EXITED 43, and the waiter is
 * gone from the futex queues with its thread. The calls and std/sync.xfxn
 * are xtest.xuex's (below).
 */
int ktest_futex(void) {
    if (!cxfs_is_mounted()) return 1;                                 /* nothing mounted - skip */
    if (cxfs_resolve("/Shared/Programs/futex.xuex", 0) < 0) return 1;  /* nothing staged - skip */

    paddr_t frame = pmm_alloc();
    if (!frame) return 0;
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }

    struct spawn_args *a        = (struct spawn_args *)SHP_VA;
    struct object_info_args *oi = (struct object_info_args *)(SHP_VA + 0x100);
    struct process_info *pi     = (struct process_info *)(SHP_VA + 0x200);
    char *path                  = (char *)(SHP_VA + 0x300);
    char *args                  = (char *)(SHP_VA + 0x400);
    static const char prog[] = "/Shared/Programs/futex.xuex";
    uint32_t caps = thread_current_caps();
    thread_set_caps(thread_current_id(), GRANT_SPAWN);
    for (uint32_t i = 0; i < sizeof prog; i++) path[i] = prog[i];
    int step;

    /* 1-2: a waiter's process ends: it leaves the queue */
    uint32_t f0 = usermode_faults();
    uint32_t w0 = futex_waiting();
    step = 1; if (!tht_run(a, oi, pi, path, args, "", 0)
                  || pi->ended != PROC_EXITED || pi->code != 43) goto done;
    step = 2; if (futex_waiting() != w0 || usermode_faults() != f0) goto done;
    step = 0;

done:
    if (step != 0)
        klog_u32("KTEST", SEV_ERR, "futex failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    return step == 0;
}

/*
 * /Shared/Programs/xtest.xuex (roadmap 1.5d2): the X tests, each reported as
 * a self-test of its own. The runner (os/std/test.xfxn) writes tagged lines
 * to the pipe in its ARGS_STDOUT:
 *   @xtest case <i> <name> <ms>, for every test and its deadline, before any
 *     runs
 *   @xtest start <i>, before test i runs
 *   @xtest result <i> pass|fail|hung <code>
 *   @xtest skip <i>, in place of start and result, in a narrowed boot, or
 *     for a test of another part
 *   @xtest end <passed> <total>
 *   @xtest limit <name> <used> <size>, a fixed limit's use (limits2), at any
 *     time: passed on as an @ktest limit line, as are the run's own two
 *     (its tests against XT_MAX, its time against the deadline)
 * A boot `cxk verify-boot` asked to run part k of n (limits3a,
 * crashlog_xpart) gives the runner "<k>" "<n>" as its arguments. Each test
 * goes to the part whose deadlines add up to least so far (xt_deal): the
 * runner runs part k's and skips the rest, which the other parts' boots
 * run. Starting one of those fails the run.
 * Each result is reported as it arrives, "x: <name>". A test that never got
 * one (the process crashed in it, or the run stopped at a hang before it)
 * is reported failed at the end, in its place, so a red boot has the same
 * tests as a green one. Then one more: the runner ran by the rules and
 * ended cleanly - exit 0, no fault, no futex waiter or process left behind.
 * Lines that are not "@xtest" are the tests' own output, and ignored.
 * The program is not trusted to be well formed: a line out of order or
 * malformed fails that last test, never the kernel.
 * The deadline is long for the disk under icount (1.4c); each test has its
 * own, kept by the runner, well inside it.
 */

#define XT_MAX     200                /* tests one run may name (160 until 2.8c5d2b) */
#define XT_NAME    47                 /* bytes of a name kept (test.xfxn's TEST_NAME_MAX) */
#define XT_LINE    160
#define XT_DEADLINE_MS 2400000u       /* the whole run's, in guest ms (ktest_xtests) */

struct xt_run {
    int (*report)(const char *, int);
    int total, passed;
    uint32_t cases;                   /* named so far */
    uint32_t next;                    /* the next test whose result is due */
    int32_t  started;                 /* the test running, or -1 */
    int      ended;                   /* an end line, agreeing, was read */
    int      bad;                     /* a line broke the rules */
    char     line[XT_LINE];
    uint32_t len;
    int      overlong;
    uint32_t part_k, part_n;          /* this boot's part of the run (limits3a), or 0 0: all */
    uint64_t dealt[XCRL_XPART_PARTS]; /* each part's deadlines so far, in ms */
};

static uint8_t xt_part[XT_MAX];       /* the part each test was dealt to, from 0 */

/* Deal test i, whose deadline is ms, to a part: the one whose tests'
   deadlines add up to least so far, the lowest on a tie. The runner deals
   them the same way (test.xfxn, test_in_part); this is the kernel's own
   reckoning, from the case lines, that it holds the runner to. */
static void xt_deal(struct xt_run *r, uint32_t i, uint32_t ms) {
    uint32_t p = 0;
    for (uint32_t j = 1; j < r->part_n; j++)
        if (r->dealt[j] < r->dealt[p]) p = j;
    if (r->part_n) r->dealt[p] += ms;
    xt_part[i] = (uint8_t)p;
}

/* Whether test i is in this boot's part. */
static int xt_in_part(const struct xt_run *r, uint32_t i) {
    return !r->part_n || xt_part[i] == r->part_k - 1;
}

static char xt_names[XT_MAX][3 + XT_NAME + 1];   /* "x: " + name + NUL */

/* A field holding only decimal digits -> its value, or -1. */
static int64_t xt_num(const char *s) {
    if (!*s) return -1;
    int64_t v = 0;
    for (; *s; s++) {
        if (*s < '0' || *s > '9' || v > 100000000) return -1;
        v = v * 10 + (*s - '0');
    }
    return v;
}

static int xt_is(const char *a, const char *b) {
    while (*a && *a == *b) { a++; b++; }
    return *a == *b;
}

static void xt_bad(struct xt_run *r, const char *why) {
    if (!r->bad) klog("KTEST", SEV_ERR, why);
    r->bad = 1;
}

/* One whole line, NUL-terminated in r->line. */
static void xt_line(struct xt_run *r) {
    static const char tag[] = "@xtest\t";
    for (uint32_t i = 0; i < sizeof tag - 1; i++)
        if (r->line[i] != tag[i]) return;                 /* the tests' own output */
    char *f[5];
    uint32_t n = 0;
    char *p = r->line + sizeof tag - 1;
    f[n++] = p;
    for (; *p; p++)
        if (*p == '\t') {
            if (n == 5) { xt_bad(r, "x tests: a line with too many fields"); return; }
            *p = 0; f[n++] = p + 1;
        }
    int64_t i = n > 1 ? xt_num(f[1]) : -1;

    if (xt_is(f[0], "case") && n == 4) {
        int64_t ms = xt_num(f[3]);
        if (ms <= 0) { xt_bad(r, "x tests: a case with no deadline"); return; }
        if (i != (int64_t)r->cases || r->cases == XT_MAX || r->next || r->started >= 0)
            { xt_bad(r, "x tests: a case out of order"); return; }
        char *d = xt_names[r->cases];
        d[0] = 'x'; d[1] = ':'; d[2] = ' ';
        uint32_t k = 0;
        for (; f[2][k] && k < XT_NAME; k++) {
            char c = f[2][k];
            d[3 + k] = (c >= 0x20 && c < 0x7F) ? c : '?';
        }
        d[3 + k] = 0;
        if (k == 0) { xt_bad(r, "x tests: a case with no name"); return; }
        /* A name cut short, or one another test has, would be reported as
           a test it is not, and ktest.only could not name it: a narrowed
           boot skipped such a test while saying "3 passed" (2.8c5d). */
        if (f[2][k]) {
            klog("KTEST", SEV_ERR, d);
            xt_bad(r, "x tests: a case name longer than XT_NAME (47) bytes");
            return;
        }
        for (uint32_t j = 0; j < r->cases; j++)
            if (xt_is(xt_names[j], d)) {
                klog("KTEST", SEV_ERR, d);
                xt_bad(r, "x tests: two cases with one name");
                return;
            }
        xt_deal(r, r->cases, (uint32_t)ms);
        r->cases++;
    } else if (xt_is(f[0], "start") && n == 2) {
        if (i != (int64_t)r->next || i >= (int64_t)r->cases || r->started >= 0)
            { xt_bad(r, "x tests: a start out of order"); return; }
        /* another part's: run here too, it would pass twice in the merge */
        if (!xt_in_part(r, (uint32_t)i))
            { xt_bad(r, "x tests: a start of a test outside this boot's part"); return; }
        r->started = (int32_t)i;
    } else if (xt_is(f[0], "result") && n == 4) {
        if (i < 0 || i != r->started) { xt_bad(r, "x tests: a result out of order"); return; }
        int ok = xt_is(f[2], "pass") && xt_is(f[3], "0");
        if (!ok) {
            klog("KTEST", SEV_ERR, xt_names[i]);
            if (xt_is(f[2], "hung")) {
                klog("KTEST", SEV_ERR, "  hung: still running at its deadline");
            } else {
                int64_t c = xt_num(f[3]);
                if (c >= 0) klog_u32("KTEST", SEV_ERR, "  failed at step ", (uint32_t)c, LOG_COLOR_VALUE, "");
                else        klog("KTEST", SEV_ERR, "  failed: a negative code (-E_*), or none");
            }
        }
        r->total++;
        r->passed += r->report(xt_names[i], ok);
        r->next++;
        r->started = -1;
    } else if (xt_is(f[0], "skip") && n == 2) {
        /* a narrowed boot (ktest.h): the runner read ktest.only as the
           kernel did, and may leave out only what it lets go */
        if (i != (int64_t)r->next || i >= (int64_t)r->cases || r->started >= 0)
            { xt_bad(r, "x tests: a skip out of order"); return; }
        /* or another part's (limits3a): run in the boot whose part it is */
        if (xt_in_part(r, (uint32_t)i) && ktest_wanted(xt_names[i]))
            { xt_bad(r, "x tests: a skip of a test ktest.only names"); return; }
        ktest_skip(xt_names[i]);
        r->next++;
    } else if (xt_is(f[0], "limit") && n == 4) {
        /* a name as a case's is, so that one cut or garbled is refused, not
           read as a figure of another limit */
        int64_t used = xt_num(f[2]), size = xt_num(f[3]);
        uint32_t k = 0;
        while (f[1][k] && f[1][k] >= 0x20 && f[1][k] < 0x7F && k <= XT_NAME) k++;
        if (k == 0 || k > XT_NAME || f[1][k] || used < 0 || size <= 0)
            { xt_bad(r, "x tests: a limit line it cannot read"); return; }
        ktest_limit(f[1], (uint32_t)used, (uint32_t)size);
    } else if (xt_is(f[0], "end") && n == 3) {
        int64_t passed = xt_num(f[1]), total = xt_num(f[2]);
        if (r->started >= 0 || r->next != r->cases || total != (int64_t)r->cases
            || passed != (int64_t)r->passed || r->ended)
            { xt_bad(r, "x tests: an end line that disagrees"); return; }
        r->ended = 1;
    } else {
        xt_bad(r, "x tests: a line it does not know");
    }
}

/* n bytes of output, split into lines. */
static void xt_feed(struct xt_run *r, const char *b, uint32_t n) {
    for (uint32_t k = 0; k < n; k++) {
        char c = b[k];
        if (c == '\n') {
            r->line[r->len] = 0;
            if (r->overlong) {
                if (r->line[0] == '@') xt_bad(r, "x tests: a line too long");
            } else {
                xt_line(r);
            }
            r->len = 0; r->overlong = 0;
        } else if (r->len < XT_LINE - 1) {
            r->line[r->len++] = c;
        } else {
            r->overlong = 1;
        }
    }
}

/* Whether the screen at (x, y) is clearly red over blue (warm), or blue over
   red: how the display server test tells background 1 from the gradient. */
static int ds_warm(uint32_t x, uint32_t y, int warm) {
    uint32_t p = fb_test_screen_pixel(x, y), r, b;
    if (fb_bpp() == 32) { r = (p >> 16) & 255; b = p & 255; }
    else                { r = ((p >> 11) & 31) << 3; b = (p & 31) << 3; }
    return warm ? r > b + 40 : b > r + 40;
}

int ktest_display_server(void) {
    if (!fb_active()) return 1;
    static const char prog[] = "/Shared/Programs/displayd.xuex";
    static const char ds_args[] = "displayd\0--empty";   /* both NULs count */
    if (cxfs_resolve(prog, 0) < 0) return 1;       /* nothing staged - skip */
    paddr_t frame = pmm_alloc();
    if (!frame) return 0;
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }
    struct spawn_args *a        = (struct spawn_args *)SHP_VA;
    struct object_info_args *oi = (struct object_info_args *)(SHP_VA + 0x100);
    struct process_info *pi     = (struct process_info *)(SHP_VA + 0x200);
    char *path                  = (char *)(SHP_VA + 0x300);
    char *argv                  = (char *)(SHP_VA + 0x380);
    struct htab *tab = thread_htab(thread_current_id());
    uint32_t caps = thread_current_caps();
    uint32_t want = GRANT_SPAWN | GRANT_ENDPOINT | GRANT_FRAMEBUFFER | GRANT_INPUT | GRANT_CONSOLE | GRANT_DISK;
    thread_set_caps(thread_current_id(), want);
    for (uint32_t i = 0; i < sizeof prog; i++) path[i] = prog[i];
    for (uint32_t i = 0; i < sizeof ds_args; i++) argv[i] = ds_args[i];
    uint32_t live0 = proc_live();
    int32_t ph = -1;
    int step;

    a->image = 0; a->image_len = 0; a->name = user_addr(path);
    a->broker_endpoint = -1; a->caps = want; a->job = 0;
    a->args = user_addr(argv); a->args_len = sizeof ds_args;
    a->handles = 0; a->handle_count = 0;
    ph = syscall_exec_path(user_addr(path), user_addr(a));
    step = 1; if (ph <= 0) goto done;

    /* 2: it has the screen and the keys */
    uint64_t deadline = timer_now_ns() + 300000 * TIMER_NS_PER_TICK;
    step = 2;
    while (!(input_held() && fb_screen_held())) {
        if (timer_now_ns() > deadline) goto done;
        if (syscall_dispatch(SYS_SLEEP, 10, 0, 0, 0, 0) != E_OK) goto done;
    }

    /* 7: the desktop is background 1, the mountain at dawn: an orange sky
       over blue ridges. The gradient it falls back to is blue over red
       everywhere, and the console behind it is neither. */
    {
        uint64_t until = timer_now_ns() + 300000 * TIMER_NS_PER_TICK;
        uint32_t w = fb_width(), h = fb_height();
        step = 7;
        while (!(ds_warm(w / 2, h * 5 / 100, 1) && ds_warm(w / 8, h * 95 / 100, 0))) {
            if (timer_now_ns() > until) goto done;
            if (syscall_dispatch(SYS_SLEEP, 10, 0, 0, 0, 0) != E_OK) goto done;
        }
    }
    deadline = timer_now_ns() + 300000 * TIMER_NS_PER_TICK;   /* the picture took its time */

    /* 6: the combination, from the drivers' entry point, puts the system's
       screen on the real screen: its colour in a corner no row is drawn in */
    keyboard_attention();
    {
        uint32_t want = fb_rgb(0x14, 0x28, 0x3C) & 0xFFFFFF;    /* WM_TS_COL_SYSTEM */
        uint64_t until = timer_now_ns() + 60000 * TIMER_NS_PER_TICK;
        step = 6;
        while ((fb_test_screen_pixel(fb_width() - 1, fb_height() - 1) & 0xFFFFFF) != want) {
            if (timer_now_ns() > until) goto done;
            if (syscall_dispatch(SYS_SLEEP, 10, 0, 0, 0, 0) != E_OK) goto done;
        }
    }
    /* Esc, and the windows have the keys again */
    keyboard_inject(27);

    /* 3: a key and a click at the drivers' entry points, then Ctrl+Alt+F2 */
    mouse_inject(1, 1, 1);
    mouse_inject(0, 0, 0);
    keyboard_inject('x');
    keyboard_inject_key(KC_F2, KEYMOD_CTRL | KEYMOD_ALT);
    step = 3; if (syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, deadline, 0) != E_OK) goto done;
    /* 4: it ended as it was asked to */
    step = 4; if (spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) != (int)sizeof *pi
                  || pi->ended != PROC_EXITED || pi->code != 0) goto done;
    /* 5: everything back, its two clients gone with it */
    htab_close(tab, ph);
    ph = -1;
    /* The server painted its system screen, so it has a screen's worth of
       pages to give back: longer than one settle under icount, not forever. */
    step = 5;
    int settled = 0;
    for (int i = 0; i < 10 && !settled; i++) settled = proc_live_settles(live0);
    if (!settled || input_held() || fb_screen_held()) goto done;
    step = 0;

done:
    if (step != 0)
        klog_u32("KTEST", SEV_ERR, "display server failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    if (ph > 0) {
        /* gone before the next test, which wants the screen and the keys */
        (void)syscall_process_kill(ph);
        (void)syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0);
        htab_close(tab, ph);
        (void)proc_live_settles(live0);
    }
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    return step == 0;
}

/* The boot mode record with nothing on trial while a test runs (2.8c5c2):
 * a session started on a trial's boot opens Settings to ask for the mode
 * to be kept (displayd), a window the test did not open. The record as it
 * was in saved: 1, or 0 with nothing changed (no record area). */
static int kt_no_trial(uint8_t saved[16]) {
    if (bootmode_save(saved) != 0) return 0;
    uint8_t blank[16] = { 0 };
    if (bootmode_restore(blank) != 0) {
        (void)bootmode_restore(saved);
        return 0;
    }
    return 1;
}

/* The record put back as saved, and read back so: 1, or 0. */
static int kt_record_back(const uint8_t saved[16]) {
    uint8_t now[16];
    if (bootmode_restore(saved) != 0 || bootmode_save(now) != 0) return 0;
    for (int i = 0; i < 16; i++) if (now[i] != saved[i]) return 0;
    return 1;
}

/* The session goes on with no window open (Aurora, 2026-12-10): displayd
   --session with one wdemo and its taskbar; Alt+F4 closes the wdemo, and
   the server is still there a while after, until Ctrl+Alt+F2 ends it. On
   a trial's boot, with the trial off the record while it runs. */
int ktest_display_session(void) {
    if (!fb_active()) return 1;
    static const char prog[] = "/Shared/Programs/displayd.xuex";
    static const char ds_args[] = "displayd\0--session\0wdemo";
    if (cxfs_resolve(prog, 0) < 0 || cxfs_resolve("/Shared/Programs/wdemo.xuex", 0) < 0
        || cxfs_resolve("/System/Programs/taskbar.xsex", 0) < 0) return 1;   /* nothing staged - skip */
    paddr_t frame = pmm_alloc();
    if (!frame) return 0;
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }
    struct spawn_args *a        = (struct spawn_args *)SHP_VA;
    struct object_info_args *oi = (struct object_info_args *)(SHP_VA + 0x100);
    struct process_info *pi     = (struct process_info *)(SHP_VA + 0x200);
    char *path                  = (char *)(SHP_VA + 0x300);
    char *argv                  = (char *)(SHP_VA + 0x380);
    struct htab *tab = thread_htab(thread_current_id());
    uint32_t caps = thread_current_caps();
    uint32_t want = GRANT_SPAWN | GRANT_ENDPOINT | GRANT_FRAMEBUFFER | GRANT_INPUT | GRANT_CONSOLE | GRANT_DISK;
    thread_set_caps(thread_current_id(), want);
    for (uint32_t i = 0; i < sizeof prog; i++) path[i] = prog[i];
    for (uint32_t i = 0; i < sizeof ds_args; i++) argv[i] = ds_args[i];
    uint32_t live0 = proc_live();
    uint32_t asked0 = keylayout_asked();
    uint32_t told0 = wallclock_offsets_told();
    int32_t ph = -1;
    int step;
    uint8_t bm_saved[16];
    int bm_off = kt_no_trial(bm_saved);

    a->image = 0; a->image_len = 0; a->name = user_addr(path);
    a->broker_endpoint = -1; a->caps = want; a->job = 0;
    a->args = user_addr(argv); a->args_len = sizeof ds_args;
    a->handles = 0; a->handle_count = 0;
    ph = syscall_exec_path(user_addr(path), user_addr(a));
    step = 1; if (ph <= 0) goto done;

    /* 2: the server, the wdemo and the taskbar are running, the server with
       the screen and the keys, having asked for the user's layout (2.8c5d3b)
       and told the kernel the hardware clock's offset (2.8c5e3a) */
    uint64_t deadline = timer_now_ns() + 300000 * TIMER_NS_PER_TICK;
    step = 2;
    while (!(input_held() && fb_screen_held() && proc_live() == live0 + 3
             && keylayout_asked() > asked0 && wallclock_offsets_told() > told0)) {
        if (timer_now_ns() > deadline) goto done;
        if (syscall_dispatch(SYS_SLEEP, 10, 0, 0, 0, 0) != E_OK) goto done;
    }

    /* 9 (2.8c5e3a): the server looks again each minute, and puts back an
       offset the kernel holds that is not the zone's (UTC here: no time
       domain is saved in a test boot), as it does at a summer-time change */
    step = 9;
    {
        if (wallclock_op(CLOCK_OP_RTC_OFFSET, 3600) != E_OK) goto done;
        uint32_t told1 = wallclock_offsets_told();
        struct clock_info ci;
        do {
            if (timer_now_ns() > deadline) goto done;
            if (syscall_dispatch(SYS_SLEEP, 10, 0, 0, 0, 0) != E_OK) goto done;
            wallclock_info(&ci);
        } while (!(wallclock_offsets_told() > told1 && ci.rtc_offset == 0));
    }

    /* 3: Alt+F4 closes the focused window, the wdemo (a panel takes no
       focus), until its process is gone (or the server with it: step 4
       sees that); again now and then, since its
       window may not be made yet */
    step = 3;
    while (proc_live() > live0 + 2) {
        if (timer_now_ns() > deadline) goto done;
        keyboard_inject_key(KC_F4, KEYMOD_ALT);
        for (int i = 0; i < 50 && proc_live() > live0 + 2; i++)
            if (syscall_dispatch(SYS_SLEEP, 10, 0, 0, 0, 0) != E_OK) goto done;
    }

    /* 4: with no window open, the server goes on: it has not ended a while
       after, and still holds the screen */
    step = 4;
    if (syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 2000 * TIMER_NS_PER_TICK, 0) != E_TIMED_OUT
        || !fb_screen_held() || !input_held()) goto done;

    /* 5: Ctrl+Alt+F2 ends it, as it was asked to */
    keyboard_inject_key(KC_F2, KEYMOD_CTRL | KEYMOD_ALT);
    step = 5; if (syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, deadline, 0) != E_OK) goto done;
    step = 6; if (spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) != (int)sizeof *pi
                  || pi->ended != PROC_EXITED || pi->code != 0) goto done;
    /* 7: everything back, the taskbar gone with it */
    htab_close(tab, ph);
    ph = -1;
    step = 7;
    int settled = 0;
    for (int i = 0; i < 10 && !settled; i++) settled = proc_live_settles(live0);
    if (!settled || input_held() || fb_screen_held()) goto done;
    step = 0;

done:
    if (step != 0)
        klog_u32("KTEST", SEV_ERR, "display session failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    if (step == 9) (void)wallclock_op(CLOCK_OP_RTC_OFFSET, 0);   /* not left as moved */
    if (ph > 0) {
        (void)syscall_process_kill(ph);
        (void)syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0);
        htab_close(tab, ph);
        (void)proc_live_settles(live0);
    }
    /* 8: the record as it was: a trial's boot is still one */
    if (bm_off && !kt_record_back(bm_saved)) {
        klog("KTEST", SEV_ERR, "display session: the boot mode record was not put back");
        step = 8;
    }
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    return step == 0;
}

/* A file in /System/KeyVault for the X tests' run (2.8c5a2a), so Settings'
 * Security page is seen to list a vault's keys, which an image never ships:
 * xtest's st_security reads the page back and requires this one on it. Its
 * bytes are no key at all, so no program's key can equal them
 * (keyvault.c compares a signer's key byte for byte): while it is there,
 * nothing is trusted that was not before. Gone again once the run ends. */
#define XT_FIXTURE_NAME "xtest-fixture.xupk"
static const char xt_fixture[] = "CXOS xtest fixture: not a key (2.8c5a2a)";
static int xt_fixture_put(void) {
    int dir = cxfs_resolve("/System/KeyVault", 0);
    if (dir < 0) return -1;
    int id = cxfs_resolve("/System/KeyVault/" XT_FIXTURE_NAME, 0);
    if (id < 0) id = cxfs_create_entry((uint32_t)dir, XT_FIXTURE_NAME, CXFS_TYPE_FILE);
    if (id < 0) return -1;
    if (cxfs_write_file((uint32_t)id, (const uint8_t *)xt_fixture, sizeof xt_fixture - 1) != 0) {
        cxfs_delete_entry((uint32_t)id);
        return -1;
    }
    return id;
}

/* The boot mode record as a trial's boot leaves it (2.8c5c2): this boot's
 * own mode on trial, to go back to another the firmware offers. Settings'
 * Display page is then seen to ask for the mode to be kept and to keep it
 * (xtest's st_display), which only a trial's boot can show. The record as
 * it was is in saved, put back once the run ends: 1, or 0 with nothing
 * changed (no record area, no framebuffer, or the disk refused). */
static int xt_trial_put(uint8_t saved[16]) {
    const struct cxk_boot_info *b = cxbi();
    if (!b->fb_addr || bootmode_save(saved) != 0) return 0;
    uint32_t ow = 0, oh = 0;
    for (uint32_t i = 0; i < cxbi_mode_count() && !ow; i++)
        if (cxbi_mode(i)->width != b->fb_width || cxbi_mode(i)->height != b->fb_height) {
            ow = cxbi_mode(i)->width;
            oh = cxbi_mode(i)->height;
        }
    uint8_t s[BM_SECTOR];
    struct cxk_boot_mode t = { CXBM_MAGIC, CXBM_VERSION, CXBM_TRYING, (uint16_t)b->fb_width,
                               (uint16_t)b->fb_height, (uint16_t)ow, (uint16_t)oh };
    bm_seal(s, &t);
    if (bootmode_restore(s) != 0) {
        (void)bootmode_restore(saved);
        return 0;
    }
    return 1;
}

int ktest_xtests(
int (*report)(const char *, int), int *total) {
    *total = 0;
    if (!cxfs_is_mounted()) return 0;                                 /* nothing mounted - skip */
    if (cxfs_resolve("/Shared/Programs/xtest.xuex", 0) < 0) return 0;  /* nothing staged - skip */
    /* A narrowed boot naming no X test and not the runner: ~700 s saved. The
       runner's own test is judged whenever it runs, as in a full boot. */
    if (!ktest_wanted_prefix("x: ") && !ktest_wanted("x tests: the runner ran cleanly")) {
        ktest_skip("x tests: the runner ran cleanly");
        return 0;
    }

    static struct xt_run r;
    r = (struct xt_run){ .report = report, .started = -1 };
    (void)crashlog_xpart(&r.part_k, &r.part_n);
    paddr_t frame = pmm_alloc();
    if (!frame) { *total = 1; return report("x tests: the runner ran cleanly", 0); }
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) {
        pmm_free(frame);
        *total = 1;
        return report("x tests: the runner ran cleanly", 0);
    }

    struct spawn_args *a        = (struct spawn_args *)SHP_VA;
    struct object_info_args *oi = (struct object_info_args *)(SHP_VA + 0x100);
    struct process_info *pi     = (struct process_info *)(SHP_VA + 0x200);
    char *path                  = (char *)(SHP_VA + 0x300);
    int32_t *out                = (int32_t *)(SHP_VA + 0x388);
    struct spawn_handle *sh     = (struct spawn_handle *)(SHP_VA + 0x390);
    char *args                  = (char *)(SHP_VA + 0x700);
    char *buf                   = (char *)(SHP_VA + 0x800);
    static const char prog[] = "/Shared/Programs/xtest.xuex";
    /* the part, as two arguments "<k>" "<n>" (test.xfxn's test_part_load);
       none: every test. Each a digit: XCRL_XPART_PARTS is 8. */
    uint32_t args_len = 0;
    if (r.part_n) {
        args[0] = (char)('0' + r.part_k); args[1] = 0;
        args[2] = (char)('0' + r.part_n); args[3] = 0;
        args_len = 4;
    }
    struct htab *tab = thread_htab(thread_current_id());
    uint32_t caps = thread_current_caps();
    thread_set_caps(thread_current_id(), GRANT_SPAWN | GRANT_ENDPOINT | GRANT_DISK);
    int fixture = xt_fixture_put();
    if (fixture < 0) klog("KTEST", SEV_ERR, "x tests: could not put the key vault's fixture");
    uint8_t bm_saved[16];
    int trial = xt_trial_put(bm_saved);
    for (uint32_t i = 0; i < sizeof prog; i++) path[i] = prog[i];
    out[0] = out[1] = -1;
    int32_t ph = -1;
    uint32_t f0 = usermode_faults(), w0 = futex_waiting(), live0 = proc_live();
    uint32_t ended = 0, code = 0, vector = 0;          /* how the runner ended, once known */
    int step;

    /* 1: started, with a pipe's write end for its output */
    step = 1; if (syscall_pipe_create(0, user_addr(out)) != E_OK) goto done;
    sh[0] = (struct spawn_handle){ out[1], IPC_HANDLE_MOVE, IPC_RIGHTS_SAME, ARGS_STDOUT };
    a->image = 0; a->image_len = 0; a->name = user_addr(path);
    /* GRANT_SPAWN: the window tests start real clients; GRANT_DISK: the
       locale tests read /System/Locale, as the display server does (2.8a4) */
    a->broker_endpoint = -1; a->caps = GRANT_SPAWN | GRANT_ENDPOINT | GRANT_DISK; a->job = 0;
    a->args = args_len ? user_addr(args) : 0; a->args_len = args_len;
    a->handles = user_addr(sh); a->handle_count = 1;
    ph = syscall_exec_path(user_addr(path), user_addr(a));
    if (ph <= 0) {
        klog_u32("KTEST", SEV_ERR, "x tests: the runner's start refused, code -", (uint32_t)-ph, LOG_COLOR_VALUE, "");
        goto done;
    }
    out[1] = -1;                                       /* the runner's now */

    /* 2: its lines until every writer has gone, each result reported */
    /* the whole run: ~1187 s of guest time at 2.8c5c2 (956 s at 2.8c5b1,
       483 s at 2.8a'4b, 1300 s at 2.8a'4, most of it signed programs
       starting); ~1598 s at 2.8c5d2a, so raised from 1600 s to 2000 s
       before c5d2b (Aurora, 2026-12-15); ~1869 s at 2.8c5d3b, so raised
       to 2400 s before c5d3c (Aurora, 2026-12-16); 1600 s for c5d,
       1300 s at 2.8c5b1, 1000 s before */
    uint64_t began = timer_now_ns();
    uint64_t deadline = began + XT_DEADLINE_MS * TIMER_NS_PER_TICK;
    step = 2;
    for (;;) {
        if (syscall_object_wait(out[0], SIGNAL_PIPE_READABLE | SIGNAL_PIPE_PEER_CLOSED, deadline, 0) != E_OK) goto done;
        int n = syscall_file_read(out[0], user_addr(buf), 0x800);
        if (n < 0) goto done;
        if (n == 0) break;
        xt_feed(&r, buf, (uint32_t)n);
    }

    /* 3: the runner ended, exit 0 (200: it stopped at a hang). How it ended
       is logged below, after the tests it left without a result, so a
       --json reader finds it under the runner's own result. */
    step = 3; if (syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, deadline, 0) != E_OK
                  || spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) != (int)sizeof *pi) goto done;
    ended = pi->ended; code = (uint32_t)pi->code; vector = pi->vector;
    if (ended != PROC_EXITED || code != 0) goto done;
    /* the run's own limits (limits2): reached only by a run that ended,
       so a missing line is a run that did not */
    ktest_limit("x tests", r.cases, XT_MAX);
    ktest_limit("x run (ms)", (uint32_t)((timer_now_ns() - began) / 1000000u), XT_DEADLINE_MS);
    /* 4: by the rules: some tests, every one with a result, an end line */
    step = 4; if (r.bad || !r.ended || r.cases == 0) goto done;
    step = 0;

done:
    if (step != 0 && ph > 0) (void)syscall_process_kill(ph);
    if (ph > 0) {
        (void)syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0);
        htab_close(tab, ph);
    }
    for (int i = 0; i < 2; i++)
        if (out[i] > 0) htab_close(tab, out[i]);
    /* 6: the fixture gone again: a vault left with it is a vault changed */
    if (fixture >= 0) cxfs_delete_entry((uint32_t)fixture);
    if (cxfs_resolve("/System/KeyVault/" XT_FIXTURE_NAME, 0) >= 0) {
        klog("KTEST", SEV_ERR, "x tests: the key vault's fixture was left behind");
        step = 6;
    }
    /* 7: the boot mode record as it was: the next boot is not the run's */
    if (trial && !kt_record_back(bm_saved)) {
        klog("KTEST", SEV_ERR, "x tests: the boot mode record was not put back");
        step = 7;
    }
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);

    /* the tests with no result, in their places; in a narrowed boot, those
       it does not name are skipped, run or not */
    for (uint32_t i = r.next; i < r.cases; i++) {
        if (!xt_in_part(&r, i) || !ktest_wanted(xt_names[i])) { ktest_skip(xt_names[i]); continue; }
        klog("KTEST", SEV_ERR, xt_names[i]);
        klog("KTEST", SEV_ERR, (int32_t)i == r.started ? "  no result: the run ended in it"
                                                       : "  not run: the run ended before it");
        r.total++;
        r.passed += report(xt_names[i], 0);
    }
    /* 5: nothing left behind */
    if (step == 0 && (usermode_faults() != f0 || futex_waiting() != w0 || !proc_live_settles(live0))) step = 5;
    if (step != 0)
        klog_u32("KTEST", SEV_ERR, "x tests: the runner failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    if (step == 3 && ended) {
        klog_u32("KTEST", SEV_ERR, "x tests: the runner ended ", ended, LOG_COLOR_VALUE, "");
        klog_u32("KTEST", SEV_ERR, "x tests: code (200: stopped at a hang) ", code, LOG_COLOR_VALUE, "");
        if (ended == PROC_CRASHED)
            klog_u32("KTEST", SEV_ERR, "x tests: crashed, vector ", vector, LOG_COLOR_VALUE, "");
    }
    r.total++;
    r.passed += report("x tests: the runner ran cleanly", step == 0);
    *total = r.total;
    return r.passed;
}

/* ---- the Bochs display's driver, as the program (2.7a) -----------------------
 * /Shared/Programs/bochs.xuex itself, started as the shell's `run +driver
 * bochs <width> <height> [bpp]` starts it, on QEMU's standard VGA: a mode
 * set, a mode refused while the screen is held, and the boot's own mode set
 * again. Each is judged by how the program ended, by the kernel's geometry,
 * and by the device's registers read here through a mapping of the kernel's
 * own, so that what the program printed is not what is believed. A boot with
 * no Bochs display (the rig) has nothing to run it on and says it skipped.
 * 1 = pass, 0 = fail. */
#define BP_DISPI 0x500u     /* the mode registers in BAR 2, 16 bits each */
enum { BP_XRES = 1, BP_YRES, BP_BPP, BP_ENABLE, BP_BANK, BP_VIRT_W, BP_VIRT_H };

/* v in decimal at `at`, its NUL included: the bytes written. */
static uint32_t bp_dec(char *at, uint32_t v) {
    char d[10];
    uint32_t n = 0, k = 0;
    do { d[n++] = (char)('0' + v % 10); v /= 10; } while (v);
    while (n) at[k++] = d[--n];
    at[k++] = 0;
    return k;
}

/* Run it with `argv` (argv[0] and every NUL counted in argv_len), wait for it
   and for what it held to be given back: its exit code, or -1 if it did not
   start, did not end in time, or did not end by exiting. */
static int bp_run_caps(const char *prog, uint32_t prog_len, const char *argv_in, uint32_t argv_len, uint32_t live0,
                       uint32_t child_caps) {
    struct spawn_args *a        = (struct spawn_args *)SHP_VA;
    struct object_info_args *oi = (struct object_info_args *)(SHP_VA + 0x100);
    struct process_info *pi     = (struct process_info *)(SHP_VA + 0x200);
    char *path                  = (char *)(SHP_VA + 0x300);
    char *argv                  = (char *)(SHP_VA + 0x380);
    struct htab *tab = thread_htab(thread_current_id());
    for (uint32_t i = 0; i < prog_len; i++) path[i] = prog[i];
    for (uint32_t i = 0; i < argv_len; i++) argv[i] = argv_in[i];
    a->image = 0; a->image_len = 0; a->name = user_addr(path);
    a->broker_endpoint = -1; a->caps = child_caps; a->job = 0;
    a->args = user_addr(argv); a->args_len = argv_len;
    a->handles = 0; a->handle_count = 0;
    int32_t ph = syscall_exec_path(user_addr(path), user_addr(a));
    if (ph <= 0) return -1;
    int code = -1;
    if (syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 300000 * TIMER_NS_PER_TICK, 0) != E_OK) {
        (void)syscall_process_kill(ph);
        (void)syscall_object_wait(ph, SIGNAL_PROCESS_ENDED, timer_now_ns() + 10000 * TIMER_NS_PER_TICK, 0);
    } else if (spv_info(oi, ph, OBJINFO_PROCESS, pi, sizeof *pi) == (int)sizeof *pi
               && pi->ended == PROC_EXITED && pi->code >= 0) {
        code = pi->code;
    }
    htab_close(tab, ph);
    int settled = 0;
    for (int i = 0; i < 10 && !settled; i++) settled = proc_live_settles(live0);
    return settled ? code : -1;
}

static int bp_run_path(const char *prog, uint32_t prog_len, const char *argv_in, uint32_t argv_len, uint32_t live0) {
    return bp_run_caps(prog, prog_len, argv_in, argv_len, live0, GRANT_DRIVER | GRANT_CONSOLE);
}

static int bp_run(const char *argv_in, uint32_t argv_len, uint32_t live0) {
    static const char prog[] = "/Shared/Programs/bochs.xuex";
    return bp_run_path(prog, sizeof prog, argv_in, argv_len, live0);
}

static int bp_is(volatile uint16_t *r, uint32_t w, uint32_t h, uint32_t pitch, uint32_t bpp) {
    return fb_width() == w && fb_height() == h && fb_pitch() == pitch && fb_bpp() == bpp
        && r[BP_XRES] == w && r[BP_YRES] == h && r[BP_BPP] == bpp && !fb_screen_held();
}

int ktest_bochs_program(void) {
    if (!fb_active()) return 1;
    if (cxfs_resolve("/Shared/Programs/bochs.xuex", 0) < 0) return 1;       /* nothing staged - skip */
    const struct pci_device *pd = 0;
    for (unsigned id = 0; id < DEVICE_MAX && !pd; id++) {
        const struct dev_node *n = devtree_get(id);
        if (n && n->pci && n->ids.vendor == 0x1234u && n->ids.device == 0x1111u) pd = n->pci;
    }
    if (!pd) {
        klog("KTEST", SEV_WARN, "bochs: no Bochs display; skipped");
        return 1;
    }
    struct pci_bar bar0, bar2;
    uint32_t fphys = 0;
    fb_get_region(&fphys, 0);
    if (!pci_bar_get(pd, 0, &bar0) || !pci_bar_get(pd, 2, &bar2) || bar2.is_io || !bar2.base
        || fphys < bar0.base || fphys - bar0.base >= bar0.size) return 0;
    volatile uint8_t *regs = (volatile uint8_t *)paging_map_phys((paddr_t)bar2.base, 0x1000, VM_WRITE | VM_UNCACHED);
    if (!regs) return 0;
    volatile uint16_t *r = (volatile uint16_t *)(regs + BP_DISPI);
    paddr_t frame = pmm_alloc();
    if (!frame) return 0;
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }
    uint32_t caps = thread_current_caps();
    thread_set_caps(thread_current_id(), GRANT_SPAWN | GRANT_DRIVER | GRANT_CONSOLE);
    const uint32_t w0 = fb_width(), h0 = fb_height(), p0 = fb_pitch(), bpp0 = fb_bpp();
    uint32_t live0 = proc_live();
    char back[48] = "bochs";
    uint32_t back_len = 6;
    back_len += bp_dec(back + back_len, w0);
    back_len += bp_dec(back + back_len, h0);
    back_len += bp_dec(back + back_len, bpp0);
    int step, code;

    /* 1: a mode: the program's word, the kernel's geometry, the registers */
    static const char set[] = "bochs\0" "800\0" "600";
    code = bp_run(set, sizeof set, live0);
    step = 1; if (code != 0 || !bp_is(r, 800, 600, 3200, 32)) goto done;
    /* 2: refused while the screen is held, as a display server holds it: the
       program says so, and the registers hold the mode they held */
    static const char small[] = "bochs\0" "640\0" "480\0" "16";
    fb_test_hold();
    code = bp_run(small, sizeof small, live0);
    fb_screen_release();
    step = 2; if (code != 1 || !bp_is(r, 800, 600, 3200, 32)) goto done;
    /* 3: the boot's own mode again */
    code = bp_run(back, back_len, live0);
    step = 3; if (code != 0 || !bp_is(r, w0, h0, p0, bpp0)) goto done;
    step = 0;

done:
    if (!bp_is(r, w0, h0, p0, bpp0)) {
        /* the tests after this one are on the same screen: the boot's mode
           goes back by this test's own hand, whatever the program did */
        struct screen_info si = { .width = w0, .height = h0, .pitch = p0,
                                  .format = bpp0 == 32 ? SCREEN_XRGB8888 : SCREEN_RGB565 };
        r[BP_ENABLE] = 0;
        r[BP_XRES] = (uint16_t)w0; r[BP_YRES] = (uint16_t)h0; r[BP_BPP] = (uint16_t)bpp0;
        r[BP_VIRT_W] = (uint16_t)w0; r[BP_VIRT_H] = (uint16_t)h0;
        r[BP_ENABLE] = 0x41;
        r[BP_VIRT_W] = (uint16_t)(p0 / (bpp0 / 8));
        (void)fb_mode_set(bar0.base + bar0.size - fphys, &si);
    }
    /* said only now, in the boot's mode: a narrower console cuts the line short */
    if (step != 0)
        klog_u32("KTEST", SEV_ERR, "bochs program failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    return step == 0;
}

/* 2.7b: the virtio-gpu driver against the real device, as `virtgpu test`. The
   picture is QEMU's to see, not the guest's, so what is judged here is the
   program's exit code (which rests on the device's own replies and refusals),
   that what it held came back, and that the device's status register, read
   through a mapping of the kernel's own, says the program reset it. A boot
   with no virtio-gpu (the rig) says it skipped. 1 = pass, 0 = fail. */
#define VP_STATUS 20u   /* the common configuration's device status */

int ktest_virtgpu_program(void) {
    if (cxfs_resolve("/Shared/Programs/virtgpu.xuex", 0) < 0) return 1;     /* nothing staged - skip */
    unsigned id = DEVICE_MAX;
    const struct pci_device *pd = 0;
    for (unsigned i = 0; i < DEVICE_MAX && !pd; i++) {
        const struct dev_node *n = devtree_get(i);
        if (n && n->pci && n->ids.vendor == 0x1AF4u && n->ids.device == 0x1050u) { pd = n->pci; id = i; }
    }
    if (!pd) {
        klog("KTEST", SEV_WARN, "virtio-gpu: no device; skipped");
        return 1;
    }
    /* the common configuration, found by the kernel's own walk of the list:
       a program that misread it is not believed about where it is */
    uint32_t bar_no = 6, off = 0;
    for (uint32_t p = pci_config_read8(pd->bus, pd->slot, pd->func, 0x34) & 0xFCu, guard = 0;
         p >= 0x40 && guard < 48;
         p = pci_config_read8(pd->bus, pd->slot, pd->func, (uint8_t)(p + 1)) & 0xFCu, guard++) {
        if (pci_config_read8(pd->bus, pd->slot, pd->func, (uint8_t)p) == 0x09
            && pci_config_read8(pd->bus, pd->slot, pd->func, (uint8_t)(p + 3)) == 1) {
            bar_no = pci_config_read8(pd->bus, pd->slot, pd->func, (uint8_t)(p + 4));
            for (uint32_t i = 0; i < 4; i++)
                off |= (uint32_t)pci_config_read8(pd->bus, pd->slot, pd->func, (uint8_t)(p + 8 + i)) << (i * 8);
            break;
        }
    }
    struct pci_bar bar;
    if (bar_no > 5 || !pci_bar_get(pd, (int)bar_no, &bar) || bar.is_io || !bar.base) return 0;
    uint64_t at = bar.base + off;
    volatile uint8_t *regs = (volatile uint8_t *)paging_map_phys((paddr_t)(at & ~0xFFFull), 0x1000, VM_WRITE | VM_UNCACHED);
    if (!regs) return 0;
    volatile uint8_t *status = regs + (at & 0xFFFu) + VP_STATUS;
    paddr_t frame = pmm_alloc();
    if (!frame) return 0;
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }
    uint32_t caps = thread_current_caps();
    thread_set_caps(thread_current_id(), GRANT_SPAWN | GRANT_DRIVER | GRANT_CONSOLE);
    uint32_t live0 = proc_live();
    uint32_t mem0 = kobj_live(KOBJ_MEM), dev0 = kobj_live(KOBJ_DEVICE);
    static const char prog[] = "/Shared/Programs/virtgpu.xuex";
    static const char argv[] = "virtgpu\0" "test";

    *status = 0;
    int code = bp_run_path(prog, sizeof prog, argv, sizeof argv, live0);
    int step = 1;
    if (code != 0) {
        klog_u32("KTEST", SEV_ERR, "virtio-gpu program exited with ", (uint32_t)code, LOG_COLOR_VALUE, "");
        goto done;
    }
    step = 2; if (*status != 0) goto done;
    step = 3; if (kobj_live(KOBJ_MEM) != mem0 || kobj_live(KOBJ_DEVICE) != dev0
                  || devtree_get(id)->state != DEVICE_STATE_UNBOUND) goto done;
    step = 0;
done:
    if (step != 0) klog_u32("KTEST", SEV_ERR, "virtio-gpu program failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    return step == 0;
}

/* 2.7c: the Process Manager, as the program. `procman test` is told what the
   kernel counts (the pid starting it, the processes there will be with it
   running, the device nodes) and checks its own view against that, so its
   word is held to the kernel's. Then: without the grant it is refused and
   says so, and the list a person asks for runs to its end. Nothing it held
   stays behind. 1 = pass, 0 = fail. */
int ktest_procman_program(void) {
    static const char prog[] = "/Shared/Programs/procman.xuex";
    if (cxfs_resolve(prog, 0) < 0) return 1;       /* nothing staged - skip */
    paddr_t frame = pmm_alloc();
    if (!frame) return 0;
    if (paging_map_user(SHP_VA, frame, VM_WRITE) != 0) { pmm_free(frame); return 0; }
    uint32_t caps = thread_current_caps();
    thread_set_caps(thread_current_id(), GRANT_SPAWN | GRANT_INSPECT | GRANT_CONSOLE);
    uint32_t live0 = proc_live();
    uint32_t mem0 = kobj_live(KOBJ_MEM), dev0 = kobj_live(KOBJ_DEVICE);
    uint32_t procs = 0, nodes = 0;
    for (uint32_t from = 0; ; procs++) {
        struct proc *p = proc_next(from);
        if (!p) break;
        from = (uint32_t)p->pid + 1;
        proc_put(p);
    }
    for (unsigned id = 0; id < DEVICE_MAX; id++) if (devtree_get(id)) nodes++;

    char argv[64] = "procman\0" "test";
    uint32_t argv_len = 13;
    argv_len += bp_dec(argv + argv_len, (uint32_t)thread_current_pid());
    argv_len += bp_dec(argv + argv_len, procs + 1);
    argv_len += bp_dec(argv + argv_len, nodes);
    int step, code;

    /* 1: its view against the kernel's */
    code = bp_run_caps(prog, sizeof prog, argv, argv_len, live0, GRANT_INSPECT | GRANT_CONSOLE);
    step = 1;
    if (code != 0) {
        klog_u32("KTEST", SEV_ERR, "procman test exited with ", (uint32_t)code, LOG_COLOR_VALUE, "");
        goto done;
    }
    /* 2: without the grant: refused, and it says so */
    code = bp_run_caps(prog, sizeof prog, argv, argv_len, live0, GRANT_CONSOLE);
    step = 2; if (code != 1) goto done;
    static const char plain[] = "procman";
    code = bp_run_caps(prog, sizeof prog, plain, sizeof plain, live0, GRANT_CONSOLE);
    if (code != 1) goto done;
    /* 3: the list itself, and the devices */
    code = bp_run_caps(prog, sizeof prog, plain, sizeof plain, live0, GRANT_INSPECT | GRANT_CONSOLE);
    step = 3; if (code != 0) goto done;
    static const char devs[] = "procman\0" "devices";
    code = bp_run_caps(prog, sizeof prog, devs, sizeof devs, live0, GRANT_INSPECT | GRANT_CONSOLE);
    if (code != 0) goto done;
    /* 4: nothing of it is left */
    step = 4; if (kobj_live(KOBJ_MEM) != mem0 || kobj_live(KOBJ_DEVICE) != dev0) goto done;
    step = 0;
done:
    if (step != 0) klog_u32("KTEST", SEV_ERR, "procman program failed at step ", (uint32_t)step, LOG_COLOR_VALUE, "");
    thread_set_caps(thread_current_id(), caps);
    paging_unmap(SHP_VA);
    pmm_free(frame);
    return step == 0;
}
