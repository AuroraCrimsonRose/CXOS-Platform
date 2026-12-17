// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /CXLite/kernel/drivers/keyboard.h */
/* Aurora Tejeda */

#ifndef KEYBOARD_H
#define KEYBOARD_H

#include <stdint.h>

/* return the next character typed, or 0 if none available */
char keyboard_getchar(void);

/* A key (a USB HID usage, KC_*) went down or came up. Every keyboard driver
   says only this: PS/2 (platform/pc/ps2kbd.c, from IRQ 1) and USB HID alike,
   so nothing above here can tell them apart. keymap.c makes it an event for
   the input handle's holder, or the old buffer's character. Safe from an
   interrupt handler. */
void keyboard_key(uint32_t usage, int down);

/* The layout in force (2.8c5d3b): l, a whole one, replaces it between two
   keys, named name (at most KEYBOARD_LAYOUT_NAME - 1 bytes kept). Until a
   first is given only the fixed keys type (keymap.h). keylayout.c's. */
struct keymap_layout;
#define KEYBOARD_LAYOUT_NAME 16
void keyboard_layout_set(const struct keymap_layout *l, const char *name);

/* Its name, NUL-padded: all zeros while there is none. */
void keyboard_layout_name(char out[KEYBOARD_LAYOUT_NAME]);

/* For tests: the press that types the old buffer's character c (a control
   code is Ctrl+letter, KEY_SHIFT_UP is Shift+Up), as one event with no state
   kept, so no release follows. A c no key of the layout types is dropped. */
void keyboard_inject(unsigned char c);

/* For tests: a press of usage with mods held (KEYMOD_*), one event. */
void keyboard_inject_key(uint32_t usage, uint32_t mods);

/* The secure attention combination was pressed (Ctrl+Alt+Del). Interrupt
   context, or a poll. Not a key: it never reaches the old key buffer. */
void keyboard_attention(void);

/* A USB HID device has come. A reader asleep from before it, with nothing
   that would ever have woken it to poll, looks again. */
void keyboard_usb_arrived(void);

/* The buffer's lock (1.9e4), held from a self-test to show another CPU's
   caller waits for it: the flags to give to keyboard_test_release. */
uint32_t keyboard_test_hold(void);
void     keyboard_test_release(uint32_t f);

/* block until a character is available, then return it. A USB keyboard
   raises no IRQ 1, so with a HID device the wait also ends every 10 ms to
   poll it. */
char keyboard_getchar_blocking(void);

/* Special (non-ASCII) key codes returned by keyboard_getchar(). These are
   values above the ASCII range so they never collide with printable input.
   The shell's line editor checks for these; code that only handles printable
   characters simply won't match them. */
#define KEY_UP        0x80
#define KEY_DOWN      0x81
#define KEY_LEFT      0x82
#define KEY_RIGHT     0x83
#define KEY_PGUP      0x84
#define KEY_PGDN      0x85
#define KEY_SHIFT_UP  0x86   /* Shift+Up - scroll back one line */
#define KEY_SHIFT_DN  0x87   /* Shift+Down - scroll forward one line */
#define KEY_HOME      0x88   /* jump to start of line */
#define KEY_END       0x89   /* jump to end of line */
#define KEY_CTRL_C    0x03   /* Ctrl+C (ETX) - used as "abort" */
#define KEY_ATTENTION 0x100  /* ps2kbd_decode's Ctrl+Alt+Del; never in the buffer */

#endif