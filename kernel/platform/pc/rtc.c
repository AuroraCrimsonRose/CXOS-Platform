// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/platform/pc/rtc.c */
/* Aurora Tejeda */
/* CMOS RTC - ports 0x70 (register select) / 0x71 (data); read at boot,
   written when the wall clock is set (2.8c5e1). */

#include "rtc.h"
#include "drivers/iowin.h"
#include "sync/spinlock.h"
#include "lib/time/rtcfmt.h"

/* CMOS: write a register number to +0, then read it at +1 */
static struct iowin cmos = IOWIN_PORTS(0x70, 2);
#define CMOS_SELECT 0
#define CMOS_DATA   1

/* The index and the data port are one register read in two steps: a CPU that
   selects between another's select and read hands it the wrong register. One
   user at a time (1.9e3): the boot's read, and a write when the wall clock
   is set (drivers/char/wallclock.c, outside its own lock). Nothing is taken
   under it. */
static spinlock_t cmos_lock = SPINLOCK_INIT(LR_CMOS);

/* CMOS register numbers */
#define RTC_SECONDS 0x00
#define RTC_MINUTES 0x02
#define RTC_HOURS   0x04
#define RTC_DAY     0x07
#define RTC_MONTH   0x08
#define RTC_YEAR    0x09
#define RTC_CENTURY 0x32   /* not always present */
#define RTC_STATUS_A 0x0A
#define RTC_STATUS_B 0x0B

static uint8_t cmos_read(uint8_t reg) {
    iowin_write8(&cmos, CMOS_SELECT, reg);
    return iowin_read8(&cmos, CMOS_DATA);
}

/* is an RTC update in progress? (status A, bit 7) - don't read during one */
static int rtc_updating(void) {
    return cmos_read(RTC_STATUS_A) & 0x80;
}

void rtc_read(struct rtc_time *out) {
    uint32_t f = spin_lock(&cmos_lock);
    /* wait for any in-progress update to finish before reading */
    while (rtc_updating()) { }

    uint8_t sec, min, hour, day, mon, yr, cent = 0;
    uint8_t last_sec, last_min, last_hour, last_day, last_mon, last_yr, last_cent;

    /* read once */
    sec  = cmos_read(RTC_SECONDS);
    min  = cmos_read(RTC_MINUTES);
    hour = cmos_read(RTC_HOURS);
    day  = cmos_read(RTC_DAY);
    mon  = cmos_read(RTC_MONTH);
    yr   = cmos_read(RTC_YEAR);
    cent = cmos_read(RTC_CENTURY);

    /* read repeatedly until two consecutive reads agree (consistent snapshot,
       i.e. the clock didn't tick over in the middle of our reads) */
    do {
        last_sec = sec; last_min = min; last_hour = hour;
        last_day = day; last_mon = mon; last_yr = yr; last_cent = cent;

        while (rtc_updating()) { }
        sec  = cmos_read(RTC_SECONDS);
        min  = cmos_read(RTC_MINUTES);
        hour = cmos_read(RTC_HOURS);
        day  = cmos_read(RTC_DAY);
        mon  = cmos_read(RTC_MONTH);
        yr   = cmos_read(RTC_YEAR);
        cent = cmos_read(RTC_CENTURY);
    } while (sec != last_sec || min != last_min || hour != last_hour ||
             day != last_day || mon != last_mon || yr != last_yr ||
             cent != last_cent);

    /* status B: bit 2 = binary mode (else BCD), bit 1 = 24-hour (else 12) */
    uint8_t status_b = cmos_read(RTC_STATUS_B);
    spin_unlock(&cmos_lock, f);
    int binary   = status_b & 0x04;
    int hour24   = status_b & 0x02;

    out->second = rtcfmt_field_in(sec, binary);
    out->minute = rtcfmt_field_in(min, binary);
    out->hour   = rtcfmt_hour_in(hour, binary, hour24);
    out->day    = rtcfmt_field_in(day, binary);
    out->month  = rtcfmt_field_in(mon, binary);
    yr   = rtcfmt_field_in(yr, binary);
    cent = rtcfmt_field_in(cent, binary);

    /* year: use century register if it looks valid, else assume 20xx */
    if (cent >= 19 && cent <= 21) out->year = (uint16_t)(cent * 100 + yr);
    else                          out->year = (uint16_t)(2000 + yr);
}

static void cmos_write(uint8_t reg, uint8_t v) {
    iowin_write8(&cmos, CMOS_SELECT, reg);
    iowin_write8(&cmos, CMOS_DATA, v);
}

void rtc_write(const struct rtc_time *t) {
    uint32_t f = spin_lock(&cmos_lock);
    uint8_t status_b = cmos_read(RTC_STATUS_B);
    int binary = status_b & 0x04;
    int hour24 = status_b & 0x02;
    /* the century register only where one reads as a century */
    uint8_t cent = rtcfmt_field_in(cmos_read(RTC_CENTURY), binary);
    /* SET (status B bit 7) holds the clock still while its fields change,
       so it never carries from a half-written time */
    cmos_write(RTC_STATUS_B, (uint8_t)(status_b | 0x80));
    cmos_write(RTC_SECONDS, rtcfmt_field_out(t->second, binary));
    cmos_write(RTC_MINUTES, rtcfmt_field_out(t->minute, binary));
    cmos_write(RTC_HOURS,   rtcfmt_hour_out(t->hour, binary, hour24));
    cmos_write(RTC_DAY,     rtcfmt_field_out(t->day, binary));
    cmos_write(RTC_MONTH,   rtcfmt_field_out(t->month, binary));
    cmos_write(RTC_YEAR,    rtcfmt_field_out((uint8_t)(t->year % 100), binary));
    if (cent >= 19 && cent <= 21)
        cmos_write(RTC_CENTURY, rtcfmt_field_out((uint8_t)(t->year / 100), binary));
    cmos_write(RTC_STATUS_B, (uint8_t)(status_b & 0x7F));
    spin_unlock(&cmos_lock, f);
}