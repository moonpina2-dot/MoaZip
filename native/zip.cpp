// Conventional single-disk ZIP, including streaming data descriptors.
// ZIP64, legacy code pages and encryption use the compatibility reader.
#include "moa.hpp"
namespace moa {
u32 dos_time(u64 modified) {
    FILETIME time = filetime(modified), localTime;
    WORD date = 0x21, clock = 0;
    if (FileTimeToLocalFileTime(&time, &localTime)) FileTimeToDosDateTime(&localTime, &date, &clock);
    return u32(date) << 16 | clock;
}
namespace {
constexpr u32 local = 0x04034b50, central = 0x02014b50, endOfDirectory = 0x06054b50;

void record(Buffer& h, const Entry& e, const Block& b, bool directory) {
    auto path = utf8(slashes(e.name, L'\\', L'/')) + (e.directory() ? "/" : "");
    support(path.size() <= 65535 && e.offset <= UINT32_MAX);
    // The portable Extended Timestamp fits exact Unix seconds. Retain
    // the NTFS field for sub-second dates and the wider FILETIME range.
    constexpr u64 epoch = 11644473600ULL, second = 10000000;
    const u64 seconds = e.modified / second;
    const bool portable = seconds >= epoch && seconds - epoch <= INT32_MAX && !(e.modified % second);
    h.four(directory ? central : local);
    if (directory) h.two(20);
    h.two(20);
    h.two(0x800);
    h.two(b.method == Method::Deflate ? 8 : 0);
    h.four(e.dosTime);
    h.four(b.crc);
    h.four(b.stored);
    h.four(b.raw);
    h.two((uint16_t)path.size());
    h.two(portable ? 9 : directory ? 36 : 0);
    if (directory) {
        h.two(0);
        h.two(0);
        h.two(0);
        h.four(e.attributes);
        h.four((u32)e.offset);
    }
    h.put(path.data(), path.size());
    if (portable) {
        h.two(0x5455);
        h.two(5);
        h.one(1);
        h.four((u32)(seconds - epoch));
    } else if (directory) {
        h.two(10);
        h.two(32);
        h.four(0);
        h.two(1);
        h.two(24);
        h.eight(e.modified);
        h.eight(0);
        h.eight(0);
    }
}

u64 timestamp(Cursor extra, u32 dos) {
    u64 result = 0;
    while (extra.left()) {
        auto tag = extra.two(), n = extra.two();
        support(tag != 0x7075); // Check Unicode Path CRC and decode in the managed reader.
        Cursor field(extra.take(n), n);
        if (tag == 10 && n == 32) {
            field.four();
            if (field.two() == 1 && field.two() == 24) result = field.eight();
        }
        if (!result && tag == 0x5455 && n >= 5 && (field.one() & 1))
            result = (u64(field.four()) + 11644473600ULL) * 10000000;
    }
    if (result) return result;
    FILETIME localTime, utc;
    return DosDateTimeToFileTime((WORD)(dos >> 16), (WORD)dos, &localTime) &&
                   LocalFileTimeToFileTime(&localTime, &utc)
               ? ticks(utc)
               : 0;
}
} // namespace

void write_local(Sink& sink, const Entry& e, const Block& b) {
    Buffer h;
    record(h, e, b, false);
    sink.write(h);
}

void write_zip(Sink& sink, const Archive& a) {
    auto start = sink.tell();
    auto count = a.entries.size();
    support(count < 65535 && start < UINT32_MAX);
    Buffer h;
    for (const auto& e : a.entries) record(h, e, e.count ? a.blocks[e.first] : Block{}, true);
    auto size = h.size();
    h.four(endOfDirectory);
    h.two(0);
    h.two(0);
    h.two((uint16_t)count);
    h.two((uint16_t)count);
    h.four((u32)size);
    h.four((u32)start);
    h.two(0);
    sink.write(h);
}

void read_zip(const File& f, Archive& a) {
    support(f.length >= 22 && f.length < UINT32_MAX);
    auto end = f.read(f.length - 22, 22);
    auto eocd = f.length - 22;
    if (memcmp(end.data(), "PK\x05\x06", 4)) {
        auto tail = f.read(f.length - std::min<u64>(65557, f.length), (u32)std::min<u64>(65557, f.length));
        bool found = false;
        for (size_t i = tail.size() - 22;; --i) {
            if (!std::memcmp(tail.data() + i, "PK\x05\x06", 4)) {
                Cursor size(tail.data() + i + 20, 2);
                if (size.two() == tail.size() - i - 22) {
                    eocd = f.length - tail.size() + i;
                    memcpy(end.data(), tail.data() + i, 22);
                    found = true;
                    break;
                }
            }
            if (!i) break;
        }
        support(found);
    }
    Cursor tail(end);
    support(tail.four() == endOfDirectory && !tail.four());
    auto count = tail.two();
    // Empty-looking end records may also occur in the last few bytes of
    // a raw split archive's comment. Let the volume-aware reader decide.
    support(count && count != 65535 && count == tail.two());
    auto length = tail.four(), start = tail.four();
    support(tail.two() == f.length - eocd - 22 && start + u64(length) == eocd && length <= maxIndex);
    require(count <= length / 46);
    auto index = f.read(start, length);
    Cursor c(index);
    a.entries.reserve(count);
    a.blocks.reserve(count);
    u64 offset = 0;
    for (int i = 0; i < count; ++i) {
        c.expect(0x50);
        c.expect(0x4b);
        c.expect(1);
        c.expect(2);
        auto platform = c.two() >> 8;
        c.two();
        auto flags = c.two(), code = c.two();
        support(!(flags & ~0x80e) && (code == 0 || code == 8));
        auto dos = c.four();
        Block b;
        b.crc = c.four();
        b.stored = c.four();
        b.raw = c.four();
        support(b.stored < UINT32_MAX && b.raw < UINT32_MAX);
        b.method = code == 0 ? Method::Store : Method::Deflate;
        require(code == 0 ? b.raw == b.stored : b.stored != 0);
        auto nameLength = c.two(), extra = c.two(), comment = c.two();
        support(!c.two());
        c.two();
        Entry e;
        e.attributes = c.four();
        if (platform == 3 || platform == 19) {
            auto kind = e.attributes >> 28;
            support(!kind || kind == 4 || kind == 8);
        }
        e.offset = c.four();
        support(e.offset == offset);
        const byte* name = c.take(nameLength);
        if (!(flags & 0x800))
            support(std::none_of(name, name + nameLength, [](byte ch) { return ch >= 128; }));
        e.name = utf16(name, nameLength, true);
        e.modified = timestamp(Cursor(c.take(extra), extra), dos);
        c.take(comment);
        if (e.name.back() == L'/' || e.name.back() == L'\\') {
            e.name.pop_back();
            e.attributes |= FILE_ATTRIBUTE_DIRECTORY;
        }
        e.size = b.raw;
        if (e.directory()) support(!b.raw && !b.crc);
        if (!b.raw) require(!b.crc);
        auto prefix = f.read(offset, 30 + nameLength);
        Cursor hdr(prefix);
        require(hdr.four() == local);
        hdr.two();
        require(hdr.two() == flags && hdr.two() == code);
        hdr.four();
        for (auto expected : {b.crc, b.stored, b.raw}) {
            u32 value = hdr.four();
            support(value != UINT32_MAX || value == expected);
            require(value == expected || ((flags & 8) && !value));
        }
        require(hdr.two() == nameLength);
        u32 localExtra = hdr.two();
        require(!memcmp(hdr.take(nameLength), name, nameLength));
        b.offset = offset + 30 + nameLength + localExtra;
        offset = b.offset + b.stored;
        require(offset <= start);
        if (flags & 8) {
            // A descriptor may omit the signature. Verify all fields, even
            // when the local header already contains the final sizes.
            auto bytes = f.read(offset, (u32)std::min<u64>(16, start - offset));
            Cursor descriptor(bytes);
            auto key = descriptor.four();
            if (key == 0x08074b50 && b.crc != key) key = descriptor.four();
            support(b.crc != 0x08074b50);
            require(key == b.crc && descriptor.four() == b.stored && descriptor.four() == b.raw);
            offset += descriptor.pos;
        }
        if (!b.raw && code == 8) {
            support(b.stored <= 4096);
            auto empty = f.read(b.offset, b.stored);
            byte unused;
            Codec().decode(b, empty.data(), &unused);
        }
        if (b.raw) {
            e.first = (u32)a.blocks.size();
            e.count = 1;
            a.blocks.push_back(b);
        }
        a.entries.push_back(std::move(e));
    }
    require(offset == start);
    c.end();
}
} // namespace moa
