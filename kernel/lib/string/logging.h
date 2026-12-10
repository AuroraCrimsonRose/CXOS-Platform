// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/lib/string/logging.h */
/* Aurora Tejeda / CATX Systems */
/*
 * Severity-tagged kernel logging, built on the console primitives. Lines have a
 * fixed, column-aligned shape:
 *
 *     [tag     ] - [SEV ] - message
 *
 * The tag (a subsystem name) is left-aligned in an 8-col field; the severity is
 * one of a fixed set of presets, left-aligned in its own 4-col field. Because both fields are
 * fixed width, the message column lines up across every log line, and child
 * detail lines indent to sit under that same column.
 *
 * Severity presets (name / color):
 *     SEV_INFO  INFO  light blue     SEV_OK    OK    green
 *     SEV_WARN  WARN  yellow         SEV_ERR   ERR   red
 *     SEV_FAIL  FAIL  red            SEV_EXP   EXP   grey
 *
 * SEV_EXP is never asked for: it is how an SEV_ERR line is logged while
 * klog_expect is on (the self-tests, whose faults are deliberate). A line
 * tagged KTEST keeps SEV_ERR, since that is a self-test saying it failed. So
 * an [ERR ] line in a boot log is always a real error.
 *
 * NOTE: not pure - drives the console. Lives in lib/string as the text/log
 * layer; relocate beside console.c if that coupling ever matters.
 */

#ifndef LOGGING_H
#define LOGGING_H

#include <stdint.h>
#include "color.h"

/* field widths (tag is capped/left-aligned at LOG_TAG_W; longer tags truncate) */
#define LOG_TAG_W   8
#define LOG_SEV_W   4

/* default color for numeric values printed inside a log line */
#define LOG_COLOR_VALUE  VGA_ATTR(VGA_WHITE, VGA_BLACK)

/* severity presets - keep in sync with sev_tbl[] in logging.c */
typedef enum {
    SEV_INFO = 0,
    SEV_OK,
    SEV_WARN,
    SEV_ERR,
    SEV_FAIL,
    SEV_EXP          /* an error the self-tests caused on purpose: klog_expect */
} log_sev_t;

/* "[ tag ] - [ SEV ] - msg" */
void klog(const char *tag, log_sev_t sev, const char *msg);

/* same, with a value: "...- label<value><suffix>", value in value_attr.
   label/suffix may be NULL. */
void klog_u32(const char *tag, log_sev_t sev,
              const char *label, uint32_t value, uint8_t value_attr,
              const char *suffix);

/* child / detail line, indented to align under the message column. */
void klog_child(const char *msg);
void klog_child_u32(const char *label, uint32_t value, uint8_t value_attr,
                    const char *suffix);

/* A line for the serial port and the ring only, never the screen. */
void klog_offscreen(const char *tag, log_sev_t sev, const char *msg);

/* From now on, lines below SEV_ERR go to the serial port and the log ring but
   not the screen. Called when a foreground program first writes to the
   console; there is no way back. */
void klog_quiet(void);
int  klog_is_quiet(void);

/* While on, an SEV_ERR line not tagged KTEST is logged as SEV_EXP: kmain
   turns it on for the self-tests and off after them. */
void klog_expect(int on);

/* The severity a line tagged `tag` asked for as `sev` is logged with now. */
log_sev_t klog_as_logged(const char *tag, log_sev_t sev);

#endif