#include "moa.hpp"

namespace moa {
namespace {
constexpr byte magic[] = {0x4d, 0x4f, 0x41, 0x1a, 1, 0, 13, 10};
constexpr u32 footer = 0x21414f4d;
} // namespace

void write_moa(Sink& sink, const Archive& a) {
    Buffer index;
    index.four((u32)a.entries.size());
    index.four(0);
    // Adjacent raw chunks in a file need only one index record. Preserve
    // the original numbering whenever any other block refers to it.
    const bool linked =
        std::any_of(a.blocks.begin(), a.blocks.end(), [](const Block& b) { return b.reference >= 0; });
    u32 count = 0;
    for (const auto& e : a.entries) {
        for (u32 k = 0; k < e.count; ++k) {
            Block b = a.blocks[e.first + k];
            if (!linked && b.method == Method::Store) {
                while (k + 1 < e.count) {
                    const auto& next = a.blocks[e.first + k + 1];
                    if (next.method != Method::Store || b.raw + next.raw > 8 * MiB) break;
                    b.crc = join_crc(b.crc, next.crc, next.raw);
                    b.raw += next.raw;
                    b.stored += next.stored;
                    ++k;
                }
            }
            index.four(b.raw);
            index.four(b.reference < 0 ? b.stored : ~u32(b.reference));
            index.four(b.crc);
            ++count;
        }
    }
    memcpy(index.data() + 4, &count, sizeof(count));
    for (const auto& e : a.entries) {
        auto name = utf8(slashes(e.name, L'\\', L'/'));
        index.one(e.directory() ? 1 : 0);
        index.eight(e.size);
        index.eight(e.modified);
        index.four((u32)name.size());
        index.put(name.data(), name.size());
    }
    Bytes packed(index.size());
    u32 n = Codec().encode(Method::Zstd, index.data(), (u32)index.size(), packed.data(), 5);
    Buffer end;
    end.put(n ? packed.data() : index.data(), n ? n : index.size());
    end.four((u32)index.size());
    end.four(n ? n : (u32)index.size());
    end.four(checksum(index.data(), index.size()));
    end.four(footer);
    sink.write(end);
}

void read_moa(const File& file, Archive& a) {
    support(file.length >= 24);
    Bytes sig = file.read(0, 8);
    byte version = sig[4];
    sig[4] = 1;
    support(!memcmp(sig.data(), magic, 8) && (version == 1 || version == 2));
    Method codec = version == 2 ? Method::Xpress : Method::Zstd;
    auto tail = file.read(file.length - 16, 16);
    Cursor f(tail);
    u32 size = f.four(), n = f.four(), crc = f.four();
    require(f.four() == footer && size >= 8 && size <= maxIndex && n && n <= size && n <= file.length - 24);
    const u64 end = file.length - 16 - n;
    auto compressed = file.read(end, n);
    Bytes data(size);
    Codec().decode({end, size, n, crc, size == n ? Method::Store : codec}, compressed.data(), data.data());
    require(checksum(data.data(), size) == crc);
    Cursor c(data);
    u32 files = c.four(), blocks = c.four();
    require(files && files <= maxFiles && blocks <= maxBlocks && 22ULL * files + 12ULL * blocks <= c.left());
    u64 offset = 8;
    a.blocks.reserve(blocks);
    for (u32 i = 0; i < blocks; ++i) {
        Block b;
        b.raw = c.four();
        b.stored = c.four();
        b.crc = c.four();
        require(b.raw && b.raw <= 8 * MiB && b.stored);
        if (b.stored & 0x80000000U) {
            u32 prior = ~b.stored;
            require(prior < i);
            auto& original = a.blocks[prior];
            require(original.reference < 0 && original.crc == b.crc && original.raw == b.raw);
            b = original;
            b.reference = prior;
        } else {
            require(b.stored <= b.raw && b.stored <= end - offset);
            b.offset = offset;
            b.method = b.stored == b.raw ? Method::Store : codec;
            offset += b.stored;
        }
        a.blocks.push_back(b);
    }
    require(offset == end);
    a.entries.resize(files);
    u32 at = 0, inside = 0;
    for (auto& e : a.entries) {
        auto kind = c.one();
        e.size = c.eight();
        e.modified = c.eight();
        require(kind <= 1 && (!kind || e.size == 0));
        if (kind) e.attributes = FILE_ATTRIBUTE_DIRECTORY;
        auto length = c.four();
        e.name = utf16(c.take(length), length);
        e.first = at;
        e.inBlock = inside;
        for (u64 remaining = e.size; remaining;) {
            require(at < blocks);
            u32 n = (u32)std::min<u64>(remaining, a.blocks[at].raw - inside);
            ++e.count;
            remaining -= n;
            inside += n;
            if (inside == a.blocks[at].raw) {
                ++at;
                inside = 0;
            }
        }
    }
    c.end();
    require(at == blocks && !inside);
}
} // namespace moa
