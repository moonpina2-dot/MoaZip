#pragma once
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <functional>
#include <deque>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <vector>
#include <utility>

namespace moa {
using std::string;
using std::vector;
using std::wstring;
using byte = unsigned char;
using u32 = uint32_t;
using u64 = uint64_t;
using Bytes = vector<byte>;
constexpr u32 KiB = 1024, MiB = 1024 * KiB;
constexpr u32 segment = 512 * KiB;
constexpr u32 maxIndex = 64 * MiB, maxFiles = 1000000, maxBlocks = 2000000;
constexpr u64 maxTime = 2650467743999999999ULL;
enum class Format { Moa, Seven, Zip };
enum class Method { Store, Deflate, Zstd, Xpress, Fragment, Solid, StreamZstd };
enum class Level { Store, Fast, Normal, Max, Turbo }; // matches PackLevel
enum class Action { Create, Extract, Test, List, Preview };
enum Status : int { Fallback = -1, Success = 0, Error = 2, Invalid = 3, Cancelled = 255 };
using Progress = int(__stdcall*)(int, const wchar_t*);
using ListItem = int(__stdcall*)(int, const wchar_t*, u64, u64, u64, int);
using Receive = int(__stdcall*)(const byte*, int, int);

struct Failure {
    wstring what;
    Status kind = Error;
};
[[noreturn]] inline void invalid(wstring message) {
    throw Failure{std::move(message), Invalid};
}
[[noreturn]] inline void fail(wstring message) {
    throw Failure{std::move(message)};
}
inline void require(bool valid) {
    if (!valid) invalid(L"압축 파일의 구조나 크기가 잘못되었습니다.");
}
inline void support(bool supported) {
    if (!supported) throw Fallback;
}
[[noreturn]] void io_error(const wstring& path);
wstring absolute(const wstring& path);
wstring extended(const wstring& path);
wstring parent(const wstring& path);
wstring leaf(const wstring& path);
wstring suffix(const wstring& path);
wstring utf16(const byte* data, size_t length, bool allowLegacy = false);
string utf8(const wstring& s);
wstring slashes(wstring s, wchar_t from, wchar_t to);
void console(const wstring& line, bool error = false);
u32 join_crc(u32 crc, u32 next, u32 length);
u32 checksum(const void* data, size_t length, u32 initial = 0);
FILETIME filetime(u64 ticks);
u64 ticks(FILETIME stamp);

struct Names {
    struct Less {
        bool operator()(const wstring& a, const wstring& b) const {
            return CompareStringOrdinal(a.c_str(), -1, b.c_str(), -1, TRUE) == CSTR_LESS_THAN;
        }
    };
    static bool valid(std::wstring_view part);
};

struct Entry {
    wstring name;
    wstring path;
    u64 size = 0, modified = 0;
    u32 attributes = 0;
    bool directory() const { return (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0; }
    u32 first = 0, count = 0;
    u32 inBlock = 0; // first byte of a shared MOA block
    u64 offset = 0;  // local ZIP record
    u32 dosTime = 0;
    bool joined = false;
    u32 crc = 0;
};

struct Block {
    u64 offset = 0;
    u32 raw = 0, stored = 0, crc = 0;
    Method method = Method::Store;
    int reference = -1;
    u32 group = 0;
};

// A 7Z coder group can hold several files in one stream. The property
// byte for LZMA1 is lc/lp/pb. A value of 0xff here denotes LZMA2.
struct Solid {
    u64 offset = 0;
    u32 stored = 0, raw = 0, dictionary = 0;
    byte properties = 0xff;
    u32 members = 0;
};

struct Archive {
    Format format;
    vector<Entry> entries;
    vector<Block> blocks;
    vector<Solid> groups;
    u64 total = 0;
    explicit Archive(Format f) : format(f) {}
    void validate();
    void scan(int count, const wchar_t* const* paths, const struct Job& job);
};

struct Job {
    Action action;
    Level level;
    bool smart;
    Progress callback;
    HANDLE cancel = nullptr;
    ListItem list = nullptr;
    Receive receive = nullptr;
    const int* selection = nullptr;
    int selected = 0, previewLimit = 0;
    std::atomic<bool> stopped{false};
    std::atomic<u64> done{0};
    std::mutex gate;
    int percent = -1;
    Job(Action action, Level level, bool smart, Progress callback)
        : action(action), level(level), smart(smart), callback(callback) {}
    void check() const;
    void report(int value, const wstring& name);
    void advance(u64 amount, u64 total, const wstring& name);
};
extern std::atomic<bool> interrupted;

class Handle {
    HANDLE h = INVALID_HANDLE_VALUE;

  public:
    Handle() = default;
    explicit Handle(HANDLE value) : h(value) {}
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    Handle(Handle&& from) noexcept : h(std::exchange(from.h, INVALID_HANDLE_VALUE)) {}
    Handle& operator=(Handle&& from) noexcept {
        std::swap(h, from.h);
        return *this;
    }
    ~Handle() { close(); }
    void close() {
        if (valid()) CloseHandle(std::exchange(h, INVALID_HANDLE_VALUE));
    }
    bool valid() const { return h != INVALID_HANDLE_VALUE && h != nullptr; }
    HANDLE get() const { return h; }
};

struct File {
    Handle handle;
    u64 length = 0;
    explicit File(const wstring& path, const Entry* expected = nullptr);
    void read(u64 pos, byte* out, u32 count) const;
    Bytes read(u64 pos, u32 count) const;
};

class Sink {
    Handle handle;
    u64 position = 0;
    std::unique_ptr<byte[]> buffer, pending;
    u32 used = 0, expected = 0;
    void drain();

  public:
    explicit Sink(const wstring& path, bool positioned = false);
    u64 tell() const { return position + used; }
    u32 writeChecked(const void* data, u32 n);
    u32 writeAt(u64 offset, byte* data, u32 size, HANDLE event) const;
    void write(const void* data, u32 n, u32 crc);
    void write(const Bytes& data) {
        write(data.data(), (u32)data.size(), checksum(data.data(), data.size()));
    }
    void seek(u64 pos);
    bool equal(u64 pos, const byte* data, u32 length);
    void finish(u64 modified, bool durable);
};

class Stage {
    wstring folder, temp;
    vector<wstring> createdDirs;
    vector<const wstring*> files;
    Bytes zone;
    bool moved = false, owned = false;
    bool tree;

  public:
    Stage(const wstring& targetFolder, bool tree);
    Stage(const Stage&) = delete;
    ~Stage();
    const wstring& path() const { return temp; }
    void ownFile() { owned = true; }
    void prepare(Archive& a, const wstring& source, const Job& job);
    std::unique_ptr<Sink> open(const Entry& e, size_t index, bool positioned = false);
    void verify(const Entry& e) const;
    void publish(const wstring& target, const Job& job);
    wstring extract(const Archive& a, const wstring& source, const Job& job);
};

struct Cursor {
    const byte* data;
    size_t length;
    size_t pos = 0;
    explicit Cursor(const Bytes& src) : data(src.data()), length(src.size()) {}
    Cursor(const byte* data, size_t length) : data(data), length(length) {}
    size_t left() const { return length - pos; }
    const byte* take(size_t n) {
        require(n <= left());
        const byte* start = data + pos;
        pos += n;
        return start;
    }
    template <class T> T number() {
        T result;
        std::memcpy(&result, take(sizeof(T)), sizeof(T));
        return result;
    }
    byte one() { return number<byte>(); }
    uint16_t two() { return number<uint16_t>(); }
    u32 four() { return number<u32>(); }
    u64 eight() { return number<u64>(); }
    void expect(byte value) { require(one() == value); }
    void accept(byte value) { support(one() == value); }
    void end() const { require(pos == length); }
};
struct Buffer : Bytes {
    void put(const void* ptr, size_t len) {
        support(len <= maxIndex - size());
        if (!len) return;
        auto p = static_cast<const byte*>(ptr);
        insert(end(), p, p + len);
    }
    void one(u32 v) {
        support(size() < maxIndex);
        push_back((byte)v);
    }
    void two(uint16_t v) { put(&v, 2); }
    void four(u32 v) { put(&v, 4); }
    void eight(u64 v) { put(&v, 8); }
};

struct Codec {
    struct Impl;
    std::unique_ptr<Impl> state;
    Codec();
    ~Codec();
    u32 encode(Method method, const byte* raw, u32 count, byte* out, int level, bool more = false);
    void decode(const Block& b, const byte* data, byte* raw);
    static bool smallWindow(const File&, const Block&);
    void stream(const Block&, const byte* input, byte* scratch, const std::function<void(u32)>& consume);
};
void write_moa(Sink&, const Archive&);
void write_seven(Sink&, const Archive&);
u32 dos_time(u64 modified);
void write_local(Sink&, const Entry&, const Block&);
void write_zip(Sink&, const Archive&);
void read_moa(const File&, Archive&);
void read_seven(const File&, Archive&);
void unpack_solid(const Solid&, const byte*, byte*, const Job* job = nullptr);
u32 pack_lzma(Solid&, const byte*, byte*, bool header = false);
using Emit = std::function<void(u64, const byte*, u32)>;
bool parallel_stream(Job&, const File&, const Solid&, const Emit&);
void stream_group(Job&, const File&, const Archive&, Stage*, const Solid&, const vector<u32>& selected,
                  bool allowParallel);
struct Span {
    u32 group, input, output, stored, raw;
    bool last;
};
void find_resets(const Solid&, const byte*, u32 group, vector<Span>&);
void read_zip(const File&, Archive&);
wstring create(Job&, const wstring& target, int count, const wchar_t* const* paths);
wstring read(Job&, const wstring& path, const wchar_t* folder);
int run(Job&, const wchar_t* path, int count, const wchar_t* const* inputs, const wchar_t* folder,
        wstring& result);
} // namespace moa
