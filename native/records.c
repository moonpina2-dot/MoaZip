// A match finder for tables and text with repeated fields. Feed the same LZ
// matches to standard encoders. There is no custom decoder or external
// dictionary. The source version of libdeflate is pinned in build_native.py.
// Build its encoder once in this translation unit so the Huffman writer can
// be shared with the ordinary match finder. See chunk_encoder() for BFINAL.
#include <immintrin.h>
#include <cpuid.h>
#define ZSTD_STATIC_LINKING_ONLY
#include <zstd.h>
#include "chunk_encoder.inc"

#define RECORD_CPU __attribute__((target("sse4.2")))

static inline u32 digit_mask(__m128i x) {
    // Signed comparisons after shifting the start of each range to -128.
    __m128i num = _mm_cmpgt_epi8(_mm_set1_epi8(-128 + 10), _mm_add_epi8(x, _mm_set1_epi8(128 - '0')));
    __m128i lower = _mm_or_si128(x, _mm_set1_epi8(32));
    __m128i hex = _mm_cmpgt_epi8(_mm_set1_epi8(-128 + 6), _mm_add_epi8(lower, _mm_set1_epi8(128 - 'a')));
    return (u32)_mm_movemask_epi8(_mm_or_si128(num, hex));
}

static inline u64 load_word(const u8* p) {
    u64 v;
    memcpy(&v, p, 8);
    return v;
}

static unsigned same_bytes(const u8* p, const u8* q, unsigned limit) {
    unsigned i = 0;
    for (; i + 8 <= limit; i += 8) {
        u64 mismatch = load_word(p + i) ^ load_word(q + i);
        if (mismatch) return i + (__builtin_ctzll(mismatch) >> 3);
    }
    while (i < limit && p[i] == q[i]) ++i;
    return i;
}

// CRC32C is only used to pick a small dictionary slot. A match is always
// confirmed by comparing the original bytes, including after a collision.
RECORD_CPU static inline unsigned field_hash(const u8* p, unsigned n) {
    if (n < 8) return ((load_word(p) & ((1ULL << (8 * n)) - 1)) * 0x9e3779b185ebca87ULL) >> 52;
    u64 h = n;
    for (unsigned i = 0; i + 8 < n; i += 8) h = _mm_crc32_u64(h, load_word(p + i));
    return _mm_crc32_u64(h, load_word(p + n - 8)) & 4095;
}

// Zstandard can encode recently used distances with very few bits. In the
// higher compression modes also look at those distances and nearby records.
// Every candidate is verified against the input before it can be emitted.
enum search { FAST_FIELDS, ZSTD_FIELDS, LZMA_FIELDS, DEFLATE_FIELDS };

struct history {
    u32 recent[4];
    bool lzma;
    union {
        u32 older[4096][4];
        u32 adjacent[16384];
    };
};

static void refine(const u8* data, u32 length, u32 begin, u32 literal, u32 h, u32 previous, u32 field,
                   u32 end, bool deflate, struct history* dict, u32* start, u32* n, u32* distance) {
    u32* recent = dict->recent;
    u32 candidates[10] = {recent[0],        recent[1], recent[2], recent[3], begin + 1 - previous,
                          begin + 1 - field};
    if (deflate) {
        // Deflate has no repeat-distance codes. Look up a field with the
        // same surrounding bytes as well as the nearest two candidates.
        u32 key = (h * 19 + (begin ? data[begin - 1] * 17 : 0) + data[end]) & 16383;
        candidates[6] = begin + 1 - dict->adjacent[key];
        dict->adjacent[key] = begin + 1;
    } else {
        u32* older = dict->older[h];
        for (u32 i = 0; i < 4; ++i) candidates[i + 6] = begin + 1 - older[i];
        memmove(older + 1, older, 3 * sizeof(*older));
        older[0] = field;
    }
    int best = 0;
    for (u32 i = deflate ? 4 : 0; i < (deflate ? 7 : 10); ++i) {
        u32 d = candidates[i];
        if (!d || d > begin || d > 32768 || (i >= 5 && d == candidates[i - 1])) continue;
        u32 p = begin - d, s = begin;
        u32 m = same_bytes(data + s, data + p, MIN(length - s, 258));
        if (m < 5) continue;
        while (s > literal && p && m < 258 && data[s - 1] == data[p - 1]) {
            s--;
            p--;
            m++;
        }
        int recent_price = dict->lzma ? (int)i * 2 - 2 : -2;
        int score = (int)m * 3 - (i < 4 ? recent_price : (31 - __builtin_clz(d)));
        if (deflate && d > 256) score -= 4;
        if (score > best) {
            best = score;
            *distance = d;
            *start = s;
            *n = m;
        }
    }
    if (!deflate && best && (*distance != recent[0] || (!dict->lzma && *start == literal))) {
        if (dict->lzma && *distance != recent[1] && *distance != recent[2]) recent[3] = recent[2];
        if (*distance != recent[1]) recent[2] = recent[1];
        recent[1] = recent[0];
        recent[0] = *distance;
    }
}

RECORD_CPU static u32 find_fields(const u8* data, u32 length, ZSTD_Sequence* seq, u32 capacity,
                                  enum search mode) {
    u32 fields[4096] = {0}, short_values[8192] = {0};
    struct history dict;
    if (mode != FAST_FIELDS) {
        memset(&dict, 0, sizeof(dict));
        dict.recent[0] = 1;
        dict.lzma = mode == LZMA_FIELDS;
        dict.recent[1] = dict.lzma ? 1 : 4;
        dict.recent[3] = dict.lzma ? 1 : 0;
        dict.recent[2] = dict.lzma ? 1 : 8;
    }
    u32 literal = 0, begin = 0, count = 0, matched = 0;
    u64 carry = 0;
    for (u32 i = 0; i + 32 <= length; i += 32) {
        // Find starts and ends of runs of at least three decimal or hex
        // digits. Carry the last three classifications across SIMD groups.
        u32 mask = digit_mask(_mm_loadu_si128((const __m128i*)(data + i))) |
                   (digit_mask(_mm_loadu_si128((const __m128i*)(data + i + 16))) << 16);
        u64 bits = ((u64)mask << 3) | carry;
        carry = bits >> 32;
        u64 middle = (bits >> 1) & (bits >> 2);
        u32 head = (u32)(middle & ~bits & (bits >> 3));
        u32 tail = (u32)(middle & bits & ~(bits >> 3));
        for (u32 pos = head | tail; pos; pos &= pos - 1) {
            u32 k = __builtin_ctz(pos);
            if (tail & (1u << k)) {
                begin = i + k;
                continue;
            }
            u32 end = i + k - 2;
            if (end < begin + 5 || begin < literal || end - begin > 258 || length - begin < 8) continue;
            u32 h = field_hash(data + begin, end - begin);
            u32 field = fields[h], prev = field;
            fields[h] = begin + 1;
            // Short enumerated values often repeat with the field name.
            if (end + 4 <= length) {
                u32 value;
                memcpy(&value, data + end, 4);
                if (!(digit_mask(_mm_cvtsi32_si128((int)value)) & 8)) {
                    u32 key = (h * 73 + _mm_crc32_u32(0, value)) & 8191;
                    u32 other = short_values[key];
                    short_values[key] = begin;
                    if (other && begin - other <= 32768 &&
                        !memcmp(data + other, data + begin, end + 3 - begin))
                        prev = other + 1;
                }
            }
            u32 n = 0, start = begin, distance = 0;
            if (mode != FAST_FIELDS) {
                refine(data, length, begin, literal, h, prev, field, end, mode == DEFLATE_FIELDS, &dict,
                       &start, &n, &distance);
                if (!n) continue;
            } else {
                if (!prev) continue;
                --prev;
                distance = begin - prev;
                if (!distance || distance > 32768) continue;
                n = same_bytes(data + begin, data + prev, MIN(length - begin, 258));
                if (n < 5) continue;
                while (start > literal && prev && n < 258 && data[start - 1] == data[prev - 1]) {
                    start--;
                    prev--;
                    n++;
                }
            }
            if (count >= capacity || start - literal > 65535) return 0;
            seq[count++] = (ZSTD_Sequence){distance, start - literal, n, 0};
            matched += n;
            literal = start + n;
        }
        // Fall back early on ordinary prose, binary and poorly structured
        // data. Avoid a long literal tail on files that change character.
        if (i == 32736 && matched < 20000) return 0;
    }
    if (matched < length * 3 / 5 || length - literal > 65535 || !count) return 0;
    return count;
}

static void emit_literals(struct libdeflate_compressor* c, struct deflate_sequence* s, const u8* p, u32 n) {
    for (u32 j = 0; j < n; j++) c->freqs.litlen[p[j]]++;
    s->litrunlen_and_length = n;
}

// The intermediate stream ends with two legal empty stored blocks. The
// first aligns the stream, the second makes chunk boundaries easy to find
// during parallel extraction. External decoders simply read through them.
static u32 end_chunk(struct deflate_output_bitstream* os, u8* out) {
    if (os->overflow) return 0;
    if (os->more_chunks) {
        static const u8 pad[] = {0, 0, 255, 255, 0, 0, 0, 255, 255};
        if (os->end - os->next < 11) return 0;
        *os->next++ = (u8)os->bitbuf;
        if (os->bitcount > 5) *os->next++ = 0;
        memcpy(os->next, pad, sizeof(pad));
        os->next += sizeof(pad);
    } else if (os->bitcount) {
        if (os->next == os->end) return 0;
        *os->next++ = (u8)os->bitbuf;
    }
    return (u32)(os->next - out);
}

struct libdeflate_compressor* moa_deflater(int level) {
    struct libdeflate_compressor* c = libdeflate_alloc_compressor(level);
    // At maximum level allow the near-optimal parser to inspect longer
    // matches before terminating a search, retaining the original depth.
    if (c && level == 10) c->nice_match_length = 96;
    return c;
}

u32 moa_deflate_chunk(struct libdeflate_compressor* c, const u8* in, u32 len, u8* out) {
    if (len <= c->max_passthrough_size) return 0;
    struct deflate_output_bitstream os = {.more_chunks = true, .next = out, .end = out + len};
    c->impl(c, in, len, &os);
    return end_chunk(&os, out);
}

static u32 deflate_fields(struct libdeflate_compressor* c, const u8* in, u32 len, u8* out,
                          const ZSTD_Sequence* seq, u32 count, bool more) {
    struct deflate_output_bitstream os = {
        .more_chunks = more, .bitbuf = 0, .bitcount = 0, .next = out, .end = out + len, .overflow = false};
    const u8* start = in;
    const u8* p = in;
    struct deflate_sequence* s = c->p.f.sequences;
    deflate_begin_sequences(c, s);
    for (u32 i = 0; i < count; i++) {
        ZSTD_Sequence t = seq[i];
        if (p - start + t.litLength + t.matchLength > 196608 ||
            s >= c->p.f.sequences + FAST_SEQ_STORE_LENGTH) {
            deflate_finish_block(c, &os, start, (u32)(p - start), c->p.f.sequences, false);
            if (os.overflow) return 0;
            s = c->p.f.sequences;
            deflate_begin_sequences(c, s);
            start = p;
        }
        emit_literals(c, s, p, t.litLength);
        deflate_choose_match(c, t.matchLength, t.offset, false, &s);
        p += t.litLength + t.matchLength;
    }
    if (in + len - start > MAX_BLOCK_LENGTH) return 0;
    emit_literals(c, s, p, (u32)(in + len - p));
    deflate_finish_block(c, &os, start, (u32)(in + len - start), c->p.f.sequences, true);
    return end_chunk(&os, out);
}

// Return zero to request the normal encoder. Level-1 libdeflate workspaces
// use the fast sequence store. Only use that layout with a level-1 instance.
u32 moa_encode_records(const u8* in, u32 n, u8* out, ZSTD_CCtx* zstd, struct libdeflate_compressor* df,
                       int more, int level, ZSTD_Sequence* seq) {
    if (n < 65536 || n > 64 * 1024 * 1024 || (!zstd && (!df || df->compression_level != 1))) return 0;
    unsigned a, b, c, d;
    if (!__get_cpuid(1, &a, &b, &c, &d) || !(c & bit_SSE4_2)) return 0;
    if (!seq) return 0;
    enum search mode = level < 5 ? FAST_FIELDS : (zstd ? ZSTD_FIELDS : DEFLATE_FIELDS);
    u32 count = find_fields(in, n, seq, n / 16, mode);
    u32 result = 0;
    if (count) {
        // For very repetitive tables the normal match finder can do better,
        // particularly when long repeated records are nearly identical.
        const size_t probe = 32768;
        size_t sample = zstd ? ZSTD_compressCCtx(zstd, out, probe, in, probe, 1)
                             : libdeflate_deflate_compress(df, in, probe, out, probe);
        if (sample && sample < probe / 16) return 0;
        if (!zstd)
            result = deflate_fields(df, in, n, out, seq, count, more != 0);
        else if (!ZSTD_isError(ZSTD_CCtx_reset(zstd, ZSTD_reset_session_and_parameters)) &&
                 !ZSTD_isError(ZSTD_CCtx_setParameter(zstd, ZSTD_c_compressionLevel, 1)) &&
                 !ZSTD_isError(ZSTD_CCtx_setParameter(zstd, ZSTD_c_minMatch, 3)) &&
                 !ZSTD_isError(ZSTD_CCtx_setParameter(zstd, ZSTD_c_validateSequences, 1))) {
            size_t size = ZSTD_compressSequences(zstd, out, n, seq, count, in, n);
            if (!ZSTD_isError(size) && size < n) result = (u32)size;
        }
        if (sample && sample < probe && (u64)result * probe * 10 > (u64)sample * n * 11) result = 0;
    }

    return result;
}

u32 moa_lzma_matches(const u8* input, u32 length, ZSTD_Sequence* seq, u32 capacity) {
    unsigned a, b, c, d;
    if (!__get_cpuid(1, &a, &b, &c, &d) || !(c & bit_SSE4_2)) return 0;
    return find_fields(input, length, seq, capacity, LZMA_FIELDS);
}
