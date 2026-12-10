# SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
# SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
# The kernel.xkco a disk gets: the tree's, and with SELF_TESTS off, a last
# line turning the self-tests off (kernel/kconfig.h). X Data refuses a key
# given twice, so the tree's file must not set self_tests = false itself:
# it sets true, and this replaces that line.
#   cmake -DIN=<kernel.xkco> -DOUT=<staged> -DSELF_TESTS=ON|OFF -P xkco_stage.cmake
file(READ ${IN} text)
if(NOT SELF_TESTS)
    string(REGEX REPLACE "\nself_tests = true\n" "\nself_tests = false\n" off "${text}")
    if(off STREQUAL text)
        message(FATAL_ERROR "${IN} has no line 'self_tests = true' to turn off")
    endif()
    set(text "${off}")
endif()
file(WRITE ${OUT} "${text}")
