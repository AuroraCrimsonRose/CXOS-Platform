// SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0
// SPDX-FileCopyrightText: 2026 Aurora Tejeda (trading as CATX Systems)
/* /kernel/test/host/test_sha256.c */
/* Aurora Tejeda / CATX Systems */
/*
 * lib/crypto/sha256.c: the hash every signature check rests on.
 *
 * The digests are the published FIPS 180-4 examples (NIST CSRC "SHA-256
 * example values"), not values this code produced, so a mistake cannot agree
 * with itself. The streaming test feeds the same message in every split, which
 * is where block-boundary bugs live.
 */
#include "khost.h"
#include "lib/crypto/sha256.h"

#include <stdlib.h>
#include <string.h>

static int digest_is(const uint8_t d[32], const char *hex) {
    for (int i = 0; i < 32; i++) {
        unsigned v;
        char pair[3] = { hex[2 * i], hex[2 * i + 1], 0 };
        v = (unsigned)strtoul(pair, NULL, 16);
        if (d[i] != (uint8_t)v) return 0;
    }
    return 1;
}

KH_TEST(sha256_matches_the_fips_180_4_examples) {
    uint8_t d[32];

    sha256("", 0, d);
    KH_CHECK(digest_is(d, "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"));

    sha256("abc", 3, d);
    KH_CHECK(digest_is(d, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));

    const char *two_blocks = "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq";
    sha256(two_blocks, strlen(two_blocks), d);
    KH_CHECK(digest_is(d, "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"));
}

KH_TEST(sha256_of_a_million_a_streamed_in_odd_pieces) {
    static uint8_t chunk[997];
    memset(chunk, 'a', sizeof chunk);

    struct sha256_ctx c;
    sha256_init(&c);
    size_t left = 1000000;
    while (left) {
        size_t n = left < sizeof chunk ? left : sizeof chunk;
        sha256_update(&c, chunk, n);
        left -= n;
    }
    uint8_t d[32];
    sha256_final(&c, d);
    KH_CHECK(digest_is(d, "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0"));
}

KH_TEST(sha256_streaming_agrees_with_one_shot_at_every_split) {
    uint8_t msg[200];
    for (unsigned i = 0; i < sizeof msg; i++) msg[i] = (uint8_t)(i * 7 + 3);

    /* Lengths around the 55/56/64-byte padding boundaries, and every split. */
    static const size_t lens[] = { 0, 1, 55, 56, 63, 64, 65, 119, 120, 128, 200 };
    for (unsigned li = 0; li < sizeof lens / sizeof lens[0]; li++) {
        size_t len = lens[li];
        uint8_t want[32];
        sha256(msg, len, want);
        for (size_t split = 0; split <= len; split++) {
            struct sha256_ctx c;
            uint8_t got[32];
            sha256_init(&c);
            sha256_update(&c, msg, split);
            sha256_update(&c, msg + split, len - split);
            sha256_final(&c, got);
            KH_CHECK(memcmp(got, want, 32) == 0);
        }
    }
}

KH_TEST(sha256_of_the_896_bit_message) {
    static const char m[] =
        "abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmn"
        "hijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu";
    uint8_t d[32];
    sha256(m, strlen(m), d);
    KH_CHECK(digest_is(d, "cf5b16a778af8380036ce59e7b0492370b249b11e8f07a51afac45037afee9d1"));
}

/* ---- the oracle: the plain loop form sha256.c had until 2.8a′4b --------
 * Kept here, byte copy and all, because the kernel's version was rewritten
 * for speed (unrolled rounds, blocks hashed in place). The FIPS vectors above
 * cover a handful of lengths; this covers every length to 300 from every
 * alignment, which is where an unrolled schedule or an in-place block read
 * would go wrong. */
static uint32_t ref_rotr(uint32_t x, uint32_t n) { return (x >> n) | (x << (32 - n)); }

static const uint32_t REF_K[64] = {
    0x428a2f98u,0x71374491u,0xb5c0fbcfu,0xe9b5dba5u,0x3956c25bu,0x59f111f1u,0x923f82a4u,0xab1c5ed5u,
    0xd807aa98u,0x12835b01u,0x243185beu,0x550c7dc3u,0x72be5d74u,0x80deb1feu,0x9bdc06a7u,0xc19bf174u,
    0xe49b69c1u,0xefbe4786u,0x0fc19dc6u,0x240ca1ccu,0x2de92c6fu,0x4a7484aau,0x5cb0a9dcu,0x76f988dau,
    0x983e5152u,0xa831c66du,0xb00327c8u,0xbf597fc7u,0xc6e00bf3u,0xd5a79147u,0x06ca6351u,0x14292967u,
    0x27b70a85u,0x2e1b2138u,0x4d2c6dfcu,0x53380d13u,0x650a7354u,0x766a0abbu,0x81c2c92eu,0x92722c85u,
    0xa2bfe8a1u,0xa81a664bu,0xc24b8b70u,0xc76c51a3u,0xd192e819u,0xd6990624u,0xf40e3585u,0x106aa070u,
    0x19a4c116u,0x1e376c08u,0x2748774cu,0x34b0bcb5u,0x391c0cb3u,0x4ed8aa4au,0x5b9cca4fu,0x682e6ff3u,
    0x748f82eeu,0x78a5636fu,0x84c87814u,0x8cc70208u,0x90befffau,0xa4506cebu,0xbef9a3f7u,0xc67178f2u
};

static void ref_block(uint32_t st[8], const uint8_t blk[64]) {
    uint32_t w[64];
    for (int i = 0; i < 16; i++)
        w[i] = ((uint32_t)blk[i*4] << 24) | ((uint32_t)blk[i*4+1] << 16) |
               ((uint32_t)blk[i*4+2] << 8) | (uint32_t)blk[i*4+3];
    for (int i = 16; i < 64; i++) {
        uint32_t s0 = ref_rotr(w[i-15],7) ^ ref_rotr(w[i-15],18) ^ (w[i-15] >> 3);
        uint32_t s1 = ref_rotr(w[i-2],17) ^ ref_rotr(w[i-2],19) ^ (w[i-2] >> 10);
        w[i] = w[i-16] + s0 + w[i-7] + s1;
    }
    uint32_t a=st[0],b=st[1],c=st[2],d=st[3],e=st[4],f=st[5],g=st[6],h=st[7];
    for (int i = 0; i < 64; i++) {
        uint32_t S1 = ref_rotr(e,6) ^ ref_rotr(e,11) ^ ref_rotr(e,25);
        uint32_t ch = (e & f) ^ ((~e) & g);
        uint32_t t1 = h + S1 + ch + REF_K[i] + w[i];
        uint32_t S0 = ref_rotr(a,2) ^ ref_rotr(a,13) ^ ref_rotr(a,22);
        uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
        uint32_t t2 = S0 + maj;
        h=g; g=f; f=e; e=d+t1; d=c; c=b; b=a; a=t1+t2;
    }
    st[0]+=a; st[1]+=b; st[2]+=c; st[3]+=d; st[4]+=e; st[5]+=f; st[6]+=g; st[7]+=h;
}

static void ref_sha256(const uint8_t *m, size_t len, uint8_t out[32]) {
    uint32_t st[8] = { 0x6a09e667u,0xbb67ae85u,0x3c6ef372u,0xa54ff53au,
                       0x510e527fu,0x9b05688cu,0x1f83d9abu,0x5be0cd19u };
    uint8_t blk[64];
    size_t i = 0;
    for (; i + 64 <= len; i += 64) { memcpy(blk, m + i, 64); ref_block(st, blk); }
    size_t r = len - i;
    memset(blk, 0, 64);
    memcpy(blk, m + i, r);
    blk[r] = 0x80;
    if (r >= 56) { ref_block(st, blk); memset(blk, 0, 64); }
    uint64_t bits = (uint64_t)len * 8u;
    for (int k = 0; k < 8; k++) blk[63 - k] = (uint8_t)(bits >> (8 * k));
    ref_block(st, blk);
    for (int k = 0; k < 8; k++) {
        out[k*4] = (uint8_t)(st[k] >> 24); out[k*4+1] = (uint8_t)(st[k] >> 16);
        out[k*4+2] = (uint8_t)(st[k] >> 8); out[k*4+3] = (uint8_t)st[k];
    }
}

KH_TEST(sha256_oracle_is_itself_right) {
    /* the oracle earns its place on the same published vectors first */
    uint8_t d[32];
    ref_sha256((const uint8_t *)"abc", 3, d);
    KH_CHECK(digest_is(d, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));
    ref_sha256((const uint8_t *)"", 0, d);
    KH_CHECK(digest_is(d, "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855"));
    static const char m[] = "abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq";
    ref_sha256((const uint8_t *)m, strlen(m), d);
    KH_CHECK(digest_is(d, "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1"));
}

KH_TEST(sha256_agrees_with_the_oracle_at_every_length_and_alignment) {
    /* bytes that are not a pattern a schedule mistake could fold away */
    static uint8_t buf[300 + 8];
    uint32_t x = 0x9e3779b9u;
    for (unsigned i = 0; i < sizeof buf; i++) { x = x * 1664525u + 1013904223u; buf[i] = (uint8_t)(x >> 24); }

    for (size_t off = 0; off < 4; off++) {
        for (size_t len = 0; len <= 300; len++) {
            const uint8_t *m = buf + off;
            uint8_t want[32], got[32];
            ref_sha256(m, len, want);
            sha256(m, len, got);
            KH_CHECK(memcmp(got, want, 32) == 0);

            /* streamed in three pieces: a partial block topped up, whole
               blocks in place, then a tail */
            size_t s1 = len / 3, s2 = len - len / 5;
            struct sha256_ctx c;
            sha256_init(&c);
            sha256_update(&c, m, s1);
            sha256_update(&c, m + s1, s2 - s1);
            sha256_update(&c, m + s2, len - s2);
            sha256_final(&c, got);
            KH_CHECK(memcmp(got, want, 32) == 0);
        }
    }
}
