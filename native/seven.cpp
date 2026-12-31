// Write Copy, Deflate or solid LZMA. Read LZMA2 as well.
// Encrypted headers and other coder graphs go through the managed reader.
#include "moa.hpp"

namespace moa {
namespace {
constexpr byte magic[] = {0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c, 0, 4};
struct Header : Buffer {
    void number(u64 n) {
        unsigned count = 0, lead = 0;
        while (count < 8 && n >= (1ULL << (7 * (count + 1)))) lead |= 128u >> count++;
        one(lead | (count < 8 ? (byte)(n >> (8 * count)) : 0));
        put(&n, count);
    }

    void folder(const Solid& group) {
        one(1);
        if (!group.dictionary) {
            one(1);
            one(0);
            return;
        }
        one(0x23);
        one(3);
        one(1);
        one(1);
        one(5);
        one(group.properties);
        four(group.dictionary);
    }
    void solid_streams(const Archive& a) {
        one(4);
        one(6);
        one(0);
        number(a.groups.size());
        one(9);
        for (const auto& g : a.groups) number(g.stored);
        one(0);
        one(7);
        one(11);
        number(a.groups.size());
        one(0);
        for (const auto& g : a.groups) folder(g);
        one(12);
        for (const auto& g : a.groups) number(g.raw);
        one(0);
        one(8);
        if (a.groups.size() != a.blocks.size()) {
            one(13);
            for (const auto& g : a.groups) number(g.members);
            one(9);
            size_t index = 0;
            for (const auto& g : a.groups) {
                for (u32 i = 1; i < g.members; ++i) number(a.blocks[index++].raw);
                ++index; // final member length is implicit in each group
            }
            require(index == a.blocks.size());
        }
        one(10);
        one(1);
        for (const auto& b : a.blocks) four(b.crc);
        one(0);
        one(0);
    }
    void encode(Sink& sink, u64& start) {
        if (size() < 128 || size() > 4 * MiB) return;
        Solid header;
        header.raw = (u32)size();
        Bytes encoded(size());
        header.stored = pack_lzma(header, data(), encoded.data(), true);
        if (!header.stored) return;
        Header link;
        link.one(23);
        link.one(6);
        link.number(start - 32);
        link.one(1);
        link.one(9);
        link.number(header.stored);
        link.one(0);
        link.one(7);
        link.one(11);
        link.one(1);
        link.one(0);
        link.folder(header);
        link.one(12);
        link.number(size());
        link.one(10);
        link.one(1);
        link.four(checksum(data(), size()));
        link.one(0);
        link.one(0);
        if (header.stored + link.size() >= size()) return;
        encoded.resize(header.stored);
        sink.write(encoded);
        start += header.stored;
        swap(link);
    }

    void flags(const Archive& a, bool emptyFiles) {
        unsigned bit = 128, bits = 0;
        for (auto& e : a.entries) {
            if (emptyFiles && e.size) continue;
            if (emptyFiles ? !e.directory() : !e.size) bits |= bit;
            if ((bit >>= 1) == 0) {
                one(bits);
                bits = 0;
                bit = 128;
            }
        }
        if (bit != 128) one(bits);
    }
};

struct Reader : Cursor {
    using Cursor::Cursor;
    u64 next() {
        unsigned first = one(), mask = 128;
        u64 n = 0;
        for (unsigned i = 0; i < 8; ++i, mask >>= 1) {
            if (!(first & mask)) return n | (u64(first & (mask - 1)) << (8 * i));
            n |= u64(one()) << (8 * i);
        }
        require(n <= INT64_MAX);
        return n;
    }
    u32 count() {
        auto n = next();
        require(n <= maxFiles && n <= left());
        return (u32)n;
    }
    const byte* flags(u32 n) {
        size_t length = (n + 7) / 8;
        require(next() == length);
        auto bits = take(length);
        if (n % 8) require((bits[length - 1] & (255 >> (n % 8))) == 0);
        return bits;
    }
    bool flag(const byte* bits, u32 at) const { return bits && (bits[at / 8] & (128 >> (at % 8))); }

    // Read a single-coder folder. More complex graphs, including encrypted
    // and BCJ-filtered streams, are handled by the compatibility reader.
    Method coder(Solid& stream) {
        support(next() == 1);
        byte id = one();
        if (id == 1) {
            accept(0);
            return Method::Store;
        }
        if (id == 3) {
            accept(4);
            accept(1);
            accept(8);
            return Method::Deflate;
        }
        if (id == 0x21) {
            accept(0x21);
            support(next() == 1);
            u32 d = one();
            support(d <= 40);
            stream.dictionary = d == 40 ? UINT32_MAX : (2u | (d & 1)) << (d / 2 + 11);
        } else {
            support(id == 0x23);
            accept(3);
            accept(1);
            accept(1);
            support(next() == 5);
            stream.properties = one();
            require(stream.properties < 225);
            stream.dictionary = four();
        }
        return Method::Solid;
    }

    Bytes decoded_header(const File& f, u64& end) {
        accept(6);
        auto skip = next();
        support(skip <= end - 32 && next() == 1);
        accept(9);
        auto length = next();
        support(length > 0 && length <= maxIndex && length == end - 32 - skip);
        Solid stream{32 + skip, (u32)length};
        accept(0);
        accept(7);
        accept(11);
        accept(1);
        accept(0);
        support(coder(stream) == Method::Solid);
        accept(12);
        auto size = next();
        support(size && size <= maxIndex);
        stream.raw = (u32)size;
        accept(10);
        accept(1);
        auto crc = four();
        accept(0);
        accept(0);
        support(!left());
        auto compressed = f.read(stream.offset, stream.stored);
        Bytes plain(stream.raw);
        unpack_solid(stream, compressed.data(), plain.data());
        require(checksum(plain.data(), plain.size()) == crc);
        end = stream.offset;
        return plain;
    }

    void streams(Archive& a, u64 end) {
        accept(6);
        support(!next());
        u32 n = count();
        require(n && n <= left() / 5);
        accept(9);
        struct Folder {
            Solid data;
            Method method;
            u32 files = 1, crc = 0;
        };
        vector<Folder> folders(n);
        u64 offset = 32;
        for (auto& folder : folders) {
            auto length = next();
            require(length && length <= end - offset);
            support(length < UINT32_MAX);
            folder.data.offset = offset;
            folder.data.stored = (u32)length;
            offset += length;
        }
        support(offset == end);
        accept(0);
        accept(7);
        accept(11);
        support(next() == n);
        accept(0);
        for (auto& folder : folders) folder.method = coder(folder.data);
        accept(12);
        for (auto& folder : folders) {
            auto size = next();
            support(size && size < UINT32_MAX);
            folder.data.raw = (u32)size;
            require(folder.method != Method::Store || size == folder.data.stored);
        }
        byte id = one();
        bool groupCrc = id == 10;
        if (groupCrc) {
            accept(1);
            for (auto& folder : folders) folder.crc = four();
            id = one();
        }
        support(id == 0);
        id = one();
        bool substreams = id == 8;
        if (substreams) id = one();
        u64 members = n;
        if (substreams && id == 13) {
            members = 0;
            for (auto& folder : folders) {
                folder.files = count();
                support(folder.files && folder.files <= maxFiles - members);
                members += folder.files;
            }
            id = one();
        }
        bool sizes = members > n;
        support(!sizes || id == 9);
        a.blocks.reserve((size_t)members);
        for (auto& folder : folders) {
            const auto& data = folder.data;
            u32 group = (u32)a.groups.size();
            if (folder.method == Method::Solid) a.groups.push_back(data);
            if (folder.method == Method::Deflate) support(folder.files == 1);
            u32 off = 0;
            for (u32 i = 0; i < folder.files; ++i) {
                Block part;
                u64 raw = i + 1 == folder.files ? data.raw - off : next();
                support(raw && raw <= data.raw - off);
                part.method = folder.method;
                part.raw = (u32)raw;
                part.group = group;
                part.offset = part.method == Method::Solid ? off : data.offset + off;
                part.stored = folder.files == 1 ? data.stored : part.method == Method::Store ? part.raw : 0;
                a.blocks.push_back(part);
                off += part.raw;
            }
        }
        if (sizes) id = one();
        bool memberCrc = substreams && id == 10;
        if (memberCrc) accept(1);
        u32 at = 0;
        for (const auto& folder : folders) {
            if (folder.files == 1 && groupCrc) {
                a.blocks[at++].crc = folder.crc;
                continue;
            }
            support(memberCrc);
            u32 crc = 0;
            for (u32 i = 0; i < folder.files; ++i) {
                auto& b = a.blocks[at++];
                b.crc = four();
                if (groupCrc) crc = join_crc(crc, b.crc, b.raw);
            }
            if (groupCrc) require(crc == folder.crc);
        }
        if (memberCrc) id = one();
        support(!id);
        if (substreams) accept(0);
    }

    byte property() {
        byte id = one();
        while (id == 25) {
            auto len = next();
            support(len <= left());
            auto padding = take((size_t)len);
            require(std::all_of(padding, padding + len, [](byte b) { return b == 0; }));
            id = one();
        }
        return id;
    }
    void files(Archive& a) {
        u32 n = count(), nonempty = (u32)a.blocks.size();
        require(n >= nonempty && n <= left() / 2);
        a.entries.resize(n);
        auto id = property();
        const byte *empty = nullptr, *files = nullptr;
        if (id == 14) {
            empty = flags(n);
            id = property();
        }
        if (id == 15) {
            require(empty);
            files = flags(n - nonempty);
            id = property();
        }
        support(id == 17);
        auto bytes = next();
        require(bytes && bytes % 2);
        accept(0);
        Cursor names(take(bytes - 1), bytes - 1);
        u32 e = 0, b = 0;
        for (auto& item : a.entries) {
            size_t start = names.pos;
            while (names.two()) require(names.pos - start < 65534);
            auto length = (names.pos - start) / 2 - 1;
            require(length > 0);
            item.name.resize(length);
            memcpy(item.name.data(), names.data + start, length * 2);
            require(WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, item.name.data(), (int)length, nullptr,
                                        0, nullptr, nullptr) > 0);
            if (flag(empty, e + b)) {
                require(e < n - nonempty);
                if (!flag(files, e++)) item.attributes = FILE_ATTRIBUTE_DIRECTORY;
            } else {
                require(b < nonempty);
                item.first = b;
                item.count = 1;
                item.size = a.blocks[b++].raw;
            }
        }
        names.end();
        require(b == nonempty);
        support(property() == 20);
        support(next() == 2 + 8ULL * n);
        accept(1);
        accept(0);
        for (auto& item : a.entries) item.modified = eight();
        support(property() == 21);
        support(next() == 2 + 4ULL * n);
        accept(1);
        accept(0);
        for (auto& item : a.entries) {
            auto attr = four();
            require(bool(attr & FILE_ATTRIBUTE_DIRECTORY) == item.directory());
            item.attributes = attr;
        }
        support(property() == 0);
        expect(0);
        end();
    }
};
} // namespace

void write_seven(Sink& sink, const Archive& a) {
    auto start = sink.tell();
    u32 count = (u32)a.entries.size(), data = (u32)a.blocks.size();
    Header h;
    h.one(1);
    if (!a.groups.empty())
        h.solid_streams(a);
    else if (data) {
        h.one(4);
        h.one(6);
        h.one(0);
        h.number(data);
        h.one(9);
        for (auto& b : a.blocks) h.number(b.stored);
        h.one(0);
        h.one(7);
        h.one(11);
        h.number(data);
        h.one(0);
        for (auto& b : a.blocks) {
            h.one(1);
            if (b.method == Method::Store) {
                h.one(1);
                h.one(0);
            } else {
                h.one(3);
                h.one(4);
                h.one(1);
                h.one(8);
            }
        }
        h.one(12);
        for (auto& b : a.blocks) h.number(b.raw);
        h.one(10);
        h.one(1);
        for (auto& b : a.blocks) h.four(b.crc);
        h.one(0);
        h.one(8);
        h.one(0);
        h.one(0);
    }
    h.one(5);
    h.number(count);
    if (data < count) {
        h.one(14);
        h.number((count + 7) / 8);
        h.flags(a, false);
        if (std::any_of(a.entries.begin(), a.entries.end(),
                        [](auto& e) { return !e.size && !e.directory(); })) {
            h.one(15);
            h.number((count - data + 7) / 8);
            h.flags(a, true);
        }
    }
    u64 nameBytes = 1;
    for (auto& e : a.entries) nameBytes += 2 * (e.name.size() + 1);
    h.one(17);
    h.number(nameBytes);
    h.one(0);
    for (auto& e : a.entries) {
        auto name = slashes(e.name, L'\\', L'/');
        h.put(name.c_str(), (name.size() + 1) * 2);
    }
    h.one(20);
    h.number(2 + 8 * count);
    h.one(1);
    h.one(0);
    for (auto& e : a.entries) h.eight(e.modified);
    h.one(21);
    h.number(2 + 4 * count);
    h.one(1);
    h.one(0);
    for (auto& e : a.entries) h.four(e.attributes);
    h.one(0);
    h.one(0);
    h.encode(sink, start);
    sink.write(h);
    Buffer offsets;
    offsets.eight(start - 32);
    offsets.eight(h.size());
    offsets.four(checksum(h.data(), h.size()));
    Buffer sig;
    sig.put(magic, 8);
    sig.four(checksum(offsets.data(), 20));
    sig.put(offsets.data(), 20);
    sink.seek(0);
    sink.write(sig);
}

void read_seven(const File& file, Archive& a) {
    support(file.length >= 32);
    auto start = file.read(0, 32);
    support(!memcmp(start.data(), magic, 8));
    Cursor h(start.data() + 8, 24);
    require(h.four() == checksum(start.data() + 12, 20));
    u64 offset = h.eight(), length = h.eight();
    u32 crc = h.four();
    require(offset <= file.length - 32 && length <= file.length - 32 - offset);
    support(length && length <= maxIndex && length == file.length - 32 - offset);
    auto bytes = file.read(32 + offset, (u32)length);
    require(checksum(bytes.data(), bytes.size()) == crc);
    u64 end = 32 + offset;
    if (bytes.front() == 23) {
        Reader descriptor(bytes);
        descriptor.expect(23);
        bytes = descriptor.decoded_header(file, end);
    }
    Reader header(bytes);
    header.accept(1);
    auto id = header.one();
    if (id == 4) {
        header.streams(a, end);
        id = header.one();
    } else
        support(end == 32);
    support(id == 5);
    header.files(a);
}
} // namespace moa
