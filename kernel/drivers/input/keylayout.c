// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/input/keylayout.c */
/* Aurora Tejeda / CATX Systems */
/* Keyboard layouts read from /System/Keyboard - see keylayout.h. */

#include "keylayout.h"
#include "keyboard.h"           /* keyboard_layout_set, keyboard_layout_name */
#include "xdata.h"
#include "cxfs.h"
#include "disk.h"               /* storage_lock */
#include "logging.h"
#include "color.h"
#include "format.h"
#include "cxk_abi.h"
#include "cpu/sched.h"
#include "cpu/proc.h"           /* proc.trust */
#include "cpu/systable.h"       /* syscall_keyboard_layout */
#include "cpu/usermode.h"       /* user_copy_str, user_copy_out, user_ptr_writable */

/* Where a value starts, for the log: a list's or record's bracket, not its
   body (xd_val.at). */
static uint32_t where(const struct xd_val *v) {
    if (v->kind == XD_LIST) return v->at - 1;
    if (v->kind == XD_REC) return v->tag_len ? v->tag_at : v->at - 1;
    return v->at;
}

/* One level's string: "" for nothing, else exactly one character that may
   be a layout's. */
static int level(const char *s, struct xd_val *v, uint32_t *out, const char **why) {
    char b[8];
    int32_t n = xd_str(s, v, b, sizeof b);
    if (n == XD_E_TYPE) { *why = "a key's characters must be strings"; return -1; }
    if (n < 0) { *why = "a key's string must be one character"; return -1; }
    if (n == 0) { *out = 0; return 0; }
    uint32_t c;
    if (!keymap_utf8_one(b, (uint32_t)n, &c)) { *why = "a key's string must be one character"; return -1; }
    if (!keymap_layout_char(c)) { *why = "a key may not type a control character"; return -1; }
    *out = c;
    return 0;
}

/* keys = [...]: every item into l, which starts empty. */
static int keys(const char *s, struct xd_val *list, struct keymap_layout *l,
                uint32_t *err_at, const char **why) {
    if (list->kind != XD_LIST) { *why = "keys must be a list"; return -1; }
    uint32_t seen[8] = { 0 };
    struct xd_val k, u, lo, up, gr;
    for (uint32_t i = 0; xd_item(s, list, i, &k) == 1; i++) {
        *err_at = where(&k);
        uint32_t items = k.kind == XD_LIST ? xd_count(s, &k) : 0;
        if (items != 3 && items != 4) {
            *why = "a key must be [usage, \"unshifted\", \"shifted\"], and \"with AltGr\" if any";
            return -1;
        }
        xd_item(s, &k, 0, &u);
        xd_item(s, &k, 1, &lo);
        xd_item(s, &k, 2, &up);
        uint32_t usage;
        *err_at = u.at;
        int32_t rc = xd_u32(s, &u, &usage);
        if (rc == XD_E_TYPE) { *why = "a key's usage must be a whole number"; return -1; }
        if (rc != XD_OK || !keymap_layout_key(usage)) {
            *why = "not a key a layout may set";
            return -1;
        }
        if (seen[usage >> 5] & (1u << (usage & 31))) { *why = "a key given twice"; return -1; }
        seen[usage >> 5] |= 1u << (usage & 31);
        uint32_t c0, c1;
        *err_at = lo.at;
        if (level(s, &lo, &c0, why) < 0) return -1;
        *err_at = up.at;
        if (level(s, &up, &c1, why) < 0) return -1;
        uint32_t c2 = 0;
        if (items == 4) {
            xd_item(s, &k, 3, &gr);
            *err_at = gr.at;
            if (level(s, &gr, &c2, why) < 0) return -1;
        }
        l->ch[0][usage] = c0;
        l->ch[1][usage] = c1;
        l->ch[2][usage] = c2;
        /* a third level anywhere makes the right Alt key AltGr */
        if (c2) l->altgr = 1;
        if (keymap_caps_pair(c0, c1)) l->caps[usage >> 5] |= 1u << (usage & 31);
    }
    return 0;
}

static int parse(const char *s, uint32_t len, struct keymap_layout *out,
                 char *title, uint32_t *err_at, const char **why) {
    int32_t rc = xd_check(s, len);
    if (rc != XD_OK) { *err_at = xd_err_at; *why = xd_strerror(rc); return rc; }

    /* into copies, so a refusal leaves the caller's exactly as they were */
    static struct keymap_layout l;
    char t[KEYLAYOUT_TITLE];
    for (uint32_t i = 0; i < sizeof l; i++) ((uint8_t *)&l)[i] = 0;
    int have_name = 0, have_keys = 0;

    struct xd_val root, k, v;
    xd_root(s, len, &root);
    for (uint32_t i = 0; xd_entry_at(s, &root, i, &k, &v) == 1; i++) {
        *err_at = where(&v);
        if (xd_sym_is(s, &k, "name")) {
            int32_t n = xd_str(s, &v, t, sizeof t);
            if (n == XD_E_TYPE) { *why = "name must be a string"; return -1; }
            if (n <= 0) { *why = "name must be 1 to 47 bytes"; return -1; }
            have_name = 1;
        } else if (xd_sym_is(s, &k, "keys")) {
            if (keys(s, &v, &l, err_at, why) < 0) return -1;
            have_keys = 1;
        } else {
            *err_at = k.at;
            *why = "unknown key";
            return -1;
        }
    }
    *err_at = 0;
    if (!have_name) { *why = "no name"; return -1; }
    if (!have_keys) { *why = "no keys"; return -1; }

    *out = l;
    if (title) for (uint32_t i = 0; i < KEYLAYOUT_TITLE; i++) title[i] = t[i];
    return 0;
}

/* The X Data reader keeps its place in globals (xdata.h): one reader at a
   time, under the storage lock, which a load holds anyway for its read. */
int keylayout_parse(const char *s, uint32_t len, struct keymap_layout *out,
                    char *title, uint32_t *err_at, const char **why) {
    storage_lock();
    int rc = parse(s, len, out, title, err_at, why);
    storage_unlock();
    return rc;
}

int keylayout_name_ok(const char *name) {
    uint32_t n = 0;
    for (; name[n]; n++) {
        char c = name[n];
        if (n + 1 >= KBLAYOUT_NAME) return 0;
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-')) return 0;
    }
    return n > 0;
}

/* "<path> refused: line N: why" for the log */
static void log_refused(const char *path, const char *s, uint32_t at, const char *why) {
    klog_u32("KEYBOARD", SEV_WARN, "layout refused, unchanged - line ", xd_line(s, at),
             LOG_COLOR_VALUE, "");
    klog_child(path);
    klog_child(why);
}

int keylayout_load(const char *name) {
    static char text[KEYLAYOUT_CAP];
    static struct keymap_layout l;
    static char title[KEYLAYOUT_TITLE];
    if (!keylayout_name_ok(name)) return E_INVALID_ARGS;
    char path[sizeof KEYLAYOUT_DIR + KBLAYOUT_NAME + sizeof KEYLAYOUT_EXT];
    uint32_t p = 0;
    for (const char *q = KEYLAYOUT_DIR; *q; q++) path[p++] = *q;
    for (const char *q = name; *q; q++) path[p++] = *q;
    for (const char *q = KEYLAYOUT_EXT; *q; q++) path[p++] = *q;
    path[p] = 0;

    /* the file, the reader and these statics are the storage lock's */
    storage_lock();
    struct cxfs_entry e;
    int rc = E_OK;
    uint32_t at = 0;
    const char *why = "";
    int n = 0;
    if (cxfs_stat_path(path, &e) != 0) rc = E_NOT_FOUND;
    else if (e.size > KEYLAYOUT_CAP) { rc = E_INVALID_ARGS; why = "larger than the limit"; }
    else {
        n = cxfs_read_path(path, text, KEYLAYOUT_CAP);
        if (n < 0 || (uint32_t)n != (uint32_t)e.size) rc = E_IO;
        else if (parse(text, (uint32_t)n, &l, title, &at, &why) != 0) rc = E_INVALID_ARGS;
    }
    if (rc == E_OK) keyboard_layout_set(&l, name);
    if (rc == E_INVALID_ARGS) log_refused(path, text, n > 0 ? at : 0, why);
    storage_unlock();

    if (rc == E_OK) {
        klog("KEYBOARD", SEV_OK, "layout in force:");
        klog_child(path);
        klog_child(title);
    } else if (rc == E_NOT_FOUND) {
        klog("KEYBOARD", SEV_WARN, "no such layout, unchanged:");
        klog_child(path);
    } else if (rc == E_IO) {
        klog("KEYBOARD", SEV_WARN, "layout unreadable, unchanged:");
        klog_child(path);
    }
    return rc;
}

void keylayout_boot(void) {
    if (keylayout_load(KEYLAYOUT_BOOT) != E_OK)
        klog("KEYBOARD", SEV_ERR, "no layout: only the fixed keys type (Enter, Space, Tab, ...)");
}

_Static_assert(KBLAYOUT_NAME == KEYBOARD_LAYOUT_NAME, "the ABI's name and the keyboard's");

/* SETs asked, by anyone, whatever came of them: a self-test sees the
   display server ask at its start (ktest_display_session). */
static uint32_t asked;
uint32_t keylayout_asked(void) { return __atomic_load_n(&asked, __ATOMIC_RELAXED); }

static int platform_caller(void) {
    struct proc *pr = thread_proc(thread_current_id());
    return pr && pr->trust == PROC_TRUST_PLATFORM;
}

int syscall_keyboard_layout(uint32_t op, uint64_t uname) {
    if (op == KBLAYOUT_QUERY) {
        if (!user_ptr_writable(uname, KBLAYOUT_NAME)) return E_BAD_ADDRESS;
        char now[KEYBOARD_LAYOUT_NAME];
        keyboard_layout_name(now);
        return user_copy_out(uname, now, KBLAYOUT_NAME) == 0 ? E_OK : E_BAD_ADDRESS;
    }
    if (op != KBLAYOUT_SET) return E_INVALID_ARGS;
    __atomic_add_fetch(&asked, 1, __ATOMIC_RELAXED);
    if (!platform_caller()) {
        klog_u32("GRANT", SEV_WARN, "keyboard layout DENIED for pid ", (uint32_t)thread_current_pid(),
                 LOG_COLOR_VALUE, " (not platform-signed)");
        return E_ACCESS_DENIED;
    }
    char name[KBLAYOUT_NAME];
    int n = user_copy_str(name, uname, sizeof name);
    if (n == E_OUT_OF_RANGE) return E_INVALID_ARGS;
    if (n < 0) return n;
    return keylayout_load(name);
}
