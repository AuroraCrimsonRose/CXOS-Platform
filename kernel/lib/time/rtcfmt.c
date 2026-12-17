// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/lib/time/rtcfmt.c */
/* Aurora Tejeda / CATX Systems */
/* The PC clock's field formats: rtcfmt.h. */
#include "rtcfmt.h"

uint8_t rtcfmt_from_bcd(uint8_t v) { return (uint8_t)((v & 0x0F) + (v >> 4) * 10); }
uint8_t rtcfmt_to_bcd(uint8_t v)   { return (uint8_t)(((v / 10) << 4) | (v % 10)); }

uint8_t rtcfmt_field_in(uint8_t raw, int binary)  { return binary ? raw : rtcfmt_from_bcd(raw); }
uint8_t rtcfmt_field_out(uint8_t v, int binary)   { return binary ? v : rtcfmt_to_bcd(v); }

uint8_t rtcfmt_hour_in(uint8_t raw, int binary, int hour24) {
    uint8_t h = rtcfmt_field_in((uint8_t)(raw & 0x7F), binary);
    if (hour24) return h;
    /* 12 AM is midnight, 12 PM noon */
    return (uint8_t)(h % 12 + ((raw & 0x80) ? 12 : 0));
}

uint8_t rtcfmt_hour_out(uint8_t hour, int binary, int hour24) {
    if (hour24) return rtcfmt_field_out(hour, binary);
    uint8_t h = (uint8_t)(hour % 12 == 0 ? 12 : hour % 12);
    return (uint8_t)(rtcfmt_field_out(h, binary) | (hour >= 12 ? 0x80 : 0));
}
