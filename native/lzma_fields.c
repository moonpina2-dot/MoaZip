// Reuse XZ's pinned LZMA1 range coder for fields selected by records.c.
// This translation unit also supplies the normal XZ LZMA1 encoder.
#define ZSTD_STATIC_LINKING_ONLY
#include <zstd.h>
#include "lzma_encoder.c"

extern uint32_t moa_lzma_matches(const uint8_t*, uint32_t, ZSTD_Sequence*, uint32_t);

// The 7Z folder provides the decoded length, so the range stream is terminated
// by its usual five-byte flush without an end-of-payload marker.
static uint32_t encode_fields(const uint8_t* input, uint32_t length, uint8_t* dst, const ZSTD_Sequence* seq,
                              uint32_t count, lzma_lzma1_encoder* coder) {
    const lzma_options_lzma opt = {.lc = 4, .lp = 0, .pb = 0, .mode = LZMA_MODE_FAST, .nice_len = 64};
    coder->fast_mode = true;
    if (lzma_lzma_encoder_reset(coder, &opt) != LZMA_OK || !seq[0].litLength) return 0;
    size_t written = 0;
    lzma_mf mf = {.buffer = (uint8_t*)input};
    rc_bit(&coder->rc, &coder->is_match[0][0], 0);
    rc_bittree(&coder->rc, coder->literal, 8, input[0]);
    if (rc_encode(&coder->rc, dst, &written, length)) return 0;
    uint32_t pos = 0;
    for (uint32_t j = 0; j <= count; j++) {
        uint32_t stop = j == count ? length : pos + seq[j].litLength;
        if (stop < pos || stop > length) return 0;
        if (!j) pos = 1;
        for (; pos < stop; pos++) {
            mf.read_pos = pos + 1;
            mf.read_ahead = 1;
            encode_symbol(coder, &mf, UINT32_MAX, 1, pos);
            if (rc_encode(&coder->rc, dst, &written, length)) return 0;
        }
        if (j == count) break;
        uint32_t len = seq[j].matchLength;
        uint32_t distance = seq[j].offset;
        if (!distance || distance > pos || distance > 32768 || len < 2 || len > 273 || len > length - pos)
            return 0;
        uint32_t back = distance - 1 + REPS;
        for (unsigned i = 0; i < REPS; i++) {
            if (coder->reps[i] == distance - 1) {
                back = i;
                break;
            }
        }
        mf.read_pos = pos + len;
        mf.read_ahead = len;
        encode_symbol(coder, &mf, back, len, pos);
        if (rc_encode(&coder->rc, dst, &written, length)) return 0;
        pos += len;
    }
    rc_flush(&coder->rc);
    if (rc_encode(&coder->rc, dst, &written, length)) return 0;
    return written < length ? (uint32_t)written : 0;
}

uint32_t moa_lzma_fields(const uint8_t* input, uint32_t length, uint8_t* dst) {
    if (length < 65536 || length > 16 * 1024 * 1024) return 0;
    uint32_t capacity = length / 16;
    ZSTD_Sequence* seq = malloc(sizeof(*seq) * capacity);
    if (!seq) return 0;
    uint32_t count = moa_lzma_matches(input, length, seq, capacity);
    uint32_t written = 0;
    if (count) {
        lzma_lzma1_encoder* coder = calloc(1, sizeof(*coder));
        if (coder) {
            written = encode_fields(input, length, dst, seq, count, coder);
            free(coder);
        }
    }
    free(seq);
    return written;
}
