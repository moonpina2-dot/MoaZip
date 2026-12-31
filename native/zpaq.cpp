#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>

#include <cstdint>
#include <cstring>
#include <string>
#include <libzpaq.h>

namespace {
using i64 = std::int64_t;
using Read = int (*)(char*, int);
using Begin = i64 (*)(const char*, int, const char*, int, i64, int);
using Write = int (*)(const char*, int);
using End = int (*)(i64, i64);
struct Invalid {};
thread_local HANDLE cancellation = nullptr;

void check(bool condition) {
    if (!condition) throw Invalid{};
}

struct Source final : libzpaq::Reader {
    Read supply;
    i64 total = 0;
    explicit Source(Read read) : supply(read) {}
    int get() override {
        char b;
        return read(&b, 1) ? (unsigned char)b : -1;
    }
    int read(char* data, int size) override {
        int n = supply(data, size);
        check(n >= 0 && n <= size);
        total += n;
        return n;
    }
};

struct Field final : libzpaq::Writer {
    std::string value;
    void put(int c) override {
        check(value.size() < 65536);
        value.push_back((char)c);
    }
};

struct Destination final : libzpaq::Writer {
    Write receive;
    i64 limit, count = 0;
    Destination(Write output, i64 length) : receive(output), limit(length) {}
    void put(int c) override {
        char b = (char)c;
        write(&b, 1);
    }
    void write(const char* data, int size) override {
        check(size >= 0 && size <= limit - count);
        if (size) check(receive(data, size));
        count += size;
    }
};
} // namespace

void libzpaq::error(const char*) {
    throw Invalid{};
}

// NOJIT keeps the ZPAQL postprocessor inside the interpreter. Check for
// cancellation during long runs that aren't consuming input or producing data.
extern "C" void MoaZpaqPoll(unsigned operations) {
    check(operations < 0x80000000U && WaitForSingleObject(cancellation, 0) == WAIT_TIMEOUT);
}

// The managed index selects the data to decode. Never pass filenames or file
// handles to an external tool, and never write to a path from the archive.
extern "C" __declspec(dllexport) int MoaZpaq(Read input, Begin begin, Write output, End end, HANDLE cancel,
                                             int singleBlock) {
    struct Reset {
        ~Reset() { cancellation = nullptr; }
    } reset;
    cancellation = cancel;
    try {
        Source file(input);
        libzpaq::Decompresser decoder;
        decoder.setInput(&file);
        auto position = [&] { return file.total - decoder.buffered(); };
        int blocks = 0;
        for (;;) {
            MoaZpaqPoll(0);
            i64 offset = position();
            double memory = 0;
            if (!decoder.findBlock(&memory)) {
                check(blocks && position() == offset);
                break;
            }
            check(memory >= 0 && memory <= (1LL << 30));
            int segments = 0;
            bool skipped = false;
            for (;;) {
                Field name, comment;
                if (!decoder.findFilename(&name)) break;
                decoder.readComment(&comment);
                i64 limit = begin(name.value.data(), (int)name.value.size(), comment.value.data(),
                                  (int)comment.value.size(), offset, segments++);
                check(limit >= -1);
                char stored[21]{};
                i64 length = -1;
                if (limit == -1) {
                    decoder.readSegmentEnd(stored);
                    skipped = true;
                } else {
                    check(!skipped);
                    libzpaq::SHA1 checksum;
                    Destination sink(output, limit);
                    decoder.setSHA1(&checksum);
                    decoder.setOutput(&sink);
                    while (decoder.decompress(65536)) MoaZpaqPoll(0);
                    decoder.readSegmentEnd(stored);
                    decoder.setSHA1(nullptr);
                    decoder.setOutput(nullptr);
                    if (stored[0]) check(!std::memcmp(stored + 1, checksum.result(), 20));
                    length = sink.count;
                }
                check(end(length, position()));
            }
            check(segments && position() > offset);
            ++blocks;
            if (singleBlock) break;
        }
        return 1;
    } catch (...) {
        return 0;
    }
}
