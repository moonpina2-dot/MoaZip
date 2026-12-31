#include "moa.hpp"
#include <libdeflate.h>
#define ZSTD_STATIC_LINKING_ONLY
#include <zstd.h>
#include <compressapi.h>

namespace moa {
extern "C" u32 moa_encode_records(const byte*, u32, byte*, ZSTD_CCtx*, libdeflate_compressor*, int, int,
                                  ZSTD_Sequence*);
extern "C" u32 moa_deflate_chunk(libdeflate_compressor*, const byte*, u32, byte*);
extern "C" libdeflate_compressor* moa_deflater(int);
u32 checksum(const void* data, size_t length, u32 initial) {
    return length ? libdeflate_crc32(initial, data, length) : initial;
}

// One workspace per active worker. Reuse both match tables and allocation
// state between files. No native payload is extracted or loaded from disk.
struct Codec::Impl {
    libdeflate_compressor* fields = nullptr;
    libdeflate_compressor* deflater = nullptr;
    int deflateLevel = -1;
    libdeflate_decompressor* inflater = nullptr;
    ZSTD_CCtx* zc = nullptr;
    std::unique_ptr<ZSTD_Sequence[]> seq;
    size_t slots = 0;
    ZSTD_Sequence* workspace(size_t n) {
        if (n < 65536) return nullptr;
        if (n / 16 > slots) {
            slots = n / 16;
            seq.reset(new ZSTD_Sequence[slots]);
        }
        return seq.get();
    }
    ZSTD_DCtx* zd = nullptr;
    DECOMPRESSOR_HANDLE xp = nullptr;
    ~Impl() {
        libdeflate_free_compressor(fields);
        libdeflate_free_compressor(deflater);
        libdeflate_free_decompressor(inflater);
        ZSTD_freeCCtx(zc);
        ZSTD_freeDCtx(zd);
        if (xp) CloseDecompressor(xp);
    }
};

Codec::Codec() : state(new Impl) {}
Codec::~Codec() = default;

u32 Codec::encode(Method method, const byte* raw, u32 count, byte* out, int level, bool more) {
    if (count < 16 || method == Method::Store) return 0;
    auto& s = *state;
    size_t written;
    if (method == Method::Zstd) {
        if (!s.zc) s.zc = ZSTD_createCCtx();
        if (!s.zc) throw std::bad_alloc();
        if (auto n = moa_encode_records(raw, count, out, s.zc, nullptr, 0, level, s.workspace(count)))
            return n;
        written = ZSTD_compressCCtx(s.zc, out, count, raw, count, level);
        if (ZSTD_isError(written)) return 0;
    } else {
        if (count >= 65536 && level <= 7) {
            if (!s.fields) s.fields = libdeflate_alloc_compressor(1);
            if (auto n =
                    moa_encode_records(raw, count, out, nullptr, s.fields, more, level, s.workspace(count)))
                return n;
        }
        if (s.deflateLevel != level) {
            libdeflate_free_compressor(s.deflater);
            s.deflater = moa_deflater(level);
            if (!s.deflater) throw std::bad_alloc();
            s.deflateLevel = level;
        }
        if (more) return moa_deflate_chunk(s.deflater, raw, count, out);
        written = libdeflate_deflate_compress(s.deflater, raw, count, out, count);
    }
    return written < count ? (u32)written : 0;
}

void Codec::decode(const Block& b, const byte* data, byte* raw) {
    auto& s = *state;
    switch (b.method) {
    case Method::Solid:
        throw Fallback; // solid members are decoded as a group
    case Method::Store:
        require(b.raw == b.stored);
        if (raw != data && b.raw) memcpy(raw, data, b.raw);
        return;
    case Method::StreamZstd:
    case Method::Zstd:
        if (!s.zd) s.zd = ZSTD_createDCtx();
        if (!s.zd) throw std::bad_alloc();
        require(ZSTD_decompressDCtx(s.zd, raw, b.raw, data, b.stored) == b.raw);
        return;
    case Method::Fragment:
    case Method::Deflate: {
        if (!s.inflater) s.inflater = libdeflate_alloc_decompressor();
        if (!s.inflater) throw std::bad_alloc();
        size_t used = 0, decoded = 0;
        auto result =
            libdeflate_deflate_decompress_ex(s.inflater, data, b.stored, raw, b.raw, &used, &decoded);
        require(result == LIBDEFLATE_SUCCESS && used == b.stored && decoded == b.raw);
        return;
    }
    case Method::Xpress: {
        if (!s.xp && !CreateDecompressor(COMPRESS_ALGORITHM_XPRESS_HUFF, nullptr, &s.xp))
            io_error(L"Windows 압축 초기화");
        size_t written = 0;
        require(Decompress(s.xp, const_cast<byte*>(data), b.stored, raw, b.raw, &written) &&
                written == b.raw);
    }
    }
}

// A large MOA block can have a small decoder window. Only select streaming
// for one complete frame with a known size, keeping other files on the
// original decoder (including multi-frame and partial legacy blocks).
bool Codec::smallWindow(const File& file, const Block& b) {
    if (b.raw <= 2 * MiB || b.stored > 2 * MiB) return false;
    byte header[ZSTD_FRAMEHEADERSIZE_MAX];
    auto n = std::min<u32>(sizeof(header), b.stored);
    file.read(b.offset, header, n);
    ZSTD_frameHeader info{};
    return !ZSTD_getFrameHeader(&info, header, n) && info.frameType == ZSTD_frame &&
           info.frameContentSize == b.raw && info.windowSize <= segment;
}

void Codec::stream(const Block& b, const byte* input, byte* scratch,
                   const std::function<void(u32)>& consume) {
    auto& d = state->zd;
    if (!d) d = ZSTD_createDCtx();
    if (!d) throw std::bad_alloc();
    require(!ZSTD_isError(ZSTD_DCtx_reset(d, ZSTD_reset_session_and_parameters)));
    ZSTD_inBuffer in{input, b.stored, 0};
    u32 remaining = b.raw;
    for (;;) {
        ZSTD_outBuffer out{scratch, segment, 0};
        size_t start = in.pos;
        size_t next = ZSTD_decompressStream(d, &out, &in);
        require(!ZSTD_isError(next) && out.pos <= remaining);
        if (out.pos) consume((u32)out.pos);
        remaining -= (u32)out.pos;
        if (!next) break;
        require(out.pos || in.pos > start);
    }
    require(!remaining);
    // A concatenation of frames needs the general compatibility reader.
    support(in.pos == in.size);
}
} // namespace moa

namespace moa {
// CRC-32 of a concatenation. Precompute the linear shift for each power of
// two in the following span's size. This avoids re-reading all prior data.
namespace {
u32 apply_shift(const u32* matrix, u32 value) {
    u32 result = 0;
    for (; value; value >>= 1, ++matrix)
        if (value & 1) result ^= *matrix;
    return result;
}
struct Shifts {
    u32 power[32][32]{};
    Shifts() {
        for (unsigned j = 0; j < 32; ++j) {
            u32 x = 1u << j;
            for (int k = 0; k < 8; ++k) x = (x >> 1) ^ ((x & 1) ? 0xedb88320u : 0);
            power[0][j] = x;
        }
        for (int i = 1; i < 32; ++i)
            for (int j = 0; j < 32; ++j) power[i][j] = apply_shift(power[i - 1], power[i - 1][j]);
    }
};
} // namespace
u32 join_crc(u32 crc, u32 next, u32 length) {
    static const Shifts tables;
    for (unsigned i = 0; length; length >>= 1, ++i)
        if (length & 1) crc = apply_shift(tables.power[i], crc);
    return crc ^ next;
}
} // namespace moa
