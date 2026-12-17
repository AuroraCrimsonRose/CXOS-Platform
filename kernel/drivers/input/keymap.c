// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/input/keymap.c */
/* Aurora Tejeda / CATX Systems */
/* Keys for every keyboard, from HID usages (keymap.h says why and how). */

#include <stdint.h>
#include "keymap.h"
#include "keyboard.h"   /* KEY_* */
#include "cxk_abi.h"    /* KC_*, KEYMOD_*, KEYEV_* */

#define KP_ENTER 0x58
#define KP_1     0x59
#define KP_0     0x62

/* The keys that type the same on every keyboard, whatever the layout. */
static uint32_t fixed_char(uint32_t u) {
    switch (u) {
        case KC_ENTER: case KP_ENTER: return '\n';
        case KC_ESC:       return 0x1B;
        case KC_BACKSPACE: return '\b';
        case KC_TAB:       return '\t';
        case KC_SPACE:     return ' ';
        default:           return 0;
    }
}

int keymap_layout_key(uint32_t u) {
    if (u < KC_A || u >= KEYMAP_USAGES) return 0;
    if (fixed_char(u)) return 0;
    if (u >= KC_CAPS && u <= KC_NUMLOCK) return 0;   /* Caps Lock .. Num Lock */
    return 1;
}

int keymap_layout_char(uint32_t c) {
    if (c < 0x20 || (c >= 0x7F && c < 0xA0)) return 0;
    if (c >= 0xD800 && c <= 0xDFFF) return 0;        /* surrogates */
    return c <= 0x10FFFF;
}

int keymap_caps_pair(uint32_t lo, uint32_t up) {
    if (lo >= 'a' && lo <= 'z') return up == lo - 0x20;
    if (lo >= 0xE0 && lo <= 0xFE && lo != 0xF7) return up == lo - 0x20;
    return 0;
}

static int is_letter(uint32_t u) { return u >= KC_A && u <= KC_Z; }

/* The right Alt key is AltGr on a layout with a third level, as on Haiku's
   and Serenity's keymaps (Mod_AltGr), and plain Alt on any other. */
static uint32_t mod_bit(const struct keymap_layout *l, uint32_t u) {
    switch (u) {
        case KC_LSHIFT: case KC_RSHIFT: return KEYMOD_SHIFT;
        case KC_LCTRL:  case KC_RCTRL:  return KEYMOD_CTRL;
        case KC_RALT:   return (l && l->altgr) ? KEYMOD_ALTGR : KEYMOD_ALT;
        case KC_LALT:   return KEYMOD_ALT;
        case KC_LSUPER: case KC_RSUPER: return KEYMOD_SUPER;
        default: return 0;
    }
}

/* With Num Lock off the keypad is the navigation keys, and says so in its
   code: a program asks for KC_UP, not for "keypad 8 while Num Lock is off". */
static uint32_t keypad_nav(uint32_t u) {
    switch (u) {
        case 0x5F: return KC_HOME;   case 0x60: return KC_UP;
        case 0x61: return KC_PGUP;   case 0x5C: return KC_LEFT;
        case 0x5E: return KC_RIGHT;  case KP_1: return KC_END;
        case 0x5A: return KC_DOWN;   case 0x5B: return KC_PGDN;
        case KP_0: return KC_INSERT; case KC_KP_PERIOD: return KC_DELETE;
        default:   return 0;
    }
}

static unsigned legacy_nav(uint32_t code, uint32_t held) {
    int shift = (held & KEYMOD_SHIFT) != 0;
    switch (code) {
        case KC_HOME:  return KEY_HOME;
        case KC_PGUP:  return KEY_PGUP;
        case KC_END:   return KEY_END;
        case KC_PGDN:  return KEY_PGDN;
        case KC_RIGHT: return KEY_RIGHT;
        case KC_LEFT:  return KEY_LEFT;
        case KC_DOWN:  return shift ? KEY_SHIFT_DN : KEY_DOWN;
        case KC_UP:    return shift ? KEY_SHIFT_UP : KEY_UP;
        default:       return 0;
    }
}

static int caps_key(const struct keymap_layout *l, uint32_t u) {
    return (l->caps[u >> 5] >> (u & 31)) & 1;
}

/* What a press of usage gives with these modifiers and locks. */
static void compose(const struct keymap_layout *l, uint32_t usage, uint32_t held,
                    uint32_t locks, struct key_out *o) {
    uint32_t code = usage;
    if ((locks & KEYMOD_NUM) == 0 && usage >= KP_1 && usage <= KC_KP_PERIOD) {
        uint32_t nav = keypad_nav(usage);
        if (nav) code = nav;
    }
    o->code = code;
    o->mods = held | locks;
    o->ch = 0;
    o->legacy = 0;
    o->attention = 0;
    if (mod_bit(l, usage) || usage == KC_CAPS || usage == KC_NUMLOCK) return;
    unsigned nav = legacy_nav(code, held);
    if (nav) { o->legacy = nav; return; }
    uint32_t c = fixed_char(code);
    if (!c && l && keymap_layout_key(code)) {
        int level = (held & KEYMOD_SHIFT) != 0;
        /* Caps Lock turns letters over and nothing else */
        if ((locks & KEYMOD_CAPS) && caps_key(l, code)) level ^= 1;
        /* AltGr is the third level, Shift or not, Caps Lock or not; a key
           with none there types nothing, not its first */
        if (held & KEYMOD_ALTGR) level = 2;
        c = l->ch[level][code];
    }
    if (keymap_layout_char(c)) o->ch = c;
    if (c < 0x80) o->legacy = c;
    /* Ctrl+letter is the control code in the old buffer, as it always was
       from both drivers (Ctrl+C is 3): the letter typed, or on a layout
       whose letter keys type no Latin letter (or with none), the key's
       place; the event keeps the character */
    if (held & KEYMOD_CTRL) {
        uint32_t a = c | 0x20;
        if (a >= 'a' && a <= 'z') o->legacy = a - 'a' + 1;
        else if (is_letter(code)) o->legacy = code - KC_A + 1;
    }
}

void keymap_init(struct keymap_state *s) {
    for (int i = 0; i < 8; i++) s->down[i] = 0;
    s->locks = KEYMOD_NUM;
}

static uint32_t held_of(const struct keymap_state *s, const struct keymap_layout *l) {
    uint32_t m = 0;
    for (uint32_t u = KC_LCTRL; u <= KC_RSUPER; u++)
        if (s->down[u >> 5] & (1u << (u & 31))) m |= mod_bit(l, u);
    return m;
}

uint32_t keymap_mods(const struct keymap_state *s, const struct keymap_layout *l) {
    return held_of(s, l) | s->locks;
}

int keymap_feed(struct keymap_state *s, const struct keymap_layout *l,
                uint32_t usage, int down, struct key_out *out) {
    if (usage > 0xFF || usage < KC_A) return 0;
    uint32_t bit = 1u << (usage & 31);
    uint32_t *w = &s->down[usage >> 5];
    int was = (*w & bit) != 0;
    if (!down) {
        if (!was) return 0;          /* nothing held to let go of */
        *w &= ~bit;
        compose(l, usage, held_of(s, l), s->locks, out);
        out->mods |= KEYEV_RELEASE;
        out->ch = 0;
        out->legacy = 0;
        return 1;
    }
    *w |= bit;
    if (was && (mod_bit(l, usage) || usage == KC_CAPS || usage == KC_NUMLOCK)) return 0;  /* a held modifier's typematic */
    if (!was && usage == KC_CAPS) s->locks ^= KEYMOD_CAPS;
    if (!was && usage == KC_NUMLOCK) s->locks ^= KEYMOD_NUM;
    uint32_t held = held_of(s, l);
    compose(l, usage, held, s->locks, out);
    if ((usage == KC_DELETE || usage == KC_KP_PERIOD)
        && (held & KEYMOD_CTRL) && (held & (KEYMOD_ALT | KEYMOD_ALTGR))) {
        /* the combination, once a press however long it is held; AltGr
           is the right Alt key still, wherever a layout puts it */
        out->legacy = 0;
        out->attention = !was;
        return 0;
    }
    if (was) out->mods |= KEYEV_REPEAT;
    return 1;
}

void keymap_compose(const struct keymap_layout *l, uint32_t usage, uint32_t mods,
                    struct key_out *out) {
    compose(l, usage, mods & (KEYMOD_HELD | KEYMOD_ALTGR), KEYMOD_NUM, out);
}

int keymap_from_legacy(const struct keymap_layout *l, unsigned c,
                       uint32_t *usage, uint32_t *mods) {
    *mods = 0;
    switch (c) {
        case '\b': *usage = KC_BACKSPACE; return 1;
        case '\t': *usage = KC_TAB; return 1;
        case '\n': *usage = KC_ENTER; return 1;
        case ' ':  *usage = KC_SPACE; return 1;
        case 0x1B: *usage = KC_ESC; return 1;
        case KEY_UP:    *usage = KC_UP; return 1;
        case KEY_DOWN:  *usage = KC_DOWN; return 1;
        case KEY_LEFT:  *usage = KC_LEFT; return 1;
        case KEY_RIGHT: *usage = KC_RIGHT; return 1;
        case KEY_PGUP:  *usage = KC_PGUP; return 1;
        case KEY_PGDN:  *usage = KC_PGDN; return 1;
        case KEY_HOME:  *usage = KC_HOME; return 1;
        case KEY_END:   *usage = KC_END; return 1;
        case KEY_SHIFT_UP: *usage = KC_UP;   *mods = KEYMOD_SHIFT; return 1;
        case KEY_SHIFT_DN: *usage = KC_DOWN; *mods = KEYMOD_SHIFT; return 1;
        default: break;
    }
    if (c >= 1 && c <= 26) {
        /* the key that types the letter, with Ctrl: by its place if none does */
        *usage = KC_A + c - 1;
        *mods = KEYMOD_CTRL;
        if (!l) return 1;
        for (uint32_t u = KC_A; u < KEYMAP_USAGES; u++)
            if (keymap_layout_key(u) && l->ch[0][u] == 'a' + c - 1) { *usage = u; break; }
        return 1;
    }
    if (!l) return 0;
    /* the main block before the keypad, so '1' is the 1 key */
    for (uint32_t u = KC_A; u < KEYMAP_USAGES; u++) {
        if (!keymap_layout_key(u)) continue;
        if (l->ch[0][u] == c) { *usage = u; return 1; }
        if (l->ch[1][u] == c) { *usage = u; *mods = KEYMOD_SHIFT; return 1; }
    }
    /* then AltGr's, the third level: @ is AltGr+Q on a German keyboard */
    for (uint32_t u = KC_A; u < KEYMAP_USAGES; u++)
        if (keymap_layout_key(u) && l->ch[2][u] == c) { *usage = u; *mods = KEYMOD_ALTGR; return 1; }
    return 0;
}

int keymap_utf8_one(const char *s, uint32_t n, uint32_t *cp) {
    const unsigned char *u = (const unsigned char *)s;
    if (n == 0) return 0;
    uint32_t c, need;
    if (u[0] < 0x80)              { c = u[0];        need = 0; }
    else if ((u[0] & 0xE0) == 0xC0) { c = u[0] & 0x1F; need = 1; }
    else if ((u[0] & 0xF0) == 0xE0) { c = u[0] & 0x0F; need = 2; }
    else if ((u[0] & 0xF8) == 0xF0) { c = u[0] & 0x07; need = 3; }
    else return 0;
    if (n != need + 1) return 0;               /* one character, whole */
    for (uint32_t i = 1; i <= need; i++) {
        if ((u[i] & 0xC0) != 0x80) return 0;
        c = (c << 6) | (u[i] & 0x3F);
    }
    /* the shortest form only, so one character has one spelling */
    static const uint32_t least[4] = { 0, 0x80, 0x800, 0x10000 };
    if (c < least[need]) return 0;
    if (c > 0x10FFFF || (c >= 0xD800 && c <= 0xDFFF)) return 0;
    *cp = c;
    return 1;
}
