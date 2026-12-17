// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/drivers/input/keylayout.h */
/* Aurora Tejeda / CATX Systems */
/*
 * Keyboard layouts as data (2.8c5d3b): /System/Keyboard/<name>.xkkb, an X
 * Data document the kernel reads and checks whole before it puts it in
 * force (keymap.h has none compiled in).
 *
 *   name = "English (US)"            // what Settings shows: 1 to 47 bytes
 *   keys = [
 *       [0x04, "a", "A"],            // a HID usage, unshifted, with Shift
 *       [0x1E, "1", "!"],
 *       [0x31, "\\", "|"],
 *       [0x14, "q", "Q", "@"],       // and with AltGr (2.8c5d3c)
 *       ...
 *   ]
 *
 * A key is a usage a layout may give characters (keymap_layout_key: not
 * Enter, Esc, Backspace, Tab, Space, the F keys, the navigation keys or
 * the locks, which are the same on every keyboard), each at most once,
 * with two strings of one character each in UTF-8 ("" for none), none a
 * control character, and a third for AltGr if the key has one. A layout
 * with any third level makes the right Alt key AltGr (keymap.h). A key
 * whose two are a letter and its capital
 * (keymap_caps_pair) is one Caps Lock turns over. A key the file leaves
 * out types nothing. Anything else - a syntax error, an unknown key, a
 * value of the wrong kind, a key out of range or given twice, two
 * characters in one string - refuses the whole file, and the layout in
 * force stays as it was, as kernel.xkco's refusal keeps the built-in
 * values (kconfig.h).
 *
 * The kernel reads the US layout at boot (KEYLAYOUT_BOOT), before anything
 * reads a key; the display server then puts the user's choice in force
 * (SYS_KEYBOARD_LAYOUT, input.xuco's `layout`). The build checks every
 * file with `cxk check-xdata` before staging it.
 */
#ifndef DRIVERS_INPUT_KEYLAYOUT_H
#define DRIVERS_INPUT_KEYLAYOUT_H

#include <stdint.h>
#include "keymap.h"

#define KEYLAYOUT_DIR   "/System/Keyboard/"
#define KEYLAYOUT_EXT   ".xkkb"
#define KEYLAYOUT_BOOT  "us"
#define KEYLAYOUT_CAP   8192     /* largest file read; bigger is refused */
#define KEYLAYOUT_TITLE 48       /* name = "...": its bytes with the NUL */

/* Check and read a document. On success returns 0 and fills *out and, if
   title is not 0, title (KEYLAYOUT_TITLE bytes). On failure returns
   nonzero, leaves both untouched, and sets *err_at to the byte offset and
   *why to a message. Touches nothing else, so the self-tests can run it on
   any text. */
int keylayout_parse(const char *s, uint32_t len, struct keymap_layout *out,
                    char *title, uint32_t *err_at, const char **why);

/* 1 if name is one a layout may have: 1 to KBLAYOUT_NAME - 1 bytes of
   a-z, 0-9 and '-'. Only such a name becomes a path. */
int keylayout_name_ok(const char *name);

/* Read KEYLAYOUT_DIR<name>KEYLAYOUT_EXT and put it in force, or refuse it
   and leave the layout as it was. Logs either way. 0, E_INVALID_ARGS (a
   bad name, or the file refused), E_NOT_FOUND (no such file), or E_IO.
   Holds the storage lock while it reads, so never with a spinlock held. */
int keylayout_load(const char *name);

/* At boot: KEYLAYOUT_BOOT, after the system volume is up and before the
   self-tests or the executive read a key. */
void keylayout_boot(void);

/* How many KBLAYOUT_SETs were asked since boot, whatever came of them. */
uint32_t keylayout_asked(void);

#endif
