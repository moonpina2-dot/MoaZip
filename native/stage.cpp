#include "moa.hpp"
#include <bcrypt.h>
#include <set>

namespace moa {
namespace {
bool directory(const wstring& path) {
    DWORD attr = GetFileAttributesW(path.c_str());
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY);
}

bool move_fresh(const wstring& from, const wstring& to, const Job& job) {
    for (int retry = 0;; ++retry) {
        job.check();
        if (MoveFileW(from.c_str(), to.c_str())) return true;
        auto error = GetLastError();
        if (retry == 9 || (error != ERROR_ACCESS_DENIED && error != ERROR_SHARING_VIOLATION &&
                           error != ERROR_LOCK_VIOLATION))
            return false;
        if (GetFileAttributesW(to.c_str()) != INVALID_FILE_ATTRIBUTES) {
            SetLastError(ERROR_ALREADY_EXISTS);
            return false;
        }
        Sleep(15u << std::min(retry, 3));
    }
}

void ensure_folder(const wstring& dest) {
    if (directory(extended(dest))) return;
    vector<wstring> needed;
    for (wstring p = dest; !directory(extended(p)); p = parent(p)) {
        support(p.size() > 3 && Names::valid(leaf(p)) && needed.size() < 512);
        needed.push_back(extended(p));
    }
    for (auto it = needed.rbegin(); it != needed.rend(); ++it) {
        if (!CreateDirectoryW(it->c_str(), nullptr) && !directory(*it)) io_error(*it);
    }
}

Bytes read_zone(const wstring& path) {
    Handle stream(CreateFileW((path + L":Zone.Identifier").c_str(), GENERIC_READ,
                              FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
                              FILE_FLAG_OPEN_REPARSE_POINT, nullptr));
    if (!stream.valid()) return {};
    Bytes data(32768);
    DWORD n;
    if (!ReadFile(stream.get(), data.data(), (DWORD)data.size(), &n, nullptr)) io_error(path);
    data.resize(n);
    return data;
}
void write_zone(const wstring& path, const Bytes& data) {
    Handle stream(CreateFileW((path + L":Zone.Identifier").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW,
                              FILE_ATTRIBUTE_NORMAL, nullptr));
    if (!stream.valid()) {
        DWORD error = GetLastError();
        if (error == ERROR_INVALID_NAME || error == ERROR_NOT_SUPPORTED || error == ERROR_INVALID_FUNCTION)
            return;
        io_error(path);
    }
    DWORD n;
    if (!WriteFile(stream.get(), data.data(), (DWORD)data.size(), &n, nullptr) || n != data.size())
        io_error(path);
}
wstring numbered(const wstring& name, int number, bool isDir) {
    if (number == 1) return name;
    auto suffix = L" (" + std::to_wstring(number) + L")";
    auto dot = name.rfind(L'.');
    wstring ext;
    if (!isDir && dot != wstring::npos && dot != 0 && name.size() - dot + suffix.size() < 254)
        ext = name.substr(dot);
    size_t n = std::min(name.size() - ext.size(), 255 - suffix.size() - ext.size());
    if (n && IS_HIGH_SURROGATE(name[n - 1])) --n;
    return name.substr(0, n) + suffix + ext;
}
} // namespace

Stage::Stage(const wstring& dest, bool tree) : folder(dest), tree(tree) {
    ensure_folder(folder);
    unsigned char id[16];
    if (BCryptGenRandom(nullptr, id, sizeof(id), BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0)
        fail(L"임시 이름을 만들지 못했습니다.");
    wstring text;
    constexpr wchar_t hex[] = L"0123456789abcdef";
    for (auto b : id) {
        text += hex[b >> 4];
        text += hex[b & 15];
    }
    temp = extended(folder + (folder.back() == L'\\' ? L"" : L"\\") + L".moazip-" + text +
                    (tree ? L"" : L".tmp"));
    if (tree) {
        if (!CreateDirectoryW(temp.c_str(), nullptr)) io_error(folder);
        owned = true;
    }
}

Stage::~Stage() {
    if (!owned || moved) return;
    if (!tree) {
        DeleteFileW(temp.c_str());
        return;
    }
    for (auto path : files)
        if (path) DeleteFileW(path->c_str());
    for (auto i = createdDirs.rbegin(); i != createdDirs.rend(); ++i) RemoveDirectoryW(i->c_str());
    RemoveDirectoryW(temp.c_str());
}

void Stage::publish(const wstring& target, const Job& job) {
    if (!move_fresh(temp, target, job)) io_error(target);
    moved = true;
}

void Stage::prepare(Archive& a, const wstring& source, const Job& job) {
    ULARGE_INTEGER available;
    if (GetDiskFreeSpaceExW(extended(folder).c_str(), &available, nullptr, nullptr) &&
        available.QuadPart < a.total)
        fail(L"압축을 풀 드라이브에 여유 공간이 부족합니다.");
    zone = read_zone(source);
    files.resize(a.entries.size());
    std::set<wstring> created{temp};
    for (auto& entry : a.entries) {
        job.check();
        entry.path = temp + L"\\" + entry.name;
        support(entry.path.size() < 32767 && (zone.empty() || entry.path.size() < 32750));
        wstring dir = entry.directory() ? entry.path : parent(entry.path);
        vector<wstring> missing;
        while (created.count(dir) == 0) {
            require(dir.size() > temp.size());
            missing.push_back(dir);
            dir = parent(dir);
        }
        if (!missing.empty() && (GetFileAttributesW(dir.c_str()) & FILE_ATTRIBUTE_REPARSE_POINT))
            fail(L"링크 폴더에는 압축을 풀 수 없습니다.");
        for (auto it = missing.rbegin(); it != missing.rend(); ++it) {
            if (!CreateDirectoryW(it->c_str(), nullptr)) io_error(*it);
            createdDirs.push_back(*it);
            created.insert(*it);
        }
    }
}

std::unique_ptr<Sink> Stage::open(const Entry& e, size_t index, bool positioned) {
    if (GetFileAttributesW(parent(e.path).c_str()) & FILE_ATTRIBUTE_REPARSE_POINT)
        fail(L"링크 폴더에는 압축을 풀 수 없습니다.");
    auto out = std::make_unique<Sink>(e.path, positioned);
    // Each worker owns a distinct array element. Only remove files we
    // successfully created if an error or a cancellation interrupts the job.
    files[index] = &e.path;
    return out;
}

void Stage::verify(const Entry& e) const {
    DWORD attr = GetFileAttributesW(e.path.c_str());
    require(attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_REPARSE_POINT) &&
            bool(attr & FILE_ATTRIBUTE_DIRECTORY) == e.directory());
    if (!zone.empty() && !e.directory()) write_zone(e.path, zone);
}

wstring Stage::extract(const Archive& a, const wstring& source, const Job& job) {
    wstring first;
    bool single = job.smart && !a.entries.empty();
    for (auto& entry : a.entries) {
        job.check();
        if (single) {
            auto top = entry.name.substr(0, entry.name.find(L'\\'));
            if (first.empty())
                first = top;
            else if (first != top)
                single = false;
        }
        if (!entry.directory()) continue;
        verify(entry);
        if (entry.directory() && entry.modified) {
            Handle dir(CreateFileW(entry.path.c_str(), FILE_WRITE_ATTRIBUTES, FILE_SHARE_READ, nullptr,
                                   OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                                   nullptr));
            auto stamp = filetime(entry.modified);
            if (!dir.valid() || !SetFileTime(dir.get(), nullptr, nullptr, &stamp)) io_error(entry.name);
        }
    }
    auto from = single ? temp + L"\\" + first : temp;
    auto name = single ? first : leaf(source);
    if (!single) {
        name = name.substr(0, name.rfind(L'.'));
        if (!Names::valid(name)) name = L"압축 해제";
    }
    bool isDir = directory(from);
    for (int i = 1; i < 1000000; i++) {
        job.check();
        auto result = folder + (folder.back() == L'\\' ? L"" : L"\\") + numbered(name, i, isDir);
        auto dest = extended(result);
        if (GetFileAttributesW(dest.c_str()) != INVALID_FILE_ATTRIBUTES) continue;
        if (move_fresh(from, dest, job)) {
            moved = true;
            if (single) RemoveDirectoryW(temp.c_str());
            return result;
        }
        DWORD error = GetLastError();
        if (error != ERROR_ALREADY_EXISTS && error != ERROR_FILE_EXISTS) io_error(result);
    }
    fail(L"저장할 새 이름을 찾지 못했습니다.");
}
} // namespace moa
