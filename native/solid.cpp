#include "moa.hpp"
#include <lzma.h>
#include <exception>
#include <system_error>
#include <semaphore>

namespace moa {
extern "C" u32 moa_lzma_fields(const byte*, u32, byte*);

u32 pack_lzma(Solid& group, const byte* input, byte* output, bool header) {
    if (group.raw < 16) return 0;
    if (!header && group.raw >= 64 * KiB) {
        // A very small first frame indicates long identical records, for
        // which the standard dictionary generally finds longer matches.
        Codec probe;
        u32 n = probe.encode(Method::Zstd, input, 32 * KiB, output, 1);
        if (!n || n >= 2 * KiB) {
            u32 size = moa_lzma_fields(input, group.raw, output);
            if (size && (!n || u64(size) * 32 * KiB * 10 <= u64(n) * group.raw * 11)) {
                group.properties = 4;
                group.dictionary = 32768;
                return size;
            }
        }
    }
    lzma_options_lzma opts{};
    opts.dict_size = std::clamp<u32>(group.raw, 4096, header ? 64 * KiB : MiB);
    opts.lc = 3;
    opts.pb = 2;
    opts.mode = header ? LZMA_MODE_FAST : LZMA_MODE_NORMAL;
    opts.nice_len = 64;
    opts.mf = header ? LZMA_MF_HC4 : LZMA_MF_BT4;
    lzma_filter filters[] = {{LZMA_FILTER_LZMA1EXT, &opts}, {LZMA_VLI_UNKNOWN, nullptr}};
    size_t written = 0;
    auto result = lzma_raw_buffer_encode(filters, nullptr, input, group.raw, output, &written, group.raw);
    if (result == LZMA_MEM_ERROR) throw std::bad_alloc();
    if (result == LZMA_BUF_ERROR || written >= group.raw) return 0;
    require(result == LZMA_OK && written > 0);
    group.properties = 0x5d;
    group.dictionary = opts.dict_size;
    return (u32)written;
}

namespace {
void begin(lzma_stream& stream, const Solid& s) {
    lzma_options_lzma options{};
    options.dict_size = std::clamp<u32>(s.dictionary, 4096, std::max(4096u, s.raw));
    support(options.dict_size <= 192 * MiB);
    const bool lzma2 = s.properties == 0xff;
    if (!lzma2) {
        options.lc = s.properties % 9;
        options.lp = s.properties / 9 % 5;
        options.pb = s.properties / 45;
        support(options.lc + options.lp <= 4 && options.pb <= 4);
        options.ext_flags = LZMA_LZMA1EXT_ALLOW_EOPM;
        lzma_set_ext_size(options, s.raw);
    }
    lzma_filter filters[] = {{lzma2 ? LZMA_FILTER_LZMA2 : LZMA_FILTER_LZMA1EXT, &options},
                             {LZMA_VLI_UNKNOWN, nullptr}};
    auto status = lzma_raw_decoder(&stream, filters);
    if (status == LZMA_MEM_ERROR) throw std::bad_alloc();
    support(status == LZMA_OK);
}

struct Decoder {
    lzma_stream stream = LZMA_STREAM_INIT;
    ~Decoder() { lzma_end(&stream); }
};

// A continuous LZMA dictionary cannot be split across CPUs. Let a single
// writer verify the previous MiB while the decoder fills the next buffer.
class SolidWriter {
    Emit consume;
    Bytes pending;
    std::binary_semaphore free{1}, ready{0};
    u64 offset = 0;
    u32 count = 0;
    std::exception_ptr error;
    std::thread writer;

    void run() {
        for (;;) {
            ready.acquire();
            if (!count) return;
            try {
                consume(offset, pending.data(), count);
            } catch (...) {
                error = std::current_exception();
                free.release();
                return;
            }
            free.release();
        }
    }

    void close() {
        if (!writer.joinable()) return;
        free.acquire();
        count = 0;
        ready.release();
        writer.join();
    }

  public:
    explicit SolidWriter(Emit emit) : consume(std::move(emit)), pending(MiB), writer([this] { run(); }) {}
    ~SolidWriter() { close(); }
    void submit(u64 base, Bytes& data, u32 size) {
        free.acquire();
        if (error) {
            writer.join();
            std::rethrow_exception(error);
        }
        offset = base;
        count = size;
        pending.swap(data);
        ready.release();
    }
    void finish() {
        close();
        if (error) std::rethrow_exception(error);
    }
};
} // namespace

void unpack_solid(const Solid& s, const byte* input, byte* output, const Job* job) {
    Decoder decoder;
    auto& stream = decoder.stream;
    begin(stream, s);
    lzma_ret status;
    stream.next_in = input;
    stream.avail_in = s.stored;
    // Limit each decode step so cancellation can interrupt long solid streams.
    byte extra;
    do {
        if (job) job->check();
        auto remaining = s.raw - stream.total_out;
        stream.next_out = remaining ? output + stream.total_out : &extra;
        stream.avail_out = remaining ? std::min<u64>(remaining, MiB) : 1;
        status = lzma_code(&stream, LZMA_FINISH);
        if (status == LZMA_MEM_ERROR) throw std::bad_alloc();
        require(stream.total_out <= s.raw);
    } while (status == LZMA_OK);
    require(status == LZMA_STREAM_END && stream.total_out == s.raw && !stream.avail_in);
}

// A reset of LZMA state alone does not make the next block independent.
// Only dictionary resets allow us to start a fresh parallel decoder.
void find_resets(const Solid& s, const byte* data, u32 group, vector<Span>& spans) {
    if (s.properties != 0xff || s.raw < 2 * MiB) {
        spans.push_back({group, 0, 0, s.stored, s.raw, true});
        return;
    }
    Cursor c(data, s.stored);
    u32 base = 0, offset = 0, total = 0;
    for (;;) {
        u32 pos = (u32)c.pos;
        byte ctl = c.one();
        if (!ctl) {
            c.end();
            require(total == s.raw && total > offset);
            spans.push_back({group, base, offset, s.stored - base, total - offset, true});
            return;
        }
        require(ctl == 1 || ctl == 2 || ctl >= 128);
        if ((ctl == 1 || ctl >= 224) && total - offset >= MiB) {
            support(spans.size() < maxBlocks);
            spans.push_back({group, base, offset, pos - base, total - offset, false});
            base = pos;
            offset = total;
        }
        auto size = [&]() -> u32 {
            auto p = c.take(2);
            return ((u32(p[0]) << 8) | p[1]) + 1;
        };
        u32 raw = size();
        if (ctl >= 128) raw += u32(ctl & 31) << 16;
        require(raw <= s.raw - total);
        total += raw;
        u32 stored = ctl < 128 ? raw : size();
        if (ctl >= 192) c.one();
        c.take(stored);
    }
}
// Keep a single decoder and fixed-size buffers for large solid groups.
// Unselected members advance the dictionary without creating output files.

void stream_group(Job& job, const File& file, const Archive& a, Stage* stage, const Solid& s,
                  const vector<u32>& selected, bool allowParallel) {
    u32 crc = 0;
    size_t item = 0;
    std::unique_ptr<Sink> output;
    auto consume = [&](u64 base, const byte* data, u32 length) {
        u64 limit = base + length;
        while (item < selected.size()) {
            u32 index = selected[item];
            auto& e = a.entries[index];
            auto& b = a.blocks[e.first];
            if (limit <= b.offset) break;
            const u64 start = std::max(base, b.offset);
            const u64 end = std::min(limit, b.offset + b.raw);
            require(start < end);
            if (stage && !output) output = stage->open(e, index);
            u32 n = (u32)(end - start);
            auto chunk = data + (start - base);
            u32 actual = output ? output->writeChecked(chunk, n) : checksum(chunk, n);
            crc = join_crc(crc, actual, n);
            if (job.receive && !job.receive(chunk, (int)n, (int)e.size)) throw Cancelled;
            job.advance(n, a.total, e.name);
            if (end < b.offset + b.raw) break;
            if (crc != b.crc) invalid(L"무결성 검사에 실패했습니다. " + e.name);
            if (output) {
                output->finish(e.modified, false);
                stage->verify(e);
                output.reset();
            }
            crc = 0;
            ++item;
        }
    };
    if (allowParallel && parallel_stream(job, file, s, consume)) {
        require(item == selected.size());
        return;
    }
    Bytes input(256 * KiB), decoded(MiB);
    Decoder decoder;
    auto& stream = decoder.stream;
    begin(stream, s);
    std::unique_ptr<SolidWriter> writer;
    if (stage && allowParallel && s.raw >= 8 * MiB) {
        try {
            writer = std::make_unique<SolidWriter>(consume);
        } catch (const std::system_error&) {
            // If the OS cannot start a thread, run the writer inline.
        }
    }
    u32 pos = 0;

    for (;;) {
        job.check();
        if (!stream.avail_in && pos < s.stored) {
            u32 n = std::min((u32)input.size(), s.stored - pos);
            file.read(s.offset + pos, input.data(), n);
            stream.avail_in = n;
            stream.next_in = input.data();
            pos += n;
        }
        u64 base = stream.total_out;
        stream.next_out = decoded.data();
        stream.avail_out = decoded.size();
        auto status = lzma_code(&stream, pos == s.stored ? LZMA_FINISH : LZMA_RUN);
        if (status == LZMA_MEM_ERROR) throw std::bad_alloc();
        require((status == LZMA_OK || status == LZMA_STREAM_END) && stream.total_out <= s.raw);

        if (stream.total_out > base) {
            u32 n = (u32)(stream.total_out - base);
            if (writer)
                writer->submit(base, decoded, n);
            else
                consume(base, decoded.data(), n);
        }
        if (status == LZMA_STREAM_END) break;
    }
    if (writer) writer->finish();
    require(stream.total_out == s.raw && stream.total_in == s.stored && item == selected.size());
}
} // namespace moa
