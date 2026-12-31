#include "moa.hpp"
#include <cwctype>
#include <map>
#include <set>
#include <objbase.h>

namespace moa {
std::atomic<bool> interrupted{false};

void Job::check() const {
    if (interrupted.load(std::memory_order_relaxed) || stopped.load(std::memory_order_relaxed) ||
        (cancel && WaitForSingleObject(cancel, 0) == WAIT_OBJECT_0))
        throw Cancelled;
}

void Job::report(int value, const wstring& name) {
    check();
    if (!callback) return;
    std::lock_guard lock(gate);
    if (value <= percent) return;
    percent = value;
    if (!callback(value, name.c_str())) {
        stopped = true;
        throw Cancelled;
    }
}

void Job::advance(u64 amount, u64 total, const wstring& name) {
    if (!callback) {
        check();
        return;
    }
    const auto current = done.fetch_add(amount) + amount;
    report((int)(99.0 * current / std::max<u64>(total, 1)), name);
}

void io_error(const wstring& path) {
    auto error = GetLastError();
    wchar_t text[512]{};
    FormatMessageW(FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS, nullptr, error, 0, text, 512,
                   nullptr);
    fail(path + L"  " + text + L" (" + std::to_wstring(error) + L")");
}

wstring slashes(wstring s, wchar_t from, wchar_t to) {
    std::replace(s.begin(), s.end(), from, to);
    return s;
}
wstring absolute(const wstring& path) {
    support(!path.empty() && path.size() < 32767);
    // Delegate UNC, device and drive-relative syntax to the compatibility path.
    support(path.find(L':', 2) == wstring::npos && path.rfind(L"\\\\", 0) != 0);
    auto n = GetFullPathNameW(path.c_str(), 0, nullptr, nullptr);
    support(n > 0 && n < 32763);
    wstring result(n, 0);
    auto len = GetFullPathNameW(path.c_str(), n, result.data(), nullptr);
    support(len > 2 && len < n && result[1] == ':' && result[2] == L'\\');
    result.resize(len);
    while (result.size() > 3 && result.back() == L'\\') result.pop_back();
    return result;
}
wstring extended(const wstring& path) {
    support(path.size() < 32763);
    return L"\\\\?\\" + path;
}
wstring parent(const wstring& path) {
    return path.substr(0, std::max<size_t>(3, path.rfind(L'\\')));
}
wstring leaf(const wstring& path) {
    return path.substr(path.rfind(L'\\') + 1);
}
wstring suffix(const wstring& path) {
    auto dot = path.rfind(L'.');
    auto s = dot == wstring::npos ? L"" : path.substr(dot);
    for (auto& c : s) c = (wchar_t)towlower(c);
    return s;
}

wstring utf16(const byte* data, size_t length, bool allowLegacy) {
    auto p = reinterpret_cast<const char*>(data);
    require(length > 0 && length <= 4 * 32767);
    int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, p, (int)length, nullptr, 0);
    if (allowLegacy) support(n > 0); // Retry mislabeled ZIP names with the managed decoder.
    require(n > 0 && n < 32767);
    wstring result(n, 0);
    require(MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, p, (int)length, result.data(), n) == n);
    return result;
}

string utf8(const wstring& text) {
    int n = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), (int)text.size(), nullptr, 0,
                                nullptr, nullptr);
    if (!n) fail(L"이름을 UTF-8로 변환할 수 없습니다.");
    string result(n, 0);
    require(WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, text.data(), (int)text.size(), result.data(),
                                n, nullptr, nullptr) == n);
    return result;
}

FILETIME filetime(u64 time) {
    return {(DWORD)time, (DWORD)(time >> 32)};
}
u64 ticks(FILETIME t) {
    return t.dwLowDateTime | (u64(t.dwHighDateTime) << 32);
}

File::File(const wstring& path, const Entry* expected)
    : handle(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                         FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_SEQUENTIAL_SCAN, nullptr)) {
    BY_HANDLE_FILE_INFORMATION info;
    if (!handle.valid() || !GetFileInformationByHandle(handle.get(), &info)) io_error(path);
    length = (u64(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
    if ((info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY)) ||
        (expected && (length != expected->size || ticks(info.ftLastWriteTime) != expected->modified)))
        fail(L"원본이 바뀌었거나 링크입니다. " + path);
}

void File::read(u64 pos, byte* out, u32 count) const {
    require(pos <= length && count <= length - pos);
    while (count) {
        OVERLAPPED location{};
        location.Offset = (DWORD)pos;
        location.OffsetHigh = (DWORD)(pos >> 32);
        DWORD n;
        if (!ReadFile(handle.get(), out, count, &n, &location)) io_error(L"파일 읽기");
        if (!n) fail(L"파일 끝에 도달했습니다.");
        count -= n;
        out += n;
        pos += n;
    }
}
Bytes File::read(u64 pos, u32 count) const {
    require(pos <= length && count <= length - pos);
    Bytes data(count);
    read(pos, data.data(), count);
    return data;
}

Sink::Sink(const wstring& path, bool positioned)
    : handle(CreateFileW(path.c_str(), GENERIC_WRITE | GENERIC_READ, 0, nullptr, CREATE_NEW,
                         FILE_ATTRIBUTE_NORMAL | (positioned ? FILE_FLAG_OVERLAPPED : 0), nullptr)) {
    if (!handle.valid()) io_error(path);
}

void Sink::seek(u64 pos) {
    drain();
    LARGE_INTEGER p;
    p.QuadPart = pos;
    if (!SetFilePointerEx(handle.get(), p, nullptr, FILE_BEGIN)) io_error(L"저장 위치 이동");
    position = pos;
}
namespace {
constexpr u32 chunk = 128 * KiB;
u32 read_back(HANDLE h, byte* dst, u32 n) {
    DWORD count;
    if (!ReadFile(h, dst, std::min(n, chunk), &count, nullptr)) io_error(L"저장 내용 확인");
    if (!count) fail(L"저장한 파일이 예상보다 짧습니다.");
    return count;
}
} // namespace
u32 Sink::writeChecked(const void* data, u32 n) {
    if (!n) return 0;
    auto p = static_cast<const byte*>(data);
    for (u32 i = 0; i < n;) {
        DWORD written;
        if (!WriteFile(handle.get(), p + i, n - i, &written, nullptr) || !written) io_error(L"파일 저장");
        i += written;
    }
    seek(position);
    // Avoid creating a 512 KiB heap allocation for each small file.
    byte small[16 * KiB];
    if (!buffer && n > sizeof(small)) buffer.reset(new byte[chunk]);
    byte* readBuffer = buffer ? buffer.get() : small;
    u32 actual = 0;
    for (u32 i = 0; i < n;) {
        u32 count = read_back(handle.get(), readBuffer, n - i);
        actual = checksum(readBuffer, count, actual);
        i += count;
    }
    position += n;
    return actual;
}

// Workers writing one large member have disjoint ranges and private events.
// After the write completes, reuse the worker's decoded bytes for read-back.
u32 Sink::writeAt(u64 offset, byte* data, u32 size, HANDLE event) const {
    auto transfer = [&](bool write) {
        u32 done = 0;
        while (done < size) {
            OVERLAPPED op{};
            op.Offset = (DWORD)(offset + done);
            op.OffsetHigh = (DWORD)((offset + done) >> 32);
            op.hEvent = event;
            const u32 length = std::min(size - done, segment);
            BOOL complete = write ? WriteFile(handle.get(), data + done, length, nullptr, &op)
                                  : ReadFile(handle.get(), data + done, length, nullptr, &op);
            DWORD bytes;
            if ((!complete && GetLastError() != ERROR_IO_PENDING) ||
                !GetOverlappedResult(handle.get(), &op, &bytes, TRUE))
                io_error(write ? L"구간 저장" : L"저장한 구간 확인");
            if (!bytes || bytes > length) fail(L"저장한 구간의 길이가 다릅니다.");
            done += bytes;
        }
    };
    transfer(true);
    transfer(false);
    return checksum(data, size);
}

void Sink::drain() {
    if (!used) return;
    u32 n = std::exchange(used, 0u);
    u32 crc = std::exchange(expected, 0u);
    if (writeChecked(pending.get(), n) != crc) fail(L"저장한 내용이 원본과 달라 작업을 중단했습니다.");
}

void Sink::write(const void* data, u32 n, u32 crc) {
    constexpr u32 batch = 256 * KiB;
    if (!n) return;
    if (n > batch - used || n >= 64 * KiB) drain();
    if (n < 64 * KiB) {
        if (!pending) pending.reset(new byte[batch]);
        memcpy(pending.get() + used, data, n);
        expected = used ? join_crc(expected, crc, n) : crc;
        used += n;
        return;
    }
    if (writeChecked(data, n) != crc) fail(L"저장한 내용이 원본과 달라 작업을 중단했습니다.");
}

bool Sink::equal(u64 pos, const byte* data, u32 length) {
    u64 end = tell();
    seek(pos);
    if (!buffer) buffer.reset(new byte[chunk]);
    bool match = true;
    for (u32 i = 0; i < length;) {
        u32 n = read_back(handle.get(), buffer.get(), length - i);
        if (memcmp(buffer.get(), data + i, n)) {
            match = false;
            break;
        }
        i += n;
    }
    seek(end);
    return match;
}

void Sink::finish(u64 modified, bool durable) {
    drain();
    if (durable && !FlushFileBuffers(handle.get())) io_error(L"디스크에 저장");
    if (modified) {
        FILETIME stamp = filetime(modified);
        if (!SetFileTime(handle.get(), nullptr, nullptr, &stamp)) io_error(L"파일 날짜 복원");
    }
    handle.close();
}

bool Names::valid(std::wstring_view part) {
    if (part.empty() || part.size() > 255 || part.back() == ' ' || part.back() == '.') return false;
    for (auto ch : part)
        if (ch < 32 || wcschr(L"<>:\"/\\|?*\uf05c", ch)) return false;
    auto base = part.substr(0, part.find(L'.'));
    while (!base.empty() && base.back() == L' ') base.remove_suffix(1);
    if (base.size() < 3 || base.size() > 7) return true;
    wstring stem(base);
    for (auto& ch : stem) ch = (wchar_t)towupper(ch);
    if (stem == L"AUX" || stem == L"PRN" || stem == L"CON" || stem == L"NUL" || stem == L"CONIN$" ||
        stem == L"CONOUT$" || stem == L"CLOCK$")
        return false;
    return stem.size() != 4 || !wcschr(L"0123456789¹²³", stem[3]) ||
           (stem.compare(0, 3, L"COM") && stem.compare(0, 3, L"LPT"));
}

void Archive::validate() {
    // Validate implicit directories too. A later explicit directory entry is
    // allowed, a file/directory conflict or different spelling is not.
    struct Node {
        bool directory = true, listed = false;
        std::map<wstring, Node, Names::Less> children;
    };
    Node root;
    total = 0;
    for (auto& e : entries) {
        require(e.modified <= maxTime && e.size <= INT64_MAX - total && (!e.directory() || !e.size));
        total += e.size;
        if ((e.attributes & FILE_ATTRIBUTE_REPARSE_POINT) || (e.attributes >> 28) == 10)
            invalid(L"연결된 파일은 열 수 없습니다.");
        auto& path = e.name;
        std::replace(path.begin(), path.end(), L'/', L'\\');
        require(!path.empty() && path.size() < 32767);
        auto* node = &root;
        size_t depth = 0;
        for (size_t at = 0;;) {
            size_t next = path.find(L'\\', at);
            bool last = next == wstring::npos;
            auto part = path.substr(at, next - at);
            if (++depth > 512 || !Names::valid(part))
                invalid(L"Windows에서 안전하게 풀 수 없는 경로입니다. " + path);
            auto [it, fresh] = node->children.try_emplace(part);
            node = &it->second;
            bool directory = !last || e.directory();
            if (!fresh && (!node->directory || !directory || it->first != part || (last && node->listed)))
                invalid(L"경로가 중복되거나 파일과 폴더가 충돌합니다. " + path);
            node->directory = directory;
            if (last) {
                node->listed = true;
                break;
            }
            at = next + 1;
        }
    }
}

void Archive::scan(int count, const wchar_t* const* paths, const Job& job) {
    auto add = [&](wstring path, wstring name, u64 length, FILETIME stamp, DWORD attr) {
        if (attr & FILE_ATTRIBUTE_REPARSE_POINT) fail(L"연결된 파일이나 폴더는 압축할 수 없습니다. " + name);
        support(entries.size() < maxFiles && name.size() <= 32766 && path.size() <= 32766);
        entries.push_back({std::move(name), std::move(path), (attr & FILE_ATTRIBUTE_DIRECTORY) ? 0 : length,
                           ticks(stamp), attr});
    };
    for (int i = 0; i < count; i++) {
        job.check();
        auto path = absolute(paths[i]);
        support(path.size() > 3);
        auto ext = extended(path);
        WIN32_FILE_ATTRIBUTE_DATA info;
        if (!GetFileAttributesExW(ext.c_str(), GetFileExInfoStandard, &info)) io_error(path);
        add(ext, leaf(path), (u64(info.nFileSizeHigh) << 32) | info.nFileSizeLow, info.ftLastWriteTime,
            info.dwFileAttributes);
    }
    for (size_t i = 0; i < entries.size(); i++) {
        if (!entries[i].directory()) continue;
        job.check();
        auto path = entries[i].path, name = entries[i].name;
        auto attr = GetFileAttributesW(path.c_str());
        if (attr == INVALID_FILE_ATTRIBUTES || (attr & FILE_ATTRIBUTE_REPARSE_POINT))
            fail(L"폴더 정보가 변경되었습니다. " + name);
        WIN32_FIND_DATAW f;
        auto find =
            FindFirstFileExW((path + L"\\*").c_str(), FindExInfoBasic, &f, FindExSearchNameMatch, nullptr, 0);
        if (find == INVALID_HANDLE_VALUE) {
            if (GetLastError() == ERROR_FILE_NOT_FOUND) continue;
            io_error(path);
        }
        struct Close {
            HANDLE h;
            ~Close() { FindClose(h); }
        } guard{find};
        do {
            job.check();
            if (!wcscmp(f.cFileName, L".") || !wcscmp(f.cFileName, L"..")) continue;
            add(path + L"\\" + f.cFileName, name + L"\\" + f.cFileName,
                (u64(f.nFileSizeHigh) << 32) | f.nFileSizeLow, f.ftLastWriteTime, f.dwFileAttributes);
        } while (FindNextFileW(find, &f));
        if (GetLastError() != ERROR_NO_MORE_FILES) io_error(path);
    }
    validate();
}
} // namespace moa
