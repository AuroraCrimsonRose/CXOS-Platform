// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/test/host/test_ps2kbd.c */
/* Aurora Tejeda / CATX Systems */
/* The PS/2 scancode decoder (platform/pc/ps2kbd.c) and the key map behind
   it (drivers/input/keymap.c, 2.8a2): set-1 bytes in, HID usages between,
   the old buffer's keys and the events out. A USB keyboard feeds the same
   map with the same usages, so these are its keys too. */
#include "khost.h"
#include "platform/pc/ps2kbd.h"
#include "drivers/input/keyboard.h"
#include "drivers/input/keymap.h"
#include "cxk_abi.h"

#include <string.h>

/* The US layout as /System/Keyboard/us.xkkb gives it, for these tests: the
   kernel has none of its own (2.8c5d3b), and the host cannot read X Data,
   so the boot's self-tests hold the file to what it gives
   (keylayout_us_test). By usage from 0x04, a space for nothing. */
static const char us_lo[] =
    "abcdefghijklmnopqrstuvwxyz1234567890     -=[]\\ ;'`,./"
    "                           /*-+ 1234567890.\\";
static const char us_up[] =
    "ABCDEFGHIJKLMNOPQRSTUVWXYZ!@#$%^&*()     _+{}| :\"~<>?"
    "                           /*-+ 1234567890.|";

static void layout_from(struct keymap_layout *l, const char *lo, const char *up) {
    memset(l, 0, sizeof *l);
    for (uint32_t i = 0; lo[i]; i++) {
        uint32_t u = KC_A + i;
        if (lo[i] == ' ' || !keymap_layout_key(u)) continue;
        l->ch[0][u] = (unsigned char)lo[i];
        l->ch[1][u] = (unsigned char)up[i];
        if (keymap_caps_pair(l->ch[0][u], l->ch[1][u])) l->caps[u >> 5] |= 1u << (u & 31);
    }
}

static const struct keymap_layout *us(void) {
    static struct keymap_layout l;
    static int made;
    if (!made) { layout_from(&l, us_lo, us_up); made = 1; }
    return &l;
}

struct kb {
    struct ps2kbd_state p;
    struct keymap_state m;
    int ready;
    const struct keymap_layout *l;   /* 0: US */
    int none;                        /* 1: no layout at all */
    struct key_out ev[32];   /* the events of the last run */
    int nev;
};

/* Feed every byte and return the old buffer's keys, in order, 0-terminated;
   the attention combination is KEY_ATTENTION. Num Lock starts on. */
static const unsigned *run(struct kb *s, const uint8_t *sc, int n) {
    static unsigned out[32];
    int k = 0;
    memset(out, 0, sizeof out);
    if (!s->ready) { keymap_init(&s->m); s->ready = 1; }
    s->nev = 0;
    for (int i = 0; i < n; i++) {
        uint32_t u;
        int down;
        if (!ps2kbd_decode(&s->p, sc[i], &u, &down)) continue;
        struct key_out o;
        int ev = keymap_feed(&s->m, s->none ? 0 : s->l ? s->l : us(), u, down, &o);
        if (o.attention && k < 31) out[k++] = KEY_ATTENTION;
        if (ev && s->nev < 32) s->ev[s->nev++] = o;
        if (ev && o.legacy && !(o.mods & KEYEV_RELEASE) && k < 31) out[k++] = o.legacy;
    }
    return out;
}
#define RUN(s, ...) run((s), (const uint8_t[]){ __VA_ARGS__ }, \
                        (int)sizeof((const uint8_t[]){ __VA_ARGS__ }))

KH_TEST(ps2kbd_plain_keys_and_releases) {
    struct kb s = { 0 };
    /* a, 1, space, enter, each pressed and released */
    const unsigned *o = RUN(&s, 0x1E, 0x9E, 0x02, 0x82, 0x39, 0xB9, 0x1C, 0x9C);
    KH_CHECK_EQ(o[0], 'a'); KH_CHECK_EQ(o[1], '1');
    KH_CHECK_EQ(o[2], ' '); KH_CHECK_EQ(o[3], '\n'); KH_CHECK_EQ(o[4], 0u);
}

KH_TEST(ps2kbd_shift_holds_until_released) {
    struct kb s = { 0 };
    /* left shift down: a, 1; released: a; right shift down: a */
    const unsigned *o = RUN(&s, 0x2A, 0x1E, 0x02, 0xAA, 0x1E, 0x36, 0x1E, 0xB6, 0x1E);
    KH_CHECK_EQ(o[0], 'A'); KH_CHECK_EQ(o[1], '!'); KH_CHECK_EQ(o[2], 'a');
    KH_CHECK_EQ(o[3], 'A'); KH_CHECK_EQ(o[4], 'a'); KH_CHECK_EQ(o[5], 0u);
}

KH_TEST(ps2kbd_caps_lock_is_letters_only_and_shift_inverts_it) {
    struct kb s = { 0 };
    /* caps on: a, 1, shift+a; caps off: a */
    const unsigned *o = RUN(&s, 0x3A, 0xBA, 0x1E, 0x02, 0x2A, 0x1E, 0xAA,
                                0x3A, 0xBA, 0x1E);
    KH_CHECK_EQ(o[0], 'A'); KH_CHECK_EQ(o[1], '1'); KH_CHECK_EQ(o[2], 'a');
    KH_CHECK_EQ(o[3], 'a'); KH_CHECK_EQ(o[4], 0u);
}

KH_TEST(ps2kbd_ctrl_letter_is_its_control_code) {
    struct kb s = { 0 };
    /* left ctrl: s, c, shift+a; released: s. right ctrl (E0 1D): s; released: s */
    const unsigned *o = RUN(&s, 0x1D, 0x1F, 0x2E, 0x2A, 0x1E, 0xAA, 0x9D, 0x1F,
                                0xE0, 0x1D, 0x1F, 0xE0, 0x9D, 0x1F);
    KH_CHECK_EQ(o[0], 19u); KH_CHECK_EQ(o[1], (unsigned)KEY_CTRL_C);
    KH_CHECK_EQ(o[2], 1u);  KH_CHECK_EQ(o[3], 's');
    KH_CHECK_EQ(o[4], 19u); KH_CHECK_EQ(o[5], 's'); KH_CHECK_EQ(o[6], 0u);
}

KH_TEST(ps2kbd_ctrl_alt_del_is_the_attention_key) {
    struct kb s = { 0 };
    /* Ctrl, Alt, the extended Delete */
    KH_CHECK_EQ(RUN(&s, 0x1D, 0x38, 0xE0, 0x53)[0], (unsigned)KEY_ATTENTION);
    /* held: its make code repeats and says nothing more */
    KH_CHECK_EQ(RUN(&s, 0xE0, 0x53, 0xE0, 0x53)[0], 0u);
    /* up and down again is another press */
    KH_CHECK_EQ(RUN(&s, 0xE0, 0xD3, 0xE0, 0x53)[0], (unsigned)KEY_ATTENTION);
    KH_CHECK_EQ(RUN(&s, 0xE0, 0xD3)[0], 0u);
    /* the keypad's Delete, and the right-hand Ctrl and Alt */
    struct kb r = { 0 };
    KH_CHECK_EQ(RUN(&r, 0xE0, 0x1D, 0xE0, 0x38, 0x53)[0], (unsigned)KEY_ATTENTION);
    /* the keypad's, released and pressed again, is another press */
    KH_CHECK_EQ(RUN(&r, 0xD3, 0x53)[0], (unsigned)KEY_ATTENTION);
}

KH_TEST(ps2kbd_attention_needs_all_three_held) {
    struct kb s = { 0 };
    KH_CHECK_EQ(RUN(&s, 0xE0, 0x53, 0xE0, 0xD3)[0], 0u);         /* Delete alone */
    KH_CHECK_EQ(RUN(&s, 0x1D, 0xE0, 0x53, 0xE0, 0xD3)[0], 0u);   /* Ctrl only */
    KH_CHECK_EQ(RUN(&s, 0x9D, 0x38, 0xE0, 0x53, 0xE0, 0xD3)[0], 0u); /* Alt only */
    /* Ctrl released before Delete */
    KH_CHECK_EQ(RUN(&s, 0x1D, 0x9D, 0xE0, 0x53, 0xE0, 0xD3)[0], 0u);
    /* Alt released (the left one, held since "Alt only") */
    KH_CHECK_EQ(RUN(&s, 0x1D, 0xB8, 0xE0, 0x53, 0xE0, 0xD3)[0], 0u);
    /* each Alt is its own key: the right one's break code does not let go
       of the left (the old decoder kept one flag for both) */
    KH_CHECK_EQ(RUN(&s, 0x38, 0xE0, 0xB8, 0xE0, 0x53)[0], (unsigned)KEY_ATTENTION);
}

KH_TEST(ps2kbd_extended_keys) {
    struct kb s = { 0 };
    const unsigned *o = RUN(&s, 0xE0, 0x48, 0xE0, 0xC8, 0xE0, 0x50, 0xE0, 0x4B,
                                0xE0, 0x4D, 0xE0, 0x49, 0xE0, 0x51, 0xE0, 0x47,
                                0xE0, 0x4F);
    KH_CHECK_EQ(o[0], (unsigned)KEY_UP);   KH_CHECK_EQ(o[1], (unsigned)KEY_DOWN);
    KH_CHECK_EQ(o[2], (unsigned)KEY_LEFT); KH_CHECK_EQ(o[3], (unsigned)KEY_RIGHT);
    KH_CHECK_EQ(o[4], (unsigned)KEY_PGUP); KH_CHECK_EQ(o[5], (unsigned)KEY_PGDN);
    KH_CHECK_EQ(o[6], (unsigned)KEY_HOME); KH_CHECK_EQ(o[7], (unsigned)KEY_END);
    KH_CHECK_EQ(o[8], 0u);
    /* the prefix covers one byte only: a bare 0x48 after it is keypad 8,
       a digit with Num Lock on (2.8a2: it had no key here before) */
    o = RUN(&s, 0xE0, 0x48, 0x48);
    KH_CHECK_EQ(o[0], (unsigned)KEY_UP); KH_CHECK_EQ(o[1], '8'); KH_CHECK_EQ(o[2], 0u);
    KH_CHECK_EQ(s.ev[1].code, 0x60u);
    /* Num Lock off: the keypad is the arrows, and its code says so */
    o = RUN(&s, 0xC8, 0x45, 0xC5, 0x48, 0xC8, 0x47);
    KH_CHECK_EQ(o[0], (unsigned)KEY_UP); KH_CHECK_EQ(o[1], (unsigned)KEY_HOME); KH_CHECK_EQ(o[2], 0u);
    KH_CHECK_EQ(s.ev[3].code, KC_UP);
    KH_CHECK_EQ(s.ev[3].mods & KEYMOD_NUM, 0u);
}

KH_TEST(ps2kbd_shift_arrows_scroll) {
    struct kb s = { 0 };
    const unsigned *o = RUN(&s, 0x2A, 0xE0, 0x48, 0xE0, 0x50, 0xAA, 0xE0, 0x48);
    KH_CHECK_EQ(o[0], (unsigned)KEY_SHIFT_UP); KH_CHECK_EQ(o[1], (unsigned)KEY_SHIFT_DN);
    KH_CHECK_EQ(o[2], (unsigned)KEY_UP);       KH_CHECK_EQ(o[3], 0u);
}

/* A real keyboard with Num Lock on wraps an arrow in fake shift codes:
   E0 2A E0 48 ... E0 C8 E0 AA. They are not the user's shift. */
KH_TEST(ps2kbd_fake_shift_is_not_shift) {
    struct kb s = { 0 };
    const unsigned *o = RUN(&s, 0xE0, 0x2A, 0xE0, 0x48, 0xE0, 0xC8, 0xE0, 0xAA, 0x1E);
    KH_CHECK_EQ(o[0], (unsigned)KEY_UP); KH_CHECK_EQ(o[1], 'a'); KH_CHECK_EQ(o[2], 0u);
    /* and a real shift held across one survives its fake release */
    o = RUN(&s, 0x2A, 0xE0, 0xAA, 0xE0, 0x48, 0x1E, 0xAA);
    KH_CHECK_EQ(o[0], (unsigned)KEY_SHIFT_UP); KH_CHECK_EQ(o[1], 'A'); KH_CHECK_EQ(o[2], 0u);
}

/* ---- the events (2.8a2) ---- */

KH_TEST(keymap_press_and_release_are_events_with_code_mods_and_char) {
    struct kb s = { 0 };
    /* shift down, a down, a up, shift up */
    RUN(&s, 0x2A, 0x1E, 0x9E, 0xAA);
    KH_CHECK_EQ(s.nev, 4);
    KH_CHECK_EQ(s.ev[0].code, KC_LSHIFT); KH_CHECK_EQ(s.ev[0].mods & KEYMOD_HELD, KEYMOD_SHIFT);
    KH_CHECK_EQ(s.ev[0].ch, 0u);
    KH_CHECK_EQ(s.ev[1].code, KC_A); KH_CHECK_EQ(s.ev[1].ch, 'A');
    KH_CHECK_EQ(s.ev[1].mods & (KEYMOD_HELD | KEYEV_RELEASE | KEYEV_REPEAT), KEYMOD_SHIFT);
    KH_CHECK_EQ(s.ev[2].code, KC_A); KH_CHECK_EQ(s.ev[2].ch, 0u);
    KH_CHECK_EQ(s.ev[2].mods & KEYEV_RELEASE, KEYEV_RELEASE);
    KH_CHECK_EQ(s.ev[3].code, KC_LSHIFT); KH_CHECK_EQ(s.ev[3].mods & (KEYMOD_HELD | KEYEV_RELEASE), KEYEV_RELEASE);
}

KH_TEST(keymap_ctrl_keeps_the_letter_in_the_event) {
    struct kb s = { 0 };
    const unsigned *o = RUN(&s, 0x1D, 0x2E);
    KH_CHECK_EQ(o[0], 3u);                       /* the old buffer: ETX */
    KH_CHECK_EQ(s.ev[1].code, KC_C);
    KH_CHECK_EQ(s.ev[1].ch, 'c');
    KH_CHECK_EQ(s.ev[1].mods & KEYMOD_HELD, KEYMOD_CTRL);
}

KH_TEST(keymap_a_held_key_repeats_and_a_held_modifier_does_not) {
    struct kb s = { 0 };
    const unsigned *o = RUN(&s, 0x2A, 0x2A, 0x2A, 0x1E, 0x1E, 0x1E);
    KH_CHECK_EQ(s.nev, 4);                       /* shift once, a three times */
    KH_CHECK_EQ(s.ev[1].mods & KEYEV_REPEAT, 0u);
    KH_CHECK_EQ(s.ev[2].mods & KEYEV_REPEAT, KEYEV_REPEAT);
    KH_CHECK_EQ(s.ev[3].mods & KEYEV_REPEAT, KEYEV_REPEAT);
    KH_CHECK_EQ(o[0], 'A'); KH_CHECK_EQ(o[1], 'A'); KH_CHECK_EQ(o[2], 'A');
    /* a release of a key never pressed is nothing */
    RUN(&s, 0x9F);
    KH_CHECK_EQ(s.nev, 0);
}

KH_TEST(keymap_super_menu_f_keys_and_pause) {
    struct kb s = { 0 };
    const unsigned *o = RUN(&s, 0xE0, 0x5B, 0x26, 0xA6, 0xE0, 0xDB, 0x3C, 0xBC,
                                0xE1, 0x1D, 0x45, 0xE1, 0x9D, 0xC5);
    KH_CHECK_EQ(s.ev[0].code, KC_LSUPER);
    KH_CHECK_EQ(s.ev[1].code, KC_L); KH_CHECK_EQ(s.ev[1].mods & KEYMOD_HELD, KEYMOD_SUPER);
    KH_CHECK_EQ(s.ev[4].code, KC_F2);
    KH_CHECK_EQ(s.ev[6].code, KC_PAUSE); KH_CHECK_EQ(s.ev[6].mods & KEYEV_RELEASE, 0u);
    KH_CHECK_EQ(s.ev[7].code, KC_PAUSE); KH_CHECK_EQ(s.ev[7].mods & KEYEV_RELEASE, KEYEV_RELEASE);
    KH_CHECK_EQ(s.nev, 8);                       /* Pause's middle bytes are not Ctrl */
    KH_CHECK_EQ(o[0], 'l'); KH_CHECK_EQ(o[1], 0u);
}

KH_TEST(keymap_caps_lock_is_in_mods_and_turns_letters_only) {
    struct kb s = { 0 };
    RUN(&s, 0x3A, 0xBA, 0x1E, 0x02);
    KH_CHECK_EQ(s.ev[2].ch, 'A');
    KH_CHECK_EQ(s.ev[3].ch, '1');
    KH_CHECK_EQ(s.ev[3].mods & KEYMOD_CAPS, KEYMOD_CAPS);
}

KH_TEST(keymap_every_old_key_has_a_press_that_types_it) {
    /* what keyboard_inject relies on: from_legacy, then compose, is c again */
    unsigned cs[] = { '\b', '\t', '\n', 0x1B, KEY_UP, KEY_DOWN, KEY_LEFT, KEY_RIGHT,
                      KEY_PGUP, KEY_PGDN, KEY_HOME, KEY_END, KEY_SHIFT_UP, KEY_SHIFT_DN };
    for (unsigned i = 0; i < sizeof cs / sizeof cs[0]; i++) {
        uint32_t u, m;
        struct key_out o;
        KH_CHECK_EQ(keymap_from_legacy(us(), cs[i], &u, &m), 1);
        keymap_compose(us(), u, m, &o);
        KH_CHECK_EQ(o.legacy, cs[i]);
    }
    for (unsigned c = 1; c < 0x7F; c++) {
        uint32_t u, m;
        struct key_out o;
        if (c == '\r' || (c > 26 && c < 0x20 && c != 0x1B)) continue;
        KH_CHECK_EQ(keymap_from_legacy(us(), c, &u, &m), 1);
        keymap_compose(us(), u, m, &o);
        KH_CHECK_EQ(o.legacy, c);
        if (c >= 0x20) KH_CHECK_EQ(o.ch, c);
    }
}

/* ---- layouts as data (2.8c5d3b) ---- */

KH_TEST(keymap_with_no_layout_only_the_fixed_keys_type) {
    struct kb s = { 0 };
    s.none = 1;
    /* a, Enter, Space, Tab, Up, Ctrl+C */
    const unsigned *o = RUN(&s, 0x1E, 0x9E, 0x1C, 0x39, 0x0F, 0xE0, 0x48, 0x1D, 0x2E);
    KH_CHECK_EQ(o[0], '\n'); KH_CHECK_EQ(o[1], ' '); KH_CHECK_EQ(o[2], '\t');
    KH_CHECK_EQ(o[3], (unsigned)KEY_UP);
    KH_CHECK_EQ(o[4], (unsigned)KEY_CTRL_C);     /* by the key's place */
    KH_CHECK_EQ(o[5], 0u);
    KH_CHECK_EQ(s.ev[0].code, KC_A);             /* the key is still an event */
    KH_CHECK_EQ(s.ev[0].ch, 0u);
    uint32_t u, m;
    KH_CHECK_EQ(keymap_from_legacy(0, 'a', &u, &m), 0);
    KH_CHECK_EQ(keymap_from_legacy(0, ' ', &u, &m), 1);
    KH_CHECK_EQ(u, KC_SPACE);
}

/* US with Y and Z swapped and ö on the ; key, as a QWERTZ keyboard has */
static const struct keymap_layout *qwertz(void) {
    static struct keymap_layout l;
    layout_from(&l, us_lo, us_up);
    l.ch[0][KC_Y] = 'z'; l.ch[1][KC_Y] = 'Z';
    l.ch[0][KC_Z] = 'y'; l.ch[1][KC_Z] = 'Y';
    l.ch[0][0x33] = 0xF6; l.ch[1][0x33] = 0xD6;
    l.caps[0x33 >> 5] |= 1u << (0x33 & 31);
    return &l;
}

KH_TEST(keymap_the_layout_says_what_each_key_types) {
    struct kb s = { 0 };
    s.l = qwertz();
    /* the Z key, the Y key, the ; key; Caps on: the ; key; Caps off */
    const unsigned *o = RUN(&s, 0x2C, 0x15, 0x27, 0x3A, 0xBA, 0x27, 0x3A, 0xBA);
    KH_CHECK_EQ(o[0], 'y'); KH_CHECK_EQ(o[1], 'z');
    KH_CHECK_EQ(o[2], 0u);                       /* ö has no old-buffer byte */
    KH_CHECK_EQ(s.ev[0].code, KC_Z); KH_CHECK_EQ(s.ev[0].ch, 'y');
    KH_CHECK_EQ(s.ev[1].ch, 'z');
    KH_CHECK_EQ(s.ev[2].ch, 0xF6u);
    KH_CHECK_EQ(s.ev[5].ch, 0xD6u);              /* Caps turns ö over too */
    /* Ctrl with the key that types y is Ctrl+Y */
    o = RUN(&s, 0x1D, 0x2C, 0x9D);
    KH_CHECK_EQ(o[0], 25u);
    /* and the old buffer's z is typed by the Y key */
    uint32_t u, m;
    KH_CHECK_EQ(keymap_from_legacy(qwertz(), 'z', &u, &m), 1);
    KH_CHECK_EQ(u, KC_Y); KH_CHECK_EQ(m, 0u);
    KH_CHECK_EQ(keymap_from_legacy(qwertz(), 'Y', &u, &m), 1);
    KH_CHECK_EQ(u, KC_Z); KH_CHECK_EQ(m, KEYMOD_SHIFT);
    KH_CHECK_EQ(keymap_from_legacy(qwertz(), 26, &u, &m), 1);   /* Ctrl+Z */
    KH_CHECK_EQ(u, KC_Y); KH_CHECK_EQ(m, KEYMOD_CTRL);
}

KH_TEST(keymap_ctrl_on_a_layout_without_latin_letters_is_by_place) {
    struct keymap_layout l;
    memset(&l, 0, sizeof l);
    l.ch[0][KC_C] = 0x0441; l.ch[1][KC_C] = 0x0421;  /* Cyrillic es */
    struct kb s = { 0 };
    s.l = &l;
    const unsigned *o = RUN(&s, 0x2E, 0x1D, 0x2E);
    KH_CHECK_EQ(o[0], (unsigned)KEY_CTRL_C); KH_CHECK_EQ(o[1], 0u);
    KH_CHECK_EQ(s.ev[0].ch, 0x0441u);
    KH_CHECK_EQ(s.ev[2].ch, 0x0441u);
}

KH_TEST(keymap_what_a_layout_may_set) {
    /* the fixed keys and the ones past the table are not a layout's */
    uint32_t no[] = { 0x00, 0x03, KC_ENTER, KC_ESC, KC_BACKSPACE, KC_TAB, KC_SPACE,
                      KC_CAPS, KC_F1, KC_F12, KC_UP, KC_NUMLOCK, 0x58, 0x65, 0xE0 };
    for (unsigned i = 0; i < sizeof no / sizeof no[0]; i++) KH_CHECK_EQ(keymap_layout_key(no[i]), 0);
    uint32_t yes[] = { KC_A, KC_Z, KC_1, KC_0, KC_MINUS, 0x32, KC_SLASH, 0x54, 0x57, 0x59, 0x63, 0x64 };
    for (unsigned i = 0; i < sizeof yes / sizeof yes[0]; i++) KH_CHECK_EQ(keymap_layout_key(yes[i]), 1);
    /* characters: no control character, no surrogate, nothing past Unicode */
    KH_CHECK_EQ(keymap_layout_char(0x1F), 0); KH_CHECK_EQ(keymap_layout_char(0x20), 1);
    KH_CHECK_EQ(keymap_layout_char(0x7E), 1); KH_CHECK_EQ(keymap_layout_char(0x7F), 0);
    KH_CHECK_EQ(keymap_layout_char(0x9F), 0); KH_CHECK_EQ(keymap_layout_char(0xA0), 1);
    KH_CHECK_EQ(keymap_layout_char(0xD800), 0); KH_CHECK_EQ(keymap_layout_char(0xDFFF), 0);
    KH_CHECK_EQ(keymap_layout_char(0x10FFFF), 1); KH_CHECK_EQ(keymap_layout_char(0x110000), 0);
    /* Caps Lock's pairs */
    KH_CHECK_EQ(keymap_caps_pair('a', 'A'), 1); KH_CHECK_EQ(keymap_caps_pair('z', 'Z'), 1);
    KH_CHECK_EQ(keymap_caps_pair('a', 'B'), 0); KH_CHECK_EQ(keymap_caps_pair('1', '!'), 0);
    KH_CHECK_EQ(keymap_caps_pair('A', 'a'), 0);
    KH_CHECK_EQ(keymap_caps_pair(0xE4, 0xC4), 1); KH_CHECK_EQ(keymap_caps_pair(0xFE, 0xDE), 1);
    KH_CHECK_EQ(keymap_caps_pair(0xF7, 0xD7), 0); KH_CHECK_EQ(keymap_caps_pair(0xFF, 0xDF), 0);
}

KH_TEST(keymap_a_layout_character_is_one_in_utf8) {
    uint32_t c = 0;
    KH_CHECK_EQ(keymap_utf8_one("a", 1, &c), 1); KH_CHECK_EQ(c, 'a');
    KH_CHECK_EQ(keymap_utf8_one("\xC3\xA4", 2, &c), 1); KH_CHECK_EQ(c, 0xE4u);
    KH_CHECK_EQ(keymap_utf8_one("\xE2\x82\xAC", 3, &c), 1); KH_CHECK_EQ(c, 0x20ACu);
    KH_CHECK_EQ(keymap_utf8_one("\xF0\x9F\x98\x80", 4, &c), 1); KH_CHECK_EQ(c, 0x1F600u);
    KH_CHECK_EQ(keymap_utf8_one("", 0, &c), 0);
    KH_CHECK_EQ(keymap_utf8_one("ab", 2, &c), 0);              /* two */
    KH_CHECK_EQ(keymap_utf8_one("\xC3", 1, &c), 0);            /* cut short */
    KH_CHECK_EQ(keymap_utf8_one("\xC3\xA4" "a", 3, &c), 0);    /* one and more */
    KH_CHECK_EQ(keymap_utf8_one("\xC1\xA1", 2, &c), 0);        /* overlong a */
    KH_CHECK_EQ(keymap_utf8_one("\xE0\x80\xA1", 3, &c), 0);    /* overlong */
    KH_CHECK_EQ(keymap_utf8_one("\xED\xA0\x80", 3, &c), 0);    /* a surrogate */
    KH_CHECK_EQ(keymap_utf8_one("\xF4\x90\x80\x80", 4, &c), 0); /* past U+10FFFF */
    KH_CHECK_EQ(keymap_utf8_one("\xA4", 1, &c), 0);            /* a continuation */
    KH_CHECK_EQ(keymap_utf8_one("\xC3" "a", 2, &c), 0);        /* not continued */
    KH_CHECK_EQ(keymap_utf8_one("\xF8\x88\x80\x80\x80", 5, &c), 0);
}

/* ---- AltGr, the third level (2.8c5d3c) ---- */

/* qwertz() with @ on AltGr+Q and the euro on AltGr+E, as de.xkkb has */
static const struct keymap_layout *qwertz_altgr(void) {
    static struct keymap_layout l;
    l = *qwertz();
    l.ch[1][KC_1 + 1] = '"';                        /* not the US Shift+2's @ */
    l.ch[2][KC_Q] = '@';
    l.ch[2][KC_E] = 0x20AC;
    l.altgr = 1;
    return &l;
}

KH_TEST(keymap_altgr_is_the_third_level_and_not_alt) {
    struct kb s = { 0 };
    s.l = qwertz_altgr();
    /* right Alt (E0 38) held: Q, E, A (none there); with Shift: Q */
    const unsigned *o = RUN(&s, 0xE0, 0x38, 0x10, 0x90, 0x12, 0x92, 0x1E, 0x9E,
                                0x2A, 0x10, 0x90, 0xAA, 0xE0, 0xB8);
    KH_CHECK_EQ(o[0], '@'); KH_CHECK_EQ(o[1], '@');
    KH_CHECK_EQ(o[2], 0u);                       /* the euro has no old-buffer byte */
    KH_CHECK_EQ(s.ev[0].code, KC_RALT);
    KH_CHECK_EQ(s.ev[0].mods & (KEYMOD_ALT | KEYMOD_ALTGR), KEYMOD_ALTGR);
    KH_CHECK_EQ(s.ev[1].code, KC_Q); KH_CHECK_EQ(s.ev[1].ch, (uint32_t)'@');
    KH_CHECK_EQ(s.ev[1].mods & KEYMOD_HELD, 0u); /* no shortcut's modifier */
    KH_CHECK_EQ(s.ev[3].ch, 0x20ACu);
    KH_CHECK_EQ(s.ev[5].code, KC_A); KH_CHECK_EQ(s.ev[5].ch, 0u);   /* not its first */
    KH_CHECK_EQ(s.ev[8].ch, (uint32_t)'@');      /* Shift or not */
    /* let go: Q is q again; Caps on and AltGr: still @ */
    o = RUN(&s, 0x10, 0x90, 0x3A, 0xBA, 0xE0, 0x38, 0x10, 0x90, 0xE0, 0xB8, 0x3A, 0xBA);
    KH_CHECK_EQ(o[0], 'q'); KH_CHECK_EQ(o[1], '@'); KH_CHECK_EQ(o[2], 0u);
    /* the left Alt key is Alt, and AltGr does not change what it types */
    o = RUN(&s, 0x38, 0x10, 0x90, 0xB8);
    KH_CHECK_EQ(s.ev[1].ch, (uint32_t)'q');
    KH_CHECK_EQ(s.ev[1].mods & (KEYMOD_ALT | KEYMOD_ALTGR), KEYMOD_ALT);
}

KH_TEST(keymap_right_alt_is_alt_on_a_layout_with_no_third_level) {
    struct kb s = { 0 };
    s.l = qwertz();
    const unsigned *o = RUN(&s, 0xE0, 0x38, 0x10, 0xE0, 0xB8);
    KH_CHECK_EQ(o[0], 'q');
    KH_CHECK_EQ(s.ev[1].ch, (uint32_t)'q');
    KH_CHECK_EQ(s.ev[1].mods & (KEYMOD_ALT | KEYMOD_ALTGR), KEYMOD_ALT);
}

KH_TEST(keymap_ctrl_altgr_del_is_the_attention_key) {
    struct kb s = { 0 };
    s.l = qwertz_altgr();
    KH_CHECK_EQ(RUN(&s, 0x1D, 0xE0, 0x38, 0xE0, 0x53)[0], (unsigned)KEY_ATTENTION);
    /* AltGr alone with Delete is not */
    struct kb t = { 0 };
    t.l = qwertz_altgr();
    KH_CHECK_EQ(RUN(&t, 0xE0, 0x38, 0xE0, 0x53, 0xE0, 0xD3)[0], 0u);
}

KH_TEST(keymap_an_old_key_on_the_third_level_is_typed_with_altgr) {
    uint32_t u, m;
    struct key_out o;
    KH_CHECK_EQ(keymap_from_legacy(qwertz_altgr(), '@', &u, &m), 1);
    KH_CHECK_EQ(u, KC_Q); KH_CHECK_EQ(m, KEYMOD_ALTGR);
    keymap_compose(qwertz_altgr(), u, m, &o);
    KH_CHECK_EQ(o.legacy, (unsigned)'@'); KH_CHECK_EQ(o.ch, (uint32_t)'@');
    KH_CHECK_EQ(o.mods & KEYMOD_ALTGR, KEYMOD_ALTGR);
    /* q is still the Q key, unshifted */
    KH_CHECK_EQ(keymap_from_legacy(qwertz_altgr(), 'q', &u, &m), 1);
    KH_CHECK_EQ(u, KC_Q); KH_CHECK_EQ(m, 0u);
}
