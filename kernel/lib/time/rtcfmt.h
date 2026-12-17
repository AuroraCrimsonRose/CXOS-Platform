// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/lib/time/rtcfmt.h */
/* Aurora Tejeda / CATX Systems */
/*
 * The PC clock's field formats (platform/pc/rtc.c), pure so the host tests
 * hold them: BCD or binary as status B's bit 2 says, and the hour in 24 or 12
 * hours as its bit 1 says. In 12 hours the hour is 1 to 12 with bit 7 for PM:
 * midnight is 12 AM and noon 12 PM.
 */
#ifndef CXK_RTCFMT_H
#define CXK_RTCFMT_H

#include <stdint.h>

uint8_t rtcfmt_from_bcd(uint8_t v);
uint8_t rtcfmt_to_bcd(uint8_t v);        /* v 0-99 */
/* A field other than the hour, as the clock keeps it, to binary and back. */
uint8_t rtcfmt_field_in(uint8_t raw, int binary);
uint8_t rtcfmt_field_out(uint8_t v, int binary);
/* The hour register to 0-23, and 0-23 to the hour register. */
uint8_t rtcfmt_hour_in(uint8_t raw, int binary, int hour24);
uint8_t rtcfmt_hour_out(uint8_t hour, int binary, int hour24);

#endif
