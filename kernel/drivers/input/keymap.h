// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/input/keymap.h */
/* Aurora Tejeda / CATX Systems */
/*
 * Keys as one layer for every keyboard (roadmap 2.8a2). A driver says only
 * "this key (a USB HID usage, KC_*) went down" or "came up": usb_hid.c from
 * the difference between two reports, ps2kbd.c from its scancodes. This
 * keeps which keys are held, the modifiers and the locks, and gives back the
 * event (code, mods, the character under the layout in force) and the
 * character the old key buffer has always held (KEY_* in keyboard.h,
 * control codes for Ctrl+letter), so the shell's line editor sees what it
 * always did.
 *
 * Which character a key types is the layout's (2.8c5d3b): a table read from
 * a file in /System/Keyboard (drivers/input/keylayout.c), none compiled in.
 * The keys that mean the same on every keyboard are this file's: Enter,
 * Esc, Backspace, Tab, Space, keypad Enter, the navigation keys and the
 * modifiers. With no layout in force only those type anything.
 *
 * The shape is Serenity's KeyEvent (Kernel/API/KeyCode.h: a key, the
 * code point, the modifier flags and press/release apart) with its rule
 * from InputManagement::get_char_from_character_map (Management.cpp): Caps
 * Lock turns letters over and nothing else; which keys hold letters is the
 * layout's (keymap_caps_pair). Pure: no locks, no I/O, so the host tests
 * run it.
 */

#ifndef DRIVERS_INPUT_KEYMAP_H
#define DRIVERS_INPUT_KEYMAP_H

#include <stdint.h>

/* The usages a layout may give characters are below this: the main block,
   the keypad and the non-US backslash (0x64), less the fixed keys
   (keymap_layout_key). */
#define KEYMAP_USAGES 0x65

/* A layout: what each key types unshifted ([0]), with Shift ([1]) and with
   AltGr ([2], Shift or not: 2.8c5d3c), a Unicode code point (0 for
   nothing), and the keys Caps Lock turns over. A layout with any third
   level has altgr set: its right Alt key is KEYMOD_ALTGR, not KEYMOD_ALT. */
#define KEYMAP_LEVELS 3
struct keymap_layout {
    uint32_t ch[KEYMAP_LEVELS][KEYMAP_USAGES];
    uint32_t caps[(KEYMAP_USAGES + 31) / 32];   /* a bit per usage */
    uint32_t altgr;                             /* 1: right Alt is AltGr */
};

/* 1 if a layout may give usage a character: below KEYMAP_USAGES, and not a
   key whose meaning is fixed (Enter, Esc, Backspace, Tab, Space, Caps
   Lock, the F keys, the navigation keys, Num Lock, keypad Enter). */
int keymap_layout_key(uint32_t usage);

/* 1 if code point c may be a layout's character: a Unicode scalar value
   that is not a control character (C0, DEL, C1). */
int keymap_layout_char(uint32_t c);

/* 1 if lo and up are a letter and its capital, the keys Caps Lock turns
   over: ASCII a-z, and Latin-1's small letters (U+00E0-U+00FE but U+00F7)
   with theirs. A layout reader marks such a key in caps. */
int keymap_caps_pair(uint32_t lo, uint32_t up);

/* 1 and *cp if the n bytes at s are exactly one character in UTF-8, in its
   shortest form and a Unicode scalar value; 0 otherwise. A layout reader's. */
int keymap_utf8_one(const char *s, uint32_t n, uint32_t *cp);

struct keymap_state {
    uint32_t down[8];    /* a bit per usage, 0x00-0xFF: held now */
    uint32_t locks;      /* KEYMOD_CAPS | KEYMOD_NUM */
};

struct key_out {
    uint32_t code;       /* KC_* */
    uint32_t mods;       /* KEYMOD_* | KEYEV_* */
    uint32_t ch;         /* the character, printable, or 0 */
    unsigned legacy;     /* what the old buffer gets, or 0 for nothing */
    int attention;       /* Ctrl+Alt+Del: no event, no legacy key */
};

/* Num Lock starts on, as most firmware leaves it and as USB keyboards have
   always been read here (keypad digits). */
void keymap_init(struct keymap_state *s);

/* One key went down (down = 1) or up, under layout l (0 for none). Fills
   *out; returns 1 if it is an event to deliver, 0 if not (a release of a
   key not held, a usage out of range, or the attention combination, which
   sets out->attention). */
int keymap_feed(struct keymap_state *s, const struct keymap_layout *l,
                uint32_t usage, int down, struct key_out *out);

/* The modifiers and locks as they stand under layout l (0 for none). */
uint32_t keymap_mods(const struct keymap_state *s, const struct keymap_layout *l);

/* For tests and keyboard_inject: the key and the held modifiers that type the
   old buffer's character c under layout l (0 for none). 0 if no key does. */
int keymap_from_legacy(const struct keymap_layout *l, unsigned c,
                       uint32_t *usage, uint32_t *mods);

/* The press event and legacy key that keymap_feed would give for usage with
   mods held under layout l, Num Lock on and no state: what keyboard_inject
   posts. */
void keymap_compose(const struct keymap_layout *l, uint32_t usage, uint32_t mods,
                    struct key_out *out);

#endif
